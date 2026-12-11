package com.linksuite.app;

import android.app.Application;
import android.content.Context;

/** Installs the crash catcher as early as possible (before providers/activities start). */
public class App extends Application {
    @Override
    protected void attachBaseContext(Context base) {
        super.attachBaseContext(base);
        CrashHandler.install(this);
    }
}
