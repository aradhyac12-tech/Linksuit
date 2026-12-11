package com.linksuite.app;

import android.app.Activity;
import android.app.ActivityManager;
import android.app.ApplicationExitInfo;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ActivityInfo;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.content.pm.ProviderInfo;
import android.graphics.Typeface;
import android.os.Build;
import android.os.Bundle;
import android.util.Log;
import android.view.View;
import android.webkit.WebView;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.InputStream;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.List;
import java.util.Locale;

/**
 * Diagnostics launcher. Runs in its OWN process (":diag") so it still opens even if the main
 * app process dies during startup. Shows crash files, previous exit reasons and a self-test
 * of classes / resources / assets / WebView, and has a button that starts the real app.
 */
public class LaunchActivity extends Activity {
    static final String BUILD = "build 10 - diagnostic capture";
    private TextView body;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        int pad = (int) (12 * getResources().getDisplayMetrics().density);
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setPadding(pad, pad * 3, pad, pad);

        body = new TextView(this);
        body.setTextSize(11);
        body.setTypeface(Typeface.MONOSPACE);
        body.setTextIsSelectable(true);
        ScrollView sv = new ScrollView(this);
        sv.addView(body);
        root.addView(sv, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, 0, 1f));

        LinearLayout row = new LinearLayout(this);
        row.addView(button("Start app", v -> startApp()), weight());
        row.addView(button("Refresh", v -> refresh()), weight());
        row.addView(button("Copy", v -> copy()), weight());
        row.addView(button("Clear", v -> clear()), weight());
        root.addView(row);
        setContentView(root);
        refresh();
    }

    private Button button(String text, View.OnClickListener l) {
        Button b = new Button(this);
        b.setText(text);
        b.setTextSize(12);
        b.setOnClickListener(l);
        return b;
    }

    private LinearLayout.LayoutParams weight() {
        return new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f);
    }

    private void startApp() {
        try {
            startActivity(new Intent(this, MainActivity.class));
        } catch (Throwable t) {
            body.append("\nstartActivity failed:\n" + Log.getStackTraceString(t));
        }
    }

    private void copy() {
        ClipboardManager cm = (ClipboardManager) getSystemService(Context.CLIPBOARD_SERVICE);
        cm.setPrimaryClip(ClipData.newPlainText("diag", body.getText()));
        Toast.makeText(this, "Copied", Toast.LENGTH_SHORT).show();
    }

    private void clear() {
        File[] fs = getFilesDir().listFiles();
        if (fs != null) for (File f : fs) if (f.getName().startsWith("last_crash_")) f.delete();
        refresh();
    }

    private void refresh() {
        StringBuilder sb = new StringBuilder();
        sb.append("LinkSuite diagnostics (").append(BUILD).append(")\n");
        sb.append("Android ").append(Build.VERSION.RELEASE).append(" API ").append(Build.VERSION.SDK_INT)
                .append("  ").append(Build.MANUFACTURER).append(' ').append(Build.MODEL).append('\n');
        sb.append("This screen runs in process: ").append(CrashHandler.processName()).append("\n");
        sb.append("Tap 'Start app'. If the app dies, come back here (recents) and tap Refresh.\n\n");
        section(sb, "SAVED JAVA CRASHES", () -> savedCrashes(sb));
        section(sb, "PREVIOUS PROCESS EXITS", () -> exitReasons(sb));
        section(sb, "SELF-TEST", () -> selfTest(sb));
        body.setText(sb.toString());
    }

    private interface Job {
        void run() throws Throwable;
    }

    private void section(StringBuilder sb, String title, Job job) {
        sb.append("=== ").append(title).append(" ===\n");
        try {
            job.run();
        } catch (Throwable t) {
            sb.append("(section failed) ").append(Log.getStackTraceString(t)).append('\n');
        }
        sb.append('\n');
    }

    private void savedCrashes(StringBuilder sb) throws Exception {
        File[] fs = getFilesDir().listFiles();
        boolean any = false;
        if (fs != null) {
            for (File f : fs) {
                if (!f.getName().startsWith("last_crash_")) continue;
                any = true;
                sb.append("[").append(f.getName()).append("]\n");
                sb.append(read(new java.io.FileInputStream(f), 20000)).append('\n');
            }
        }
        if (!any) sb.append("none saved\n");
    }

    private void exitReasons(StringBuilder sb) throws Exception {
        if (Build.VERSION.SDK_INT < 30) {
            sb.append("n/a (needs Android 11+)\n");
            return;
        }
        ActivityManager am = (ActivityManager) getSystemService(Context.ACTIVITY_SERVICE);
        List<ApplicationExitInfo> list = am.getHistoricalProcessExitReasons(getPackageName(), 0, 6);
        SimpleDateFormat fmt = new SimpleDateFormat("MM-dd HH:mm:ss", Locale.US);
        if (list.isEmpty()) sb.append("none\n");
        for (ApplicationExitInfo i : list) {
            sb.append(fmt.format(new Date(i.getTimestamp()))).append("  ")
                    .append(i.getProcessName()).append("  reason=").append(reason(i.getReason()))
                    .append(" status=").append(i.getStatus())
                    .append("\n   desc: ").append(i.getDescription()).append('\n');
            int r = i.getReason();
            if (r == ApplicationExitInfo.REASON_CRASH_NATIVE || r == ApplicationExitInfo.REASON_ANR) {
                try {
                    InputStream in = i.getTraceInputStream();
                    if (in != null) {
                        sb.append("   trace text:\n").append(printable(read(in, 80000).getBytes("ISO-8859-1"), 3500)).append('\n');
                    }
                } catch (Throwable ignored) {
                }
            }
        }
    }

    private static String reason(int r) {
        switch (r) {
            case ApplicationExitInfo.REASON_CRASH: return "CRASH(java)";
            case ApplicationExitInfo.REASON_CRASH_NATIVE: return "CRASH_NATIVE";
            case ApplicationExitInfo.REASON_INITIALIZATION_FAILURE: return "INIT_FAILURE";
            case ApplicationExitInfo.REASON_ANR: return "ANR";
            case ApplicationExitInfo.REASON_SIGNALED: return "SIGNALED";
            case ApplicationExitInfo.REASON_EXIT_SELF: return "EXIT_SELF";
            case ApplicationExitInfo.REASON_USER_REQUESTED: return "USER_REQUESTED";
            case ApplicationExitInfo.REASON_LOW_MEMORY: return "LOW_MEMORY";
            case ApplicationExitInfo.REASON_PERMISSION_CHANGE: return "PERMISSION_CHANGE";
            case ApplicationExitInfo.REASON_DEPENDENCY_DIED: return "DEPENDENCY_DIED";
            case ApplicationExitInfo.REASON_OTHER: return "OTHER";
            default: return "code " + r;
        }
    }

    private void selfTest(StringBuilder sb) {
        String[] classes = {
                "com.linksuite.app.App", "com.linksuite.app.MainActivity",
                "com.getcapacitor.BridgeActivity", "com.getcapacitor.Bridge",
                "androidx.appcompat.app.AppCompatActivity", "androidx.core.content.FileProvider",
                "androidx.startup.InitializationProvider",
                "com.capacitorjs.plugins.app.AppPlugin", "com.capacitorjs.plugins.browser.BrowserPlugin",
                "org.apache.cordova.CordovaWebView"};
        for (String c : classes) {
            try {
                Class.forName(c, false, getClassLoader());
                sb.append("OK      class ").append(c).append('\n');
            } catch (Throwable t) {
                sb.append("MISSING class ").append(c).append("  ").append(t).append('\n');
            }
        }
        String[][] res = {
                {"AppTheme", "style"}, {"AppTheme_NoActionBar", "style"}, {"AppTheme_NoActionBarLaunch", "style"},
                {"bridge_layout_main", "layout"}, {"activity_main", "layout"}, {"colorPrimary", "color"},
                {"splash", "drawable"}, {"ic_launcher", "mipmap"}, {"config", "xml"}, {"file_paths", "xml"}};
        for (String[] r : res) {
            int id = getResources().getIdentifier(r[0], r[1], getPackageName());
            sb.append(id != 0 ? "OK      " : "MISSING ").append(r[1]).append('/').append(r[0]).append('\n');
        }
        String[] assets = {"capacitor.config.json", "capacitor.plugins.json", "public/index.html",
                "public/app.js", "public/app.css", "public/cordova.js", "public/cordova_plugins.js"};
        for (String a : assets) {
            try {
                InputStream in = getAssets().open(a);
                String txt = read(in, 4000);
                sb.append("OK      asset ").append(a).append(" (").append(txt.length()).append(" chars)\n");
                if (a.endsWith(".json")) sb.append("        ").append(txt.replace("\n", " ").replace("\t", "")).append('\n');
            } catch (Throwable t) {
                sb.append("MISSING asset ").append(a).append("  ").append(t).append('\n');
            }
        }
        try {
            if (Build.VERSION.SDK_INT >= 26) {
                PackageInfo wv = WebView.getCurrentWebViewPackage();
                sb.append(wv == null ? "MISSING WebView package\n"
                        : "OK      WebView " + wv.packageName + " " + wv.versionName + "\n");
            }
        } catch (Throwable t) {
            sb.append("WebView check failed ").append(t).append('\n');
        }
        try {
            PackageInfo pi = getPackageManager().getPackageInfo(getPackageName(),
                    PackageManager.GET_ACTIVITIES | PackageManager.GET_PROVIDERS);
            sb.append("package ").append(getPackageName()).append(" v").append(pi.versionName)
                    .append(" targetSdk ").append(getApplicationInfo().targetSdkVersion).append('\n');
            if (pi.activities != null) for (ActivityInfo a : pi.activities)
                sb.append("  activity ").append(a.name).append(" proc=").append(a.processName)
                        .append(" exported=").append(a.exported).append('\n');
            if (pi.providers != null) for (ProviderInfo p : pi.providers)
                sb.append("  provider ").append(p.name).append(" proc=").append(p.processName).append('\n');
        } catch (Throwable t) {
            sb.append("package info failed ").append(t).append('\n');
        }
    }

    private static String read(InputStream in, int max) throws Exception {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        byte[] buf = new byte[4096];
        int n;
        while ((n = in.read(buf)) > 0 && out.size() < max) out.write(buf, 0, n);
        in.close();
        return out.toString("UTF-8");
    }

    private static String printable(byte[] data, int maxChars) {
        StringBuilder out = new StringBuilder();
        StringBuilder run = new StringBuilder();
        for (byte b : data) {
            if (b >= 32 && b < 127) {
                run.append((char) b);
            } else {
                if (run.length() >= 5) out.append(run).append('\n');
                run.setLength(0);
            }
            if (out.length() > maxChars) break;
        }
        if (run.length() >= 5) out.append(run);
        return out.toString();
    }
}
