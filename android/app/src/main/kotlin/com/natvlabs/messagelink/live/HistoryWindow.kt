package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.HistoryWindowReply
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.time.Instant
import java.util.concurrent.atomic.AtomicInteger

/** A message the conversation the list shows as [listId] is to open at: its [messageId] in the provider conversation [chatId], and when it was said. */
data class OpenAt(val listId: String, val messageId: String, val chatId: String, val at: Instant)

/**
 * A stretch of older history around one message, which the open thread draws in place of its newest messages (the PC's ConversationViewModel.Window and
 * MergedHistoryWindows): however far back the message is, it costs one read of what the server keeps, never a read of the service page by page. The
 * conversation itself goes on as it does otherwise: its thread copy, its list row and what is kept on the phone never hold a window's messages, and an
 * older page joined to a copy past the server's own would be rows no change reaches.
 *
 * It grows from either end as the reader nears it. Once it reaches the conversation's own messages ("live": what the thread would draw without it) it goes
 * on into those with nothing to read, and at the newest of them the thread can go back to drawing itself with no row moving ([atNewest]).
 *
 * A merge's window holds the members whose history answered when it opened. One the server keeps nothing around that moment for (Instagram, Google
 * Voice) is missing from it, as on the PC, until it reaches the conversation's own messages.
 *
 * Called on the live inbox's one thread. [read] asks the server around a moment, null when it did not answer; [calls]: a merge's call records, whole in
 * their previews; [refresh]: a read's promise of fresher copies, handed over once its messages are in ([replace] takes them).
 */
internal class HistoryWindow(
    val listId: String,
    private val read: suspend (member: String, at: Instant, older: Int, newer: Int) -> HistoryWindowReply?,
    private val calls: () -> List<ChatMessage> = { emptyList() },
    private val refresh: (token: String) -> Unit = {},
) {
    /** Told apart from every other window, whichever conversation or connection it was opened for. */
    val serial = serials.incrementAndGet()
    var messages: List<ChatMessage> = emptyList()
        private set
    var moreOlder = false
        private set
    private var moreNewer = false
    private var members = emptyList<String>()
    private val readingOlder = Mutex()
    private val readingNewer = Mutex()

    /** Reads around [target]; false when no window holds it, and the conversation is read back page by page instead. */
    suspend fun open(ids: List<String>, target: OpenAt): Boolean {
        val answers = coroutineScope { ids.map { id -> async { id to read(id, target.at, SIDE, SIDE * 3) } }.awaitAll() }.filter { it.second != null }
        val replies = answers.map { it.second!! }
        val cut = cut(replies, target.at, SIDE, SIDE * 3)
        val id = target.messageId.substringBefore(ALBUM_PART)
        if (cut.messages.none { it.id == id && it.chatId == target.chatId }) return false
        members = answers.map { it.first }
        messages = cut.messages
        moreOlder = cut.moreOlder
        moreNewer = cut.moreNewer
        promised(replies)
        return true
    }

    /** The next page before the window; false when it did not come. One at a time: asked again meanwhile, it waits for the one on its way. */
    suspend fun older(): Boolean = single(readingOlder) {
        if (!moreOlder) return@single true
        val at = messages.first().timestamp
        val replies = readAll(at, PAGE, 0) ?: return@single false
        val cut = cut(replies, at, PAGE, 0)
        moreOlder = cut.moreOlder && cut.messages.isNotEmpty()
        messages = Pages.older(cut.messages, messages, WholeHistory.order)
        promised(replies)
        true
    }

    /** The next page after the window: from [live], the conversation's own messages, once the window has reached them, else from the server. */
    suspend fun newer(live: () -> List<ChatMessage>): Boolean = single(readingNewer) {
        val own = live()
        if (meets(own)) {
            messages = messages + after(own).take(PAGE)
            return@single true
        }
        if (!moreNewer) return@single true
        // Just past it, by the server's own finest step: Google's times are finer than a millisecond, so the next message can be less than one away.
        val at = messages.last().timestamp.plusNanos(TICK_NANOS)
        val replies = readAll(at, 0, PAGE) ?: return@single false
        val cut = cut(replies, at, 0, PAGE)
        moreNewer = cut.moreNewer && cut.messages.isNotEmpty()
        messages = Pages.older(messages, cut.messages, WholeHistory.order)
        promised(replies)
        true
    }

    /** Whether there is more after the window to scroll into. */
    fun moreNewer(live: List<ChatMessage>): Boolean = if (meets(live)) after(live).isNotEmpty() else moreNewer

    /** Whether the window's newest message is the conversation's own newest: the thread can draw itself again. */
    fun atNewest(live: List<ChatMessage>): Boolean = meets(live) && after(live).isEmpty()

    /**
     * What the window draws. Where it runs beside the conversation's own messages it draws theirs: a change reaches them first, and they hold every member,
     * one missing from the window too.
     */
    fun drawn(live: List<ChatMessage>): List<ChatMessage> {
        if (!meets(live)) return messages
        val beside = live.filter { WholeHistory.order.compare(it, messages.last()) <= 0 }
        val own = beside.mapTo(HashSet()) { it.id }
        return (messages.filter { it.id !in own } + beside).sortedWith(WholeHistory.order)
    }

    fun message(chatId: String, id: String): ChatMessage? = messages.firstOrNull { it.id == id && it.chatId == chatId }

    /** A change made here to a message shown (an edit, a deletion): applied to the window's messages of [chatId]. */
    fun edit(chatId: String, change: (List<ChatMessage>) -> List<ChatMessage>) {
        val (own, others) = messages.partition { it.chatId == chatId }
        messages = (others + change(own)).sortedWith(WholeHistory.order)
    }

    /** Newer copies of messages, and ids that went: only what the window already holds changes. */
    fun replace(chatId: String, changed: List<ChatMessage>, removed: List<String> = emptyList()) {
        val fresh = changed.associateBy { it.id }
        val gone = removed.toSet()
        if (messages.none { it.chatId == chatId && (it.id in fresh || it.id in gone) }) return
        edit(chatId) { own -> own.mapNotNull { if (it.id in gone) null else fresh[it.id] ?: it } }
    }

    // One shared message is enough: each side is whole, the window up to its newest and the conversation from its oldest, so there is no gap between them.
    private fun meets(live: List<ChatMessage>): Boolean {
        val oldest = live.firstOrNull() ?: return false
        if (messages.isEmpty() || WholeHistory.order.compare(messages.last(), oldest) < 0) return false
        val own = live.mapTo(HashSet()) { it.id }
        return messages.any { it.id in own }
    }

    private fun after(live: List<ChatMessage>): List<ChatMessage> {
        val newest = messages.last()
        return live.filter { WholeHistory.order.compare(it, newest) > 0 }
    }

    // Every member's page, or null when one did not come: joined without it, its messages from then would be missing with nothing to say so.
    private suspend fun readAll(at: Instant, older: Int, newer: Int): List<HistoryWindowReply>? =
        coroutineScope { members.map { async { read(it, at, older, newer) } }.awaitAll() }.let { all -> all.filterNotNull().takeIf { it.size == all.size } }

    private fun promised(replies: List<HistoryWindowReply>) = replies.mapNotNull { it.refresh }.forEach(refresh)

    private class Cut(val messages: List<ChatMessage>, val moreOlder: Boolean, val moreNewer: Boolean)

    // The members' answers and the call records in one order, cut to what was asked for (MergedHistoryWindows.Cut): each member gave as many, so that many
    // of all of them together have none missing between. A moment is never split at either end, as a page is asked for by its time alone.
    private fun cut(replies: List<HistoryWindowReply>, at: Instant, older: Int, newer: Int): Cut {
        val all = (replies.flatMap { it.messages } + calls()).distinctBy { it.chatId to it.id }.sortedWith(WholeHistory.order)
        val split = all.indexOfFirst { it.timestamp >= at }.let { if (it < 0) all.size else it }
        var start = (split - older).coerceAtLeast(0)
        while (start in 1 until split && all[start - 1].timestamp == all[start].timestamp) start--
        var end = (split + newer).coerceAtMost(all.size)
        while (end > split && end < all.size && all[end].timestamp == all[end - 1].timestamp) end++
        return Cut(all.subList(start, end).toList(), start > 0 || replies.any { it.moreOlder }, end < all.size || replies.any { it.moreNewer })
    }

    private suspend fun single(reading: Mutex, page: suspend () -> Boolean): Boolean {
        if (!reading.tryLock()) return reading.withLock { true }
        return try { page() } finally { reading.unlock() }
    }

    private companion object {
        val serials = AtomicInteger()
        /** Messages read before the one opened at; three times as many after it, where the reader goes next. */
        const val SIDE = 60
        const val PAGE = 60
        const val TICK_NANOS = 100L
    }
}
