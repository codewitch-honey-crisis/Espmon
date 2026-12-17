// ESP32 boards: M5Stack Core2, Cheap Yellow Display 2432S028, Lilygo TTGO T1.
//
//   Core2  I2C on SDA21/SCL22: AXP192/AXP2101 power chip 0x34 (also FT6336 touch
//          0x38, BM8563 RTC 0x51, MPU6886 IMU 0x68). Nothing else here has I2C there.
//   CYD    No I2C. XPT2046 touch on its own pins (CLK25, MOSI32, MISO39, CS33).
//          GPIO35 is a bare header pin (input-only, no pulls), so it floats.
//   T1     Nothing that answers. Its button on GPIO35 has an external pull-up, so
//          35 always reads high. Chosen by elimination: the only ESP32 board left.
//
// Escalation (each step only when the ones before couldn't decide):
//   1. I2C on 21/22, only if both lines already show external pull-ups.
//   2. Passive: GPIO35 reading low even once rules out the T1, so it's the CYD.
//   3. I2C on 21/22 without the pull-up gate. On the CYD, 21 is the backlight
//      and 22 a header pin; on the T1 both are header pins.
//   4. ACTIVE: bit-bang the XPT2046 (25/32/33 driven; header pins on the T1).
//      A chip that's there gives steady mid-range conversions; an unconnected
//      GPIO39 reads a flat 0 or 4095.
//   5. Otherwise the T1.
#include "probe_rules.h"
#include "probe_hw.h"
#include "probe_protocol.h"
#include "driver/gpio.h"
#include "esp_log.h"
#include "esp_rom_sys.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"

#if !defined(BOARD_ID_M5STACK_CORE2) || !defined(BOARD_ID_CYD_2432S028) || !defined(BOARD_ID_TTGO_T1)
#error "boards.json no longer has a board these rules know; update rules_esp32.c"
#endif

static const char* TAG = "probe";

static bool is_core2(bool require_external_pullups) {
    probe_i2c_t i2c;
    if (!probe_i2c_open(&i2c, 21, 22, require_external_pullups)) return false;
    probe_i2c_scan_log(&i2c);
    // The power chip is what everything else on the Core2 hangs off, so it always answers.
    bool result = probe_i2c_ack(&i2c, 0x34);
    probe_i2c_close(&i2c);
    return result;
}

#define XPT_CLK 25
#define XPT_MOSI 32
#define XPT_MISO 39
#define XPT_CS 33

static void xpt_out(int pin, int level) {
    gpio_config_t c = {0};
    c.pin_bit_mask = 1ULL << pin;
    c.mode = GPIO_MODE_OUTPUT;
    gpio_set_level((gpio_num_t)pin, level);
    gpio_config(&c);
    gpio_set_level((gpio_num_t)pin, level);
}

// One 12-bit conversion: SPI mode 0, command then 16 clocks, result in bits 14..3.
static int xpt_read(uint8_t cmd) {
    gpio_set_level(XPT_CS, 0);
    esp_rom_delay_us(2);
    for (int i = 7; i >= 0; --i) {
        gpio_set_level(XPT_MOSI, (cmd >> i) & 1);
        esp_rom_delay_us(2);
        gpio_set_level(XPT_CLK, 1);
        esp_rom_delay_us(2);
        gpio_set_level(XPT_CLK, 0);
    }
    gpio_set_level(XPT_MOSI, 0);
    uint16_t raw = 0;
    for (int i = 0; i < 16; ++i) {
        esp_rom_delay_us(2);
        gpio_set_level(XPT_CLK, 1);
        esp_rom_delay_us(2);
        raw = (uint16_t)((raw << 1) | (gpio_get_level(XPT_MISO) & 1));
        gpio_set_level(XPT_CLK, 0);
    }
    gpio_set_level(XPT_CS, 1);
    return (raw >> 3) & 0xFFF;
}

// ACTIVE: drives 25, 32 and 33 push-pull.
static bool is_cyd_xpt2046(void) {
    xpt_out(XPT_CS, 1);
    xpt_out(XPT_CLK, 0);
    xpt_out(XPT_MOSI, 0);
    probe_pin_release(XPT_MISO);
    // TEMP0, single ended, reference and ADC kept on (0x87); then VBAT (0xA7).
    // Neither depends on the screen being touched.
    int tmin = 4096, tmax = -1;
    xpt_read(0x87); // the first conversion powers the reference up
    vTaskDelay(pdMS_TO_TICKS(2));
    for (int i = 0; i < 8; ++i) {
        int v = xpt_read(0x87);
        if (v < tmin) tmin = v;
        if (v > tmax) tmax = v;
    }
    int vbat = xpt_read(0xA7);
    xpt_read(0x80); // power down again
    probe_pin_release(XPT_CS);
    probe_pin_release(XPT_CLK);
    probe_pin_release(XPT_MOSI);
    ESP_LOGI(TAG, "XPT2046? temp0 %d..%d, vbat %d", tmin, tmax, vbat);
    // A steady reading that isn't a rail.
    return tmin > 64 && tmax < 4032 && (tmax - tmin) < 256;
}

int16_t probe_detect(void) {
    // Passive survey, logged for calibration (pull tests on output-capable pins,
    // plain reads on input-only 34..39). Never 16/17: on boards with PSRAM (the
    // Core2) they are its chip select and clock, and pulling CS low while the CPU
    // reads flash could select the PSRAM on the shared bus. Never 6..11 (flash).
    static const int pins[] = {0, 4, 5, 14, 15, 18, 19, 21, 22, 23, 25, 26, 27, 32, 33, 34, 35, 36, 39};
    probe_pin_log(pins, sizeof(pins) / sizeof(pins[0]));

    if (is_core2(true)) return BOARD_ID_M5STACK_CORE2;

    int high35 = probe_pin_sample_high(35, 32, 1);
    ESP_LOGI(TAG, "GPIO35 read high %d of 32 times", high35);
    if (high35 < 32) {
        // The T1's button pull-up never lets it go low (unless the button is held,
        // which a user flashing it isn't doing), so this isn't a T1. The Core2 can't
        // be ruled out passively, though: make sure before calling it a CYD.
        if (is_core2(false)) return BOARD_ID_M5STACK_CORE2;
        return BOARD_ID_CYD_2432S028;
    }

    if (is_core2(false)) return BOARD_ID_M5STACK_CORE2;
    ESP_LOGI(TAG, "Passive checks and I2C couldn't decide; trying the XPT2046 (active)");
    if (is_cyd_xpt2046()) return BOARD_ID_CYD_2432S028;
    return BOARD_ID_TTGO_T1;
}
