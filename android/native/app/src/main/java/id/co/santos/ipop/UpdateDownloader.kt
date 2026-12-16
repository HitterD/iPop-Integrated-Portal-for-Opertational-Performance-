package id.co.santos.ipop

import android.content.Context
import android.content.pm.PackageInfo
import android.content.pm.PackageManager
import android.os.Build
import android.util.Log
import androidx.core.content.pm.PackageInfoCompat
import id.co.santos.ipop.UpdateFile.Failure
import java.io.File
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Download into cacheDir/updates, then the two checks of mockup pair 2: file (size + SHA-256) and publisher
 * (APK signer certificates == installed app, packageName/versionCode == manifest). Any failure deletes the file.
 * Blocking calls: run on a background thread.
 */
internal object UpdateDownloader {
    sealed class Result {
        data class Ok(val file: File) : Result()
        data class Failed(val failure: Failure, val needBytes: Long = 0, val freeBytes: Long = 0) : Result()
        object Cancelled : Result()
    }

    fun dir(c: Context) = File(c.cacheDir, "updates")

    /** Free space check before anything is written (error card C). */
    fun storageShortfall(c: Context, m: UpdateManifest.Manifest): Result.Failed? {
        val d = dir(c).apply { mkdirs() }
        val need = UpdateFile.bytesNeeded(m.sizeBytes)
        val free = d.usableSpace
        return if (free < need) Result.Failed(Failure.STORAGE, need, free) else null
    }

    fun download(c: Context, m: UpdateManifest.Manifest, cancel: AtomicBoolean, onProgress: (Long, Long) -> Unit): Result {
        storageShortfall(c, m)?.let { return it }
        val src = Ipop.absolute(m.url) ?: return Result.Failed(Failure.UNVERIFIED)
        val d = dir(c).apply { mkdirs(); listFiles()?.forEach { it.delete() } }
        val out = File(d, "ipop-${m.versionCode}.apk")
        try {
            val conn = URL(src).openConnection() as HttpURLConnection
            conn.connectTimeout = 15_000; conn.readTimeout = 30_000
            conn.instanceFollowRedirects = false
            conn.setRequestProperty("User-Agent", "iPopAndroid/${BuildConfig.VERSION_NAME}")
            try {
                if (conn.responseCode !in 200..299) { out.delete(); return Result.Failed(Failure.DAMAGED) }
                val total = if (m.sizeBytes > 0) m.sizeBytes else conn.contentLengthLong
                // A signed manifest says exactly how big the file is; never write more than that.
                val cap = if (m.sizeBytes > 0) m.sizeBytes else 512L * 1024 * 1024
                var read = 0L; var lastTick = 0L
                conn.inputStream.use { input ->
                    out.outputStream().use { o ->
                        val buf = ByteArray(64 * 1024)
                        while (true) {
                            if (cancel.get()) { out.delete(); return Result.Cancelled }
                            val n = input.read(buf); if (n < 0) break
                            read += n
                            if (read > cap) { out.delete(); return Result.Failed(Failure.DAMAGED) }
                            o.write(buf, 0, n)
                            val now = System.nanoTime()
                            if (now - lastTick > 120_000_000L) { lastTick = now; onProgress(read, total) }
                        }
                    }
                }
                onProgress(read, total)
            } finally { conn.disconnect() }
            return Result.Ok(out)
        } catch (e: IOException) {
            out.delete()
            val full = e.message?.contains("ENOSPC") == true || e.message?.contains("No space", ignoreCase = true) == true
            Log.w(Ipop.TAG, "update download failed: ${e.javaClass.simpleName}: ${e.message}")
            if (full) return Result.Failed(Failure.STORAGE, UpdateFile.bytesNeeded(m.sizeBytes), dir(c).usableSpace)
            return Result.Failed(Failure.DAMAGED)
        }
    }

    /** Step 1 of "Verifying download…": size + SHA-256 (size only for the unsigned legacy feed). */
    fun checkFile(f: File, m: UpdateManifest.Manifest): Failure? {
        val v = UpdateFile.check(f, m.sha256, m.sizeBytes)
        if (v == UpdateFile.FileVerdict.OK) return null
        Log.w(Ipop.TAG, "update file rejected: $v")
        f.delete()
        return Failure.DAMAGED
    }

    /** Step 2: the APK is iPop, the promised build, and signed by the same certificate(s) as this install. */
    fun checkPublisher(c: Context, f: File, m: UpdateManifest.Manifest): Failure? {
        val pm = c.packageManager
        val apk = archiveInfo(pm, f)
        val installed = try { installedInfo(pm, c.packageName) } catch (_: Exception) { null }
        val ok = apk != null && installed != null &&
            UpdateFile.apkMatches(apk.packageName, PackageInfoCompat.getLongVersionCode(apk), m) &&
            UpdateFile.certsMatch(signers(apk), signers(installed))
        if (ok) return null
        Log.w(Ipop.TAG, "update APK rejected: package=${apk?.packageName} code=${apk?.let { PackageInfoCompat.getLongVersionCode(it) }}")
        f.delete()
        return Failure.UNVERIFIED
    }

    /** API 28+ asks for signingInfo; if an archive comes back without it, asks again for the old signatures. */
    @Suppress("DEPRECATION")
    private fun withSigners(get: (Int) -> PackageInfo?): PackageInfo? {
        if (Build.VERSION.SDK_INT >= 28) {
            val p = get(PackageManager.GET_SIGNING_CERTIFICATES)
            if (p?.signingInfo != null) return p
        }
        return get(PackageManager.GET_SIGNATURES)
    }

    private fun archiveInfo(pm: PackageManager, f: File): PackageInfo? = try {
        withSigners { fl -> pm.getPackageArchiveInfo(f.absolutePath, fl) }
    } catch (e: Exception) { Log.w(Ipop.TAG, "archive info: ${e.message}"); null }

    private fun installedInfo(pm: PackageManager, pkg: String): PackageInfo? = withSigners { fl -> pm.getPackageInfo(pkg, fl) }

    /** Current signer certificates (DER). API 28+ signingInfo, else (and when an archive has none) signatures. */
    @Suppress("DEPRECATION")
    private fun signers(p: PackageInfo): List<ByteArray> {
        if (Build.VERSION.SDK_INT >= 28) {
            p.signingInfo?.apkContentsSigners?.takeIf { it.isNotEmpty() }?.let { s -> return s.map { it.toByteArray() } }
        }
        return p.signatures?.map { it.toByteArray() } ?: emptyList()
    }
}
