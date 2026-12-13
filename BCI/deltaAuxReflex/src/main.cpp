// ============================================================================
// ESP32-S3 + ADS1299  =  OpenBCI Cyton + WiFi Shield emulator
//
//  Connection flow from the PC (OpenBCI GUI / BrainFlow CYTON_WIFI_BOARD):
//    1. (optional) find the board with SSDP M-SEARCH
//    2. GET  /board          -> board info JSON
//    3. POST /tcp            -> {"ip","port",...}  the ESP32 opens a TCP connection to the PC
//    4. POST /command        -> {"command":"~4"}, {"command":"d"} ...
//    5. GET  /stream/start   -> 33-byte Cyton packets streamed over TCP
//    6. GET  /stream/stop
//
//  Without an ADS1299, synthetic EEG (10 Hz alpha + 60 Hz noise) is sent in the same format
// ============================================================================
#include <Arduino.h>
#include <WiFi.h>
#include <WiFiUdp.h>
#include <WebServer.h>
#include <esp_wifi.h>
#include <math.h>
#include "secrets.h"   // Wi-Fi SSID / password (not in git, see secrets.example.h)
#include "ads1299.h"
#include "openbci_cyton.h"

// ============================================================================
// [Network settings]
// ============================================================================
const char* WIFI_SSID     = WIFI_SSID_VALUE;      // src/secrets.h (not in git)
const char* WIFI_PASSWORD = WIFI_PASSWORD_VALUE;  // src/secrets.h (not in git)
const char* HOSTNAME      = "OpenBCI-ESP32";

// ============================================================================
// [ADS1299 pin map] Freenove ESP32-S3
// ============================================================================
static const ADS1299Pins ADS_PINS = {
    .cs = 10, .sclk = 12, .miso = 13, .mosi = 11,
    .drdy = 14, .reset = 21, .start = 47,
};

#define BOOT_BUTTON_PIN 0   // in synthetic mode, hold for a 25 Hz beta wave (testing)

// ============================================================================
// globals
// ============================================================================
static ADS1299 ads;
static cyton::Board board;
static bool ads_present = false;
static SemaphoreHandle_t spi_mutex;

struct Packet { uint8_t b[cyton::PACKET_SIZE]; };
static QueueHandle_t pkt_queue;

static WebServer http(80);
static WiFiUDP ssdp;
static WiFiClient tcp;

// HTTP handler (loop) -> passes the TCP connect request to NetworkTask
static volatile bool tcp_connect_req = false;
static volatile bool tcp_close_req = false;
static IPAddress tcp_ip;
static uint16_t tcp_port = 0;
static volatile bool tcp_connected = false;

// statistics (written only by SamplingTask, read by loop; 32-bit aligned, so atomic)
static uint32_t stat_bad_frames = 0, stat_drdy_timeouts = 0, stat_dropped = 0;

// ============================================================================
// synthetic EEG -> filled in ADS1299 raw format (27 bytes)
// ============================================================================
static void fillSynthetic(uint8_t rx[27], float t, bool panic) {
    rx[0] = 0xC0; rx[1] = 0; rx[2] = 0;
    for (int ch = 0; ch < cyton::NUM_CH; ch++) {
        float uv = 5.0f * sinf(2.0f * M_PI * 60.0f * t);  // 60 Hz mains noise
        if (panic) {
            uv += 50.0f * sinf(2.0f * M_PI * 25.0f * t + ch);
            uv += (float)((int32_t)(esp_random() % 200) - 100) * 0.15f;
        } else {
            uv += 15.0f * sinf(2.0f * M_PI * 10.0f * t + ch * 0.5f);
        }
        // uV -> counts (BrainFlow scale: 4.5V / (2^23-1) / gain)
        const float lsb_uv = 4.5f / 8388607.0f / board.gainOf(ch) * 1e6f;
        int32_t cnt = (int32_t)lroundf(uv / lsb_uv);
        uint8_t* p = &rx[3 + ch * 3];
        p[0] = (cnt >> 16) & 0xFF; p[1] = (cnt >> 8) & 0xFF; p[2] = cnt & 0xFF;
    }
}

// ============================================================================
// [Core 1] sampling task
//   with ADS: SPI read on every DRDY interrupt (ADS crystal clock)
//   without ADS: synthetic signal on the FreeRTOS tick (up to 1000 Hz)
// ============================================================================
void SamplingTask(void*) {
    if (ads_present) ads.attachDrdy(xTaskGetCurrentTaskHandle());

    TickType_t last_wake = xTaskGetTickCount();
    uint64_t synth_n = 0;
    uint8_t rx[27];
    Packet pkt;

    for (;;) {
        if (ads_present) {
            if (ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(100)) == 0) {
                if (board.streaming()) stat_drdy_timeouts++;
                continue;
            }
            xSemaphoreTake(spi_mutex, portMAX_DELAY);
            bool ok = ads.running() && ads.readRaw(rx);
            xSemaphoreGive(spi_mutex);
            if (!ok) { stat_bad_frames++; continue; }
        } else {
            const uint32_t hz = min<uint32_t>(board.sampleRateHz(), 1000);
            vTaskDelayUntil(&last_wake, pdMS_TO_TICKS(1000 / hz));
            fillSynthetic(rx, (float)((double)synth_n++ / hz), digitalRead(BOOT_BUTTON_PIN) == LOW);
        }

        if (!board.streaming()) continue;
        board.buildPacket(rx, pkt.b);
        if (xQueueSend(pkt_queue, &pkt, 0) != pdTRUE) stat_dropped++;
    }
}

// ============================================================================
// [Core 0] network task: TCP connection to the PC + batched packet sending
// ============================================================================
void NetworkTask(void*) {
    static uint8_t buf[cyton::PACKET_SIZE * 32];

    for (;;) {
        if (tcp_close_req) {
            tcp_close_req = false;
            tcp.stop();
            tcp_connected = false;
        }
        if (tcp_connect_req) {
            tcp_connect_req = false;
            tcp.stop();
            Serial.printf("[TCP] connecting to %s:%u\n", tcp_ip.toString().c_str(), tcp_port);
            if (tcp.connect(tcp_ip, tcp_port, 3000)) {
                tcp.setNoDelay(true);
                tcp_connected = true;
                Serial.println("[TCP] connected");
            } else {
                tcp_connected = false;
                Serial.println("[TCP] connect FAILED (check the PC firewall)");
            }
        }

        // wait up to 10 ms, then send all queued packets at once (~10 at a time at 1000 Hz)
        size_t n = 0;
        if (xQueueReceive(pkt_queue, buf, pdMS_TO_TICKS(10)) == pdTRUE) {
            n = 1;
            while (n < 32 && xQueueReceive(pkt_queue, buf + n * cyton::PACKET_SIZE, 0) == pdTRUE) n++;
        }
        if (n == 0) continue;

        if (tcp_connected) {
            if (!tcp.connected()) {
                tcp_connected = false;
                Serial.println("[TCP] disconnected");
                continue;
            }
            tcp.write(buf, n * cyton::PACKET_SIZE);
        }
    }
}

// ============================================================================
// simple JSON field extraction (only for the flat JSON BrainFlow sends)
// ============================================================================
static String jsonString(const String& body, const char* key) {
    int k = body.indexOf(String("\"") + key + "\"");
    if (k < 0) return "";
    int colon = body.indexOf(':', k);
    int q1 = body.indexOf('"', colon + 1);
    int q2 = body.indexOf('"', q1 + 1);
    if (colon < 0 || q1 < 0 || q2 < 0) return "";
    return body.substring(q1 + 1, q2);
}

static long jsonNumber(const String& body, const char* key) {
    int k = body.indexOf(String("\"") + key + "\"");
    if (k < 0) return -1;
    int colon = body.indexOf(':', k);
    if (colon < 0) return -1;
    return body.substring(colon + 1).toInt();
}

// ============================================================================
// HTTP handlers (OpenBCI WiFi Shield API)
// ============================================================================
static void sendJson(int code, const String& json) { http.send(code, "application/json", json); }

static void handleBoard() { sendJson(200, board.boardJson()); }

static void handleTcpPost() {
    const String body = http.arg("plain");
    const String ip = jsonString(body, "ip");
    const long port = jsonNumber(body, "port");
    IPAddress addr;
    if (!addr.fromString(ip) || port <= 0 || port > 65535) {
        sendJson(400, "{\"connected\":false,\"message\":\"bad ip/port\"}");
        return;
    }
    tcp_ip = addr;
    tcp_port = (uint16_t)port;
    tcp_connect_req = true;  // send the response first, connect from NetworkTask
    sendJson(200, String("{\"connected\":true,\"delimiter\":true,\"ip\":\"") + ip +
                  "\",\"output\":\"raw\",\"port\":" + port + ",\"latency\":10000}");
}

static void handleTcpDelete() {
    tcp_close_req = true;
    sendJson(200, "{\"connected\":false}");
}

static void handleCommand() {
    const String body = http.arg("plain");
    String cmd = jsonString(body, "command");
    if (cmd.isEmpty()) cmd = body;  // not JSON: treat the body itself as the command
    const String resp = board.process(cmd);
    Serial.printf("[CMD] '%s' -> %s\n", cmd.c_str(), resp.c_str());
    http.send(200, "text/plain", resp);
}

static void handleStreamStart() { board.process("b"); http.send(200, "text/plain", "Stream started"); }
static void handleStreamStop()  { board.process("s"); http.send(200, "text/plain", "Stream stopped"); }

static void handleAll() {
    sendJson(200, String("{\"board_connected\":true,\"heap\":") + ESP.getFreeHeap() +
                  ",\"ip\":\"" + WiFi.localIP().toString() + "\",\"mac\":\"" + WiFi.macAddress() +
                  "\",\"name\":\"" + HOSTNAME + "\",\"num_channels\":8,\"version\":\"v2.0.5\"" +
                  ",\"latency\":10000,\"ads1299\":" + (ads_present ? "true" : "false") + "}");
}

static void handleRoot() {
    http.send(200, "text/plain",
              String("OpenBCI Cyton WiFi emulator (ESP32-S3)\nADS1299: ") +
              (ads_present ? "present" : "NOT found (synthetic)") +
              "\nSample rate: " + board.sampleRateHz() + " Hz\nStreaming: " +
              (board.streaming() ? "yes" : "no") + "\nTCP: " + (tcp_connected ? "connected" : "no") + "\n");
}

// ============================================================================
// SSDP response (for OpenBCI GUI / BrainFlow discovery)
// BrainFlow reads exactly 250 bytes and looks for "LOCATION: http://<ip>" with a regex
// ============================================================================
static void ssdpLoop() {
    int len = ssdp.parsePacket();
    if (len <= 0) return;
    char req[512];
    int r = ssdp.read(req, sizeof(req) - 1);
    if (r <= 0) return;
    req[r] = 0;
    if (!strstr(req, "M-SEARCH")) return;
    if (!strstr(req, "urn:schemas-upnp-org:device:Basic:1") && !strstr(req, "ssdp:all")) return;

    char msg[251];
    int n = snprintf(msg, sizeof(msg),
                     "HTTP/1.1 200 OK\r\n"
                     "CACHE-CONTROL: max-age=120\r\n"
                     "EXT:\r\n"
                     "LOCATION: http://%s/description.xml\r\n"
                     "SERVER: Arduino/1.0 UPNP/1.1 %s/1.0\r\n"
                     "ST: urn:schemas-upnp-org:device:Basic:1\r\n"
                     "USN: uuid:openbci-%s\r\n\r\n",
                     WiFi.localIP().toString().c_str(), HOSTNAME, WiFi.macAddress().c_str());
    if (n < 0) return;
    if (n > 250) n = 250;
    memset(msg + n, ' ', 250 - n);  // pad to exactly 250 bytes

    ssdp.beginPacket(ssdp.remoteIP(), ssdp.remotePort());
    ssdp.write((const uint8_t*)msg, 250);
    ssdp.endPacket();
}

static void handleDescription() {
    http.send(200, "text/xml",
              String("<?xml version=\"1.0\"?><root xmlns=\"urn:schemas-upnp-org:device-1-0\">"
                     "<specVersion><major>1</major><minor>0</minor></specVersion><device>"
                     "<deviceType>urn:schemas-upnp-org:device:Basic:1</deviceType>"
                     "<friendlyName>") + HOSTNAME + "</friendlyName>"
                     "<manufacturer>OpenBCI</manufacturer><modelName>WiFi Shield</modelName>"
                     "</device></root>");
}

// ============================================================================
void setup() {
    Serial.begin(115200);
    delay(500);
    pinMode(BOOT_BUTTON_PIN, INPUT_PULLUP);

    spi_mutex = xSemaphoreCreateMutex();
    pkt_queue = xQueueCreate(512, sizeof(Packet));  // 33B x 512 ≈ 17KB, 0.5 s at 1000 Hz

    // ---- ADS1299 ----
    ads_present = ads.begin(ADS_PINS);
    Serial.printf("[ADS] Device ID: 0x%02X (expected 0x3E) -> %s\n", ads.deviceId(),
                  ads_present ? "OK" : "NOT found, synthetic EEG mode");
    board.init(&ads, spi_mutex, ads_present);

    // ---- Wi-Fi ----
    WiFi.mode(WIFI_STA);
    WiFi.setHostname(HOSTNAME);
    WiFi.begin(WIFI_SSID, WIFI_PASSWORD);
    Serial.print("Connecting to WiFi");
    while (WiFi.status() != WL_CONNECTED) { delay(200); Serial.print("."); }
    esp_wifi_set_ps(WIFI_PS_NONE);  // power saving off -> minimal latency/jitter
    Serial.printf("\nWiFi Connected! IP: %s\n", WiFi.localIP().toString().c_str());

    // ---- HTTP (WiFi Shield API) ----
    http.on("/", HTTP_GET, handleRoot);
    http.on("/board", HTTP_GET, handleBoard);
    http.on("/all", HTTP_GET, handleAll);
    http.on("/tcp", HTTP_POST, handleTcpPost);
    http.on("/tcp", HTTP_DELETE, handleTcpDelete);
    http.on("/command", HTTP_POST, handleCommand);
    http.on("/stream/start", HTTP_GET, handleStreamStart);
    http.on("/stream/stop", HTTP_GET, handleStreamStop);
    http.on("/description.xml", HTTP_GET, handleDescription);
    http.onNotFound([] { http.send(404, "text/plain", "Not found"); });
    http.begin();

    ssdp.beginMulticast(IPAddress(239, 255, 255, 250), 1900);

    xTaskCreatePinnedToCore(NetworkTask,  "NetTask",  4096, NULL, 2, NULL, 0);
    xTaskCreatePinnedToCore(SamplingTask, "SampTask", 4096, NULL, configMAX_PRIORITIES - 1, NULL, 1);

    Serial.println("Ready. OpenBCI GUI: Cyton -> WiFi -> Static IP = " + WiFi.localIP().toString());
    Serial.println("Cyton commands can be typed over Serial (e.g. ?  ~~  x1060110X)");
}

void loop() {
    http.handleClient();
    ssdpLoop();

    // serial debug: type Cyton commands directly
    static String line;
    while (Serial.available()) {
        char c = Serial.read();
        if (c == '\n' || c == '\r') {
            if (line.length()) { Serial.println(board.process(line)); line = ""; }
        } else {
            line += c;
        }
    }

    // status every 5 seconds
    static uint32_t last = 0;
    if (millis() - last > 5000) {
        last = millis();
        Serial.printf("[STAT] %s %luHz stream=%d tcp=%d bad=%lu drdy_to=%lu drop=%lu\n",
                      ads_present ? "ADS" : "SYN", board.sampleRateHz(), board.streaming(),
                      (int)tcp_connected, stat_bad_frames, stat_drdy_timeouts, stat_dropped);
    }
    delay(1);
}
