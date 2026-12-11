# LinkSuite Companion — Repair Changelog

## `android/.gitignore` — the actual fix
**Before:** ignored `app/src/main/assets/public`, `app/src/main/assets/capacitor.config.json`,
`app/src/main/assets/capacitor.plugins.json`, `app/src/main/res/xml/config.xml`,
and `capacitor-cordova-android-plugins`.
**After:** those lines are commented out (with an explanation left in place).
**Why:** this is the actual cause of the crash. See `ROOT_CAUSE_REPORT.md`.
These files must survive a plain checkout/unzip-and-build with no `cap sync`
step, or the APK ships with no web content and the Capacitor Bridge dies on
`onCreate()`.

## `android/app/src/main/AndroidManifest.xml`
**Before:** the diagnostic pipeline's own build had made `LaunchActivity`
(a separate, non-WebView diagnostic screen running in its own `:diag`
process) the launcher, and `MainActivity` (the real app) `exported="false"`
with no intent-filter at all — so tapping the app's icon never opened the
real app.
**After:** `MainActivity` is the sole launcher again (`MAIN`/`LAUNCHER`
intent-filter, `exported="true"`). `LaunchActivity` keeps running in its
own process for crash-resilience, but is no longer a launcher and is not
exported for external apps to target — it's reachable only via the app's
own static shortcut (see below).
**Why:** a shipped app must open to itself, not to a diagnostic screen, and
must have exactly one launcher icon (explicit requirement from the repair
brief).

## `android/app/src/main/res/xml/shortcuts.xml` (new file)
Added a static app shortcut ("Diagnostics") that opens `LaunchActivity`
via a long-press on the app icon. Referenced from `MainActivity` via
`<meta-data android:name="android.app.shortcuts">`.
**Why:** requirement 6 asks for a diagnostic export path that works
"without requiring a computer." This gives the user that, without
re-routing the app's own launch path through the diagnostic screen.

## `android/app/src/main/res/values/strings.xml`
Added `shortcut_diagnostics_short` / `shortcut_diagnostics_long` string
resources (AAPT requires shortcut labels to be `@string` references, not
literals).

## `android/app/proguard-rules.pro`
**Before:** stock, empty/commented-out template.
**After:** keep rules for `com.getcapacitor.**`, `@CapacitorPlugin`-annotated
classes, `com.capacitorjs.**`, `org.apache.cordova.**`, `@JavascriptInterface`
methods, and the app's own `com.linksuite.app.**` package.
**Why:** a separate, latent defect (not the cause of this crash, since this
build is unminified) — if any build pipeline enables R8 minification,
Capacitor's reflection-based plugin loading would get stripped without
these rules, causing a different silent crash. Fixed defensively.

## What was intentionally left unchanged
- `App.java` / `CrashHandler.java` / `LaunchActivity.java` — kept, since
  they implement the permanent on-device diagnostic system requested
  (crash capture, exit-reason history, self-test, text export via the
  screen's "Copy" button) and work correctly once reachable.
- `applicationId` (`com.linksuite.companionshell`, distinct from the native
  LinkSuite app's `com.linksuite.app`) — unchanged; this already avoids the
  separate "App not installed" signature-collision issue from earlier in
  this project's history.
- `capacitor.config.json`, the native LinkSuite Windows service, and the
  Capacitor/web layer's own code — unchanged. Nothing in the Windows
  service blocks Android startup; this is a packaging defect, not an
  architectural one, and no Samsung/One-UI-specific workaround was needed
  or added.

## Round 2 — `android/app/src/main/AndroidManifest.xml` (the release crash)
**Before:** `android:name=".App"`, `".MainActivity"`, `".LaunchActivity"`
(relative names).
**After:** `android:name="com.linksuite.app.App"`, `"com.linksuite.app.MainActivity"`,
`"com.linksuite.app.LaunchActivity"` (fully qualified).
**Why:** the user's build pipeline rewrites the manifest's `package`
attribute to the applicationId when it stages the project, which is what
relative component names resolve against — not the Gradle `namespace`.
That turned every component into a reference to a class that doesn't
exist (`com.linksuite.companionshell.App` instead of the real
`com.linksuite.app.App`), causing `ClassNotFoundException` on the very
first object the app tries to create. Confirmed directly by decompiling
the manifest and disassembling classes.dex from the user's own actual
release APK. See `ROOT_CAUSE_REPORT.md` for the full evidence.

## Round 2 — `android/app/build.gradle` (CI verification only)
Added a `ciRelease` signing config pointing at a newly generated,
CI-only keystore (`android/app/keystore/ci-release.keystore`) so
`assembleRelease` can be built, installed and launch-tested on an
emulator in this project's own CI. This has no effect on the user's own
pipeline, which signs its release output with its own `duospace-release`
key regardless of what signing config this project declares.

## Round 3 — real native functionality added (pairing, clipboard, files, screenshot)

Per the follow-up request to build real PC-companion functionality into
this shell (not just a fixed-but-empty placeholder), added Capacitor
plugin code ported from the proven native Kotlin LinkSuite app's
transport layer, and wired a real UI for it in `www/`.

### `android/app/src/main/java/com/linksuite/app/transport/` (new)
`PairingClient.kt`, `PeerClient.kt`, `PairingStore.kt` — copied verbatim
(package renamed to `com.linksuite.app.transport`) from the native app's
own transport layer: TOFU (trust-on-first-use) TLS pairing handshake,
certificate-pinned persistent peer session, and SharedPreferences-backed
paired-device storage. Not reinvented — this is the exact protocol the
Windows service already speaks.

### `android/app/src/main/java/com/linksuite/app/plugin/LinkSuitePlugin.kt` (new)
A Capacitor plugin (`@CapacitorPlugin(name = "LinkSuite")`) exposing:
`pair`, `getPairedPeer`, `forget`, `connect`, `disconnect`,
`pushClipboard`, `readClipboard` — PC pairing and bidirectional
clipboard sync; `pickAndSendFile`, plus internal handling of
`file.offer`/`file.ack`/`file.chunk` — outbound and inbound file
transfer, saved to `Download/LinkSuite/` via `MediaStore` (no broad
storage permission needed); `requestScreenshot`, `saveScreenshot` — PC
screenshot request/result and saving the result locally. All use the
same envelope protocol and message types the Windows service's
`Plugins/ClipboardPlugin.cs` and the native app's `IncomingFileReceiver.kt`
/ `FilesActivity.kt` / `ScreenshotActivity.kt` already implement.

Also added `debugSetClipboard(text)` — a test-only method (not called
anywhere in `www/`) that lets automated CI seed the Android system
clipboard directly, since neither of the web-side approaches that were
tried first (`navigator.clipboard.writeText`, `execCommand('copy')`)
reliably works from a scripted WebView call. See `TEST_REPORT.md`.

### `android/app/src/main/java/com/linksuite/app/MainActivity.java`
Registers `LinkSuitePlugin` manually in `onCreate()` (required since it's
a local plugin, not an npm package Capacitor can auto-discover).

### `android/build.gradle`, `android/app/build.gradle`
Added Kotlin support (`kotlin-android` plugin, `kotlin_version = '1.9.22'`,
`kotlin-stdlib`, `kotlinx-coroutines-android:1.7.3`) — the project was
previously Java-only; the ported transport code and plugin are Kotlin.

### `www/index.html`, `www/app.js`, `www/app.css`
Replaced the placeholder page with a real UI: pair form, paired/connected
status panels, clipboard push button and last-received display, a
"Send file to PC" button with a received-files list, and a "Take PC
screenshot" button that displays the result and can save it to Downloads.

## Round 5 — webcam, mic, and call-aware auto-mute

### `android/app/.../transport/StreamClient.kt` (new)
Copied verbatim from the native app: the dedicated binary stream-channel
client used by both webcam and mic (presents a one-time token over a
pinned-TLS socket, then reads length-prefixed `[len:4][type:1][payload]`
frames) — kept off the JSON control connection deliberately, same reason
as the native app and the Windows service's `WebcamPlugin.cs`: JPEG
frames at 15fps would otherwise bloat ~33% from base64-in-JSON and stall
clipboard/file messages queued behind them.

### `android/app/.../plugin/PcmAudioPlayer.kt`, `OpusAudioPlayer.kt`, `CallStateReporter.kt` (new)
Copied verbatim from the native app (package adjusted to this project's
`plugin` package). `PcmAudioPlayer` is the default, guaranteed-correct
mic-playback path; `OpusAudioPlayer` stays opt-in/unverified exactly as
documented in its own header (only used if the PC explicitly reports
`codec:"opus"`), carried over unchanged rather than "fixed" — its header
already explains why it shouldn't be trusted blind. `CallStateReporter`
reports phone call state to the PC and already degrades silently if
`READ_PHONE_STATE` isn't granted.

### `LinkSuitePlugin.kt`
Adds `requestWebcamStream`/`stopWebcamStream` (opens a `StreamClient` on
`webcam.stream.info`, emits base64 JPEG frames as a `webcamFrame` Capacitor
event — the same thing `WebcamActivity.kt` does with Compose state,
translated to a plugin event), `requestMicStream`/`stopMicStream` (same
PCM-default/Opus-opt-in pattern as `MicActivity.kt`), and
`startCallStateReporting`/`stopCallStateReporting` (wires
`CallStateReporter` to the real peer connection, with a proper Capacitor
runtime-permission request/callback for `READ_PHONE_STATE`, which was
already declared in the manifest from earlier work).

### `www/index.html`, `www/app.js`
Adds UI for all three: a webcam `<img>` fed by the `webcamFrame` event, a
mic listen/stop toggle with status text, and a call-state-reporting
toggle.

### What this round does NOT establish (superseded by Round 7, below)
The build compiles and the full pairing/clipboard/screenshot/file-sharing
E2E test still passes unchanged with this code present (run
`48884559354`) — but at the time this round landed, webcam, mic, and
call-state reporting themselves had not been exercised end-to-end yet.
Round 7 (further down this file) corrects the reasoning here (there is no
real camera/mic hardware dependency on the phone side for this feature)
and actually verifies all three. See `TEST_REPORT.md`.

## Round 6 — meeting link and PC stats

### `LinkSuitePlugin.kt`
Adds `openMeetingLink(url)` (sends `meeting.open`, resolves on
`meeting.open.result` — ports `MeetingActivity.kt`'s manual, one-shot
"open this link on the PC" flow, deliberately with no scheduling or
unattended join, matching the native app's own stated design intent) and
`requestStats()` (sends `stats.request`, resolves on `stats.snapshot`
with `cpuPercent`/`totalRamMb`/`topProcesses` — ports `StatsActivity.kt`;
the original polled every 2s via a Compose `LaunchedEffect` loop, which
here becomes a `setInterval` in the web UI calling this one-shot method
repeatedly).

### `www/index.html`, `www/app.js`
Adds a meeting-link input + "Open on PC" button, and a stats watch/stop
toggle showing a live CPU/RAM summary and top-processes list.

### Verified, unlike Round 5
Meeting link and stats have no hardware dependency, so both were verified
end-to-end against the mock PC service (`meeting.open` →
`meeting.open.result`, `stats.request` → `stats.snapshot` with known
values round-tripped through the real plugin and UI) — see
`TEST_REPORT.md`, Round 6.

## Round 7 — webcam, mic, and call-aware auto-mute actually verified

Round 5's "not yet functionally verified" framing for webcam/mic/call-
state rested on a mistaken premise: this project's architecture streams
the *PC's* camera and microphone to the phone, so the phone side only
ever needs to receive bytes over the binary stream channel and
render/play them — no Android camera or microphone hardware is involved
at all, and an emulator handles that exactly like a real device would.
Call state is even more directly testable: Android emulators support
`adb emu gsm call`/`gsm cancel` to simulate a genuine incoming call,
producing a real `CALL_STATE_RINGING` change, not a faked one.

- `mock_pc_service.py`'s `webcam.start` and `audio.mic.start` handlers now
  spawn a real one-shot TLS stream server (same cert as the pairing
  connection, so `StreamClient`'s pinning accepts it) and send one real
  length-prefixed binary frame each, exercising the actual wire format
  `StreamClient.kt` expects.
- `LinkSuitePlugin.kt` gained a `micFrameReceived` event purely so a test
  (or a future UI indicator) can confirm a frame actually arrived and was
  fed to the audio player.
- Call-state reporting is pre-granted `READ_PHONE_STATE` via `adb shell pm
  grant` (scripted tests can't tap through Android's permission dialog,
  same trade-off as the file-picker workaround in Round 4), then a real
  simulated call triggers `CallStateReporter` to report `"ringing"` to
  the mock PC.

All three passed in run `48890754905`: the webcam image, the mic frame
confirmation, and the call-state report were each observed with the
expected real values. See `TEST_REPORT.md` for the full results.

This completes every feature category from the original request, and
every one of them is now verified end-to-end. What remains open is
explicitly scoped in `TEST_REPORT.md`: a real file-picker interaction and
multi-chunk file transfers haven't been exercised, `OpusAudioPlayer`'s
MediaCodec path remains opt-in/unverified per its own original header,
and nothing here has been tested on a physical device or against the
user's real Windows service, only this protocol-compatible mock.
