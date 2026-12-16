package id.co.santos.ipop.checks

import id.co.santos.ipop.UpdateFile
import id.co.santos.ipop.UpdateJson
import id.co.santos.ipop.UpdateManifest
import id.co.santos.ipop.UpdateManifest.Reason
import id.co.santos.ipop.UpdateManifest.Verdict
import java.io.File
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.Base64
import kotlin.system.exitProcess

/**
 * JVM checks for the pure updater rules (UpdateJson / UpdateManifest / UpdateFile). No test library:
 * `gradlew :checks:updaterChecks` (also part of `check`) runs main() and fails the build on any FAIL.
 * Keys are generated here per run; no private key is stored anywhere. The fixture under resources/fixture
 * was signed once with `openssl dgst -sha256 -sign` (interop with the operator tooling) and only its public
 * key is kept.
 */
private var passed = 0
private val failures = mutableListOf<String>()

private fun t(name: String, block: () -> Unit) {
    try { block(); passed++; println("ok    $name") }
    catch (e: Throwable) { failures += name; println("FAIL  $name: ${e.javaClass.simpleName}: ${e.message}") }
}

private fun eq(expected: Any?, actual: Any?) { if (expected != actual) throw AssertionError("expected <$expected> got <$actual>") }
private fun yes(v: Boolean, msg: String = "expected true") { if (!v) throw AssertionError(msg) }

private fun ec(curve: String = "secp256r1"): KeyPair =
    KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec(curve)) }.generateKeyPair()

private fun sign(kp: KeyPair, payload: String): String = Base64.getEncoder().encodeToString(
    Signature.getInstance("SHA256withECDSA").run { initSign(kp.private); update(payload.toByteArray(Charsets.UTF_8)); sign() })

private fun quote(s: String) = "\"" + s.replace("\\", "\\\\").replace("\"", "\\\"") + "\""
private fun envelope(payload: String, sig: String) = "{\"payload\":${quote(payload)},\"sig\":${quote(sig)}}"

private val NOW = UpdateManifest.isoMs("2026-12-16T10:00:00Z")
private const val CURRENT = 4

private fun payload(
    pkg: String = "id.co.santos.ipop", channel: String = "stable", code: Int = 5, sha: String = "a".repeat(64),
    size: Long = 4_200_000, url: String = "/download/android/ipop-$code.apk", mandatory: Boolean = false, min: Int = 0,
    expires: String = "2026-12-30T00:00:00Z", extra: String = "",
) = """{"package":"$pkg","channel":"$channel","versionCode":$code,"versionName":"2.1.1","sha256":"$sha","sizeBytes":$size,""" +
    """"url":"$url","mandatory":$mandatory,"minSupported":$min,"notes":["Chat opens faster","Fixes a crash"],""" +
    """"signedAt":"2026-12-16T09:00:00Z","expiresAt":"$expires"$extra}"""

private fun res(name: String): ByteArray =
    object {}.javaClass.getResourceAsStream("/fixture/$name")?.use { it.readBytes() } ?: error("missing fixture $name")

fun main(args: Array<String>) {
    val kp = ec()
    val keys = UpdateManifest.loadKeys(listOf(kp.public.encoded))
    fun verify(p: String, k: List<java.security.PublicKey> = keys, sig: String = sign(kp, p), current: Int = CURRENT) =
        UpdateManifest.verify(envelope(p, sig), k, NOW, current)
    fun reason(v: Verdict) = (v as? Verdict.Rejected)?.reason

    // ── signature ──
    t("valid manifest is accepted and parsed") {
        val v = verify(payload(channel = "pilot")) as Verdict.Ok
        eq(5, v.m.versionCode); eq("2.1.1", v.m.versionName); eq(4_200_000L, v.m.sizeBytes); yes(v.m.pilot)
        eq(listOf("Chat opens faster", "Fixes a crash"), v.m.notes); yes(!v.m.mandatoryFor(CURRENT))
    }
    t("payload changed after signing -> BAD_SIGNATURE") {
        val p = payload(); val sig = sign(kp, p)
        eq(Reason.BAD_SIGNATURE, reason(verify(p.replace("\"versionCode\":5", "\"versionCode\":6"), sig = sig)))
    }
    t("signature is over the exact bytes (whitespace change breaks it)") {
        val p = payload(); val sig = sign(kp, p)
        eq(Reason.BAD_SIGNATURE, reason(verify(p.replace(",", ", "), sig = sig)))
    }
    t("signed by another key -> BAD_SIGNATURE") { eq(Reason.BAD_SIGNATURE, reason(verify(payload(), sig = sign(ec(), payload())))) }
    t("rotation: current + next key, either verifies") {
        val next = ec()
        val both = UpdateManifest.loadKeys(listOf(kp.public.encoded, next.public.encoded))
        yes(verify(payload(), both, sign(next, payload())) is Verdict.Ok)
        yes(verify(payload(), both, sign(kp, payload())) is Verdict.Ok)
    }
    t("no keys -> BAD_SIGNATURE") { eq(Reason.BAD_SIGNATURE, reason(verify(payload(), emptyList()))) }
    t("update_pub.der: placeholder rejects every manifest, or exactly one real P-256 key") {
        val f = File(args.firstOrNull() ?: "../app/src/main/res/raw/update_pub.der")
        yes(f.isFile, "update_pub.der not found at ${f.absolutePath}")
        val k = UpdateManifest.loadKeys(listOf(f.readBytes()))
        if (k.isEmpty()) {
            yes(String(f.readBytes()).startsWith("PLACEHOLDER"), "update_pub.der is neither a key nor the placeholder")
            eq(Reason.BAD_SIGNATURE, reason(verify(payload(), k)))
            println("      (update_pub.der is the PLACEHOLDER: this build cannot accept any update)")
        } else eq(1, k.size)
    }
    t("P-384 key is not accepted as a manifest key") { eq(0, UpdateManifest.loadKeys(listOf(ec("secp384r1").public.encoded)).size) }
    t("bad base64 / empty sig -> BAD_SIGNATURE") {
        eq(Reason.BAD_SIGNATURE, reason(verify(payload(), sig = "%%%not-base64")))
        eq(Reason.BAD_SIGNATURE, reason(verify(payload(), sig = "")))
    }
    t("envelope not JSON / missing fields -> BAD_SIGNATURE") {
        eq(Reason.BAD_SIGNATURE, reason(UpdateManifest.verify("<html>", keys, NOW, CURRENT)))
        eq(Reason.BAD_SIGNATURE, reason(UpdateManifest.verify("{\"payload\":\"{}\"}", keys, NOW, CURRENT)))
        eq(Reason.BAD_SIGNATURE, reason(UpdateManifest.verify("[]", keys, NOW, CURRENT)))
    }
    t("unsigned legacy /latest body is never accepted") {
        val legacy = """{"versionCode":5,"versionName":"2.1.1","sizeBytes":100,"url":"/download/ipop.apk","notes":["a"],"minSupported":9}"""
        eq(Reason.BAD_SIGNATURE, reason(UpdateManifest.verify(legacy, keys, NOW, CURRENT)))
        eq(Reason.BAD_SIGNATURE, reason(UpdateManifest.verify(envelope(legacy, ""), keys, NOW, CURRENT)))
    }
    t("openssl-signed fixture (DER ECDSA, \\u escapes in notes) verifies") {
        val p = String(res("openssl_payload.json"), Charsets.UTF_8)
        val k = UpdateManifest.loadKeys(listOf(res("openssl_pub.der")))
        eq(1, k.size)
        val v = UpdateManifest.verify(envelope(p, String(res("openssl_sig.b64")).trim()), k, NOW, CURRENT) as Verdict.Ok
        eq("Café ✓ notes", v.m.notes[1]); eq("pilot", v.m.channel); eq(5, v.m.versionCode)
    }

    // ── rules after the signature ──
    t("wrong package -> WRONG_PACKAGE") { eq(Reason.WRONG_PACKAGE, reason(verify(payload(pkg = "com.evil")))) }
    t("expired -> EXPIRED") { eq(Reason.EXPIRED, reason(verify(payload(expires = "2026-12-16T09:59:59Z")))) }
    t("same / older versionCode -> NOT_NEWER (anti-downgrade)") {
        eq(Reason.NOT_NEWER, reason(verify(payload(code = CURRENT))))
        eq(Reason.NOT_NEWER, reason(verify(payload(code = 1))))
    }
    t("url must stay on https://ipop.santos.co.id") {
        eq(Reason.BAD_URL, reason(verify(payload(url = "https://evil.example/ipop-5.apk"))))
        eq(Reason.BAD_URL, reason(verify(payload(url = "//evil.example/ipop-5.apk"))))
        eq(Reason.BAD_URL, reason(verify(payload(url = "http://ipop.santos.co.id/download/android/ipop-5.apk"))))
        eq(Reason.BAD_URL, reason(verify(payload(url = "https://ipop.santos.co.id@evil.example/x.apk"))))
        yes(verify(payload(url = "https://ipop.santos.co.id/download/android/ipop-5.apk")) is Verdict.Ok)
    }
    t("url must be exactly /download/android/ipop-<versionCode>.apk") {
        eq(Reason.BAD_URL, reason(verify(payload(code = 5, url = "/download/android/ipop-6.apk"))))
        eq(Reason.BAD_URL, reason(verify(payload(url = "/download/ipop.apk"))))
        eq(Reason.BAD_URL, reason(verify(payload(url = "/download/android/ipop-5.apk?x=1"))))
        eq(Reason.BAD_URL, reason(verify(payload(url = "/download/android/../android/ipop-5.apk"))))
        yes(UpdateManifest.urlAllowed("/download/android/ipop-7.apk", 7))
    }
    t("signed but malformed payload -> MALFORMED") {
        eq(Reason.MALFORMED, reason(verify(payload(sha = "A".repeat(64)))))
        eq(Reason.MALFORMED, reason(verify(payload(sha = "abc"))))
        eq(Reason.MALFORMED, reason(verify(payload(channel = "beta"))))
        eq(Reason.MALFORMED, reason(verify(payload(size = 0))))
        eq(Reason.MALFORMED, reason(verify(payload().replace(",\"minSupported\":0", ""))))
        eq(Reason.MALFORMED, reason(verify(payload(extra = ",\"package\":\"x\""))))
    }
    t("mandatory = flag OR installed below minSupported") {
        yes((verify(payload(mandatory = true)) as Verdict.Ok).m.mandatoryFor(CURRENT))
        yes((verify(payload(min = 5)) as Verdict.Ok).m.mandatoryFor(CURRENT))
        yes(!(verify(payload(min = 4)) as Verdict.Ok).m.mandatoryFor(CURRENT))
    }

    t("/release answer: only an oversized 2xx is 'can't be verified'; 404 silent; big error pages retry") {
        eq(UpdateManifest.Answer.VERIFY, UpdateManifest.answerKind(200, false))
        eq(UpdateManifest.Answer.TOO_LARGE, UpdateManifest.answerKind(200, true))
        eq(UpdateManifest.Answer.NONE, UpdateManifest.answerKind(404, false))
        eq(UpdateManifest.Answer.NONE, UpdateManifest.answerKind(404, true))
        for (code in listOf(500, 502, 503, 403, 302, 0, -1)) for (tr in listOf(false, true))
            eq(UpdateManifest.Answer.RETRY, UpdateManifest.answerKind(code, tr))
    }

    // ── JSON reader ──
    t("json: escapes, nesting, numbers") {
        val o = UpdateJson.parse("""{"a":"x\"y\\zA","b":[1,-2,3.5,true,null],"c":{}}""") as Map<*, *>
        eq("x\"y\\zA", o["a"]); eq(listOf(1L, -2L, 3.5, true, null), o["b"]); eq(emptyMap<String, Any>(), o["c"])
    }
    t("json: \\u needs exactly 4 hex digits; numbers are ASCII JSON numbers only") {
        eq("A\u00e9", (UpdateJson.parse("\"\\u0041\\u00E9\"")))
        for (bad in listOf("\"\\u+041\"", "\"\\u04G1\"", "\"\\u041\"", "[+1]", "[\u0661]", "[01]", "[1.]", "[.5]", "[1e]", "[--1]")) {
            try { UpdateJson.parse(bad); throw AssertionError("accepted $bad") } catch (_: UpdateJson.Malformed) { }
        }
        eq(listOf(-0L, 10L, 1.5, 2e3), UpdateJson.parse("[-0,10,1.5,2e3]"))
    }
    t("json: duplicate key / trailing data / raw control char are rejected") {
        for (bad in listOf("""{"a":1,"a":2}""", """{"a":1} x""", "{\"a\":\"\n\"}", """{"a":}""", """[1,]""")) {
            try { UpdateJson.parse(bad); throw AssertionError("accepted $bad") } catch (_: UpdateJson.Malformed) { }
        }
    }

    // ── downloaded file ──
    val dir = File(System.getProperty("java.io.tmpdir"), "ipop-checks-${System.nanoTime()}").apply { mkdirs() }
    try {
        t("flow fixture: signed manifest -> download -> size+SHA-256 OK; truncated / flipped byte -> rejected") {
            val apk = ByteArray(300_000) { (it * 31 + 7).toByte() }
            val sha = UpdateFile.hex(java.security.MessageDigest.getInstance("SHA-256").digest(apk))
            val m = (verify(payload(sha = sha, size = apk.size.toLong())) as Verdict.Ok).m
            val f = File(dir, "ipop-5.apk").apply { writeBytes(apk) }
            eq(UpdateFile.FileVerdict.OK, UpdateFile.check(f, m.sha256, m.sizeBytes))
            f.writeBytes(apk.copyOf(apk.size - 1))
            eq(UpdateFile.FileVerdict.SIZE_MISMATCH, UpdateFile.check(f, m.sha256, m.sizeBytes))
            f.writeBytes(apk.copyOf().also { it[1000] = (it[1000] + 1).toByte() })
            eq(UpdateFile.FileVerdict.HASH_MISMATCH, UpdateFile.check(f, m.sha256, m.sizeBytes))
            f.delete()
            eq(UpdateFile.FileVerdict.SIZE_MISMATCH, UpdateFile.check(f, m.sha256, m.sizeBytes))
        }
    } finally { dir.deleteRecursively() }

    t("certificates: same set matches; other / extra / missing do not") {
        val a = byteArrayOf(1, 2, 3); val b = byteArrayOf(9, 9)
        yes(UpdateFile.certsMatch(listOf(a), listOf(a.copyOf())))
        yes(!UpdateFile.certsMatch(listOf(b), listOf(a)))
        yes(!UpdateFile.certsMatch(listOf(a, b), listOf(a)))
        yes(!UpdateFile.certsMatch(emptyList(), listOf(a)))
        yes(!UpdateFile.certsMatch(listOf(a), emptyList()))
    }
    t("APK package/versionCode must equal the manifest") {
        val m = (verify(payload()) as Verdict.Ok).m
        yes(UpdateFile.apkMatches("id.co.santos.ipop", 5, m))
        yes(!UpdateFile.apkMatches("id.co.santos.ipop", 6, m))
        yes(!UpdateFile.apkMatches("com.evil", 5, m))
        yes(!UpdateFile.apkMatches(null, 5, m))
    }
    t("sizes as in the mockup") {
        eq("4.2 MB", UpdateFile.sizeText(4_200_000)); eq("1.8 of 4.2 MB", UpdateFile.progressText(1_800_000, 4_200_000))
        eq(12_600_000L, UpdateFile.bytesNeeded(4_200_000))
    }

    println("\n$passed passed, ${failures.size} failed")
    if (failures.isNotEmpty()) exitProcess(1)
}
