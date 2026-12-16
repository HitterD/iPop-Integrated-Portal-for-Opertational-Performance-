package id.co.santos.ipop

/**
 * Strict little JSON reader for the update manifest payload. Pure Kotlin (no org.json, no android.*), so the
 * manifest rules run in the JVM checks (`:checks`). Objects -> Map, arrays -> List, numbers -> Long or Double,
 * plus String / Boolean / null. Anything malformed (trailing data, bad escape, control character) throws.
 */
internal object UpdateJson {
    class Malformed(msg: String) : Exception(msg)

    fun parse(s: String): Any? {
        val p = Parser(s)
        p.ws()
        val v = p.value(0)
        p.ws()
        if (p.i != s.length) throw Malformed("trailing data at ${p.i}")
        return v
    }

    private class Parser(val s: String) {
        var i = 0

        fun ws() { while (i < s.length && s[i] in " \t\r\n") i++ }

        fun value(depth: Int): Any? {
            if (depth > 16) throw Malformed("too deep")
            if (i >= s.length) throw Malformed("unexpected end")
            return when (s[i]) {
                '{' -> obj(depth)
                '[' -> arr(depth)
                '"' -> str()
                't' -> lit("true", true)
                'f' -> lit("false", false)
                'n' -> lit("null", null)
                else -> num()
            }
        }

        fun lit(word: String, v: Any?): Any? {
            if (!s.startsWith(word, i)) throw Malformed("bad literal at $i")
            i += word.length
            return v
        }

        fun obj(depth: Int): Map<String, Any?> {
            val m = LinkedHashMap<String, Any?>()
            i++; ws()
            if (i < s.length && s[i] == '}') { i++; return m }
            while (true) {
                ws()
                if (i >= s.length || s[i] != '"') throw Malformed("key expected at $i")
                val k = str()
                ws(); expect(':'); ws()
                if (m.containsKey(k)) throw Malformed("duplicate key $k")
                m[k] = value(depth + 1)
                ws()
                if (i < s.length && s[i] == ',') { i++; continue }
                expect('}'); return m
            }
        }

        fun arr(depth: Int): List<Any?> {
            val l = ArrayList<Any?>()
            i++; ws()
            if (i < s.length && s[i] == ']') { i++; return l }
            while (true) {
                ws(); l.add(value(depth + 1)); ws()
                if (i < s.length && s[i] == ',') { i++; continue }
                expect(']'); return l
            }
        }

        fun expect(c: Char) {
            if (i >= s.length || s[i] != c) throw Malformed("'$c' expected at $i")
            i++
        }

        fun str(): String {
            expect('"')
            val b = StringBuilder()
            while (true) {
                if (i >= s.length) throw Malformed("unterminated string")
                val c = s[i++]
                when {
                    c == '"' -> return b.toString()
                    c == '\\' -> {
                        if (i >= s.length) throw Malformed("bad escape")
                        when (val e = s[i++]) {
                            '"' -> b.append('"'); '\\' -> b.append('\\'); '/' -> b.append('/')
                            'b' -> b.append('\b'); 'f' -> b.append('\u000C'); 'n' -> b.append('\n')
                            'r' -> b.append('\r'); 't' -> b.append('\t')
                            'u' -> {
                                val h = if (i + 4 <= s.length) s.substring(i, i + 4) else ""
                                if (h.length != 4 || !h.all { it in '0'..'9' || it in 'a'..'f' || it in 'A'..'F' }) throw Malformed("bad \\u escape")
                                b.append(h.toInt(16).toChar())
                                i += 4
                            }
                            else -> throw Malformed("bad escape \\$e")
                        }
                    }
                    c < ' ' -> throw Malformed("control character in string")
                    else -> b.append(c)
                }
            }
        }

        fun num(): Any {
            val start = i
            if (i < s.length && s[i] == '-') i++
            while (i < s.length && (s[i] in '0'..'9' || s[i] in ".eE+-")) i++
            val t = s.substring(start, i)
            // ASCII digits only (toLong/toDouble alone would take other Unicode digits and a leading '+').
            if (!Regex("-?(0|[1-9][0-9]*)(\\.[0-9]+)?([eE][+-]?[0-9]+)?").matches(t)) throw Malformed("bad number at $start")
            val isInt = t.none { it in ".eE" }
            return if (isInt) t.toLongOrNull() ?: throw Malformed("bad number $t")
            else t.toDoubleOrNull() ?: throw Malformed("bad number $t")
        }
    }
}
