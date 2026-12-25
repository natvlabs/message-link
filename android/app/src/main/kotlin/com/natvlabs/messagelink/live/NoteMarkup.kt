package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.LinkWords

/**
 * What a note Google writes into a conversation says, which it sends with a little HTML: "Link previews are off.<br />Learn more or turn on in
 * <u>Settings</u>." The server passes on the words; a row it saved before that still holds the markup. The PC's NoteMarkup, held to the same table of cases
 * (tests/MessageLink.ContractTests/Fixtures/note-words-cases.json, NoteLinesTest).
 */
internal object NoteMarkup {
    // What may follow a tag's name: name=value, or one of the few that stand alone. No tag has more than a handful.
    private const val ATTRIBUTE =
        """(?:[a-z][a-z0-9:_-]*[ \t\r\n]*=[ \t\r\n]*(?:"[^"]*"|'[^']*'|[^ \t\r\n"'<>=]+)|async|compact|defer|hidden|nowrap|reversed)"""
    // Only HTML's own styling is markup. Anything else in angle brackets is a name someone gave a group, which a note repeats ("<3 Family", "<Family>",
    // "<b sides>").
    private val tag = Regex("<(/?)(a|b|big|br|div|em|font|i|li|ol|p|script|small|span|strong|style|sub|sup|u|ul)(?:[ \\t\\r\\n]+$ATTRIBUTE){0,20}[ \\t\\r\\n]*/?>", RegexOption.IGNORE_CASE)
    private val entity = Regex("&(?:#([0-9]+)|#x([0-9a-f]+)|([a-z][a-z0-9]*));", RegexOption.IGNORE_CASE)
    private val named = mapOf(
        "amp" to "&", "lt" to "<", "gt" to ">", "quot" to "\"", "apos" to "'", "nbsp" to "\u00A0",
        "lsquo" to "\u2018", "rsquo" to "\u2019", "ldquo" to "\u201C", "rdquo" to "\u201D", "ndash" to "\u2013", "mdash" to "\u2014", "hellip" to "\u2026",
    )

    /** Its words: a new line for a break or a paragraph, and no tag, link or character nobody types. */
    fun words(markup: String): String {
        val words = StringBuilder()
        val tags = tag.findAll(markup).toList()
        var from = 0
        var i = 0
        while (i < tags.size) {
            words.append(read(markup.substring(from, tags[i].range.first)))
            val name = nameOf(tags[i])
            // What a script or a style holds is nothing the note says.
            if ((name == "script" || name == "style") && !ends(tags[i]))
                (i + 1 until tags.size).firstOrNull { ends(tags[it]) && nameOf(tags[it]) == name }?.let { i = it }
            if (name == "br" || (name == "p" || name == "div" || name == "li") && words.isNotEmpty() && words.last() != '\n') words.append('\n')
            from = tags[i++].range.last + 1
        }
        words.append(read(markup.substring(from)))
        return LinkWords.spoken(words.toString()).trimEnd('\n')
    }

    private fun ends(tag: MatchResult) = tag.groupValues[1].isNotEmpty()
    private fun nameOf(tag: MatchResult) = tag.groupValues[2].lowercase()

    private fun read(text: String) = entity.replace(text) { found ->
        val (number, hexadecimal, name) = found.destructured
        val code = if (number.isNotEmpty()) number.toIntOrNull() else hexadecimal.toIntOrNull(16)
        when {
            name.isNotEmpty() -> named[name]
            code != null && Character.isValidCodePoint(code) && code !in 0xD800..0xDFFF -> String(Character.toChars(code))
            else -> null
        } ?: found.value
    }
}
