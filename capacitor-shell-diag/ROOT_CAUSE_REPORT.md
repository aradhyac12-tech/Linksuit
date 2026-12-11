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
Yes, two, both now fixed:
1. **The crash itself** — missing web assets, as above (critical).
2. **No ProGuard keep rules** (`android/app/proguard-rules.pro` was the
   stock empty template) — not the cause of this particular crash (this
   build is unminified), but a real latent defect: if any build pipeline
   enables R8 minification for a release build, Capacitor's
   reflection-based plugin loading (via `capacitor.plugins.json`) would
   get stripped and cause a different, equally silent crash. Keep rules
   for `com.getcapacitor.**`, `@CapacitorPlugin`-annotated classes,
   `com.capacitorjs.**`, `org.apache.cordova.**` and the app's own package
   are now in place as a defensive fix for that separate scenario.

No Windows-service dependency, no Samsung/One-UI-specific incompatibility,
and no WebView-provider issue was found anywhere in the evidence gathered.
