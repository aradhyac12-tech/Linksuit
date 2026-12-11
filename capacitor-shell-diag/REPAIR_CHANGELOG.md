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
