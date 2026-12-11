package com.linksuite.app

import android.app.Application
import android.app.NotificationChannel
import android.app.NotificationManager
import android.os.Build

class LinkSuiteApp : Application() {
    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
    }

    private fun createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val channel = NotificationChannel(
                "linksuite_service",
                "LinkSuite Companion",
                NotificationManager.IMPORTANCE_LOW // visible, low-priority — not silent/hidden
            ).apply { description = "Keeps PC <-> phone sync running" }
            getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
        }
    }
}
