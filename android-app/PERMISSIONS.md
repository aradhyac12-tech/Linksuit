# Android App — Permissions

Every permission declared in `AndroidManifest.xml`, what uses it, and why
nothing broader is requested.

| Permission | Used by | Why |
|---|---|---|
| `INTERNET` | `PeerClient`, `StreamClient`, `PairingClient` | TLS sockets to the PC (control channel + binary stream) |
| `ACCESS_NETWORK_STATE`, `ACCESS_WIFI_STATE` | discovery/connection logic | checking connectivity before attempting to connect |
| `FOREGROUND_SERVICE`, `FOREGROUND_SERVICE_DATA_SYNC` | `LinkForegroundService` | keeps the PC connection alive with a **persistent, always-visible notification** — there is no background-only mode; the notification is the point, not an oversight |
| `POST_NOTIFICATIONS` | `LinkForegroundService` | Android 13+ requires explicit opt-in to show that persistent notification |
| `READ_PHONE_STATE` | `CallStateReporter` | reads call state (idle/ringing/active) only, to tell the PC when to duck/mute its audio — no call content, numbers, or logs are read or sent |
| `RECEIVE_BOOT_COMPLETED` | `BootReceiver` | restarts the (still-visible, still-notified) foreground service after the phone reboots |
| `CAMERA` | `PairingActivity` (ZXing scanner) | scanning the PC tray's pairing QR code only — not used for any other capture on the phone side; requested at runtime, only when "Scan QR" is tapped |

## Deliberately not requested
- **No broad storage permission** (`READ_EXTERNAL_STORAGE` / `WRITE_EXTERNAL_STORAGE`).
  All file I/O goes through `MediaStore` (received files and screenshots land
  in `Download/LinkSuite`) or the system file picker (`ACTION_GET_CONTENT`)
  for sending — both are scoped-storage-safe without a filesystem-wide grant.
- **No `RECORD_AUDIO`** — the phone never captures its own microphone for
  anything in this app; audio only flows PC-mic → phone-speaker, which is
  *playback* (`AudioTrack`), not recording.
- **No location permission** — LAN discovery uses UDP broadcast, which on
  modern Android does not require location access the way Wi-Fi *scanning*
  does.
- **No `SYSTEM_ALERT_WINDOW`, accessibility service, or device-admin** — this
  app has no overlay, no accessibility-service hooks, and cannot be used to
  observe or control other apps on the phone. It only talks to the paired PC.

## Runtime (dangerous) permissions
`CAMERA` and `POST_NOTIFICATIONS` are requested at the point of use (first
QR-scan tap; first app launch, respectively), not all at once on install —
standard Android runtime-permission practice.
