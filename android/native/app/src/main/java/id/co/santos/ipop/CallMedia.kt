package id.co.santos.ipop

/**
 * Pure rules for a 1:1 video call in the app (no android.* here, so :checks:callChecks runs them on the JVM).
 *  - Which foreground-service types the ongoing call runs with: microphone always (Android 11+), camera only while the
 *    page's camera is on AND the CAMERA permission is granted (Android 14 refuses a camera-type service without it; a
 *    voice call never declares camera).
 *  - Is the active network metered (mobile data): Low data on the page (webrtc-quality.js) asks this through
 *    iPopAndroid.isMetered(), because the WebView does not always report the network type.
 */
object CallMedia {
    /** Copies of android.content.pm.ServiceInfo constants (checked against the SDK's android.jar). */
    const val FOREGROUND_SERVICE_TYPE_CAMERA = 64
    const val FOREGROUND_SERVICE_TYPE_MICROPHONE = 128

    /** 0 = start without a type (before Android 11 the microphone / camera types do not exist). */
    fun fgsType(sdk: Int, cameraOn: Boolean, cameraGranted: Boolean): Int {
        if (sdk < 30) return 0
        var type = FOREGROUND_SERVICE_TYPE_MICROPHONE
        if (cameraOn && cameraGranted) type = type or FOREGROUND_SERVICE_TYPE_CAMERA
        return type
    }

    /**
     * hasCaps = the active network's capabilities could be read; notMetered / temporarilyNotMetered = its
     * NET_CAPABILITY_NOT_METERED / _TEMPORARILY_NOT_METERED; fallback = ConnectivityManager.isActiveNetworkMetered.
     */
    /**
     * What to do when (re)starting the ongoing-call foreground service fails, e.g. ForegroundServiceStartNotAllowedException
     * (Android 12+ from the background) or a camera type the OS refuses. serviceRunning = the service is already in the
     * foreground (OngoingCallService.active): a failed camera on/off restart then leaves that healthy microphone service
     * and its one notification alone (stopping it would let Android 11+ silence the call's mic in the background, and a
     * tagged plain notification would sit next to the untagged service one). Only a first start falls back to the plain
     * notification and stops the half-started service.
     */
    data class StartFailure(val postPlainNotification: Boolean, val stopService: Boolean)

    fun onStartFailed(serviceRunning: Boolean): StartFailure =
        if (serviceRunning) StartFailure(postPlainNotification = false, stopService = false)
        else StartFailure(postPlainNotification = true, stopService = true)

    fun metered(hasCaps: Boolean, notMetered: Boolean, temporarilyNotMetered: Boolean, fallback: Boolean): Boolean =
        if (!hasCaps) fallback else !(notMetered || temporarilyNotMetered)
}
