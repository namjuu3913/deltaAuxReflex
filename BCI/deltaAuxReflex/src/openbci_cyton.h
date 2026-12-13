#pragma once
#include <Arduino.h>
#include "ads1299.h"

// ============================================================================
// OpenBCI Cyton compatibility layer
//  - handles Cyton command strings (b, s, v, d, D, ~n, x...X, z...Z, 1-8, !-*, 0 - = p [ ], ?, c, V)
//  - applies channel settings to the ADS1299 registers
//  - assembles 33-byte Cyton packets
// Reference: https://docs.openbci.com/Cyton/CytonSDK/
// ============================================================================

namespace cyton {

constexpr int NUM_CH = 8;
constexpr int PACKET_SIZE = 33;
constexpr uint8_t START_BYTE = 0xA0;
constexpr uint8_t END_BYTE   = 0xC0;  // 0xC0 = the 6 aux bytes are accelerometer data (0 here)

struct ChannelSettings {
    bool powerDown;      // 0 = ON, 1 = OFF
    uint8_t gainCode;    // 0..6 -> 1, 2, 4, 6, 8, 12, 24
    uint8_t inputType;   // 0 NORMAL, 1 SHORTED, 2 BIAS_MEAS, 3 MVDD, 4 TEMP, 5 TESTSIG, 6 BIAS_DRP, 7 BIAS_DRN
    bool bias;           // included in BIAS derivation
    bool srb2;           // connect this channel's positive input (INxP) to SRB2 (Cyton style: electrode on N, reference on SRB2)
    bool srb1;           // connect all negative inputs (INxN) to SRB1 (global: if any is 1, MISC1.SRB1=1)
};

class Board {
public:
    // ads_present=false: state is tracked without register access (synthetic signal mode)
    void init(ADS1299* ads, SemaphoreHandle_t spi_mutex, bool ads_present);

    // handle a Cyton command string and return the board's response text
    String process(const String& cmds);

    bool streaming() const { return streaming_; }
    uint32_t sampleRateHz() const;
    float gainOf(int ch) const;
    const ChannelSettings& channel(int ch) const { return ch_[ch]; }
    String boardJson() const;  // WiFi Shield GET /board response

    // assemble a 33-byte packet from rx (27 ADS bytes: status 3 + 8ch x 3)
    void buildPacket(const uint8_t rx[27], uint8_t out[PACKET_SIZE]);

private:
    void setDefaults();
    void applyAll();               // write the whole current state to the ADS registers
    void setTestSignal(uint8_t mux, uint8_t config2);
    String handleChannelSet(const char* s);  // the middle 7 characters of "x1060110X"
    String registerDump();

    ADS1299* ads_ = nullptr;
    SemaphoreHandle_t mtx_ = nullptr;
    bool present_ = false;
    bool streaming_ = false;
    ChannelSettings ch_[NUM_CH]{};
    uint8_t rateCode_ = 6;     // ~6 = 250 Hz (Cyton default). BrainFlow WiFi sends ~4 (1000 Hz) on connect
    uint8_t config2_ = 0xC0;   // test signal off
    uint8_t sampleNum_ = 0;
};

}  // namespace cyton
