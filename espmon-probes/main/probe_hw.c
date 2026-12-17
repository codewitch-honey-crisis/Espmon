#include "probe_hw.h"
#include <stdio.h>
#include <string.h>
#include "driver/gpio.h"
#include "esp_log.h"
#include "esp_rom_sys.h"
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"

static const char* TAG = "probe";

// Time for an internal pull (~45 kOhm) to swing a line with some board
// capacitance on it, with a wide margin.
#define PULL_SETTLE_US 2000
#define I2C_SPEED_HZ (100 * 1000)
#define I2C_TIMEOUT_MS 20

static void pin_input(int pin, bool pull_up, bool pull_down) {
    gpio_config_t c;
    memset(&c, 0, sizeof(c));
    c.pin_bit_mask = 1ULL << pin;
    c.mode = GPIO_MODE_INPUT;
    c.pull_up_en = pull_up ? GPIO_PULLUP_ENABLE : GPIO_PULLUP_DISABLE;
    c.pull_down_en = pull_down ? GPIO_PULLDOWN_ENABLE : GPIO_PULLDOWN_DISABLE;
    c.intr_type = GPIO_INTR_DISABLE;
    gpio_config(&c);
}

void probe_pin_release(int pin) {
    if (pin < 0 || !GPIO_IS_VALID_GPIO(pin)) return;
    pin_input(pin, false, false);
}

pin_state_t probe_pin_state(int pin) {
    if (!GPIO_IS_VALID_OUTPUT_GPIO(pin)) {
        // Input-only (ESP32 GPIO34..39): no internal pulls to test with.
        pin_input(pin, false, false);
        esp_rom_delay_us(PULL_SETTLE_US);
        return gpio_get_level((gpio_num_t)pin) ? PIN_READS_HIGH : PIN_READS_LOW;
    }
    pin_input(pin, true, false);
    esp_rom_delay_us(PULL_SETTLE_US);
    int up = gpio_get_level((gpio_num_t)pin);
    pin_input(pin, false, true);
    esp_rom_delay_us(PULL_SETTLE_US);
    int down = gpio_get_level((gpio_num_t)pin);
    probe_pin_release(pin);
    if (up && !down) return PIN_FLOATING;
    if (up && down) return PIN_HELD_HIGH;
    if (!up && !down) return PIN_HELD_LOW;
    return PIN_ODD;
}

const char* probe_pin_state_str(pin_state_t state) {
    switch (state) {
        case PIN_FLOATING: return "floating";
        case PIN_HELD_HIGH: return "held high";
        case PIN_HELD_LOW: return "held low";
        case PIN_ODD: return "odd";
        case PIN_READS_HIGH: return "reads high (no pulls)";
        case PIN_READS_LOW: return "reads low (no pulls)";
    }
    return "?";
}

void probe_pin_log(const int* pins, size_t count) {
    for (size_t i = 0; i < count; ++i) {
        ESP_LOGI(TAG, "GPIO%d: %s", pins[i], probe_pin_state_str(probe_pin_state(pins[i])));
    }
}

bool probe_i2c_open(probe_i2c_t* i2c, int sda, int scl, bool require_external_pullups) {
    memset(i2c, 0, sizeof(*i2c));
    i2c->sda = sda;
    i2c->scl = scl;
    // A line held low can't carry I2C; don't fight whatever holds it.
    pin_state_t s = probe_pin_state(sda), c = probe_pin_state(scl);
    ESP_LOGI(TAG, "I2C SDA GPIO%d %s, SCL GPIO%d %s", sda, probe_pin_state_str(s), scl, probe_pin_state_str(c));
    if (s == PIN_HELD_LOW || c == PIN_HELD_LOW) return false;
    if (require_external_pullups && !(s == PIN_HELD_HIGH && c == PIN_HELD_HIGH)) return false;
    i2c_master_bus_config_t cfg;
    memset(&cfg, 0, sizeof(cfg));
    cfg.i2c_port = -1; // any free controller
    cfg.sda_io_num = (gpio_num_t)sda;
    cfg.scl_io_num = (gpio_num_t)scl;
    cfg.clk_source = I2C_CLK_SRC_DEFAULT;
    cfg.glitch_ignore_cnt = 7;
    cfg.flags.enable_internal_pullup = 1;
    if (ESP_OK != i2c_new_master_bus(&cfg, &i2c->bus)) {
        i2c->bus = NULL;
        probe_pin_release(sda);
        probe_pin_release(scl);
        return false;
    }
    return true;
}

void probe_i2c_close(probe_i2c_t* i2c) {
    if (i2c->bus != NULL) {
        i2c_del_master_bus(i2c->bus);
        i2c->bus = NULL;
    }
    probe_pin_release(i2c->sda);
    probe_pin_release(i2c->scl);
}

bool probe_i2c_ack(probe_i2c_t* i2c, uint8_t address) {
    return i2c->bus != NULL && ESP_OK == i2c_master_probe(i2c->bus, address, I2C_TIMEOUT_MS);
}

static bool read_reg(probe_i2c_t* i2c, uint8_t address, const uint8_t* reg, size_t reg_len, uint8_t* out, size_t len) {
    if (i2c->bus == NULL) return false;
    i2c_device_config_t dev_cfg;
    memset(&dev_cfg, 0, sizeof(dev_cfg));
    dev_cfg.dev_addr_length = I2C_ADDR_BIT_LEN_7;
    dev_cfg.device_address = address;
    dev_cfg.scl_speed_hz = I2C_SPEED_HZ;
    i2c_master_dev_handle_t dev;
    if (ESP_OK != i2c_master_bus_add_device(i2c->bus, &dev_cfg, &dev)) return false;
    esp_err_t err = i2c_master_transmit_receive(dev, reg, reg_len, out, len, I2C_TIMEOUT_MS * 5);
    i2c_master_bus_rm_device(dev);
    return err == ESP_OK;
}

bool probe_i2c_read_reg8(probe_i2c_t* i2c, uint8_t address, uint8_t reg, uint8_t* out, size_t len) {
    return read_reg(i2c, address, &reg, 1, out, len);
}

bool probe_i2c_read_reg16(probe_i2c_t* i2c, uint8_t address, uint16_t reg, uint8_t* out, size_t len) {
    uint8_t r[2] = {(uint8_t)(reg >> 8), (uint8_t)reg};
    return read_reg(i2c, address, r, 2, out, len);
}

void probe_i2c_scan_log(probe_i2c_t* i2c) {
    char line[160];
    size_t n = 0;
    line[0] = 0;
    for (int a = 0x08; a < 0x78; ++a) {
        if (probe_i2c_ack(i2c, (uint8_t)a) && n < sizeof(line) - 6) {
            n += snprintf(line + n, sizeof(line) - n, " 0x%02X", a);
        }
    }
    ESP_LOGI(TAG, "I2C SDA%d/SCL%d answered:%s", i2c->sda, i2c->scl, n ? line : " nothing");
}

bool probe_gt911(probe_i2c_t* i2c, gt911_info_t* out) {
    // The GT911 latches 0x5D or 0x14 at reset, depending on its INT line.
    static const uint8_t addresses[] = {0x5D, 0x14};
    memset(out, 0, sizeof(*out));
    for (size_t i = 0; i < sizeof(addresses); ++i) {
        uint8_t a = addresses[i];
        if (!probe_i2c_ack(i2c, a)) continue;
        uint8_t id[4] = {0};
        uint8_t res[4] = {0};
        out->address = a;
        if (probe_i2c_read_reg16(i2c, a, 0x8140, id, sizeof(id))) {
            for (int j = 0; j < 4; ++j) out->product[j] = (id[j] >= 0x20 && id[j] < 0x7F) ? (char)id[j] : 0;
        }
        if (probe_i2c_read_reg16(i2c, a, 0x8048, res, sizeof(res))) {
            out->x_max = (uint16_t)(res[0] | (res[1] << 8));
            out->y_max = (uint16_t)(res[2] | (res[3] << 8));
        }
        ESP_LOGI(TAG, "GT911? at 0x%02X: product \"%s\", %ux%u", a, out->product, out->x_max, out->y_max);
        // Anything else at these addresses won't say "911".
        if (0 == strcmp(out->product, "911")) return true;
    }
    return false;
}

int probe_pin_sample_high(int pin, int count, uint32_t ms_apart) {
    pin_input(pin, false, false);
    int high = 0;
    for (int i = 0; i < count; ++i) {
        esp_rom_delay_us(ms_apart * 1000);
        high += gpio_get_level((gpio_num_t)pin) ? 1 : 0;
    }
    return high;
}

void probe_reset_pulse(int pin, uint32_t low_ms, uint32_t high_ms) {
    gpio_config_t c;
    memset(&c, 0, sizeof(c));
    c.pin_bit_mask = 1ULL << pin;
    c.mode = GPIO_MODE_OUTPUT;
    gpio_set_level((gpio_num_t)pin, 1);
    gpio_config(&c);
    gpio_set_level((gpio_num_t)pin, 0);
    vTaskDelay(pdMS_TO_TICKS(low_ms));
    gpio_set_level((gpio_num_t)pin, 1);
    vTaskDelay(pdMS_TO_TICKS(high_ms));
    // Left driven high: a reset line without a pull-up would otherwise drift back
    // into reset. The caller releases it once done with the device.
}
