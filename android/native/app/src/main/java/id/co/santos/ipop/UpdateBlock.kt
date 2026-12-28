package id.co.santos.ipop

import android.content.Context
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.view.Gravity
import android.view.View
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import id.co.santos.ipop.Ui.dp
import java.lang.ref.WeakReference

/**
 * Mockup pair 5: full-screen "Security update required" over MainActivity's content (an overlay view, not a
 * Dialog, so Back cannot dismiss it). It is not an Activity on purpose: the call screen (IncomingCallActivity)
 * and pushes keep working, and when a call is answered Updater hides the block until callEnded, then it returns.
 * Portrait: one column, buttons pinned at the bottom. Landscape: two columns, buttons never scroll off.
 */
internal object UpdateBlock {
    private const val TAG = "ipop-update-block"
    private var frame: WeakReference<FrameLayout>? = null
    private val holder = UpdatePanel.Holder()

    fun isShown(a: MainActivity) = a.root.findViewWithTag<View>(TAG) != null

    fun context(): Context? = frame?.get()?.context

    fun show(a: MainActivity) {
        if (isShown(a)) return
        val f = FrameLayout(a).apply {
            tag = TAG
            isClickable = true; isFocusable = true // swallow touches meant for the page underneath
            background = GradientDrawable(GradientDrawable.Orientation.TOP_BOTTOM,
                intArrayOf(a.getColor(R.color.forest_light), a.getColor(R.color.forest), a.getColor(R.color.forest_dark)))
        }
        a.root.addView(f, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))
        frame = WeakReference(f)
        // TalkBack must not walk into the page under the block.
        a.web.importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO_HIDE_DESCENDANTS
        render(a)
    }

    fun hide(a: MainActivity) {
        val v = a.root.findViewWithTag<View>(TAG) ?: return
        a.root.removeView(v)
        a.web.importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_AUTO
        frame = null
        holder.bar = null; holder.line = null
    }

    fun progress() {
        val s = Updater.state as? Updater.State.Downloading ?: return
        val c = context() ?: return
        holder.bar?.progress = UpdatePanel.pct(s)
        holder.line?.text = UpdatePanel.downloadLine(c as android.app.Activity, s)
    }

    fun render(a: MainActivity) {
        val f = frame?.get()?.takeIf { isShown(a) } ?: return
        val m = Updater.manifest ?: return
        val st = Updater.state
        val p = UpdatePanel.dark
        f.removeAllViews()
        holder.bar = null; holder.line = null
        val land = a.resources.configuration.orientation == Configuration.ORIENTATION_LANDSCAPE
        val pad = dp(a, if (land) 28 else 24)

        val intro = Ui.vertical(a).apply { gravity = if (land) Gravity.START else Gravity.CENTER_HORIZONTAL }
        val logo = FrameLayout(a).apply { background = Ui.round(Color.WHITE, dp(a, 14).toFloat()) }
        logo.addView(ImageView(a).apply { setImageResource(R.mipmap.ic_maskable) }, FrameLayout.LayoutParams(dp(a, 42), dp(a, 42), Gravity.CENTER))
        intro.addView(logo, Ui.lp(dp(a, 52), dp(a, 52)))
        val align = if (land) Gravity.START else Gravity.CENTER_HORIZONTAL
        intro.addView(Ui.text(a, a.getString(R.string.mand_title), 26f, Color.WHITE, bold = true).apply { gravity = align },
            Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, 16) })
        intro.addView(Ui.text(a, a.getString(R.string.mand_lead), 14.5f, 0xCCFFFFFF.toInt()).apply { gravity = align },
            Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, 8) })

        val facts = Ui.vertical(a).apply {
            background = Ui.round(0x14FFFFFF, dp(a, 14).toFloat(), dp(a, 1), 0x1FFFFFFF)
            setPadding(dp(a, 14), dp(a, 12), dp(a, 14), dp(a, 12))
        }
        val head = Ui.horizontal(a)
        if (m.pilot) head.addView(UpdatePanel.pilotBadge(a), Ui.lp(Ui.WRAP, Ui.WRAP).apply { marginEnd = dp(a, 6) })
        head.addView(Ui.text(a, a.getString(R.string.mand_ver, m.versionName, UpdateFile.sizeText(m.sizeBytes)).removeSuffix(" · "),
            14f, Color.WHITE, bold = true), Ui.lp(0, Ui.WRAP, 1f))
        facts.addView(head)
        facts.addView(Ui.text(a, a.getString(R.string.mand_old, BuildConfig.VERSION_NAME), 12.5f, p.ink3),
            Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, 2) })
        UpdateUi.notes(a, facts, p, m.notes, 12.5f, top = 8)

        val info = Ui.vertical(a)
        info.addView(facts, Ui.lp(Ui.MATCH, Ui.WRAP))
        UpdatePanel.body(a, info, p, st, m, holder)

        val actions = Ui.vertical(a)
        UpdatePanel.buttons(a, actions, p, st, mandatory = true)
        actions.addView(callsLine(a), Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, 10) })

        if (land) {
            val row = Ui.horizontal(a).apply { setPadding(pad, dp(a, 16), pad, dp(a, 12)) }
            row.addView(intro, Ui.lp(0, Ui.WRAP, 1f).apply { marginEnd = dp(a, 24) })
            val right = Ui.vertical(a)
            right.addView(scroll(a, info), Ui.lp(Ui.MATCH, 0, 1f))
            right.addView(actions, Ui.lp(Ui.MATCH, Ui.WRAP))
            row.addView(right, Ui.lp(0, Ui.MATCH, 1.2f))
            f.addView(row, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))
        } else {
            val col = Ui.vertical(a).apply { setPadding(pad, dp(a, 36), pad, dp(a, 16)) }
            val top = Ui.vertical(a).apply { gravity = Gravity.CENTER_HORIZONTAL }
            top.addView(intro, Ui.lp(Ui.MATCH, Ui.WRAP))
            top.addView(info, Ui.lp(Ui.MATCH, Ui.WRAP).apply { topMargin = dp(a, 20) })
            col.addView(scroll(a, top), Ui.lp(Ui.MATCH, 0, 1f))
            col.addView(actions, Ui.lp(Ui.MATCH, Ui.WRAP))
            f.addView(col, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))
        }
    }

    private fun scroll(a: MainActivity, child: View) = ScrollView(a).apply {
        isVerticalScrollBarEnabled = false; isFillViewport = false
        addView(child, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.WRAP_CONTENT))
    }

    /** "Calls and notifications still reach you." with the phone + bell icons. */
    private fun callsLine(a: MainActivity): LinearLayout {
        val row = Ui.horizontal(a).apply { gravity = Gravity.CENTER }
        val tint = 0xFF7FD9A3.toInt()
        row.addView(Ui.icon(a, R.drawable.ic_phone, 14, tint).apply { layoutParams = Ui.lp(dp(a, 14), dp(a, 14)).apply { marginEnd = dp(a, 4) } })
        row.addView(Ui.icon(a, R.drawable.ic_bell, 14, tint).apply { layoutParams = Ui.lp(dp(a, 14), dp(a, 14)).apply { marginEnd = dp(a, 6) } })
        row.addView(Ui.text(a, a.getString(R.string.mand_calls), 12f, 0xB3FFFFFF.toInt()))
        return row
    }
}
