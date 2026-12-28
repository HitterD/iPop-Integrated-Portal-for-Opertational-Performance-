package id.co.santos.ipop

import android.app.Activity
import android.app.Dialog
import android.graphics.Color
import android.graphics.drawable.ColorDrawable
import android.graphics.drawable.GradientDrawable
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.ScrollView
import id.co.santos.ipop.Ui.dp
import id.co.santos.ipop.Updater.State

/**
 * Optional-update bottom sheet (mockup pairs 1–4) and the one-time "iPop updated to X" sheet (pair 6).
 * Same sheet as before (22 radius, grabber, 20/10/20/26 padding, 19 bold title); the mandatory case is
 * UpdateBlock instead.
 */
internal object UpdateUi {
    private var sheet: Dialog? = null
    private var content: LinearLayout? = null
    private val holder = UpdatePanel.Holder()

    fun sheetShowing() = sheet?.isShowing == true

    fun showSheet(a: Activity) {
        if (Updater.mandatory || a.isFinishing || a.isDestroyed) return
        if (!sheetShowing()) {
            val col = Ui.vertical(a)
            val d = baseSheet(a, col)
            d.setOnCancelListener { Updater.later() }
            sheet = d; content = col
            draw(a)
            d.show()
        } else draw(a)
    }

    fun dismissSheet() {
        try { sheet?.dismiss() } catch (_: Exception) { }
        sheet = null; content = null
    }

    /** Redraw after a state change: the sheet if open, and the block if it is up. */
    fun render(a: Activity) {
        if (sheetShowing()) { if (Updater.mandatory) dismissSheet() else draw(a) }
        if (a is MainActivity) UpdateBlock.render(a)
    }

    /** Download tick: only the bar and its line change. */
    fun progress() {
        val s = Updater.state as? State.Downloading ?: return
        val a = (content?.context ?: UpdateBlock.context()) as? Activity
        if (a != null) {
            holder.bar?.progress = UpdatePanel.pct(s); holder.line?.text = UpdatePanel.downloadLine(a, s)
        }
        UpdateBlock.progress()
    }

    private fun draw(a: Activity) {
        val col = content ?: return
        val st = Updater.state
        val m = Updater.manifest
        val cancellable = st !is State.Downloading && st !is State.Verifying && st != State.Installing
        sheet?.setCancelable(cancellable); sheet?.setCanceledOnTouchOutside(cancellable)
        col.removeAllViews()
        holder.bar = null; holder.line = null
        val p = UpdatePanel.light(a)
        if (st == State.Permission) {
            UpdatePanel.body(a, col, p, st, m, holder)
            UpdatePanel.buttons(a, col, p, st, mandatory = false)
            return
        }
        col.addView(Ui.text(a, a.getString(if (m != null) R.string.up_title else R.string.up_title_plain), 19f, p.ink, bold = true))
        if (m != null) {
            val meta = Ui.horizontal(a)
            if (m.pilot) meta.addView(UpdatePanel.pilotBadge(a), Ui.lp(Ui.WRAP, Ui.WRAP).apply { marginEnd = dp(a, 6) })
            meta.addView(Ui.text(a, metaLine(a, m), 13.5f, p.ink3), Ui.lp(0, Ui.WRAP, 1f))
            col.addView(meta, Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, 4) })
            if (st !is State.Error) {
                notes(a, col, p, m.notes, 13.5f)
                if (m.pilot && st == State.Offer) UpdatePanel.pilotNote(a, col, p)
                if (st == State.Offer) UpdatePanel.trustLine(a, col, p)
            }
        }
        UpdatePanel.body(a, col, p, st, m, holder)
        UpdatePanel.buttons(a, col, p, st, mandatory = false)
    }

    fun metaLine(a: Activity, m: UpdateManifest.Manifest): String =
        a.getString(R.string.up_meta, m.versionName, UpdateFile.sizeText(m.sizeBytes)).replace(" ·  · ", " · ")

    fun notes(a: Activity, col: LinearLayout, p: UpdatePanel.Pal, notes: List<String>, size: Float, top: Int = 10) {
        notes.forEachIndexed { i, n ->
            col.addView(Ui.text(a, "•  $n", size, p.ink2), Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, if (i == 0) top else 3) })
        }
    }

    /** The existing sheet shell: white, 22 radius top corners, grabber, bottom, 32 % dim. */
    private fun baseSheet(a: Activity, col: LinearLayout): Dialog {
        val d = Dialog(a, R.style.Theme_IPop_Sheet)
        val shell = Ui.vertical(a).apply {
            background = GradientDrawable().apply {
                setColor(Color.WHITE)
                val r = dp(a, 22).toFloat()
                cornerRadii = floatArrayOf(r, r, r, r, 0f, 0f, 0f, 0f)
            }
            setPadding(dp(a, 20), dp(a, 10), dp(a, 20), dp(a, 26))
        }
        shell.addView(View(a).apply { background = Ui.round(a.getColor(R.color.fill), dp(a, 3).toFloat()) },
            Ui.lp(dp(a, 38), dp(a, 5)).apply { gravity = Gravity.CENTER_HORIZONTAL; bottomMargin = dp(a, 14) })
        // Scrolls only on a very small / landscape screen; normally it wraps its content.
        val scroll = ScrollView(a).apply { isVerticalScrollBarEnabled = false }
        scroll.addView(col)
        shell.addView(scroll, Ui.lp(Ui.MATCH, Ui.WRAP))
        d.setContentView(shell)
        d.window?.apply {
            setBackgroundDrawable(ColorDrawable(Color.TRANSPARENT))
            setLayout(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
            setGravity(Gravity.BOTTOM)
        }
        return d
    }

    /** Mockup pair 6: green tick, "iPop updated to X", up to two notes under WHAT'S NEW, Got it. Once per version. */
    fun showSuccess(a: Activity, versionName: String, notes: List<String>) {
        if (a.isFinishing || a.isDestroyed) return
        dismissSheet()
        val col = Ui.vertical(a).apply { gravity = Gravity.CENTER_HORIZONTAL }
        val d = baseSheet(a, col)
        val p = UpdatePanel.light(a)
        val tick = FrameLayout(a).apply { background = Ui.oval(a.getColor(R.color.accent)) }
        tick.addView(Ui.icon(a, R.drawable.ic_check, 28), FrameLayout.LayoutParams(dp(a, 28), dp(a, 28), Gravity.CENTER))
        col.addView(tick, Ui.lp(dp(a, 52), dp(a, 52)).apply { gravity = Gravity.CENTER_HORIZONTAL })
        col.addView(Ui.text(a, a.getString(R.string.ok_title, versionName), 19f, p.ink, bold = true).apply { gravity = Gravity.CENTER },
            Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, 12) })
        col.addView(Ui.text(a, a.getString(R.string.ok_sub), 13.5f, p.ink3).apply { gravity = Gravity.CENTER },
            Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, 2) })
        if (notes.isNotEmpty()) {
            val box = Ui.vertical(a).apply {
                background = Ui.round(p.soft, dp(a, 14).toFloat()); setPadding(dp(a, 14), dp(a, 12), dp(a, 14), dp(a, 12))
            }
            box.addView(Ui.text(a, a.getString(R.string.ok_new), 11f, p.ink3, bold = true).apply { letterSpacing = 0.08f })
            notes(a, box, p, notes.take(2), 13f, top = 6)
            col.addView(box, Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, 14) })
        }
        col.addView(Ui.button(a, a.getString(R.string.ok_btn), a.getColor(R.color.accent), heightDp = 48).apply {
            setOnClickListener { d.dismiss() }
        }, Ui.lp(Ui.MATCH, dp(a, 48)).apply { topMargin = dp(a, 16) })
        d.show()
    }
}
