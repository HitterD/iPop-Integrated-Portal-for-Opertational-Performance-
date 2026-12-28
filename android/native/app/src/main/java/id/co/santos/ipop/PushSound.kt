package id.co.santos.ipop

/** Whether a push may be heard. Pure (no android.*), so the JVM checks compile it. */
object PushSound {
    /**
     * FCM data "sound" = "none": shown, without sound or vibration (a KPI mail). Missing or any other value: the
     * notification channel decides, as before.
     */
    fun silent(d: Map<String, String>): Boolean = d["sound"] == "none"
}
