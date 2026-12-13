#pragma once
#include <Arduino.h>
#include "ads1299.h"

// ============================================================================
// OpenBCI Cyton 호환 레이어
//  - Cyton 명령 문자열 처리 (b, s, v, d, D, ~n, x...X, z...Z, 1-8, !-*, 0 - = p [ ], ?, c, V)
//  - 채널 설정 상태를 ADS1299 레지스터로 반영
//  - 33바이트 Cyton 패킷 조립
// 참고: https://docs.openbci.com/Cyton/CytonSDK/
// ============================================================================

namespace cyton {

constexpr int NUM_CH = 8;
constexpr int PACKET_SIZE = 33;
constexpr uint8_t START_BYTE = 0xA0;
constexpr uint8_t END_BYTE   = 0xC0;  // 0xC0 = aux 6바이트는 가속도계 (여기선 0)

struct ChannelSettings {
    bool powerDown;      // 0 = ON, 1 = OFF
    uint8_t gainCode;    // 0..6 -> 1, 2, 4, 6, 8, 12, 24
    uint8_t inputType;   // 0 NORMAL, 1 SHORTED, 2 BIAS_MEAS, 3 MVDD, 4 TEMP, 5 TESTSIG, 6 BIAS_DRP, 7 BIAS_DRN
    bool bias;           // BIAS 유도에 포함
    bool srb2;           // 이 채널의 양극(INxP)을 SRB2 핀에 연결 (Cyton 방식: 전극은 N핀, 레퍼런스는 SRB2)
    bool srb1;           // 모든 음극(INxN)을 SRB1 핀에 연결 (전역, 하나라도 1이면 MISC1.SRB1=1)
};

class Board {
public:
    // ads_present=false 면 레지스터 접근 없이 상태만 관리 (합성 신호 모드)
    void init(ADS1299* ads, SemaphoreHandle_t spi_mutex, bool ads_present);

    // Cyton 명령 문자열 처리 후 보드 응답 텍스트 반환
    String process(const String& cmds);

    bool streaming() const { return streaming_; }
    uint32_t sampleRateHz() const;
    float gainOf(int ch) const;
    const ChannelSettings& channel(int ch) const { return ch_[ch]; }
    String boardJson() const;  // WiFi Shield GET /board 응답

    // rx(ADS 27바이트: 상태 3 + 8ch x 3)로 33바이트 패킷 조립
    void buildPacket(const uint8_t rx[27], uint8_t out[PACKET_SIZE]);

private:
    void setDefaults();
    void applyAll();               // 현재 상태를 ADS 레지스터 전체에 반영
    void setTestSignal(uint8_t mux, uint8_t config2);
    String handleChannelSet(const char* s);  // "x1060110X" 의 가운데 7글자
    String registerDump();

    ADS1299* ads_ = nullptr;
    SemaphoreHandle_t mtx_ = nullptr;
    bool present_ = false;
    bool streaming_ = false;
    ChannelSettings ch_[NUM_CH]{};
    uint8_t rateCode_ = 6;     // ~6 = 250Hz (Cyton 기본). BrainFlow WiFi는 접속 시 ~4(1000Hz) 전송
    uint8_t config2_ = 0xC0;   // 테스트 신호 off
    uint8_t sampleNum_ = 0;
};

}  // namespace cyton
