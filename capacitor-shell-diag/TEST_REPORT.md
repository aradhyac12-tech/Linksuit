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
