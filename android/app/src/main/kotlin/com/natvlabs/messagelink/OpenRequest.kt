package com.natvlabs.messagelink

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import com.natvlabs.messagelink.live.LiveInbox
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull

/** A conversation asked for by its service's id ([chatId]) from somewhere other than its row, until the list has it open. */
class OpenRequest(
    val chatId: String,
    private val via: Via,
    private val askedAt: Long,
    /** Whether the list had rows when it was asked for: a cold start has none. */
    private val listed: Boolean,
    /** What another app sent for its composer, which goes with the request until it opens. */
    val sent: InboxStore.Shared? = null,
) {
    /**
     * Where it was asked for, by its [word] in the diary. [byAnotherApp]: a share or an sms: link, which any app or web page can send. The conversation
     * opens, but stays unread until the person touches or types in it.
     */
    enum class Via(val word: String, val byAnotherApp: Boolean) {
        Notification("notification", false),
        Search("search", false),
        Share("share", true),
        Texting("texting", true),
        /** Just made for a share (InboxStore.makeGroupFor), from a form in the app. */
        Group("group", false),
    }

    /** From outside the app: it opens where the app opens, without sliding in over the list, and Android's splash waits for it. */
    val fromOutside get() = via != Via.Search && via != Via.Group

    /**
     * It is about to open, or is open, as [id], the row the list shows it in now: the inbox is told who [asked] (LiveInbox.asked), and what was sent is given
     * to that row's composer ([hand]). Only now: on a cold start there was no inbox when the request came, and a merge since would have changed the row.
     */
    fun opening(id: String, asked: (String, Boolean) -> Unit, hand: (String, InboxStore.Shared) -> Unit) { asked(id, via.byAnotherApp); sent?.let { hand(id, it) } }

    /** The diary's line once it is open, [animated] whether it slid in. */
    fun line(now: Long, animated: Boolean) =
        "open request waited_ms=${now - askedAt} listed=${if (listed) "yes" else "no"} animated=${if (animated) "yes" else "no"} via=${via.word}"
}

/** The conversation asked for and not open yet: one at a time, the last asked for. [hand] gives what another app sent to a conversation's composer. */
class OpenRequests(private val listId: (String) -> String?, private val hand: (String, InboxStore.Shared) -> Unit) {
    var current by mutableStateOf<OpenRequest?>(null)
        private set

    fun ask(request: OpenRequest) {
        // One asked for before it could open gives way, but what was sent with it still waits where it was going.
        current?.let { last -> last.sent?.let { hand(listId(last.chatId) ?: last.chatId, it) } }
        current = request
    }

    /** The one asked for with the row the list shows it in, once it has one. Read as one, so that no other request is ever opened under this one's row. */
    val listed: Pair<OpenRequest, String>? get() = current?.let { request -> listId(request.chatId)?.let { request to it } }

    /** [request] is about to open as [id] ([OpenRequest.opening]), which is all it was asked for; false when another has taken its place, and nothing is to open. */
    fun open(request: OpenRequest, id: String, asked: (String, Boolean) -> Unit): Boolean {
        if (current !== request) return false
        current = null
        request.opening(id, asked, hand)
        return true
    }
}

/** What other apps send, read as it comes and handed on in the order it came: one with nothing to read waits for a large photo sent before it. */
class SharesInTurn(private val scope: CoroutineScope) {
    private var last: Job? = null

    /** Null from [read]: nothing came after all. */
    fun add(read: suspend () -> InboxStore.Shared?, hand: suspend (InboxStore.Shared) -> Unit) {
        val before = last
        last = scope.launch {
            val shared = read()
            before?.join()
            shared?.let { hand(it) }
        }
    }
}

/**
 * Shares that came with no conversation, asked about one at a time in the order they came. One the person was asked about and left without an answer gives
 * way to the next that comes; one they were never shown waits its turn.
 */
class UnplacedShares {
    private val waiting = mutableStateListOf<InboxStore.Shared>()
    private var seen: InboxStore.Shared? = null

    /** The one to ask about; null when there is none. */
    val current: InboxStore.Shared? get() = waiting.firstOrNull()

    fun add(shared: InboxStore.Shared) {
        if (!busy) {
            // With what came of a group for it, which would keep its files in memory.
            if (seen != null) { waiting.remove(seen); making = null }
            seen = null
        }
        waiting += shared
    }

    /** The person has been shown the question about [shared]. */
    fun asked(shared: InboxStore.Shared) { if (shared === current) seen = shared }

    /** One try at a group for [shared]: what it came to, null while it is being made. A group that was made is never kept here: [shared] has gone to it. */
    class Making(val shared: InboxStore.Shared) {
        var outcome by mutableStateOf<LiveInbox.Started?>(null)
            internal set
    }

    private var making by mutableStateOf<Making?>(null)
    private val busy get() = making.let { it != null && it.outcome == null }

    /** The last try at a group for [shared]; null when there was none. */
    fun making(shared: InboxStore.Shared): Making? = making?.takeIf { it.shared === shared }

    /**
     * [shared] is answered with a group that [make] makes in [scope], which outlives the form that asked. Until it is made nothing else answers [shared] or
     * takes its place, from this call on; then [shared] goes to it once ([place]). One that was not made, or may have been, leaves [shared] asked about.
     * False, with nothing made, when [shared] is not the one asked about or its group is being made already.
     */
    fun make(shared: InboxStore.Shared, scope: CoroutineScope, make: suspend () -> LiveInbox.Started, place: (String) -> Unit): Boolean {
        if (shared !== current || busy) return false
        val now = Making(shared)
        making = now
        scope.launch {
            val outcome = try {
                make()
            } catch (e: CancellationException) {
                // The inbox it was asked of is gone, and nobody will hear what it came to.
                making = null
                throw e
            }
            if (outcome is LiveInbox.Started.Opened) {
                making = null
                if (settle(shared)) place(outcome.id)
            } else now.outcome = outcome
        }
        return true
    }

    /**
     * [shared] was answered or turned down. False when it is not the one asked about any more, whose answer is not taken for another, and while its group is
     * being made.
     */
    fun settle(shared: InboxStore.Shared): Boolean {
        if (shared !== current || busy) return false
        making = null
        seen = null
        waiting.removeAt(0)
        return true
    }
}

/** What other apps sent, waiting for the composer of the conversation it was sent to: all of it, in the order it came. [listId] as in [OpenRequests]. */
class WaitingShares(private val listId: (String) -> String?) {
    private val waiting = ArrayList<Pair<String, InboxStore.Shared>>()

    fun add(chatId: String, sent: InboxStore.Shared) { waiting += chatId to sent }

    /** What waits for the row [id], once: also what was sent to a conversation the list has come to show in it. */
    fun take(id: String): List<InboxStore.Shared> {
        val (taken, left) = waiting.partition { (chatId, _) -> chatId == id || listId(chatId) == id }
        waiting.clear()
        waiting += left
        return taken.map { it.second }
    }
}

/**
 * The id the list comes to show a conversation under ([listId], read from what the screens draw), waited for [ms] at most and only while the list may still
 * bring it ([coming]); null when it does not.
 */
internal suspend fun listedWithin(ms: Long, coming: () -> Boolean = { true }, listId: () -> String?): String? =
    listId() ?: if (!coming()) null else withTimeoutOrNull(ms) { snapshotFlow { listId() ?: if (coming()) null else "" }.first { it != null } }?.ifEmpty { null }
