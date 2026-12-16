package id.co.santos.ipop

import java.security.KeyFactory
import java.security.PublicKey
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.X509EncodedKeySpec
import java.time.Instant
import java.time.OffsetDateTime
import java.util.Base64

/**
 * Signed release manifest (contract: reports/android-updater/kontrak-manifest.md). Pure Kotlin + java.security,
 * no android.*, so `:checks` runs every rule on the JVM.
 *
 * Server sends `{"payload":"<json string>","sig":"<base64 DER ECDSA P-256/SHA-256>"}`. The signature covers the
 * UTF-8 bytes of `payload` exactly; the payload is parsed only after the signature verified against one of the
 * bundled keys (res/raw/update_pub.der, optional update_pub_next.der).
 */
internal object UpdateManifest {
    const val PACKAGE = "id.co.santos.ipop"
    private const val HOST_PREFIX = "https://ipop.santos.co.id/"

    data class Manifest(
        val pkg: String,
        val channel: String,
        val versionCode: Int,
        val versionName: String,
        /** Lower-case hex; null only for the unsigned legacy /latest feed. */
        val sha256: String?,
        val sizeBytes: Long,
        val url: String,
        val mandatoryFlag: Boolean,
        val minSupported: Int,
        val notes: List<String>,
        val expiresAtMs: Long,
        val signed: Boolean,
    ) {
        val pilot get() = channel == "pilot"
        /** Mandatory = `mandatory: true` OR the installed build is below minSupported. Never for unsigned feeds. */
        fun mandatoryFor(currentCode: Int) = signed && (mandatoryFlag || currentCode < minSupported)
    }

    enum class Reason {
        /** No valid key, bad base64, or the signature does not match any bundled key. */
        BAD_SIGNATURE,
        /** Signed, but the payload is not the agreed shape. */
        MALFORMED,
        WRONG_PACKAGE,
        EXPIRED,
        /** Same or older than the installed build: nothing to offer (anti-downgrade). */
        NOT_NEWER,
        /** url is not on https://ipop.santos.co.id. */
        BAD_URL,
    }

    sealed class Verdict {
        data class Ok(val m: Manifest) : Verdict()
        data class Rejected(val reason: Reason, val detail: String = "") : Verdict()
    }

    /** X.509 SubjectPublicKeyInfo DER blobs -> EC P-256 keys. Invalid blobs (the committed placeholder) are skipped. */
    fun loadKeys(ders: List<ByteArray>): List<PublicKey> = ders.mapNotNull { der ->
        try {
            val k = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(der))
            if (k is ECPublicKey && k.params.curve.field.fieldSize == 256) k else null
        } catch (_: Exception) { null }
    }

    fun signatureValid(payload: String, sigB64: String, keys: List<PublicKey>): Boolean {
        if (keys.isEmpty()) return false
        val sig = try { Base64.getDecoder().decode(sigB64.trim()) } catch (_: IllegalArgumentException) { return false }
        val bytes = payload.toByteArray(Charsets.UTF_8)
        return keys.any { k ->
            try {
                Signature.getInstance("SHA256withECDSA").run { initVerify(k); update(bytes); verify(sig) }
            } catch (_: Exception) { false }
        }
    }

    /** Body of GET /api/app/android/release -> verdict. Order: signature, shape, package, expiry, url, version. */
    fun verify(body: String, keys: List<PublicKey>, nowMs: Long, currentCode: Int): Verdict {
        val env = try { UpdateJson.parse(body) as? Map<*, *> } catch (_: UpdateJson.Malformed) { null }
            ?: return Verdict.Rejected(Reason.BAD_SIGNATURE, "envelope is not a JSON object")
        val payload = env["payload"] as? String ?: return Verdict.Rejected(Reason.BAD_SIGNATURE, "no payload")
        val sig = env["sig"] as? String ?: return Verdict.Rejected(Reason.BAD_SIGNATURE, "no sig")
        if (!signatureValid(payload, sig, keys)) return Verdict.Rejected(Reason.BAD_SIGNATURE, "signature does not verify")
        val m = try { parsePayload(payload) } catch (e: Exception) {
            return Verdict.Rejected(Reason.MALFORMED, e.message ?: "payload")
        }
        return check(m, nowMs, currentCode)
    }

    /** Rules after the signature (also used to re-check a stored manifest on every resume). */
    fun check(m: Manifest, nowMs: Long, currentCode: Int): Verdict = when {
        m.pkg != PACKAGE -> Verdict.Rejected(Reason.WRONG_PACKAGE, m.pkg)
        m.expiresAtMs <= nowMs -> Verdict.Rejected(Reason.EXPIRED)
        !urlAllowed(m.url) -> Verdict.Rejected(Reason.BAD_URL, m.url)
        m.versionCode <= currentCode -> Verdict.Rejected(Reason.NOT_NEWER, "${m.versionCode}")
        else -> Verdict.Ok(m)
    }

    fun parsePayload(payload: String): Manifest {
        val o = UpdateJson.parse(payload) as? Map<*, *> ?: throw IllegalArgumentException("payload is not an object")
        fun str(k: String) = o[k] as? String ?: throw IllegalArgumentException("$k missing")
        fun long(k: String) = o[k] as? Long ?: throw IllegalArgumentException("$k missing")
        fun bool(k: String) = o[k] as? Boolean ?: throw IllegalArgumentException("$k missing")
        val channel = str("channel")
        require(channel == "stable" || channel == "pilot") { "channel $channel" }
        val code = long("versionCode")
        require(code in 1..Int.MAX_VALUE) { "versionCode $code" }
        val sha = str("sha256")
        require(sha.length == 64 && sha.all { it in '0'..'9' || it in 'a'..'f' }) { "sha256 must be 64 lower-case hex" }
        val size = long("sizeBytes")
        require(size > 0) { "sizeBytes $size" }
        val min = long("minSupported")
        require(min in 0..Int.MAX_VALUE) { "minSupported $min" }
        val notes = (o["notes"] as? List<*> ?: throw IllegalArgumentException("notes missing"))
            .map { it as? String ?: throw IllegalArgumentException("notes must be strings") }.filter { it.isNotBlank() }
        str("signedAt").let { isoMs(it) }
        return Manifest(
            pkg = str("package"), channel = channel, versionCode = code.toInt(), versionName = str("versionName"),
            sha256 = sha, sizeBytes = size, url = str("url"), mandatoryFlag = bool("mandatory"),
            minSupported = min.toInt(), notes = notes, expiresAtMs = isoMs(str("expiresAt")), signed = true,
        )
    }

    /**
     * Unsigned legacy feed GET /api/app/android/latest, used only when /release answers 404 (server without a
     * release.json). Never mandatory and without a hash: only the APK certificate/package/version checks and the
     * size protect it, which is still stricter than 2.1.0 and older (they checked nothing).
     */
    fun parseLegacy(body: String, currentCode: Int): Manifest? {
        val o = try { UpdateJson.parse(body) as? Map<*, *> } catch (_: UpdateJson.Malformed) { null } ?: return null
        val code = (o["versionCode"] as? Long)?.takeIf { it in 1..Int.MAX_VALUE }?.toInt() ?: return null
        if (code <= currentCode) return null
        val url = o["url"] as? String ?: "/download/ipop.apk"
        if (!urlAllowed(url)) return null
        val notes = (o["notes"] as? List<*>)?.mapNotNull { it as? String }?.filter { it.isNotBlank() } ?: emptyList()
        return Manifest(PACKAGE, "stable", code, o["versionName"] as? String ?: "$code", null,
            (o["sizeBytes"] as? Long)?.coerceAtLeast(0) ?: 0, url, false, 0, notes, Long.MAX_VALUE, signed = false)
    }

    /** Relative path or an absolute https://ipop.santos.co.id/ URL; nothing that could leave the host. */
    fun urlAllowed(url: String): Boolean {
        if (url.any { it == '\\' || it == '@' || it.isWhitespace() } || url.contains("..")) return false
        if (url.startsWith("/")) return !url.startsWith("//")
        return url.startsWith(HOST_PREFIX)
    }

    fun isoMs(s: String): Long = try { Instant.parse(s).toEpochMilli() } catch (_: Exception) {
        OffsetDateTime.parse(s).toInstant().toEpochMilli()
    }
}
