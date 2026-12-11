# Add project specific ProGuard rules here.
# You can control the set of applied configuration files using the
# proguardFiles setting in build.gradle.
#
# For more details, see
#   http://developer.android.com/guide/developing/tools/proguard.html

# --- Capacitor / Cordova keep rules ---------------------------------------
# Capacitor instantiates its plugins by reflection, using the class names
# listed in capacitor.plugins.json (e.g. com.capacitorjs.plugins.app.AppPlugin,
# com.capacitorjs.plugins.browser.BrowserPlugin). If a build enables code
# shrinking/minification without these keep rules, R8 has no static call
# site to see for those classes, treats them as unused, and strips them -
# the app then crashes immediately on launch with no visible error (often
# a ClassNotFoundException/NoSuchMethodError inside Bridge initialization,
# which can happen before any UI or logcat-visible dialog appears).
-keep class com.getcapacitor.** { *; }
-keep interface com.getcapacitor.** { *; }
-keep @com.getcapacitor.annotation.CapacitorPlugin class * { *; }
-keep class com.capacitorjs.** { *; }
-keep class org.apache.cordova.** { *; }
-dontwarn com.getcapacitor.**

# WebView JavaScript interfaces must keep their @JavascriptInterface methods
-keepclassmembers class * {
    @android.webkit.JavascriptInterface <methods>;
}

# Keep this app's own classes (MainActivity, etc.) - small app, no obfuscation
# risk/benefit tradeoff here, and it removes one more variable from crashes.
-keep class com.linksuite.app.** { *; }

# Uncomment this to preserve the line number information for
# debugging stack traces.
-keepattributes SourceFile,LineNumberTable
