# ble-wrist

Reverse engineering and control tooling for a cheap Chinese smart watch sold as
**TF10 PRO**, which speaks the **Lefun** BLE protocol (SDK package
`com.tjd.lefun.sdk`). The project provides a Windows WinForms GUI
(`TF10Control`) and a command-line tool (`tf10tool`).

> This is unofficial and not affiliated with the vendor. Use at your own risk.

## Device / BLE

- Advertised name: `TF10 PRO`
- Service: `000018d0-0000-1000-8000-00805f9b34fb`
- Write characteristic: `00002d01-...`
- Notify characteristic: `00002d00-...`

The watch only advertises intermittently; wake the screen before scanning.

## Features

- **Control**: read/write time, settings, alarms, profile; read firmware,
  battery, features.
- **Notifications**: send Call, SMS, QQ, WeChat, Facebook, Twitter, LinkedIn,
  WhatsApp, Line and KakaoTalk notifications. Text is paged because the watch
  truncates around 125 characters (120 is safe), max payload 254.
- **Read PDFs on the watch**: `pdf2txt.py` extracts text offline (ASCII85 +
  Flate) and the GUI pages it to the watch as notifications.
- **Notification management**: compose/send, persisted sent-history
  (read/load, resend, delete), plus experimental watch-side read/delete probes
  (Lefun is send-only, so these are best-effort).
- **Health dashboard**: one panel for steps, activity, sleep summary/stages and
  PPG (heart rate / blood pressure / SpO2) with graphical analysis (bar, line
  and pie charts). Results are appended to CSV.
- **Live feed**: every frame from the watch is decoded and shown in real time,
  optionally logged to `live_log.txt`; live PPG readings plot as they arrive.

## Files

| File | Purpose |
| --- | --- |
| `Tf10Gui.cs` | WinForms GUI source (`TF10Control.exe`) |
| `tf10tool.cs` | CLI toolkit source (`tf10tool.exe`) |
| `SetTime.cs` | Minimal clock-set helper |
| `GattEnum.cs` | GATT service/characteristic enumerator |
| `BleScan.cs` | BLE advertisement scanner |
| `pdf2txt.py` | Dependency-free PDF to text extractor |

Binaries, device addresses and logs are intentionally not tracked.

## Build

Windows + .NET Framework 4.x `csc.exe` and the Windows Runtime metadata
(`Windows.winmd`) are required. Example (adjust paths):

```
csc /target:winexe /out:TF10Control.exe /r:Windows.winmd ^
    /r:System.Runtime.WindowsRuntime.dll /r:System.Runtime.dll ^
    /r:System.Runtime.InteropServices.WindowsRuntime.dll ^
    /r:System.Threading.Tasks.dll /r:System.Collections.dll ^
    /r:System.ObjectModel.dll /r:System.Core.dll ^
    /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
    /r:System.Windows.Forms.DataVisualization.dll Tf10Gui.cs
```

`pdf2txt.py` must sit next to the built executable.

## Usage

GUI: launch `TF10Control.exe`, click **Connect**, then use the tabs
(Device, Reader, Notifications, Live).

CLI: run `tf10tool.exe` and type `help` (interactive mode), or pass a command
directly, e.g. `tf10tool.exe battery`.

## Protocol notes

Frames are CRC-8/MAXIM (reflected polynomial `0x8C`, init `0`):

```
host -> watch : AB | len | cmd | params | crc
watch -> host : 5A | len | cmd | params | crc
```

Commands observed on this device:

| ID | Command |
| --- | --- |
| `0x00` | firmware info |
| `0x01` | bond |
| `0x02` | settings |
| `0x03` | battery |
| `0x04` | time |
| `0x05` | alarms |
| `0x06` | user profile |
| `0x08` | supported features |
| `0x09` | find device |
| `0x0A` | find phone (device event) |
| `0x0B` | sedentary reminder |
| `0x0C` | hydration reminder |
| `0x0E` | remote camera trigger (device event) |
| `0x0F` | start PPG sensing |
| `0x10` | PPG result (pushed) |
| `0x11` | PPG history |
| `0x12` | steps data |
| `0x13` | activity data |
| `0x14` | sleep summary |
| `0x15` | sleep stages |
| `0x17` | notification |
| `0x21` | language |

### Notification (`0x17`)

Params: `serviceType, totalPieces, currentPiece, [extType], payload`.
`serviceType` is a bitmask: Call `0x01`, Text `0x02`, QQ `0x04`, WeChat
`0x08`, Extended `0x10`. Extended subtypes: Facebook 1, Twitter 2, LinkedIn 3,
WhatsApp 4, Line 5, KakaoTalk 6. Max payload is 13 bytes (12 if extended),
max message 254 bytes.

### Data records

- Steps `0x12` (16 B): `daysAgo, year, month, day, steps(int BE),
  distance(int BE, m), calories(int BE)`.
- Activity `0x13` (14 B): `daysAgo, total, current, year, month, day, hour,
  minute, steps(short BE), distance(short BE), calories(short BE)`.
- Sleep summary `0x14` (6 B): `daysAgo, year, month, day, minutes(short BE)`.
- Sleep stages `0x15` (11 B): `daysAgo, total(short BE), current(short BE),
  year, month, day, hour, minute, type` (1 awake, 2 light, 3 deep).
- PPG `0x11`: `ppgType, total, current, year, month, day, hour, minute,
  second, data`. PPG types: 0 = HR, 1 = BP, 2 = SpO2.

## Outputs

Live data is written to `steps.csv`, `activity.csv`, `sleep.csv`,
`sleep_stages.csv`, `ppg.csv`; the live frame log is `live_log.txt`.
