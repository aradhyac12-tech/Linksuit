package com.linksuite.app;

import android.app.Application;
import android.content.Context;
import android.os.Build;
import android.util.Log;

import java.io.File;
import java.io.FileOutputStream;
import java.io.PrintWriter;
import java.io.StringWriter;

/** Saves any uncaught exception to files/last_crash_<process>.txt, then lets Android handle it. */
final class CrashHandler implements Thread.UncaughtExceptionHandler {
    private static final String TAG = "LinkSuiteCrash";
    private final Context ctx;
    private final Thread.UncaughtExceptionHandler prev;

    private CrashHandler(Context ctx, Thread.UncaughtExceptionHandler prev) {
        this.ctx = ctx;
        this.prev = prev;
    }

    static void install(Context ctx) {
        Thread.UncaughtExceptionHandler cur = Thread.getDefaultUncaughtExceptionHandler();
        if (cur instanceof CrashHandler) return;
        Thread.setDefaultUncaughtExceptionHandler(new CrashHandler(ctx, cur));
    }

    static String processName() {
        try {
            if (Build.VERSION.SDK_INT >= 28) return Application.getProcessName();
        } catch (Throwable ignored) {
        }
        return "main";
    }

    @Override
    public void uncaughtException(Thread t, Throwable e) {
        try {
            Log.e(TAG, "Uncaught exception on " + t.getName(), e);
            StringWriter sw = new StringWriter();
            e.printStackTrace(new PrintWriter(sw));
            String trace = sw.toString();
            if (trace.length() > 20000) trace = trace.substring(0, 20000);
            String proc = processName();
            String report = "Java crash in process '" + proc + "' on thread '" + t.getName() + "'\n\n" + trace;
            String fn = "last_crash_" + proc.replace(':', '_').replace('.', '_') + ".txt";
            FileOutputStream f = new FileOutputStream(new File(ctx.getFilesDir(), fn));
            f.write(report.getBytes("UTF-8"));
            f.close();
        } catch (Throwable ignored) {
        }
        if (prev != null) {
            prev.uncaughtException(t, e);
        } else {
            android.os.Process.killProcess(android.os.Process.myPid());
            System.exit(10);
        }
    }
}
