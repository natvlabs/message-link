package com.natvlabs.messagelink.live

/**
 * The one-time sign-in code in a message that came ("Your code is 482913", "G-482913 is your Google verification code"), for Copy code. The PC's OneTimeCode,
 * held to the same table of cases (tests/MessageLink.ContractTests/Fixtures/one-time-code-cases.json, OneTimeCodeTest): a number is a code only beside a word
 * that says so, and one that reads as a phone number, an amount, a time, a date, a year or part of a link is passed over. Two different numbers equally close
 * to such a word give nothing rather than a guess. What it finds is never logged or saved.
 */
internal object OneTimeCode {
    // Matched without regard to case, as whole words.
    private val words =
        listOf("security code", "verification", "authentication", "passcode", "one-time", "one time", "sign-in", "sign in", "log in", "login", "verify", "code")
    // Matched as written: in lower case "pin" is as often a map pin as a number to type.
    private val acronyms = listOf("OTP", "PIN", "Pin", "2FA")
    // What may join groups of digits into one number: "123-456", "12:30", "1,234", "2026/09/24", "555 123 4567".
    private const val JOINERS = " -.,:/"

    /** Where something stands in the text: from [start] up to [end]. */
    private class Span(val start: Int, val end: Int)
    private class Candidate(val at: Span, val digits: String, /** Google's own "G-482913", a code whatever stands around it. */ val google: Boolean)

    fun find(text: String): String? {
        if (text.none(::digit)) return null
        val keywords = keywords(text)
        val runs = Runs(text)
        val candidates = mutableListOf<Candidate>()
        var i = 0
        while (i < text.length) {
            if (!digit(text[i])) { i++; continue }
            val groups = mutableListOf(Span(i, digitsEnd(text, i)))
            i = groups.last().end
            while (i + 1 < text.length && text[i] in JOINERS && digit(text[i + 1])) {
                groups += Span(i + 1, digitsEnd(text, i + 1))
                i = groups.last().end
            }
            candidate(text, groups, keywords, runs)?.let(candidates::add)
        }
        val ranked = candidates.mapNotNull { found -> (if (found.google) 0 else distance(found.at, keywords))?.let { found.digits to it } }
        val nearest = ranked.minOfOrNull { it.second } ?: return null
        return ranked.filter { it.second == nearest }.map { it.first }.distinct().singleOrNull()
    }

    private fun digit(value: Char) = value in '0'..'9'

    private fun digitsEnd(text: String, from: Int): Int {
        var end = from
        while (end < text.length && digit(text[end])) end++
        return end
    }

    private fun candidate(text: String, groups: List<Span>, keywords: List<Span>, runs: Runs): Candidate? {
        val at = Span(groups.first().start, groups.last().end)
        val digits = when {
            // Nine digits or more reads as a phone or account number.
            groups.size == 1 -> text.substring(at.start, at.end).takeIf { it.length in 4..8 }
            // Six digits written in two halves, as many services send them. Any other joined number is a phone number, a time, a date, an amount or a version.
            groups.size == 2 && text[groups[0].end].let { it == '-' || it == ' ' } && groups.all { it.end - it.start == 3 } ->
                groups.joinToString("") { text.substring(it.start, it.end) }
            else -> null
        } ?: return null
        val before = text.getOrElse(at.start - 1) { ' ' }
        if (text.getOrElse(at.end) { ' ' }.isLetterOrDigit()) return null
        val google = before == '-' && text.getOrNull(at.start - 2) == 'G' && text.getOrNull(at.start - 3)?.isLetterOrDigit() != true
        if (!google) {
            if (before.isLetterOrDigit() || before == '+' || before == '_') return null
            // "ID-4821" or "A-4821": a reference, not a code.
            if (before == '-' && text.getOrNull(at.start - 2)?.isLetterOrDigit() == true) return null
        }
        // Past one space: "$ 1234", "1234 %".
        val previous = if (before == ' ') text.getOrElse(at.start - 2) { ' ' } else before
        val following = at.end + if (text.getOrNull(at.end) == ' ') 1 else 0
        val next = text.getOrElse(following) { ' ' }
        if (currency(previous) || currency(next) || next == '%') return null
        if (meridiem(text, following) || runs.link(at)) return null
        if (groups.size == 1 && !directlyAfter(text, at.start, keywords)) {
            if (digits.length == 4 && year(digits)) return null
            if (digits.length == 8 && (year(digits.take(4)) && monthDay(digits.substring(4, 6), digits.substring(6)) ||
                    year(digits.drop(4)) && (monthDay(digits.take(2), digits.substring(2, 4)) || monthDay(digits.substring(2, 4), digits.take(2))))) return null
        }
        return Candidate(at, digits, google)
    }

    private fun currency(value: Char) = value.category == CharCategory.CURRENCY_SYMBOL

    // "1230 pm", "0930 a.m.", from where the letters would start.
    private fun meridiem(text: String, from: Int): Boolean {
        if (text.getOrNull(from)?.lowercaseChar().let { it != 'a' && it != 'p' }) return false
        return text.startsWith("m", from + 1, ignoreCase = true) && text.getOrNull(from + 2)?.isLetter() != true || text.startsWith(".m", from + 1, ignoreCase = true)
    }

    /** The runs of characters with no space between, which for a link is the link. Asked from the start of the text on, each is read once, however many numbers it holds. */
    private class Runs(private val text: String) {
        private var end = 0
        private var link = false

        /** Whether the number [at] stands in a link: one in two halves has a run on each side of its space. */
        fun link(at: Span) = linkAt(at.start) || linkAt(at.end - 1)

        private fun linkAt(position: Int): Boolean {
            if (position < end) return link
            var from = position
            while (from > 0 && !text[from - 1].isWhitespace()) from--
            end = position
            while (end < text.length && !text[end].isWhitespace()) end++
            val run = text.substring(from, end)
            link = run.contains("://") || run.contains("www.", ignoreCase = true) || run.any { it in "/=?&@" }
            return link
        }
    }

    private fun year(digits: String) = digits.toInt() in 1900..2099
    private fun monthDay(month: String, day: String) = month.toInt() in 1..12 && day.toInt() in 1..31

    // "PIN: 2019" is a code, where "Your 2019 login history" is a year: only punctuation and spaces between the word and the number.
    private fun directlyAfter(text: String, start: Int, keywords: List<Span>) =
        keywords.any { it.end <= start && (it.end until start).all { i -> text[i] in " \t:-#" } }

    /** How far the nearest keyword is from [at]; null with none. */
    private fun distance(at: Span, keywords: List<Span>): Int? =
        keywords.minOfOrNull { if (it.end <= at.start) at.start - it.end else if (at.end <= it.start) it.start - at.end else 0 }

    private fun keywords(text: String): List<Span> = buildList {
        fun search(word: String, ignoreCase: Boolean) {
            var at = text.indexOf(word, ignoreCase = ignoreCase)
            while (at >= 0) {
                val end = at + word.length
                if (text.getOrNull(at - 1)?.isLetterOrDigit() != true && text.getOrNull(end)?.isLetterOrDigit() != true) add(Span(at, end))
                at = text.indexOf(word, at + 1, ignoreCase)
            }
        }
        for (word in words) search(word, ignoreCase = true)
        for (acronym in acronyms) search(acronym, ignoreCase = false)
    }
}
