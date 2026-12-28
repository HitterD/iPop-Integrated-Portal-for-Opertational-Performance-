package id.co.santos.ipop

import android.app.NotificationManager
import android.webkit.JavascriptInterface

/**
 * window.iPopAndroid. Every method first checks that the top page is https://ipop.santos.co.id
 * (MainActivity.currentUrl, kept on the UI thread; WebView.getUrl() may not be called from here).
 */
class Bridge(private val a: MainActivity) {
    private fun allowed() = Ipop.isIpop(a.currentUrl)

    @JavascriptInterface fun getAppVersion(): String = if (allowed()) BuildConfig.VERSION_NAME else ""

    /**
     * 2.2.0+: this app supports 1:1 video calls (camera service type, isMetered). The page switches 1:1 video on for
     * the app with it (webrtc-video.js); an older app has no such method, so the page keeps video off there.
     */
    @JavascriptInterface fun supportsVideo(): Boolean = allowed()

    /** The page's 1:1 camera is on: the ongoing-call service gets the camera type (kept when the app goes to the back). */
    @JavascriptInterface fun cameraStarted() {
        if (!allowed()) return
        a.runOnUiThread { OngoingCallService.setCamera(a, true) }
    }

    /** ...and off again: back to a microphone-only service. callEnded / sign-out reset it too. */
    @JavascriptInterface fun cameraStopped() {
        if (!allowed()) return
        a.runOnUiThread { OngoingCallService.setCamera(a, false) }
    }

    /** Mobile data (or another metered network): the page lowers its video quality and shows "Low data". */
    @JavascriptInterface fun isMetered(): Boolean = allowed() && Net.isMetered(a)

    @JavascriptInterface fun getFcmToken(): String = if (allowed()) Push.token(a) else ""

    @JavascriptInterface fun setSession(accessToken: String?, expiresAtEpochMs: Double) {
        if (!allowed()) return
        Session.set(a, accessToken, expiresAtEpochMs.toLong())
    }

    @JavascriptInterface fun onSignedIn() {
        if (!allowed()) return
        a.runOnUiThread { a.withPageToken { bearer -> if (bearer != null) Push.register(a, bearer) } }
    }

    @JavascriptInterface fun onSignedOut() {
        if (!allowed()) return
        val bearer = Session.token(a)
        Push.unregister(a, bearer)
        a.runOnUiThread { a.resetAudio() }
        Session.clear(a)
        ChatStore.clearAll(a)
        a.getSystemService(NotificationManager::class.java).cancelAll()
        OngoingCallService.stop(a)
        Updater.onCallEnded() // signed out: no call any more, a mandatory block may return
    }

    @JavascriptInterface fun openSettings(kind: String?) {
        if (!allowed()) return
        a.runOnUiThread { Perms.openSettings(a, kind ?: "") }
    }

    @JavascriptInterface fun getPermissionState(): String = if (allowed()) Perms.stateJson(a) else "{}"

    /** Launcher badges on Android follow the app's notifications; nothing extra to do. */
    @JavascriptInterface fun setBadge(@Suppress("UNUSED_PARAMETER") n: Int) { }

    @JavascriptInterface fun callStarted(name: String?) {
        if (!allowed()) return
        a.runOnUiThread { OngoingCallService.start(a, name ?: ""); a.audio.begin(); Notifier.stopRinging(a) }
        Updater.onCallStarted() // a mandatory update block steps aside for the call
    }

    @JavascriptInterface fun callEnded() {
        if (!allowed()) return
        a.runOnUiThread { OngoingCallService.stop(a); a.resetAudio() }
        Updater.onCallEnded() // ...and comes back once it is over
    }

    /** JSON `[{"id","type":"earpiece|speaker|bluetooth|headset","label","active"}]`: where call audio can go now. */
    @JavascriptInterface fun getAudioRoutes(): String = if (allowed()) a.audio.routesJson() else "[]"

    /** [type] = a route id from getAudioRoutes, or a bare type (`speaker`). false = not available / refused. */
    @JavascriptInterface fun setAudioRoute(type: String?): Boolean = allowed() && a.audio.set(type.orEmpty())

    /** Call over: give audio back to the system and restore the audio mode (callEnded does this too). */
    @JavascriptInterface fun resetAudioRoute() {
        if (!allowed()) return
        a.runOnUiThread { a.resetAudio() }
    }

    /**
     * Real end-to-end test: POST /api/push/test with the page's bearer token; the server queues a "test"
     * push to every device of this user, so this phone gets it back through FCM. The HTTP status is shown
     * as a toast and also dispatched as window 'ipop-native' {action:'test', status}.
     */
    @JavascriptInterface fun sendTestNotification() {
        if (!allowed()) return
        a.runOnUiThread {
            a.withPageToken { bearer ->
                if (bearer == null) { a.nativeResult("test", 401); return@withPageToken }
                Http.bg("push-test") {
                    val code = try { Http.request("POST", "${Ipop.BASE}/api/push/test", "{}", bearer).code } catch (_: Exception) { 0 }
                    android.util.Log.i(Ipop.TAG, "push test -> $code")
                    a.runOnUiThread { a.nativeResult("test", code) }
                }
            }
        }
    }

    /** Used by the download shim for blob:/data: links (see Downloads.JS_SHIM). */
    @JavascriptInterface fun saveBase64(name: String?, mime: String?, base64: String?) {
        if (!allowed() || base64.isNullOrEmpty()) return
        Downloads.saveBase64(a, name ?: "download", mime, base64)
    }
}
