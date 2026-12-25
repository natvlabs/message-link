package com.natvlabs.messagelink.model

import java.net.URI

/** The big share sources, drawn with their own mark on a link card's last line; anything else gets a plain link mark. */
enum class LinkSite { Facebook, Instagram, YouTube, TikTok, X, Reddit, Other }

data class TextLink(val start: Int, val end: Int, val target: String)

/**
 * What a link card reads from its address alone: who it leads to, whether it is a clip, and how its words go. Nothing here reaches the network; the server
 * sends the title, the description and the picture, and says when a share plays (MessageAttachment.Play).
 */
object SharedLinks {
    private const val HOST = """(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}"""
    private const val ENDS = """[^\s<>"']"""

    // The Windows app's rule (MessageText.Urls), group 1 being a mail address. A bare domain needs a path or "www." so dotted prose and file names stay
    // plain text: Android's WEB_URL takes any letters after a dot as a domain, and would underline "Invoice_12345.pdf".
    private val Addresses = Regex(
        """https?://$ENDS+|(?<![^\s(\[{:;,!?])(?:([a-z0-9][a-z0-9._%+-]{0,63}@$HOST)|www\.$HOST(?:/$ENDS*)?|$HOST/$ENDS*)""",
        RegexOption.IGNORE_CASE,
    )
    private val OtherSchemes = setOf("javascript", "data", "mailto", "file", "ftp", "tel")

    /** The links written in a message's words, in order: [start] until [end] of the words is the link, and [target] where a tap on it goes. */
    fun inText(text: String): List<TextLink> = Addresses.findAll(text).mapNotNull { match ->
        val at = match.range.first
        val mail = match.groups[1]
        if (mail != null) {
            // Followed by a path it is not an address anyone writes to.
            return@mapNotNull if (text.getOrNull(match.range.last + 1) == '/') null else TextLink(at, match.range.last + 1, "mailto:" + mail.value)
        }
        val explicit = match.value.startsWith("http://", ignoreCase = true) || match.value.startsWith("https://", ignoreCase = true)
        // A suffix inside another kind of address is not a web link of its own.
        if (!explicit && text.getOrNull(at - 1) == ':' && text.substring(0, at - 1).takeLastWhile(Char::isLetter).lowercase() in OtherSchemes) return@mapNotNull null
        val address = text.substring(at, WrittenAddress(text, at).end(match.range.last + 1))
        val target = if (explicit) address else "https://$address"
        if (LinkWords.siteOf(target) != null) TextLink(at, at + address.length, target) else null
    }.toList()

    /**
     * An address written in [text] from [from] on, and where it ends: the punctuation after one, and the brackets closed after it that it never opened, belong to
     * the sentence around it, in whichever order they come. Asked again further on, it counts only the brackets since, so a line of many pieces is read in one pass.
     */
    class WrittenAddress(private val text: String, private val from: Int) {
        private var read = from
        private var round = 0
        private var square = 0

        /** Where the address ends if nothing after [to] is part of it; [to] never goes back. */
        fun end(to: Int): Int {
            while (read < to) when (text[read++]) { ')' -> round++; '(' -> round--; ']' -> square++; '[' -> square-- }
            var end = to
            var rounds = round
            var squares = square
            while (end > from) {
                when (text[end - 1]) {
                    '.', ',', ';', ':', '!', '?' -> Unit
                    ')' -> if (rounds-- <= 0) return end
                    ']' -> if (squares-- <= 0) return end
                    else -> return end
                }
                end--
            }
            return end
        }
    }

    /** The address's host without "www." or "m.", as a card's last line names it; the address itself when it has none. */
    fun hostOf(link: String): String = runCatching { URI(link.trim()).host }.getOrNull()?.lowercase()?.removePrefix("www.")?.removePrefix("m.") ?: link

    fun siteOf(link: String): LinkSite {
        val host = hostOf(link)
        fun on(vararg domains: String) = domains.any { host == it || host.endsWith(".$it") }
        return when {
            on("facebook.com", "fb.watch", "fb.com", "fb.me") -> LinkSite.Facebook
            on("instagram.com", "instagr.am") -> LinkSite.Instagram
            on("youtube.com", "youtu.be") -> LinkSite.YouTube
            on("tiktok.com") -> LinkSite.TikTok
            on("x.com", "twitter.com") -> LinkSite.X
            on("reddit.com", "redd.it") -> LinkSite.Reddit
            else -> LinkSite.Other
        }
    }

    private fun pathOf(link: String) = runCatching { URI(link.trim()).path }.getOrNull()?.lowercase().orEmpty()

    /**
     * A clip by its address, for a card the server sent no word on: a reel, a short, a watch page. Google's own previews carry no Open Graph type through the
     * helper, so the address is all there is to go by there; a share from Messenger or Instagram says so itself.
     */
    fun plays(link: String): Boolean {
        val path = pathOf(link)
        return when (siteOf(link)) {
            LinkSite.Facebook -> hostOf(link) == "fb.watch" || listOf("/share/r/", "/share/v/", "/reel/", "/reels/", "/watch", "/videos/").any { path.startsWith(it) || path.contains(it) }
            LinkSite.Instagram -> listOf("/reel/", "/reels/", "/tv/").any { path.startsWith(it) || path.contains(it) }
            LinkSite.YouTube -> hostOf(link) == "youtu.be" || path.startsWith("/watch") || path.startsWith("/shorts/") || path.startsWith("/live/")
            LinkSite.TikTok -> hostOf(link).startsWith("vm.") || hostOf(link).startsWith("vt.") || path.contains("/video/") || path.startsWith("/t/")
            else -> hostOf(link) == "vimeo.com" && path.trim('/').all { it.isDigit() } && path.length > 1
        }
    }

    /** A clip made to be held upright (a reel, a short, a TikTok): its card is taller than wide when the server gave no size for its picture. */
    fun upright(link: String): Boolean {
        val path = pathOf(link)
        return when (siteOf(link)) {
            LinkSite.Facebook -> path.startsWith("/share/r/") || path.contains("/reel")
            LinkSite.Instagram -> path.contains("/reel")
            LinkSite.YouTube -> path.startsWith("/shorts/")
            LinkSite.TikTok -> true
            else -> false
        }
    }

    /**
     * True when the words sent are the address and nothing else (the usual share): the card stands for them, as Google Messages draws a bare link, rather than
     * the address drawn again in a bubble over its own card. Scheme, "www." and a closing slash are not words.
     */
    fun onlyTheLink(text: String, link: String): Boolean {
        fun bare(value: String) = value.trim().lowercase().removePrefix("https://").removePrefix("http://").removePrefix("www.").trimEnd('/')
        return text.isBlank() || bare(text) == bare(link)
    }

    /**
     * The description when it says something the title does not: sites repeat their title as their description (Facebook's reels put the post's words in both,
     * one cut shorter), which would draw the same words twice. Null otherwise.
     */
    fun description(title: String, description: String?, site: String? = null): String? {
        val words = description?.trim()?.takeIf { it.isNotEmpty() } ?: return null
        fun plain(value: String) = value.lowercase().filter { it.isLetterOrDigit() }
        val t = plain(title)
        val d = plain(words)
        // Nor when it only names the site, which the card's last line names already.
        if (d.isEmpty() || t.contains(d) || site != null && d == plain(site)) return null
        // A description that is the title with a little more at its end adds almost nothing over two clipped lines of title.
        if (t.length >= 24 && d.startsWith(t.take(t.length * 3 / 4))) return null
        return words
    }
}
