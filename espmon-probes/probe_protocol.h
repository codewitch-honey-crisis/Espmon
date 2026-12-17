#ifndef PROBE_PROTOCOL_H
#define PROBE_PROTOCOL_H
// The wire protocol between Espmon.Service and a probe firmware.
//
// A probe is a tiny firmware flashed only to find out which board it is running
// on. It talks over the same htcw_frame_arq framing as the Espmon firmware
// (115200 8N1 on UART0, and USB Serial/JTAG where the chip has it), so
// EspSerialSession can talk to it unchanged, and ROM/bootloader log spew on the
// port is simply skipped as non-frame bytes.
//
//   host   -> probe: PROBE_CMD, empty payload
//   probe  -> host : PROBE_CMD, PROBE_RESPONSE_SIZE bytes:
//                      [0..1] int16 little endian: board id from boards.json, 0 = unknown
//                      [2]    uint8: PROBE_PROTOCOL_VERSION
//
// The probe runs its detection once at boot, before it answers. The host keeps
// asking (the transport resends unacknowledged requests) until it gets a reply.
//
// PROBE_CMD is well away from interface.h's command_t values, so a probe can
// never be mistaken for Espmon firmware (or the other way round). Keep it in
// sync with ProbeProtocol in Espmon.Service/Controllers/ProbeEntry.cs.
#define PROBE_CMD 100
#define PROBE_PROTOCOL_VERSION 1
#define PROBE_RESPONSE_SIZE 3
#define PROBE_BOARD_UNKNOWN 0
#endif // PROBE_PROTOCOL_H
