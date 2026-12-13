# LinkSuite.Service (rewritten, v2)

Windows tray app that the LinkSuite Companion (Android) talks to. Replaces the earlier
`LinkSuite.Service.exe` because its source wasn't available.

## Build (once, on a PC with the .NET 8 SDK)

    powershell -ExecutionPolicy Bypass -File build.ps1

Output: `publish\LinkSuite.Service.exe` (self-contained single file, no .NET needed to run it).

## Install

1. Put the exe in a permanent folder, e.g. `C:\Program Files\LinkSuite\` (not Downloads or a zip).
2. Run it once. It registers itself to start at every Windows sign-in (`HKCU\...\Run`, no admin
   needed) and re-registers on every launch, so moving the exe and running it again repairs it.
3. Windows Firewall will ask to allow it on first run - allow **Private networks** (port 52122/TCP).
4. First run opens the pairing window. On the phone: Scan PC's QR code. Click **Allow** on the PC.

## What changed

- **Permanent pairing.** Pairing issues a random token that never expires; only a hash is kept on the
  PC (`%LOCALAPPDATA%\LinkSuite\paired-devices.json`). The TLS certificate is created once and kept for
  100 years so the phone's pin never goes stale. A pairing ends only when you remove the phone in the
  tray menu (Paired devices) or tap Forget on the phone. The *one-time pairing code* is short-lived
  (single use, 10 min, 5 wrong tries); the pairing it creates is not.
- **Brightness** (0-100): built-in panels via WMI, external monitors via DDC/CI. Monitors with DDC/CI
  switched off in their own menu can't be controlled.
- **Sleep, Hibernate, Restart, Shut down** from the phone (confirmed on the phone first). Hibernate needs
  `powercfg /hibernate on` (admin) once. Restart/Shut down don't force-close apps, so an app with
  unsaved work can hold them up, same as a normal shutdown.
- **Autostart** with a tray toggle ("Start with Windows").

## Behaviour to know about

- It starts at **sign-in**, not before. Screenshots, clipboard, brightness and the tray all need a
  signed-in desktop session. For a PC that should be reachable right after boot, turn on Windows
  auto sign-in.
- **Webcam streaming** (new): the phone's "PC webcam > Watch" opens a second TLS connection on port 52123
  (same certificate, one-time token) and receives JPEG frames (about 15 fps, max 960 px wide). The camera is only
  opened while a phone is watching and is released when it stops, disconnects or the link drops. Uses the first
  webcam (index 0) via OpenCV; if another app holds the camera the phone gets an error message.
- **Microphone streaming** (new): the phone's "PC microphone > Listen" streams the PC's default microphone as mono 16-bit PCM over the same
  stream port (52123). Capture only runs while the phone is listening. Windows Settings > Privacy > Microphone must allow desktop apps.
- Tray toggles: *Share PC clipboard with phone* (on; copies flagged by password managers are never
  sent) and *Allow remote terminal* (on). A paired phone can run commands, so only pair phones you own.
- Files received from the phone go to `Downloads\LinkSuite`. Log: `%LOCALAPPDATA%\LinkSuite\service.log`.

## Not yet compiled

This code was written without a .NET compiler available. If `build.ps1` reports an error, send me the
message and I'll fix it. After building, check it end to end without a phone:

    python ci\protocol_smoke_test.py pair --host <pc-ip> --code <code from the pairing window>
    python ci\protocol_smoke_test.py session --host <pc-ip> --token <token> --fingerprint <FP> --set-brightness 40
