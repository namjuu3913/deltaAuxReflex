#include "ads1299.h"

// Register access: 1 MHz, to guarantee 4 tCLK (~2us @2.048MHz) for multi-byte command decode
static const SPISettings REG_SPI(1000000, MSBFIRST, SPI_MODE1);
// RDATAC data read: 27 bytes @4MHz ≈ 54us (plenty of margin within the 1 ms period at 1000 SPS)
static const SPISettings DATA_SPI(4000000, MSBFIRST, SPI_MODE1);

TaskHandle_t ADS1299::notify_task_ = nullptr;

void IRAM_ATTR ADS1299::drdyIsr() {
    BaseType_t woken = pdFALSE;
    if (notify_task_) vTaskNotifyGiveFromISR(notify_task_, &woken);
    if (woken) portYIELD_FROM_ISR();
}

bool ADS1299::begin(const ADS1299Pins& pins) {
    pins_ = pins;
    running_ = false;

    pinMode(pins_.cs, OUTPUT);     digitalWrite(pins_.cs, HIGH);
    pinMode(pins_.start, OUTPUT);  digitalWrite(pins_.start, LOW);
    pinMode(pins_.reset, OUTPUT);  digitalWrite(pins_.reset, HIGH);
    pinMode(pins_.drdy, INPUT);
    if (pins_.pwdn >= 0) { pinMode(pins_.pwdn, OUTPUT); digitalWrite(pins_.pwdn, HIGH); }

    // wait for power to settle + tPOR (2^18 tCLK ≈ 128ms)
    delay(150);

    // hardware reset: LOW >= 2 tCLK, then wait 18 tCLK
    digitalWrite(pins_.reset, LOW);
    delayMicroseconds(10);
    digitalWrite(pins_.reset, HIGH);
    delay(1);

    if (!spi_) {
        spi_ = new SPIClass(FSPI);
        spi_->begin(pins_.sclk, pins_.miso, pins_.mosi, -1);  // CS is driven manually
    }

    // the chip is in RDATAC mode right after reset, so SDATAC is required before register access
    sendCmd(SDATAC);
    delay(1);

    id_ = readReg(ID);
    return id_ == 0x3E;  // ADS1299 8ch. (ADS1299-4 = 0x3C, ADS1299-6 = 0x3D)
}

void ADS1299::attachDrdy(TaskHandle_t task) {
    notify_task_ = task;
    if (!drdy_attached_) {
        attachInterrupt(digitalPinToInterrupt(pins_.drdy), drdyIsr, FALLING);
        drdy_attached_ = true;
    }
}

void ADS1299::pause() {
    digitalWrite(pins_.start, LOW);
    sendCmd(SDATAC);
    delayMicroseconds(10);
    running_ = false;
}

void ADS1299::resume() {
    sendCmd(RDATAC);
    digitalWrite(pins_.start, HIGH);
    running_ = true;
}

bool ADS1299::readRaw(uint8_t rx[27]) {
    uint8_t tx[27] = {0};

    spi_->beginTransaction(DATA_SPI);
    digitalWrite(pins_.cs, LOW);
    spi_->transferBytes(tx, rx, 27);
    delayMicroseconds(2);  // 4 tCLK between the last SCLK and releasing CS
    digitalWrite(pins_.cs, HIGH);
    spi_->endTransaction();

    return (rx[0] >> 4) == 0xC;  // the top 4 bits of the status word are always 1100
}

uint8_t ADS1299::readReg(uint8_t reg) {
    spi_->beginTransaction(REG_SPI);
    digitalWrite(pins_.cs, LOW);
    spi_->transfer(RREG | reg);
    spi_->transfer(0x00);  // number of registers to read - 1
    uint8_t val = spi_->transfer(0x00);
    delayMicroseconds(2);
    digitalWrite(pins_.cs, HIGH);
    spi_->endTransaction();
    return val;
}

void ADS1299::writeReg(uint8_t reg, uint8_t val) {
    spi_->beginTransaction(REG_SPI);
    digitalWrite(pins_.cs, LOW);
    spi_->transfer(WREG | reg);
    spi_->transfer(0x00);  // number of registers to write - 1
    spi_->transfer(val);
    delayMicroseconds(2);
    digitalWrite(pins_.cs, HIGH);
    spi_->endTransaction();
}

void ADS1299::sendCmd(uint8_t cmd) {
    spi_->beginTransaction(REG_SPI);
    digitalWrite(pins_.cs, LOW);
    spi_->transfer(cmd);
    delayMicroseconds(2);
    digitalWrite(pins_.cs, HIGH);
    spi_->endTransaction();
}
