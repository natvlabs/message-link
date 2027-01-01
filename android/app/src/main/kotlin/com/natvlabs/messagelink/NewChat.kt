package com.natvlabs.messagelink

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json

/**
 * New chat while it is open, and the text link that may open it: one waits until its conversation opens ([PendingShares.openLink]) or a New chat with its
 * number typed does instead. The link's words stay with that New chat, for the conversation picked there ([PendingShares.openPicked]). [turn] is
 * [SharePort.serverTurn] now.
 */
class NewChat(private val turn: () -> Int) {
    /** A number another app asked to text (the dialer's Message, an sms: link), with any words it filled in. */
    class Link internal constructor(val number: String, internal val words: String)

    /** One New chat, whose sheet is kept by [id]: what was typed in it must not come to stand over another link's words. [typed] and [words] are its link's. */
    @Serializable
    class Form internal constructor(val id: Int, val typed: String = "", internal val words: String = "")

    /** The link that waits; null when none does. */
    var link by mutableStateOf<Link?>(null)
        private set
    private var byLink by mutableStateOf<Form?>(null)
    private var byHand by mutableStateOf<Form?>(null)

    /** The one on screen: a link's over one opened by hand, which can hold a group or a first message not finished, and shows again after it. */
    val form: Form? get() = byLink ?: byHand
    private var opened = 0

    /** The person asks for it. */
    fun open() { if (form == null) byHand = Form(++opened) }

    /** A link came. The New chat of the one before it gives way now, not once this one has been looked up: a pick still under way there is for nobody. */
    fun arrived(number: String, words: String) {
        if (number.isBlank()) return
        byLink = null
        link = Link(number, words)
    }

    /** [link] has been looked up, and waits no more. False when another came meanwhile, or the server it was looked up on is gone: what was found is no use. */
    internal fun take(link: Link): Boolean {
        if (link !== this.link) return false
        this.link = null
        return true
    }

    /** [link] could not open its conversation. */
    internal fun openFor(link: Link) { byLink = Form(++opened, link.number, link.words) }

    /** [form] was answered or dismissed. False when it is not the one on screen any more, whose words are not for what was picked in this one. */
    fun close(form: Form): Boolean {
        if (form !== this.form) return false
        if (form === byLink) byLink = null else byHand = null
        return true
    }

    /** Whether [form] is on screen or to show again. */
    fun holds(form: Form) = form === byLink || form === byHand

    /** There is no inbox to start a chat in. */
    fun clear() { byLink = null; byHand = null }

    /** A link's number is as good on the next server, where it is looked up afresh; its words were not for it. */
    internal fun serverChanged() {
        clear()
        link = link?.let { Link(it.number, words = "") }
    }

    @Serializable
    private class Kept(val turn: Int, val opened: Int, val byLink: Form?, val byHand: Form?)

    /** What is open, for Android to keep while the app is closed. Words that would take it past [KeptShares.MOST] are left out whole, as such a share is. */
    fun kept(): String {
        fun written(link: Form?) = Json.encodeToString(Kept(turn(), opened, link, byHand))
        return written(byLink).takeIf { it.length <= KeptShares.MOST } ?: written(byLink?.let { Form(it.id, it.typed) })
    }

    private var restored = false

    /** Brings back what [kept] gave Android, on the first call only: a change of theme makes the activity again while all of it is still here. */
    fun restore(saved: String?) {
        if (restored) return
        restored = true
        val kept = saved?.let { runCatching { Json.decodeFromString<Kept>(it) }.getOrNull() } ?: return
        // Past every id the screens may have kept a sheet by, also when none of them opens again.
        opened = kept.opened
        if (kept.turn != turn()) return
        byLink = kept.byLink
        byHand = kept.byHand
    }
}
