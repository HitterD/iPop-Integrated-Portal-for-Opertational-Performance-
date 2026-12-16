package id.co.santos.ipop

import android.Manifest
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.util.Log

/**
 * Where call audio goes (earpiece / speaker / Bluetooth / wired headset) for the WebView call.
 * The page drives it through window.iPopAndroid (Bridge.kt): getAudioRoutes, setAudioRoute, resetAudioRoute.
 * Pure decisions live in [AudioRoutes]; this class talks to AudioManager.
 *
 * API 31+: getAvailableCommunicationDevices + setCommunicationDevice. API 26-30: setSpeakerphoneOn and
 * Bluetooth SCO. Bridge calls arrive on a binder thread, callbacks on the main thread, hence @Synchronized.
 */
class AudioRouter(private val a: MainActivity) {
    companion object {
        const val REQ_BLUETOOTH = 13
        private const val TAG = "iPopAudio"
    }

    private val am: AudioManager = a.getSystemService(AudioManager::class.java)
    private val main = Handler(Looper.getMainLooper())
    private var active = false
    private var prevMode = AudioManager.MODE_NORMAL
    private var choice: RouteDevice? = null
    private var known: List<RouteDevice> = emptyList()
    private var lastJson = ""

    private val deviceCallback = object : AudioDeviceCallback() {
        override fun onAudioDevicesAdded(added: Array<out AudioDeviceInfo>?) = devicesChanged()
        override fun onAudioDevicesRemoved(removed: Array<out AudioDeviceInfo>?) = devicesChanged()
    }
    private val commListener: Any? = if (Build.VERSION.SDK_INT >= 31) AudioManager.OnCommunicationDeviceChangedListener { emit() } else null

    // ── what the page calls ──

    /** Call started: put the phone in call mode and take Bluetooth / a wired headset when one is connected. */
    @Synchronized fun begin() {
        if (active) return
        active = true
        prevMode = am.mode
        am.mode = AudioManager.MODE_IN_COMMUNICATION
        known = devices()
        am.registerAudioDeviceCallback(deviceCallback, main)
        if (Build.VERSION.SDK_INT >= 31) am.addOnCommunicationDeviceChangedListener({ main.post(it) }, commListener as AudioManager.OnCommunicationDeviceChangedListener)
        if (!askBluetooth(known)) AudioRoutes.preferred(known)?.let { choose(it) }
        emit()
    }

    @Synchronized fun routesJson(): String {
        val devs = devices()
        return AudioRoutes.toJson(AudioRoutes.build(devs, activeId(devs)))
    }

    /** [key] is a route id from getAudioRoutes or a bare type (`speaker`); false if it is not available or the OS refuses. */
    @Synchronized fun set(key: String): Boolean {
        begin()
        val d = AudioRoutes.resolve(devices(), key) ?: return false
        val ok = choose(d)
        main.post { emit() }
        return ok
    }

    /** Call finished: hand audio back to the system and restore the mode. Safe to call twice. */
    @Synchronized fun reset() {
        if (!active) return
        active = false
        try { am.unregisterAudioDeviceCallback(deviceCallback) } catch (_: Exception) { }
        if (Build.VERSION.SDK_INT >= 31) {
            try { am.removeOnCommunicationDeviceChangedListener(commListener as AudioManager.OnCommunicationDeviceChangedListener) } catch (_: Exception) { }
            try { am.clearCommunicationDevice() } catch (_: Exception) { }
        } else legacyClear()
        am.mode = AudioRoutes.modeToRestore(prevMode)
        choice = null
        known = emptyList()
        lastJson = ""
    }

    /** Result of the one-time BLUETOOTH_CONNECT request (MainActivity.onRequestPermissionsResult). */
    @Synchronized fun onBluetoothPermission() {
        if (!active) return
        known = devices()
        AudioRoutes.preferred(known)?.let { choose(it) }
        emit()
    }

    // ── internals ──

    @Suppress("DEPRECATION")
    private fun devices(): List<RouteDevice> {
        val infos: List<AudioDeviceInfo> = if (Build.VERSION.SDK_INT >= 31) am.availableCommunicationDevices
            else am.getDevices(AudioManager.GET_DEVICES_OUTPUTS).toList()
        val all = infos.mapNotNull { i -> AudioRoutes.typeOf(i.type)?.let { RouteDevice(i.id, it, i.productName?.toString().orEmpty()) } }
        return if (Build.VERSION.SDK_INT >= 31) all else AudioRoutes.collapseBluetooth(all)
    }

    @Suppress("DEPRECATION")
    private fun activeId(devs: List<RouteDevice>): Int? =
        if (Build.VERSION.SDK_INT >= 31) am.communicationDevice?.id
        else AudioRoutes.legacyActive(devs, choice?.type, am.isBluetoothScoOn, am.isSpeakerphoneOn)?.id

    @Suppress("DEPRECATION")
    private fun choose(d: RouteDevice): Boolean {
        return try {
            if (Build.VERSION.SDK_INT >= 31) {
                val real = am.availableCommunicationDevices.firstOrNull { it.id == d.id } ?: return false
                am.setCommunicationDevice(real).also { if (it) choice = d }
            } else {
                legacyClear()
                when (d.type) {
                    RouteType.SPEAKER -> am.isSpeakerphoneOn = true
                    RouteType.BLUETOOTH -> {
                        if (!am.isBluetoothScoAvailableOffCall) return false
                        am.startBluetoothSco()
                        am.isBluetoothScoOn = true
                    }
                    else -> { } // earpiece / wired: speaker off + SCO off is the default route
                }
                choice = d
                true
            }
        } catch (e: Exception) {
            Log.w(TAG, "route ${d.type} failed: ${e.message}")
            false
        }
    }

    @Suppress("DEPRECATION")
    private fun legacyClear() {
        try { if (am.isBluetoothScoOn) am.isBluetoothScoOn = false; am.stopBluetoothSco() } catch (_: Exception) { }
        try { am.isSpeakerphoneOn = false } catch (_: Exception) { }
    }

    @Synchronized private fun devicesChanged() {
        if (!active) return
        val now = devices()
        val fresh = AudioRoutes.added(known, now)
        known = now
        val gone = choice?.let { c -> now.none { it.id == c.id } } == true
        if (gone) { choice = null; if (Build.VERSION.SDK_INT < 31) legacyClear() }
        if (!askBluetooth(fresh)) AudioRoutes.preferred(fresh)?.let { choose(it) }
        emit()
    }

    /** BLUETOOTH_CONNECT (API 31+) is asked once, and only when a Bluetooth device is actually connected. */
    private fun askBluetooth(devs: List<RouteDevice>): Boolean {
        if (Build.VERSION.SDK_INT < 31 || devs.none { it.type == RouteType.BLUETOOTH }) return false
        if (Perms.granted(a, Manifest.permission.BLUETOOTH_CONNECT)) return false
        if (Ipop.prefs(a).getBoolean("asked:${Manifest.permission.BLUETOOTH_CONNECT}", false)) return false
        Perms.markAsked(a, Manifest.permission.BLUETOOTH_CONNECT)
        a.runOnUiThread { a.requestPermissions(arrayOf(Manifest.permission.BLUETOOTH_CONNECT), REQ_BLUETOOTH) }
        return true
    }

    /** Tell the page (window.ipopNative.onAudioRoutesChanged(routes)) when the list or the active route changed. */
    @Synchronized private fun emit() {
        if (!active) return
        val json = routesJson()
        if (json == lastJson) return
        lastJson = json
        a.runOnUiThread {
            if (!Ipop.isIpop(a.currentUrl)) return@runOnUiThread
            a.web.evaluateJavascript("(function(){var n=window.ipopNative;if(n&&typeof n.onAudioRoutesChanged==='function')n.onAudioRoutesChanged($json)})()", null)
        }
    }
}
