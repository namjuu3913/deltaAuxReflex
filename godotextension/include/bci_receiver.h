#ifndef BCI_RECEIVER_H
#define BCI_RECEIVER_H

#include <godot_cpp/classes/node.hpp>
#include <godot_cpp/core/class_db.hpp>
#include <immintrin.h> // AVX2 SIMD Intrinsics
#include <cstdint>

namespace godot
{

// Memory layout 100% identical to the ESP32-S3 sender struct (aligned to a 64-byte cache line)
#pragma pack(push, 1)
struct alignas(64) EEGPacket
{
    uint32_t magic;          // 0x45454731 ("EEG1")
    uint32_t seq_num;
    uint64_t timestamp_us;
    float    channels[8];    // 32 bytes -> maps exactly onto one __m256 register
    uint8_t  hw_state;       // Bit 0: hardware panic button interrupt
    uint8_t  reserved[15];
};
#pragma pack(pop)

// SIMD biquad IIR filter for processing 8 channels at once (Direct Form II Transposed)
struct alignas(32) SIMDBiquadFilter
{
    __m256 b0, b1, b2, a1, a2;
    __m256 z1, z2; // previous-state registers for each of the 8 channels

    void init(float _b0, float _b1, float _b2, float _a1, float _a2)
    {
        b0 = _mm256_set1_ps(_b0);
        b1 = _mm256_set1_ps(_b1);
        b2 = _mm256_set1_ps(_b2);
        a1 = _mm256_set1_ps(_a1);
        a2 = _mm256_set1_ps(_a2);
        z1 = _mm256_setzero_ps();
        z2 = _mm256_setzero_ps();
    }

    // filters an 8-channel float array at once in just 3 FMA operations
    inline __m256 process(__m256 x)
    {
        __m256 y = _mm256_fmadd_ps(b0, x, z1);
        z1 = _mm256_fmadd_ps(b1, x, z2);
        z1 = _mm256_fnmadd_ps(a1, y, z1);
        z2 = _mm256_mul_ps(b2, x);
        z2 = _mm256_fnmadd_ps(a2, y, z2);
        return y;
    }
};

class BCIReceiver : public Node
{
    GDCLASS(BCIReceiver, Node)

public:
    enum BioState
    {
        STATE_CALM = 0,  // calm: alpha dominant (LAYA briefing, minimal UI)
        STATE_FOCUS = 1, // focus: low beta (combat mode, faster ballistics computation)
        STATE_PANIC = 2  // panic: high-beta spike (auto-deploy shield/thrusters, high-contrast UI)
    };

private:
    int sock_fd = -1;
    uint16_t listen_port = 5005;
    uint32_t last_seq = 0;

    // 64-byte aligned zero-copy receive buffer
    alignas(64) EEGPacket rx_buffer;

    // DSP filter chain: remove 60 Hz noise -> extract the beta band (13–30 Hz)
    SIMDBiquadFilter notch_60hz;
    SIMDBiquadFilter bandpass_beta;

    // VAD emotion vector and Bio-FSM state variables
    Vector3 vad_vector; // X: Valence, Y: Arousal, Z: Dominance
    int current_state = STATE_CALM;
    float smoothed_arousal = 0.0f;

    // exponential moving average of per-channel beta power (uV^2). VAD is computed from this every frame
    alignas(32) float smoothed_power[8] = {};
    // moving average of the BOOT button (hardware panic) input: rises slowly to 1 when pressed, falls slowly to 0 when released
    float button_level = 0.0f;

    void init_socket();
    void close_socket();
    void process_dsp_and_vad();

protected:
    static void _bind_methods();

public:
    BCIReceiver();
    ~BCIReceiver();

    virtual void _ready() override;
    virtual void _physics_process(double delta) override;

    // getters called from GDScript and other C++ nodes
    Vector3 get_vad_vector() const { return vad_vector; }
    int get_bio_state() const { return current_state; }
};

} // namespace godot

VARIANT_ENUM_CAST(godot::BCIReceiver::BioState);

#endif // BCI_RECEIVER_H
