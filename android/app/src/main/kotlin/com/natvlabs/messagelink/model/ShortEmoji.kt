package com.natvlabs.messagelink.model

/**
 * Which messages are drawn large with no bubble: one to three emoji and nothing else. The PC's EmojiText, reading the same list of emoji
 * (src/MessageLink.Presentation/Services/Emoji/EmojiSequences.txt, a resource of the app) and held to the same table of cases
 * (tests/MessageLink.ContractTests/Fixtures/short-emoji-cases.json, ShortEmojiTest).
 */
internal object ShortEmoji {
    private const val MOST = 3
    private const val LONGEST_TEXT = 256

    private class Sequences(val all: Set<String>) { val longest = all.maxOf { it.length } }

    // Read once something could be an emoji: most messages are told apart by how they start.
    private val sequences by lazy {
        Sequences(ShortEmoji::class.java.getResourceAsStream("/EmojiSequences.txt")!!.bufferedReader().useLines { lines ->
            lines.filter { it.isNotBlank() }.mapTo(HashSet(8192)) { line ->
                buildString { line.trim().split(' ').forEach { appendCodePoint(it.toInt(16)) } }
            }
        })
    }

    fun only(text: String): Boolean {
        if (text.length > LONGEST_TEXT || !mayStart(text)) return false
        var at = 0
        var count = 0
        while (at < text.length) {
            if (text[at].isWhitespace()) { at++; continue }
            // The longest that fits, as one drawn emoji is often several that are emoji alone.
            val end = (minOf(text.length, at + sequences.longest) downTo at + 1).firstOrNull { text.substring(at, it) in sequences.all } ?: return false
            if (++count > MOST) return false
            at = end
        }
        return count > 0
    }

    /** Whether [text] starts as an emoji can: not with a letter (but for ℹ), nor with a digit or a mark no keycap follows. */
    private fun mayStart(text: String): Boolean {
        val at = text.indexOfFirst { !it.isWhitespace() }
        if (at < 0) return false
        val first = text.codePointAt(at)
        if (first < 0x80) return text.getOrNull(at + 1).let { it == '\uFE0F' || it == '\u20E3' }
        return first == 0x2139 || !Character.isLetter(first)
    }
}
