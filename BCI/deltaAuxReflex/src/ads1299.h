#pragma once
#include <Arduino.h>
#include <SPI.h>

// ============================================================================
// ADS1299 8채널 24bit EEG ADC 저수준 드라이버 (ESP32-S3, SPI MODE1)
// 레지스터 "무엇을 쓸지"는 상위(openbci_cyton)가 결정하고, 여기서는 SPI 접근만 담당
// ============================================================================

struct ADS1299Pins {
    int cs, sclk, miso, mosi, drdy, reset, start;
    int pwdn = -1;  // PWDN을 GPIO로 뺐으면 지정, 아니면 하드웨어로 HIGH 고정
};

class ADS1299 {
public:
    // 레지스터 주소
    enum Reg : uint8_t {
        ID = 0x00, CONFIG1 = 0x01, CONFIG2 = 0x02, CONFIG3 = 0x03, LOFF = 0x04,
        CH1SET = 0x05, BIAS_SENSP = 0x0D, BIAS_SENSN = 0x0E,
        LOFF_SENSP = 0x0F, LOFF_SENSN = 0x10, LOFF_FLIP = 0x11,
        GPIO_REG = 0x14, MISC1 = 0x15, MISC2 = 0x16, CONFIG4 = 0x17,
        NUM_REGS = 0x18
    };
    // 명령어
    enum Cmd : uint8_t {
        WAKEUP = 0x02, STANDBY = 0x04, RESET = 0x06, START = 0x08, STOP = 0x0A,
        RDATAC = 0x10, SDATAC = 0x11, RDATA = 0x12, RREG = 0x20, WREG = 0x40
    };

    // 전원/리셋 시퀀스 + SDATAC + ID 확인. ADS1299(0x3E)로 확인되면 true.
    bool begin(const ADS1299Pins& pins);
    uint8_t deviceId() const { return id_; }

    // DRDY 하강엣지마다 task에 TaskNotify (최초 1회 등록)
    void attachDrdy(TaskHandle_t task);

    // 변환 정지 + SDATAC -> 레지스터 쓰기 가능 상태
    void pause();
    // RDATAC + START HIGH -> 연속 변환 재개
    void resume();
    bool running() const { return running_; }

    // DRDY 직후 호출. rx = 상태 3B + 8ch x 3B (big-endian 24bit).
    // 상태 워드 상위 4bit(0xC)가 맞으면 true.
    bool readRaw(uint8_t rx[27]);

    uint8_t readReg(uint8_t reg);
    void writeReg(uint8_t reg, uint8_t val);
    void sendCmd(uint8_t cmd);

private:
    static void IRAM_ATTR drdyIsr();
    static TaskHandle_t notify_task_;

    SPIClass* spi_ = nullptr;
    ADS1299Pins pins_{};
    uint8_t id_ = 0;
    bool running_ = false;
    bool drdy_attached_ = false;
};
