# LinkSuite pairing fix - handoff

## What was wrong
1. QR/code never refreshed: the PC generated one code when the "Pair new device" window opened and kept it
   until the window closed (silently invalid after 10 min). No countdown, no way to get a new code.
2. "Pairing timed out": the phone waits for the PC's Allow click. The PC dialog could open behind other
   windows with no notification, and then the phone reported a generic timeout. Several different failures
   (PC unreachable, PC closed the connection, expired code, nobody clicked Allow) were all shown as the same text.

## PC (Source/) changes - REBUILD REQUIRED (run Source\build.ps1; the App\ exe is the OLD build)
- Core/PairingCoordinator.cs: code lifetime 2 min, new PairCheck.Expired, IsLive/IsBusy/ExpiresUtc.
- Ui/PairingQrForm.cs: live countdown, auto-swaps to a fresh code + QR on expiry/lockout, "New code" button
  (disabled while a phone is waiting for Allow).
- Ui/ApprovalForm.cs + Ui/UiHost.cs: tray balloon "pairing request", dialog forced to foreground + taskbar
  flash, visible 2:00 countdown, distinct outcomes Allowed / Denied / TimedOut.
- Core/PeerServer.cs: specific reject messages (expired code, nobody clicked Allow, declined).

## Phone changes - rebuild the APK
- PairingClient.kt: connect failure and "PC closed connection" are now Rejected with real reasons; only a
  genuine read timeout reports Timeout; read timeout 150 s (> PC's 120 s).
- www/app.js (+ copy in android/.../assets/public/app.js): clearer timeout message.

## Not verified
No .NET SDK here, so the C# was NOT compiled or run; Kotlin/JS not built. Please rebuild and test:
open Pair new device -> wait 2 min (QR should change) -> click New code -> scan -> Allow.
If it still times out, send %LOCALAPPDATA%\LinkSuite\service.log (lines "pair attempt", "timed out").
Also check Windows Firewall allows ports 52122/52123 on Private networks and phone+PC are on the same Wi-Fi.

## Stage 1 (LAN connection manager) - added
- PC QR payload now also carries `hosts`: every LAN IPv4 of the PC (chosen one first).
- Phone: new transport/HostProbe.kt probes all advertised addresses in parallel (3 s) and uses the first reachable.
  Pairing and every reconnect re-probe, remember the winner, and keep the others as fallbacks (PairingStore.altHosts).
  A network-change callback wakes the reconnect loop immediately (e.g. phone joins home Wi-Fi).
- Failure message now lists every address tried.
- Stage 2 (signaling + WebRTC data channel, remote fallback) and stage 3 (WebRTC media) not started.
- Still uncompiled/untested here. Rebuild PC (build.ps1) and APK.

## Stage 2a (remote signaling) - added
Uses the existing Supabase project via Realtime *Broadcast* only: NO tables, migrations or functions were added,
so the ScholarPress/Research Catalyst data in that project is untouched.
- Room name + every message are derived from/signed with SHA-256(authToken) (the hash the PC already stores);
  unsigned, stale (>2 min) or replayed messages are dropped.
- PC: Source/Signaling/{SignalingConfig,SignalCrypto,SignalingChannel,SignalingHub}.cs (plain ClientWebSocket,
  no new NuGet). Started in Program.cs inside try/catch; LAN server untouched. Replies "hello-ack" to "hello".
- Phone: transport/SignalingClient.kt (adds okhttp 4.12.0 to app/build.gradle), plugin method signalingTest,
  and a "Test remote link" button in the Connection card (www + assets/public copies).
- Supabase URL/anon key are constants (public client key); PC can override via env LINKSUITE_SUPABASE_URL/KEY.
- Test: pair, then tap "Test remote link" - ideally on mobile data. "Remote path works (N ms)" = signaling OK.
- Next (2b): WebRTC offer/answer/ICE over this channel + data channel (SIPSorcery on PC, Google WebRTC on
  Android), then TURN for strict networks. Not started. Nothing here was compiled/run.

## Stage 2b (WebRTC data channel, remote fallback) - added
Flow: phone finds no LAN address -> signed offer via the signaling room -> PC answers -> data channel opens ->
the SAME protocol (auth.hello + token, pings, clipboard/files/commands) runs over it. LAN is always preferred:
while remote, the phone re-probes the LAN every 20 s and switches back as soon as the PC answers.
- PC: Signaling/RemoteLink.cs (SIPSorcery answerer), DataChannelStream.cs (channel as byte stream),
  SignalingHub.cs (offer/ice), PeerServer.RunRemoteAsync (auth.hello only - PAIRING STAYS LAN-ONLY),
  csproj adds SIPSorcery 8.0.7. RunSessionAsync now takes Stream.
- Phone: transport/RtcLink.kt (Google WebRTC data channel as streams), PeerClient split into
  runOneConnection (LAN) / runRemoteConnection / shared runSession; gradle adds io.github.webrtc-sdk:android:125.6422.07.
- STUN: stun.l.google.com. No TURN yet: symmetric-NAT / strict networks won't connect (next stage: TURN).
- Limits: webcam/mic streams use a separate LAN TCP port (52123) and still need the LAN; clipboard, files,
  screenshot, terminal, power, brightness, stats go over the data channel.
- UNCOMPILED. Likely compile-time friction points if any: SIPSorcery API names (setLocalDescription/ondatachannel/
  onmessage signatures differ slightly between versions) and org.webrtc Observer method sets. Send me the build
  errors and I'll fix them.
- Test: pair on Wi-Fi, then turn phone Wi-Fi off (mobile data) -> state should go connecting -> connected within
  ~25 s; log on PC shows "Remote: data channel open".

## Stage 2c (TURN relay support for the remote path) - added
Direct WebRTC fails on symmetric NAT / strict carriers; a TURN server relays the (already encrypted, token-authenticated)
data channel there. LinkSuite does NOT ship or host a TURN server: you must supply one (coturn on a VPS, or a hosted
service such as Cloudflare Calls TURN or Metered). Without one the app behaves exactly as in stage 2b (STUN only).
- PC config (settings.json in %LOCALAPPDATA%\LinkSuite, or env vars, env wins):
    "TurnUrls": ["turn:turn.example.com:3478?transport=udp", "turn:turn.example.com:3478?transport=tcp"],
    "TurnUsername": "...", "TurnCredential": "..."
    env: LINKSUITE_TURN_URLS (comma separated), LINKSUITE_TURN_USER, LINKSUITE_TURN_CREDENTIAL
  Restart the LinkSuite service after editing.
- PC: new Core/IceConfig.cs; RemoteLink uses it; PeerServer includes `iceServers` in auth.ok.
- Phone: PeerClient saves `iceServers` from auth.ok into PairingStore; RtcLink builds its ICE list from it
  (falls back to Google STUN). So: connect once on the LAN after configuring TURN, and the phone picks it up. No phone-side config.
- Limits: static TURN username/credential only (no per-session expiring credentials yet). SIPSorcery may not support
  TURN over TLS (turns:), so prefer turn: over UDP and TCP. Webcam/mic still LAN-only.
- UNCOMPILED. Possible friction: SIPSorcery RTCIceServer field names (credentialType) - delete that line if it errors.
- Test: set TURN, restart PC service, connect on Wi-Fi once, then switch phone to mobile data on a strict network.

## Stage 2d (Supabase relay fallback for different networks) - added
Order the phone tries when the PC is not on the LAN: (1) WebRTC data channel (STUN, plus TURN if configured), 20 s;
(2) NEW: tunnel the same protocol through the Supabase Broadcast room. So it now connects even with no TURN server.
- Encryption: the relay is end-to-end encrypted. AES-256-GCM, per-session key = HKDF-SHA256(SHA256(token) hex, "linksuite-relay-v1|<rid>"),
  nonce = direction byte + 8-byte counter, rid as AAD. Supabase only sees ciphertext; every message is also HMAC-signed as before.
  Counters must arrive in order with no gaps; a gap closes the session (phone reconnects) rather than corrupting the stream.
- PC: Signaling/RelayStream.cs (new), RemoteLink.OpenRelay/RelayData/RelayClose, SignalingHub kinds relay-open / rly / rly-close,
  SignalCrypto.RelayKey/RelayEncrypt/RelayDecrypt. Same auth.hello + token check as every other path. Pairing stays LAN-only.
- Phone: transport/RelayLink.kt (new), PeerClient.runRemoteConnection tries RtcLink then RelayLink.
- Limits: ~12 KB per message, paced 12 ms (~1 MB/s ceiling, usually far less), subject to Supabase Realtime plan limits.
  Fine for clipboard/commands/screenshots/small files; big file transfers will be slow. Webcam/mic still LAN-only.
  Relay stays in use until the LAN answers (20 s probe) or it drops; it does not yet try to upgrade back to WebRTC.
- Supabase project: signaling uses SignalingConfig (PC: env LINKSUITE_SUPABASE_URL/KEY; phone: constants in SignalingClient.kt).
  Needs only Realtime Broadcast; no tables. Dashboard > Realtime Settings > "Allow public access" must be ON (the default).
  CHECK: the project ref in the code is ynkztwyucjkkgtjkzuix; confirm it is the project you want, or change URL + anon key.
- UNCOMPILED. Test: pair on Wi-Fi, turn phone Wi-Fi off, no TURN configured: expect ~20 s then "Relay: session opened" in service.log.

## Stage 2e (auto-workaround: pairing through Supabase when the LAN path is blocked) - added
Symptom: phone shows "Couldn't reach the PC at 192.168.x.x", PC `ping <phone ip>` says "Destination host unreachable" while the
router pings fine = router client/AP isolation. Pairing used to be LAN-only, so it could never succeed there. Now:
- The QR also carries `rk`, a random 128-bit secret generated with every code. If no LAN address answers, the phone automatically
  pairs through the Supabase room derived from rk (no user action). Typed/manual codes have no rk, so they stay LAN-only.
- PC: Signaling/PairingRelay.cs (new) joins the room while "Pair new device" is open, runs the same code check + Allow/Deny dialog,
  then returns deviceId/authToken/cert fingerprint AES-GCM encrypted (key from rk, HKDF). PairingCoordinator now has RelayKey + Opened/Closed events;
  Services.CertFingerprint added. Phone: transport/RelayPairing.kt (new); PairingClient falls back to it; SignalingClient accepts a raw signing key.
- After pairing, the phone cannot reach the LAN, so it uses the remote path (WebRTC, then the Supabase relay from stage 2d) automatically.
- Security: the room is unguessable without the QR, messages are HMAC-signed, the token never crosses Supabase in clear text, and the
  PC still shows Allow/Deny. The 6-digit code is still checked.
- UNCOMPILED. Test: Wi-Fi with isolation on (or any network where ping to the phone fails), open Pair new device, scan, click Allow.
  PC log: "Pair-relay: request from ...". Needs internet on both devices and the Supabase project to be correct (see stage 2d).
