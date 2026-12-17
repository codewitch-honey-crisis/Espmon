// ESP32-S3 boards: Matouch Parallel 3.5", 4", 4.3", 7", and the Waveshare 4.3" devkit.
//
//   Matouch 3.5"   FT6x36 touch at 0x38 on SDA38/SCL39. Its i8080 LCD bus is
//                  bidirectional (data on 3..16, 21, 47; read strobe on 48), so
//                  nothing is driven on those pins until this board is ruled out.
//   Matouch 4/4.3/7  GT911 touch on SDA17/SCL18, reset on GPIO38. All three are
//                  wired the same; the touch resolution in the GT911's vendor
//                  configuration (0x8048) tells them apart:
//                    480x480 -> 4", 480x272 or 800x480 -> 4.3", 1024x600 -> 7".
//   Waveshare 4.3" CH422G I/O expander on SDA8/SCL9 (it answers at 0x24 and
//                  0x38; the GT911 sits behind it and may still be held in reset).
//
// Escalation (each step only when the ones before couldn't decide):
//   1. I2C on 38/39 then 17/18, each only if both lines already show external
//      pull-ups.
//   2. The same buses without the pull-up gate, then 8/9. On every board but the
//      3.5", these pins are touch reset, RGB panel inputs, or the touch bus itself;
//      8/9 (data lines on the 3.5") are only used once the 3.5" is ruled out.
//   3. ACTIVE: reset the GT911 on GPIO38 (driven push-pull) and look again.
// Pins 26..37 (flash/octal PSRAM) and 19/20 (USB) are never touched.
#include "probe_rules.h"
#include "probe_hw.h"
#include "probe_protocol.h"
#include "esp_log.h"

#if !defined(BOARD_ID_MATOUCH_PARALLEL_35) || !defined(BOARD_ID_MATOUCH_PARALLEL_4) || \
    !defined(BOARD_ID_MATOUCH_PARALLEL_43) || !defined(BOARD_ID_MATOUCH_PARALLEL_7) || \
    !defined(BOARD_ID_WAVESHARE_ESP32S3_DEVKIT_43)
#error "boards.json no longer has a board these rules know; update rules_esp32s3.c"
#endif

static const char* TAG = "probe";

static bool is_matouch_35(bool gated) {
    probe_i2c_t i2c;
    if (!probe_i2c_open(&i2c, 38, 39, gated)) return false;
    probe_i2c_scan_log(&i2c);
    bool result = probe_i2c_ack(&i2c, 0x38);
    probe_i2c_close(&i2c);
    return result;
}

// Looks for a GT911 on the Matouch touch bus. Returns true if one answered, with
// *id the board it means (PROBE_BOARD_UNKNOWN for a resolution we don't know).
static bool matouch_rgb(bool gated, int16_t* id) {
    *id = PROBE_BOARD_UNKNOWN;
    probe_i2c_t i2c;
    if (!probe_i2c_open(&i2c, 17, 18, gated)) return false;
    probe_i2c_scan_log(&i2c);
    gt911_info_t gt;
    bool found = probe_gt911(&i2c, &gt);
    probe_i2c_close(&i2c);
    if (!found) return false;
    uint16_t a = gt.x_max > gt.y_max ? gt.x_max : gt.y_max;
    uint16_t b = gt.x_max > gt.y_max ? gt.y_max : gt.x_max;
    if (a == 480 && b == 480) *id = BOARD_ID_MATOUCH_PARALLEL_4;
    else if ((a == 480 && b == 272) || (a == 800 && b == 480)) *id = BOARD_ID_MATOUCH_PARALLEL_43;
    else if (a == 1024 && b == 600) *id = BOARD_ID_MATOUCH_PARALLEL_7;
    else ESP_LOGW(TAG, "GT911 reports %ux%u, which no Matouch board here has", gt.x_max, gt.y_max);
    return true;
}

static bool is_waveshare_43(bool gated) {
    probe_i2c_t i2c;
    if (!probe_i2c_open(&i2c, 8, 9, gated)) return false;
    probe_i2c_scan_log(&i2c);
    bool result = probe_i2c_ack(&i2c, 0x24) || probe_i2c_ack(&i2c, 0x38);
    probe_i2c_close(&i2c);
    return result;
}

int16_t probe_detect(void) {
    // Passive survey, logged for calibration. Only pins no candidate uses as a
    // bidirectional bus (48 is left out: it's the 3.5"'s LCD read strobe).
    static const int pins[] = {0, 1, 2, 8, 9, 17, 18, 38, 39, 40, 41, 42, 45, 46};
    probe_pin_log(pins, sizeof(pins) / sizeof(pins[0]));

    int16_t id;
    // Gated pass. 8/9 are left out: on the 3.5" they're LCD data lines, and a
    // gated miss on 38/39 doesn't rule the 3.5" out.
    if (is_matouch_35(true)) return BOARD_ID_MATOUCH_PARALLEL_35;
    if (matouch_rgb(true, &id)) return id;
    ESP_LOGI(TAG, "No bus with external pull-ups answered; trying without the gate");
    if (is_matouch_35(false)) return BOARD_ID_MATOUCH_PARALLEL_35;
    // The 3.5" is ruled out from here on.
    if (matouch_rgb(false, &id)) return id;
    if (is_waveshare_43(false)) return BOARD_ID_WAVESHARE_ESP32S3_DEVKIT_43;

    // A Matouch GT911 that didn't answer may be stuck in reset, or have been
    // disturbed by the 38/39 check (38 is its reset line). The 3.5" is ruled
    // out by now, so it's safe to drive 38.
    ESP_LOGI(TAG, "Nothing answered; resetting a GT911 on GPIO38 (active)");
    probe_reset_pulse(38, 20, 100);
    bool found = matouch_rgb(false, &id);
    probe_pin_release(38);
    if (found) return id;
    return PROBE_BOARD_UNKNOWN;
}
