# Espmon 5

This is a fully programmable hardware monitor application that can display things like frame rates, and CPU temperatures (if CoreTemp is installed) or other hardware metrics on attached/supported ESP32s.

It currently supports windows 10/11 on the PC side. In terms of ESP32 kits, the following are supported:

- Makerfabs/Matouch ESP Parellel Display models in 3.5, 4 and 4.3 inch models
- Lilygo "TTGO" T1 Display v1.1 
- Cheap Yellow Display 2432S028
- M5 Stack Core2

It allows you to use a programmable query system to collect and transform data, even allowing you to create histories of arbitrary values over a particular time period, so you can for example keep tabs on the hottest your CPU has been over the past hour.

You can have 4 arbitrary values per screen, and the screens are divided into two categories of value. Each device can flip through available screens using a touch screen or attached button (assuming the kit has one or the other)

You can run as many attached ESP32s with independent screens as you like, and each one can have its own set of screens you can flip through by manipulating it as above.

The application allows you to flash the devices straight from the application.

The monitoring runs in the Espmon service, which starts with Windows, so your devices show data as soon as Windows boots, whether or not anyone runs the application. The application is how you edit screens, set up devices and flash them. It talks to the service, and needs the service running: if it isn't, the application tells you and offers to start it (this asks for administrator rights).

To install, run Installer.exe and pick a folder. It installs the application and the service, sets the service to start automatically and starts it, and can create shortcuts. If you're upgrading from a version that kept your screens and devices in your user profile, the installer offers to copy them over. To remove Espmon, run Uninstall.exe from the install folder. It removes the service, the application, your screens and devices, and the shortcuts, so export any screens you want to keep first.

Your screens and devices live in the `data` folder inside the install folder. Reinstalling or upgrading keeps that folder.

Note that installing [Core Temp](https://www.alcpu.com/CoreTemp/) is highly recommended so that this software can read your temperature information. It contains the necessary driver for Windows now that winring0 is no longer viable.

### ⚠️ Windows SmartScreen warning

When you run the installer, Windows may show "Windows protected your PC." This happens because the installer isn't code-signed yet, so it has no established reputation with Microsoft — not because it contains anything harmful. This is a fully open-source project; you can inspect or build the source yourself.
To proceed: click More info, then Run anyway.

(Optional) You can verify the download matches the official release by checking its SHA-256 hash against the value published on the [Releases page].

### Premade Screens

Included in the root of this repository is a file called `espmon.screens.json`
This includes 3 screens for monitoring common items. 
It can be downloadad and then imported via the Open button in the Screens section.

### Editing while someone else has Espmon open

Several copies of the application can be open at once, for example on two user accounts. Edits are live: your devices update as you type. To keep two people from typing over each other:

- The first change you make to a screen or a device locks it for you. Anyone else who has it open sees a banner saying who is editing it, and can't change it until you're done.
- Changes are saved as you type, as long as every field is valid. While a field is invalid, nothing is saved, the editor says what's wrong, and you keep the lock until you fix it or click **Discard changes**.
- After 10 seconds without typing, with everything valid, the lock is released.
- Closing the application, or the application crashing, releases its locks.

### To build:
- you need Visual Studio 2026 (C# and C++)
- you need a recent copy of python installed and in your path.
- You need the ESP-IDF 5.x Installed

Open `Espmon.slnx` in Visual Studio, right click on the Installer project, and click Publish to create a distribution (Installer.exe in the solution folder). See [Developer notes](#developer-notes) for details.

![Espmon 4 Application](espmon4app.jpg)
![Espmon 4 Firmware](espmon4.jpg)

# Hardware Monitor Query Language — Reference

A query is a small expression that selects some hardware sensors and (optionally) crunches
the numbers. This guide is for people *writing* queries, like the ones in a `.screen.json`
file.

---

## 1. The one thing to know first

**Every query produces a *list* of values, and every value carries a number plus a unit.**

A regex like `'^/.+/gpu/[0-9]+/temperature$'` might select four GPU temperature sensors, so
it evaluates to a list of four numbers. Functions like `avg(...)` or `max(...)` boil a list
down to a single number. Arithmetic (`+`, `-`, `*`, `/`) transforms each number in the list.

So most real queries follow the shape:

```
reduce( select )        e.g.  avg('^/.+/gpu/[0-9]+/load$')
```

---

## 2. Selecting sensors

There are two ways to point at sensors.

### Paths — pick one exact sensor

Start with `/` and write the full path. A path runs until the first space or `)`.

```
/coretemp/cpu/0/core/0/load
```

### Regex matches — pick a whole set

Wrap a regular expression in single quotes. It's matched against sensor paths, and every
sensor whose path matches comes back in the list. This is the workhorse for grabbing "all
cores" or "all GPUs."

```
'^/coretemp/cpu/[0-9]+/core/[0-9]+/load$'
```

Notes on the regex flavor:

- **Case-sensitive**, and `^` / `$` anchor the start and end of the whole path.
- To include a literal single quote inside the pattern, escape it as `\'`.
- Character classes work as usual: `[a-z]`, `[0-9]`, etc. (A `'` inside `[...]` is treated
  as a literal, not the end of the pattern.)
- Capturing groups aren't needed here — you're matching, not extracting — so don't worry
  about `(...)` behavior.

---

## 3. Numbers

Plain numeric literals, with optional sign, decimals, and exponent:

```
100      3.14      -5      1e3      2.5e-2
```

A number is just a one-element list.

> **Heads-up:** a leading `-` only makes a *number* negative. There is no "negate this whole
> expression" operator — a `-` sitting between two things is always subtraction. So you can
> write `-5`, but not `-avg(...)`.

---

## 4. Units

Attach a unit by writing letters (or symbols like `%`) right after a value:

```
90C        100%        avg('^/.+/gpu/[0-9]+/power$')W
```

A unit is a run of characters that stops at the first digit, space, operator, comma,
parenthesis, or quote.

**Units are just labels — attaching one does not convert the value.** They do, however,
affect a few things:

- On `+` / `-`, if both sides share a unit the result keeps it; if they differ, the result's
  unit is cleared.
- `avg`, `sum`, `min`, `max` keep the unit only if *all* the inputs agree on one.
- `past` reads its first argument's unit as a *time unit* (see below).

---

## 5. Functions

All functions are called with parentheses and operate on a list.

| Function | What it does | Result |
|---|---|---|
| `count(x)` | how many values are in `x` | single number |
| `first(x)` | the first value | single value |
| `last(x)` | the last value | single value |
| `avg(x)` | average of the values | single number |
| `sum(x)` | total of the values | single number |
| `min(x)` | smallest value | single number |
| `max(x)` | largest value | single number |
| `round(x)` | round **each** value to a whole number | list (same size) |
| `round1(x)` | round **each** value to 1 decimal place | list (same size) |
| `past(period, x)` | look back in time — track `x` over the last `period` | historical list |
| `alt(primary, fallback)` | choose the primary unless empty or all NaN, otherwise choose the fallback | list |

A few details:

- `avg / sum / min / max` collapse a list to one number. `round / round1` keep the list the
  same length, rounding element by element.
- `round` / `round1` on an *empty* list return `NaN`.
- Argument counts are checked: too few or too many arguments is an error, and so is a
  trailing comma like `avg(x,)`.
- The only names the parser recognizes are the functions above. A bare word that isn't one
  of them (and isn't followed by `(`) is an error — there are no variables.

### `past` and time units

`past(period, x)` returns the values `x` had over a recent time window. The **first
argument's unit sets the time scale**:

| Unit you write | Meaning |
|---|---|
| `day`, `d` | days |
| `hr`, `hour`, `h` | hours |
| `min`, `m`, or **no unit** | minutes (this is the default) |
| `sec`, `s` | seconds |
| `milli`, `ms` | milliseconds |

```
past(5min, avg('^/coretemp/cpu/[0-9]+/core/[0-9]+/load$'))
past(1hr,  max('^/.+/gpu/[0-9]+/temperature$'))
```

---

## 6. Operators and precedence

Four binary operators, listed from **loosest** to **tightest** binding:

1. `|`        — union (loosest, and left-associative)
2. `+`  `-`   — add / subtract
3. `*`  `/`   — multiply / divide

Union binds loosest, just like alternation in a regex, so `a + b | c` means
`(a + b) | c`, and `a + b * c` still means `a + (b * c)`. Being left-associative,
`a | b | c` groups as `(a | b) | c`. Use parentheses whenever you want to be sure.

### How arithmetic works (important)

For `+`, `-`, `*`, `/`, the **right-hand side must evaluate to exactly one value.** The
operation is then applied to *each* value on the left. So the natural pattern is:

```
<a whole set>   <op>   <a single value>
```

where the single value is a literal or an aggregate like `max(...)`. If the right side
produces zero or several values, the query errors out at evaluation time.

```
'^/coretemp/cpu/[0-9]+/core/[0-9]+/load$' / 100      # scale every core's load
max('^/.+/gpu/[0-9]+/temperature$') - 20C            # max GPU temp minus 20
avg('^/coretemp/cpu/[0-9]+/core/[0-9]+/load$') * 2
```

Unit behavior:

- `+` / `-`: keep the unit if both sides match, otherwise clear it.
- `*` / `/`: the unit is always cleared.

### Union `|`

`a | b` combines the two selections into one list — handy for grabbing, say, CPU and GPU
temps together before reducing them:

```
max('^/coretemp/cpu/[0-9]+/core/[0-9]+/temperature$' | '^/.+/gpu/[0-9]+/temperature$')
```

The result keeps a unit only if both sides share one.

---

## 7. Worked examples (from a real screen config)

**Average CPU load across all cores, rounded to a whole number:**

```
round(avg('^/coretemp/cpu/[0-9]+/core/[0-9]+/load$'))
```

Reading it inside-out: the regex selects every core's load → `avg` averages them into one
number → `round` drops the decimals.

**Hottest core temperature, rounded:**

```
round(max('^/coretemp/cpu/[0-9]+/core/[0-9]+/temperature$'))
```

**The lowest Tjmax across cores** (useful as a max-scale for a gauge):

```
min('^/coretemp/cpu/[0-9]+/tjmax$')
```

**Average GPU load:**

```
round(avg('^/.+/gpu/[0-9]+/load$'))
```

---

# Developer notes

## Layout

```
Espmon.slnx                       solution
Espmon/                           the application (WinUI 3). A client of the service; draws the
                                  device previews with libespmon. Core/ holds the UI-independent
                                  editing logic (drafts, edit sessions, locks, service store).
Espmon.Service/                   the service (Worker SDK, AOT). The only process that touches the
                                  hardware: HWKit, serial ports, ESP32s, screens/devices, flashing.
  Controllers/                    PortController, SessionController, DeviceController,
                                  ScreenController, ProviderController, ...
  Pipe/                           PipeServer, ClientConnection, RequestHandler, EditLocks,
                                  HardwareQueries (query editor support)
  Protocol/                       service_protocol.h (app <-> service, htcw_buffers) and generate.py
Espmon.Service.Client/            client library the application uses
Espmon.Elevation/                 small elevated helper: installs/starts the service on request
Espmon.Elevation.Interface/       its pipe protocol
Espmon.Json/, HWKit/              JSON reader/writer; hardware providers and the query language
Installer/, Uninstall/            native AOT installer and uninstaller
libespmon/                        C++ DLL that renders device screens (htcw_uix 1.21.2, same as the firmware)
common/                           interface.h (device protocol) and fonts, shared with the firmware
espmon-esp32/                     ESP32 firmware sources and build_all.ps1
firmware/                         firmware build output: boards.zip, boards.json,
                                  FirmwareBuildTimestamp.cs, esptool.exe
build-esp32.ps1, build-lib.ps1    rebuild firmware / libespmon when their sources change
publish-payload.ps1               publishes everything but the installer into Espmon.zip
buffers_gen_cs12.py               htcw_buffers C# generator
```

## Building

- `Espmon.Service` runs `Protocol/generate.py` before each build (python on the PATH). The generated files are checked in, so `-p:SkipProtocolGeneration=true` builds without python.
- `Espmon.Service` also runs `build-esp32.ps1`, which rebuilds the firmware only when `espmon-esp32` or `common` changed (that needs ESP-IDF). `-p:SkipFirmwareBuild=true` uses what's already in `firmware/`; `-p:FirmwareDir=<path>` embeds firmware from elsewhere. The checked-in `firmware/` matches the current sources, so you only need ESP-IDF if you change them.

  | File in `firmware/` | Used by the service as |
  |---|---|
  | `boards.zip`, `boards.json` | embedded resources, for flashing |
  | `FirmwareBuildTimestamp.cs` | compiled in; connected devices are checked against it |
  | `esptool.exe` | copied next to the exe; runs the flash |

- `Espmon` runs `build-lib.ps1` to rebuild libespmon when it changed.
- The Installer project runs `publish-payload.ps1` before it builds; that publishes Espmon, Espmon.Service, Espmon.Elevation and Uninstall into one folder and zips it to `Espmon.zip`, which the installer embeds.

### Data folder

The service keeps `providers.json`, `*.screen.json` and `*.device.json` in a `data` folder next to `Espmon.Service.exe`, and creates it if needed. Set the `ESPMON_DATA_PATH` environment variable to use another folder (handy when debugging). There is no config file any more. The application stores nothing except a crash log in `%LOCALAPPDATA%\Espmon`.

## How it fits together

- **ControllerThread.** One dedicated thread owns every controller. Serial frames, the 100 ms refresh timer and every pipe request are posted to it, so the controllers need no locks.
- **PipeServer.** Accepts any number of clients on `\\.\pipe\Espmon.Service` (any signed-in local user; remote access is denied). Each client has its own outgoing queue, so a slow client can't stall the controller thread. A client that stops reading is dropped after 4096 queued frames.
- **The application** connects on start (`ServiceConnection`). If the service isn't there, or the connection drops later, it shows a dialog offering to start the service, which launches `Espmon.Elevation` with a UAC prompt and asks it over a pipe to install (if needed) and start the service, or to exit. Everything else goes through the service: screens, devices, providers, flashing (progress arrives as `EventFlashProgress`), device negotiation, and the query editor (`CmdHardwareQuery` for validation and live results, `CmdHardwareSuggest` for the suggestion menus), so the application doesn't reference HWKit. The device previews come from `EventSessionScreen`/`EventSessionData`, which carry exactly what each device is sent, and the screen editor's preview comes from `CmdScreenEvaluate` with the unsaved draft.

## Protocol

Every message is a 10-byte `frame_header_t` (command, flags, request id, length) followed by an htcw_buffers struct. `service_protocol.h` documents each command next to its request and response types. The protocol version is 2.

- **Requests** carry a client-chosen non-zero request id. The response frames carry the same command and id. Lists are chunked, and every frame except the last has `FrameFlagMore` set. Every response starts with a `status_t`.
- **Events** have request id 0. They are sent only for the groups a client subscribed to (`CmdSubscribe`): sessions, session data, screens, devices, providers, flash progress and locks.
- **JSON** is used only for screens and devices, which travel as the same JSON as their files. Everything else is binary.

| Area | Commands |
|---|---|
| connection | `CmdHello` (returns this client's id), `CmdSubscribe` |
| HWKit | `CmdHardwareEvaluate`, `CmdHardwareQuery` (validate + preview for the editor), `CmdHardwareSuggest` |
| providers | `CmdProviderList`, `CmdProviderSetStarted` |
| screens | `CmdScreenList/Get/Create/Update/Rename/Delete`, `CmdScreenEvaluate` (what a device would show; also takes unsaved JSON) |
| devices | `CmdDeviceList/Get/Update/Rename/Delete` |
| sessions | `CmdSessionList/Refresh/Connect/Disconnect/SetScreen`, `CmdSessionFlash`, `CmdSessionReset`, `CmdFirmwareList` |
| edit locks | `CmdLockAcquire`, `CmdLockRelease`, `CmdLockList` |
| events | `EventSessionChanged/Removed`, `EventSessionClear/Screen/Data`, `EventFlashProgress`, `EventScreenChanged/Removed`, `EventDeviceChanged/Removed`, `EventProviderChanged`, `EventLockChanged` |

### Concurrency

Two mechanisms work together:

- **Edit locks** (what users see). A client takes the lock for a screen or device before changing it. While someone else holds it, `Update`, `Rename` and `Delete` on it fail with `ResultLocked`, and the response says who holds it. Locks belong to the connection, so they're released when the application exits or crashes. `EventLockChanged` tells every client. The application's `EditSession` implements the behaviour described in [Editing while someone else has Espmon open](#editing-while-someone-else-has-espmon-open).
- **Revisions** (a safety net). Screens, devices and providers each have a revision, taken from one service-wide counter seeded from the clock. Each change request carries the revision the client last saw; a mismatch gets `ResultConflict` with the current state. `0` means "overwrite unconditionally"; the application's live saves use it, since they hold the lock.

A device's `screen_index` is runtime state (it changes when someone presses the button on the device), so it isn't locked or revisioned; use `CmdSessionSetScreen`. Renaming or deleting a screen updates every device that lists it.

## Bugs fixed in this version

- Service: the pipe write loop called `Channel.Reader.Count`, which single-reader channels don't support. The loop died silently after the first response, so a client never got a second reply.
- Espmon.Elevation: the started/installed checks had a misplaced `else`, so "is it started?" could answer for "is it installed?". It also stayed running, elevated, indefinitely, and its pipe allowed Everyone; it now serves one connection and exits, and the pipe allows only authenticated local users.
- Application: renaming a device validated against the wrong list index.
- Application: long labels and value suffixes overflowed their buffers in the screen preview.
- Application: the screen preview went blank after its page was unloaded and shown again, because the native handle wasn't recreated.
- Installer: reinstalling wiped the whole install folder, which would now include the data folder; it keeps `data` now.
- Uninstaller: didn't remove the shortcuts the installer creates.
- Removed dead code: the old `PipeClient`, `CollectionUtility`, and a stale README in the app project.

## Behaviour changes worth knowing

- The Settings page is gone; there's nothing left to set.
- The flash log replaces a progress line when only the percentage changes, instead of adding a line per percent.
- Reordering a device's screen list keeps the device on the same index, so the screen it shows can change (as before).
- A board that doesn't answer ident stays in `RequiresFlash` so the application can offer to flash it.
- Flashing or resetting isn't cancelled if the requesting application disconnects.
- File writes go to a temp file and are then swapped into place.
- The screen editor's preview keeps its history (`past(...)`) while you edit, because the service caches each client's draft.
