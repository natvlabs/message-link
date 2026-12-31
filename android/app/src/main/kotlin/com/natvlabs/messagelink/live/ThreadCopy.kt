package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.HistoryChange
import com.natvlabs.messagelink.protocol.HistoryCopyDigest
import com.natvlabs.messagelink.protocol.HistoryOlderResult
import com.natvlabs.messagelink.protocol.HistorySyncResult
import com.natvlabs.messagelink.protocol.Opening
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.time.Instant

/**
 * The phone's copies of its conversations (docs/GLOSSARY.md): the thread copy held in memory while a conversation is drawn, and the cached copy saved on the phone
 * (InboxCache) that opening draws at once. It takes the events that change them (a history change, an older page, let go, a push) and answers what a thread
 * draws now ([draw]): its messages, the ones its open thread leaves out for now, and whether it is loaded, fresh, or has older pages.
 *
 * It owns the opening of a conversation ([open], [retry], [reconnect], [readAgain], [close]): which members are read and from where, which of them are being
 * read, stale or failed, and what is drawn before their pages come. The caller says what the list shows ([Conversation]) and draws when told to; the server is
 * asked only through [sync].
 *
 * Every change to a cached copy goes through [capped], so each keeps at most [KEPT_MESSAGES] of its newest. Called on the live inbox's one thread; the kept
 * copies are written by one writer of their own, the newest of each conversation only.
 */
internal class ThreadCopy(
    private val store: InboxMemory?,
    private val scope: CoroutineScope,
    private val log: (String) -> Unit,
    /** Whether the phone is connected now: only then is a page that did not come a failed one, and does a thread wait for one. */
    private val connected: () -> Boolean,
    /** Asks the server for what changed in a member since a revision, or for its newest from none; null when it did not answer. */
    private val sync: suspend (member: String, since: String?) -> HistorySyncResult?,
    private val io: CoroutineDispatcher = Dispatchers.IO,
    /** Milliseconds on a steady clock; tests pass their own. */
    private val clock: () -> Long = { System.nanoTime() / 1_000_000 },
) {
    private class Held(
        var messages: List<ChatMessage>, val oldestCursor: String?, var hasMore: Boolean,
        /** Kept on the phone without its older part (more than [KEPT_MESSAGES]): it reads further back from its own oldest. */
        val trimmed: Boolean = false,
        /**
         * The server's revision of this copy (WholeHistory): the copy is whole from its newest down to its oldest, takes the server's changes from there, and
         * is read again only for what changed since. Null for a copy kept without one: read again when opened.
         */
        var revision: String? = null,
        /** Its conversation left the list while on screen ([unlisted]): drawn until it is left, and not kept on the phone unless the server answers for it again. */
        var gone: Boolean = false,
    )

    /** What the one writer does next for a conversation's cached copy: writes [copy], or with none deletes the one there. */
    private class Keeping(val copy: KeptConversation?)

    private val held = HashMap<String, Held>()
    /** Copies held but not read since the last connection began, or since they were drawn from their cached copy: read again when next opened. */
    private val stale = HashSet<String>()
    /** Members read since the current connection began: [reconnect] asks nothing again of the ones on screen. */
    private val readSinceConnected = HashSet<String>()
    /** The copies held, the one opened longest ago first. */
    private val heldOrder = LinkedHashSet<String>()
    /** Members whose newest page an opening is reading ([whileReading]): a merge is whole only back to their newest meanwhile ([readBackTo]). */
    private val opening = HashSet<String>()
    /**
     * Messages a push put into a held copy past its revision ([pushed]): its newest, with a gap before it that the next sync fills. The open thread leaves
     * them out while connected, as it does the row's newer line, so the gap never fills in above them.
     */
    private val pushedAhead = HashMap<String, List<String>>()
    /**
     * Members whose thread was on screen while the phone was not connected ([away]), not read over the connection since ([took]): it goes on drawing
     * as it did then when the connection comes back ([draw]), so nothing it showed goes away only to return with the page.
     */
    private val drawnAway = HashSet<String>()
    /**
     * Members whose page was asked for and did not come while connected: their thread says it couldn't load, with Try again, rather than waiting for
     * the next change or connection (a timed read again was ruled out: a sync of a conversation the server has not filled reads the service). Gone when a
     * page comes or the copy goes.
     */
    private val failed = HashSet<String>()

    /** The latest visit to each conversation opened, by its list id. */
    private val visits = object : LinkedHashMap<String, Visit>() {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, Visit>) = size > 8
    }

    // The messages and revision each conversation was last kept with, by identity: one unchanged since is not written again; a sync that changed only the
    // revision is written too.
    private val written = HashMap<String, List<ChatMessage>>()
    private val writtenRevision = HashMap<String, String?>()

    private val keptLatest = java.util.concurrent.ConcurrentHashMap<String, Keeping>()
    private val keptQueue = Channel<String>(Channel.UNLIMITED)
    private var keptWriter: Job? = null
    /** How often each conversation has left the list ([unlisted]): what was asked for before it last did, of the server or the phone, is not kept here after. */
    private val departures = HashMap<String, Int>()
    /** [departures] as a read ahead of each was asked for ([aheadSince], [notKept]), whose answer comes to [readAhead]. */
    private val askedAhead = HashMap<String, Int?>()
    // In-flight disk recalls by member id, so a pre-warm and an opening arriving mid-read share one disk read instead of decrypting twice.
    private val recalling = HashMap<String, Deferred<KeptConversation?>>()

    // ---- What is held ----

    fun holds(member: String) = member in held
    fun messagesOf(member: String): List<ChatMessage>? = held[member]?.messages
    suspend fun localMessages(member: String): List<ChatMessage> = messagesOf(member) ?: readKept(member)?.messages.orEmpty()
    fun isStale(member: String) = member in stale
    fun heldCount() = held.size

    /**
     * The revision a sync of [member] asks from. A copy that holds nothing asks for the newest, not for what changed: left empty at a revision, it would ask only
     * for changes and stay empty while the server held the whole conversation (a merge's Google Messages part would draw nothing).
     */
    private fun syncRevision(member: String): String? = held[member]?.takeIf { it.messages.isNotEmpty() }?.revision

    /** The revision of the copy of [member] held, or waiting to be kept, for a push's catch-up to sync from (PushCatchUp). */
    fun revisionOf(member: String): String? =
        if (member in held) syncRevision(member) else keptLatest[member]?.copy?.takeIf { it.messages.isNotEmpty() }?.revision

    /** A change made here to what is held of [member] (a send's copy, an edit, a deletion): drawn, and kept with the next change from the server. */
    fun edit(member: String, change: (List<ChatMessage>) -> List<ChatMessage>) { held[member]?.let { it.messages = change(it.messages) } }

    /** What is held of [member] now, for what is then read into it ([resolved]): one let go or read anew meanwhile is left as it is. */
    fun handle(member: String): Any? = held[member]

    /**
     * A message the server resolved for [member], open on screen, into what was held of it ([handle]). A copy behind the server (stale, its
     * page on the way) marks it ahead as a push is: drawn at once, the page's messages before it would fill in above it.
     */
    fun resolved(member: String, handle: Any?, message: ChatMessage) {
        val copy = handle as? Held ?: return
        if (member in stale && copy === held[member]) markAhead(member, aheadWith(pushedAhead[member].orEmpty(), copy.messages, message.id))
        copy.messages = Pages.with(copy.messages, message, WholeHistory.order)
    }

    /** [member] goes from memory; its cached copy stays. */
    fun forget(member: String) {
        held.remove(member)
        failed.remove(member)
        pushedAhead.remove(member)
        drawnAway.remove(member)
        stale.remove(member)
    }

    /** [member] was deleted, or left the list: its cached copy goes, and it goes from memory too, unless it is [onScreen], where it stays drawn until left. */
    fun unlisted(member: String, onScreen: Boolean) {
        stale.remove(member)
        if (onScreen) held[member]?.gone = true else forget(member)
        written.remove(member)
        writtenRevision.remove(member)
        departures.merge(member, 1, Int::plus)
        recalling.remove(member)
        queue(member, null)
    }

    // ---- Events ----

    /** A message of [member] changed: a copy kept by an older app, with no revision, cannot follow, and is read again when next opened. True when it is one. */
    fun cannotFollow(member: String): Boolean {
        val copy = held[member] ?: return false
        if (copy.revision != null) return false
        stale += member
        return true
    }

    // A sync's answer into what is held of [member], and kept on the phone unless it is [gone]: left the list since that was asked for.
    private fun take(member: String, result: HistorySyncResult, gone: Boolean = false) {
        failed -= member
        val copy = held[member]
        // A change came in while it was on its way: the copy is newer than this answer, which would drop that arrival or put back an older edit.
        if (copy != null && WholeHistory.ahead(copy.revision, result.revision)) return
        val messages = WholeHistory.synced(copy?.messages, copy?.hasMore == true, result, WholeHistory.order)
        if (copy == null || result.reset) held[member] = Held(messages, null, result.moreOlder, revision = result.revision, gone = gone)
        else {
            val more = WholeHistory.hasMore(copy.hasMore, result)
            // A change of the flag alone is kept too, as an older page's is.
            if (copy.hasMore != more) written.remove(member)
            copy.hasMore = more
            copy.messages = messages
            copy.revision = result.revision
            copy.gone = gone
        }
        stale -= member
        // The server's copy now: what a push put in ahead of it is in its place, or the gap before it is filled.
        if (pushedAhead.remove(member) != null) written.remove(member)
        keep(member)
    }

    /**
     * A change to the server's copy of one conversation (the feed, or the history event after its realtime one): into what is held, or the copy kept on the
     * phone, when that is at the change's start. True when the copy held is behind it, or the server started over: it is read again from its revision when
     * next opened, and at once by the caller when it is open.
     */
    suspend fun changed(change: HistoryChange): Boolean {
        val copy = held[change.chatId]
        if (copy == null) {
            // Its cached copy takes it when it is at the change's start, so opening it draws it whole with nothing to read.
            rewrite(change.chatId) { kept -> kept?.let { taking(it, change) } }
            return false
        }
        if (WholeHistory.follows(copy.revision, change)) {
            copy.messages = WholeHistory.applied(copy.messages, change.messages, change.removed, copy.hasMore, WholeHistory.order)
            copy.revision = WholeHistory.after(copy.revision, change)
            pushedAhead[change.chatId]?.let { ahead -> markAhead(change.chatId, aheadAfter(ahead, change)) }
            keep(change.chatId)
            return false
        }
        if (WholeHistory.holds(copy.revision, change)) return false
        stale += change.chatId
        readSinceConnected -= change.chatId
        return true
    }

    /**
     * A message a push brought (whole), or a push's catch-up read: into the copy held, else the one kept on the phone. It is newer than the copy's
     * revision, so it is marked ahead of it ([pushedAhead], KeptConversation.ahead) until the server's copy takes it.
     */
    suspend fun pushed(member: String, message: ChatMessage) {
        val copy = held[member]
        if (copy != null) {
            markAhead(member, aheadWith(pushedAhead[member].orEmpty(), copy.messages, message.id))
            copy.messages = Pages.with(copy.messages, message, WholeHistory.order)
            return
        }
        rewrite(member) { kept -> kept?.let { withMessage(it, message) } }
    }

    /**
     * The server compared [member]'s copy at [revision] with its own and found them different: read again from the server's newest when next opened,
     * unless it moved on since it was compared (then the next check says). True when it is marked.
     */
    fun differs(member: String, revision: String?): Boolean {
        val copy = held[member]?.takeIf { it.revision == revision } ?: return false
        copy.revision = null
        stale += member
        readSinceConnected -= member
        return true
    }

    /** Fingerprints of up to [limit] copies held at a revision and read since, for the server to compare (history.verify). */
    fun digests(limit: Int): List<HistoryCopyDigest> =
        held.entries.filter { (id, copy) -> copy.revision != null && copy.messages.isNotEmpty() && id !in stale }.take(limit).map { (id, copy) ->
            val oldest = copy.messages.first()
            HistoryCopyDigest(id, copy.revision!!, oldest.timestamp, oldest.sortKey, oldest.id, copy.messages.size, HistoryDigest.of(copy.messages))
        }

    // ---- Older pages ----

    // Merges and conversations whose older page the person's scroll is reading, each completed as it ends: a look-back waits for one (lookBack).
    private val loadingOlder = HashMap<String, CompletableDeferred<Boolean>>()
    // Members whose older page did not come, so loadOlder can tell one that failed from one with nothing more to read.
    private val olderFailed = HashSet<String>()
    /**
     * Conversations whose older page did not come. The screen asks again only when its scroll position changes, which at the top of the list it cannot, so
     * one left there would look frozen: asked again once when the session next subscribes, if it is still the one on screen.
     */
    private val olderRetry = OlderRetry()

    /**
     * The next older page of what the list shows as [listId], its members named by [members] (asked again at the end: a merge can change meanwhile), [read]
     * asking the server for a member's page before its oldest message. For a merge, the member holding the rest back ([readBackTo]) is read, and read again
     * (or the next one behind) until [MERGE_OLDER_ROWS] more rows show or [MERGE_OLDER_READS] reads are made: reading every member at once brings each its
     * own stretch (Instagram's a request each time) while the rows that show stay few. One load at a time per conversation, as the screen asks again for
     * each scroll near the top. [drew]: after each page of a merge, and at the end. [call]: a member that is a call record (never paged); [line]: the list's
     * newest message of a member. False when a page did not come, or [onlyIf] said no; one asked for while another loads answers as that one does.
     */
    suspend fun loadOlder(
        listId: String, merge: Boolean, members: () -> List<String>, call: (String) -> Boolean, line: (String) -> ChatMessage?,
        read: suspend (member: String, oldest: ChatMessage) -> HistoryOlderResult, drew: () -> Unit, onlyIf: () -> Boolean = { true },
    ): Boolean {
        // Behind a look-back (lookBack) rather than dropped: the screen asks again only when its scroll position changes, which at the top it cannot.
        while (true) lookingBack[listId]?.await() ?: break
        if (!onlyIf()) return false
        loadingOlder[listId]?.let { return it.await() }
        val loading = CompletableDeferred<Boolean>()
        loadingOlder[listId] = loading
        members().forEach { olderFailed.remove(it) }
        try {
            if (!merge) { for (member in members()) olderPage(member, read); return members().none { it in olderFailed } }
            val paged = members().filter { !call(it) }
            val before = shownSince(paged, readBackTo(paged, call, line))
            var reads = 0
            while (reads++ < MERGE_OLDER_READS) {
                val behind = behind(paged, call, line) ?: break
                if (olderPage(behind, read) != Paged.Read) break
                drew()
                if (shownSince(paged, readBackTo(paged, call, line)) - before >= MERGE_OLDER_ROWS) break
            }
            return members().none { it in olderFailed }
        } finally {
            loadingOlder.remove(listId)
            val failed = members().any { olderFailed.remove(it) }
            loading.complete(!failed)
            if (failed) olderRetry.failed(listId) else olderRetry.succeeded(listId)
            drew()
        }
    }

    // Merges whose look-back is under way, each completed as it ends.
    private val lookingBack = HashMap<String, CompletableDeferred<Unit>>()

    /**
     * Reads the merge [listId] further back until [settled] says where to send no longer rests on what is unread (the PC's MergedRoute.ChooseAsync),
     * a page at a time from the member holding the rest back, as [loadOlder] reads it, so what is read is whole down to where it stops. [read] answers from
     * the server's copy alone (history.older heldOnly), never from a service: a member whose server copy runs out before the service's start stops it, and
     * still reads on from the service when the person scrolls. At most [LOOK_BACK_READS] reads; behind the person's own scroll while it loads (the screen
     * reads a short merge's older page by itself as it opens), and a scroll asked meanwhile waits for it; a failed read stops it with nothing asked again.
     * True when it settled.
     */
    suspend fun lookBack(
        listId: String, members: () -> List<String>, call: (String) -> Boolean, line: (String) -> ChatMessage?,
        read: suspend (member: String, oldest: ChatMessage) -> HistoryOlderResult, settled: () -> Boolean, drew: () -> Unit,
    ): Boolean {
        if (settled()) return true
        // A look-back of an earlier visit still reading, or the person's scroll loading: this one waits for it, then judges afresh with what it read. Giving up
        // behind a scroll would say it could not tell though nothing failed.
        while (true) (lookingBack[listId] ?: loadingOlder[listId])?.await() ?: break
        if (settled()) return true
        val done = CompletableDeferred<Unit>()
        lookingBack[listId] = done
        try {
            repeat(LOOK_BACK_READS) {
                // Every member read to its start: the route stands as it is, as the PC's does.
                val behind = behind(members().filter { !call(it) }, call, line) ?: return true
                when (olderPage(behind, read, heldOnly = true)) {
                    Paged.Read -> { drew(); if (settled()) return true }
                    Paged.Ended -> { drew(); return settled() }
                    Paged.Failed, Paged.Nothing -> return false
                }
            }
            return false
        } finally {
            lookingBack.remove(listId)
            done.complete(Unit)
        }
    }

    // The member of a merge whose copy holds the rest back ([readBackTo]) and can read further; null when every member is read to its start.
    private fun behind(paged: List<String>, call: (String) -> Boolean, line: (String) -> ChatMessage?): String? {
        val edge = readBackTo(paged, call, line) ?: return null
        return paged.firstOrNull { pages(it) && held[it]!!.messages.first().timestamp == edge }
    }

    /** A new subscription: [visible] (the conversation on screen with the app in front, or null) when its older page had failed, to be asked again once. */
    fun olderRetryDue(visible: String?): String? = olderRetry.due(visible)

    // How a read of a member's older page went: read; nothing to read; it did not come; or, from the server's copy alone, that copy ended before the service's start.
    private enum class Paged { Read, Nothing, Failed, Ended }

    // Reads [member]'s next older page into what is held. [heldOnly]: [read] asked the server's copy alone, whose end is the service's start only when the
    // server knows the copy is complete. Only a scroll (loadOlder) turns a failure into a read asked again at the next subscription.
    private suspend fun olderPage(member: String, read: suspend (String, ChatMessage) -> HistoryOlderResult, heldOnly: Boolean = false): Paged {
        val copy = held[member] ?: return Paged.Nothing
        if (!copy.hasMore) return Paged.Nothing
        // From the server's whole copy, directly before the oldest held (it reads the service further back itself when it has to).
        val oldest = copy.messages.firstOrNull() ?: return Paged.Nothing
        val older = runCatching { read(member, oldest) }
            .onFailure { olderFailed += member; log("live history older failed type=${it.javaClass.simpleName} held=$heldOnly") }
            .getOrNull() ?: return Paged.Failed
        val ended = heldOnly && !older.more && !older.complete
        val more = older.more || ended
        // A change of the flag alone is kept too: kept as it was, a copy let go and read back would ask again for what is not there.
        if (copy.hasMore != more) written.remove(member)
        copy.hasMore = more
        copy.messages = Pages.older(older.messages, copy.messages, WholeHistory.order)
        keep(member)
        return if (ended) Paged.Ended else Paged.Read
    }

    // A member held with older messages it can read: it reads further back from its own oldest, whatever it kept.
    private fun pages(member: String) = held[member]?.let { it.hasMore && it.messages.isNotEmpty() } == true

    /**
     * How far back the merge of [ids] is whole (Pages.readBackTo); null for one conversation, or when every member is read to its start. Each member's copy
     * is whole from its newest down, but they reach back different distances. A member not held, or one being synced on opening whose copy stops short of
     * the list's newest ([line]), holds the rest back to that newest until the sync comes, or the others' copies would show a week-old stretch for a
     * moment before it filled the days between. [call]: a member that is a call record, whole in its preview.
     */
    fun readBackTo(ids: List<String>, call: (String) -> Boolean, line: (String) -> ChatMessage?): java.time.Instant? = wholeFrom(ids, call, line, ::short)

    // [readBackTo], with [behind] saying which held member holds the rest back to its newest.
    private fun wholeFrom(
        ids: List<String>, call: (String) -> Boolean, line: (String) -> ChatMessage?, behind: (String, ChatMessage) -> Boolean,
    ): java.time.Instant? {
        if (ids.size < 2) return null
        return Pages.readBackTo(ids.filter { !call(it) }.mapNotNull { id ->
            val copy = held[id]
            val newest = line(id)
            when {
                newest != null && (copy == null || behind(id, newest)) -> listOf(newest) to true
                copy != null -> copy.messages to pages(id)
                else -> null
            }
        })
    }

    // A member held and being read on opening whose copy stops short of the list's newest ([newest]).
    // What the copy holds from the server counts, not a message marked past it ([pushedAhead]): its gap is what the page fills.
    private fun short(id: String, newest: ChatMessage?): Boolean {
        val copy = held[id] ?: return false
        if (id !in opening || newest == null) return false
        val ahead = pushedAhead[id].orEmpty()
        val own = if (ahead.isEmpty()) copy.messages else copy.messages.filter { it.id !in ahead }
        return own.none { it.id == newest.id } && own.lastOrNull()?.let { WholeHistory.order.compare(newest, it) > 0 } != false
    }

    private fun shownSince(ids: List<String>, edge: java.time.Instant?) =
        ids.sumOf { id -> held[id]?.messages?.count { edge == null || !it.timestamp.isBefore(edge) } ?: 0 }

    // ---- Opening, reading and letting go ----

    /**
     * What the list shows as [id]: the provider conversations behind it, and which of them are call records a merge draws whole from their previews
     * ([folded]), so they are never held, read or waited for.
     */
    class Conversation(val id: String, val members: List<String>, val folded: Set<String>)

    /** The members of [conversation] with no copy here: its thread waits for their pages ([draw]). */
    fun missing(conversation: Conversation): List<String> = conversation.members.filter { it !in held && it !in conversation.folded }

    /** Of those [missing], the ones no opening is reading: their page never came (it failed, or the server was away). */
    fun owed(conversation: Conversation): List<String> = missing(conversation).filter { it !in opening }

    // Those an opening of [conversation] reads: not held, or held but stale.
    private fun toRead(conversation: Conversation) = conversation.members.filter { it !in conversation.folded && (it !in held || it in stale) }

    /** [conversation] comes on screen, the last to be let go; nothing is read until [Visit.load]. */
    fun open(conversation: Conversation): Visit {
        val visit = Visit(conversation, clock())
        visits[conversation.id] = visit
        conversation.folded.forEach { forget(it) }
        recordOpened(conversation.members.filterNot { it in conversation.folded })
        return visit
    }

    private fun recordOpened(members: List<String>) {
        for (member in members) { heldOrder.remove(member); heldOrder.add(member) }
        if (store != null && members.isNotEmpty()) scope.launch(io) {
            try { store.openedConversations(members) }
            catch (e: SecurityException) { log("live conversation visit failed") }
        }
    }

    /** One visit to [conversation]; [at] and [page] (how its page step went, one of the PAGE_ words) are for the diary. */
    inner class Visit internal constructor(private val conversation: Conversation, internal val at: Long) {
        internal var page = PAGE_NOT_YET
            private set

        /**
         * Draws what the phone has and reads the rest. A conversation kept on the phone draws at once, as the PC draws its kept history: [draw] is told
         * whether any copy was read back for it ([kept]), and whether it began with a page to read ([reading]). Then its newest pages are read behind that:
         * what is held is asked only for what changed since its revision, and one not held for its newest, with [asking] called just before when there is any
         * to ask for. Nothing is guessed: each copy is whole from its newest down to its oldest once its answer is in.
         *
         * Answers once the pages are in their copies: one for each asked for, null for one that did not come. However it ends, none is left as being read.
         */
        suspend fun load(draw: (kept: Boolean, reading: Boolean) -> Unit, asking: () -> Unit): List<HistorySyncResult?> {
            val pages = loadPages(conversation, draw, asking)
            page = if (pages.isEmpty()) PAGE_NONE else if (pages.all { it == null }) PAGE_FAILED else PAGE_CAME
            return pages
        }

        /** A merge opened from the newest rows can gain histories when the rest of the inbox arrives. Never retry an original page here. */
        suspend fun loadAdded(current: Conversation, draw: () -> Unit): List<HistorySyncResult?> {
            if (visits[current.id] !== this) return emptyList()
            val known = conversation.members.toSet() - conversation.folded
            val added = current.members.filter { it !in known && it !in current.folded && it !in opening }
            if (added.isEmpty()) return emptyList()
            recordOpened(added)
            return loadPages(Conversation(current.id, added, emptySet()), { kept, _ -> if (kept) draw() }, {})
        }

        private suspend fun loadPages(
            conversation: Conversation, draw: (kept: Boolean, reading: Boolean) -> Unit, asking: () -> Unit,
        ): List<HistorySyncResult?> {
            val reading = toRead(conversation)
            // Marked before a copy kept on the phone is drawn.
            val answers = whileReading(reading) {
                if (!connected()) away(conversation)
                val missing = missing(conversation)
                val kept = if (missing.isEmpty()) null else recall(missing)
                if (kept != null) {
                    if (kept.isNotEmpty()) log("live conversations kept count=${kept.size} unrevised=${kept.count { it.revision == null }}")
                    if (kept.size < missing.size) log("live conversations not kept count=${missing.size - kept.size}")
                }
                draw(!kept.isNullOrEmpty(), reading.isNotEmpty())
                val loads = toRead(conversation)
                if (loads.isEmpty()) emptyList() else { asking(); ask(loads) }
            }
            return took(answers)
        }
    }

    /** The copies kept on the phone of [conversation], into memory ahead of its opening: nothing is opened or read. Those read back; none without a store. */
    suspend fun warm(conversation: Conversation): List<KeptConversation> = recall(missing(conversation)).orEmpty()

    /**
     * Try again: the members of [conversation] whose page failed, each asked once more, no longer failed meanwhile ([draw] draws it so). One answer for each,
     * as [Visit.load]'s; empty when none had failed, and nothing was drawn or asked.
     */
    suspend fun retry(conversation: Conversation, draw: () -> Unit): List<HistorySyncResult?> {
        val again = conversation.members.filter { it in failed }
        if (again.isEmpty()) return emptyList()
        failed -= again.toSet()
        return took(whileReading(again) { draw(); ask(again) })
    }

    /**
     * [member], on screen, is read from its copy's revision, its thread drawing as it is meanwhile; null when its page did not come. Asked on this thread, so
     * the answer is in its copy before a change that follows it is looked at, which would else find the copy behind and ask again.
     */
    suspend fun readAgain(member: String): HistorySyncResult? {
        val left = departures[member]
        return took(listOf(Page(member, sync(member, syncRevision(member)), left))).single()
    }

    /** What a [reconnect] changed: the list ids to draw again ([redraw]), and whether it [brought] the open thread a page it waited for, or something new. */
    class Reconnected(val redraw: List<String>, val brought: Boolean)

    /**
     * The list is read again: [open], the conversation on screen, is read now, but for a member an opening is reading (it draws the phone's copy first, which
     * a newest page read here would have taken the place of) or one already read on this connection. The others held wait until they are next opened, rather
     * than one after another at every connection (the PC's MarkAllNeedRead). Only what changed while the connection was away is read. A member on screen not
     * held yet ([owed]) is read now too, even if the merge could already draw its recent messages.
     */
    suspend fun reconnect(open: Conversation?): Reconnected {
        val looking = open?.members?.toSet().orEmpty()
        val owed = open?.let(::owed).orEmpty()
        val nowStale = ArrayList<String>()
        val reading = LinkedHashSet<String>()
        for (member in held.keys) {
            if (member !in looking) { if (stale.add(member)) nowStale += member }
            else if (member !in opening && (member !in readSinceConnected || member in stale)) reading += member
        }
        reading += owed
        if (open == null || reading.isEmpty()) return Reconnected(nowStale, brought = false)
        val before = reading.associateWith { messagesOf(it) }
        var brought = owed.isNotEmpty()
        val answers = ask(reading.toList())
        took(answers)
        for ((member, result) in answers) {
            if (result == null) { if (stale.add(member)) nowStale += member; continue }
            // What came while away, newer than what was held, is read on screen as an arrival is: the replay's own history frames then find it held.
            if (before[member]?.let { WholeHistory.arrived(it, result.messages).isNotEmpty() } == true) brought = true
            log(Opening.line("conversation", "via=reconnect whole=true changed=${result.messages.size} reset=${result.reset}"))
        }
        return Reconnected(listOf(open.id) + nowStale, brought)
    }

    /** A connection was made or lost, or its events were cut short: what was read on it no longer counts for the next [reconnect]. */
    fun connectionChanged() { readSinceConnected.clear() }

    /** The phone is not connected, with the thread of [open] on screen: it draws so until its page comes ([drawnAway]). */
    fun away(open: Conversation) { drawnAway += open.members.filter { it in held || it in opening } }

    /** [conversation] left the screen. */
    fun close(conversation: Conversation) {
        visits.remove(conversation.id)
        drawnAway -= conversation.members.toSet()
    }

    /** How long ago [listId] began opening, -1 when it is not open. */
    fun sinceOpened(listId: String): Long = visits[listId]?.let { clock() - it.at } ?: -1
    /** How the page step of [listId]'s opening went, one of the PAGE_ words. */
    fun pageOf(listId: String): String = visits[listId]?.page ?: PAGE_NOT_YET

    // [read], with [members] marked as being read until it ends, however it does: left marked, a member would never say its page failed, nor be read again.
    private suspend fun <T> whileReading(members: List<String>, read: suspend () -> T): T {
        opening += members
        try { return read() } finally { opening -= members.toSet() }
    }

    // A page asked for: null for one that did not come. [left]: [departures] of its member as it was asked.
    private data class Page(val member: String, val result: HistorySyncResult?, val left: Int?)

    // [members]' pages asked for together off this thread, each from the revision held here, taken first on this thread, which alone touches the copies.
    private suspend fun ask(members: List<String>): List<Page> {
        val since = members.map { Triple(it, syncRevision(it), departures[it]) }
        return withContext(io) { since.map { (member, revision, left) -> async { Page(member, sync(member, revision), left) } }.awaitAll() }
    }

    // Pages asked for ([ask]) into their copies. One that did not come with the phone connected is a failed page, which its thread says so of with Try again,
    // rather than waiting for the next change or connection; only while its copy is not the server's (none held, or stale): a read that failed after another
    // brought the page changes nothing.
    private fun took(answers: List<Page>): List<HistorySyncResult?> {
        for ((member, result, left) in answers) {
            if (result != null) {
                drawnAway -= member
                take(member, result, gone = departures[member] != left)
                if (connected()) readSinceConnected += member
            } else if (connected() && (member !in held || member in stale)) failed += member
        }
        return answers.map { it.result }
    }

    /**
     * Closed copies past the [HELD_CLOSED] opened most recently go from memory, each kept on the phone first and read back from there when opened again, as
     * one not opened this run is. Held, every message of each would be drawn again on every publish, and they would pile up for as long as the app ran.
     * Without a copy on the phone (no store), nothing goes. [open]: the members on screen; [busy]: one with a send on its way, whose own copy is
     * matched against what is held. Returns those let go.
     */
    fun letGo(open: Collection<String>, busy: (String) -> Boolean): List<String> {
        if (store == null) return emptyList()
        // The one being opened is not held yet, and keeps its place.
        heldOrder.retainAll { it in held || it in open }
        // Held without ever being opened here (none should be): the first to go.
        val closed = (held.keys.filter { it !in heldOrder } + heldOrder).filter { id -> id in held && id !in open && !busy(id) }
        val going = closed.take((closed.size - HELD_CLOSED).coerceAtLeast(0))
        for (id in going) {
            keep(id)
            held.remove(id)
            pushedAhead.remove(id)
            drawnAway.remove(id)
            stale.remove(id)
            written.remove(id)
            writtenRevision.remove(id)
            heldOrder.remove(id)
        }
        return going
    }

    // The copies kept on the phone of [members] (none held), stale until their newest page is read. Every copy read is returned, also one held meanwhile
    // (which is left as it is); null without a store. Reads run in parallel on [io].
    private suspend fun recall(members: List<String>): List<KeptConversation>? {
        if (store == null) return null
        if (members.isEmpty()) return emptyList()
        val left = members.associateWith { departures[it] }
        val reads = members.map { member ->
            member to recalling.getOrPut(member) {
                scope.async(io) {
                    cached(store, member)
                }
            }
        }
        val kept = try {
            reads.mapNotNull { (member, deferred) -> deferred.await()?.let { member to it } }.filter { (member, _) -> departures[member] == left[member] }
        } finally {
            for ((member, deferred) in reads) {
                if (recalling[member] === deferred) recalling.remove(member)
            }
        }
        for ((member, copy) in kept) {
            if (member in held) continue
            val sorted = copy.messages.sortedWith(WholeHistory.order)
            held[member] = Held(sorted, copy.oldestCursor, copy.hasMore, trimmed = copy.trimmed, revision = copy.revision)
            written[member] = sorted
            writtenRevision[member] = copy.revision
            markAhead(member, copy.ahead)
            stale += member
        }
        return kept.map { it.second }
    }

    // ---- What a thread draws ----

    /**
     * What a thread of [chats] (one conversation, or a merge's members) draws now: each member's messages for its row (a call record its preview, a member
     * held its copy, one not held the list's newest line), the ones its open thread leaves out for now, and whether it is loaded, fresh, and has older
     * pages.
     *
     * The open thread's one rule: it draws whole, never its newest first with the rest filling in above. One with no copy here draws
     * nothing of the server's until its page comes (not loaded: [thread]), never the list's newest message alone; so does a merge missing part of its range,
     * or, while connected, one being read that stops short of its newest ([readBackTo] would hold the merge back to that newest, and the page then fill
     * in above it). One whose copy is behind draws that copy, and while connected leaves out what it has newer than the copy
     * (the row's newer line, a message a push put in past it): the page brings those at the bottom with what came before them, as new arrivals. Not
     * connected, no page is coming yet, so they are drawn, after every member's whole copy in a merge; a thread drawn so stays so until its page comes
     * ([drawnAway]), whatever the connection does meanwhile. The list's row keeps the line, for its words and its place.
     */
    class Drawn(
        val messages: List<ChatMessage>, val leftOut: Set<String>, val loaded: Boolean, val fresh: Boolean, val olderAvailable: Boolean,
        /** A page that failed while connected, and is not being read again: the thread says so, with Try again. */
        val failed: Boolean = false,
        /** How far back a merge's [messages] are drawn, as each member's copy reaches back its own way; null for all of them. */
        val from: java.time.Instant? = null,
        /** The visible range is continuous, but some members have no copy here yet. */
        val provisional: Boolean = false,
    )

    fun draw(chats: List<ChatSummary>, merge: MergedConversation?, callPreview: (String) -> ChatMessage?): Drawn {
        val connected = connected()
        // Whether the thread waits for its page: connected, and not drawn while it was not.
        val waits = connected && chats.none { it.id in drawnAway }
        var leftOut: HashSet<String>? = null
        val messages = chats.flatMap { chat ->
            callPreview(chat.id)?.let { return@flatMap listOf(it) }
            val copy = held[chat.id] ?: return@flatMap listOfNotNull(chat.preview)
            val drawn = behindRow(chat.id, copy.messages, chat.preview)
            if (waits) {
                if (drawn !== copy.messages) leftOut = (leftOut ?: HashSet()).apply { add(chat.preview!!.id) }
                pushedAhead[chat.id]?.let { ahead -> leftOut = (leftOut ?: HashSet()).apply { addAll(ahead) } }
            }
            drawn
        }
        // A merge's call record is whole in its preview.
        val complete = chats.all { it.id in held || merge != null && MergeEdits.isCall(it) && it.preview != null }
        val early = if (!complete && merge != null) cachedRange(merge) else null
        val loaded = early != null || complete && !(merge != null && waits && chats.any { short(it.id, it.preview) })
        val lines = if (merge != null) chats.associate { it.id to it.preview } else emptyMap()
        val from = early ?: wholeFrom(lines.keys.toList(), { callPreview(it) != null }, lines::get) { id, newest -> waits && short(id, newest) }
        return Drawn(messages, leftOut.orEmpty(), loaded, complete && chats.none { it.id in stale }, complete && chats.any { held[it.id]?.hasMore == true },
            failed = connected && chats.any { it.id in failed && it.id !in opening }, from = from, provisional = early != null)
    }

    // Only a real page can bound the range. A missing member's inbox line can prove it falls outside that range, never shorten it.
    private fun cachedRange(merge: MergedConversation): Instant? {
        val edge = Pages.readBackTo(merge.members.mapNotNull { chat ->
            if (MergeEdits.isCall(chat)) null else held[chat.id]?.let { it.messages to it.hasMore }
        }) ?: return null
        for (chat in merge.members) {
            val id = chat.id
            val line = chat.preview
            val copy = held[id]
            when {
                MergeEdits.isCall(chat) -> if (line == null || !merge.holds(id)) return null
                copy == null -> if (!merge.holds(id) || !quietBefore(chat, edge)) return null
                else -> {
                    val last = copy.messages.lastOrNull() ?: return null
                    if (id in pushedAhead || StandIns.isStandIn(copy.messages.first().id) || StandIns.isStandIn(last.id) ||
                        line != null && WholeHistory.order.compare(line, last) > 0 ||
                        chat.lastActivity?.isAfter(last.timestamp) == true) return null
                }
            }
        }
        return edge
    }

    private fun quietBefore(chat: ChatSummary, edge: Instant): Boolean {
        val line = chat.preview ?: return false
        val activity = chat.lastActivity ?: return false
        return chat.unreadCount == 0 && !chat.isMarkedUnread && line.chatId == chat.id &&
            line.id.isNotBlank() && !line.id.startsWith(LOCAL_SEND) && !StandIns.isStandIn(line.id) && !line.isHidden && !line.isDeleted &&
            line.timestamp > Instant.EPOCH && line.timestamp < edge && activity > Instant.EPOCH && activity < edge
    }

    // A held copy behind the server (stale until it is synced) has the row's newer last message after what it holds, or the new unread count would
    // show beside the old line.
    private fun behindRow(id: String, messages: List<ChatMessage>, line: ChatMessage?): List<ChatMessage> =
        if (id in stale) withRowLine(messages, line) else messages

    // [member]'s messages marked past its copy's revision ([pushedAhead]): none, or these.
    private fun markAhead(member: String, ahead: List<String>) { if (ahead.isEmpty()) pushedAhead.remove(member) else pushedAhead[member] = ahead }

    // ---- The cached copies ----

    /** Keeps everything held on the phone, as far as it changed since it was last kept: the app is leaving the screen. */
    fun keepAll() { for (id in held.keys.toList()) keep(id) }

    // Keeps a held copy on the phone, when its messages or revision changed since it was last kept (the PC's ConversationCache caps its copies too).
    private fun keep(member: String) {
        if (store == null) return
        val copy = held[member] ?: return
        if (copy.gone) return
        if (written[member] === copy.messages && writtenRevision[member] == copy.revision) return
        written[member] = copy.messages
        writtenRevision[member] = copy.revision
        queue(member, KeptConversation(copy.messages, copy.oldestCursor, copy.hasMore, trimmed = copy.trimmed, revision = copy.revision,
            ahead = pushedAhead[member].orEmpty()).capped())
    }

    /** What a push's catch-up asks [member] from (PushCatchUp's read ahead): the revision of the copy held or kept, as opening it would; null for its newest. */
    suspend fun aheadSince(member: String): String? {
        askedAhead[member] = departures[member]
        return if (member in held) syncRevision(member) else readKept(member)?.takeIf { it.messages.isNotEmpty() }?.revision
    }

    /**
     * A push's read of [member] from [since], so opening it draws it whole at once: into what is held when that is still at [since] (or the answer starts
     * over), else into the cached copy (syncedKept), made by it when none is kept. True when it was taken: not for one that left the list since it was asked.
     */
    suspend fun readAhead(member: String, since: String?, result: HistorySyncResult): Boolean {
        val left = if (member in askedAhead) askedAhead.remove(member) else departures[member]
        if (departures[member] != left) return false
        if (member in held) {
            // Only what changed since the copy held: a newest page asked before it was held would drop the older pages read into it since.
            if (since == null || syncRevision(member) != since) return false
            // Not [took]: still not connected, the thread on screen may be pushed another message past this.
            take(member, result)
            return true
        }
        return rewrite(member) { kept -> syncedKept(kept, since, result) }
    }

    /** Of [members], those with no copy held here, on its way to the phone or kept there: what the list's walk ahead reads (LiveInbox.keepAhead). */
    suspend fun notKept(members: List<String>): List<String> {
        val store = store ?: return emptyList()
        val left = members.associateWith { departures[it] }
        val missing = withContext(io) { store.missingConversations(members) }
        return missing.filter { it !in held && keptLatest[it]?.copy == null }.onEach { askedAhead[it] = left[it] }
    }

    /** The newest cached copy of [member]: the one on its way to the phone, else the one there; null without one. */
    private suspend fun readKept(member: String): KeptConversation? {
        val store = store ?: return null
        // Looked up after the hop to the writer's thread, as always: a change taken meanwhile is in it.
        return withContext(io) { cached(store, member) }
    }

    // What waits for the writer counts before what is on the phone: one to be deleted is no copy.
    private fun cached(store: InboxMemory, member: String): KeptConversation? {
        keptLatest[member]?.let { return it.copy }
        return runCatching { store.readConversation(member) }.getOrNull()
    }

    // The cached copy of [member], one not held, as [change] makes it (from null when none is kept); null leaves it as it is. True when it is changed.
    private suspend fun rewrite(member: String, change: (KeptConversation?) -> KeptConversation?): Boolean {
        val left = departures[member]
        val next = change(readKept(member)) ?: return false
        if (departures[member] != left) return false
        queue(member, next)
        return true
    }

    // A copy to write, or none to delete the one there: the newest of each conversation only, through the one writer. It counts as waiting until it is done.
    private fun queue(member: String, copy: KeptConversation?) {
        val store = store ?: return
        keptLatest[member] = Keeping(copy)
        if (keptWriter == null) keptWriter = scope.launch(io) {
            for (id in keptQueue) {
                val next = keptLatest[id] ?: continue
                runCatching { if (next.copy != null) store.writeConversation(id, next.copy) else store.deleteConversation(id) }
                    .onFailure { log("live conversation keep failed type=${it.javaClass.simpleName}") }
                keptLatest.remove(id, next)
            }
        }
        keptQueue.trySend(member)
    }

    companion object {
        /** A conversation's newest messages kept on the phone; the rest are read again from the server. */
        const val KEPT_MESSAGES = 1000
        /**
         * Closed copies held in memory beside the open one; the rest are read back from the phone's copy when opened. A held copy of 1000 messages took
         * 0.39 MB on the emulator (8 held 3.1 MB, 24 held 9.3 MB), so the last 24 opened reopen with nothing to read from the phone's storage.
         */
        const val HELD_CLOSED = 24
        /** Rows one scroll back in a merge brings into view, and the most pages it reads for them (Google's page is 50 rows, a round trip to the phone). */
        const val MERGE_OLDER_ROWS = 50
        const val MERGE_OLDER_READS = 4
        /** The most pages a merge reads back from the server's copy to find where the person last wrote (lookBack): 20 of 50 rows. */
        const val LOOK_BACK_READS = 20

        // How an opening's page step went (Visit.page).
        private const val PAGE_NOT_YET = "not_yet"
        private const val PAGE_CAME = "came"
        private const val PAGE_FAILED = "failed"
        private const val PAGE_NONE = "none"

        /**
         * What the open thread of [chat] draws ([draw]'s rule). Not loaded: only what this phone is sending or has scheduled there, so its page comes in
         * whole. Loaded: its messages without the ones it leaves out for now (Chat.threadLeavesOut), an album's every part with its own.
         */
        fun thread(chat: Chat): Chat = when {
            !chat.loaded -> chat.copy(messages = chat.messages.filter { it.scheduledFor != null || (it.sourceId ?: it.id).startsWith(LOCAL_SEND) })
            chat.threadLeavesOut.isEmpty() -> chat
            else -> chat.copy(messages = chat.messages.filter { it.id.substringBefore(ALBUM_PART) !in chat.threadLeavesOut })
        }

        /** What a send on its way is drawn under until the server's copy takes its place (LiveInbox's newLocal). */
        const val LOCAL_SEND = "local:"

        /**
         * [copy] (null when none is kept) after a sync asked from [since]: the server's newest when it said reset, otherwise [copy] with what changed when it
         * is still at [since]. Null when the answer is no longer for it (the copy moved meanwhile, or is already past the answer).
         */
        fun syncedKept(copy: KeptConversation?, since: String?, result: HistorySyncResult): KeptConversation? {
            if (copy != null && WholeHistory.ahead(copy.revision, result.revision)) return null
            if (result.reset) return KeptConversation(result.messages.sortedWith(WholeHistory.order), null, result.moreOlder, revision = result.revision).capped()
            if (copy == null || since == null || copy.revision != since) return null
            return copy.copy(messages = WholeHistory.synced(copy.messages, copy.hasMore, result, WholeHistory.order), hasMore = WholeHistory.hasMore(copy.hasMore, result),
                revision = result.revision, ahead = emptyList()).capped()
        }

        /** [copy] with [change] in it, when it is at the change's start (WholeHistory.follows); null when it is not. */
        fun taking(copy: KeptConversation, change: HistoryChange): KeptConversation? {
            if (!WholeHistory.follows(copy.revision, change)) return null
            return copy.copy(messages = WholeHistory.applied(copy.messages, change.messages, change.removed, copy.hasMore, WholeHistory.order),
                revision = WholeHistory.after(copy.revision, change), ahead = aheadAfter(copy.ahead, change)).capped()
        }

        /** [ahead] with [id] marked past a copy of [messages]: not one the copy already holds from the server, which is in its place. Held or kept alike. */
        fun aheadWith(ahead: List<String>, messages: List<ChatMessage>, id: String): List<String> =
            if (id in ahead || messages.any { it.id == id }) ahead else ahead + id

        /** What of [ahead] is still past the copy once [change] is in it: the change brought the rest by their ids. */
        fun aheadAfter(ahead: List<String>, change: HistoryChange): List<String> =
            if (ahead.isEmpty()) ahead else change.messages.mapTo(HashSet()) { it.id }.let { taken -> ahead.filter { it !in taken } }

        /**
         * [copy] with [message] in its place (replacing one of the same id), marked ahead of the copy (KeptConversation.ahead). It keeps its revision,
         * trimmed or not, as every trim does: the next change from that revision brings the pushed message again by the same id.
         */
        fun withMessage(copy: KeptConversation, message: ChatMessage): KeptConversation =
            copy.copy(messages = (copy.messages.filter { it.id != message.id } + message).sortedWith(WholeHistory.order),
                ahead = aheadWith(copy.ahead, copy.messages, message.id)).capped()

        /**
         * A cached copy's messages for a reader with no thread copy (the car): those [shows] keeps, oldest first, with the list's newest [line] after them
         * when the copy was kept before it came.
         */
        fun keptLines(kept: KeptConversation?, line: ChatMessage?, shows: (ChatMessage) -> Boolean): List<ChatMessage> =
            withRowLine(kept?.messages.orEmpty().filter(shows).sortedWith(WholeHistory.order), line)

        /**
         * [messages] (oldest first) with the list's newest [line] after them when it is newer than the last of them, by [WholeHistory.order]; [messages]
         * itself when it is not. The row's line is the server's copy's newest message, so it is a message the sync brings by the same id, not the
         * service's own wording: a line of the service's own (a stand-in, a reaction's words) is never drawn as a message.
         */
        fun withRowLine(messages: List<ChatMessage>, line: ChatMessage?): List<ChatMessage> {
            if (line == null || StandIns.isStandIn(line.id) || messages.any { it.id == line.id }) return messages
            val last = messages.lastOrNull() ?: return listOf(line)
            return if (WholeHistory.order.compare(line, last) > 0) messages + line else messages
        }
    }
}

/**
 * The one rule for a cached copy: at most [ThreadCopy.KEPT_MESSAGES] of its newest messages. A longer one loses its older part, which it reads again from the
 * server from its own oldest, and no longer knows where its next older page starts.
 */
internal fun KeptConversation.capped(): KeptConversation {
    val trim = messages.size > ThreadCopy.KEPT_MESSAGES
    if (!trim && !trimmed) return this
    val kept = if (trim) messages.takeLast(ThreadCopy.KEPT_MESSAGES) else messages
    // Marked ahead only while it holds them (a pushed message is its newest, so a trim leaves it).
    val stillAhead = if (trim && ahead.isNotEmpty()) kept.mapTo(HashSet()) { it.id }.let { ids -> ahead.filter { it in ids } } else ahead
    return copy(messages = kept, oldestCursor = null, hasMore = hasMore || trim, trimmed = true, ahead = stillAhead)
}
