#ifndef BCI_RECEIVER_H
#define BCI_RECEIVER_H

#include <godot_cpp/classes/node.hpp>
#include <godot_cpp/core/class_db.hpp>
#include <immintrin.h> // AVX2 SIMD Intrinsics
#include <cstdint>

namespace godot
{

// ESP32-S3 송신부 구조체와 100% 동일한 메모리 레이아웃 (64-byte Cache Line 정렬)
#pragma pack(push, 1)
struct alignas(64) EEGPacket
{
    uint32_t magic;          // 0x45454731 ("EEG1")
    uint32_t seq_num;
    uint64_t timestamp_us;
    float    channels[8];    // 32 bytes -> __m256 레지스터 1개에 완벽히 매핑
    uint8_t  hw_state;       // Bit 0: 하드웨어 패닉 버튼 인터럽트
    uint8_t  reserved[15];
};
#pragma pack(pop)

// 8채널 동시 처리를 위한 SIMD Biquad IIR 필터 구조체 (Direct Form II Transposed)
struct alignas(32) SIMDBiquadFilter
{
    __m256 b0, b1, b2, a1, a2;
    __m256 z1, z2; // 8채널 각각의 이전 상태 레지스터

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

    // 8채널 float 배열을 단 3번의 FMA 클럭으로 동시 필터링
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
        STATE_CALM = 0,  // 평온: 알파파 우세 (LAYA 브리핑, UI 최소화)
        STATE_FOCUS = 1, // 집중: 로우 베타파 (전투 모드, 탄도 연산 가속)
        STATE_PANIC = 2  // 패닉: 하이 베타파 스파이크 (실드/스러스터 자동 전개, 하이 콘트라스트 UI)
    };

private:
    int sock_fd = -1;
    uint16_t listen_port = 5005;
    uint32_t last_seq = 0;

    // 64바이트 정렬된 Zero-Copy 수신 버퍼
    alignas(64) EEGPacket rx_buffer;

    // DSP 필터 체인: 60Hz 노이즈 제거 -> 베타 대역(13~30Hz) 추출
    SIMDBiquadFilter notch_60hz;
    SIMDBiquadFilter bandpass_beta;

    // VAD 감정 벡터 및 Bio-FSM 상태 변수
    Vector3 vad_vector; // X: Valence, Y: Arousal, Z: Dominance
    int current_state = STATE_CALM;
    float smoothed_arousal = 0.0f;

    // 채널별 베타 파워의 지수 이동평균 (uV^2). VAD 는 프레임마다 이 값으로 계산
    alignas(32) float smoothed_power[8] = {};
    // BOOT 버튼(하드웨어 패닉) 입력의 이동평균: 누르면 서서히 1, 떼면 서서히 0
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

    // GDScript 및 다른 C++ 노드에서 호출할 Getter
    Vector3 get_vad_vector() const { return vad_vector; }
    int get_bio_state() const { return current_state; }
};

} // namespace godot

VARIANT_ENUM_CAST(godot::BCIReceiver::BioState);

#endif // BCI_RECEIVER_H
