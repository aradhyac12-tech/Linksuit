# Windows Service — Capabilities

What `LinkSuite.Service` touches on the PC, and which plugin needs it. Nothing
here requires administrator/elevated privileges — `app.manifest` declares
`asInvoker`, and the service runs in the user's own session so the tray icon
and NAudio/OpenCV device access all work normally.

| Capability | Used by | Why |
|---|---|---|
| **Network — inbound TCP 52122** | `LinkServerHost` | JSON control channel (pairing, clipboard, files, media, app launch, stats, screenshot, meeting-open) |
| **Network — inbound TCP 52123** | `StreamServerHost` | binary stream channel for webcam/mic frames |
| **Network — outbound UDP broadcast** | `DiscoveryBroadcaster` | lets the phone find this PC on the LAN |
| **Clipboard read/write** | `ClipboardPlugin` | two-way sync |
| **Microphone capture** | `MicPlugin` (NAudio `WaveInEvent`) | PC mic → phone speaker |
| **Webcam capture** | `WebcamPlugin` (OpenCvSharp `VideoCapture`) | PC camera → phone viewer |
| **Audio endpoint volume/enumeration** | `MediaPlugin` (NAudio `CoreAudioApi`) | volume get/set, device list |
| **Default audio endpoint switching** | `MediaPlugin` → `PolicyConfigInterop.cs` | speaker/output selection — uses the undocumented-but-stable `IPolicyConfig` COM interface, since there is no public Win32/.NET API for this |
| **Screen capture (all monitors)** | `ScreenshotPlugin` (`Graphics.CopyFromScreen`) | on-demand screenshot |
| **Process launch — allow-listed only** | `AppLaunchPlugin` | phone-triggered app launch; restricted to paths the user explicitly allow-lists via the tray "Permissions" menu |
| **Process launch — scheme-restricted** | `MeetingLinkPlugin` | opens a meeting link (http/https/zoommtg/msteams only) on the user's tap — manual, one-shot, not scheduled or unattended |
| **File system — `%USERPROFILE%/LinkSuite/Received/`** | `FileTransferPlugin` | incoming phone→PC files are sandboxed to this one folder; nothing is written elsewhere |
| **File system — `%APPDATA%/LinkSuite/`** | `PairingStore`, `DeviceCertificateManager` | stores the pinned peer list and this device's TLS certificate; no Windows credential is ever stored here |
| **File dialog (user-initiated)** | `TrayIconHost` → "Send file to phone…" | picks a file to send; standard `OpenFileDialog`, no background/unattended file access |
| **Tray icon / notifications** | `TrayIconHost` | always visible while running — pairing approval, paired-device list, send-file action; this is intentional, not configurable to hidden |
| **Windows Task Manager / Services visibility** | n/a (by design) | the service always appears under its real name; there is no stealth/hidden mode anywhere in this codebase |
| **Startup on boot** | install step in `docs/SETUP.md` (`sc.exe config ... start= auto`) | so the companion is running after a restart, same as any other background utility |
| **Process/CPU/RAM enumeration** | `StatsPlugin` (`System.Diagnostics.Process`, `PerformanceCounter`) | task-manager-style stats sent to the phone |

## Explicitly not present
- No lock-screen credential storage, injection, or bypass of any kind (see `docs/PROTOCOL.md` pairing section).
- No keystroke/input simulation, no unattended control of other applications.
- No elevation request, no SYSTEM-level install, no driver or kernel component.
- No telemetry or network access beyond the two ports and broadcast above.
