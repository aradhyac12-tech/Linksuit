# LinkSuite — Personal PC ⇄ Phone Companion

A personal KDE-Connect-style system: a Windows background service paired with an
Android app over LAN (direct) or a relay/Tailscale (off-LAN).

## Explicitly NOT included (by design)
- No stealth/"ghost" mode — the Windows service always shows a tray icon and
  appears as a normal named service in Task Manager / `services.msc`.
- No stored-credential lock-screen unlock. The app launches an RDP connection
  shortcut; Windows' own login screen handles authentication — you type your
  PIN/password there, same as sitting at the laptop. No secret is ever stored
  on the phone or injected into the lock screen.
- No unattended/scheduled meeting auto-join or simulated keystrokes to mute
  mic/camera. "Open Meeting Link" opens a pasted link on the PC the moment
  you tap it — manual and one-shot, same as clicking it yourself. For
  always-muted joins, use Zoom's own persistent setting for that.

## Components
- `windows-service/` — .NET 8 Worker Service (`LinkSuite.Service`) — see `CAPABILITIES.md`
- `android-app/` — Kotlin/Jetpack Compose Android app — see `PERMISSIONS.md`
- `docs/PROTOCOL.md` — wire protocol, pairing flow, plugin message format
- `docs/SETUP.md` — build/run instructions and known caveats

## Features
| Feature | Direction | Status |
|---|---|---|
| Pairing (code/QR, TLS, tray approval) | both | implemented |
| Clipboard sync (automatic) | both | implemented |
| File transfer | both | implemented |
| Volume get/set + output device switching | phone→PC | implemented |
| Call-aware PC audio ducking | phone→PC | implemented |
| PC mic → phone speaker | PC→phone | implemented (PCM by default; Opus opt-in, unverified — see `docs/SETUP.md`) |
| PC camera → phone viewer | PC→phone | implemented (dedicated binary stream) |
| On-demand PC screenshot | phone→PC | implemented |
| Open a meeting link on the PC (manual, one-shot) | phone→PC | implemented |
| Remote app launch (allow-listed) | phone→PC | implemented |
| System/task-manager stats | PC→phone | implemented |
| RDP-launch shortcut (normal Windows login) | phone→PC | implemented |
| Full screen mirroring/control | both | not built here — use RustDesk or RDP directly for that; this project's webcam/screenshot features are viewing-only, not input control |

See `docs/PROTOCOL.md` for the transport/pairing design and `docs/SETUP.md` for
build + run instructions and what still needs on-device verification.
