package id.co.santos.ipop

import android.Manifest
import android.app.Notification
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import android.util.Log
import androidx.core.app.NotificationCompat

/**
 * Mockup frame 5: "Sedang menelepon" with Tutup / Bisukan. Runs as a foreground service of type microphone
 * so the WebView keeps capturing audio while the app is minimised (Android 11+ silences background mic
 * otherwise). If the service cannot start (mic not granted yet), the same notification is posted plainly.
 * 2.2.0: while the page's camera is on (Bridge.cameraStarted) the service also has the camera type and the
 * notification says "video call"; a voice call never declares camera (CallMedia.fgsType).
 */
class OngoingCallService : Service() {
    companion object {
        private const val TAG = "ongoing_call"
        private const val ID = 2

        /**
         * The foreground service really runs (set after startForeground succeeded, cleared in stop/onDestroy).
         * Read by Updater: only then does a call survive a new MainActivity with a mandatory block aside.
         */
        @Volatile var active = false; private set

        /** The call's name and whether the page's camera is on: kept so a camera change can restart the service. */
        @Volatile private var lastName = ""
        @Volatile var camera = false; private set

        fun start(c: Context, name: String) {
            lastName = name
            val i = Intent(c, OngoingCallService::class.java).putExtra("name", name).putExtra("camera", camera)
            try {
                if (!Perms.granted(c, Manifest.permission.RECORD_AUDIO)) throw IllegalStateException("mic not granted")
                c.startForegroundService(i)
            } catch (e: Exception) {
                Log.w(Ipop.TAG, "ongoing call FGS unavailable (running=$active): ${e.message}")
                if (CallMedia.onStartFailed(active).postPlainNotification) {
                    try { c.getSystemService(NotificationManager::class.java).notify(TAG, ID, build(c, name)) } catch (_: SecurityException) { }
                }
            }
        }

        /**
         * The page's 1:1 camera turned on / off. A running service calls startForeground again with the new type
         * (and the video / voice wording); before the call started only the flag is kept.
         */
        fun setCamera(c: Context, on: Boolean) {
            if (camera == on) return
            camera = on
            if (active) start(c, lastName)
        }

        fun stop(c: Context) {
            active = false
            camera = false
            c.stopService(Intent(c, OngoingCallService::class.java))
            c.getSystemService(NotificationManager::class.java).cancel(TAG, ID)
        }

        fun build(c: Context, name: String, video: Boolean = false): Notification {
            fun action(a: String) = PendingIntent.getBroadcast(c, a.hashCode(),
                Intent(c, ActionReceiver::class.java).setAction(a), PendingIntent.FLAG_IMMUTABLE)
            val open = PendingIntent.getActivity(c, 2, Intent(c, MainActivity::class.java)
                .addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP), PendingIntent.FLAG_IMMUTABLE)
            return NotificationCompat.Builder(c, Channels.ONGOING)
                .setSmallIcon(R.drawable.ic_stat_ipop)
                .setColor(c.getColor(R.color.call_green))
                .setColorized(true)
                .setContentTitle(c.getString(if (video) R.string.ongoing_title_video else R.string.ongoing_title))
                .setContentText(c.getString(R.string.ongoing_body, name.ifBlank { "iPop" }))
                .setUsesChronometer(true)
                .setWhen(System.currentTimeMillis())
                .setOngoing(true)
                .setCategory(NotificationCompat.CATEGORY_CALL)
                .setContentIntent(open)
                .addAction(R.drawable.ic_phone, c.getString(R.string.ongoing_hangup), action(ActionReceiver.CALL_HANGUP))
                .addAction(R.drawable.ic_mic, c.getString(R.string.ongoing_mute), action(ActionReceiver.CALL_MUTE))
                .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
                .build()
        }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val wantsCamera = intent?.getBooleanExtra("camera", false) == true
        val type = CallMedia.fgsType(Build.VERSION.SDK_INT, wantsCamera, Perms.granted(this, Manifest.permission.CAMERA))
        val n = build(this, intent?.getStringExtra("name").orEmpty(), video = (type and ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA) != 0 || (wantsCamera && Build.VERSION.SDK_INT < 30))
        try {
            if (Build.VERSION.SDK_INT >= 30) {
                startForeground(ID, n, type)
            } else {
                startForeground(ID, n)
            }
            active = true
        } catch (e: Exception) {
            // A failed camera on/off restart keeps the running microphone service as it is (CallMedia.onStartFailed).
            Log.w(Ipop.TAG, "startForeground failed (running=$active, type=$type): ${e.message}")
            val f = CallMedia.onStartFailed(active)
            if (f.postPlainNotification) {
                try { getSystemService(NotificationManager::class.java).notify(TAG, ID, n) } catch (_: SecurityException) { }
            }
            if (f.stopService) stopSelf()
        }
        return START_NOT_STICKY
    }

    override fun onDestroy() {
        active = false
        super.onDestroy()
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        // App swiped away: the WebView (and the call) is gone too.
        stop(this)
        super.onTaskRemoved(rootIntent)
    }
}
