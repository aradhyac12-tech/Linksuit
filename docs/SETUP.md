# Build & Run

## Windows service
Requires .NET 8 SDK on the PC.

```powershell
cd windows-service/LinkSuite.Service
dotnet build
# Run interactively for development (tray icon appears):
dotnet run
```

To install as a real Windows service (auto-start on boot):
```powershell
dotnet publish -c Release -r win-x64 --self-contained
sc.exe create "LinkSuiteCompanionService" binPath= "C:\path\to\publish\LinkSuite.Service.exe"
sc.exe config "LinkSuiteCompanionService" start= auto
sc.exe start "LinkSuiteCompanionService"
```
You'll always see it in `services.msc` and Task Manager → Services under that
name, plus the tray icon while a user session is active.

Add to the allow-list (`%APPDATA%/LinkSuite/allowlist.json`, edited from the
tray "Permissions" menu) any app you want to be launchable from the phone.

## Android app
Open `android-app/` in Android Studio (Hedgehog+), or:
```bash
cd android-app
./gradlew assembleDebug
```
Install the resulting APK, open the app, grant the requested permissions
(notifications, phone state for call-aware ducking), then tap **Pair with PC**
and follow the on-PC tray icon's pairing code/QR.

## Off-LAN access
Install [Tailscale](https://tailscale.com) on both the PC and phone and use
the PC's Tailscale IP as the pairing host — this gets you P2P when possible
and a secure relay fallback otherwise, with no port-forwarding needed. The
LinkSuite protocol itself is transport-agnostic (same TLS/TCP), so nothing in
this codebase changes — only the host you pair against.

## Implemented
- Full pairing handshake: PC tray generates a code → phone sends `pair.request`
  → PC shows a blocking Approve/Deny dialog → `pair.accept`/`pair.reject` →
  phone pins the certificate fingerprint captured during the TLS handshake.
  Non-pairing traffic on an unpinned connection is rejected server-side.
- Real volume get/set and output-device enumeration via NAudio CoreAudioApi.
- Call-aware ducking: phone's `TelephonyManager` call state drives PC mute/restore.
- Real PC mic capture (NAudio `WaveInEvent`, 16kHz mono PCM) → phone playback envelopes.
- Real webcam capture (OpenCvSharp `VideoCapture`) → JPEG frames → phone `Image`.
- File send (phone → PC) via offer/chunk/ack, sandboxed to `LinkSuite/Received/`.
- Stats, Media, Files, Webcam screens wired to a shared `PeerClient` via `LinkSession`.

## Implemented (round 2)
- **Default output device switching**: `Core/PolicyConfigInterop.cs` adds the
  `IPolicyConfig` COM interop shim (the same one every Windows "audio switcher"
  tool uses, since there's no public API for this) — `media.device.select`
  now actually changes the system default sink.
- **PC → phone file send**: tray → "Send file to phone…" triggers
  `FileTransferPlugin.SendFileToPhoneAsync`, mirrored by `IncomingFileReceiver`
  on Android, which saves into `Download/LinkSuite` via MediaStore.
- **QR pairing**: the PC tray now renders a real QR (QRCoder) encoding
  `{host, port, code}`; the phone scans it with zxing-android-embedded and
  auto-fills the pairing form.
- **RDP launch**: replaced the unreliable bare `rdp://` scheme with a real
  `.rdp` connection-file + `ACTION_VIEW` intent (`RdpLauncher.kt`), which is
  how RDP clients actually register themselves on Android. Falls back to the
  Play Store listing for Microsoft's client if none is installed.

## Implemented (round 3)
- **Dedicated binary stream channel**: `Core/StreamHub.cs` + `Core/StreamServerHost.cs`
  (PC) and `transport/StreamClient.kt` (Android) add a second TLS port (`52123`)
  for webcam/mic frames — length-prefixed binary, not base64-in-JSON, so a big
  frame can't stall clipboard/file messages on the control connection. Tokens
  are single-use and expire in 30s unclaimed.
- **Webcam now streams over it** instead of the control channel.
- **Mic is now Opus-encoded** (Concentus, pure C#, no native dependency) and
  also streams over the binary channel; Android decodes via `MediaCodec`
  (`plugins/OpusAudioPlayer.kt`) and plays through `AudioTrack`.

## Mic audio: PCM by default, Opus is opt-in and unverified
`MicPlugin.UseOpus` is `false` by default — the mic stream ships raw 16-bit
PCM (`PcmAudioPlayer.kt` on Android), which needs no codec configuration and
is guaranteed correct. This replaced an earlier Opus-by-default design once
it became clear two things needed real verification this environment can't
do:
- **Concentus's exact C# API** (constructor overloads, `.Lookahead` vs.
  `GetLookahead()`, etc.) — `OpusMicEncoder.cs` is deliberately left
  throwing `NotSupportedException` with the Concentus calls commented out,
  so it fails loudly at the one call site instead of silently compiling
  against guessed member names.
- **Opus-via-MediaCodec CSD construction** on Android (`OpusAudioPlayer.kt`)
  — the math follows ExoPlayer's `OpusUtil` approach and is correct per
  spec, but there's no Android runtime here to actually run it, and OEM
  Opus `MediaCodec` implementations have a real history of quirks.

To turn Opus on: restore `Concentus` (`dotnet add package Concentus`), fix
up `OpusMicEncoder.cs` per its header comment, flip `MicPlugin.UseOpus =
true`, and test the resulting stream on your actual phone before trusting
it — `MicActivity.kt` already branches on the PC-reported `codec` field, so
nothing else needs to change if you do.

## Implemented (round 4)
- **On-demand screenshot**: `ScreenshotPlugin.cs` (full virtual-screen PNG,
  base64 on the control channel) + `ScreenshotActivity.kt` (capture, view,
  save to `Download/LinkSuite`).
- **Manual meeting-link open**: `MeetingLinkPlugin.cs` + `MeetingActivity.kt`
  — opens a pasted Zoom/Teams/web link on the PC the moment you tap it.
  Scheme-restricted on the PC side. This intentionally does not schedule,
  wait for the meeting to load, or simulate keystrokes to mute mic/camera —
  use Zoom's own "always mute on join" setting for that.
- **`windows-service/CAPABILITIES.md`** and **`android-app/PERMISSIONS.md`**:
  consolidated, per-permission/capability docs for each component, plus a
  real `app.manifest` (asInvoker, no elevation) wired into the csproj.
- Fixed two real manifest gaps found while writing `PERMISSIONS.md`:
  `RECEIVE_BOOT_COMPLETED` was missing (the boot receiver couldn't have
  fired without it), and the unused `READ_EXTERNAL_STORAGE`/`RECORD_AUDIO`
  permissions were removed (nothing in the app actually needs them — all
  file I/O goes through MediaStore/the system picker, and the phone never
  records its own mic).

## Still TODO
- **Large file transfers**: both directions currently buffer reasonably
  (streamed per-chunk on PC send, read-all-then-chunk on phone send) — fine
  for documents/photos; very large files would benefit from a true streaming
  read on the Android send path too.
- Reconnect/backoff logic for `PeerClient` (currently connects once; a dropped
  LAN connection needs the app restarted).
