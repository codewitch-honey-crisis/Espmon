#include "probe_serial.h"
#include <string.h>
#include "driver/uart.h"
#include "freertos/FreeRTOS.h"

bool probe_uart_init(size_t buffer_size) {
    uart_config_t cfg;
    memset(&cfg, 0, sizeof(cfg));
    cfg.baud_rate = 115200;
    cfg.data_bits = UART_DATA_8_BITS;
    cfg.parity = UART_PARITY_DISABLE;
    cfg.stop_bits = UART_STOP_BITS_1;
    cfg.flow_ctrl = UART_HW_FLOWCTRL_DISABLE;
    cfg.source_clk = UART_SCLK_DEFAULT;
    // The RX buffer must be larger than the hardware FIFO.
    if (buffer_size < 256) buffer_size = 256;
    if (ESP_OK != uart_driver_install(UART_NUM_0, buffer_size, 0, 0, NULL, 0)) return false;
    if (ESP_OK != uart_param_config(UART_NUM_0, &cfg)) return false;
    // UART0's default pins: whatever the bridge is wired to.
    uart_set_pin(UART_NUM_0, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE);
    return true;
}

int probe_uart_read(void* state) {
    (void)state;
    uint8_t b;
    return 1 == uart_read_bytes(UART_NUM_0, &b, 1, 0) ? b : -1;
}

int probe_uart_write(uint8_t value, void* state) {
    (void)state;
    return 1 == uart_write_bytes(UART_NUM_0, &value, 1) ? 1 : -1;
}

#if PROBE_HAS_USB_SERIAL_JTAG
#include "driver/usb_serial_jtag.h"

bool probe_usb_init(size_t buffer_size) {
    usb_serial_jtag_driver_config_t cfg;
    memset(&cfg, 0, sizeof(cfg));
    if (buffer_size < 256) buffer_size = 256;
    cfg.rx_buffer_size = buffer_size;
    cfg.tx_buffer_size = buffer_size;
    return ESP_OK == usb_serial_jtag_driver_install(&cfg);
}

int probe_usb_read(void* state) {
    (void)state;
    uint8_t b;
    return 1 == usb_serial_jtag_read_bytes(&b, 1, 0) ? b : -1;
}

int probe_usb_write(uint8_t value, void* state) {
    (void)state;
    // Short timeout: with nothing on the USB port, a write must not stall the loop.
    return 1 == usb_serial_jtag_write_bytes(&value, 1, pdMS_TO_TICKS(5)) ? 1 : -1;
}
#endif
