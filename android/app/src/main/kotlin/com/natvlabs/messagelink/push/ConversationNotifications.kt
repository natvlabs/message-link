package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.live.serviceOf
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.PushMessage
import java.time.Instant

/**
 * Showing a conversation's notifications and taking them away, decided in one place. Every read path ends in [read],
 * [rowsSeen] or [marksSeen]: the phone's own read, opening the conversation, the server's read push, the shade's and the
 * car's Mark as read, a push's catch-up, and a private read on another device. A read anywhere takes away the
 * notifications of every member of its merge: the car, the shade and other devices name only one member, and clearing
 * only that one would leave a merged conversation read there with its other members' notifications up. A private read
 * is the exception, as it marks each member it read ([marksSeen]). Mark as unread never keeps or brings one back; it only bolds the row.
 */
internal class ConversationNotifications(private val shade: Shade, private val merges: Merges, private val onScreen: (String) -> Boolean = { false }) {
    enum class Posted { Shown, OnScreen, Off }

    /** [push]'s message added to its conversation's notification, unless the conversation is open on screen or its category is turned off. */
    fun posted(push: PushMessage): Posted {
        // Open on screen in front: the message shows there and is read, so nothing goes in the shade.
        if (onScreen(push.chatId)) return Posted.OnScreen
        val kind = Kind.of(push)
        if (!shade.allows(kind)) return Posted.Off
        val show = shade.ready(push, kind)
        synchronized(inTurn) { show() }
        return Posted.Shown
    }

    /** [chatId] (a member or a merge) was read, or is gone: every member's notifications go, its messages', calls', voicemail's, reminder and held scheduled message. */
    fun read(chatId: String) {
        for (id in merges.of(chatId)) for (tag in ALL_TAGS) shade.cancel(NotificationIdentity.tag(tag, id))
    }

    /**
     * A conversation was read on another device, or is gone, as the "read" [push] Google took at [sentAt] says. It names the newest message this phone had
     * been told of. Android can hold that push for minutes, so what came after the read stays: a newer message, call or voicemail, and a reaction shown
     * since. A reminder and a held scheduled message stay too, as they belong to a conversation read or not. One naming no message is of a conversation
     * gone or filed as spam, or from an older server: everything of it goes.
     */
    fun readElsewhere(push: PushMessage, sentAt: Instant) {
        val through = push.at ?: return read(push.chatId)
        val readAt = sentAt.toEpochMilli() - (push.heldMs ?: 0)
        val members = merges.of(push.chatId)
        val showing = shade.showing()
        clear(showing, members.associateWith { through.toEpochMilli() })
        clear(showing, members.associateWith { readAt }, listOf(REACTION_TAG))
    }

    /**
     * What became of the phone's own reply to [chatId], in place of Sending… beside the message it answers. That notification can be gone by then (swiped
     * away, read elsewhere, the phone restarted): a reply that did not plainly go is then said in a notice of its own, as the person believes it went.
     */
    fun replied(chatId: String, words: String, went: Boolean) {
        val noted = synchronized(inTurn) { shade.note(chatId, words, replacing = NotificationReplies.SENDING, unsettled = !went) }
        if (!noted && !went) shade.tell(chatId, words)
    }

    /**
     * Takes away the message, missed-call and voicemail notifications of conversations the server's [rows] now say have
     * nothing unread: read at a PC while a push's catch-up was still connected. The server's own "read" push goes at normal
     * priority, which Android can hold for 3 to 5 minutes while the person reads at the PC. A notification is believed read
     * only once a read row's time reaches the newest message it shows: a row from just before a message arrived never takes
     * it away. A read row reads its merge's other members as far as its own time only where their own
     * row, here or else as the phone [kept] it, has nothing unread either: one member's row is read again by every message sent from it, and says nothing of
     * whether the others were read. Never a reminder or a held scheduled message, which belong to a conversation read or not. Returns how many conversations
     * lost one.
     */
    fun rowsSeen(rows: List<ChatSummary>, kept: Map<String, ChatSummary> = emptyMap()): Int {
        val read = rows.filter { saysRead(it) && it.lastActivity != null }
        if (read.isEmpty()) return 0
        val showing = shade.showing()
        if (showing.isEmpty()) return 0
        val known = kept + rows.associateBy { it.id }
        val through = HashMap<String, Long>()
        for (row in read) for (id in merges.of(row.id))
            if (id == row.id || known[id]?.let(::saysRead) == true) through.merge(id, row.lastActivity!!.toEpochMilli(), ::maxOf)
        return clear(showing, through)
    }

    /**
     * Whether [row] says its conversation was read. Messenger counts nothing unread until Facebook has said how far reading went, as in a new chat: with no
     * read time, and somebody else's message the last, its zero says nothing. What was taken back or edited there, the server's own "read" push takes away
     * (PushNotifier.UnsaidAsync).
     */
    private fun saysRead(row: ChatSummary) =
        row.unreadCount == 0 && !(serviceOf(row.id) == Service.Messenger && row.readUpTo == null && row.preview?.isOutgoing == false)

    /**
     * Takes away the message, missed-call and voicemail notifications of conversations read privately, here or on another device: [marks] are the shared
     * read-here marks, each the moment its conversation was read through. Their service still counts them unread, so no row or read push says so. Each
     * conversation goes by its own mark alone, as a private read marks every member it read. It changes only the shade: a row put down as read here would
     * drop the mark for every device (ReadState.settle). Returns how many conversations lost one.
     */
    fun marksSeen(marks: Map<String, Instant>): Int {
        if (marks.isEmpty()) return 0
        val showing = shade.showing()
        return if (showing.isEmpty()) 0 else clear(showing, marks.mapValues { it.value.toEpochMilli() })
    }

    // The notifications of [showing] whose newest message their conversation was read [through], by conversation; a newer message keeps its own. The phone's
    // own reply is no such message, though always newer than what it answers. One that did not plainly go keeps its notification whatever was read: only
    // this phone knows of it. What is to go is looked at again as it goes: a message or outcome added meanwhile is under the same tag, and would go unseen
    // with it.
    private fun clear(showing: Map<String, List<Shade.Line>>, through: Map<String, Long>, kinds: List<String?> = Kind.entries.map { it.tag }): Int {
        fun reaches(mark: Long, lines: List<Shade.Line>?) =
            lines?.takeIf { all -> all.none { it.unsettled } }?.filter { !it.own }?.maxOfOrNull { it.at }?.let { mark >= it } == true
        val read = through.mapNotNull { (id, mark) ->
            kinds.map { NotificationIdentity.tag(it, id) }.filter { reaches(mark, showing[it]) }.takeIf { it.isNotEmpty() }?.let { mark to it }
        }
        if (read.isEmpty()) return 0
        return synchronized(inTurn) {
            val now = shade.showing()
            read.count { (mark, tags) -> tags.filter { reaches(mark, now[it]) }.onEach(shade::cancel).isNotEmpty() }
        }
    }

    companion object {
        // Held while a message or a reply's outcome is added to the shade, and while what was read is checked and taken away: across the app, as each push,
        // catch-up and inbox makes a ConversationNotifications of its own.
        private val inTurn = Any()
        const val REMINDER_TAG = "reminder"
        const val SCHEDULED_TAG = "scheduled"
        const val REACTION_TAG = "reaction"
        const val REPLY_TAG = "reply"
        private val ALL_TAGS = Kind.entries.map { it.tag } + REMINDER_TAG + SCHEDULED_TAG + REACTION_TAG + REPLY_TAG
    }
}

/**
 * Android's notification shade, behind a port so the decisions above are tested over a fake. Notifications are told apart by tag ([NotificationIdentity]).
 */
internal interface Shade {
    /** One line of a notification and its time; [own] for the phone's own, a reply or what became of it, [unsettled] where that did not plainly go. */
    data class Line(val at: Long, val own: Boolean = false, val unsettled: Boolean = false)

    /** The notifications showing, by tag, each with its messages' lines, or for a reaction the one of when it was shown; none for any other. */
    fun showing(): Map<String, List<Line>>
    fun cancel(tag: String)
    /** Adds the phone's own [words] to [chatId]'s message notification, in place of its line [replacing]; false when none is showing. [unsettled]: Line's. */
    fun note(chatId: String, words: String, replacing: String, unsettled: Boolean): Boolean
    /** Says [words] about [chatId] in a notice of their own. */
    fun tell(chatId: String, words: String)
    /** Whether Android lets the app show [kind]: its notifications allowed, and that category not turned off in Android's settings. */
    fun allows(kind: Kind): Boolean
    /** Makes [push]'s notification of [kind] ready, its pictures loaded; what it returns shows it, with what its conversation's then shows. */
    fun ready(push: PushMessage, kind: Kind): () -> Unit
}

/**
 * Which conversations each merge holds, from the shared rows the phone already has: a merge's id or any member's gives the merge and all its members. The
 * merge's own id is among them: a reminder is posted under the id the list shows, which for a merge is its own.
 */
class Merges internal constructor(private val members: Map<String, List<String>>) {
    fun of(id: String): List<String> =
        members.entries.firstOrNull { (merge, ids) -> id == merge || id in ids }?.let { (listOf(it.key) + it.value).distinct() } ?: listOf(id)

    companion object {
        val none = Merges(emptyMap())
        fun of(merges: List<com.natvlabs.messagelink.live.MergedConversation>) = Merges(merges.associate { it.id to it.ids })
    }
}

/**
 * The categories a person can set apart in Android's settings (its notification channels): messages, missed calls and voicemail.
 * A call record has a notification of its own beside its conversation's messages ([tag]), so each keeps its own category's sound.
 */
internal enum class Kind(val channel: String, val title: String, val description: String, val tag: String?, val fallback: String) {
    Message(Notifications.CHANNEL, "Messages", "New messages in your conversations", null, ""),
    Missed("missed-calls", "Missed calls", "Calls you missed", "missed", "Missed call"),
    Voicemail("voicemail", "Voicemail", "New voicemail", "voicemail", "Voicemail");

    /** Whether its notification offers Reply: a call or voicemail is Google Voice's own record of it, which takes no message. */
    val replies: Boolean get() = this == Message

    fun allowed(appAllowed: Boolean, channelEnabled: (String) -> Boolean): Boolean =
        appAllowed && channelEnabled(channel)

    companion object {
        fun of(push: PushMessage) = when (push.callKind) { "missed" -> Missed; "voicemail" -> Voicemail; else -> Message }
    }
}
