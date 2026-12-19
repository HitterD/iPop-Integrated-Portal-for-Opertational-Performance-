package id.co.santos.ipop

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.os.Build

/** Is the active network metered (mobile data, a metered hotspot)? Rules in [CallMedia.metered]. */
object Net {
    fun isMetered(c: Context): Boolean {
        val cm = c.getSystemService(ConnectivityManager::class.java) ?: return false
        val caps = try { cm.getNetworkCapabilities(cm.activeNetwork) } catch (_: SecurityException) { null }
        val temporarily = caps != null && Build.VERSION.SDK_INT >= 30 &&
            caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_TEMPORARILY_NOT_METERED)
        return CallMedia.metered(
            hasCaps = caps != null,
            notMetered = caps?.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED) == true,
            temporarilyNotMetered = temporarily,
            fallback = cm.isActiveNetworkMetered,
        )
    }
}
