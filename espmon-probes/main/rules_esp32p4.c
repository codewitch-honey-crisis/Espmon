// ESP32-P4 boards: Waveshare Smart 86 Box (the only one).
//
// With one candidate there's nothing to decide, so nothing is driven: the probe
// only logs a passive survey of the touch bus pins (GT911 on SDA7/SCL8) for
// calibration. Add checks here, escalating as in the other rules, when a second
// P4 board is added to boards.json.
#include "probe_rules.h"
#include "probe_hw.h"
#include "probe_protocol.h"

#if !defined(BOARD_ID_WAVESHARE_SMART_86_BOX)
#error "boards.json no longer has a board these rules know; update rules_esp32p4.c"
#endif

int16_t probe_detect(void) {
    static const int pins[] = {7, 8, 26, 27};
    probe_pin_log(pins, sizeof(pins) / sizeof(pins[0]));
    return BOARD_ID_WAVESHARE_SMART_86_BOX;
}
