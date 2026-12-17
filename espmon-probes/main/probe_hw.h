#ifndef PROBE_HW_H
#define PROBE_HW_H
// Hardware checks the per-chip rules (rules_<target>.c) are built from, from the
// gentlest up:
//   passive    pins read as inputs, with nothing but the chip's internal pulls
//   I2C        open drain at 100 kHz: only ever pulls a line low
//   active     a pin driven push-pull (probe_reset_pulse, the XPT2046 bit-bang)
// The rules use each level only when the ones below it couldn't decide, and
// everything a check touched is released again as a floating input.
#include <stdint.h>
#include <stdbool.h>
#include <stddef.h>
#include "driver/i2c_master.h"
#ifdef __cplusplus
extern "C" {
#endif

// What a pin does with nothing but the chip's internal pulls on it.
typedef enum {
    PIN_FLOATING,     // followed the internal pull-up and pull-down: nothing holds it
    PIN_HELD_HIGH,    // high under the pull-down too: an external pull-up or a driver
    PIN_HELD_LOW,     // low under the pull-up too: an external pull-down or a driver
    PIN_ODD,          // low under the pull-up and high under the pull-down
    PIN_READS_HIGH,   // input-only pin with no internal pulls (ESP32 34..39): just its level
    PIN_READS_LOW
} pin_state_t;

pin_state_t probe_pin_state(int pin);
const char* probe_pin_state_str(pin_state_t state);
// Floating input, no pulls: the state that disturbs the board least.
void probe_pin_release(int pin);
// Logs probe_pin_state() for each pin, for calibrating rules from a serial monitor.
void probe_pin_log(const int* pins, size_t count);

typedef struct {
    i2c_master_bus_handle_t bus;
    int sda;
    int scl;
} probe_i2c_t;

// Opens an I2C master on the pins (internal pull-ups on). False if a line is held
// low (nothing could answer) or the driver refused. With require_external_pullups,
// also false unless both lines already read held high under the internal pull-down:
// the passive sign of a real bus with its own pull-ups, checked before anything is
// driven. I2C is open drain, so even ungated it only ever pulls lines low.
bool probe_i2c_open(probe_i2c_t* i2c, int sda, int scl, bool require_external_pullups);
void probe_i2c_close(probe_i2c_t* i2c);
// An address-only write that the device acknowledged.
bool probe_i2c_ack(probe_i2c_t* i2c, uint8_t address);
bool probe_i2c_read_reg8(probe_i2c_t* i2c, uint8_t address, uint8_t reg, uint8_t* out, size_t len);
bool probe_i2c_read_reg16(probe_i2c_t* i2c, uint8_t address, uint16_t reg, uint8_t* out, size_t len);
// Logs every address 0x08..0x77 that acknowledges.
void probe_i2c_scan_log(probe_i2c_t* i2c);

// A Goodix GT911 touch controller: where it answered, its product id ("911")
// and the touch resolution its vendor configuration reports (0x8048..0x804B).
typedef struct {
    uint8_t address;
    char product[5];
    uint16_t x_max;
    uint16_t y_max;
} gt911_info_t;
bool probe_gt911(probe_i2c_t* i2c, gt911_info_t* out);

// Reads an input-only pin (or any pin, without pulls) count times, ms_apart apart,
// and returns how many times it read high. Passive.
int probe_pin_sample_high(int pin, int count, uint32_t ms_apart);

// ACTIVE (push-pull). Last resort only.
// Pulses an active-low reset line: low for low_ms, then high for high_ms. The pin
// is left driven high; call probe_pin_release() when done with the device.
void probe_reset_pulse(int pin, uint32_t low_ms, uint32_t high_ms);

#ifdef __cplusplus
}
#endif
#endif // PROBE_HW_H
