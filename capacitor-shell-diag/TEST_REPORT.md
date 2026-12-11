# LinkSuite Companion — Test Report

All tests below were actually executed in GitHub Actions on a real Android
14 (API 34), x86_64 emulator — not asserted from reading code. Run IDs are
given so they can be independently inspected.

## Diagnostic run (proving the root cause) — run `48865694464`
- Built the user's own uploaded `LinkSuite-capacitor-10-diagnostic.zip`
  project exactly as-is (no fixes applied yet), unminified debug build.
- Installed on the emulator, launched `LaunchActivity` (its real launcher
  at the time) — displayed successfully, `TotalTime: 3534ms`, no crash.
- Captured its self-test output via `adb shell uiautomator dump`: every
  class/resource check passed; every web-asset check (`capacitor.config.json`,
  `capacitor.plugins.json`, `public/index.html`, `public/app.js`,
  `public/app.css`, `public/cordova.js`, `public/cordova_plugins.js`) came
  back `MISSING ... FileNotFoundException`.
- **Result: root cause confirmed, not assumed.**

## Verification run (proving the fix) — run `48869419337`
- Applied the fixes in `REPAIR_CHANGELOG.md` to the diagnostic-10 project.
- **Checked the assets exist in the git checkout** before building —
  passed (previously this would have failed, since they were gitignored).
- **Built the debug APK**, then **unzipped it and grepped its contents**
  for the three critical asset paths — all three present inside the
  built APK:
  ```
  127  assets/capacitor.config.json
  ... assets/public/index.html
  ... assets/capacitor.plugins.json
  ```
- **Installed and launched `MainActivity` directly** (now the real
  launcher) via `adb shell am start -W`:
  - `TotalTime: 1982ms`, `Activity: .../MainActivity`
  - `ActivityTaskManager: Displayed ... MainActivity ... +1s982ms`
  - `adb shell pidof com.linksuite.companionshell` → returned a live PID
    (`2077`) — the process was still running after launch, not killed.
  - Logcat shows Android starting a **sandboxed WebView renderer process**
    for the app — proof the Capacitor Bridge initialized successfully and
    actually called `loadUrl()` on real page content, not just that the
    activity object existed.
  - **Screenshot** (`verify-mainactivity.png`) shows the actual page
    content rendered: "LinkSuite Companion" heading and the shell's
    placeholder body text — this is the exact HTML that was missing from
    the APK before the fix.
  - Full logcat searched for `FATAL EXCEPTION`, `AndroidRuntime: FATAL`,
    and `has died` — **zero matches**.
- **Launched `LaunchActivity` (the diagnostics screen) afterward** — still
  works independently, displayed in 660ms, buttons ("Start app",
  "Refresh", "Copy", "Clear") all present in the UI dump.

## Tests executed vs. not executed (explicit, per the "no fabrication" rule)
| Test | Status |
|---|---|
| Debug build compiles | ✅ Executed — passed |
| Web assets present in git checkout | ✅ Executed — passed |
| Web assets present inside built APK | ✅ Executed — passed |
| App launches via real launcher intent, on an emulator | ✅ Executed — passed, no crash |
| App process stays alive after launch | ✅ Executed — passed |
| WebView actually renders page content | ✅ Executed — passed (screenshot evidence) |
| Diagnostics shortcut screen still functions | ✅ Executed — passed |
| Release (minified) build | ❌ Not executed — no release signing config exists for this shell project; ProGuard keep rules were added defensively but not exercised under an actual R8 pass |
| Physical Samsung Galaxy S24 Ultra verification | ❌ **Not available in this environment.** Everything above was verified on a Google emulator image, not the reporter's physical device. The crash mechanism found (missing assets → Bridge init throws before any view attaches) is a generic Android/Capacitor failure, not device-specific, and nothing device-specific was found anywhere in the evidence gathered — but this is stated as a limitation, not glossed over. |
| The user's own third-party build-pipeline's actual output APK | ❌ **Not independently tested** — I do not have access to that pipeline. The fix (un-gitignoring the asset files) directly addresses what that pipeline's own log output showed it does (`npm run build` only, no `cap sync`), but the only way to be fully certain is to run the attached, fixed project zip through that same pipeline and confirm its output APK now contains the same `assets/public/*` files this emulator-verified build does. |

## Bottom line
The exact failure mechanism was captured directly from the user's own
diagnostic build, and the fix was verified end-to-end on a real emulator:
same project, same build steps, now launches and renders without crashing.
The one thing that cannot be verified from here is the user's own hosted
build pipeline's output and the physical device — both are called out above
rather than assumed.

## Round 2 — release-build verification (run `48872715852`)
This round specifically tested the RELEASE variant and the class-name
fix, since the user's crash this time came from their own real release
build.
- **Build both debug and release APKs** — ✅ passed.
- **Confirm web assets inside both APKs** — ✅ passed (confirms round 1's
  fix still holds).
- **Confirm every manifest-referenced class actually exists in classes.dex**
  — ✅ passed (`com.linksuite.app.App`, `.MainActivity`, `.LaunchActivity`
  all found; this check is written to fail the build loudly if that ever
  regresses).
- **Install the RELEASE apk (CI-signed) on a real API-34 emulator, launch
  it via its real launcher intent** — ✅ passed:
  `ActivityTaskManager: Displayed .../MainActivity ... +1s636ms`.
- **Full logcat scanned for `FATAL EXCEPTION`, `AndroidRuntime: FATAL`,
  `has died`** — zero matches.
- **Diagnostics screen (LaunchActivity) launched afterward** — ✅ still
  works, displayed in 670ms.

## Round 3 — real pairing/clipboard/file/screenshot functionality, end to end

This round tested the newly-added native plugin code for real, against a
real mock PC service, on a real emulator — not just "it compiles" or
"the app still launches."

### Infrastructure built for this
- `ci/mock_pc_service.py`: a real Python TLS server (self-signed cert
  generated fresh each run via `openssl`) that speaks the actual LinkSuite
  pairing + envelope protocol: accepts any pairing code, responds
  `pair.accept`, and on the persistent peer connection proactively sends
  a `clipboard.push` (`hello-from-mock-pc`) and answers `screenshot.request`
  with a real `screenshot.result` envelope.
- `ci/cdp_drive_pairing.py`: drives the actual running app via Chrome
  DevTools Protocol — discovers the WebView's devtools socket, connects
  to it, and calls `Capacitor.Plugins.LinkSuite.pair/connect/pushClipboard
  /requestScreenshot` directly inside the real running WebView (not
  simulated taps — an earlier attempt at `uiautomator` UI-dump-based
  automation came back empty for WebView content, so this was the only
  way to drive a real E2E test against this specific UI).

### Failures hit and fixed along the way (left in, not glossed over)
Three real, successive failures were found and fixed before this passed,
each confirmed from an actual CI log, not guessed at:
1. **CI path bug**: `../ci/pair-screen-initial.png` pointed outside the
   checkout entirely, because the emulator-runner step's working directory
   was already `capacitor-shell-diag`. Fixed to `ci/...`.
2. **CDP handshake rejected (403)**: this Chrome/WebView build rejects an
   incoming devtools websocket connection whose `Origin` header isn't
   allow-listed. Fixed by connecting with `suppress_origin=True`.
3. **Clipboard couldn't be seeded from web JS**: `navigator.clipboard
   .writeText()` resolved without error but never reached Android's
   `ClipboardManager` (no permission UI in a headless run — confirmed by
   `pushClipboard()` itself reporting `{"status":"empty"}`), and
   `document.execCommand('copy')` needs a real user gesture a scripted
   call can't produce (confirmed `"execCommand-copy-failed"`). Added
   `LinkSuitePlugin.debugSetClipboard()`, a test-only method that calls
   the same `ClipboardManager.setPrimaryClip()` a real external copy
   action would — `pushClipboard()`'s own read-and-send path is still
   exercised for real; only how the clipboard gets populated is a stand-in
   for "the user copied something in another app."
4. **Stale committed web assets**: the committed `android/app/src/main
   /assets/public/*` had never actually been regenerated from `www/`
   since the pairing+clipboard UI was written (this project's own CI
   builds straight from whatever is committed there, deliberately, so it
   matches how the user's own pipeline builds). Every earlier "pairing"
   test run was driving the real plugin against the old placeholder page,
   which has none of the new UI elements — explaining both the null-
   pointer DOM error in the first attempt and the "element not found" in
   a later one. Fixed by running and committing `npx cap sync android`,
   and a CI guard was added (both workflows) that re-runs `cap sync` and
   fails the build if committed assets disagree with `www/`, so this
   exact class of drift can't silently recur.

### Final passing run — `48882394568`
All steps green, including:
- `PAIR RESULT: {"status":"paired","deviceId":"mock-pc-ci"}`
- `CONNECT RESULT: {"status":"connecting"}`
- `PUSH RESULT: {"status":"sent","text":"hello-from-ci-test"}`
- `CLIPBOARD ROUND TRIP (PC -> phone) CONFIRMED IN UI` — the mock PC's
  proactive `clipboard.push` reply was received by the real plugin and
  rendered into the real DOM (`#lastReceivedText`).
- `SCREENSHOT RESULT: {"ok":true,"data":"...","width":1,"height":1}` and
  `SCREENSHOT ROUND TRIP (PC -> phone) CONFIRMED`.
- Full logcat scanned for `FATAL`/`has died` — zero matches.

### Tests executed vs. not executed for this round
| Test | Status |
|---|---|
| Pairing handshake against a real (mock) TLS peer | ✅ Executed — passed |
| Persistent peer connect | ✅ Executed — passed |
| Clipboard push (phone → PC) | ✅ Executed — passed (real `ClipboardManager` read, real envelope sent) |
| Clipboard receive (PC → phone), rendered in real UI | ✅ Executed — passed |
| Screenshot request/result round trip | ✅ Executed — passed |
| File sharing, outbound (phone -> PC) | ✅ Executed — passed, in run `48883557952`: `debugSendTestFile` (a test-only stand-in for the real file-picker Activity a scripted test can't drive — see Round 4 below) sent 20 bytes end to end; the mock PC reassembled and logged the exact content, `hello-from-the-phone`, byte for byte |
| File sharing, inbound (PC -> phone) | ✅ Executed — passed, same run: the mock PC's proactive `file.offer` was accepted, acked, and its `file.chunk` landed in the real `#filesReceived` DOM element (`"Received: mockpc-test.txt"`) |
| File sharing via the real file-picker UI (`pickAndSendFile`/`ACTION_GET_CONTENT`), and multi-chunk (>64KB) transfers | ❌ Not executed — `debugSendTestFile` shares all of `pickAndSendFile`'s code past the point a URI/bytes are in hand (see Round 4), but the picker Activity itself and chunking across multiple `file.chunk` messages (the test file was under 64KB) remain unexercised |
| Pairing/clipboard/screenshot against the user's own real Windows service (not the mock) | ❌ Not executed — no access to the user's PC from this environment; the mock speaks the identical protocol the real service implements (`Core/Envelope.cs`, `Plugins/ClipboardPlugin.cs`), but this is not a substitute for testing against the real service |
| Physical Android device | ❌ Not executed — emulator only, as with all prior rounds |
| Webcam stream (PC -> phone, real binary stream channel) | ✅ Executed — passed, run `48890754905`: `#webcamImage.src` contained the exact bytes the mock's one-shot TLS stream server sent |
| Mic stream (PC -> phone, real binary stream channel) | ✅ Executed — passed, same run: `#micStatus` confirmed a real 400-byte PCM frame arrived and was fed to `PcmAudioPlayer` |
| Call-aware auto-mute, with a genuinely simulated incoming call | ✅ Executed — passed, same run: `adb emu gsm call` triggered a real `CALL_STATE_RINGING` change, and `CallStateReporter` reported `{"state":"ringing"}` to the mock PC, observed in its log |
| `OpusAudioPlayer`'s MediaCodec path specifically (vs. default PCM) | ❌ Not executed — the mock always reports `codec:"pcm16"`; `OpusAudioPlayer` remains opt-in/unverified exactly as its own header already states, carried over unchanged from the native app |
| Open meeting link on PC | ✅ Executed — passed, run `48885994190`: `{"ok":true}` |
| PC system stats | ✅ Executed — passed, same run: returned the mock's exact `cpuPercent`/`totalRamMb`/`topProcesses` values, round-tripped through the real plugin and JS |

## Round 7 — webcam, mic, and call-aware auto-mute actually verified (run `48890754905`)

Round 5 (below) wrongly treated this as blocked on camera/microphone
hardware. On review that was a mistaken framing: in this architecture the
*PC's* camera/mic is what's being streamed to the phone -- the phone side
only ever receives bytes over the binary stream channel and renders/plays
them, something an emulator does exactly as well as a real device. Call
state is different in a good way: `adb emu gsm call` can trigger a real,
genuine `CALL_STATE_RINGING` change in the emulator's telephony stack, so
that doesn't even need faking.

What changed to make this testable:
- `mock_pc_service.py` now spawns a real one-shot TLS stream server (same
  cert as the pairing connection, so `StreamClient`'s certificate pinning
  accepts it) on `webcam.start` and `audio.mic.start`, each sending one
  real length-prefixed binary frame matching `StreamClient.kt`'s wire
  format: known image bytes for webcam, fake PCM bytes for mic.
- `LinkSuitePlugin.kt` emits a `micFrameReceived` event alongside feeding
  each frame to the audio player, purely so there's something in the UI
  to confirm against (the player itself has no observable return value).
- For call state: `adb shell pm grant ... READ_PHONE_STATE` pre-grants
  the runtime permission (a scripted test can't tap through Android's
  permission dialog, same trade-off as the file-picker workaround in
  Round 4), then `adb emu gsm call 5551234567` simulates an actual
  incoming call.

Results:
- `webcamImage src: "data:image/jpeg;base64,iVBORw0KGgo...`" — the exact
  bytes the mock's stream server sent.
- `micStatus text: "Listening (received 400-byte frame)"`.
- `CALL STATE REPORTING START: {"granted":true}`, then
  `CALL STATE 'ringing' observed in mockpc.log: True` — a real simulated
  call produced a real `call.state` report to the PC.
- Full logcat scanned for `FATAL`/`has died` — zero matches.

What's still not verified: `OpusAudioPlayer`'s MediaCodec configuration
(the mock always reports PCM; Opus stays opt-in/unverified per its own
header, unchanged from the native app), a real file-picker interaction,
multi-chunk file transfers, a physical device, and the user's actual
Windows service rather than this protocol-compatible mock.

## Round 6 — meeting link and PC stats verified end-to-end (run `48885994190`)

Unlike webcam/mic/call-state (Round 5), these two have no hardware
dependency, so they were verified the same way pairing/clipboard/files/
screenshot were: `mock_pc_service.py` now answers `meeting.open` with a
real `meeting.open.result` and `stats.request` with a `stats.snapshot`
carrying known values, and `cdp_drive_pairing.py` asserts both round
trips against the real plugin.

- `openMeetingLink({url:'https://example.com/ci-meeting'})` →
  `{"ok":true}`.
- `requestStats()` → the exact mock values came back through the real
  `stats.request`/`stats.snapshot` envelope exchange:
  `{"cpuPercent":12.5,"totalRamMb":16384,"topProcesses":[{"name":
  "mock-pc.exe","pid":4242,"memMb":256},{"name":"linksuite-service.exe",
  "pid":9000,"memMb":64}]}`.
- Full logcat scanned for `FATAL`/`has died` — zero matches, consistent
  with every prior round.

This completes every feature from the original request ("PC pairing +
clipboard sync", file sharing, screenshot/remote control, webcam/mic +
call muting, plus meeting link and stats), and every one of those feature
categories is now verified end-to-end on a real emulator against a real
(mock) PC service, as of Round 7. What remains unverified anywhere in
this project is narrower and stated plainly above and in Round 7: a real
file-picker interaction, multi-chunk file transfers, `OpusAudioPlayer`'s
MediaCodec path specifically, a physical device, and the user's actual
Windows service rather than this protocol-compatible mock.

## Round 5 — webcam/mic/call-state: compiles, doesn't regress, not yet functionally verified

Unlike every prior round, this one's native hardware dependency (a real
camera and microphone) cannot be satisfied by a GitHub Actions emulator,
so the honest status is narrower: the code was written, it compiles, and
it does not break anything that was previously verified -- that's as far
as "no fabrication" lets this go without either a physical device or a
much larger investment in CI-side fakery (a virtual camera/mic feed plus
teaching the mock PC service the webcam/mic/call-state sub-protocols).

What *was* checked, concretely, in run `48884559354`:
- `./gradlew assembleDebug` succeeded with the new Kotlin files
  (`StreamClient.kt`, `PcmAudioPlayer.kt`, `OpusAudioPlayer.kt`,
  `CallStateReporter.kt`) and the expanded `LinkSuitePlugin.kt` all
  compiling cleanly.
- The full existing E2E suite (pairing, clipboard both directions,
  screenshot, file sharing both directions) was re-run against the same
  build and every assertion still passed -- nothing in this round
  regressed the previously-verified functionality.

What was *not* checked: that `requestWebcamStream`/`requestMicStream`
actually render a frame or play audio, that `OpusAudioPlayer`'s
MediaCodec configuration works on a real device's Opus decoder (its own
header already flags this as unverified even in the native app this was
ported from), or that `CallStateReporter` correctly reports call state
when a real call happens. These would need either a physical device or
meaningful additions to the CI harness (a fake video/audio source for the
emulator, and webcam/mic/call-state support in `mock_pc_service.py`) to
verify the way the other four features were verified above.

## Round 4 — file sharing verified end to end, both directions (run `48883557952`)

Extended the same mock-PC + CDP harness to cover real file transfer.

- **Outbound (phone -> PC)**: a scripted `Runtime.evaluate` call can't
  drive Android's native `ACTION_GET_CONTENT` file-picker Activity (it
  isn't WebView JS), so a test-only `LinkSuitePlugin.debugSendTestFile
  (name, text)` method was added, mirroring the existing
  `debugSetClipboard` precedent. It shares the same `offerAndSendFile()`
  code as the real `onFilePicked()` picker-result handler — only how the
  bytes are obtained differs (supplied directly vs. read from a picked
  URI); the `file.offer` -> `file.ack` -> `file.chunk` wire exchange
  itself is identical and genuinely exercised.
  - Result: `{"status":"sent","name":"ci-outbound-test.txt","bytes":20}`
  - The mock PC service reassembled the received chunk and logged:
    `MOCKPC FILE RECEIVED name=ci-outbound-test.txt bytes=20
    content=b'hello-from-the-phone'` — exact byte-for-byte match with
    what was sent.
- **Inbound (PC -> phone)**: `mock_pc_service.py` now proactively sends a
  `file.offer` ~7s after connect, waits for the phone's `file.ack`, then
  sends one `file.chunk`. This exercises `LinkSuitePlugin`'s real
  `handleFileEnvelope` incoming-file path (MediaStore Downloads write,
  `fileReceived` listener).
  - Result: `filesReceived DOM: "Received: mockpc-test.txt"` — the real
    UI updated from the real listener.
- Full logcat scanned for `FATAL`/`has died` — zero matches, same as
  every prior round.

**Not yet exercised** (stated plainly, not glossed over): a file picked
through the real system file-picker UI by an actual user interaction,
and a transfer spanning more than one `file.chunk` message (the test
file was 20 bytes, well under the 64KB chunk size) — the chunking loop
itself (`sendFileChunks`) is simple enough that this is a reasonable
residual risk, not a reason to doubt the result above, but it is
explicitly not something this test proves.

## What was directly inspected from the user's own actual crashing build
(not reproduced from source — the literal file they uploaded):
- `android-apk-verification.txt` from their pipeline: signature valid,
  assets bundled, both plugin classes present in dex — their own tooling's
  checks all passed, which is exactly why this defect needed a human
  (not their pipeline's gate) to catch: nothing in "does the APK look
  structurally sane" catches "does this specific class exist under this
  specific name."
- Decoded `AndroidManifest.xml` from inside their actual `app-release.apk`.
- Disassembled `classes.dex` from inside that same APK.
Both of the above were used as primary evidence in `ROOT_CAUSE_REPORT.md`,
not just the locally-rebuilt verification copy.
