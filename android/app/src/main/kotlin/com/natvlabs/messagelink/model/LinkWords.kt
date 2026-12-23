package com.natvlabs.messagelink.model

import java.net.IDN
import java.text.Normalizer

/**
 * The sites the words of one drawn line name, and so which links may stand in it. Words like "Learn more" stand for any link; words with a site's name in them
 * stand only for that site, or the reader is sent somewhere the words deny. The whole line is read, as links that touch read as one name to the eye whatever
 * each one's own words are. The PC holds the same rule (LinkWords.cs), and both read tests/MessageLink.ContractTests/Fixtures/link-words-cases.json
 * (LinkWordsTest).
 *
 * [pieces]: where each piece of the line starts, in order: a style, a link, an address the link finder found (SharedLinks.inText).
 */
class LinkWords(private val line: String, private val pieces: List<Int>) {
    // A site named in the characters [from, to) of the line, its path included; no site: an address no link would open as written.
    private class Named(val from: Int, val to: Int, val site: String?)
    private val names = names(0, line.length)

    /** Whether the characters [from, to) may be a link to [target]: a web page, and no other site named by their own words or by what they read as in the line. */
    fun standFor(from: Int, to: Int, target: String): Boolean {
        val site = siteOf(target) ?: return false
        val words = line.substring(from, to)
        // The link's own address, or the file it opens, with nothing touching it.
        val itself = words == target || words == fileOf(target)
        fun agrees(name: Named) = name.site == site || itself && name.from == from && name.to == to
        if (!names(from, to).all(::agrees)) return false
        // The first name that ends past the link's start: they are in order and never overlap.
        var at = names.binarySearch { if (it.to <= from) -1 else 1 }.inv()
        while (at < names.size && names[at].from < to) if (!agrees(names[at++])) return false
        return true
    }

    // The sites named in the characters [first, last) of the line, read as if they stood alone.
    private fun names(first: Int, last: Int): List<Named> = buildList {
        val read = Read(line.substring(first, last))
        val text = read.text
        fun at(i: Int) = first + read.at[i]
        // Where the address before was drawn as ending, in what was read and in the line: a name that starts in it counts only when it goes on past there.
        var cut = 0
        var cutAt = first
        fun add(start: Int, to: Int, site: String?) = add(Named(maxOf(at(start), cutAt), to, site))

        // Where the address read from [start] ends, looked for from [begin] on, in what was read and in the line: where the finder would end it, or before a
        // piece of the line when the finder would leave out the end of what is drawn up to there. With nothing to leave out, the eye reads on into that piece.
        fun addressEnd(start: Int, begin: Int): Pair<Int, Int> {
            val address = SharedLinks.WrittenAddress(line, at(start))
            var i = begin
            var piece = pieces.binarySearch { if (it <= at(begin)) -1 else 1 }.inv()
            while (i < text.length && !endsAddress(line[at(i)])) {
                while (piece < pieces.size && pieces[piece] <= at(i)) {
                    val to = address.end(pieces[piece])
                    if (to != pieces[piece++]) {
                        while (i > begin && at(i - 1) >= to) i--
                        return i to to
                    }
                }
                i++
            }
            return i to at(i)
        }

        // Where reading goes on after an address with its host or path from [begin]. Ended before a piece of the line, its last word may still go on in that
        // piece: ",bank." and a link "example" after it read as one name.
        fun after(begin: Int, end: Int, to: Int): Int {
            if (end == text.length || at(end) > to || endsAddress(line[at(end)])) return end
            cut = end
            cutAt = to
            var word = end
            while (word > begin && (text[word - 1] == '.' || inName(text, word - 1))) word--
            return word
        }

        var i = 0
        while (i < text.length) {
            val start = i
            val scheme = Schemes.firstOrNull { text.startsWith(it, start) }
            if (scheme != null) {
                val from = i + scheme.length
                val (end, to) = addressEnd(start, from)
                val authority = text.substring(from, end).takeWhile { it !in "/\\?#" }.trimEnd('.', ',', ';', ':', '!', '?', ')', ']')
                // Credentials in it, or a host that is no name: no link opens it as written.
                if (authority.isNotEmpty()) add(start, to, siteIn(authority))
                i = after(from, end, to)
                continue
            }
            if (!inName(text, i)) { i++; continue }
            while (i < text.length && (inName(text, i) || text[i] == '.' && i + 1 < text.length && inName(text, i + 1))) i++
            val name = text.substring(start, i).trim('-', '_')
            if (i <= cut || !isSite(name)) continue
            // The address's own path may hold a dotted name of its own.
            if (i < text.length && text[i] == ':') { i++; while (i < text.length && text[i] in '0'..'9') i++ }
            val (end, to) = if (i < text.length && text[i] in "/?#") addressEnd(start, i) else i to at(i)
            add(start, to, site(name))
            i = after(i, end, to)
        }
    }

    companion object {
        // Endings of common files that are no top-level domain: "report.pdf" can't be a site. One that is both ("md", "py", "sh", "zip") reads as a site,
        // unless it is the very file the link opens (fileOf).
        private val FileEndings = setOf(
            "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "csv", "txt", "rtf", "odt", "ods", "epub", "png", "jpg", "jpeg", "gif", "webp", "heic", "svg",
            "wav", "avi", "mkv", "webm", "ics", "vcf", "log", "ini", "cfg", "conf", "yaml", "yml", "toml", "json", "xml", "html", "htm", "css", "js", "jsx", "ts", "tsx",
            "cs", "kt", "go", "rb", "php", "cpp", "sql", "bat", "cmd", "exe", "msi", "dll", "apk", "iso", "tar", "gz", "rar", "bak", "tmp", "db", "ipynb",
        )
        // Source and text files Hermes links by name whose endings are small countries' domains too.
        private val FileDomains = listOf(".md", ".py", ".rs", ".sh")
        private val Schemes = listOf("https://", "http://")

        /**
         * [words] without control characters and bidi overrides, embeddings and isolates (one of which turns "Invoice[RLO]fdp.exe" round to read as a PDF): nothing
         * anyone types. The marks and joiners right-to-left words and emoji are written with stay.
         */
        fun spoken(words: String): String = if (words.none(::unspoken)) words else words.filterNot(::unspoken)

        private fun unspoken(c: Char) = Character.isISOControl(c) && c != '\t' && c != '\n' && c != '\r' || c in '\u202A'..'\u202E' || c in '\u2066'..'\u2069'

        /**
         * The site a web [address] opens, in the form it is looked up by and without "www."; null for one that opens none: another scheme, no host, one that is no
         * name, or credentials before it, the old way of dressing one site up as another.
         */
        fun siteOf(address: String): String? {
            val scheme = Schemes.firstOrNull { address.startsWith(it, ignoreCase = true) } ?: return null
            return siteIn(address.substring(scheme.length).takeWhile { it !in "/?#" })
        }

        private fun fileOf(target: String): String? =
            target.takeWhile { it !in "?#" }.substringAfter("://").substringAfterLast('/', "").takeIf { name -> FileDomains.any { name.endsWith(it, ignoreCase = true) } }

        // The words as the eye reads them, and where each character read stands in them: without characters that draw nothing, and with letters and dots that are
        // only another form of a plain one (full width, mathematical) made plain, a letter and its marks at a time. An ideographic full stop is a dot between
        // plain letters alone; between ideographs it ends a sentence.
        private class Read(words: String) {
            val at = ArrayList<Int>(words.length + 1)
            val text: String
            init {
                val plain = StringBuilder(words.length)
                var i = 0
                while (i < words.length) {
                    val from = i
                    val letter = pointAt(words, i)
                    i += Character.charCount(letter)
                    if (isUnseen(letter)) continue
                    if (letter < 128 && (i == words.length || words[i].code < 128)) { plain.append(letter.toChar().lowercaseChar()); at += from; continue }
                    val whole = StringBuilder().appendCodePoint(letter)
                    while (i < words.length) {
                        val mark = pointAt(words, i)
                        if (!isUnseen(mark)) if (isMark(mark)) whole.appendCodePoint(mark) else break
                        i += Character.charCount(mark)
                    }
                    plain.append(Normalizer.normalize(whole, Normalizer.Form.NFKC).lowercase())
                    while (at.size < plain.length) at += from
                }
                at += words.length
                for (n in 1 until plain.length - 1) if (plain[n] == '\u3002' && plainLetter(plain[n - 1]) && plainLetter(plain[n + 1])) plain[n] = '.'
                text = plain.toString()
            }
        }

        // Half of a character standing alone reads as the one drawn for it, and so does a code that is no character: neither has a plain form.
        private fun pointAt(words: String, i: Int) = words.codePointAt(i).let { if (it in 0xD800..0xDFFF || it in 0xFDD0..0xFDEF || it and 0xFFFE == 0xFFFE) 0xFFFD else it }

        // The PC's UnseenText, less what parts the words around it: control and format characters, except the number signs of Arabic and Kaithi, which are drawn,
        // and the joiner, fillers, vowels, selectors and unassigned characters outside those categories that are drawn as nothing.
        private fun isUnseen(point: Int) = when (point) {
            in 0x0600..0x0605, 0x06DD, 0x070F, 0x0890, 0x0891, 0x08E2, 0x110BD, 0x110CD -> false
            0x034F, 0x115F, 0x1160, 0x17B4, 0x17B5, in 0x180B..0x180F, 0x2065, 0x2800, 0x3164, in 0xFE00..0xFE0F, 0xFFA0, in 0xFFF0..0xFFF8, in 0xE0000..0xE0FFF -> true
            else -> Character.getType(point) == Character.FORMAT.toInt() || Character.isISOControl(point) && !Character.toChars(point)[0].isWhitespace()
        }
        private fun isMark(point: Int) = when (Character.getType(point).toByte()) {
            Character.NON_SPACING_MARK, Character.COMBINING_SPACING_MARK, Character.ENCLOSING_MARK -> true
            else -> false
        }

        private fun plainLetter(c: Char) = c in 'a'..'z' || c in '0'..'9'

        // Any alphabet's letters and marks, so a name spelled with a lookalike is still a name, and not the one it looks like.
        private fun inName(text: String, at: Int): Boolean {
            val c = text[at]
            if (c == '-' || c == '_') return true
            val point = if (c.isLowSurrogate() && at > 0) text.codePointAt(at - 1) else text.codePointAt(at)
            return Character.isLetterOrDigit(point) || isMark(point)
        }

        private fun isSite(name: String): Boolean {
            val labels = name.split('.')
            if (labels.size < 2) return false
            if (labels.size == 4 && labels.all { label -> label.length in 1..3 && label.all { it in '0'..'9' } && label.toInt() <= 255 }) return true
            val last = labels.last()
            return last.startsWith("xn--") || last.length >= 2 && last.none { it.isDigit() || it == '-' || it == '_' } && last !in FileEndings
        }

        private fun endsAddress(c: Char) = c.isWhitespace() || c in "<>\"'"

        // The site of an address's part between its scheme and its path, which may carry a port.
        private fun siteIn(authority: String): String? {
            val colon = authority.lastIndexOf(':')
            val host = if (colon > authority.lastIndexOf(']') && authority.substring(colon + 1).all { it in '0'..'9' }) authority.substring(0, colon) else authority
            return site(host)
        }

        // No name is longer than this in its plain form, and working out the plain form of one as long as a message could take minutes.
        private const val MAX_NAME = 253
        private fun site(host: String): String? {
            val name = host.removeSurrounding("[", "]").trimEnd('.').lowercase()
            if (name.length > MAX_NAME) return null
            val whole = if (name.all { it.code < 128 }) name else runCatching { IDN.toASCII(name).lowercase() }.getOrNull() ?: return null
            if (whole.length > MAX_NAME) return null
            val ascii = whole.removePrefix("www.")
            val address = host.startsWith('[') && host.endsWith(']')
            return ascii.takeIf { it.isNotEmpty() && it.split('.').all { label -> label.isNotEmpty() } && it.all { c -> plainLetter(c) || c in "-_." || address && c == ':' } }
        }
    }
}
