package id.co.santos.ipop

import android.app.Activity
import android.graphics.Color
import android.view.Gravity
import android.view.View
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import id.co.santos.ipop.Ui.dp
import id.co.santos.ipop.UpdateFile.Failure
import id.co.santos.ipop.Updater.State

/**
 * The state-dependent part shared by the sheet (light) and the mandatory block (dark): progress, the two
 * verification checks, Ready, the error cards, the "Allow installs from iPop" step, and the buttons.
 */
internal object UpdatePanel {
    class Pal(val ink: Int, val ink2: Int, val ink3: Int, val soft: Int, val track: Int, val dark: Boolean)

    fun light(a: Activity) = Pal(a.getColor(R.color.ink), a.getColor(R.color.ink2), a.getColor(R.color.ink3),
        0xFFF2F2F7.toInt(), a.getColor(R.color.fill), false)
    val dark = Pal(Color.WHITE, 0xE6FFFFFF.toInt(), 0xB3FFFFFF.toInt(), 0x1AFFFFFF, 0x33FFFFFF, true)

    /** Live progress views, updated without a rebuild on each download tick. */
    class Holder { var bar: ProgressBar? = null; var line: TextView? = null }

    private const val AMBER_BG = 0xFFFFF4E0.toInt()
    private const val AMBER_INK = 0xFFB26A00.toInt()
    private const val RED_BG = 0xFFFDECEC.toInt()
    private const val RED_INK = 0xFFD70015.toInt()

    fun card(a: Activity, bg: Int, radiusDp: Int = 12) = Ui.horizontal(a).apply {
        background = Ui.round(bg, dp(a, radiusDp).toFloat())
        setPadding(dp(a, 12), dp(a, 10), dp(a, 12), dp(a, 10))
        gravity = Gravity.TOP
    }

    private fun lpTop(a: Activity, top: Int) = Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, top) }

    /** Pilot badge + amber note (mockup pair 1). */
    fun pilotBadge(a: Activity) = Ui.text(a, a.getString(R.string.up_pilot).uppercase(), 10f, 0xFF8A5A00.toInt(), bold = true).apply {
        background = Ui.round(0xFFFFE9C6.toInt(), dp(a, 5).toFloat())
        setPadding(dp(a, 6), dp(a, 1), dp(a, 6), dp(a, 1))
        letterSpacing = 0.06f
    }

    fun pilotNote(a: Activity, col: LinearLayout, p: Pal) {
        col.addView(card(a, if (p.dark) 0x33FFE9C6 else AMBER_BG).apply {
            addView(Ui.text(a, a.getString(R.string.up_pilot_note), 12.5f, if (p.dark) Color.WHITE else a.getColor(R.color.ink2)), Ui.lp(0, Ui.WRAP, 1f))
        }, lpTop(a, 10))
    }

    fun trustLine(a: Activity, col: LinearLayout, p: Pal) {
        val row = Ui.horizontal(a).apply { gravity = Gravity.TOP }
        row.addView(Ui.icon(a, R.drawable.ic_shield_check, 14, a.getColor(R.color.accent)).apply {
            layoutParams = Ui.lp(dp(a, 14), dp(a, 14)).apply { topMargin = dp(a, 2); marginEnd = dp(a, 6) }
        })
        row.addView(Ui.text(a, a.getString(R.string.up_trust), 12f, p.ink3), Ui.lp(0, Ui.WRAP, 1f))
        col.addView(row, lpTop(a, 12))
    }

    private fun bar(a: Activity, col: LinearLayout, p: Pal, pct: Int, h: Holder) {
        val pb = ProgressBar(a, null, android.R.attr.progressBarStyleHorizontal).apply {
            max = 100; progress = pct
            progressTintList = android.content.res.ColorStateList.valueOf(a.getColor(R.color.accent))
            progressBackgroundTintList = android.content.res.ColorStateList.valueOf(p.track)
        }
        col.addView(pb, Ui.lp(Ui.MATCH, dp(a, 6)).apply { topMargin = dp(a, 14) })
        h.bar = pb
    }

    fun downloadLine(a: Activity, s: State.Downloading): String {
        val pct = if (s.total > 0) (s.read * 100 / s.total).toInt().coerceIn(0, 100) else 0
        val line = a.getString(R.string.up_downloading, pct, UpdateFile.progressText(s.read, s.total))
        return if (s.permJustGranted) a.getString(R.string.perm_done) + " · " + line else line
    }

    fun pct(s: State.Downloading) = if (s.total > 0) (s.read * 100 / s.total).toInt().coerceIn(0, 100) else 0

    /** Body for the current state (no title / version line; the sheet and the block draw those). */
    fun body(a: Activity, col: LinearLayout, p: Pal, st: State, m: UpdateManifest.Manifest?, h: Holder) {
        when (st) {
            is State.Downloading -> {
                bar(a, col, p, pct(st), h)
                h.line = Ui.text(a, downloadLine(a, st), 12.5f, p.ink3)
                col.addView(h.line, lpTop(a, 6))
            }
            is State.Verifying -> {
                bar(a, col, p, 100, h)
                val c = Ui.vertical(a).apply {
                    background = Ui.round(p.soft, dp(a, 12).toFloat()); setPadding(dp(a, 12), dp(a, 10), dp(a, 12), dp(a, 10))
                }
                c.addView(Ui.text(a, a.getString(R.string.up_verifying), 13.5f, p.ink, bold = true))
                check(a, c, p, a.getString(R.string.up_verify_hash), done = st.fileOk, running = !st.fileOk)
                check(a, c, p, a.getString(R.string.up_verify_cert), done = false, running = st.fileOk)
                col.addView(c, lpTop(a, 12))
            }
            State.Ready, State.Installing -> {
                bar(a, col, p, 100, h)
                val ready = card(a, p.soft, 14).apply { gravity = Gravity.CENTER_VERTICAL }
                ready.addView(tick(a, 28), Ui.lp(dp(a, 28), dp(a, 28)).apply { marginEnd = dp(a, 10) })
                val t = Ui.vertical(a)
                t.addView(Ui.text(a, a.getString(R.string.up_ready), 14f, p.ink, bold = true))
                t.addView(Ui.text(a, a.getString(if (m?.signed == false) R.string.up_ready_sub_legacy else R.string.up_ready_sub), 12f, p.ink3))
                ready.addView(t, Ui.lp(0, Ui.WRAP, 1f))
                col.addView(ready, lpTop(a, 12))
                col.addView(iconCard(a, p, R.drawable.ic_info, a.getString(R.string.up_confirm)), lpTop(a, 8))
            }
            is State.Error -> col.addView(errorCard(a, st), lpTop(a, 12))
            State.Permission -> permission(a, col, p)
            State.Offer -> {}
        }
    }

    private fun tick(a: Activity, sizeDp: Int) = FrameLayout(a).apply {
        background = Ui.oval(a.getColor(R.color.accent))
        val s = (sizeDp * 0.6f).toInt()
        addView(Ui.icon(a, R.drawable.ic_check, s), FrameLayout.LayoutParams(dp(a, s), dp(a, s), Gravity.CENTER))
    }

    private fun check(a: Activity, col: LinearLayout, p: Pal, label: String, done: Boolean, running: Boolean) {
        val row = Ui.horizontal(a)
        val mark: View = when {
            done -> tick(a, 18)
            running -> ProgressBar(a, null, android.R.attr.progressBarStyleSmall).apply {
                indeterminateTintList = android.content.res.ColorStateList.valueOf(a.getColor(R.color.accent))
            }
            else -> View(a).apply { background = Ui.round(Color.TRANSPARENT, dp(a, 9).toFloat(), dp(a, 2), p.track) }
        }
        row.addView(mark, Ui.lp(dp(a, 18), dp(a, 18)).apply { marginEnd = dp(a, 8) })
        row.addView(Ui.text(a, label, 12.5f, p.ink2), Ui.lp(0, Ui.WRAP, 1f))
        col.addView(row, lpTop(a, 8))
    }

    private fun iconCard(a: Activity, p: Pal, icon: Int, text: String) = card(a, p.soft).apply {
        addView(Ui.icon(a, icon, 16, p.ink3).apply { layoutParams = Ui.lp(dp(a, 16), dp(a, 16)).apply { topMargin = dp(a, 1); marginEnd = dp(a, 8) } })
        addView(Ui.text(a, text, 12.5f, p.ink2), Ui.lp(0, Ui.WRAP, 1f))
    }

    fun errorCard(a: Activity, e: State.Error): View {
        val red = e.failure == Failure.UNVERIFIED
        val (icon, title, body) = when (e.failure) {
            Failure.DAMAGED -> Triple(R.drawable.ic_file_x, R.string.err_damaged_t, a.getString(R.string.err_damaged_b))
            Failure.UNVERIFIED -> Triple(R.drawable.ic_shield_alert, R.string.err_unver_t, a.getString(R.string.err_unver_b))
            Failure.STORAGE -> Triple(R.drawable.ic_storage, R.string.err_store_t, a.getString(R.string.err_store_b,
                UpdateFile.sizeText(e.needBytes).ifEmpty { "?" }, UpdateFile.sizeText(e.freeBytes).ifEmpty { "0 KB" }))
        }
        val c = card(a, if (red) RED_BG else AMBER_BG, 14).apply { setPadding(dp(a, 14), dp(a, 12), dp(a, 14), dp(a, 12)) }
        c.addView(Ui.icon(a, icon, 18, if (red) RED_INK else AMBER_INK).apply {
            layoutParams = Ui.lp(dp(a, 18), dp(a, 18)).apply { marginEnd = dp(a, 10) }
        })
        val t = Ui.vertical(a)
        t.addView(Ui.text(a, a.getString(title), 13.5f, a.getColor(R.color.ink), bold = true))
        t.addView(Ui.text(a, body, 12.5f, a.getColor(R.color.ink2)), Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, 3) })
        c.addView(t, Ui.lp(0, Ui.WRAP, 1f))
        return c
    }

    /** "Allow installs from iPop" (mockup pair 3): asked before the download. */
    private fun permission(a: Activity, col: LinearLayout, p: Pal) {
        val head = Ui.horizontal(a)
        val tile = FrameLayout(a).apply { background = Ui.round(0xFF0A84FF.toInt(), dp(a, 10).toFloat()) }
        tile.addView(Ui.icon(a, R.drawable.ic_download, 20), FrameLayout.LayoutParams(dp(a, 20), dp(a, 20), Gravity.CENTER))
        head.addView(tile, Ui.lp(dp(a, 36), dp(a, 36)).apply { marginEnd = dp(a, 10) })
        head.addView(Ui.text(a, a.getString(R.string.perm_title), 19f, p.ink, bold = true), Ui.lp(0, Ui.WRAP, 1f))
        col.addView(head, lpTop(a, if (p.dark) 12 else 0))
        col.addView(Ui.text(a, a.getString(R.string.perm_lead), 13.5f, p.ink2), lpTop(a, 8))
        listOf(R.string.perm_s1, R.string.perm_s2, R.string.perm_s3).forEachIndexed { i, s ->
            val row = Ui.horizontal(a)
            row.addView(Ui.text(a, "${i + 1}", 11f, a.getColor(R.color.accent), bold = true).apply {
                gravity = Gravity.CENTER; background = Ui.oval(if (p.dark) 0x33FFFFFF else 0xFFE3F4EA.toInt())
            }, Ui.lp(dp(a, 20), dp(a, 20)).apply { marginEnd = dp(a, 10) })
            row.addView(Ui.text(a, a.getString(s), 13.5f, p.ink), Ui.lp(0, Ui.WRAP, 1f))
            col.addView(row, lpTop(a, 8))
        }
        col.addView(iconCard(a, p, R.drawable.ic_lock, a.getString(R.string.perm_note)), lpTop(a, 12))
    }

    /** Primary + secondary buttons for the state. Mandatory never offers Later / Not now / Cancel. */
    fun buttons(a: Activity, col: LinearLayout, p: Pal, st: State, mandatory: Boolean) {
        val accent = a.getColor(R.color.accent)
        val (label, enabled, onTap) = when (st) {
            State.Offer -> Triple(R.string.up_now, true, Updater::updateNow)
            State.Permission -> Triple(R.string.perm_open, true, Updater::openInstallSettings)
            is State.Downloading -> Triple(R.string.up_downloading_btn, false, {})
            is State.Verifying -> Triple(R.string.up_verifying_btn, false, {})
            State.Ready -> Triple(R.string.up_install, true, Updater::install)
            State.Installing -> Triple(R.string.up_installing_btn, false, {})
            is State.Error -> Triple(R.string.err_retry, true, Updater::updateNow)
        }
        val primary = Ui.button(a, a.getString(label), accent, heightDp = 48).apply {
            isEnabled = enabled; alpha = if (enabled) 1f else 0.6f
            setOnClickListener { onTap() }
        }
        col.addView(primary, Ui.lp(Ui.MATCH, dp(a, 48)).apply { topMargin = dp(a, 16) })
        val second: Pair<Int, () -> Unit>? = when {
            st is State.Error && st.failure == Failure.STORAGE -> R.string.err_storage_btn to Updater::openStorageSettings
            mandatory -> null
            st is State.Downloading || st is State.Verifying -> R.string.up_cancel to Updater::cancelDownload
            st == State.Permission -> R.string.perm_not_now to Updater::later
            st == State.Installing -> null
            else -> R.string.up_later to Updater::later
        }
        second?.let { (res, fn) ->
            col.addView(Ui.button(a, a.getString(res), Color.TRANSPARENT, p.ink3, heightDp = 40).apply {
                setOnClickListener { fn() }
            }, Ui.lp(Ui.MATCH, dp(a, 40)).apply { topMargin = dp(a, 4) })
        }
    }
}
