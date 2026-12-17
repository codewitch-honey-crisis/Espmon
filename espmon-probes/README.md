# Espmon probes

Tiny firmware images that find out which `boards.json` board they're running on.
They're what's behind **Autodetect** on Espmon's flash panel:

1. The service finds the chip with esptool (`esp32`, `esp32s3`, `esp32p4`).
2. It flashes that chip's probe from `probes.zip`.
3. The probe runs its checks once at boot and reports the board's `id` over the
   same `htcw_frame_arq` link the Espmon firmware uses (see `probe_protocol.h`).
4. The service flashes the firmware for that board, all in the same request.

If the probe can't tell (it reports 0), the flash stops with a message and the user
picks the board from the list as before. The probe is left on the device until then.

## Layout

```
espmon-probes/
├── probe_protocol.h        wire protocol (PROBE_CMD 100); mirrored in Espmon.Service ProbeEntry.cs
├── probes.json             chips with a probe, and their flash offsets (copied to firmware/)
├── build_probes.ps1        builds every target and writes firmware/probes.zip + probes.json
├── main/                   shared sources
│   ├── probe_main.c        serial + ARQ loop, answers PROBE_CMD
│   ├── probe_hw.c/.h       pin pull tests, I2C, GT911, reset pulse
│   ├── rules_<target>.c    the detection rules for each chip
│   └── board_ids.h         generated from espmon-esp32/boards.json by build_probes.ps1
└── targets/<target>/       one ESP-IDF project per chip (CMakeLists, sdkconfig.defaults)
```

## Building

The probes are a separate build from the Espmon firmware, so changing them never
rebuilds the firmware (which would change its build stamp and trigger automatic
upgrades on every device).

```powershell
.\build-probes.ps1                 # from the repo root: builds only if inputs changed
.\espmon-probes\build_probes.ps1   # always builds
```

Espmon.Service runs `build-probes.ps1` as part of its build (`-p:SkipProbeBuild=true`
to skip) and embeds `firmware\probes.zip` and `probes.json` when they exist. Without
them the service still builds; the app just doesn't offer Autodetect.

To work on one probe by hand: `idf.py -C targets\esp32s3 build flash monitor`.
Run `build_probes.ps1` once first so `main\board_ids.h` is current.

## How the rules escalate

Each check is used only when the gentler ones couldn't decide:

1. **Passive.** Pins are read as inputs with only the chip's internal pulls
   (pull-up, then pull-down): floating, held high, or held low. ADC reads.
2. **I2C, gated.** Only on pin pairs where both lines already read held high
   (external pull-ups, so it's very likely a real bus). I2C is open drain: it only
   ever pulls a line low.
3. **I2C, ungated.** The same candidate buses, in an order that never touches a
   board's bidirectional LCD bus until that board has been ruled out.
4. **Active.** A pin driven push-pull: the GT911 reset pulse (S3), the XPT2046
   bit-bang (ESP32). Only when everything above came up empty.

| Chip | Board | What identifies it |
|---|---|---|
| ESP32 | M5Stack Core2 | power chip at 0x34 on SDA21/SCL22 |
| ESP32 | CYD 2432S028 | GPIO35 floats (reads low at least once); else the XPT2046 answers (active) |
| ESP32 | TTGO T1 | elimination (GPIO35 has the button's pull-up) |
| S3 | Matouch 3.5" | FT6x36 at 0x38 on SDA38/SCL39 (checked first) |
| S3 | Matouch 4" / 4.3" / 7" | GT911 on SDA17/SCL18; its configured resolution 480x480 / 480x272 or 800x480 / 1024x600 |
| S3 | Waveshare 4.3" | CH422G expander at 0x24 or 0x38 on SDA8/SCL9 |
| P4 | Smart 86 Box | the only P4 board: nothing is checked, only logged |

Every probe logs what it saw (pin states, I2C scans, GT911 registers) to UART0 at
boot, before it goes quiet to serve frames. Open a serial monitor at 115200 to see it.
The separate `espmon-dump` PlatformIO project prints the same readings, and more,
without the detection logic; use it to calibrate the rules on real boards.

## Adding a board

Add it to `espmon-esp32/boards.json` as usual, then teach `rules_<target>.c` how
to tell it apart from the other boards on the same chip. Each rules file has an
`#error` that names the board ids it expects, so a renamed slug fails the build
instead of silently detecting nothing. A new chip needs a `targets/<target>`
folder, a `rules_<target>.c`, and an entry in `probes.json`.
