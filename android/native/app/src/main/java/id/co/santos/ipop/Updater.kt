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
    /** Safety net: a call that never reports callEnded (page gone without it) stops lifting the block after this. */
    private const val CALL_MAX_MS = 4 * 60 * 60 * 1000L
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
    /** elapsedRealtime of callStarted while a call runs, 0 = no call. */
    @Volatile private var callSince = 0L
    private var answerUntil = 0L
    private var preview = false

    // ── entry points from MainActivity / Bridge ──

    fun onCreate(a: MainActivity, intent: Intent?) {
        activity = WeakReference(a)
        // A new activity (cold start, renderer crash, recreate) has a new page: a call it never ended is over,
        // unless the ongoing-call service is still up for it.
        if (!OngoingCallService.active) callSince = 0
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
        if ((state as? State.Error)?.failure == Failure.STORAGE) { // back from Storage settings: re-check free space
            val short = manifest?.let { UpdateDownloader.storageShortfall(a, it) }
            state = if (short == null) State.Offer else State.Error(Failure.STORAGE, short.needBytes, short.freeBytes)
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
            current()?.let { refresh(it) } // a blocked activity in front gets the intent: step aside now
            main.postDelayed({ current()?.let { refresh(it) } }, ANSWER_PASS_MS + 500)
        }
    }

    fun onCallStarted() { main.post { callSince = SystemClock.elapsedRealtime(); answerUntil = 0; current()?.let { refresh(it) } } }
    fun onCallEnded() { main.post { callSince = 0; current()?.let { refresh(it) } } }

    /** The live MainActivity, or null once it is finishing / destroyed (never touch an old one). */
    private fun current(): MainActivity? = activity?.get()?.takeIf { !it.isFinishing && !it.isDestroyed }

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
                // Only the signed manifest counts; deliberately no fallback to the unsigned /api/app/android/latest.
                val r = Http.request("GET", "${Ipop.BASE}/api/app/android/release", bearer = token, maxBytes = 16 * 1024)
                val result: Verdict? = when (UpdateManifest.answerKind(r.code, r.truncated)) {
                    UpdateManifest.Answer.RETRY -> return@bg // 5xx / proxy page / big error page: silent, retry next resume
                    UpdateManifest.Answer.NONE -> null
                    UpdateManifest.Answer.TOO_LARGE -> Verdict.Rejected(Reason.MALFORMED, "answer over 16 KB")
                    UpdateManifest.Answer.VERIFY -> UpdateManifest.verify(r.body, keys, System.currentTimeMillis(), BuildConfig.VERSION_CODE)
                }
                // Answer the current activity (may be recreated meanwhile); stamp 6 h only once the answer was applied.
                main.post {
                    val cur = current() ?: return@post
                    onAnswer(cur, result, if (result is Verdict.Ok) r.body else null)
                    p.edit().putLong(K_CHECKED, System.currentTimeMillis()).apply()
                }
            } finally { main.post { inFlight = false } }
        }
    }

    private fun onAnswer(a: MainActivity, result: Verdict?, body: String?) {
        val p = Ipop.prefs(a)
        val fresh: Manifest = when (result) {
            is Verdict.Ok -> result.m
            is Verdict.Rejected -> { onRejected(a, result); return }
            null -> { p.edit().remove(K_BODY).apply(); drop(a); return }
        }
        if (body != null) p.edit().putString(K_BODY, body).apply()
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
        val now = SystemClock.elapsedRealtime()
        val passing = (callSince > 0 && now - callSince < CALL_MAX_MS) || now < answerUntil
        if (mandatory && !passing) UpdateBlock.show(a) else UpdateBlock.hide(a)
        UpdateUi.render(a)
    }

    private fun set(s: State) { state = s; current()?.let { UpdateUi.render(it) } }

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

    fun openStorageSettings() { try { current()?.startActivity(Intent(Settings.ACTION_INTERNAL_STORAGE_SETTINGS)) } catch (_: Exception) { } }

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
        Http.bg("update-install") { UpdateInstaller.install(app, f, m.sha256) }
    }

    private fun onInstallOutcome(o: UpdateInstaller.Outcome) {
        when (o) {
            UpdateInstaller.Outcome.Confirming -> confirmingSince = SystemClock.elapsedRealtime()
            UpdateInstaller.Outcome.Aborted -> { confirmingSince = 0; set(State.Ready) }
            UpdateInstaller.Outcome.Succeeded -> { confirmingSince = 0 } // the process is replaced; success sheet on next start
            is UpdateInstaller.Outcome.Failed -> { confirmingSince = 0; file?.delete(); file = null; set(State.Error(o.failure)) }
        }
    }

    /** Debug previews (UpdateDebug): a made-up manifest/state on screen, no network check, no install. */
    fun debugShow(a: MainActivity, m: Manifest?, st: State) {
        activity = WeakReference(a); preview = true
        manifest = m; state = st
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
