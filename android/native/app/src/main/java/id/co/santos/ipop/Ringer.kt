package id.co.santos.ipop

import android.content.Context
import android.media.AudioAttributes
import android.media.AudioManager
import android.media.Ringtone
import android.media.RingtoneManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import android.provider.Settings
import android.util.Log

/**
 * Fallback incoming-call ring (looping ringtone + vibration until answered / declined / 45 s / close push).
 * Since 2.1.1 the CALLS channel itself rings (system-played, see [CallRing]); this plays only when the call
 * notification could not be posted ([CallRing.appRingerNeeded]). Follows the ringer mode: sound only in
 * normal mode, vibration in normal and vibrate mode, nothing in silent.
 */
object Ringer {
    private const val REPLAY_MS = 1_500L
    private val main = Handler(Looper.getMainLooper())
    private var ringtone: Ringtone? = null
    private var vibrator: Vibrator? = null
    @Volatile var activeTag: String? = null; private set
    private val timeout = Runnable { activeTag?.let { stop(it) } }

    /** API 26-27 have no Ringtone.setLooping: start it again whenever it finished. */
    private val replay = object : Runnable {
        override fun run() {
            val r = ringtone ?: return
            try { if (!r.isPlaying) r.play() } catch (_: Exception) { }
            main.postDelayed(this, REPLAY_MS)
        }
    }

    fun start(c: Context, tag: String, timeoutMs: Long) = main.post {
        if (activeTag == tag) return@post
        stopNow()
        activeTag = tag
        val mode = c.getSystemService(AudioManager::class.java).ringerMode
        if (CallRing.plays(mode)) {
            try {
                // DEFAULT_RINGTONE_URI is served from the system's ringtone cache, so a ringtone file on shared
                // storage plays without READ_MEDIA_AUDIO (getActualDefaultRingtoneUri would point at that file).
                ringtone = RingtoneManager.getRingtone(c, Settings.System.DEFAULT_RINGTONE_URI)?.apply {
                    audioAttributes = AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_NOTIFICATION_RINGTONE)
                        .setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION).build()
                    if (Build.VERSION.SDK_INT >= 28) isLooping = true // API 28; 26-27 use [replay]
                    play()
                }
                if (Build.VERSION.SDK_INT < 28) main.postDelayed(replay, REPLAY_MS)
            } catch (e: Exception) {
                Log.w(Ipop.TAG, "ringtone failed: ${e.message}")
            }
        }
        if (CallRing.vibrates(mode)) {
            vibrator = (if (Build.VERSION.SDK_INT >= 31)
                c.getSystemService(VibratorManager::class.java).defaultVibrator
            else @Suppress("DEPRECATION") c.getSystemService(Vibrator::class.java))
            val attrs = AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_NOTIFICATION_RINGTONE).build()
            @Suppress("DEPRECATION")
            vibrator?.vibrate(VibrationEffect.createWaveform(longArrayOf(0, 800, 400, 800), 0), attrs)
        }
        main.removeCallbacks(timeout)
        main.postDelayed(timeout, timeoutMs)
    }

    /** Stop if [tag] is the ringing call (or always when tag is null). */
    fun stop(tag: String?) = main.post {
        if (tag == null || tag == activeTag) stopNow()
    }

    private fun stopNow() {
        main.removeCallbacks(timeout)
        main.removeCallbacks(replay)
        try { ringtone?.stop() } catch (_: Exception) { }
        try { vibrator?.cancel() } catch (_: Exception) { }
        ringtone = null; vibrator = null; activeTag = null
    }
}
