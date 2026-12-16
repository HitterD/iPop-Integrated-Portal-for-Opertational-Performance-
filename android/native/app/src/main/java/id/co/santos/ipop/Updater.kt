package id.co.santos.ipop

import android.content.Intent
import android.net.Uri
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.provider.Settings
import android.util.Log
import id.co.santos.ipop.UpdateFile.Failure
import id.co.santos.ipop.UpdateManifest.Manifest
import id.co.santos.ipop.UpdateManifest.Reason
import id.co.santos.ipop.UpdateManifest.Verdict
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.lang.ref.WeakReference
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Self-update controller (mockup reports/android-updater/mockup, contract kontrak-manifest.md).
 * Checks on MainActivity onCreate and onResume: at most every 6 h after a successful answer, but on every resume
 * (30 s apart) while a mandatory update is pending. Optional updates use the bottom sheet (UpdateUi); mandatory
 * ones put a full-screen block over the app (UpdateBlock) that steps aside during a call and comes back after it.
 */
internal object Updater {
    private const val INTERVAL_MS = 6 * 60 * 60 * 1000L
    private const val RETRY_GAP_MS = 30_000L
    private const val ANSWER_PASS_MS = 90_000L
    private const val K_CHECKED = "update_checked"
    private const val K_BODY = "update_body"
    private const val K_TARGET = "update_target"
    private val main = Handler(Looper.getMainLooper())

    /** What the sheet / block shows. */
    sealed class State {
        object Offer : State()
        object Permission : State()
        data class Downloading(val read: Long, val total: Long, val permJustGranted: Boolean) : State()
        data class Verifying(val fileOk: Boolean) : State()
        object Ready : State()
        object Installing : State()
        data class Error(val failure: Failure, val needBytes: Long = 0, val freeBytes: Long = 0) : State()
    }

    /** Null manifest = the release answer itself failed verification ("Update can't be verified", nothing to offer). */
    var manifest: Manifest? = null; private set
    var state: State = State.Offer; private set
    val mandatory get() = manifest?.mandatoryFor(BuildConfig.VERSION_CODE) == true

    private var activity: WeakReference<MainActivity>? = null
    private var file: File? = null
    private var cancel = AtomicBoolean(false)
    private var inFlight = false
    private var lastAttempt = 0L
    private var confirmingSince = 0L
    @Volatile private var callActive = false
    private var answerUntil = 0L
    private var preview = false

    // ── entry points from MainActivity / Bridge ──

    fun onCreate(a: MainActivity, intent: Intent?) {
        activity = WeakReference(a)
        noteIntent(intent)
        UpdateInstaller.listener = ::onInstallOutcome
        restoreStored(a)
        refresh(a)
        maybeCheck(a)
    }

    fun onResume(a: MainActivity) {
        activity = WeakReference(a)
        if (showSuccessOnce(a)) return
        if (state == State.Permission && a.packageManager.canRequestPackageInstalls()) startDownload(permJustGranted = true)
        (state as? State.Error)?.takeIf { it.failure == Failure.STORAGE }?.let { _ ->
            // Back from Storage settings: re-check free space (enough -> offer again, else the new numbers).
            val m = manifest
            val short = m?.let { UpdateDownloader.storageShortfall(a, it) }
            state = if (m == null || short == null) State.Offer else State.Error(Failure.STORAGE, short.needBytes, short.freeBytes)
        }
        if (state == State.Installing && confirmingSince > 0) {
            // Back from Android's dialog without a status broadcast (some versions never send ABORTED).
            main.postDelayed({ if (state == State.Installing && confirmingSince > 0) set(State.Ready) }, 1500)
        }
        refresh(a)
        maybeCheck(a)
    }

    fun noteIntent(i: Intent?) {
        val url = i?.getStringExtra("url") ?: return
        if (url.startsWith("/calls?answer=")) {
            // Answering a call from the call screen: let the call page through until callStarted arrives.
            answerUntil = SystemClock.elapsedRealtime() + ANSWER_PASS_MS
            main.postDelayed({ activity?.get()?.let { refresh(it) } }, ANSWER_PASS_MS + 500)
        }
    }

    fun onCallStarted() { main.post { callActive = true; answerUntil = 0; activity?.get()?.let { refresh(it) } } }
    fun onCallEnded() { main.post { callActive = false; activity?.get()?.let { refresh(it) } } }

    /** The mandatory block is up: Back leaves the app instead of revealing it. */
    fun blocking(): Boolean = activity?.get()?.let { UpdateBlock.isShown(it) } == true

    // ── checking ──

    private fun keys(a: MainActivity): List<java.security.PublicKey> {
        val ders = listOf("update_pub", "update_pub_next").mapNotNull { name ->
            @Suppress("DiscouragedApi")
            val id = a.resources.getIdentifier(name, "raw", a.packageName)
            if (id == 0) null else try { a.resources.openRawResource(id).use { it.readBytes() } } catch (_: Exception) { null }
        }
        return UpdateManifest.loadKeys(ders)
    }

    /** A verified mandatory manifest from an earlier answer blocks at once, before the network answers. */
    private fun restoreStored(a: MainActivity) {
        if (manifest != null) return
        val body = Ipop.prefs(a).getString(K_BODY, null) ?: return
        when (val v = UpdateManifest.verify(body, keys(a), System.currentTimeMillis(), BuildConfig.VERSION_CODE)) {
            is Verdict.Ok -> if (v.m.mandatoryFor(BuildConfig.VERSION_CODE)) manifest = v.m
            is Verdict.Rejected -> Ipop.prefs(a).edit().remove(K_BODY).apply()
        }
    }

    fun maybeCheck(a: MainActivity, force: Boolean = false) {
        val p = Ipop.prefs(a)
        val now = System.currentTimeMillis()
        val due = force || mandatory || now - p.getLong(K_CHECKED, 0) >= INTERVAL_MS
        if (preview || !due || inFlight || (!force && SystemClock.elapsedRealtime() - lastAttempt < RETRY_GAP_MS)) return
        inFlight = true; lastAttempt = SystemClock.elapsedRealtime()
        val token = Session.token(a)
        val keys = keys(a)
        Http.bg("update-check") {
            try {
                var r = Http.request("GET", "${Ipop.BASE}/api/app/android/release", bearer = token)
                var legacy = false
                if (r.code == 404) { r = Http.request("GET", "${Ipop.BASE}/api/app/android/latest"); legacy = true }
                if (!r.ok && r.code != 404) return@bg // network / server trouble: no throttle stamp, retry next resume
                p.edit().putLong(K_CHECKED, System.currentTimeMillis()).apply()
                val result: Any? = when {
                    !r.ok -> null // 404 on both: nothing published
                    legacy -> UpdateManifest.parseLegacy(r.body, BuildConfig.VERSION_CODE)
                    else -> UpdateManifest.verify(r.body, keys, System.currentTimeMillis(), BuildConfig.VERSION_CODE)
                }
                main.post { onAnswer(a, result, if (!legacy && result is Verdict.Ok) r.body else null) }
            } finally { main.post { inFlight = false } }
        }
    }

    private fun onAnswer(a: MainActivity, result: Any?, body: String?) {
        val p = Ipop.prefs(a)
        val fresh: Manifest = when (result) {
            is Manifest -> result
            is Verdict.Ok -> result.m
            is Verdict.Rejected -> { onRejected(a, result); return }
            else -> { p.edit().remove(K_BODY).apply(); drop(a); return }
        }
        if (body != null) p.edit().putString(K_BODY, body).apply() else p.edit().remove(K_BODY).apply()
        // Same build as on screen: keep the flow (a verified file, Ready, an error card); a new build starts over.
        val same = manifest?.versionCode == fresh.versionCode
        if (busy() && !same) return
        manifest = fresh
        if (!same) { file = null; state = State.Offer }
        else if (!mandatory && !UpdateUi.sheetShowing() && state is State.Error) state = State.Offer // re-offered later: start clean
        if (mandatory) { UpdateUi.dismissSheet(); refresh(a) } else UpdateUi.showSheet(a)
    }

    /** Expired / not newer = nothing to offer. Anything else (signature, shape, package, url) = "can't be verified". */
    private fun onRejected(a: MainActivity, r: Verdict.Rejected) {
        Log.w(Ipop.TAG, "update manifest rejected: ${r.reason} ${r.detail}")
        Ipop.prefs(a).edit().remove(K_BODY).apply()
        if (r.reason == Reason.EXPIRED || r.reason == Reason.NOT_NEWER) { drop(a); return }
        if (busy()) return
        manifest = null; file = null; state = State.Error(Failure.UNVERIFIED)
        UpdateBlock.hide(a)
        UpdateUi.showSheet(a)
    }

    /** No update any more (or never was): close whatever is up, unless a download/install is running. */
    private fun drop(a: MainActivity) {
        if (busy()) return
        manifest = null; state = State.Offer
        UpdateUi.dismissSheet(); refresh(a)
    }

    private fun busy() = state is State.Downloading || state is State.Verifying || state == State.Installing

    /** Shows or hides the mandatory block and redraws the sheet/block for the current state. */
    fun refresh(a: MainActivity) {
        val passing = callActive || SystemClock.elapsedRealtime() < answerUntil
        if (mandatory && !passing) UpdateBlock.show(a) else UpdateBlock.hide(a)
        UpdateUi.render(a)
    }

    private fun set(s: State) {
        state = s
        activity?.get()?.let { UpdateUi.render(it) }
    }

    // ── actions from the sheet / block ──

    fun updateNow() {
        val a = activity?.get() ?: return
        if (manifest == null) { set(State.Offer); maybeCheck(a, force = true); UpdateUi.dismissSheet(); return }
        if (!a.packageManager.canRequestPackageInstalls()) { set(State.Permission); return }
        startDownload(permJustGranted = false)
    }

    fun openInstallSettings() {
        val a = activity?.get() ?: return
        try { a.startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${a.packageName}"))) }
        catch (e: Exception) { Log.w(Ipop.TAG, "unknown sources settings: ${e.message}") }
    }

    fun openStorageSettings() {
        val a = activity?.get() ?: return
        try { a.startActivity(Intent(Settings.ACTION_INTERNAL_STORAGE_SETTINGS)) } catch (_: Exception) { }
    }

    /** Later / Not now (optional only): close; the next check offers it again. */
    fun later() { if (!busy()) state = State.Offer; UpdateUi.dismissSheet() }

    fun cancelDownload() { cancel.set(true); set(State.Offer) }

    private fun startDownload(permJustGranted: Boolean) {
        val a = activity?.get() ?: return
        val m = manifest ?: return
        file?.takeIf { it.isFile }?.let { set(State.Ready); return }
        UpdateDownloader.storageShortfall(a, m)?.let { set(State.Error(it.failure, it.needBytes, it.freeBytes)); return }
        val c = AtomicBoolean(false).also { cancel = it }
        val app = a.applicationContext
        set(State.Downloading(0, m.sizeBytes, permJustGranted))
        // Every result is dropped once Cancel was pressed (cancel flag of this run).
        fun post(s: State, f: File? = null) = main.post { if (!c.get()) { if (f != null) file = f; set(s) } }
        Http.bg("update-download") {
            val r = UpdateDownloader.download(app, m, c) { read, total ->
                main.post { if (!c.get() && state is State.Downloading) { state = State.Downloading(read, total, permJustGranted); UpdateUi.progress() } }
            }
            if (r is UpdateDownloader.Result.Failed) { post(State.Error(r.failure, r.needBytes, r.freeBytes)); return@bg }
            val f = (r as? UpdateDownloader.Result.Ok)?.file ?: return@bg
            post(State.Verifying(fileOk = false))
            UpdateDownloader.checkFile(f, m)?.let { fail -> post(State.Error(fail)); return@bg }
            post(State.Verifying(fileOk = true))
            UpdateDownloader.checkPublisher(app, f, m)?.let { fail -> post(State.Error(fail)); return@bg }
            if (c.get()) f.delete() else post(State.Ready, f)
        }
    }

    fun install() {
        val a = activity?.get() ?: return
        val f = file?.takeIf { it.isFile } ?: run { startDownload(false); return }
        val m = manifest ?: return
        if (!a.packageManager.canRequestPackageInstalls()) { set(State.Permission); return }
        Ipop.prefs(a).edit().putString(K_TARGET, JSONObject().put("code", m.versionCode).put("name", m.versionName)
            .put("notes", JSONArray(m.notes.take(2))).toString()).apply()
        confirmingSince = 0
        set(State.Installing)
        val app = a.applicationContext
        Http.bg("update-install") { UpdateInstaller.install(app, f) }
    }

    private fun onInstallOutcome(o: UpdateInstaller.Outcome) {
        when (o) {
            UpdateInstaller.Outcome.Confirming -> confirmingSince = SystemClock.elapsedRealtime()
            UpdateInstaller.Outcome.Aborted -> { confirmingSince = 0; set(State.Ready) }
            UpdateInstaller.Outcome.Succeeded -> { confirmingSince = 0 } // the process is replaced; success sheet on next start
            is UpdateInstaller.Outcome.Failed -> { confirmingSince = 0; file?.delete(); file = null; set(State.Error(o.failure)) }
        }
    }

    /** Debug builds only (MainActivity extras, see README): any updater screen without a published release. */
    fun debugPreview(a: MainActivity, i: Intent) {
        activity = WeakReference(a); preview = true
        UpdateInstaller.listener = ::onInstallOutcome
        val notes = listOf("Chat opens faster on weak Wi-Fi", "Fixes a crash when joining a meeting from a notification")
        val st = i.getStringExtra("debug_state") ?: "offer"
        if (st == "success") { UpdateUi.showSuccess(a, BuildConfig.VERSION_NAME, notes); return }
        manifest = Manifest(UpdateManifest.PACKAGE, if (i.getBooleanExtra("debug_pilot", false)) "pilot" else "stable",
            BuildConfig.VERSION_CODE + 1, "2.1.1", "0".repeat(64), 4_200_000, "/download/android/ipop-0.apk",
            i.getBooleanExtra("debug_mandatory", false), 0, notes, Long.MAX_VALUE, signed = true)
        state = when (st) {
            "permission" -> State.Permission
            "downloading" -> State.Downloading(1_800_000, 4_200_000, i.getBooleanExtra("debug_perm_done", false))
            "verifying" -> State.Verifying(fileOk = true)
            "ready" -> State.Ready
            "damaged" -> State.Error(Failure.DAMAGED)
            "unverified" -> State.Error(Failure.UNVERIFIED)
            "storage" -> State.Error(Failure.STORAGE, 12_600_000, 3_000_000)
            else -> State.Offer
        }
        if (st == "unverified-manifest") { manifest = null; state = State.Error(Failure.UNVERIFIED) }
        if (!mandatory) UpdateUi.showSheet(a)
        refresh(a)
    }

    // ── after the update ──

    /** "iPop updated to X", once, on the first start of the new build. */
    private fun showSuccessOnce(a: MainActivity): Boolean {
        val p = Ipop.prefs(a)
        val raw = p.getString(K_TARGET, null) ?: return false
        val t = try { JSONObject(raw) } catch (_: Exception) { p.edit().remove(K_TARGET).apply(); return false }
        if (BuildConfig.VERSION_CODE < t.optInt("code")) return false
        p.edit().remove(K_TARGET).remove(K_BODY).apply()
        UpdateDownloader.dir(a).listFiles()?.forEach { it.delete() }
        val notes = if (BuildConfig.VERSION_CODE == t.optInt("code"))
            t.optJSONArray("notes")?.let { arr -> (0 until arr.length()).map { arr.optString(it) } } ?: emptyList() else emptyList()
        UpdateUi.showSuccess(a, BuildConfig.VERSION_NAME, notes)
        return true
    }
}
