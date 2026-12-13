#pragma once
#include <Arduino.h>
#include <SPI.h>

// ============================================================================
// Low-level driver for the ADS1299 8-channel 24-bit EEG ADC (ESP32-S3, SPI MODE1)
// The upper layer (openbci_cyton) decides *what* to write to the registers; this only handles SPI access
// ============================================================================

struct ADS1299Pins {
    int cs, sclk, miso, mosi, drdy, reset, start;
    int pwdn = -1;  // set if PWDN is wired to a GPIO, otherwise it is tied HIGH in hardware
};

class ADS1299 {
public:
    // register addresses
    enum Reg : uint8_t {
        ID = 0x00, CONFIG1 = 0x01, CONFIG2 = 0x02, CONFIG3 = 0x03, LOFF = 0x04,
        CH1SET = 0x05, BIAS_SENSP = 0x0D, BIAS_SENSN = 0x0E,
        LOFF_SENSP = 0x0F, LOFF_SENSN = 0x10, LOFF_FLIP = 0x11,
        GPIO_REG = 0x14, MISC1 = 0x15, MISC2 = 0x16, CONFIG4 = 0x17,
        NUM_REGS = 0x18
    };
    // commands
    enum Cmd : uint8_t {
        WAKEUP = 0x02, STANDBY = 0x04, RESET = 0x06, START = 0x08, STOP = 0x0A,
        RDATAC = 0x10, SDATAC = 0x11, RDATA = 0x12, RREG = 0x20, WREG = 0x40
    };

    // power/reset sequence + SDATAC + ID check. true if an ADS1299 (0x3E) is found.
    bool begin(const ADS1299Pins& pins);
    uint8_t deviceId() const { return id_; }

    // TaskNotify the task on every DRDY falling edge (registered once)
    void attachDrdy(TaskHandle_t task);

    // stop conversion + SDATAC -> registers can be written
    void pause();
    // RDATAC + START HIGH -> resume continuous conversion
    void resume();
    bool running() const { return running_; }

    // call right after DRDY. rx = status 3B + 8ch x 3B (big-endian 24-bit).
    // true if the top 4 bits of the status word (0xC) match.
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
