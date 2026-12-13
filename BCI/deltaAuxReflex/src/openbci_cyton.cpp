#include "openbci_cyton.h"

namespace cyton {

static const uint8_t GAINS[7] = {1, 2, 4, 6, 8, 12, 24};
static const uint16_t RATES[7] = {16000, 8000, 4000, 2000, 1000, 500, 250};
static const char* FW_VERSION = "v3.1.2";

// CONFIG2: [7:5]=110 fixed, [4]INT_CAL, [2]TEST_AMP, [1:0]TEST_FREQ
static constexpr uint8_t CONFIG2_OFF       = 0xC0;
static constexpr uint8_t CONFIG2_1X_SLOW   = 0xD0;  // 1x, fCLK/2^21 (~1Hz)
static constexpr uint8_t CONFIG2_1X_FAST   = 0xD1;  // 1x, fCLK/2^20 (~2Hz)
static constexpr uint8_t CONFIG2_2X_SLOW   = 0xD4;
static constexpr uint8_t CONFIG2_2X_FAST   = 0xD5;
static constexpr uint8_t CONFIG2_DC        = 0xD3;

static constexpr uint8_t MUX_NORMAL  = 0;
static constexpr uint8_t MUX_SHORTED = 1;
static constexpr uint8_t MUX_TESTSIG = 5;

void Board::init(ADS1299* ads, SemaphoreHandle_t spi_mutex, bool ads_present) {
    ads_ = ads;
    mtx_ = spi_mutex;
    present_ = ads_present;
    streaming_ = false;
    sampleNum_ = 0;
    setDefaults();

    if (present_) {
        xSemaphoreTake(mtx_, portMAX_DELAY);
        ads_->pause();
        // internal reference buffer + BIAS buffer on, BIASREF generated internally -> wait to settle
        ads_->writeReg(ADS1299::CONFIG3, 0xEC);
        delay(150);
        ads_->writeReg(ADS1299::LOFF, 0x00);
        ads_->writeReg(ADS1299::LOFF_SENSP, 0x00);
        ads_->writeReg(ADS1299::LOFF_SENSN, 0x00);
        ads_->writeReg(ADS1299::CONFIG4, 0x00);
        xSemaphoreGive(mtx_);
    }
    applyAll();
}

void Board::setDefaults() {
    // Cyton default: ON, gain 24, NORMAL, in BIAS, SRB2 connected, SRB1 unused ("060110")
    for (auto& c : ch_) c = {false, 6, MUX_NORMAL, true, true, false};
    config2_ = CONFIG2_OFF;
}

uint32_t Board::sampleRateHz() const { return RATES[rateCode_]; }
float Board::gainOf(int ch) const { return GAINS[ch_[ch].gainCode]; }

void Board::applyAll() {
    if (!present_) return;

    uint8_t biasP = 0, biasN = 0;
    bool srb1 = false;
    uint8_t chset[NUM_CH];
    for (int i = 0; i < NUM_CH; i++) {
        const auto& c = ch_[i];
        if (c.powerDown) {
            // disabled channel: power-down + input shorted, excluded from BIAS/SRB2
            chset[i] = 0x80 | (c.gainCode << 4) | MUX_SHORTED;
        } else {
            chset[i] = (c.gainCode << 4) | (c.srb2 ? 0x08 : 0) | (c.inputType & 0x07);
            if (c.bias) { biasP |= (1 << i); biasN |= (1 << i); }
        }
        srb1 |= c.srb1;
    }

    xSemaphoreTake(mtx_, portMAX_DELAY);
    const bool was_running = ads_->running();
    ads_->pause();
    ads_->writeReg(ADS1299::CONFIG1, 0x90 | rateCode_);  // Multiple readback + DR
    ads_->writeReg(ADS1299::CONFIG2, config2_);
    for (int i = 0; i < NUM_CH; i++) ads_->writeReg(ADS1299::CH1SET + i, chset[i]);
    ads_->writeReg(ADS1299::BIAS_SENSP, biasP);
    ads_->writeReg(ADS1299::BIAS_SENSN, srb1 ? 0x00 : biasN);  // with SRB1, the N side is the common reference
    ads_->writeReg(ADS1299::MISC1, srb1 ? 0x20 : 0x00);
    // conversion always keeps running (streaming is decided at the packet-sending stage)
    (void)was_running;
    ads_->resume();
    xSemaphoreGive(mtx_);
}

void Board::setTestSignal(uint8_t mux, uint8_t config2) {
    for (auto& c : ch_) c.inputType = mux;
    config2_ = config2;
    applyAll();
}

String Board::handleChannelSet(const char* s) {
    // s[0]=channel('1'-'8'), s[1]=POWER_DOWN, s[2]=GAIN, s[3]=INPUT, s[4]=BIAS, s[5]=SRB2, s[6]=SRB1
    int ch = s[0] - '1';
    if (ch < 0 || ch >= NUM_CH) return "Failure: invalid channel$$$";
    int pd = s[1] - '0', gain = s[2] - '0', input = s[3] - '0';
    int bias = s[4] - '0', srb2 = s[5] - '0', srb1 = s[6] - '0';
    if (pd < 0 || pd > 1 || gain < 0 || gain > 6 || input < 0 || input > 7 ||
        bias < 0 || bias > 1 || srb2 < 0 || srb2 > 1 || srb1 < 0 || srb1 > 1)
        return "Failure: too few chars$$$";
    ch_[ch] = {pd == 1, (uint8_t)gain, (uint8_t)input, bias == 1, srb2 == 1, srb1 == 1};
    applyAll();
    return String("Success: Channel set for ") + (ch + 1) + "$$$";
}

String Board::registerDump() {
    String out = "Board ADS Registers\n";
    if (!present_) return out + "ADS1299 not present (synthetic mode)$$$";
    static const char* names[ADS1299::NUM_REGS] = {
        "ID", "CONFIG1", "CONFIG2", "CONFIG3", "LOFF", "CH1SET", "CH2SET", "CH3SET",
        "CH4SET", "CH5SET", "CH6SET", "CH7SET", "CH8SET", "BIAS_SENSP", "BIAS_SENSN",
        "LOFF_SENSP", "LOFF_SENSN", "LOFF_FLIP", "LOFF_STATP", "LOFF_STATN", "GPIO",
        "MISC1", "MISC2", "CONFIG4"};
    xSemaphoreTake(mtx_, portMAX_DELAY);
    ads_->pause();
    char line[40];
    for (uint8_t r = 0; r < ADS1299::NUM_REGS; r++) {
        snprintf(line, sizeof(line), "%s, 0x%02X, 0x%02X\n", names[r], r, ads_->readReg(r));
        out += line;
    }
    ads_->resume();
    xSemaphoreGive(mtx_);
    return out + "$$$";
}

String Board::boardJson() const {
    String g;
    for (int i = 0; i < NUM_CH; i++) { if (i) g += ","; g += String((int)gainOf(i)); }
    return String("{\"board_connected\":true,\"board_type\":\"cyton\",\"gains\":[") + g +
           "],\"num_channels\":8}";
}

String Board::process(const String& cmds) {
    String resp;
    const int n = cmds.length();
    for (int i = 0; i < n; i++) {
        const char c = cmds[i];
        switch (c) {
            // ---- streaming ----
            case 'b': streaming_ = true;  resp += "Stream started$$$"; break;
            case 's': streaming_ = false; resp += "Stream stopped$$$"; break;

            // ---- reset / defaults ----
            case 'v':
                streaming_ = false;
                rateCode_ = 6;
                setDefaults();
                applyAll();
                resp += present_ ? "OpenBCI V3 8-16 channel\nOn Board ADS1299 Device ID: 0x3E\n"
                                 : "OpenBCI V3 8-16 channel\nOn Board ADS1299 Device ID: 0x00 (synthetic)\n";
                resp += String("LIS3DH Device ID: 0x00\nFirmware: ") + FW_VERSION + "\n$$$";
                break;
            case 'd': setDefaults(); applyAll(); resp += "updating channel settings to default$$$"; break;
            case 'D': resp += "060110$$$"; break;
            case 'V': resp += String(FW_VERSION) + "$$$"; break;
            case 'c': resp += "8$$$"; break;
            case 'C': resp += "no daisy to attach!8$$$"; break;
            case '?': resp += registerDump(); break;

            // ---- sample rate ~0..~6, ~~ query ----
            case '~': {
                if (i + 1 >= n) { resp += "Failure: no sample rate$$$"; break; }
                const char r = cmds[++i];
                if (r == '~') {
                    resp += String("Success: Sample rate is ") + sampleRateHz() + "Hz$$$";
                } else if (r >= '2' && r <= '6') {
                    rateCode_ = r - '0';
                    applyAll();
                    resp += String("Success: Sample rate is ") + sampleRateHz() + "Hz$$$";
                } else if (r == '0' || r == '1') {
                    resp += "Failure: 16k/8k not supported over WiFi$$$";
                } else {
                    resp += "Failure: invalid sample rate$$$";
                }
                break;
            }

            // ---- channel settings x CH PD GAIN INPUT BIAS SRB2 SRB1 X ----
            case 'x': {
                if (i + 8 < n && cmds[i + 8] == 'X') {
                    char buf[8];
                    for (int k = 0; k < 7; k++) buf[k] = cmds[i + 1 + k];
                    buf[7] = 0;
                    resp += handleChannelSet(buf);
                    i += 8;
                } else {
                    resp += "Failure: too few chars$$$";
                    i = n;
                }
                break;
            }

            // ---- lead-off z CH P N Z (not implemented: accepted and ignored) ----
            case 'z': {
                if (i + 4 < n && cmds[i + 4] == 'Z') {
                    resp += String("Success: Lead off set for ") + cmds[i + 1] + "$$$";
                    i += 4;
                } else {
                    resp += "Failure: too few chars$$$";
                    i = n;
                }
                break;
            }

            // ---- channel off 1-8 / on ! @ # $ % ^ & * ----
            case '1': case '2': case '3': case '4': case '5': case '6': case '7': case '8':
                ch_[c - '1'].powerDown = true; applyAll(); break;
            case '!': ch_[0].powerDown = false; applyAll(); break;
            case '@': ch_[1].powerDown = false; applyAll(); break;
            case '#': ch_[2].powerDown = false; applyAll(); break;
            case '$': ch_[3].powerDown = false; applyAll(); break;
            case '%': ch_[4].powerDown = false; applyAll(); break;
            case '^': ch_[5].powerDown = false; applyAll(); break;
            case '&': ch_[6].powerDown = false; applyAll(); break;
            case '*': ch_[7].powerDown = false; applyAll(); break;

            // ---- internal test signal ----
            case '0': setTestSignal(MUX_SHORTED, CONFIG2_OFF);     resp += "Success: Configured internal test signal.$$$"; break;
            case '-': setTestSignal(MUX_TESTSIG, CONFIG2_1X_SLOW); resp += "Success: Configured internal test signal.$$$"; break;
            case '=': setTestSignal(MUX_TESTSIG, CONFIG2_1X_FAST); resp += "Success: Configured internal test signal.$$$"; break;
            case 'p': setTestSignal(MUX_TESTSIG, CONFIG2_DC);      resp += "Success: Configured internal test signal.$$$"; break;
            case '[': setTestSignal(MUX_TESTSIG, CONFIG2_2X_SLOW); resp += "Success: Configured internal test signal.$$$"; break;
            case ']': setTestSignal(MUX_TESTSIG, CONFIG2_2X_FAST); resp += "Success: Configured internal test signal.$$$"; break;

            // newlines etc. are ignored, other unsupported commands are silently ignored too (same as a Cyton)
            default: break;
        }
    }
    return resp;
}

void Board::buildPacket(const uint8_t rx[27], uint8_t out[PACKET_SIZE]) {
    out[0] = START_BYTE;
    out[1] = sampleNum_++;
    memcpy(&out[2], &rx[3], 24);   // 8ch x 24-bit big-endian (without the 3 status bytes)
    memset(&out[26], 0, 6);        // aux (no accelerometer)
    out[32] = END_BYTE;
}

}  // namespace cyton
