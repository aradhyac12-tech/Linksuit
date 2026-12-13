package com.linksuite.app.screenshare

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.PixelFormat
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.ImageReader
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat

/**
 * Captures this phone's screen and hands JPEG frames to whoever is listening, so they can be
 * streamed to the paired PC - the reverse direction of the PC's own webcam/screenshot features.
 *
 * Android requires an active foreground service (with the dedicated mediaProjection type on
 * API 29+, and the FOREGROUND_SERVICE_MEDIA_PROJECTION permission on API 34+) for the whole time
 * a MediaProjection is capturing, and a visible notification while it runs - this is a deliberate
 * OS privacy safeguard (the user must always be able to see screen capture is active and stop it),
 * not a hoop to work around.
 */
class ScreenShareService : Service() {

    companion object {
        const val EXTRA_RESULT_CODE = "resultCode"
        const val EXTRA_RESULT_DATA = "resultData"
        private const val CHANNEL_ID = "linksuite_screenshare"
        private const val NOTIFICATION_ID = 7421
        private const val FRAME_INTERVAL_MS = 150L // ~6-7 fps; smooth enough, modest bandwidth/CPU

        /** Set by the plugin before each frame is produced; cleared when the service stops. */
        @Volatile var onFrame: ((ByteArray) -> Unit)? = null
        @Volatile var onStopped: (() -> Unit)? = null
    }

    private var projection: MediaProjection? = null
    private var virtualDisplay: VirtualDisplay? = null
    private var imageReader: ImageReader? = null
    private val handlerThread = android.os.HandlerThread("ScreenShareCapture").apply { start() }
    private val handler = android.os.Handler(handlerThread.looper)
    private var lastCaptureAt = 0L

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        startForegroundCompat()
        try {
            val resultCode = intent?.getIntExtra(EXTRA_RESULT_CODE, 0) ?: 0
            val resultData = intent?.getParcelableExtra<Intent>(EXTRA_RESULT_DATA)
            if (resultData == null) { stopSelf(); return START_NOT_STICKY }

            val mgr = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
            val proj = mgr.getMediaProjection(resultCode, resultData)
            projection = proj
            proj.registerCallback(object : MediaProjection.Callback() {
                override fun onStop() { stopSelfCleanly() }
            }, handler)

            val metrics = resources.displayMetrics
            val width = metrics.widthPixels.coerceAtLeast(1)
            val height = metrics.heightPixels.coerceAtLeast(1)
            val reader = ImageReader.newInstance(width, height, PixelFormat.RGBA_8888, 2)
            imageReader = reader
            reader.setOnImageAvailableListener({ onImageAvailable(it) }, handler)

            virtualDisplay = proj.createVirtualDisplay(
                "LinkSuiteScreenShare", width, height, metrics.densityDpi,
                DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR,
                reader.surface, null, handler
            )
        } catch (e: Exception) {
            onStopped?.invoke()
            stopSelf()
        }
        return START_NOT_STICKY
    }

    private fun onImageAvailable(reader: ImageReader) {
        val image = try { reader.acquireLatestImage() } catch (e: Exception) { null } ?: return
        try {
            val now = System.currentTimeMillis()
            if (now - lastCaptureAt < FRAME_INTERVAL_MS) return // throttle: ImageReader can deliver faster than we want to send
            lastCaptureAt = now

            val plane = image.planes[0]
            val buffer = plane.buffer
            val pixelStride = plane.pixelStride
            val rowStride = plane.rowStride
            val rowPadding = rowStride - pixelStride * image.width

            val bitmap = android.graphics.Bitmap.createBitmap(
                image.width + rowPadding / pixelStride, image.height, android.graphics.Bitmap.Config.ARGB_8888
            )
            bitmap.copyPixelsFromBuffer(buffer)
            val cropped = if (rowPadding == 0) bitmap
                else android.graphics.Bitmap.createBitmap(bitmap, 0, 0, image.width, image.height).also { bitmap.recycle() }

            val out = java.io.ByteArrayOutputStream()
            cropped.compress(android.graphics.Bitmap.CompressFormat.JPEG, 60, out)
            cropped.recycle()
            onFrame?.invoke(out.toByteArray())
        } catch (e: Exception) {
            // One bad frame shouldn't take the whole session down.
        } finally {
            image.close()
        }
    }

    private fun startForegroundCompat() {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            nm.createNotificationChannel(
                NotificationChannel(CHANNEL_ID, "Screen sharing", NotificationManager.IMPORTANCE_LOW)
            )
        }
        val notification: Notification = NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle("Sharing your screen with your PC")
            .setContentText("Tap to stop in the LinkSuite app.")
            .setSmallIcon(android.R.drawable.ic_menu_share)
            .setOngoing(true)
            .build()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }
    }

    private fun stopSelfCleanly() {
        onStopped?.invoke()
        stopSelf()
    }

    override fun onDestroy() {
        try { virtualDisplay?.release() } catch (_: Exception) {}
        try { imageReader?.close() } catch (_: Exception) {}
        try { projection?.stop() } catch (_: Exception) {}
        handlerThread.quitSafely()
        super.onDestroy()
    }
}
