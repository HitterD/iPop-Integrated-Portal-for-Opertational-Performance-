package id.co.santos.ipop

import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.Log
import id.co.santos.ipop.UpdateFile.Failure
import java.io.File
import java.security.MessageDigest

/**
 * Installs the verified APK through a PackageInstaller session (replaces the deprecated ACTION_VIEW of an APK).
 * There is no silent install: the session returns STATUS_PENDING_USER_ACTION and Android shows its own
 * confirmation, which the receiver starts. On success Android replaces the app and the process ends; the
 * "iPop updated to X" sheet appears on the next launch (Updater.onResume).
 */
internal object UpdateInstaller {
    const val ACTION = "id.co.santos.ipop.UPDATE_STATUS"

    /** Outcome for the UI: null failure = the user backed out of Android's dialog (back to Ready). */
    sealed class Outcome {
        object Confirming : Outcome()
        object Aborted : Outcome()
        object Succeeded : Outcome()
        data class Failed(val failure: Failure) : Outcome()
    }

    @Volatile var listener: ((Outcome) -> Unit)? = null
    private val main = Handler(Looper.getMainLooper())

    fun post(o: Outcome) { main.post { listener?.invoke(o) } }

    /** Background thread. Writes the APK into a new session and commits it; the result arrives in [StatusReceiver]. */
    /** Thrown when the bytes written into the session are not the verified APK (changed after verification). */
    private class ChangedOnDisk : Exception("APK changed after verification")

    fun install(c: Context, f: File, sha256: String) {
        val pi = c.packageManager.packageInstaller
        // Drop sessions an earlier attempt left behind (they hold a copy of the APK).
        pi.mySessions.forEach { s -> try { pi.abandonSession(s.sessionId) } catch (_: Exception) { } }
        val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply {
            setAppPackageName(c.packageName)
            setSize(f.length())
            if (Build.VERSION.SDK_INT >= 31) setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_REQUIRED)
        }
        var id = -1
        try {
            id = pi.createSession(params)
            pi.openSession(id).use { s ->
                // Hash exactly the bytes handed to Android and compare with the manifest before commit.
                val md = MessageDigest.getInstance("SHA-256")
                s.openWrite("ipop.apk", 0, f.length()).use { out ->
                    f.inputStream().use { input ->
                        val buf = ByteArray(64 * 1024)
                        while (true) { val n = input.read(buf); if (n < 0) break; md.update(buf, 0, n); out.write(buf, 0, n) }
                    }
                    s.fsync(out)
                }
                if (UpdateFile.hex(md.digest()) != sha256) throw ChangedOnDisk()
                val flags = PendingIntent.FLAG_UPDATE_CURRENT or (if (Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0)
                val status = PendingIntent.getBroadcast(c, id,
                    Intent(c, StatusReceiver::class.java).setAction(ACTION).setPackage(c.packageName), flags)
                s.commit(status.intentSender)
            }
        } catch (e: Exception) {
            Log.w(Ipop.TAG, "install session failed: ${e.javaClass.simpleName}: ${e.message}")
            if (id >= 0) try { pi.abandonSession(id) } catch (_: Exception) { }
            val storage = e.message?.contains("space", ignoreCase = true) == true || e.message?.contains("ENOSPC") == true
            post(Outcome.Failed(if (storage && e !is ChangedOnDisk) Failure.STORAGE else Failure.DAMAGED))
        }
    }

    /** PackageInstaller status -> UI outcome. */
    fun outcomeOf(status: Int): Outcome = when (status) {
        PackageInstaller.STATUS_SUCCESS -> Outcome.Succeeded
        PackageInstaller.STATUS_FAILURE_ABORTED -> Outcome.Aborted
        PackageInstaller.STATUS_FAILURE_STORAGE -> Outcome.Failed(Failure.STORAGE)
        PackageInstaller.STATUS_FAILURE_CONFLICT, PackageInstaller.STATUS_FAILURE_INCOMPATIBLE,
        PackageInstaller.STATUS_FAILURE_BLOCKED -> Outcome.Failed(Failure.UNVERIFIED)
        else -> Outcome.Failed(Failure.DAMAGED) // STATUS_FAILURE / _INVALID / _TIMEOUT
    }

    class StatusReceiver : BroadcastReceiver() {
        override fun onReceive(c: Context, i: Intent) {
            if (i.action != ACTION) return
            val status = i.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)
            Log.i(Ipop.TAG, "install status $status ${i.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE) ?: ""}")
            if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
                @Suppress("DEPRECATION")
                val confirm = (if (Build.VERSION.SDK_INT >= 33) i.getParcelableExtra(Intent.EXTRA_INTENT, Intent::class.java)
                    else i.getParcelableExtra(Intent.EXTRA_INTENT)) ?: run { post(Outcome.Failed(Failure.DAMAGED)); return }
                try {
                    c.startActivity(confirm.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                    post(Outcome.Confirming)
                } catch (e: Exception) {
                    Log.w(Ipop.TAG, "confirm dialog: ${e.message}")
                    post(Outcome.Aborted)
                }
                return
            }
            post(outcomeOf(status))
        }
    }
}
