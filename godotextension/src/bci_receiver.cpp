#include "bci_receiver.h"
#include "udp_socket.h"

#include <godot_cpp/classes/engine.hpp>
#include <godot_cpp/variant/utility_functions.hpp>

#include <algorithm>
#include <cmath>

using namespace godot;

namespace
{

constexpr uint32_t kMagic      = 0x45454731; // "EEG1"
constexpr float    kSampleRate = 250.0f;     // matches the ESP32 SAMPLE_RATE_HZ
constexpr float    kPi         = 3.14159265358979f;

// max packets drained per frame (about 1 s at 250 Hz, to catch up after a lag)
constexpr int kMaxPacketsPerFrame = 256;

// Arousal / Dominance = 1.0 when the beta-band RMS (uV) reaches this value
// based on the firmware simulation: PANIC 25 Hz 50 uV ≈ RMS 30, CALM 10 Hz alpha leakage ≈ RMS 5
constexpr float kBetaRmsFullScale = 40.0f;
constexpr float kSmoothTau        = 0.25f; // exponential moving average time constant (s)

// Bio-FSM thresholds (different On/Off values for hysteresis, so it does not flicker at the boundary)
constexpr float kFocusOn = 0.35f, kFocusOff = 0.25f;
constexpr float kPanicOn = 0.70f, kPanicOff = 0.55f;

// Channel layout (ADS1299 electrode positions)
//   Ch 0,1 : left frontal   Ch 2,3 : right frontal   -> Arousal, Valence (left/right asymmetry)
//   Ch 4~7 : central motor cortex                      -> Dominance (sense of control / steering intent)
// NOTE: research usually measures Valence as *alpha*-band asymmetry. Only beta is extracted for now,
//       so beta asymmetry is used as a stand-in. Replace it once an alpha band-pass is added.

struct BiquadCoeffs { float b0, b1, b2, a1, a2; };

// RBJ Audio EQ Cookbook: Notch
BiquadCoeffs rbj_notch(float f0, float q)
{
    const float w0 = 2.0f * kPi * f0 / kSampleRate;
    const float alpha = std::sin(w0) / (2.0f * q);
    const float c = std::cos(w0);
    const float a0 = 1.0f + alpha;
    return { 1.0f / a0, -2.0f * c / a0, 1.0f / a0, -2.0f * c / a0, (1.0f - alpha) / a0 };
}

// RBJ Audio EQ Cookbook: band-pass (0 dB gain at the center frequency)
BiquadCoeffs rbj_bandpass(float f_low, float f_high)
{
    const float f0 = std::sqrt(f_low * f_high);
    const float q  = f0 / (f_high - f_low);
    const float w0 = 2.0f * kPi * f0 / kSampleRate;
    const float alpha = std::sin(w0) / (2.0f * q);
    const float c = std::cos(w0);
    const float a0 = 1.0f + alpha;
    return { alpha / a0, 0.0f, -alpha / a0, -2.0f * c / a0, (1.0f - alpha) / a0 };
}

// per-packet EMA coefficient
const float kEma = 1.0f - std::exp(-1.0f / (kSampleRate * kSmoothTau));

bool in_editor()
{
    return Engine::get_singleton()->is_editor_hint();
}

const char *state_name(int s)
{
    switch (s)
    {
        case BCIReceiver::STATE_PANIC: return "[PANIC]";
        case BCIReceiver::STATE_FOCUS: return "[FOCUS]";
        default:                       return "[CALM]";
    }
}

} // namespace

// ─────────────────────────────────────────────────────────────────────────────

void BCIReceiver::_bind_methods()
{
    ClassDB::bind_method(D_METHOD("get_vad_vector"), &BCIReceiver::get_vad_vector);
    ClassDB::bind_method(D_METHOD("get_bio_state"), &BCIReceiver::get_bio_state);

    // fires only when the state changes (hysteresis applied, at most once per frame)
    ADD_SIGNAL(MethodInfo("bio_state_changed",
                          PropertyInfo(Variant::INT, "new_state"),
                          PropertyInfo(Variant::VECTOR3, "vad_vector")));

    BIND_ENUM_CONSTANT(STATE_CALM);
    BIND_ENUM_CONSTANT(STATE_FOCUS);
    BIND_ENUM_CONSTANT(STATE_PANIC);
}

BCIReceiver::BCIReceiver()
{
    vad_vector = Vector3(0.0f, 0.0f, 0.0f);

    const BiquadCoeffs n = rbj_notch(60.0f, 30.0f);      // 60 Hz mains (Korea / North America)
    const BiquadCoeffs b = rbj_bandpass(13.0f, 30.0f);   // beta band 13–30 Hz
    notch_60hz.init(n.b0, n.b1, n.b2, n.a1, n.a2);
    bandpass_beta.init(b.b0, b.b1, b.b2, b.a1, b.a2);
}

BCIReceiver::~BCIReceiver()
{
    close_socket();
}

void BCIReceiver::_ready()
{
    if (in_editor())
        return; // if the editor grabs the port, bind fails when the game runs

    // check that the Godot allocator honors 32-byte alignment for __m256 members
    if (reinterpret_cast<uintptr_t>(&notch_60hz) % 32 != 0)
        UtilityFunctions::push_warning("[BCI Core] SIMD filter is not 32-byte aligned");

    init_socket();
    set_physics_process(true);
}

void BCIReceiver::_physics_process(double /*delta*/)
{
    if (in_editor() || sock_fd < 0)
        return;

    bool panic_button = false;

    // drain all queued packets to prevent latency from accumulating.
    // stop only when no data is left; skip malformed packets.
    for (int i = 0; i < kMaxPacketsPerFrame; ++i)
    {
        const int n = bci_net::udp_recv(sock_fd, &rx_buffer, sizeof(EEGPacket));
        if (n <= 0)
            break;
        if (n != static_cast<int>(sizeof(EEGPacket)) || rx_buffer.magic != kMagic)
            continue;

        last_seq = rx_buffer.seq_num;
        panic_button |= (rx_buffer.hw_state & 0x01) != 0;
        process_dsp_and_vad();
    }

    // ── VAD mapping (once per frame, using smoothed channel power) ──────────────────────
    const float *p = smoothed_power;
    const float left_frontal  = (p[0] + p[1]) * 0.5f;
    const float right_frontal = (p[2] + p[3]) * 0.5f;
    const float frontal_power = (left_frontal + right_frontal) * 0.5f;
    const float motor_power   = (p[4] + p[5] + p[6] + p[7]) * 0.25f;

    const float power_arousal = std::min(std::sqrt(frontal_power) / kBetaRmsFullScale, 1.0f);
    // rises slowly to 1 while BOOT is pressed, falls slowly when released
    smoothed_arousal = std::max(power_arousal, button_level);

    // left/right asymmetry index (L-R)/(L+R): -1..1 regardless of signal magnitude
    const float valence   = (left_frontal - right_frontal) / (left_frontal + right_frontal + 1e-3f);
    const float dominance = std::min(std::sqrt(motor_power) / kBetaRmsFullScale, 1.0f);

    vad_vector = Vector3(valence, smoothed_arousal, dominance);

    // ── Bio-FSM ─────────────────────────────────────────────────────────────
    const float a = smoothed_arousal;
    int next = current_state;

    if (panic_button)
        next = STATE_PANIC; // hardware interrupt: switch immediately without waiting for smoothing
    else switch (current_state)
    {
        case STATE_CALM:
            if (a >= kPanicOn)       next = STATE_PANIC;
            else if (a >= kFocusOn)  next = STATE_FOCUS;
            break;
        case STATE_FOCUS:
            if (a >= kPanicOn)       next = STATE_PANIC;
            else if (a < kFocusOff)  next = STATE_CALM;
            break;
        case STATE_PANIC:
            if (a < kFocusOff)       next = STATE_CALM;
            else if (a < kPanicOff)  next = STATE_FOCUS;
            break;
    }

    if (next != current_state)
    {
        current_state = next;
        emit_signal("bio_state_changed", current_state, vad_vector);
        UtilityFunctions::print("[Bio-FSM Transition] -> ", state_name(current_state), " | VAD: ", vad_vector);
    }
}

void BCIReceiver::process_dsp_and_vad()
{
    // 1. the float[8] inside the packed struct (offset 16) is not 32-byte aligned, so use an unaligned load
    const __m256 raw_eeg = _mm256_loadu_ps(rx_buffer.channels);

    // 2. all 8 channels at once: 60 Hz notch -> beta band-pass
    const __m256 beta_wave = bandpass_beta.process(notch_60hz.process(raw_eeg));

    // 3. accumulate instantaneous power (beta^2) into the per-channel EMA: s += k * (x - s)
    const __m256 power = _mm256_mul_ps(beta_wave, beta_wave);
    // the Godot allocator may not guarantee 32-byte alignment, so use loadu/storeu
    __m256 s = _mm256_loadu_ps(smoothed_power);
    s = _mm256_fmadd_ps(_mm256_set1_ps(kEma), _mm256_sub_ps(power, s), s);
    _mm256_storeu_ps(smoothed_power, s);

    // 4. smooth the BOOT button level with the same time constant
    const float button = (rx_buffer.hw_state & 0x01) ? 1.0f : 0.0f;
    button_level += kEma * (button - button_level);
}

void BCIReceiver::init_socket()
{
    close_socket();
    sock_fd = bci_net::udp_open(listen_port);
    if (sock_fd < 0)
        UtilityFunctions::printerr("[BCI Core] Socket bind failed on port ", listen_port);
    else
        UtilityFunctions::print("[BCI Core] UDP Listener Online (Port: ", listen_port, ")");
}

void BCIReceiver::close_socket()
{
    if (sock_fd >= 0)
    {
        bci_net::udp_close(sock_fd);
        sock_fd = -1;
    }
}
