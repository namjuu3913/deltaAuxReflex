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
constexpr float    kSampleRate = 250.0f;     // ESP32 SAMPLE_RATE_HZ 와 일치
constexpr float    kPi         = 3.14159265358979f;

// 한 프레임에 꺼낼 최대 패킷 수 (250Hz 에서 약 1초 분량, 렉 이후 따라잡기용)
constexpr int kMaxPacketsPerFrame = 256;

// 베타 대역 RMS(uV) 가 이 값이면 Arousal / Dominance = 1.0
// 펌웨어 시뮬레이션 기준: PANIC 25Hz 50uV ≈ RMS 30, CALM 10Hz 알파 누설 ≈ RMS 5
constexpr float kBetaRmsFullScale = 40.0f;
constexpr float kSmoothTau        = 0.25f; // 지수 이동평균 시상수 (초)

// Bio-FSM 임계값 (On/Off 를 다르게 둬서 경계에서 깜빡이지 않게 히스테리시스)
constexpr float kFocusOn = 0.35f, kFocusOff = 0.25f;
constexpr float kPanicOn = 0.70f, kPanicOff = 0.55f;

// 채널 배치 (ADS1299 전극 위치)
//   Ch 0,1 : 좌측 전두엽   Ch 2,3 : 우측 전두엽   -> Arousal, Valence(좌우 비대칭)
//   Ch 4~7 : 정수리 운동피질                       -> Dominance(통제력/조종 의도)
// NOTE: 연구에서 Valence 는 보통 '알파' 대역 비대칭으로 본다. 지금은 베타만 추출하므로
//       베타 비대칭을 임시로 사용. 알파 밴드패스 추가 시 교체할 것.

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

// RBJ Audio EQ Cookbook: Band-pass (중심 주파수 이득 0dB)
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

// 패킷당 EMA 계수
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

    // 상태가 바뀔 때만 발생 (히스테리시스 적용, 프레임당 최대 1회)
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

    const BiquadCoeffs n = rbj_notch(60.0f, 30.0f);      // 한국/북미 전원선 60Hz
    const BiquadCoeffs b = rbj_bandpass(13.0f, 30.0f);   // 베타 대역 13~30Hz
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
        return; // 에디터가 포트를 선점하면 게임 실행 시 bind 가 실패한다

    // Godot 할당자가 __m256 멤버의 32바이트 정렬을 지켜주는지 확인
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

    // 쌓인 패킷을 모두 퍼내서 지연 누적을 막는다.
    // 데이터가 없을 때만 멈추고, 형식이 틀린 패킷은 건너뛴다.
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

    // ── VAD 매핑 (프레임당 1회, 스무딩된 채널 파워 사용) ──────────────────────
    const float *p = smoothed_power;
    const float left_frontal  = (p[0] + p[1]) * 0.5f;
    const float right_frontal = (p[2] + p[3]) * 0.5f;
    const float frontal_power = (left_frontal + right_frontal) * 0.5f;
    const float motor_power   = (p[4] + p[5] + p[6] + p[7]) * 0.25f;

    const float power_arousal = std::min(std::sqrt(frontal_power) / kBetaRmsFullScale, 1.0f);
    // BOOT 버튼을 누르면 1 로 서서히 올라가고, 떼면 서서히 내려온다
    smoothed_arousal = std::max(power_arousal, button_level);

    // 좌우 비대칭 지수 (L-R)/(L+R): 신호 크기와 무관하게 -1..1
    const float valence   = (left_frontal - right_frontal) / (left_frontal + right_frontal + 1e-3f);
    const float dominance = std::min(std::sqrt(motor_power) / kBetaRmsFullScale, 1.0f);

    vad_vector = Vector3(valence, smoothed_arousal, dominance);

    // ── Bio-FSM ─────────────────────────────────────────────────────────────
    const float a = smoothed_arousal;
    int next = current_state;

    if (panic_button)
        next = STATE_PANIC; // 하드웨어 인터럽트: 스무딩을 기다리지 않고 즉시 전환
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
    // 1. packed 구조체 안의 float[8] (오프셋 16) 은 32바이트 정렬이 아니므로 비정렬 로드
    const __m256 raw_eeg = _mm256_loadu_ps(rx_buffer.channels);

    // 2. 8채널 동시: 60Hz 노치 -> 베타 밴드패스
    const __m256 beta_wave = bandpass_beta.process(notch_60hz.process(raw_eeg));

    // 3. 순간 파워(beta^2) 를 채널별 EMA 에 누적: s += k * (x - s)
    const __m256 power = _mm256_mul_ps(beta_wave, beta_wave);
    // Godot 할당자가 32바이트 정렬을 보장하지 않을 수 있으므로 loadu/storeu
    __m256 s = _mm256_loadu_ps(smoothed_power);
    s = _mm256_fmadd_ps(_mm256_set1_ps(kEma), _mm256_sub_ps(power, s), s);
    _mm256_storeu_ps(smoothed_power, s);

    // 4. BOOT 버튼 레벨도 같은 시상수로 스무딩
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
