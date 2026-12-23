package id.co.santos.ipop.checks

import id.co.santos.ipop.CallMedia
import id.co.santos.ipop.CallRing
import id.co.santos.ipop.PushSound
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
    t("video call service: microphone always, camera only while the camera is on and granted") {
        val mic = CallMedia.FOREGROUND_SERVICE_TYPE_MICROPHONE
        val cam = CallMedia.FOREGROUND_SERVICE_TYPE_CAMERA
        eq(mic, CallMedia.fgsType(34, cameraOn = false, cameraGranted = true))   // voice call: never declares camera
        eq(mic or cam, CallMedia.fgsType(34, cameraOn = true, cameraGranted = true))
        eq(mic, CallMedia.fgsType(34, cameraOn = true, cameraGranted = false))   // Android 14 would refuse camera
        eq(mic or cam, CallMedia.fgsType(30, cameraOn = true, cameraGranted = true))
        eq(0, CallMedia.fgsType(29, cameraOn = true, cameraGranted = true))      // no such types before Android 11
    }
    t("failed camera on/off restart of a running service: keeps it, no second notification") {
        val running = CallMedia.onStartFailed(serviceRunning = true)
        eq(false, running.stopService)              // stopSelf would end the healthy mic service (background mic muted)
        eq(false, running.postPlainNotification)    // the service's own (untagged) notification stays the only one
        val first = CallMedia.onStartFailed(serviceRunning = false)
        eq(true, first.postPlainNotification)       // first start (e.g. mic not granted): plain "on a call" notification
        eq(true, first.stopService)
    }
    t("metered: not-metered (or temporarily) wins; without capabilities the system's answer") {
        eq(false, CallMedia.metered(hasCaps = true, notMetered = true, temporarilyNotMetered = false, fallback = true))
        eq(false, CallMedia.metered(hasCaps = true, notMetered = false, temporarilyNotMetered = true, fallback = true))
        eq(true, CallMedia.metered(hasCaps = true, notMetered = false, temporarilyNotMetered = false, fallback = false))
        eq(true, CallMedia.metered(hasCaps = false, notMetered = true, temporarilyNotMetered = true, fallback = true))
        eq(false, CallMedia.metered(hasCaps = false, notMetered = false, temporarilyNotMetered = false, fallback = false))
    }
    t("CallMedia constants equal android.content.pm.ServiceInfo in the SDK's android.jar") {
        val jar = File(args.firstOrNull() ?: throw AssertionError("android.jar path missing"))
        val cls = URLClassLoader(arrayOf(jar.toURI().toURL()), null).loadClass("android.content.pm.ServiceInfo")
        eq(cls.getField("FOREGROUND_SERVICE_TYPE_CAMERA").getInt(null), CallMedia.FOREGROUND_SERVICE_TYPE_CAMERA)
        eq(cls.getField("FOREGROUND_SERVICE_TYPE_MICROPHONE").getInt(null), CallMedia.FOREGROUND_SERVICE_TYPE_MICROPHONE)
    }
    t("push sound: only sound=none is silent; missing or anything else sounds as before") {
        eq(true, PushSound.silent(mapOf("kind" to "notif", "sound" to "none")))
        eq(false, PushSound.silent(mapOf("kind" to "notif")))
        eq(false, PushSound.silent(mapOf("sound" to "normal")))
        eq(false, PushSound.silent(mapOf("sound" to "long")))
        eq(false, PushSound.silent(mapOf("sound" to "")))
    }
    println("\n$passed passed, ${failures.size} failed")
    if (failures.isNotEmpty()) exitProcess(1)
}
