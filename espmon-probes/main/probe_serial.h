#ifndef PROBE_SERIAL_H
#define PROBE_SERIAL_H
#include <stdint.h>
#include <stdbool.h>
#include <stddef.h>
#include "soc/soc_caps.h"
#ifdef __cplusplus
extern "C" {
#endif
// UART0, the port a USB-UART bridge (CH340, CP210x, ...) is wired to.
bool probe_uart_init(size_t buffer_size);
int probe_uart_read(void* state);
int probe_uart_write(uint8_t value, void* state);
#if SOC_USB_SERIAL_JTAG_SUPPORTED
#define PROBE_HAS_USB_SERIAL_JTAG 1
// The chip's own USB port, on boards wired to it instead of (or as well as) a bridge.
bool probe_usb_init(size_t buffer_size);
int probe_usb_read(void* state);
int probe_usb_write(uint8_t value, void* state);
#endif
#ifdef __cplusplus
}
#endif
#endif // PROBE_SERIAL_H
