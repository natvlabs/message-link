package com.natvlabs.messagelink

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import com.natvlabs.messagelink.live.LiveInbox
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.isActive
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
    init { if (via == Via.Group) sent?.grouped = true }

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

    /** The person went there, rather than sending something there that opens it. */
    val byPerson get() = via != Via.Share

    /** From outside the app: it opens where the app opens, without sliding in over the list, and Android's splash waits for it. */
    val fromOutside get() = via != Via.Search && via != Via.Group

    /**
     * It is about to open, or is open, as [id], the row the list shows it in now: the inbox is told who [asked] (LiveInbox.asked), and what was sent is given
     * to that row's composer ([hand]). Only now: on a cold start there was no inbox when the request came, and a merge since would have changed the row.
     */
    fun opening(id: String, asked: (String, Boolean) -> Unit, hand: (String, InboxStore.Shared) -> Unit) { asked(id, via.byAnotherApp); sent?.let { hand(id, it) } }

    /** What was [sent], as Android keeps it while the app is closed. The group it was made for must not be made again if the list never shows it. */
    val kept: KeptShare? get() = sent?.kept(to = chatId)

    /** The diary's line once it is open, [animated] whether it slid in. */
    fun line(now: Long, animated: Boolean) =
        "open request waited_ms=${now - askedAt} listed=${if (listed) "yes" else "no"} animated=${if (animated) "yes" else "no"} via=${via.word}"
}

/** The conversation asked for and not open yet: one at a time, the last asked for. [hand] gives what another app sent to a conversation's composer. */
class OpenRequests(private val listId: (String) -> String?, private val hand: (String, InboxStore.Shared) -> Unit) {
    var current by mutableStateOf<OpenRequest?>(null)
        private set

    /** Counts the times the person went to a conversation themselves ([ask], [went]), for [bring]. */
    var visits = 0
        private set

    /** The person picked a conversation in the app. */
    fun went() { visits++ }

    /** [request] for a share Android kept while the app was closed, whose files took until now to read: nothing opens if there were [visits] since [then]. */
    fun bring(request: OpenRequest, then: Int) { if (visits == then) ask(request) else leave(request) }

    // What was sent with one that is not to open still waits where it was going.
    private fun leave(request: OpenRequest) { request.sent?.let { hand(listId(request.chatId) ?: request.chatId, it) } }

    fun ask(request: OpenRequest) {
        if (request.byPerson) visits++
        // One asked for before it could open gives way.
        current?.let(::leave)
        current = request
    }

    /** Nothing asked for is to open any more: what was sent with it, which now goes nowhere by itself. */
    fun clear(): InboxStore.Shared? = current?.sent.also { current = null }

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
    private class Turn { var kept: (() -> KeptShare)? = null }

    private val turns = ArrayList<Turn>()
    private var last: Job? = null

    /** Those not handed on yet, in the order they came: each as its read last said to keep it, as it stands now. */
    fun kept(): List<KeptShare> = turns.mapNotNull { it.kept?.invoke() }

    /** Null from [read]: nothing came after all. It is given what keeps the share meanwhile ([kept]), for as soon as its files are known. */
    fun add(read: suspend ((() -> KeptShare) -> Unit) -> InboxStore.Shared?, hand: suspend (InboxStore.Shared) -> Unit) {
        val turn = Turn()
        turns += turn
        val before = last
        last = scope.launch {
            val shared = read { turn.kept = it }
            before?.join()
            shared?.let { hand(it) }
            turns -= turn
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

    // [seen] was asked about before the app was closed.
    private var seenBefore = false

    /**
     * [back]: [shared] as Android kept it while the app was closed. One that waited here then takes no other's place, and one still [KeptShare.coming] only
     * that of the one asked about before: another first shown since, while its files were read again, was never left.
     */
    fun add(shared: InboxStore.Shared, back: KeptShare? = null) {
        if (!busy && (back == null || back.coming && seenBefore)) {
            // With what came of a group for it, which would keep its files in memory.
            seen?.let { waiting.remove(it); makings.remove(it) }
            seen = null
            seenBefore = false
        }
        waiting += shared
        if (back?.tried == true) makings[shared] = Making(shared).apply { outcome = LiveInbox.Started.Unsure(LiveInbox.GROUP_UNKNOWN) }
        if (back?.asked == true) { asked(shared); seenBefore = seen != null }
    }

    /** All that wait, as Android keeps them while the app is closed. */
    fun kept(): List<KeptShare> = waiting.map { shared ->
        val group = making(shared)
        shared.kept(asked = shared === seen, tried = group != null && (group.outcome == null || group.outcome is LiveInbox.Started.Unsure))
    }

    /** The person has been shown the question about [shared]. */
    fun asked(shared: InboxStore.Shared) { if (shared === current) seen = shared }

    /** One try at a group for [shared]: what it came to, null while it is being made. A group that was made is never kept here: [shared] has gone to it. */
    class Making(val shared: InboxStore.Shared) {
        var outcome by mutableStateOf<LiveInbox.Started?>(null)
            internal set
    }

    private val makings = mutableStateMapOf<InboxStore.Shared, Making>()
    private val busy get() = makings.values.any { it.outcome == null }

    /**
     * The server the groups were asked of is gone. One still being made may be there, and nobody will hear: it is not made again on the next, which can be
     * signed in to the same accounts. One that server refused is nothing to the next.
     */
    fun serverChanged() {
        for ((shared, last) in makings.toMap()) when (last.outcome) {
            null -> last.outcome = LiveInbox.Started.Unsure(LiveInbox.GROUP_UNKNOWN)
            is LiveInbox.Started.Unsure -> {}
            else -> makings.remove(shared)
        }
    }

    /** The last try at a group for [shared]; null when there was none. */
    fun making(shared: InboxStore.Shared): Making? = makings[shared]

    /**
     * [shared] is answered with a group that [make] makes in [scope], which outlives the form that asked. Until it is made nothing else answers [shared] or
     * takes its place, from this call on; then [shared] goes to it once ([place]). One that was not made, or may have been, leaves [shared] asked about.
     * False, with nothing made, when [shared] is not the one asked about, has nothing in it for a group, or its group is being made or may be there already.
     */
    fun make(shared: InboxStore.Shared, scope: CoroutineScope, make: suspend () -> LiveInbox.Started, place: (String) -> Unit): Boolean {
        if (shared !== current || busy || shared.isEmpty || making(shared)?.outcome is LiveInbox.Started.Unsure) return false
        val now = Making(shared)
        makings[shared] = now
        scope.launch {
            val outcome = try {
                make()
            } catch (e: CancellationException) {
                // The inbox it was asked of is gone, and nobody will hear what it came to: it may have been made, unless this goes with the app's screens.
                if (isActive) now.outcome = LiveInbox.Started.Unsure(LiveInbox.GROUP_UNKNOWN) else makings.remove(shared)
                throw e
            }
            // An answer from a server left meanwhile ([serverChanged]): the group's id is another conversation's on the next.
            if (now.outcome != null) return@launch
            if (outcome is LiveInbox.Started.Opened) {
                makings.remove(shared)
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
        if (makings.remove(shared)?.outcome is LiveInbox.Started.Unsure) shared.grouped = true
        seen = null
        seenBefore = false
        waiting.removeAt(0)
        return true
    }
}

/** What other apps sent, waiting for the composer of the conversation it was sent to: all of it, in the order it came. [listId] as in [OpenRequests]. */
class WaitingShares(private val listId: (String) -> String?) {
    private val waiting = ArrayList<Pair<String, InboxStore.Shared>>()

    fun add(chatId: String, sent: InboxStore.Shared) { waiting += chatId to sent }

    /** All that wait, as Android keeps them while the app is closed. */
    fun kept(): List<KeptShare> = waiting.map { (chatId, sent) -> sent.kept(to = chatId, placed = true) }

    /** None goes where it was going any more: all that waited. */
    fun clear(): List<InboxStore.Shared> = waiting.map { it.second }.also { waiting.clear() }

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
