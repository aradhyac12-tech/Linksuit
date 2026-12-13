# LinkSuite Protocol

## Transport
- **LAN discovery**: UDP broadcast on port `52121`, payload `{"id":"linksuite","deviceId":...,"name":...}` every 3s while unpaired-but-advertising.
- **Connection**: TLS 1.3 over TCP port `52122`. Self-signed cert per device,
  pinned after pairing (TOFU — trust on first pairing, not first connect).
- **Off-LAN**: same TLS/TCP protocol, just dialed through a Tailscale IP (recommended)
  or a relay server you run (`relay/` — a thin WebSocket forwarder, optional).
- **Framing**: newline-delimited JSON. Each line is one `Envelope`:
  ```json
  { "type": "clipboard.push", "id": "uuid", "ts": 1234567890, "payload": { } }
  ```

## Pairing
1. PC service generates a pairing code (6 digits) + QR containing
   `{host, port, certFingerprint, code}`.
2. Phone scans QR (or types code manually if on same LAN and host is known via discovery).
3. Phone connects, sends `pair.request { code }`.
4. PC verifies code (single-use, 2-minute expiry), responds `pair.accept { deviceId, certFingerprint }`.
5. Both sides store the peer's cert fingerprint (`%APPDATA%/LinkSuite/peers.json`
   and app-private storage on Android) and pin it for all future connections.
6. Pairing is permanent, with no expiry and no re-approval on reconnect: every
   new TCP connection (app restart, PC sleep/wake, wifi drop) sends
   `pair.resume { deviceId }` using the deviceId issued in step 4 instead of
   repeating steps 1-4, and the PC accepts it immediately if that deviceId is
   still in `peers.json` (`pair.resumed { ok }`). The code + tray approval in
   steps 1-4 is a one-time "first ever pairing" step only. Forgetting the
   pairing (either side) is the only way to require it again.

No long-lived shared secret beyond the pinned certificate is stored. Nothing
resembling a Windows account password/PIN is ever transmitted or stored by
this protocol.

## Message types (plugin envelopes)
| type | direction | payload |
|---|---|---|
| `clipboard.push` | both | `{ "text": "..." }` |
| `file.offer` / `file.chunk` / `file.ack` | both | file metadata + base64/binary chunks over a dedicated stream port |
| `media.volume.set` | phone→PC | `{ "level": 0-100 }` |
| `media.device.list` / `media.device.select` | phone→PC | output device enumeration/selection |
| `media.duck` | PC→phone (status) / phone→PC (trigger) | auto-sent when phone reports `call.state = ringing/active` |
| `call.state` | phone→PC | `{ "state": "idle"|"ringing"|"active" }` — triggers PC audio duck/mute |
| `audio.mic.stream` | PC→phone | Opus-encoded audio frames over a dedicated UDP/TLS stream |
| `webcam.frame` | PC→phone | JPEG/H.264 frames over a dedicated stream port |
| `app.launch` | phone→PC | `{ "path": "..." }` (allow-listed executables only, configured on PC side) |
| `stats.snapshot` | PC→phone | reply to `stats.request`: `cpuPercent`/`totalRamMb`/`usedRamMb`/`topProcesses` (legacy, unchanged) plus additive `cpu{name,cores,threads,mhz,percent}`, `gpu{available,name?,percent?,vramTotalMb?,note?}`, `disk{available,percent?,readBytesPerSec?,writeBytesPerSec?,drives:[{name,totalGb,freeGb}]}`. `gpu.available`/`disk.available` are false when the host has no usable counters (e.g. no "GPU Engine" category) rather than a fabricated number. Polled every 2s while the app is foregrounded. |
| `terminal.exec` / `terminal.result` | phone→PC / PC→phone | `{ "command": "..." }` runs via `cmd.exe /c`, no allow-list (trust boundary is pairing itself); `{ "output": "...", "exitCode": 0 }`, 30s timeout |
| `brightness.get` / `brightness.set` | phone→PC | `{ "level": 0-100 }` for set; both reply `brightness.result` `{ "ok": bool, "level": 0-100, "error": "..."|null }` via WMI - only works for a WMI-visible display (typically a laptop's built-in panel), not an external monitor over DDC/CI |
| `power.action` / `power.result` | phone→PC / PC→phone | `{ "action": "lock"\|"sleep"\|"hibernate"\|"restart"\|"shutdown" }`; PC replies `{ "ok": bool, "action": "...", "error": "..."\|null }`. `lock` calls `LockWorkStation()` (same as Win+L). There is deliberately no remote *unlock* - see the comment on `PowerControl.cs` for why that can't be done safely by an ordinary app. |
| `lock.state.request` / `lock.state` | phone→PC / PC→phone | Status only, no action: `lock.state` replies/pushes `{ "locked": bool }`, sourced from `LockState.cs` (`SystemEvents.SessionSwitch`). The PC also pushes this unprompted whenever the session locks/unlocks, so the phone's Lock button can grey itself out while already locked. |
| `media.control` / `media.result` | phone→PC / PC→phone | `{ "action": "volumeUp"|"volumeDown"|"mute"|"playPause"|"next"|"previous" }`; synthesizes the matching multimedia virtual-key press system-wide (whatever app currently owns the media session), not targeted at a specific app; PC replies `{ "ok": bool, "action": "...", "error": "..."|null }` |
| `media.volume.get` / `media.volume.set` / `media.volume` | phone→PC / phone→PC / PC→phone | Absolute volume (0-100), via the default playback device's master endpoint volume (`MediaControl.GetVolumePercent`/`SetVolumePercent`), not a key-press step - backs an actual slider instead of +/- buttons. `media.volume.set` takes `{ "level": 0-100 }`; both reply `{ "level": int, "muted": bool }`. |
| `media.nowplaying.request` / `media.nowplaying` | phone→PC / PC→phone | What's playing on the PC, via `Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager` (`MediaSessionInfo.cs`) - the same WinRT API behind Windows' own media flyout/lock-screen controls, read-only. Replies/pushes `{ "available": bool, "title": "...", "artist": "...", "appName": "...", "playing": bool }`; the PC also broadcasts this unprompted whenever the session or its metadata changes, and the phone mirrors it into a real Android media-style notification (`NowPlayingNotifier.kt`) whose transport buttons send ordinary `media.control` actions back - they don't control anything locally on the phone. |
| `fs.list` / `fs.list.result` | phone→PC / PC→phone | `{ "path": "" \| "C:\\..." }`; empty path lists the ready drives as pseudo-entries; PC replies `{ "ok": bool, "path": "...", "entries": [{name,isDir,size,mtime}], "error": "..."|null }` |
| `fs.search` / `fs.search.result` | phone→PC / PC→phone | `{ "root": "" \| "C:\\...", "query": "..." }`; recursive case-insensitive filename substring search, capped at 200 results / 6s; PC replies `{ "ok": bool, "matches": [{path,name,isDir,size}], "truncated": bool }` |
| `fs.open` / `fs.open.result` | phone→PC / PC→phone | `{ "path": "..." }`; opens with the file's default app (or Explorer for a folder) via `ShellExecute`; PC replies `{ "ok": bool, "error": "..."|null }` |
| `fs.delete` / `fs.delete.result` | phone→PC / PC→phone | `{ "path": "..." }`; sends to the Recycle Bin (`Microsoft.VisualBasic.FileIO`), not a permanent delete; PC replies `{ "ok": bool, "error": "..."|null }` |
| `fs.download` / `fs.download.result` | phone→PC / PC→phone | `{ "path": "..." }`; PC replies `{ "ok": bool, "name": "...", "size": N }` then pushes the file through the normal `file.offer`/`file.chunk` sequence (phone accepts it the same as any PC-initiated send) |
| `apps.list` / `apps.list.result` | phone→PC / PC→phone | lists running processes with a visible window: `{ "ok": bool, "apps": [{pid,name,title}] }` |
| `apps.installed` / `apps.installed.result` | phone→PC / PC→phone | lists Start Menu shortcuts: `{ "ok": bool, "apps": [{name,path}] }` |
| `apps.open` / `apps.open.result` | phone→PC / PC→phone | `{ "path": "..." }` (a `.lnk` or exe path); PC replies `{ "ok": bool, "error": "..."|null }` |
| `apps.endTask` / `apps.endTask.result` | phone→PC / PC→phone | `{ "pid": N }`; kills the process tree; PC replies `{ "ok": bool, "error": "..."|null }` |
| `apps.restart` / `apps.restart.result` | phone→PC / PC→phone | `{ "pid": N }`; kills it, then relaunches from its own exe path if that could be read before the kill; PC replies `{ "ok": bool, "error": "..."|null }` |
| `services.list` / `services.list.result` | phone→PC / PC→phone | `{ "ok": bool, "services": [{name,displayName,status}] }` |
| `services.end` / `services.end.result` | phone→PC / PC→phone | `{ "name": "..." }`; stops the service; PC replies `{ "ok": bool, "error": "..."|null }` |
| `services.restart` / `services.restart.result` | phone→PC / PC→phone | `{ "name": "..." }`; stop then start; PC replies `{ "ok": bool, "error": "..."|null }` |
| `screenshare.start` / `screenshare.frame` / `screenshare.stop` | phone→PC | the reverse direction of the PC's webcam: phone captures its own screen via `MediaProjection` and sends JPEG frames inline (`{ "data": base64 }` on `screenshare.frame`, ~6-7fps). PC shows a small viewer window (`Ui/ScreenShareViewerForm.cs`) on `start`/first frame and closes it on `stop` or disconnect. Fire-and-forget - no `.result` replies. **The MediaProjection consent dialog and real on-device capture are not exercised by CI** (a scripted test can't drive that system dialog); only the wire format and PC-side display are verified, via a debug-only `debugSendScreenShareFrame` hook that sends a hardcoded frame. |
| `rdp.launch` | phone→PC-adjacent | phone generates/opens an `.rdp` shortcut pointed at the PC's RDP port; **no credential is embedded** — Windows' own login prompt appears in the RDP session |
| `screenshot.request` / `screenshot.result` | phone→PC / PC→phone | one-shot PNG of the PC's full virtual screen, base64 on the control channel (single image, not a stream) |
| `meeting.open` / `meeting.open.result` | phone→PC | opens a meeting link (Zoom/Teams/web) on the PC **right now**, manually — no scheduling, no unattended join, no simulated mute. Scheme-restricted on the PC side (http/https/zoommtg/msteams only) |

## Binary stream channel (webcam / mic)
High-rate data (webcam frames, mic audio) does not go over the JSON control
channel — base64-in-JSON wastes ~33% bandwidth and a big frame would stall
clipboard/file messages queued behind it on the same socket. Instead:

1. Phone sends `webcam.start` / `audio.mic.start` on the control channel as before.
2. PC opens (or reuses) a **binary stream listener** on TCP `52123` (TLS,
   same device certificate as the control channel) and registers a random
   one-time **stream token** for this request.
3. PC replies on the control channel with `webcam.stream.info` /
   `audio.mic.stream.info`: `{ "port": 52123, "token": "..." }`.
4. Phone opens a *second* TLS connection to that port, sends the token as
   the first line (`TOKEN:<token>\n`), and the PC hands that socket to the
   relevant plugin once the token matches a pending registration.
5. From then on, frames are raw binary, each prefixed with a 4-byte
   big-endian length and a 1-byte type tag:
   `[len:4][type:1][payload:len-1]`
   - `type=1`: webcam JPEG frame
   - `type=2`: mic Opus packet (opt-in, unverified — see MicPlugin.UseOpus)
   - `type=3`: mic raw 16-bit PCM (default — 16kHz mono, ~32KB/s)
6. Either side closes the stream socket to end it; the control-channel
   `webcam.stop` / `audio.mic.stop` is still sent too, so state cleans up
   even if the binary socket drops first.

The token is single-use and expires after 30 seconds unclaimed, so a stream
port being open briefly doesn't let an arbitrary LAN device attach — it still
needs a token that only came from an already-pinned control connection.

## Security notes
- Every plugin command is checked against the pinned cert + an explicit
  per-plugin allow-list set on the PC (tray menu → "Permissions"), so e.g.
  app-launch can be scoped to a specific folder.
- File transfer writes only to a sandboxed `LinkSuite/Received/` folder by default.
- No plugin can read or write Windows credentials, the SAM, LSASS, or the
  lock-screen credential provider. This is an intentional hard boundary, not
  a configurable option.
