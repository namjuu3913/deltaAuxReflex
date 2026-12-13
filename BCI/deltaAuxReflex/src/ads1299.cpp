#include "ads1299.h"

// 레지스터 접근: 멀티바이트 명령 디코드 4 tCLK(~2us @2.048MHz) 확보를 위해 1MHz
static const SPISettings REG_SPI(1000000, MSBFIRST, SPI_MODE1);
// RDATAC 데이터 읽기: 27바이트 @4MHz ≈ 54us (1000SPS 주기 1ms 대비 여유)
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

    // 전원 안정 + tPOR(2^18 tCLK ≈ 128ms) 대기
    delay(150);

    // 하드웨어 리셋: LOW >= 2 tCLK, 이후 18 tCLK 대기
    digitalWrite(pins_.reset, LOW);
    delayMicroseconds(10);
    digitalWrite(pins_.reset, HIGH);
    delay(1);

    if (!spi_) {
        spi_ = new SPIClass(FSPI);
        spi_->begin(pins_.sclk, pins_.miso, pins_.mosi, -1);  // CS는 수동 제어
    }

    // 리셋 직후 RDATAC 모드라서 레지스터 접근 전에 SDATAC 필수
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
    delayMicroseconds(2);  // 마지막 SCLK 이후 CS 해제까지 4 tCLK
    digitalWrite(pins_.cs, HIGH);
    spi_->endTransaction();

    return (rx[0] >> 4) == 0xC;  // 상태 워드 상위 4bit는 항상 1100
}

uint8_t ADS1299::readReg(uint8_t reg) {
    spi_->beginTransaction(REG_SPI);
    digitalWrite(pins_.cs, LOW);
    spi_->transfer(RREG | reg);
    spi_->transfer(0x00);  // 읽을 레지스터 수 - 1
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
    spi_->transfer(0x00);  // 쓸 레지스터 수 - 1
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
