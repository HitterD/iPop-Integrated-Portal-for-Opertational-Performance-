package id.co.santos.ipop

/**
 * Pure logic of the call audio route (no android.* imports, so it compiles and runs on a plain JVM).
 * [AudioRouter] feeds it the devices the framework reports and applies what it decides.
 */
enum class RouteType(val wire: String) {
    EARPIECE("earpiece"), SPEAKER("speaker"), BLUETOOTH("bluetooth"), HEADSET("headset");

    companion object {
        fun fromWire(s: String): RouteType? = values().firstOrNull { it.wire == s }
    }
}

/** An output the phone can send call audio to. [id] is AudioDeviceInfo.getId(). */
data class RouteDevice(val id: Int, val type: RouteType, val name: String)

/** What the web sees. [id] is `earpiece`, `speaker` or `<type>:<deviceId>`. */
data class AudioRoute(val id: String, val type: RouteType, val label: String, val active: Boolean)

object AudioRoutes {
    private const val MODE_NORMAL = 0
    private const val MODE_IN_COMMUNICATION = 3

    /** AudioDeviceInfo.TYPE_* -> route type; null for outputs a call cannot use (HDMI, line out, A2DP-only is mapped below). */
    fun typeOf(androidType: Int): RouteType? = when (androidType) {
        1 -> RouteType.EARPIECE                       // TYPE_BUILTIN_EARPIECE
        2 -> RouteType.SPEAKER                        // TYPE_BUILTIN_SPEAKER
        3, 4, 11, 22 -> RouteType.HEADSET             // wired headset, wired headphones, USB device, USB headset
        7, 8, 23, 26 -> RouteType.BLUETOOTH           // SCO, A2DP, hearing aid, BLE headset
        else -> null
    }

    fun idOf(d: RouteDevice): String =
        if (d.type == RouteType.EARPIECE || d.type == RouteType.SPEAKER) d.type.wire else "${d.type.wire}:${d.id}"

    fun labelOf(d: RouteDevice): String = when (d.type) {
        RouteType.EARPIECE -> "Earpiece"
        RouteType.SPEAKER -> "Speaker"
        RouteType.BLUETOOTH -> d.name.trim().ifEmpty { "Bluetooth" }
        RouteType.HEADSET -> d.name.trim().ifEmpty { "Headset" }
    }

    /** Stable order for the sheet: earpiece, speaker, headset(s), bluetooth. One entry per device id and per route id. */
    fun ordered(devices: List<RouteDevice>): List<RouteDevice> =
        devices.distinctBy { it.id }.distinctBy { idOf(it) }.sortedBy { rank(it.type) }

    private fun rank(t: RouteType) = when (t) {
        RouteType.EARPIECE -> 0
        RouteType.SPEAKER -> 1
        RouteType.HEADSET -> 2
        RouteType.BLUETOOTH -> 3
    }

    fun build(devices: List<RouteDevice>, activeDeviceId: Int?): List<AudioRoute> =
        ordered(devices).map { AudioRoute(idOf(it), it.type, labelOf(it), activeDeviceId != null && it.id == activeDeviceId) }

    /** Route id (`bluetooth:42`, `speaker`) or a bare type (`bluetooth`, first device of that type). */
    fun resolve(devices: List<RouteDevice>, key: String): RouteDevice? {
        val k = key.trim().lowercase()
        if (k.isEmpty()) return null
        val list = ordered(devices)
        list.firstOrNull { idOf(it) == k }?.let { return it }
        return RouteType.fromWire(k)?.let { t -> list.firstOrNull { it.type == t } }
    }

    /**
     * What to switch to when a call starts or a device appears: Bluetooth, then wired; otherwise leave the system choice.
     * Without [allowBluetooth] (BLUETOOTH_CONNECT not granted) Bluetooth is skipped and a wired headset still wins.
     */
    fun preferred(devices: List<RouteDevice>, allowBluetooth: Boolean = true): RouteDevice? {
        val list = ordered(devices)
        return (if (allowBluetooth) list.firstOrNull { it.type == RouteType.BLUETOOTH } else null)
            ?: list.firstOrNull { it.type == RouteType.HEADSET }
    }

    /** Devices in [now] that were not in [before]. */
    fun added(before: List<RouteDevice>, now: List<RouteDevice>): List<RouteDevice> {
        val ids = before.map { it.id }.toSet()
        return now.filter { it.id !in ids }
    }

    /** API < 31 lists A2DP and SCO (and every paired headset) separately; keep one Bluetooth entry. */
    fun collapseBluetooth(devices: List<RouteDevice>): List<RouteDevice> {
        val bt = devices.filter { it.type == RouteType.BLUETOOTH }
        if (bt.size < 2) return devices
        val keep = bt.firstOrNull { it.name.isNotBlank() } ?: bt.first()
        return devices.filter { it.type != RouteType.BLUETOOTH } + keep
    }

    /**
     * API < 31: AudioManager only exposes flags, so work out which device they mean. [choice] is the route we
     * set ourselves (SCO connects asynchronously, so isBluetoothScoOn lags behind it).
     */
    fun legacyActive(devices: List<RouteDevice>, choice: RouteType?, scoOn: Boolean, speakerOn: Boolean): RouteDevice? {
        fun of(t: RouteType) = ordered(devices).firstOrNull { it.type == t }
        choice?.let { c -> of(c)?.let { return it } }
        if (scoOn) of(RouteType.BLUETOOTH)?.let { return it }
        if (speakerOn) of(RouteType.SPEAKER)?.let { return it }
        return of(RouteType.HEADSET) ?: of(RouteType.EARPIECE) ?: of(RouteType.SPEAKER)
    }

    /** AudioManager.mode to put back after a call; never leave a stale MODE_IN_COMMUNICATION behind. */
    fun modeToRestore(before: Int): Int = if (before == MODE_IN_COMMUNICATION) MODE_NORMAL else before

    fun toJson(routes: List<AudioRoute>): String = routes.joinToString(",", "[", "]") {
        "{\"id\":${q(it.id)},\"type\":${q(it.type.wire)},\"label\":${q(it.label)},\"active\":${it.active}}"
    }

    /** JSON string literal; also safe to paste into JavaScript (U+2028/2029 escaped). */
    fun q(s: String): String {
        val b = StringBuilder("\"")
        for (c in s) when {
            c == '"' -> b.append("\\\"")
            c == '\\' -> b.append("\\\\")
            c < ' ' || c == '\u2028' || c == '\u2029' -> b.append("\\u%04x".format(c.code))
            else -> b.append(c)
        }
        return b.append('"').toString()
    }
}
