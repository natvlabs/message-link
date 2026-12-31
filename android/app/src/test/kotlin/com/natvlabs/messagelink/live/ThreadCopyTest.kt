package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.HistoryChange
import com.natvlabs.messagelink.protocol.HistoryOlderResult
import com.natvlabs.messagelink.protocol.HistorySyncResult
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Runnable
import kotlinx.coroutines.async
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import java.time.Instant
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.coroutines.CoroutineContext

// The phone's copies of a conversation (ThreadCopy, docs/GLOSSARY.md): the cached copy's one rule, without a server.
class ThreadCopyTest {
    private fun m(id: String, minute: Long, chat: String = "c") = ChatMessage(id = id, chatId = chat, timestamp = Instant.ofEpochSecond(minute * 60), text = id)
    private fun many(count: Int) = (1..count).map { m("m$it", it.toLong()) }

    @Test
    fun aCachedCopyHoldsOnlyItsNewestMessages() {
        val kept = KeptConversation(many(ThreadCopy.KEPT_MESSAGES + 5), oldestCursor = "x", hasMore = false, revision = "e.1").capped()
        assertEquals(ThreadCopy.KEPT_MESSAGES, kept.messages.size)
        assertEquals("m6", kept.messages.first().id)
        assertTrue(kept.hasMore && kept.trimmed)
        assertNull(kept.oldestCursor)
        assertEquals("e.1", kept.revision)
    }

    @Test
    fun aShortCopyIsKeptAsItIs() {
        val kept = KeptConversation(many(3), oldestCursor = "x", revision = "e.1")
        assertSame(kept, kept.capped())
    }

    @Test
    fun aCachedCopyTakesOnlyAChangeAtItsStart() {
        val kept = KeptConversation(listOf(m("a", 1), m("b", 2)), revision = "e.4")
        val next = ThreadCopy.taking(kept, HistoryChange("c", from = "e.3", to = "e.6", messages = listOf(m("c", 3)), removed = listOf("a")))!!
        assertEquals(listOf("b", "c"), next.messages.map { it.id })
        assertEquals("e.6", next.revision)
        assertNull(ThreadCopy.taking(kept, HistoryChange("c", from = "e.5", to = "e.6", messages = listOf(m("c", 3)))))
        assertNull(ThreadCopy.taking(kept, HistoryChange("c", from = "f.1", to = "f.2", messages = listOf(m("c", 3)))))
    }

    @Test
    fun aChangeThatOverfillsACachedCopyTrimsIt() {
        val kept = KeptConversation(many(ThreadCopy.KEPT_MESSAGES), revision = "e.1")
        val next = ThreadCopy.taking(kept, HistoryChange("c", from = "e.1", to = "e.2", messages = listOf(m("new", 5_000))))!!
        assertEquals(ThreadCopy.KEPT_MESSAGES, next.messages.size)
        assertEquals("new", next.messages.last().id)
        assertTrue(next.trimmed && next.hasMore)
        assertEquals("e.2", next.revision)
    }

    @Test
    fun aPushedMessageReplacesItsIdInOrder() {
        val kept = KeptConversation(listOf(m("a", 1), m("b", 3)), revision = "e.1")
        val next = ThreadCopy.withMessage(kept, m("p", 2))
        assertEquals(listOf("a", "p", "b"), next.messages.map { it.id })
        assertEquals("e.1", next.revision)
        val again = ThreadCopy.withMessage(next, m("p", 2).copy(text = "edited"))
        assertEquals(listOf("a", "p", "b"), again.messages.map { it.id })
        assertEquals("edited", again.messages[1].text)
    }

    @Test
    fun aPushThatTrimsACachedCopyKeepsItsRevision() {
        val next = ThreadCopy.withMessage(KeptConversation(many(ThreadCopy.KEPT_MESSAGES), revision = "e.1"), m("p", 5_000))
        assertEquals(ThreadCopy.KEPT_MESSAGES, next.messages.size)
        assertEquals("p", next.messages.last().id)
        assertTrue(next.trimmed && next.hasMore)
        assertEquals("e.1", next.revision)
    }

    @Test
    fun theCarDrawsACachedCopyWithTheListsNewerLine() {
        val kept = KeptConversation(listOf(m("a", 1), m("b", 2)))
        assertEquals(listOf("a", "b", "line"), ThreadCopy.keptLines(kept, m("line", 3)) { true }.map { it.id })
        assertEquals(listOf("a", "b"), ThreadCopy.keptLines(kept, m("b", 2)) { true }.map { it.id })
        assertEquals(listOf("a", "b"), ThreadCopy.keptLines(kept, m("old", 0)) { true }.map { it.id })
        assertEquals(listOf("line"), ThreadCopy.keptLines(null, m("line", 3)) { true }.map { it.id })
        assertFalse(ThreadCopy.keptLines(kept, null) { it.id != "a" }.any { it.id == "a" })
        // The thread's own rule (withRowLine): never a stand-in, and at the same minute only a line after the last by sort key.
        assertEquals(listOf("a", "b"), ThreadCopy.keptLines(kept, m("google-direct:preview:c", 3)) { true }.map { it.id })
        val sorted = KeptConversation(listOf(m("a", 1), m("b", 2).copy(sortKey = "5")))
        assertEquals(listOf("a", "b"), ThreadCopy.keptLines(sorted, m("line", 2).copy(sortKey = "4")) { true }.map { it.id })
        assertEquals(listOf("a", "b", "line"), ThreadCopy.keptLines(sorted, m("line", 2).copy(sortKey = "6")) { true }.map { it.id })
    }

    // ---- Holding, opening and drawing a thread, on a clock of its own ----

    /** Read again, an answer is in its copy before the next event here: a change that follows it finds it, and nothing is asked twice. */
    @Test
    fun aPageReadAgainIsTakenWithoutLeavingTheThread() = runBlocking {
        val elsewhere = ArrayDeque<Runnable>()
        val busy = object : CoroutineDispatcher() { override fun dispatch(context: CoroutineContext, block: Runnable) { elsewhere += block } }
        val copies = ThreadCopy(null, this, {}, { true }, { _, _ -> HistorySyncResult("e.5", reset = true, messages = listOf(m("a", 1))) }, busy)
        val read = launch(Dispatchers.Unconfined) { copies.readAgain("c") }
        val held = copies.messagesOf("c")?.map { it.id }
        // Whatever was sent to another thread is run before the checks, so a read that waits there fails them rather than never ending.
        while (elsewhere.isNotEmpty()) elsewhere.removeFirst().run()
        read.join()
        assertEquals("taken at once", listOf("a"), held)
        assertFalse("behind", copies.changed(HistoryChange("c", from = "e.5", to = "e.6", messages = listOf(m("b", 2)))))
        assertEquals(listOf("a", "b"), copies.messagesOf("c")!!.map { it.id })
    }

    private class Memory : InboxMemory {
        val visits = mutableListOf<List<String>>()
        override fun openedConversations(ids: List<String>) { visits += ids }
        override fun readHead(): Remembered? = null
        override fun read(): Remembered? = null
        override fun write(remembered: Remembered) {}
        override fun forget() {}
        val conversations = HashMap<String, KeptConversation>()
        override fun readConversation(chatId: String) = conversations[chatId]
        override fun writeConversation(chatId: String, kept: KeptConversation) { conversations[chatId] = kept }
        override fun deleteConversation(chatId: String) { conversations -= chatId }
        override fun missingConversations(ids: List<String>) = ids.filterNot { it in conversations }
    }

    private var now = 0L
    private var online = true
    /** What the server answers for each member's page, in turn: null, or none left, for one that does not come. */
    private val answers = HashMap<String, ArrayDeque<HistorySyncResult?>>()
    /** Each page asked for, as "member@revision", or "member" for its newest. */
    private val asked = ArrayList<String>()
    /** While set, no page is answered until it completes. */
    private var holding: CompletableDeferred<Unit>? = null
    private fun answer(member: String, result: HistorySyncResult?) { answers.getOrPut(member) { ArrayDeque() }.add(result) }

    // Writes the cached copies as they are asked for, on the test's own thread.
    private fun copies(memory: InboxMemory? = Memory()) = ThreadCopy(memory, CoroutineScope(Dispatchers.Unconfined), {}, { online }, { member, since ->
        asked += if (since == null) member else "$member@$since"
        holding?.await()
        answers[member]?.removeFirstOrNull()
    }, Dispatchers.Unconfined) { now }

    // [members] as the list shows them: one conversation, or a merge.
    private fun shown(vararg members: String, folded: Set<String> = emptySet()) =
        ThreadCopy.Conversation(members.singleOrNull() ?: "merged:x", members.toList(), folded)
    // [conversation] opened to the end, [drawn] looking at what it draws before its pages are asked for.
    private suspend fun ThreadCopy.opened(conversation: ThreadCopy.Conversation, drawn: (kept: Boolean) -> Unit = {}) =
        open(conversation).load({ kept, _ -> drawn(kept) }, {})
    // The server's [result] read into [member]'s copy.
    private fun ThreadCopy.synced(member: String, result: HistorySyncResult) = runBlocking { answer(member, result); assertSame(result, readAgain(member)) }
    // A connection came with nothing on screen: every copy held is behind it.
    private fun ThreadCopy.allBehind() = runBlocking { connectionChanged(); reconnect(null) }
    // What a thread draws once the phone is [connected], or not.
    private fun ThreadCopy.draw(chats: List<ChatSummary>, merge: MergedConversation?, connected: Boolean, callPreview: (String) -> ChatMessage?): ThreadCopy.Drawn {
        online = connected
        return draw(chats, merge, callPreview)
    }
    private fun row(id: String, line: ChatMessage?) = ChatSummary(id = id, preview = line)
    private fun merged(chats: List<ChatSummary>) = MergedConversation.of(MergeRow(members = chats), chats.associateBy { it.id })
    private fun ThreadCopy.Drawn.ids() = messages.map { it.id }

    // What the open thread of [chats] draws, by id ([ThreadCopy.thread] over what [draw] says).
    private fun ThreadCopy.Drawn.thread() = ThreadCopy.thread(Chat("c", "Sample", emptyList(), emptyList(),
        messages = messages.map { Message(it.id, false, null, Service.Messenger, null, Body.Text(it.id), java.time.Instant.parse("2026-12-01T12:00:00Z")) },
        threadLeavesOut = leftOut, loaded = loaded)).messages.map { it.id }

    /**
     * A conversation whose cached copy is behind opens with that copy whole, without the list's newest line while connected; the page then brings the
     * messages it lacks at the bottom, the line with them, and nothing above.
     */
    @Test
    fun aCopyBehindDrawsWholeAndThePageComesAtTheBottom() = runBlocking {
        val memory = Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1), m("b", 2)), revision = "e.1") }
        val copies = copies(memory)
        val line = m("line", 10)
        // The page: the messages before the line, and the line, together after the copy.
        answer("c", HistorySyncResult("e.3", messages = listOf(m("x", 9), line)))
        copies.opened(shown("c")) { keptOnPhone ->
            assertTrue(keptOnPhone)
            val kept = copies.draw(listOf(row("c", line)), merge = null, connected = true) { null }
            assertEquals("the row keeps its line", listOf("a", "b", "line"), kept.ids())
            assertEquals("the thread draws the copy alone", listOf("a", "b"), kept.thread())
            assertTrue(kept.loaded && !kept.fresh)
        }
        assertEquals("only what changed since the copy", listOf("c@e.1"), asked)
        val read = copies.draw(listOf(row("c", line)), merge = null, connected = true) { null }
        assertEquals(listOf("a", "b", "x", "line"), read.thread())
        assertTrue(read.leftOut.isEmpty() && read.loaded && read.fresh)
        assertEquals("kept at its new revision", "e.3", memory.conversations["c"]!!.revision)
    }

    /** Not connected, no page is coming: the copy draws with the list's newer line after it at once, and stays not read. */
    @Test
    fun notConnectedTheLineIsDrawnAtOnce() = runBlocking {
        val copies = copies(Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1)), revision = "e.1") })
        online = false
        var draws = 0
        copies.opened(shown("c")) {
            draws++
            val drawn = copies.draw(listOf(row("c", m("line", 10))), merge = null, connected = false) { null }
            assertEquals(listOf("a", "line"), drawn.thread())
            assertFalse("still not read", drawn.fresh)
        }
        assertEquals(1, draws)
    }

    /** With nothing kept on the phone, the thread draws nothing until the page comes, connected or not: never the list's newest alone. */
    @Test
    fun withNothingKeptTheThreadWaitsForItsPage() = runBlocking {
        val copies = copies(Memory())
        val chats = listOf(row("c", m("line", 10)))
        answer("c", HistorySyncResult("e.1", messages = listOf(m("a", 1), m("line", 10))))
        copies.opened(shown("c")) { kept ->
            assertFalse(kept)
            for (connected in listOf(false, true)) {
                val waiting = copies.draw(chats, merge = null, connected) { null }
                assertEquals("the row keeps its line", listOf("line"), waiting.ids())
                assertFalse(waiting.loaded)
                assertEquals("connected=$connected", emptyList<String>(), waiting.thread())
            }
        }
        assertEquals("its newest", listOf("c"), asked)
        assertEquals("then whole at once", listOf("a", "line"), copies.draw(chats, merge = null, connected = true) { null }.thread())
        // On screen again, it has nothing to read.
        copies.opened(shown("c"))
        assertEquals(1, asked.size)
    }

    /**
     * A page that failed while connected says so, with nothing kept and with a copy behind the server alike, but not while the phone is away (the
     * connection reads it again) or while it is being read once more; the page coming ends it.
     */
    @Test
    fun aFailedPageSaysSoUntilAPageComes() = runBlocking {
        val copies = copies(Memory().apply { conversations["kept"] = KeptConversation(listOf(m("a", 1, "kept")), revision = "e.1") })
        val empty = listOf(row("c", m("line", 10)))
        val behind = listOf(row("kept", m("newer", 10, "kept")))
        copies.opened(shown("c")) { assertFalse("nothing failed yet", copies.draw(empty, merge = null, connected = true) { null }.failed) }
        copies.opened(shown("kept"))
        assertTrue("nothing kept", copies.draw(empty, merge = null, connected = true) { null }.failed)
        assertTrue("a copy behind", copies.draw(behind, merge = null, connected = true) { null }.failed)
        assertFalse("not while away", copies.draw(empty, merge = null, connected = false) { null }.failed)
        online = true
        asked.clear()
        // Try again: asked once more, and only for what failed.
        var drawnAgain = 0
        suspend fun again() = copies.retry(shown("c", "other")) {
            drawnAgain++
            assertFalse("not while read again", copies.draw(empty, merge = null, connected = true) { null }.failed)
        }
        assertEquals("it did not come", listOf(null), again())
        assertTrue("failed again", copies.draw(empty, merge = null, connected = true) { null }.failed)
        val page = HistorySyncResult("e.1", messages = listOf(m("a", 1), m("line", 10)))
        answer("c", page)
        assertEquals("a second tap asks again", listOf(page), again())
        assertEquals(listOf("c", "c"), asked)
        assertFalse("its page came", copies.draw(empty, merge = null, connected = true) { null }.failed)
        assertNull("another read fails after it", copies.readAgain("c"))
        assertFalse("a read that failed after another brought it", copies.draw(empty, merge = null, connected = true) { null }.failed)
        assertEquals("nothing left to ask for", emptyList<HistorySyncResult?>(), again())
        assertEquals("nor to draw", 2, drawnAgain)
        copies.synced("kept", HistorySyncResult("e.2", messages = listOf(m("newer", 10, "kept"))))
        assertFalse(copies.draw(behind, merge = null, connected = true) { null }.failed)
    }

    /** A page that did not come because the phone is not connected is no failure: the connection reads it. */
    @Test
    fun aPageMissedWhileNotConnectedIsNoFailure() = runBlocking {
        val copies = copies()
        online = false
        assertEquals(listOf(null), copies.opened(shown("c")))
        assertFalse(copies.draw(listOf(row("c", m("line", 10))), merge = null, connected = true) { null }.failed)
        val page = HistorySyncResult("e.1", messages = listOf(m("line", 10)))
        answer("c", page)
        val back = copies.reconnect(shown("c"))
        assertTrue(back.brought)
        assertEquals(listOf("c"), back.redraw)
        assertTrue(copies.draw(listOf(row("c", m("line", 10))), merge = null, connected = true) { null }.fresh)
    }

    /** A send on its way or a scheduled message is drawn in a thread waiting for its page: they are this phone's, not the page's. */
    @Test
    fun aWaitingThreadDrawsOnlyWhatThisPhoneSends() {
        fun message(id: String) = Message(id, true, null, Service.Messenger, null, Body.Text(id), java.time.Instant.parse("2026-12-01T12:00:00Z"))
        val later = message("s1").copy(scheduledFor = java.time.LocalDateTime.of(2026, 12, 2, 9, 0))
        val chat = Chat("c", "Sample", emptyList(), emptyList(), messages = listOf(message("line"), message(ThreadCopy.LOCAL_SEND + "1"), later), loaded = false)
        assertEquals(listOf(ThreadCopy.LOCAL_SEND + "1", "s1"), ThreadCopy.thread(chat).messages.map { it.id })
    }

    /**
     * A message a push put in past the copy's revision (the app away from the server) is left out while connected until the sync fills the gap before it,
     * and drawn when not connected; the same once it is kept on the phone and opened again.
     */
    @Test
    fun aPushedMessagePastTheCopyWaitsForTheSyncWhileConnected() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("a", 1))))
        copies.pushed("c", m("p", 10))
        val chats = listOf(row("c", m("p", 10)))
        assertEquals(listOf("a"), copies.draw(chats, merge = null, connected = true) { null }.thread())
        assertEquals(listOf("a", "p"), copies.draw(chats, merge = null, connected = false) { null }.thread())
        // Kept on the phone with the mark, and read back with it.
        copies.keepAll()
        copies.forget("c")
        assertEquals(listOf("p"), memory.conversations["c"]!!.ahead)
        copies.warm(shown("c"))
        assertEquals(listOf("a"), copies.draw(chats, merge = null, connected = true) { null }.thread())
        // The sync brings what came before it, and it with them.
        copies.synced("c", HistorySyncResult("e.3", messages = listOf(m("b", 5), m("p", 10))))
        assertEquals(listOf("a", "b", "p"), copies.draw(chats, merge = null, connected = true) { null }.thread())
        assertEquals(emptyList<String>(), memory.conversations["c"]!!.ahead)
    }

    /** A push into a copy kept on the phone marks it ahead; a change or sync that brings it takes the mark off. */
    @Test
    fun aKeptCopyMarksWhatAPushPutPastIt() {
        val kept = ThreadCopy.withMessage(KeptConversation(listOf(m("a", 1)), revision = "e.1"), m("p", 10))
        assertEquals(listOf("p"), kept.ahead)
        assertEquals(listOf("p"), ThreadCopy.withMessage(kept, m("p", 10)).ahead)
        assertEquals("one it already held from the server", listOf("p"), ThreadCopy.withMessage(kept, m("a", 1)).ahead)
        assertEquals("a change without it", listOf("p"), ThreadCopy.taking(kept, HistoryChange("c", from = "e.1", to = "e.2", messages = listOf(m("b", 2))))!!.ahead)
        assertEquals(emptyList<String>(), ThreadCopy.taking(kept, HistoryChange("c", from = "e.1", to = "e.2", messages = listOf(m("p", 10))))!!.ahead)
        assertEquals(emptyList<String>(), ThreadCopy.syncedKept(kept, "e.1", HistorySyncResult("e.4", messages = listOf(m("b", 2))))!!.ahead)
    }

    /** A message resolved live for a copy behind the server waits for its page while connected, as a push does; for a copy up to date it is drawn at once. */
    @Test
    fun aLiveMessageIntoACopyBehindWaitsForItsPage() = runBlocking {
        val copies = copies(Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1)), revision = "e.1") })
        copies.warm(shown("c"))
        copies.resolved("c", copies.handle("c"), m("new", 10))
        val chats = listOf(row("c", m("new", 10)))
        assertEquals(listOf("a"), copies.draw(chats, merge = null, connected = true) { null }.thread())
        copies.synced("c", HistorySyncResult("e.3", messages = listOf(m("b", 5), m("new", 10))))
        assertEquals(listOf("a", "b", "new"), copies.draw(chats, merge = null, connected = true) { null }.thread())
        copies.resolved("c", copies.handle("c"), m("next", 11))
        assertEquals(listOf("a", "b", "new", "next"), copies.draw(listOf(row("c", m("next", 11))), merge = null, connected = true) { null }.thread())
    }

    /** A merge member's pushed message is no part of what its copy holds: it still waits for the page that fills the gap before it. */
    @Test
    fun aPushedMessageDoesNotEndAMergesWait() = runBlocking {
        val copies = copies(Memory().apply { conversations["google"] = KeptConversation((10L..20L).map { m("g$it", it, "google") }, revision = "e.1") })
        copies.synced("messenger", HistorySyncResult("e.1", messages = (1L..50L).map { m("f$it", it, "messenger") }))
        copies.warm(shown("google"))
        copies.pushed("google", m("g40", 40, "google"))
        val chats = listOf(row("google", m("g40", 40, "google")), row("messenger", m("f50", 50, "messenger")))
        var loaded: Boolean? = null
        copies.opened(shown("google", "messenger")) { loaded = copies.draw(chats, merge = merged(chats), connected = true) { null }.loaded }
        assertEquals(false, loaded)
    }

    /** A merge whose member being read stops short of its newest waits whole while connected, rather than drawing the others back to that newest. */
    @Test
    fun aMergeWithAMemberShortOfItsNewestWaitsWhileConnected() = runBlocking {
        val copies = copies(Memory().apply { conversations["google"] = KeptConversation((10L..20L).map { m("g$it", it, "google") }, revision = "e.1") })
        copies.synced("messenger", HistorySyncResult("e.1", messages = (1L..30L).map { m("f$it", it, "messenger") }))
        val chats = listOf(row("google", m("g40", 40, "google")), row("messenger", m("f30", 30, "messenger")))
        fun loaded(connected: Boolean) = copies.draw(chats, merge = merged(chats), connected) { null }.loaded
        copies.opened(shown("google", "messenger")) {
            assertTrue("no page is coming", loaded(connected = false))
            assertFalse(loaded(connected = true))
        }
        assertTrue("the read is over, though its page did not come", loaded(connected = true))
    }

    // What the open thread of a merge of [chats] draws, by id: only as far back as it is drawn whole, as RowDrawing cuts it.
    private fun ThreadCopy.mergeThread(chats: List<ChatSummary>, connected: Boolean): List<String> {
        val drawn = draw(chats, merge = merged(chats), connected) { null }
        val shown = drawn.messages.filter { it.id !in drawn.leftOut && (drawn.from == null || !it.timestamp.isBefore(drawn.from)) }
        return if (drawn.loaded) shown.sortedWith(WholeHistory.order).map { it.id } else emptyList()
    }

    /**
     * A merge opened from a message's notification while not connected draws its copies whole with that message last, never that message alone, and
     * connecting changes nothing until the page comes. Where it sends is still judged by the member short of its newest (readBackTo).
     */
    @Test
    fun aMergeOpenedWhileNotConnectedDrawsWholeUntilItsPageComes() = runBlocking {
        val copies = copies()
        copies.synced("google", HistorySyncResult("e.1", messages = (10L..20L).map { m("g$it", it, "google") }, moreOlder = true))
        copies.synced("messenger", HistorySyncResult("e.1", messages = (5L..30L).map { m("f$it", it, "messenger") }, moreOlder = true))
        copies.allBehind()
        val members = listOf("google", "messenger")
        val pushed = m("g40", 40, "google")
        copies.pushed("google", pushed)
        val lines = mapOf("google" to pushed, "messenger" to m("f30", 30, "messenger"))
        val chats = members.map { row(it, lines[it]) }
        val whole = ((10L..20L).flatMap { listOf("f$it", "g$it") } + (21L..30L).map { "f$it" } + "g40")
        online = false
        val hold = CompletableDeferred<Unit>().also { holding = it }
        val opening = launch(Dispatchers.Unconfined) {
            copies.opened(shown("google", "messenger")) { assertEquals(whole, copies.mergeThread(chats, connected = false)) }
        }
        assertEquals("connected, its page not here yet", whole, copies.mergeThread(chats, connected = true))
        assertEquals("the route still waits for what is unread", pushed.timestamp, copies.readBackTo(members, { false }, lines::get))
        // One member's page, read for a change of its own, then both of the opening's: what was missing comes in, nothing drawn goes.
        holding = null
        copies.synced("messenger", HistorySyncResult("e.2"))
        assertEquals(whole, copies.mergeThread(chats, connected = true))
        answer("google", HistorySyncResult("e.2", messages = listOf(m("g35", 35, "google"), pushed)))
        answer("messenger", HistorySyncResult("e.2"))
        hold.complete(Unit)
        opening.join()
        assertEquals(whole.dropLast(1) + listOf("g35", "g40"), copies.mergeThread(chats, connected = true))
    }

    /** One conversation drawn with its pushed message while not connected keeps it when the connection comes, until its page does; a later visit does not. */
    @Test
    fun aPushedMessageDrawnWhileNotConnectedStaysUntilThePageComes() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("a", 1))))
        copies.allBehind()
        copies.pushed("c", m("p", 10))
        val chats = listOf(row("c", m("p", 10)))
        fun thread() = copies.draw(chats, merge = null, connected = true) { null }.thread()
        online = false
        val lost = CompletableDeferred<Unit>().also { holding = it }
        val opening = launch(Dispatchers.Unconfined) { copies.opened(shown("c")) }
        assertEquals("connected, its page not here yet", listOf("a", "p"), thread())
        // The read failed with the connection: the next one's page ends it, not the read's end.
        lost.complete(Unit)
        opening.join()
        assertEquals(listOf("a", "p"), thread())
        copies.close(shown("c"))
        answer("c", HistorySyncResult("e.3", messages = listOf(m("b", 5), m("p", 10))))
        copies.opened(shown("c")) { assertEquals("opened again while connected", listOf("a"), thread()) }
        assertEquals(listOf("a", "b", "p"), thread())
    }

    /** A thread on screen when the connection is lost draws what comes by push meanwhile, and keeps it when the connection is back, until its page comes. */
    @Test
    fun aThreadOpenAsTheConnectionIsLostKeepsAPushedMessage() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("a", 1))))
        copies.away(shown("c", "not-held"))
        // A push's own read of what came before, then another message by push.
        assertTrue(copies.readAhead("c", "e.1", HistorySyncResult("e.2", messages = listOf(m("a2", 2)))))
        copies.pushed("c", m("p", 10))
        val chats = listOf(row("c", m("p", 10)))
        assertEquals(listOf("a", "a2", "p"), copies.draw(chats, merge = null, connected = true) { null }.thread())
        copies.synced("c", HistorySyncResult("e.3", messages = listOf(m("b", 5), m("p", 10))))
        assertEquals(listOf("a", "a2", "b", "p"), copies.draw(chats, merge = null, connected = true) { null }.thread())
        // Its page came: the next one put in past it waits as ever.
        copies.pushed("c", m("q", 20))
        assertEquals(listOf("a", "a2", "b", "p"), copies.draw(listOf(row("c", m("q", 20))), merge = null, connected = true) { null }.thread())
    }

    /** A line of the service's own wording (a stand-in) is never drawn as a message, and one not newer than the copy is not drawn twice. */
    @Test
    fun aStaleCopyDrawsOnlyANewerLineOfTheServersOwn() = runBlocking {
        val copies = copies(Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1), m("b", 2)), revision = "e.1") })
        copies.warm(shown("c"))
        assertEquals(listOf("a", "b"), copies.draw(listOf(row("c", m("x:preview", 10))), merge = null, connected = true) { null }.ids())
        assertEquals(listOf("a", "b"), copies.draw(listOf(row("c", m("old", 0))), merge = null, connected = true) { null }.ids())
        assertEquals(listOf("a", "b"), copies.draw(listOf(row("c", m("b", 2))), merge = null, connected = true) { null }.ids())
    }

    @Test
    fun onlyInboxEvidenceStrictlyBeforeTheHeldRangeCanCoverAMissingMember() = runBlocking {
        val copies = copies()
        val page = (10L..12L).map { m("t$it", it, "text") }
        val held = row("text", page.last())
        val quiet = row("quiet", m("q", 8, "quiet")).copy(lastActivity = m("at", 9).timestamp)
        val call = row("call", m("rang", 11, "call")).copy(isCallHistory = true)
        fun draw(other: ChatSummary, listed: Boolean = true, text: ChatSummary = held): ThreadCopy.Drawn {
            val chats = listOf(text, other, call)
            val group = MergedConversation.of(MergeRow(members = chats), chats.filter { listed || it != other }.associateBy { it.id })
            return copies.draw(group.members, group, connected = false) { if (it == "call") call.preview else null }
        }
        copies.synced("text", HistorySyncResult("e.1", messages = page))
        assertFalse("a missing preview cannot supply the bound", draw(quiet).loaded)
        copies.synced("text", HistorySyncResult("e.2", reset = true, messages = page, moreOlder = true))
        assertTrue(draw(quiet).loaded && draw(quiet).provisional)
        assertEquals(page.first().timestamp, draw(quiet).from)
        assertFalse("saved snapshot", draw(quiet, listed = false).loaded)
        for (other in listOf(
            quiet.copy(preview = null), quiet.copy(lastActivity = null), quiet.copy(unreadCount = 1), quiet.copy(isMarkedUnread = true),
            quiet.copy(preview = m("quiet:preview", 8, "quiet")), quiet.copy(preview = m("local:q", 8, "quiet")),
            quiet.copy(preview = m("q", 8, "another")), quiet.copy(preview = m("q", 0, "quiet")),
            quiet.copy(preview = m("q", 8, "quiet").copy(isHidden = true)),
            quiet.copy(preview = m("q", 8, "quiet").copy(isDeleted = true)),
            quiet.copy(preview = m("q", 10, "quiet")), quiet.copy(preview = m("q", 11, "quiet")),
            quiet.copy(lastActivity = page.first().timestamp), quiet.copy(lastActivity = page.last().timestamp),
        )) assertFalse(draw(other).let { it.loaded || it.provisional })
        copies.synced("text", HistorySyncResult("e.3", reset = true, messages = listOf(m("text:preview", 10, "text"), page.last()), moreOlder = true))
        assertFalse("a stand-in cannot establish the edge", draw(quiet).loaded)
        copies.synced("text", HistorySyncResult("e.4", reset = true, messages = page, moreOlder = true))
        copies.allBehind()
        assertFalse(draw(quiet, text = row("text", m("new", 14, "text"))).loaded)
        copies.pushed("text", m("push", 14, "text"))
        assertFalse(draw(quiet).loaded)
    }

    @Test
    fun aPartialRangeStaysThroughReconnectFailureAndRetry() = runBlocking {
        val copies = copies()
        val page = (10L..12L).map { m("t$it", it, "text") }
        val quiet = m("q", 8, "quiet")
        val rows = listOf(row("text", page.last()), row("quiet", quiet).copy(lastActivity = quiet.timestamp))
        val group = merged(rows)
        val merge = shown("text", "quiet")
        fun draw(connected: Boolean) = copies.draw(rows, group, connected) { null }
        copies.synced("text", HistorySyncResult("e.1", messages = page, moreOlder = true))
        asked.clear()
        online = false
        val hold = CompletableDeferred<Unit>().also { holding = it }
        val opening = launch(Dispatchers.Unconfined) { copies.opened(merge) { assertTrue(draw(false).loaded) } }
        assertTrue(draw(true).loaded)
        hold.complete(Unit)
        opening.join()
        val failed = draw(true)
        assertTrue(failed.loaded && failed.failed && !failed.fresh && !failed.olderAvailable)
        holding = null
        answer("quiet", HistorySyncResult("e.1", messages = listOf(quiet)))
        copies.retry(merge) { assertTrue(draw(true).loaded && !draw(true).failed) }
        assertEquals("only the one with no page", listOf("quiet", "quiet"), asked)
        val synced = draw(true)
        assertTrue(synced.loaded && synced.fresh && synced.olderAvailable && !synced.failed && !synced.provisional)
        assertEquals(page.map { it.id }, copies.mergeThread(rows, connected = true))
    }

    /** A call record a merge draws from its preview is never read, held or waited for, even one read when it stood alone; the others are read as ever. */
    @Test
    fun aFoldedCallIsNeitherReadNorWaitedFor() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        val rang = m("rang", 3, "call")
        copies.synced("call", HistorySyncResult("e.1", messages = listOf(rang)))
        copies.allBehind()
        asked.clear()
        val merge = shown("text", "call", folded = setOf("call"))
        val chats = listOf(row("text", m("t2", 2)), ChatSummary(id = "call", preview = rang, isCallHistory = true))
        fun drawn() = copies.draw(chats, merged(chats), connected = true) { id -> if (id == "call") rang else null }
        answer("text", HistorySyncResult("e.1", messages = listOf(m("t1", 1), m("t2", 2))))
        copies.opened(merge) {
            assertFalse("the text's page is awaited", drawn().loaded)
            assertEquals(listOf("text"), copies.missing(merge))
        }
        assertEquals(listOf("text"), asked)
        assertTrue(drawn().loaded && drawn().fresh)
        assertEquals(listOf("t1", "t2", "rang"), drawn().ids())
        assertFalse(copies.holds("call"))
        assertEquals("nor counted as opened", listOf(listOf("text")), memory.visits)
        copies.connectionChanged()
        copies.reconnect(merge)
        assertEquals("nor read at a connection", listOf("text", "text@e.1"), asked)
    }

    @Test
    fun restoringAMergeLoadsOnlyItsAddedHistoriesEvenDuringReconnect() = runBlocking {
        val memory = Memory().apply { conversations["voice"] = KeptConversation(listOf(m("v", 1, "voice")), revision = "e.1") }
        val copies = copies(memory)
        answer("google", HistorySyncResult("e.1", messages = listOf(m("g", 2, "google"))))
        val visit = copies.open(shown("google", "call", folded = setOf("call")))
        visit.load({ _, _ -> }, {})
        val full = shown("google", "call", "voice", "older-call", folded = setOf("call", "older-call"))
        holding = CompletableDeferred()
        answer("voice", HistorySyncResult("e.2"))
        var drew = false
        val added = launch(Dispatchers.Unconfined) { visit.loadAdded(full) { drew = copies.holds("voice") } }
        assertTrue("the cached texts draw before the server answers", drew)
        assertTrue(copies.reconnect(full).redraw.isEmpty())
        holding!!.complete(Unit)
        added.join()
        assertEquals(listOf("google", "voice@e.1"), asked)
        assertEquals(listOf(listOf("google"), listOf("voice")), memory.visits)
        assertFalse(copies.isStale("voice"))
    }

    @Test
    fun anOldVisitCannotLoadTheNextVisitsRestoredPages() = runBlocking {
        val copies = copies()
        val initial = shown("google", "call", folded = setOf("call"))
        val old = copies.open(initial)
        copies.close(initial)
        copies.open(initial)
        val full = shown("google", "call", "voice", folded = setOf("call"))
        assertTrue(old.loadAdded(full) { error("the first visit ended") }.isEmpty())
        assertTrue(asked.isEmpty())
    }

    @Test
    fun restoringAMergeDoesNotRetryAnEarlierFailure() = runBlocking {
        val copies = copies()
        val visit = copies.open(shown("google", "call", folded = setOf("call")))
        visit.load({ _, _ -> }, {})
        val full = shown("google", "call", "voice", folded = setOf("call"))
        visit.loadAdded(full) {}
        assertEquals(listOf("google", "voice"), asked)
        val rows = listOf(row("google", null), row("voice", null))
        assertTrue("Try again remains available", copies.draw(rows, merged(rows), true) { null }.failed)
    }

    /** An opening cut short while its page is on the way leaves nothing marked as being read: the next connection reads what never came. */
    @Test
    fun anOpeningCutShortLeavesItsPagesToTheNextConnection() = runBlocking {
        val copies = copies()
        val merge = shown("google", "messenger")
        holding = CompletableDeferred()
        val opening = launch(Dispatchers.Unconfined) { copies.opened(merge) }
        assertEquals("on their way", emptyList<String>(), copies.owed(merge))
        assertTrue("so a connection reads neither beside it", copies.reconnect(merge).redraw.isEmpty())
        assertEquals(listOf("google", "messenger"), asked)
        opening.cancel()
        opening.join()
        assertEquals(listOf("google", "messenger"), copies.owed(merge))
        holding = null
        for (id in merge.members) answer(id, HistorySyncResult("e.1", messages = listOf(m("$id-a", 1, id))))
        assertTrue(copies.reconnect(merge).brought)
        assertEquals(emptyList<String>(), copies.missing(merge))
    }

    /**
     * At a connection the conversation on screen is read from its copies, each member once a connection unless it fell behind since; the others held wait until
     * they are opened. What to draw again is the one on screen and each row that went behind, and only something new in it is to be read.
     */
    @Test
    fun aConnectionReadsWhatIsOnScreenAndLeavesTheRestUntilOpened() = runBlocking {
        val copies = copies()
        for (id in listOf("google", "messenger", "closed")) copies.synced(id, HistorySyncResult("e.1", messages = listOf(m("$id-a", 1, id))))
        val merge = shown("google", "messenger")
        asked.clear()
        val sameConnection = copies.reconnect(merge)
        assertEquals("read on this connection already", emptyList<String>(), asked)
        assertEquals("the closed one went behind", listOf("closed"), sameConnection.redraw)
        assertFalse(sameConnection.brought)
        copies.connectionChanged()
        answer("google", HistorySyncResult("e.1"))
        // Messenger's does not come: that member is behind now, and says so.
        val next = copies.reconnect(merge)
        assertEquals(setOf("google@e.1", "messenger@e.1"), asked.toSet())
        assertEquals(listOf("merged:x", "messenger"), next.redraw)
        assertFalse("nothing new", next.brought)
        assertTrue(copies.isStale("messenger") && !copies.isStale("google"))
        // Behind a change, one already read on this connection is read again.
        assertTrue(copies.changed(HistoryChange("google", from = "e.5", to = "e.6", messages = listOf(m("google-c", 3, "google")))))
        asked.clear()
        answer("google", HistorySyncResult("e.6", messages = listOf(m("google-b", 2, "google"), m("google-c", 3, "google"))))
        answer("messenger", HistorySyncResult("e.1"))
        val behind = copies.reconnect(merge)
        assertEquals(setOf("google@e.1", "messenger@e.1"), asked.toSet())
        assertTrue("something new", behind.brought)
        assertEquals(listOf("merged:x"), behind.redraw)
        asked.clear()
        answer("closed", HistorySyncResult("e.1"))
        copies.opened(shown("closed"))
        assertEquals("read when opened", listOf("closed@e.1"), asked)
    }

    /** The diary is told how long ago a conversation began opening and how its pages went, for the visit on screen. */
    @Test
    fun aVisitSaysHowItsPagesWent() = runBlocking {
        val copies = copies()
        val c = shown("c")
        now = 100
        assertEquals("not open", -1L to "not_yet", copies.sinceOpened("c") to copies.pageOf("c"))
        now = 140
        copies.opened(c) { now = 150; assertEquals(10L to "not_yet", copies.sinceOpened("c") to copies.pageOf("c")) }
        assertEquals("failed", copies.pageOf("c"))
        answer("c", HistorySyncResult("e.1", messages = listOf(m("a", 1))))
        copies.opened(c)
        assertEquals("came", copies.pageOf("c"))
        copies.opened(c)
        assertEquals("nothing to read", "none", copies.pageOf("c"))
        copies.close(c)
        assertEquals(-1L, copies.sinceOpened("c"))
    }

    /** A copy kept by an older app, with no revision, cannot take a change in place: it is read whole again when next opened. */
    @Test
    fun aCopyWithNoRevisionIsReadWholeAgain() = runBlocking {
        val copies = copies()
        copies.synced("old", HistorySyncResult("e.1", messages = listOf(m("a", 1, "old"))))
        assertFalse(copies.cannotFollow("old") || copies.cannotFollow("not-held"))
        copies.differs("old", "e.1")
        assertTrue(copies.cannotFollow("old"))
        copies.opened(shown("old"))
        assertEquals(listOf("old", "old"), asked)
    }

    /** A row that left the list takes its copy with it, but for one on screen, which stays drawn until left. */
    @Test
    fun aConversationThatLeftTheListStaysWhileOnScreen() {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("a", 1))))
        copies.unlisted("c", onScreen = true)
        assertTrue(copies.holds("c"))
        copies.unlisted("c", onScreen = false)
        assertFalse(copies.holds("c") || copies.isStale("c"))
    }

    /** What the phone kept of a conversation goes with it: one that comes back under the same id begins with nothing of the old one. */
    @Test
    fun aConversationThatLeftTheListLeavesThePhoneToo() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        copies.synced("held", HistorySyncResult("e.1", messages = listOf(m("a", 1, "held"))))
        memory.conversations["closed"] = KeptConversation(listOf(m("b", 1, "closed")), revision = "e.1")
        assertEquals(setOf("held", "closed"), memory.conversations.keys.toSet())
        copies.unlisted("held", onScreen = false)
        copies.unlisted("closed", onScreen = false)
        assertEquals(emptySet<String>(), memory.conversations.keys.toSet())
        for (id in listOf("held", "closed")) copies.pushed(id, m("new", 9, id))
        assertEquals("no old copy to add to", emptySet<String>(), memory.conversations.keys.toSet())
    }

    /** A copy still waiting for the phone's storage when its conversation goes is not written after it. */
    @Test
    fun aCopyWaitingToBeKeptGoesWithItsConversation() = runBlocking {
        val memory = Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1)), revision = "e.1") }
        val waiting = ArrayDeque<Runnable>()
        val storage = object : CoroutineDispatcher() { override fun dispatch(context: CoroutineContext, block: Runnable) { waiting += block } }
        val copies = ThreadCopy(memory, CoroutineScope(storage), {}, { true }, { _, _ -> HistorySyncResult("e.2", reset = true, messages = listOf(m("b", 2))) }, storage)
        copies.readAgain("c")
        copies.unlisted("c", onScreen = false)
        while (waiting.isNotEmpty()) waiting.removeFirst().run()
        assertEquals(emptySet<String>(), memory.conversations.keys.toSet())
    }

    /** One that goes while its cached copy is being read for a message to go into it is not put back by that message. */
    @Test
    fun aCopyBeingReadWhenItsConversationGoesIsNotPutBack() = runBlocking {
        val memory = Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1)), revision = "e.1") }
        lateinit var copies: ThreadCopy
        copies = copies(object : InboxMemory by memory {
            override fun readConversation(chatId: String) = memory.readConversation(chatId).also { copies.unlisted(chatId, onScreen = false) }
        })
        copies.pushed("c", m("b", 2))
        assertEquals(emptySet<String>(), memory.conversations.keys.toSet())
    }

    /** The server's answer for a conversation that went after it was asked is of the one that went: neither a push's read ahead nor the list's walk keeps it. */
    @Test
    fun aReadAheadAskedBeforeItsConversationWentIsNotKept() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        fun page(id: String) = HistorySyncResult("e.1", reset = true, messages = listOf(m("a", 1, id)))
        val since = copies.aheadSince("push")
        copies.unlisted("push", onScreen = false)
        assertFalse(copies.readAhead("push", since, page("push")))
        assertEquals(listOf("walk", "other"), copies.notKept(listOf("walk", "other")))
        copies.unlisted("walk", onScreen = false)
        assertFalse(copies.readAhead("walk", null, page("walk")))
        assertTrue("one still listed is", copies.readAhead("other", null, page("other")))
        assertEquals(setOf("other"), memory.conversations.keys.toSet())
        assertTrue("and one that came back, asked for since", copies.readAhead("push", copies.aheadSince("push"), page("push")))
        assertEquals(setOf("other", "push"), memory.conversations.keys.toSet())
    }

    /** Nor is the page of one on screen as it goes, which its thread still draws: nothing more is asked for it, and what is read with it is kept. */
    @Test
    fun aPageOnItsWayAsItsConversationGoesIsNotKept() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        for (id in listOf("goes", "stays")) answer(id, HistorySyncResult("e.1", reset = true, messages = listOf(m("a", 1, id))))
        val gate = CompletableDeferred<Unit>().also { holding = it }
        val opening = launch(Dispatchers.Unconfined) { copies.opened(shown("goes", "stays")) }
        assertEquals(listOf("goes", "stays"), asked)
        copies.unlisted("goes", onScreen = false)
        gate.complete(Unit)
        opening.join()
        copies.keepAll()
        assertEquals(setOf("stays"), memory.conversations.keys.toSet())
        copies.reconnect(shown("goes", "stays"))
        assertEquals("nothing asked again", listOf("goes", "stays"), asked)
        val again = CompletableDeferred<Unit>().also { holding = it }
        answer("stays", HistorySyncResult("e.2", messages = listOf(m("b", 2, "stays"))))
        val read = launch(Dispatchers.Unconfined) { copies.readAgain("stays") }
        copies.unlisted("stays", onScreen = false)
        again.complete(Unit)
        read.join()
        copies.keepAll()
        assertEquals(emptySet<String>(), memory.conversations.keys.toSet())
    }

    /** Nor its copy, on its way back from the phone for an opening. */
    @Test
    fun aCopyBeingReadBackAsItsConversationGoesIsNotHeld() = runBlocking {
        val memory = Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1)), revision = "e.1") }
        lateinit var copies: ThreadCopy
        copies = copies(object : InboxMemory by memory {
            override fun readConversation(chatId: String) = memory.readConversation(chatId).also { copies.unlisted(chatId, onScreen = false) }
        })
        assertEquals(emptyList<KeptConversation>(), copies.warm(shown("c")))
        assertFalse(copies.holds("c"))
    }

    /** Deleted while it is on screen it stays drawn, but is not put back on the phone as the app leaves; one the server still has is kept again. */
    @Test
    fun aConversationThatLeftTheListOnScreenIsNotKeptAgain() {
        val memory = Memory()
        val copies = copies(memory)
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("a", 1))))
        copies.unlisted("c", onScreen = true)
        assertTrue(copies.holds("c"))
        copies.edit("c") { it + m("b", 2) }
        copies.keepAll()
        assertEquals(emptySet<String>(), memory.conversations.keys.toSet())
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("d", 3))))
        assertEquals(listOf("a", "b", "d"), memory.conversations["c"]!!.messages.map { it.id })
    }

    /** A merge draws a call record from its preview, loaded without a read; a member not held draws the list's line and is not loaded. */
    @Test
    fun aMergeDrawsEachMemberAsItIsHeld() {
        val copies = copies()
        copies.synced("text", HistorySyncResult("e.1", messages = listOf(m("t1", 1), m("t2", 2)), moreOlder = true))
        val call = ChatSummary(id = "call", preview = m("rang", 3, "call"), isCallHistory = true)
        val chats = listOf(row("text", m("t2", 2)), call)
        val drawn = copies.draw(chats, merged(chats), connected = true) { id -> if (id == "call") m("rang", 3, "call") else null }
        assertEquals(listOf("t1", "t2", "rang"), drawn.ids())
        assertTrue("a call record is whole in its preview", drawn.loaded)
        assertFalse("but only in a merge", copies.draw(listOf(call), merge = null, connected = true) { m("rang", 3, "call") }.loaded)
        assertTrue(drawn.olderAvailable && drawn.fresh)
        val missing = listOf(row("text", null), row("other", m("o", 4)))
        assertFalse(copies.draw(missing, merged(missing), connected = true) { null }.loaded)
    }

    @Test
    fun aChangeAtTheCopysStartIsTakenAndKept() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("a", 1))))
        assertFalse(copies.changed(HistoryChange("c", from = "e.2", to = "e.3", messages = listOf(m("b", 2)))))
        assertEquals(listOf("a", "b"), copies.messagesOf("c")!!.map { it.id })
        assertEquals("e.3", memory.conversations["c"]!!.revision)
        // Already held: nothing again.
        assertFalse(copies.changed(HistoryChange("c", from = "e.1", to = "e.3", messages = listOf(m("old-edit", 2)))))
        assertEquals(listOf("a", "b"), copies.messagesOf("c")!!.map { it.id })
        assertFalse(copies.isStale("c"))
    }

    @Test
    fun aCopyBehindAChangeIsReadAgain() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("a", 1))))
        assertTrue(copies.changed(HistoryChange("c", from = "e.5", to = "e.6", messages = listOf(m("b", 2)))))
        assertTrue(copies.isStale("c"))
        assertFalse(copies.draw(listOf(row("c", null)), merge = null, connected = true) { null }.fresh)
        asked.clear()
        copies.opened(shown("c"))
        assertEquals("from its revision", listOf("c@e.2"), asked)
    }

    @Test
    fun aChangeToAConversationNotHeldGoesIntoItsCachedCopy() = runBlocking {
        val memory = Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1)), revision = "e.2") }
        val copies = copies(memory)
        assertFalse(copies.changed(HistoryChange("c", from = "e.2", to = "e.4", messages = listOf(m("b", 2)))))
        assertFalse(copies.holds("c"))
        assertEquals(listOf("a", "b"), memory.conversations["c"]!!.messages.map { it.id })
        assertEquals("e.4", memory.conversations["c"]!!.revision)
    }

    /** A sync's answer read before a change the copy took since is older than the copy: it would drop that arrival or put back an older edit. */
    @Test
    fun aSyncAnswerOlderThanTheCopyIsLeft() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("a", 1))))
        copies.changed(HistoryChange("c", from = "e.2", to = "e.5", messages = listOf(m("b", 2))))
        copies.synced("c", HistorySyncResult("e.3", reset = true, messages = listOf(m("a", 1))))
        assertEquals(listOf("a", "b"), copies.messagesOf("c")!!.map { it.id })
        assertEquals("e.5", copies.revisionOf("c"))
    }

    /** An empty copy asks for the newest, not for what changed since its revision. */
    @Test
    fun anEmptyCopySyncsFromNothing() {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.2"))
        assertNull(copies.revisionOf("c"))
    }

    /** Closed copies past the newest few go from memory, kept on the phone first; the one on screen and one with a send on its way stay. */
    @Test
    fun closedCopiesPastTheNewestFewAreLetGo() {
        val memory = Memory()
        val copies = copies(memory)
        val ids = (0..ThreadCopy.HELD_CLOSED + 2).map { "c$it" }
        for (id in ids) {
            copies.open(shown(id))
            copies.synced(id, HistorySyncResult("e.1", messages = listOf(m("$id-a", 1, id))))
        }
        // Changed here since it was last kept: kept again as it goes.
        copies.edit(ids[1]) { it + m("${ids[1]}-b", 2, ids[1]) }
        val going = copies.letGo(open = listOf(ids.last())) { it == ids.first() }
        assertEquals(listOf(ids[1]), going)
        assertFalse(copies.holds(ids[1]))
        assertTrue(copies.holds(ids.first()) && copies.holds(ids.last()))
        assertEquals("kept as it goes", listOf("${ids[1]}-a", "${ids[1]}-b"), memory.conversations[ids[1]]!!.messages.map { it.id })
        assertTrue("nothing more to let go", copies.letGo(open = listOf(ids.last())) { it == ids.first() }.isEmpty())
    }

    @Test
    fun withNothingKeptOnThePhoneNothingIsLetGo() {
        val copies = copies(memory = null)
        val ids = (0..ThreadCopy.HELD_CLOSED + 2).map { "c$it" }
        for (id in ids) { copies.open(shown(id)); copies.synced(id, HistorySyncResult("e.1", messages = listOf(m("$id-a", 1, id)))) }
        assertTrue(copies.letGo(emptyList()) { false }.isEmpty())
    }

    /** A copy the server found different is read again when next opened, unless it moved on since it was compared. */
    @Test
    fun aCopyThatDiffersIsReadAgainUnlessItMovedOn() {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("a", 1))))
        assertEquals(listOf("c"), copies.digests(64).map { it.chatId })
        assertFalse(copies.differs("c", "e.1"))
        assertTrue(copies.differs("c", "e.2"))
        assertTrue(copies.isStale("c"))
        assertTrue("only copies read since are compared", copies.digests(64).isEmpty())
    }

    /** A push's message goes into the copy held, or the one kept on the phone when none is held. */
    @Test
    fun aPushedMessageGoesWhereTheCopyIs() = runBlocking {
        val memory = Memory().apply { conversations["kept"] = KeptConversation(listOf(m("a", 1)), revision = "e.1") }
        val copies = copies(memory)
        copies.synced("held", HistorySyncResult("e.1", messages = listOf(m("h", 1, "held"))))
        copies.pushed("held", m("p", 2, "held"))
        copies.pushed("kept", m("q", 2))
        assertEquals(listOf("h", "p"), copies.messagesOf("held")!!.map { it.id })
        assertEquals(listOf("a", "q"), memory.conversations["kept"]!!.messages.map { it.id })
    }

    // ---- Older pages ----

    private class Older(val pages: Map<String, List<HistoryOlderResult>>) {
        val asked = ArrayList<Pair<String, String>>()
        private val next = HashMap<String, Int>()
        suspend fun read(member: String, oldest: ChatMessage): HistoryOlderResult {
            asked += member to oldest.id
            val i = next.merge(member, 1, Int::plus)!! - 1
            return pages[member]?.getOrNull(i) ?: throw java.io.IOException("no page")
        }
    }

    private suspend fun ThreadCopy.older(id: String, members: List<String>, older: Older, line: (String) -> ChatMessage? = { null }, drew: () -> Unit = {}) =
        loadOlder(id, members.size > 1, { members }, { false }, line, older::read, drew)

    @Test
    fun anOlderPageJoinsTheCopyAndIsKept() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3), m("d", 4)), moreOlder = true))
        val older = Older(mapOf("c" to listOf(HistoryOlderResult(listOf(m("a", 1), m("b", 2)), more = false))))
        var drawn = 0
        copies.older("c", listOf("c"), older) { drawn++ }
        assertEquals(listOf("c" to "c"), older.asked)
        assertEquals(listOf("a", "b", "c", "d"), copies.messagesOf("c")!!.map { it.id })
        assertEquals(listOf("a", "b", "c", "d"), memory.conversations["c"]!!.messages.map { it.id })
        assertFalse(copies.draw(listOf(row("c", null)), merge = null, connected = true) { null }.olderAvailable)
        assertEquals(1, drawn)
        // Read to its start: nothing more is asked.
        copies.older("c", listOf("c"), older)
        assertEquals(1, older.asked.size)
    }

    /** A copy read to its start, held or kept, reads on once the server says there is more after all, and says so on the phone's copy too. */
    @Test
    fun aWholeCopyReadsOnOnceTheServerKnowsOfMore() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        copies.synced("c", HistorySyncResult("e.1", reset = true, messages = listOf(m("c", 3), m("d", 4)), complete = true))
        assertFalse(copies.draw(listOf(row("c", null)), merge = null, connected = true) { null }.olderAvailable)
        copies.synced("c", HistorySyncResult("e.1", complete = false))
        assertTrue(copies.draw(listOf(row("c", null)), merge = null, connected = true) { null }.olderAvailable)
        assertTrue("the flag alone is kept", memory.conversations["c"]!!.hasMore)
        assertEquals(listOf("c", "d"), copies.messagesOf("c")!!.map { it.id })
        val older = Older(mapOf("c" to listOf(HistoryOlderResult(listOf(m("a", 1), m("b", 2)), more = false, complete = true))))
        copies.older("c", listOf("c"), older)
        assertEquals(listOf("a", "b", "c", "d"), copies.messagesOf("c")!!.map { it.id })
        assertFalse(memory.conversations["c"]!!.hasMore)
    }

    /** With nothing before the copy, older messages another device read belong in it: the phone would never ask for them. Held or kept alike. */
    @Test
    fun olderMessagesAnotherDeviceReadGoIntoAWholeCopy() = runBlocking {
        val memory = Memory().apply { conversations["kept"] = KeptConversation(listOf(m("c", 3, "kept")), hasMore = false, revision = "e.1") }
        val copies = copies(memory)
        copies.synced("c", HistorySyncResult("e.1", reset = true, messages = listOf(m("c", 3)), complete = true))
        for (chat in listOf("c", "kept")) copies.changed(HistoryChange(chat, from = "e.1", to = "e.2", messages = listOf(m("a", 1, chat), m("b", 2, chat))))
        assertEquals(listOf("a", "b", "c"), copies.messagesOf("c")!!.map { it.id })
        assertEquals(listOf("a", "b", "c"), memory.conversations["kept"]!!.messages.map { it.id })
    }

    /** One that did not come is asked again once, at the next subscription, if it is still on screen; then it waits for the one after. */
    @Test
    fun aFailedOlderPageIsAskedAgainAtTheNextSubscription() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3)), moreOlder = true))
        copies.older("c", listOf("c"), Older(emptyMap()))
        assertTrue("left as it was", copies.draw(listOf(row("c", null)), merge = null, connected = true) { null }.olderAvailable)
        assertNull("not on screen", copies.olderRetryDue("other"))
        copies.older("c", listOf("c"), Older(emptyMap()))
        assertEquals("c", copies.olderRetryDue("c"))
        assertNull(copies.olderRetryDue("c"))
    }

    @Test
    fun oneOlderLoadAtATime() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3)), moreOlder = true))
        val gate = kotlinx.coroutines.CompletableDeferred<Unit>()
        var reads = 0
        val first = launch(Dispatchers.Unconfined) {
            copies.loadOlder("c", false, { listOf("c") }, { false }, { null }, { _, _ -> reads++; gate.await(); HistoryOlderResult(listOf(m("b", 2)), more = true) }, {})
        }
        // Asked meanwhile, it reads nothing of its own and answers as the one under way does.
        val second = async(Dispatchers.Unconfined) {
            copies.loadOlder("c", false, { listOf("c") }, { false }, { null }, { _, _ -> reads++; HistoryOlderResult() }, {})
        }
        assertFalse(second.isCompleted)
        gate.complete(Unit)
        first.join()
        assertTrue(second.await())
        assertEquals(1, reads)
        assertEquals(listOf("b", "c"), copies.messagesOf("c")!!.map { it.id })
    }

    /**
     * A merge reads the member holding the rest back, again (or the next one behind) until enough rows show: reading every member at once brought each its
     * own stretch while the rows that showed stayed few.
     */
    @Test
    fun aMergeReadsTheMemberHoldingTheRestBack() = runBlocking {
        val copies = copies()
        // Google's page reaches back a few minutes, Messenger's much further.
        copies.synced("google", HistorySyncResult("e.1", messages = (900L..950L).map { m("g$it", it, "google") }, moreOlder = true))
        copies.synced("messenger", HistorySyncResult("e.1", messages = (100L..950L step 10).map { m("f$it", it, "messenger") }, moreOlder = true))
        fun page(from: Long, to: Long) = HistoryOlderResult((from until to).map { m("g$it", it, "google") }, more = true)
        val older = Older(mapOf("google" to listOf(page(890, 900), page(880, 890), page(870, 880), page(860, 870), page(850, 860))))
        var drawn = 0
        copies.older("merged:x", listOf("google", "messenger"), older) { drawn++ }
        assertTrue("only Google was read: ${older.asked}", older.asked.all { it.first == "google" })
        assertEquals("at most four reads for one scroll", ThreadCopy.MERGE_OLDER_READS, older.asked.size)
        assertEquals("each page drawn, and once at the end", ThreadCopy.MERGE_OLDER_READS + 1, drawn)
        assertEquals(java.time.Instant.ofEpochSecond(860 * 60), copies.readBackTo(listOf("google", "messenger"), { false }, { null }))
    }

    /**
     * Where a merge sends is looked for further back from the server's copy: the member holding the rest back is read first, page after page, until
     * the shown part settles it, so an incoming message found is newer than anything still unread on another member.
     */
    @Test
    fun aMergeLooksBackFromTheMemberHoldingTheRestBackUntilSettled() = runBlocking {
        val copies = copies()
        fun mine(id: String, minute: Long, chat: String) = m(id, minute, chat).copy(isOutgoing = true)
        // Each first page only the user's own; Messenger's reaches back further.
        copies.synced("google", HistorySyncResult("e.1", messages = (90L..99L).map { mine("g$it", it, "google") }, moreOlder = true))
        copies.synced("messenger", HistorySyncResult("e.1", messages = (60L..99L step 3).map { mine("f$it", it, "messenger") }, moreOlder = true))
        val members = listOf("google", "messenger")
        // Settled once an incoming message shows in what the merge shows whole, as the route judges it.
        fun settled(): Boolean {
            val edge = copies.readBackTo(members, { false }, { null })
            return members.any { id -> copies.messagesOf(id)!!.any { !it.isOutgoing && (edge == null || !it.timestamp.isBefore(edge)) } }
        }
        // Messenger's own incoming at minute 40 is further back than Google's copy reaches: only Google's pages decide until Google's edge passes it.
        val older = Older(mapOf(
            "google" to listOf(HistoryOlderResult((80L..89L).map { mine("g$it", it, "google") }, more = true),
                HistoryOlderResult((70L..79L).map { mine("g$it", it, "google") } + m("in72", 72, "google"), more = true)),
            "messenger" to listOf(HistoryOlderResult(listOf(m("in40", 40, "messenger")), more = true))))
        var drawn = 0
        assertTrue(copies.lookBack("merged:x", { members }, { false }, { null }, older::read, ::settled) { drawn++ })
        assertEquals("the member behind first, until settled", listOf("google" to "g90", "google" to "g80"), older.asked)
        assertEquals(2, drawn)
        assertTrue(copies.messagesOf("google")!!.any { it.id == "in72" })
    }

    /** The server's copy running out stops the look-back unsettled, and that member still reads on from the service when the person scrolls. */
    @Test
    fun aLookBackStopsWhereTheServersCopyEnds() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        copies.synced("google", HistorySyncResult("e.1", messages = listOf(m("g9", 9, "google").copy(isOutgoing = true)), moreOlder = true))
        copies.synced("messenger", HistorySyncResult("e.1", messages = listOf(m("f5", 5, "messenger").copy(isOutgoing = true)), moreOlder = true))
        val members = listOf("google", "messenger")
        // The server holds nothing older of Google's, though the service may.
        val older = Older(mapOf("google" to listOf(HistoryOlderResult(emptyList(), more = false, complete = false))))
        assertFalse(copies.lookBack("merged:x", { members }, { false }, { null }, older::read, { false }) {})
        assertEquals(1, older.asked.size)
        assertTrue("still more to read when scrolled", copies.draw(listOf(row("google", null)), merge = null, connected = true) { null }.olderAvailable)
        // A read that fails stops it too.
        assertFalse(copies.lookBack("merged:x", { members }, { false }, { null }, Older(emptyMap())::read, { false }) {})
        // The service's start, as the server knows it: the member is read to its start, and kept so, though no message came.
        val start = Older(mapOf("google" to listOf(HistoryOlderResult(emptyList(), more = false, complete = true))))
        assertFalse(copies.lookBack("merged:x", { members }, { false }, { null }, start::read, { false }) {})
        assertFalse(copies.draw(listOf(row("google", null)), merge = null, connected = true) { null }.olderAvailable)
        assertFalse("the flag alone is kept", memory.conversations["google"]!!.hasMore)
    }

    /** The server's copy ending with a page still in it stops at once, without asking it again for what it said it does not hold. */
    @Test
    fun aLookBackAsksNoMoreOfACopyThatEnded() = runBlocking {
        val copies = copies()
        copies.synced("google", HistorySyncResult("e.1", messages = listOf(m("g9", 9, "google").copy(isOutgoing = true)), moreOlder = true))
        copies.synced("messenger", HistorySyncResult("e.1", messages = listOf(m("f5", 5, "messenger").copy(isOutgoing = true)), moreOlder = true))
        val older = Older(mapOf("google" to listOf(HistoryOlderResult(listOf(m("g8", 8, "google").copy(isOutgoing = true)), more = false, complete = false))))
        var drawn = 0
        assertFalse(copies.lookBack("merged:x", { listOf("google", "messenger") }, { false }, { null }, older::read, { false }) { drawn++ })
        assertEquals(1, older.asked.size)
        assertEquals("what came is drawn", 1, drawn)
        assertTrue(copies.messagesOf("google")!!.any { it.id == "g8" })
    }

    /** A merge opened again while an earlier visit's look-back still reads waits for it and judges afresh, rather than giving up unread. */
    @Test
    fun aLookBackOfAnEarlierVisitIsWaitedFor() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3, "c").copy(isOutgoing = true)), moreOlder = true))
        copies.synced("d", HistorySyncResult("e.1", messages = listOf(m("d", 2, "d").copy(isOutgoing = true)), moreOlder = true))
        val gate = kotlinx.coroutines.CompletableDeferred<Unit>()
        var firstVisit = true
        val earlier = launch(Dispatchers.Unconfined) {
            copies.lookBack("merged:x", { listOf("c", "d") }, { false }, { null },
                { _, _ -> gate.await(); HistoryOlderResult(listOf(m("c1", 1, "c").copy(isOutgoing = true)), more = true) }, { !firstVisit }) {}
        }
        var later: Boolean? = null
        val reopened = launch(Dispatchers.Unconfined) {
            later = copies.lookBack("merged:x", { listOf("c", "d") }, { false }, { null },
                { _, _ -> HistoryOlderResult(listOf(m("in0", 0, "d")), more = true) }, { copies.messagesOf("d")!!.any { it.id == "in0" } }) {}
        }
        assertNull("waiting for the earlier one", later)
        firstVisit = false
        gate.complete(Unit)
        earlier.join(); reopened.join()
        assertEquals("then it read and settled", true, later)
    }

    /** A scroll asked while the look-back reads waits for it and then loads, rather than being dropped: at the top the screen cannot ask again. */
    @Test
    fun aScrollDuringALookBackWaitsForIt() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3, "c")), moreOlder = true))
        copies.synced("d", HistorySyncResult("e.1", messages = listOf(m("d", 2, "d")), moreOlder = true))
        val gate = kotlinx.coroutines.CompletableDeferred<Unit>()
        val looking = launch(Dispatchers.Unconfined) {
            copies.lookBack("merged:x", { listOf("c", "d") }, { false }, { null },
                { _, _ -> gate.await(); HistoryOlderResult(emptyList(), more = false, complete = false) }, { false }) {}
        }
        var scrolled = 0
        val scroll = launch(Dispatchers.Unconfined) {
            copies.loadOlder("merged:x", true, { listOf("c", "d") }, { false }, { null }, { _, _ -> scrolled++; HistoryOlderResult(listOf(m("b", 1, "c")), more = true) }, {})
        }
        assertEquals("held behind the look-back", 0, scrolled)
        gate.complete(Unit)
        looking.join(); scroll.join()
        assertTrue("then loaded", scrolled > 0)
    }

    /**
     * A look-back asked while the person's scroll loads (the screen reads a short merge's older page by itself as it opens) waits for it and then judges
     * afresh with what it read, rather than giving up as unable to tell though nothing failed.
     */
    @Test
    fun aLookBackDuringAScrollWaitsForIt() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3, "c").copy(isOutgoing = true)), moreOlder = true))
        copies.synced("d", HistorySyncResult("e.1", messages = listOf(m("d", 2, "d").copy(isOutgoing = true)), moreOlder = true))
        val gate = kotlinx.coroutines.CompletableDeferred<Unit>()
        val scroll = launch(Dispatchers.Unconfined) {
            copies.loadOlder("merged:x", true, { listOf("c", "d") }, { false }, { null },
                { _, _ -> gate.await(); HistoryOlderResult(listOf(m("in1", 1, "c")), more = true) }, {})
        }
        var looked: Boolean? = null
        var asked = 0
        val looking = launch(Dispatchers.Unconfined) {
            looked = copies.lookBack("merged:x", { listOf("c", "d") }, { false }, { null },
                { _, _ -> asked++; HistoryOlderResult(emptyList(), more = false, complete = false) }, { copies.messagesOf("c")!!.any { it.id == "in1" } }) {}
        }
        assertNull("waiting behind the scroll", looked)
        gate.complete(Unit)
        scroll.join(); looking.join()
        assertEquals("then judged with what the scroll read: settled, nothing more asked", true, looked)
        assertEquals(0, asked)
    }

    /** A member being read on opening whose copy stops short of the list's newest holds the merge back to that newest until its page comes. */
    @Test
    fun aMemberOpeningShortOfItsNewestHoldsTheMergeBack() = runBlocking {
        val copies = copies(Memory().apply { conversations["google"] = KeptConversation((10L..20L).map { m("g$it", it, "google") }, hasMore = true, revision = "e.1") })
        copies.synced("messenger", HistorySyncResult("e.1", messages = (1L..30L).map { m("f$it", it, "messenger") }, moreOlder = true))
        copies.warm(shown("google"))
        val newest = m("g40", 40, "google")
        val lines = mapOf("google" to newest)
        assertEquals(java.time.Instant.ofEpochSecond(10 * 60), copies.readBackTo(listOf("google", "messenger"), { false }, lines::get))
        var held: java.time.Instant? = null
        copies.opened(shown("google", "messenger")) { held = copies.readBackTo(listOf("google", "messenger"), { false }, lines::get) }
        assertEquals(newest.timestamp, held)
        assertEquals("the read is over", java.time.Instant.ofEpochSecond(10 * 60), copies.readBackTo(listOf("google", "messenger"), { false }, lines::get))
        assertNull("one conversation is never held back", copies.readBackTo(listOf("google"), { false }, lines::get))
    }

    /** Pages and single messages join a held conversation in reading order, each id once, the same as sorting the whole of it. */
    @Test
    fun pagesJoinInOrder() {
        val order = WholeHistory.order
        fun m(id: String, at: Long) = ChatMessage(id, "c", "a", null, Instant.ofEpochSecond(at), at.toString().padStart(6, '0'), id, "text")
        val held = (10L..20L).map { m("h$it", it) }
        val page = (1L..12L).map { m(if (it >= 10) "h$it" else "p$it", it) }
        val joined = Pages.older(page, held, order)
        assertEquals((page + held).distinctBy { it.id }.sortedWith(order).map { it.id }, joined.map { it.id })
        assertTrue("the held copy wins", joined.filter { it.id.startsWith("h") }.zip(held).all { (a, b) -> a === b })
        val late = m("h15", 25)
        assertEquals((held.filter { it.id != "h15" } + late).sortedWith(order).map { it.id }, Pages.with(held, late, order).map { it.id })
        assertEquals(held.map { it.id } + "x", Pages.with(held, m("x", 30), order).map { it.id })
        assertEquals(listOf("x") + held.map { it.id }, Pages.with(held, m("x", 0), order).map { it.id })
    }

    /**
     * A merge is whole only as far back as the member read the least far: Google's page of a few days, beside a Messenger page of months and a call
     * record of years, holds the others' older rows back until paging reaches them. A member read to its start, or not read at all, holds nothing back.
     */
    @Test
    fun mergesShowOnlyAsFarBackAsEveryMemberIsRead() {
        fun m(id: String, at: Long) = ChatMessage(id, "c", "a", null, Instant.ofEpochSecond(at), at.toString(), id, "text")
        val google = (900L..950L).map { m("g$it", it) }
        val messenger = (100L..950L step 10).map { m("f$it", it) }
        val call = listOf(m("call", 5))
        assertEquals(Instant.ofEpochSecond(900), Pages.readBackTo(listOf(google to true, messenger to true, call to false)))
        // Google read back further than Messenger: Messenger now holds it back.
        val googleOlder = (50L..950L).map { m("g$it", it) }
        assertEquals(Instant.ofEpochSecond(100), Pages.readBackTo(listOf(googleOlder to true, messenger to true, call to false)))
        // Google read to its start: only Messenger's own stretch is left to read.
        assertEquals(Instant.ofEpochSecond(100), Pages.readBackTo(listOf(google to false, messenger to true)))
        assertEquals(null, Pages.readBackTo(listOf(google to false, messenger to false, call to false)))
        assertEquals(null, Pages.readBackTo(listOf(emptyList<ChatMessage>() to true, call to false)))
    }

    /** The open thread leaves out the lines its copy holds back, every part of an album with its own. */
    @Test
    fun theThreadLeavesOutWhatItHoldsBack() {
        fun message(id: String) = Message(id, false, null, Service.Messenger, null, Body.Text(id), java.time.Instant.parse("2026-11-20T12:00:00Z"))
        val chat = Chat("c", "Sample", emptyList(), emptyList(), messages = listOf(message("a"), message("line"), message("line" + ALBUM_PART + 1)))
        assertSame(chat, ThreadCopy.thread(chat))
        assertEquals(listOf("a"), ThreadCopy.thread(chat.copy(threadLeavesOut = setOf("line"))).messages.map { it.id })
    }

    // ---- A push's read ahead (PushCatchUp.readAhead) ----

    @Test
    fun aSyncIsKeptOnlyWhenItIsStillForTheCopy() {
        val newest = HistorySyncResult("e.3", reset = true, messages = listOf(m("b", 2), m("a", 1)), moreOlder = true)
        val made = ThreadCopy.syncedKept(null, null, newest)!!
        assertEquals(listOf("a", "b"), made.messages.map { it.id })
        assertTrue(made.hasMore)
        assertEquals("e.3", made.revision)
        val kept = KeptConversation(listOf(m("a", 1)), revision = "e.2")
        val changed = HistorySyncResult("e.4", messages = listOf(m("c", 3)))
        assertEquals(listOf("a", "c"), ThreadCopy.syncedKept(kept, "e.2", changed)!!.messages.map { it.id })
        assertNull("the copy moved since it was asked from", ThreadCopy.syncedKept(kept, "e.1", changed))
        assertNull("nothing kept to change", ThreadCopy.syncedKept(null, "e.2", changed))
        assertNull("the copy is past the answer", ThreadCopy.syncedKept(KeptConversation(listOf(m("a", 1)), revision = "e.5"), null, newest))
    }

    /** A group never opened on the phone, read ahead when its notification came: opened from it, the thread draws whole at once. */
    @Test
    fun aConversationReadAheadByAPushOpensWhole() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        val line = m("line", 10)
        assertNull(copies.aheadSince("c"))
        assertTrue(copies.readAhead("c", null, HistorySyncResult("e.3", reset = true, messages = listOf(m("a", 1), line))))
        assertEquals("e.3", copies.aheadSince("c"))
        assertEquals("e.3", memory.conversations["c"]!!.revision)
        var drawn: ThreadCopy.Drawn? = null
        copies.opened(shown("c")) { drawn = copies.draw(listOf(row("c", line)), merge = null, connected = true) { null } }
        assertEquals(listOf("a", "line"), drawn!!.ids())
        assertTrue("nothing waits for the page", drawn.leftOut.isEmpty())
    }

    /** The list's walk ahead reads only conversations with no copy here, and a newest page it read never replaces a copy held meanwhile. */
    @Test
    fun theListsWalkReadsOnlyWhatIsNotKept() = runBlocking {
        val memory = Memory().apply { conversations["kept"] = KeptConversation(listOf(m("k", 1)), revision = "e.1") }
        val copies = copies(memory)
        copies.open(shown("held"))
        copies.synced("held", HistorySyncResult("e.2", messages = listOf(m("h", 1), m("h2", 2))))
        assertEquals(listOf("new"), copies.notKept(listOf("kept", "held", "new")))
        assertTrue(copies.readAhead("new", null, HistorySyncResult("e.3", reset = true, messages = listOf(m("n", 1)))))
        assertEquals(emptyList<String>(), copies.notKept(listOf("kept", "held", "new")))
        assertFalse("a newest page read before it was held", copies.readAhead("held", null, HistorySyncResult("e.4", reset = true, messages = listOf(m("h2", 2)))))
        assertEquals(listOf("h", "h2"), copies.messagesOf("held")!!.map { it.id })
    }

    @Test
    fun warmingAndAnUnchangedSyncLeaveTheSavedHistoryAlone() = runBlocking {
        val memory = Memory()
        val saved = KeptConversation(listOf(m("q", 1, "quiet")), revision = "e.1")
        memory.conversations["quiet"] = saved
        val copies = copies(memory)
        copies.warm(shown("quiet"))
        copies.keepAll()
        copies.localMessages("other")
        copies.notKept(listOf("quiet", "other"))
        assertTrue(memory.visits.isEmpty())
        copies.open(shown("quiet", "active"))
        copies.synced("quiet", HistorySyncResult("e.1", complete = true))
        assertTrue(memory.conversations["quiet"] === saved)
        assertEquals(listOf(listOf("quiet", "active")), memory.visits)
        copies.open(shown("quiet", "active"))
        assertEquals(2, memory.visits.size)
    }

    @Test
    fun aReadAheadTakesNothingIntoAHeldCopyThatMoved() = runBlocking {
        val copies = copies()
        copies.open(shown("c"))
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("a", 1))))
        assertFalse(copies.readAhead("c", "e.1", HistorySyncResult("e.3", messages = listOf(m("b", 2)))))
        assertTrue(copies.readAhead("c", "e.2", HistorySyncResult("e.3", messages = listOf(m("b", 2)))))
        assertEquals(listOf("a", "b"), copies.messagesOf("c")!!.map { it.id })
    }

    /** Recalling multiple merge members runs their disk reads in parallel and deduplicates overlapping recalls of the same member. */
    @Test
    fun warmingReadsMembersInParallelAndDeduplicatesInFlightReads() = runBlocking {
        val bothEntered = java.util.concurrent.CountDownLatch(2)
        val release = java.util.concurrent.CountDownLatch(1)
        val calls = java.util.concurrent.ConcurrentHashMap<String, java.util.concurrent.atomic.AtomicInteger>()
        val store = object : InboxMemory {
            override fun readHead(): Remembered? = null
            override fun read(): Remembered? = null
            override fun write(remembered: Remembered) {}
            override fun forget() {}
            override fun readConversation(chatId: String): KeptConversation {
                calls.computeIfAbsent(chatId) { java.util.concurrent.atomic.AtomicInteger() }.incrementAndGet()
                bothEntered.countDown()
                assertTrue("reads ran sequentially instead of in parallel", bothEntered.await(5, java.util.concurrent.TimeUnit.SECONDS))
                release.await(5, java.util.concurrent.TimeUnit.SECONDS)
                return KeptConversation(listOf(m("$chatId-1", 1, chatId)), revision = "e.1")
            }
        }
        val copies = ThreadCopy(store, this, {}, { online }, { _, _ -> null }, Dispatchers.IO) { now }
        val first = async(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) { copies.warm(shown("a", "b")) }
        assertTrue("both parallel reads started", bothEntered.await(5, java.util.concurrent.TimeUnit.SECONDS))
        val second = async(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) { copies.warm(shown("a", "b")) }
        release.countDown()
        assertEquals(2, first.await().size)
        assertEquals(2, second.await().size)
        assertEquals(1, calls["a"]!!.get())
        assertEquals(1, calls["b"]!!.get())
        assertTrue(copies.holds("a") && copies.holds("b"))
    }
}
