package id.co.santos.ipop

import android.content.Intent
import id.co.santos.ipop.UpdateFile.Failure
import id.co.santos.ipop.UpdateManifest.Manifest
import id.co.santos.ipop.Updater.State

/** Debug builds only (MainActivity extras, see README "Debug QA"): any updater screen without a published release. */
internal object UpdateDebug {
    fun preview(a: MainActivity, i: Intent) {
        val notes = listOf("Chat opens faster on weak Wi-Fi", "Fixes a crash when joining a meeting from a notification")
        val st = i.getStringExtra("debug_state") ?: "offer"
        if (st == "success") { UpdateUi.showSuccess(a, BuildConfig.VERSION_NAME, notes); return }
        var m: Manifest? = Manifest(UpdateManifest.PACKAGE, if (i.getBooleanExtra("debug_pilot", false)) "pilot" else "stable",
            BuildConfig.VERSION_CODE + 1, "2.2.1", "0".repeat(64), 4_200_000, "/download/android/ipop-0.apk",
            i.getBooleanExtra("debug_mandatory", false), 0, notes, Long.MAX_VALUE)
        var state = when (st) {
            "permission" -> State.Permission
            "downloading" -> State.Downloading(1_800_000, 4_200_000, i.getBooleanExtra("debug_perm_done", false))
            "verifying" -> State.Verifying(fileOk = true)
            "ready" -> State.Ready
            "damaged" -> State.Error(Failure.DAMAGED)
            "unverified" -> State.Error(Failure.UNVERIFIED)
            "storage" -> State.Error(Failure.STORAGE, 12_600_000, 3_000_000)
            else -> State.Offer
        }
        if (st == "unverified-manifest") { m = null; state = State.Error(Failure.UNVERIFIED) }
        Updater.debugShow(a, m, state)
    }
}
