package id.co.santos.ipop

import java.io.File
import java.security.MessageDigest

/** Checks on the downloaded APK that need no Android API (run by `:checks` on the JVM). */
internal object UpdateFile {
    enum class FileVerdict { OK, SIZE_MISMATCH, HASH_MISMATCH }

    /** What the sheet's error cards map to (mockup pair 4). */
    enum class Failure { DAMAGED, UNVERIFIED, STORAGE }

    fun sha256Hex(f: File): String {
        val md = MessageDigest.getInstance("SHA-256")
        f.inputStream().use { input ->
            val buf = ByteArray(64 * 1024)
            while (true) { val n = input.read(buf); if (n < 0) break; md.update(buf, 0, n) }
        }
        return hex(md.digest())
    }

    fun hex(b: ByteArray): String = b.joinToString("") { "%02x".format(it.toInt() and 0xff) }

    /** Size first (cheap, catches a cut connection), then the hash. A null hash (legacy feed) checks size only when known. */
    fun check(f: File, sha256: String?, sizeBytes: Long): FileVerdict {
        if (!f.isFile) return FileVerdict.SIZE_MISMATCH
        if (sizeBytes > 0 && f.length() != sizeBytes) return FileVerdict.SIZE_MISMATCH
        if (sha256 != null && sha256Hex(f) != sha256) return FileVerdict.HASH_MISMATCH
        return FileVerdict.OK
    }

    /**
     * Signer certificates of the downloaded APK vs the installed app, compared as SHA-256 digests of the DER
     * certificates. Both must be present and the sets equal (same publisher, no extra or missing signer).
     */
    fun certsMatch(apk: List<ByteArray>, installed: List<ByteArray>): Boolean {
        if (apk.isEmpty() || installed.isEmpty()) return false
        fun digests(l: List<ByteArray>) = l.map { hex(MessageDigest.getInstance("SHA-256").digest(it)) }.toSet()
        return digests(apk) == digests(installed)
    }

    /** The APK must be the package and build the manifest promised. */
    fun apkMatches(apkPackage: String?, apkVersionCode: Long, m: UpdateManifest.Manifest): Boolean =
        apkPackage == m.pkg && apkVersionCode == m.versionCode.toLong()

    /** Room needed before downloading: the file, the installer's copy and the unpacked app (mockup: 4.2 MB -> ~12 MB). */
    fun bytesNeeded(sizeBytes: Long): Long = if (sizeBytes <= 0) 60L * 1024 * 1024 else sizeBytes * 3

    fun sizeText(b: Long): String = when {
        b <= 0 -> ""
        b >= 1_000_000 -> String.format(java.util.Locale.US, "%.1f MB", b / 1_000_000.0)
        else -> String.format(java.util.Locale.US, "%d KB", (b / 1000).coerceAtLeast(1))
    }

    /** "1.8 of 4.2 MB" (mockup pair 2). Total unknown -> just what arrived. */
    fun progressText(read: Long, total: Long): String = when {
        total <= 0 -> sizeText(read)
        total >= 1_000_000 -> String.format(java.util.Locale.US, "%.1f of %.1f MB", read / 1_000_000.0, total / 1_000_000.0)
        else -> String.format(java.util.Locale.US, "%d of %d KB", read / 1000, total / 1000)
    }
}
