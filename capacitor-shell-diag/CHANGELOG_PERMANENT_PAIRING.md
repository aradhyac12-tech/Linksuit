# Companion changes: permanent pairing, brightness, power

- `PairingClient` / `PairingStore`: `pair.accept` now carries an `authToken`; it is stored with the
  PC's certificate pin and never expires. Only "Forget pairing" removes it.
- `PeerClient` rewritten: presents the token (`auth.hello`) on every connection, pings every 15 s, and
  reconnects forever with backoff (1 s -> 30 s) when the link drops (PC asleep/rebooting, Wi-Fi change).
  Stops retrying only on `auth.reject` (PC removed this phone) or a changed certificate pin, and tells
  the UI ("Pair again").
- `LinkSuitePlugin`: `getConnectionState`, `powerAction({action})` (sleep|hibernate|restart|shutdown),
  `getBrightness()`, `setBrightness({level})`; `connectionState` event; `micError` event. Calls made
  while the link is down are rejected immediately instead of hanging.
- UI: auto-connects at launch when paired; "PC display & power" card (brightness slider, Sleep /
  Hibernate / Restart / Shut down with confirmation); status badge shows Connected / Reconnecting.
- `ci/mock_pc_service.py` speaks the new protocol; `ci/protocol_smoke_test.py` checks a real or mock
  service without a phone.

Not changed: the app still holds its connection only while its process is alive (no foreground
service), so after Android kills the app the link resumes when you open it again.
