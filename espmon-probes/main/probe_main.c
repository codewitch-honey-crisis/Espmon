// Espmon probe firmware: finds out which boards.json board it's running on and
// reports the board's id to Espmon.Service over htcw_frame_arq (see
// probe_protocol.h). The service flashes the real firmware for that board next.
#include <string.h>
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "esp_log.h"
#include "frame_arq.h"
#include "probe_protocol.h"
#include "probe_rules.h"
#include "probe_serial.h"

static const char* TAG = "probe";

// Requests carry no payload; this only has to hold anything else a host might
// send (an Espmon CMD_IDENT, say) without overflowing.
#define MAX_PAYLOAD 256
// Same as the Espmon firmware: resend an unacknowledged frame after this long.
#define ACK_TIMEOUT_MS 300
// And reset the frame numbering after this long without hearing anything, so a
// host that reconnects without the board rebooting can be heard again.
#define IDLE_RESET_MS 5000

typedef struct {
    frame_arq_t state;
    uint8_t read_buf[MAX_PAYLOAD + FRAME_ARQ_HEADER_LENGTH];
    uint8_t retain_buf[MAX_PAYLOAD + FRAME_ARQ_HEADER_LENGTH];
    frame_arq_handle_t handle;
    bool reply_pending;
    TickType_t last_send;
    TickType_t last_heard;
} port_t;

static port_t uart_port;
#if PROBE_HAS_USB_SERIAL_JTAG
static port_t usb_port;
#endif
static uint8_t response[PROBE_RESPONSE_SIZE];

static bool port_init(port_t* pt, frame_arq_read_callback_t rd, frame_arq_write_callback_t wr) {
    memset(pt, 0, sizeof(*pt));
    pt->handle = frame_arq_create_za(MAX_PAYLOAD, &pt->state, pt->read_buf, pt->retain_buf, rd, NULL, wr, NULL);
    pt->last_heard = xTaskGetTickCount();
    return pt->handle != NULL;
}

// Answers on the port a request came in on; the other port is left alone.
static void port_service(port_t* pt) {
    if (pt->handle == NULL) return;
    void* p;
    size_t len;
    TickType_t now = xTaskGetTickCount();
    int r = frame_arq_get(pt->handle, &p, &len);
    if (r == FRAME_ARQ_RESEND_NEEDED) {
        frame_arq_resend(pt->handle);
        pt->last_send = now;
    } else if (r > 0) {
        pt->last_heard = now;
        if (r == PROBE_CMD) pt->reply_pending = true;
        // Anything else (an Espmon host's ident, say) is acknowledged by the
        // transport and otherwise ignored.
    }
    if (pt->reply_pending && !frame_arq_awaiting_ack(pt->handle)) {
        if (FRAME_ARQ_SUCCESS == frame_arq_put(pt->handle, PROBE_CMD, response, sizeof(response))) {
            pt->last_send = now;
        }
        pt->reply_pending = false;
    }
    if (frame_arq_awaiting_ack(pt->handle) && (uint32_t)(now - pt->last_send) >= pdMS_TO_TICKS(ACK_TIMEOUT_MS)) {
        frame_arq_resend(pt->handle);
        pt->last_send = now;
    }
    if ((uint32_t)(now - pt->last_heard) >= pdMS_TO_TICKS(IDLE_RESET_MS)) {
        frame_arq_reset(pt->handle);
        pt->reply_pending = false;
        pt->last_heard = now;
    }
}

void app_main(void) {
    // Serial first, so requests that arrive while detecting are buffered, not lost.
    bool uart_ok = probe_uart_init(1024) && port_init(&uart_port, probe_uart_read, probe_uart_write);
#if PROBE_HAS_USB_SERIAL_JTAG
    bool usb_ok = probe_usb_init(1024) && port_init(&usb_port, probe_usb_read, probe_usb_write);
#else
    bool usb_ok = false;
#endif
    ESP_LOGI(TAG, "Espmon probe (%s), protocol %d. UART0 %s, USB %s", CONFIG_IDF_TARGET, PROBE_PROTOCOL_VERSION,
             uart_ok ? "ok" : "FAILED", usb_ok ? "ok" : "n/a");

    int16_t id = probe_detect();
    ESP_LOGI(TAG, "Board id: %d%s", id, id == PROBE_BOARD_UNKNOWN ? " (unknown)" : "");
    response[0] = (uint8_t)(id & 0xFF);
    response[1] = (uint8_t)((uint16_t)id >> 8);
    response[2] = PROBE_PROTOCOL_VERSION;

    // From here on the ports carry frames. Log lines written in the middle of
    // one would corrupt it (the transport recovers, but slowly), so go quiet.
    esp_log_level_set("*", ESP_LOG_NONE);
    while (1) {
        port_service(&uart_port);
#if PROBE_HAS_USB_SERIAL_JTAG
        port_service(&usb_port);
#endif
        vTaskDelay(1);
    }
}
