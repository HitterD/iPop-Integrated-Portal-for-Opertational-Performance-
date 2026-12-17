package id.co.santos.ipop

/**
 * Pure rules for the incoming-call ring and the call volume keys (no android.*, checked by :checks:callChecks).
 *
 * 2.1.1: the ring is the CALLS channel sound itself (default ringtone, USAGE_NOTIFICATION_RINGTONE, insistent),
 * played by the system, so it keeps ringing while our process is in the background, frozen or killed, and the
 * system applies silent / vibrate / Do Not Disturb (its call policy) to it. [Ringer] only plays when the
 * notification could not be posted for a technical reason.
 */
object CallRing {
    // Same values as the public android.media.AudioManager constants (fixed API values).
    const val RINGER_MODE_SILENT = 0
    const val RINGER_MODE_VIBRATE = 1
    const val RINGER_MODE_NORMAL = 2
    const val STREAM_VOICE_CALL = 0
    const val STREAM_RING = 2
    const val USE_DEFAULT_STREAM_TYPE = Int.MIN_VALUE

    /**
     * Notifier.notify outcomes where the system did not take the call notification although the user allows
     * notifications: the app rings by itself. Never for "blocked-permission" / "blocked-channel" (the user
     * turned call alerts off) or "shown" (the channel already rings).
     */
    fun appRingerNeeded(outcome: String): Boolean = outcome == "not-active-after-notify" || outcome == "security-exception"

    /** The app ringer plays sound only in normal ringer mode; vibrate mode vibrates; silent does neither. */
    fun plays(ringerMode: Int): Boolean = ringerMode == RINGER_MODE_NORMAL
    fun vibrates(ringerMode: Int): Boolean = ringerMode == RINGER_MODE_NORMAL || ringerMode == RINGER_MODE_VIBRATE

    /** Volume keys in MainActivity: the call stream while a call (or Meeting Room) is live, otherwise Android decides. */
    fun volumeStream(callActive: Boolean): Int = if (callActive) STREAM_VOICE_CALL else USE_DEFAULT_STREAM_TYPE
}
