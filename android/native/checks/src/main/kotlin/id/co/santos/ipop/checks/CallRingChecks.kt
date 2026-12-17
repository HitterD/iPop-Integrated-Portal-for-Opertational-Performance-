package id.co.santos.ipop.checks

import id.co.santos.ipop.CallRing
import java.io.File
import java.net.URLClassLoader
import kotlin.system.exitProcess

/**
 * JVM checks for the pure call ring / volume rules (CallRing). `gradlew :checks:callChecks` (also part of `check`).
 * args[0] = the SDK's android.jar: CallRing's copies of the AudioManager constants are compared with the real ones.
 */
private var passed = 0
private val failures = mutableListOf<String>()

private fun t(name: String, block: () -> Unit) {
    try { block(); passed++; println("ok    $name") }
    catch (e: Throwable) { failures += name; println("FAIL  $name: ${e.javaClass.simpleName}: ${e.message}") }
}

private fun eq(expected: Any?, actual: Any?) { if (expected != actual) throw AssertionError("expected <$expected> got <$actual>") }

fun main(args: Array<String>) {
    t("app ringer only when the system did not take the notification") {
        eq(true, CallRing.appRingerNeeded("not-active-after-notify"))
        eq(true, CallRing.appRingerNeeded("security-exception"))
        eq(false, CallRing.appRingerNeeded("shown"))
        eq(false, CallRing.appRingerNeeded("blocked-permission"))
        eq(false, CallRing.appRingerNeeded("blocked-channel"))
    }
    t("ringer mode: sound only in normal, vibration in normal + vibrate, nothing in silent") {
        eq(true, CallRing.plays(CallRing.RINGER_MODE_NORMAL))
        eq(false, CallRing.plays(CallRing.RINGER_MODE_VIBRATE))
        eq(false, CallRing.plays(CallRing.RINGER_MODE_SILENT))
        eq(true, CallRing.vibrates(CallRing.RINGER_MODE_NORMAL))
        eq(true, CallRing.vibrates(CallRing.RINGER_MODE_VIBRATE))
        eq(false, CallRing.vibrates(CallRing.RINGER_MODE_SILENT))
    }
    t("volume keys: call stream during a call, Android default otherwise") {
        eq(CallRing.STREAM_VOICE_CALL, CallRing.volumeStream(true))
        eq(CallRing.USE_DEFAULT_STREAM_TYPE, CallRing.volumeStream(false))
    }
    t("constants equal android.media.AudioManager in the SDK's android.jar") {
        val jar = File(args.firstOrNull() ?: throw AssertionError("android.jar path missing"))
        if (!jar.isFile) throw AssertionError("not found: $jar")
        val cls = URLClassLoader(arrayOf(jar.toURI().toURL()), null).loadClass("android.media.AudioManager")
        fun real(name: String): Int = cls.getField(name).getInt(null)
        eq(real("RINGER_MODE_SILENT"), CallRing.RINGER_MODE_SILENT)
        eq(real("RINGER_MODE_VIBRATE"), CallRing.RINGER_MODE_VIBRATE)
        eq(real("RINGER_MODE_NORMAL"), CallRing.RINGER_MODE_NORMAL)
        eq(real("STREAM_VOICE_CALL"), CallRing.STREAM_VOICE_CALL)
        eq(real("STREAM_RING"), CallRing.STREAM_RING)
        eq(real("USE_DEFAULT_STREAM_TYPE"), CallRing.USE_DEFAULT_STREAM_TYPE)
    }
    println("\n$passed passed, ${failures.size} failed")
    if (failures.isNotEmpty()) exitProcess(1)
}
