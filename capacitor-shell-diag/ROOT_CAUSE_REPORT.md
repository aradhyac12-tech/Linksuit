# LinkSuite Companion — Root Cause Report

## Exact failing file
`android/.gitignore` (the file Capacitor itself generated when the Android
project was first created with `npx cap add android`).

## Exact failing mechanism
That `.gitignore` contains:

```
app/src/main/assets/public
app/src/main/assets/capacitor.config.json
app/src/main/assets/capacitor.plugins.json
app/src/main/res/xml/config.xml
```

Capacitor's build model assumes `npx cap sync android` (or `npx cap copy
android`) regenerates those four paths from `www/` immediately before every
build, so it tells git to ignore them as "generated, not source." That is
true on a developer's own machine running the full Capacitor CLI workflow.
It is **not** true for a pipeline that only takes a zip/checkout of the
project and runs a Gradle build directly — if that pipeline's web-build
step is only `npm run build` (which was exactly what the uploaded
pipeline's own build logs showed: `BUILD_CMD: npm run build`, no `cap sync`
anywhere) and never calls `cap sync`, those four paths are simply **absent**
from the Android project the Gradle build sees. The resulting APK ships
with no web assets in it at all.

At runtime, `MainActivity extends BridgeActivity` (Capacitor's base class).
`BridgeActivity.onCreate()` immediately tries to read
`assets/capacitor.config.json` and then load `assets/public/index.html`
into the WebView. Both are missing, so this throws
(`FileNotFoundException` wrapped in a `JSONException`/`RuntimeException`
inside Capacitor's `Bridge` constructor) on the main thread, before any
view is ever attached or drawn. Android tears the activity down
immediately. There is no dialog because the process dies during
`onCreate()`, before window content exists for Android to even show a
"has stopped" UI reliably, and because `android:theme` is a splash-style
theme with no visible chrome in that first frame — matching exactly what
was reported: the launcher icon's zoom-open animation plays, then it
snaps straight back to the home screen within about a second.

## Evidence (not speculation)
This was proven, not guessed, using the diagnostic build the pipeline
itself generated (`LinkSuite-capacitor-10-diagnostic.zip`), run on a real
Android 14 (API 34) x86_64 emulator in GitHub Actions
(run `48865694464`). Its self-test screen (`LaunchActivity`), which
checks each required class, resource and asset file at runtime and
reports OK/MISSING for each, came back:

```
OK      class com.linksuite.app.App
OK      class com.linksuite.app.MainActivity
OK      class com.getcapacitor.BridgeActivity
OK      class com.getcapacitor.Bridge
OK      class com.capacitorjs.plugins.app.AppPlugin
OK      class com.capacitorjs.plugins.browser.BrowserPlugin
OK      class org.apache.cordova.CordovaWebView
...
MISSING asset capacitor.config.json   java.io.FileNotFoundException
MISSING asset capacitor.plugins.json  java.io.FileNotFoundException
MISSING asset public/index.html       java.io.FileNotFoundException
MISSING asset public/app.js           java.io.FileNotFoundException
MISSING asset public/app.css          java.io.FileNotFoundException
MISSING asset public/cordova.js       java.io.FileNotFoundException
MISSING asset public/cordova_plugins.js java.io.FileNotFoundException
```

Every single class and resource check passed. Every single asset check
failed with the exact missing-file symptom described above. This rules
out ProGuard/R8 stripping, a namespace/applicationId problem, a missing
permission, and a Samsung/One UI-specific issue, because the same build
(unminified, built the same way) was missing the same files regardless of
device — the files were never in the APK to begin with.

(The on-disk source in the zip itself does have all these files present
under `android/app/src/main/assets/` — they were written there once by an
earlier `npx cap sync`. The `.gitignore` entries only become a problem the
moment any pipeline — git-based CI, or a zip-upload build service that
re-stages the project — re-materializes the project without carrying
those "ignored" files forward and without re-running `cap sync` itself.)

## Why previous repair attempts (v9 startup fix, v10 diagnostic) did not fix this
Both earlier attempts changed manifest/activity structure (permissions,
applicationId, ProGuard keep rules, the diagnostic `LaunchActivity`
wrapper) without touching `.gitignore` or verifying the final APK's asset
contents. None of those changes affect whether `www/` gets copied into
`assets/public/` before the APK is assembled, so none of them could have
fixed this — and the self-test above, captured from the v10 diagnostic
build itself, confirms the assets were still missing after those changes.

## Multiple independent defects?
Yes, three, all now fixed:
1. **Missing web assets** (critical, fixed above) — the crash on the first
   round of testing.
2. **Relative manifest class names resolving to the wrong package on a
   release build** (critical, found on the *second* round — see below).
3. **No ProGuard keep rules** (`android/app/proguard-rules.pro` was the
   stock empty template) — not the cause of either crash actually
   observed (neither build was minified), but a real latent defect: if
   any build pipeline enables R8 minification, Capacitor's
   reflection-based plugin loading (via `capacitor.plugins.json`) would
   get stripped and cause a third, equally silent crash. Keep rules for
   `com.getcapacitor.**`, `@CapacitorPlugin`-annotated classes,
   `com.capacitorjs.**`, `org.apache.cordova.**` and the app's own package
   are in place as a defensive fix for that scenario.

No Windows-service dependency, no Samsung/One-UI-specific incompatibility,
and no WebView-provider issue was found anywhere in the evidence gathered.

## Second defect, found after the first fix: relative manifest class names

After defect #1 was fixed and verified, the user re-ran their own build
pipeline and the app still crashed — but differently: it now installed
and *opened* (no more "App not installed"), then closed immediately with
"this app has a bug." This is a release build, signed with the user's own
real release key (`duospace-release`).

### Exact failing file
`android/app/src/main/AndroidManifest.xml`, as built by the user's
pipeline specifically (not as it reads on disk — see mechanism below).

### Exact failing mechanism
The manifest declared the Application class and both activities with
**relative** names: `android:name=".App"`, `".MainActivity"`,
`".LaunchActivity"`. A relative component name is resolved by AAPT2
against the manifest's own top-level `package` attribute — not directly
against the Gradle `namespace` property. This project deliberately keeps
`namespace "com.linksuite.app"` (where the Java sources actually live)
different from `applicationId "com.linksuite.companionshell"` (chosen
earlier to avoid colliding with the native LinkSuite app). The user's
pipeline's applicationId-rewriting step rewrites the manifest's `package`
attribute to match the applicationId it assigns — so the final compiled
manifest ends up declaring the components as
`com.linksuite.companionshell.App`, `com.linksuite.companionshell.MainActivity`,
`com.linksuite.companionshell.LaunchActivity`. None of those classes
exist — the real compiled classes are `com.linksuite.app.App`,
`com.linksuite.app.MainActivity`, `com.linksuite.app.LaunchActivity`.
Android throws `ClassNotFoundException` instantiating the Application
object, which happens before `MainActivity`, before any view is ever
created — an immediate, silent crash on every single launch.

### Evidence (not speculation)
Extracted and inspected the user's own actual pipeline-built, pipeline-signed
`app-release.apk` directly:
- `aapt`-decoded `AndroidManifest.xml` from inside that exact APK shows:
  `android:name="com.linksuite.companionshell.App"`,
  `android:name="com.linksuite.companionshell.MainActivity"`,
  `android:name="com.linksuite.companionshell.LaunchActivity"`.
- `strings classes.dex | grep "Lcom/linksuite/"` on that same APK shows
  only `Lcom/linksuite/app/App;`, `Lcom/linksuite/app/MainActivity;`,
  `Lcom/linksuite/app/LaunchActivity;` — the `com.linksuite.companionshell.*`
  classes the manifest references **do not exist anywhere in the dex**.
- This fully explains the symptom: installs fine (the signature and
  package metadata are all consistent), opens, and crashes instantly
  with no visible content, because the system can't instantiate the
  very first object of the app.

### Fix
Changed all three to fully-qualified names
(`com.linksuite.app.App`, `com.linksuite.app.MainActivity`,
`com.linksuite.app.LaunchActivity`). A fully-qualified name is never
resolved relative to the manifest's `package` attribute, so this is
immune to whatever applicationId the pipeline substitutes, regardless of
how that substitution script works.

### Verified
Built and signed a release APK (CI-only signing key — the user's pipeline
has its own), extracted its manifest and dex, confirmed every referenced
class now exists, then launched it on a real Android 14 emulator exactly
as the user's device would: `ActivityTaskManager: Displayed
.../MainActivity ... +1s636ms`, process stayed alive, zero `FATAL
EXCEPTION`/`AndroidRuntime`/`has died` anywhere in the full logcat
(GitHub Actions run `48872715852`).
