package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.protocol.Connection
import com.natvlabs.messagelink.protocol.HistorySyncParams
import com.natvlabs.messagelink.protocol.InProcessPeer
import com.natvlabs.messagelink.protocol.Incoming
import com.natvlabs.messagelink.protocol.Link
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.SendReceipt
import com.natvlabs.messagelink.protocol.SendTextParams
import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.WireJson
import com.natvlabs.messagelink.protocol.paramsOf
import com.natvlabs.messagelink.sample.SampleServer
import com.natvlabs.messagelink.sample.SampleWorld
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.Collections
import java.util.UUID

/**
 * What a merged conversation shows as it opens, and what is asked of the server for it: a whole inbox over the demo's server (SampleServer), with each
 * member's page counted, held back or refused on the way ([Pages]). The copies' own rules are ThreadCopyTest's.
 */
class ConversationOpeningTest {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val server = SampleServer(scope, SampleServer.Pace(100, 100, 200))
    private val pages = Pages()
    private val memory = Kept()
    private val google = SampleWorld.google("becca")
    private val tommy = SampleWorld.messenger("tommy")

    @After
    fun stop() {
        server.close()
        scope.cancel()
    }

    /** The demo's server with every page it is asked for (history.sync) passing through here. */
    private inner class Pages : InboxServer {
        val connections = java.util.concurrent.atomic.AtomicInteger()
        @Volatile var present = false
        /** Each page asked for, as "member@revision", or "member" for its newest. */
        val asked: MutableList<String> = Collections.synchronizedList(mutableListOf())
        /** Members whose page is refused. */
        @Volatile var refused = emptySet<String>()
        /** While set, no page is answered until it completes. */
        @Volatile var held: CompletableDeferred<Unit>? = null
        /** Every other request, as "method chat", and those not answered until theirs completes, by method. */
        val calls: MutableList<String> = Collections.synchronizedList(mutableListOf())
        val holding = java.util.concurrent.ConcurrentHashMap<String, CompletableDeferred<Unit>>()
        /** No connection can be made. */
        @Volatile var away = false
        private var end: (() -> Unit)? = null

        /** Ends the connection, as a network that dropped it would. */
        fun drop() { end?.invoke() }

        override suspend fun connect(app: String): Connection {
            connections.incrementAndGet()
            if (away) throw java.io.IOException("away")
            val real = server.connect(app)
            return Connection.inProcess(app) { deliver, end ->
                this.end = end
                object : InProcessPeer {
                    override fun receive(text: String) { scope.launch { take(real, WireJson.parseToJsonElement(text).jsonObject, deliver) } }
                    override fun close() = real.close()
                }
            }
        }

        private fun JsonObject.word(name: String) = (get(name) as? JsonPrimitive)?.contentOrNull.orEmpty()

        private suspend fun take(real: Connection, frame: JsonObject, deliver: (String) -> Unit) {
            if (frame.word("t") == "hello") return deliver(buildJsonObject { put("t", "hello"); put("protocol", real.version); put("app", "check"); put("server", "Check") }.toString())
            if (frame.word("t") != "req") return
            val params = frame["params"] as? JsonObject
            if (frame.word("method") == Methods.ClientState) present = params?.word("presence") == "true"
            val answer = try {
                if (frame.word("method") == Methods.HistorySync) page(WireJson.decodeFromJsonElement(HistorySyncParams.serializer(), params!!))
                else { calls += frame.word("method") + " " + params?.word("chatId").orEmpty(); holding[frame.word("method")]?.await() }
                Result.success(real.call(frame.word("method"), params))
            } catch (e: ServerRefused) {
                Result.failure(e)
            } catch (e: java.io.IOException) {
                return
            }
            deliver(buildJsonObject {
                put("t", "res"); put("id", frame.word("id"))
                answer.onSuccess { put("result", it) }.onFailure { put("error", WireJson.encodeToJsonElement(ProtocolError.serializer(), (it as ServerRefused).error)) }
            }.toString())
            if (frame.word("method") == Methods.EventsSubscribe) runCatching { for (event in real.events) deliver(framed(event)) }
        }

        private fun framed(event: Incoming.Event) = buildJsonObject {
            put("t", "event"); put("seq", event.seq); put("epoch", event.epoch); put("kind", event.kind); event.payload?.let { put("payload", it) }
        }.toString()

        private suspend fun page(params: HistorySyncParams) {
            // The list's own walk ahead (KeepAhead), not an opening's.
            if (params.heldOnly == true) throw ServerRefused(ProtocolError("unavailable"))
            asked += params.chatId + if (params.since == null) "" else "@" + params.since!!.substringAfterLast('.')
            held?.await()
            if (params.chatId in refused) throw ServerRefused(ProtocolError("unavailable"))
        }
    }

    /** What the phone keeps between runs, in memory. */
    private class Kept : InboxMemory {
        @Volatile var list: Remembered? = null
        val conversations = java.util.concurrent.ConcurrentHashMap<String, KeptConversation>()
        override fun readHead() = list?.let { InboxMemory.headOf(it) }
        override fun read() = list
        override fun write(remembered: Remembered) { list = remembered }
        override fun forget() { list = null }
        override fun readConversation(chatId: String) = conversations[chatId]
        override fun writeConversation(chatId: String, kept: KeptConversation) { conversations[chatId] = kept }
        override fun missingConversations(ids: List<String>) = ids.filterNot(conversations::containsKey)
    }

    private inner class Phone(memory: InboxMemory? = null, inFront: Boolean = true) {
        val logs: MutableList<String> = Collections.synchronizedList(mutableListOf())
        val inbox = LiveInbox(scope, pages, "0.1-test", memory, logs::add).also { it.start(inFront) }

        suspend fun becca(what: String, condition: (Chat) -> Boolean = { true }): Chat = try {
            withTimeout(15_000) { inbox.chats.first { list -> list.any { it.title == "Becca" && it.merged && condition(it) } } }.single { it.title == "Becca" && it.merged }
        } catch (e: Exception) {
            throw AssertionError("$what never held; said: ${logs.toList().takeLast(15)}", e)
        }

        suspend fun until(what: String, condition: () -> Boolean) = try {
            withTimeout(15_000) { while (!condition()) delay(10) }
        } catch (e: Exception) {
            throw AssertionError("$what never held; asked: ${pages.asked}; said: ${logs.toList().takeLast(15)}", e)
        }

        // What the diary says of opening, in order, without its times. The copies' check against the server runs beside it.
        fun diary() = logs.toList().mapNotNull { line ->
            when {
                line.startsWith("live history check ") -> null
                line.startsWith("live conversations ") || line.startsWith("live merge cache ") || line.startsWith("live history ") -> line
                line.startsWith("open step=conversation ") -> line.substringAfter(" from=").substringAfter(' ')
                line.startsWith("live read early taken back ") -> line.replace(Regex("stayed_ms=\\d+"), "stayed_ms=n")
                else -> null
            }
        }

        // How often the merge's row was drawn for its opening and its pages, by what for. The inbox says so when asked to keep, on its own thread.
        suspend fun drew(expected: Map<String, Int>) {
            inbox.keep()
            withTimeoutOrNull(15_000) { while (draws() != expected) delay(10) }
            assertEquals(expected, draws())
        }

        private fun draws(): Map<String, Int> {
            val counts = java.util.TreeMap<String, Int>()
            for (line in logs.toList()) if (line.startsWith("perf publish_one ") && " why=" in line)
                for (reason in line.substringAfter(" why=").split(',')) {
                    val (why, count) = reason.split(':', '/')
                    if (why.startsWith("open_") || why in setOf("page_retry", "reconnect", "history_sync", "close")) counts.merge(why, count.toInt(), Int::plus)
                }
            return counts
        }

        /** [id] once its thread is whole. */
        suspend fun whole(id: String): Chat {
            until("$id whole") { inbox.chats.value.any { it.id == id && it.loaded && it.fresh } }
            return inbox.chats.value.single { it.id == id }
        }

        /** A window of older history over [id], open on screen. */
        suspend fun window(id: String): Int {
            val newest = whole(id).messages.last { it.scheduledFor == null }
            assertTrue("a window opened", inbox.openWindow(OpenAt(id, newest.id, id, newest.at)))
            return inbox.shownWindow.value!!.serial
        }

        suspend fun reads(what: String, id: String, count: Int) {
            until(what) { marked(id) >= count }
            delay(300)
            assertEquals(what, count, marked(id))
        }

        fun held(reason: String) = logs.toList().count { it.startsWith("live read held back reason=$reason") }

        /** The connection drops, and [id]'s page is asked for on the next one. */
        suspend fun reconnects(id: String) {
            val asked = pages.asked.size
            pages.drop()
            until("$id asked again") { pages.asked.drop(asked).any { it.startsWith(id) } }
        }

        suspend fun closed() { inbox.keep(); delay(100); inbox.close(); delay(100) }
    }

    // How often the service was told [id] is read.
    private fun marked(id: String) = pages.calls.toList().count { it == "${Methods.ChatsMarkRead} $id" }

    private fun Chat.thread() = ThreadCopy.thread(this).messages.filter { it.scheduledFor == null }

    // Something said in [chat] from another device, which this phone hears of only over its own connection.
    private suspend fun saidElsewhere(chat: String, words: String) {
        val other = server.connect("0.1-test-pc")
        other.call(Methods.MessagesSend, paramsOf(SendTextParams(UUID.randomUUID().toString(), chat, words)), SendReceipt.serializer())
        other.close()
    }

    /** The merge opened once and closed, so its members' copies are kept; answers its other member's id and how many messages its thread drew. */
    private suspend fun keptOnce(): Pair<String, Int> {
        val first = Phone(memory)
        val becca = first.becca("the inbox")
        first.inbox.open(becca.id).join()
        val drew = first.becca("Becca read") { it.loaded && it.fresh }.thread().size
        first.until("both kept") { becca.sourceChatIds.all { memory.conversations[it]?.revision != null } && memory.list != null }
        first.inbox.close(becca.id).join()
        first.closed()
        pages.asked.clear()
        return becca.sourceChatIds.single { it != google } to drew
    }

    @Test
    fun savedServerOpeningAfterStopRecallsTheListButWaitsForReturnToConnect() = runBlocking {
        keptOnce()
        pages.present = false
        val before = pages.connections.get()
        val told = marked(google)
        val phone = Phone(memory, inFront = false)
        val becca = phone.becca("the kept list")
        phone.inbox.open(becca.id)
        phone.becca("the kept conversation") { it.loaded }
        assertEquals("no background connection", before, pages.connections.get())
        assertFalse("a push must still show", phone.inbox.onScreen(google))
        assertEquals(told, marked(google))

        phone.inbox.setForeground(true)
        phone.inbox.session.start()
        phone.becca("back in front") { it.fresh }
        phone.until("the server sees the phone in front") { pages.present }
        assertTrue(phone.inbox.onScreen(google))
        assertEquals(before + 1, pages.connections.get())
        phone.inbox.close()
    }

    /**
     * Opened with nothing kept on the phone, a merge waits for every member's page, each asked for once from nothing, then draws whole and at once; opened
     * again on the same connection, it asks for nothing.
     */
    @Test
    fun aMergeWithNothingKeptWaitsForEveryPageAndOpensAgainWithoutAsking() = runBlocking {
        val phone = Phone()
        val becca = phone.becca("the inbox")
        val hold = CompletableDeferred<Unit>().also { pages.held = it }
        val opening = phone.inbox.open(becca.id)
        phone.until("both pages asked for") { pages.asked.size == becca.sourceChatIds.size }
        assertEquals("nothing drawn in part", emptyList<String>(), phone.becca("Becca waiting").thread().map { it.id })
        pages.held = null
        hold.complete(Unit)
        opening.join()
        val opened = phone.becca("Becca opened") { it.loaded }
        assertTrue(opened.fresh && !opened.loadFailed && opened.thread().map { it.service }.toSet().size == 2)
        assertEquals(becca.sourceChatIds.toSet(), pages.asked.toSet())
        phone.inbox.close(becca.id).join()
        phone.inbox.open(becca.id).join()
        assertEquals("nothing asked again", 2, pages.asked.size)
        assertEquals(listOf("live merge cache display=waiting drew=0", "via=open read=2 whole=true changed=${opened.thread().size} reset=2 drew=0"), phone.diary())
        phone.drew(mapOf("open_page" to 1, "open_read_early" to 1))
        phone.inbox.close()
    }

    /**
     * Opened while the server is away, a merge draws both members' kept copies; the connection then reads each member once, from the revision its copy has, and
     * what came meanwhile joins at the bottom.
     */
    @Test
    fun aMergeOpenedAwayDrawsItsCopiesAndReadsEachMemberOnceWhenBack() = runBlocking {
        val (_, drew) = keptOnce()
        pages.away = true
        val phone = Phone(memory)
        val becca = phone.becca("the kept list")
        phone.inbox.open(becca.id)
        val drawn = phone.becca("drawn from the phone") { it.loaded }
        assertEquals(drew, drawn.thread().size)
        assertFalse(drawn.fresh || drawn.loadFailed)
        saidElsewhere(google, "Said while the phone was away")
        pages.away = false
        val read = phone.becca("read when back") { it.fresh }
        assertEquals(drawn.thread().map { it.id }, read.thread().map { it.id }.take(drew))
        phone.until("the opening said") { phone.diary().any { it.startsWith("via=open") } }
        assertEquals("each once, from its copy: ${pages.asked}", becca.sourceChatIds.toSet(), pages.asked.map { it.substringBefore('@') }.toSet())
        assertTrue("each once, from its copy: ${pages.asked}", pages.asked.size == 2 && pages.asked.all { '@' in it })
        assertEquals("live conversations kept count=2 unrevised=0", phone.diary().first())
        assertTrue(phone.diary().toString(), phone.diary().none { it.startsWith("via=reconnect") } && phone.diary().last().endsWith(" reset=0 drew=$drew"))
        phone.drew(mapOf("open_kept" to 1, "open_page" to 1))
        phone.inbox.close()
    }

    /** With one member's copy missing, the thread waits for that member rather than drawing the other alone, and asks it for its newest. */
    @Test
    fun aMemberWithNoKeptCopyHoldsTheThreadUntilItsPageComes() = runBlocking {
        val (other, _) = keptOnce()
        memory.conversations.remove(google)
        val phone = Phone(memory)
        val becca = phone.becca("the inbox")
        phone.until("connected") { phone.inbox.connected }
        val hold = CompletableDeferred<Unit>().also { pages.held = it }
        val opening = phone.inbox.open(becca.id)
        phone.until("both pages asked for") { pages.asked.size == 2 }
        val waiting = phone.becca("Becca waiting")
        assertFalse(waiting.loaded || waiting.loadFailed)
        assertEquals(emptyList<String>(), waiting.thread().map { it.id })
        pages.held = null
        hold.complete(Unit)
        opening.join()
        assertTrue(phone.becca("Becca opened") { it.loaded && it.fresh }.thread().map { it.service }.toSet().size == 2)
        assertTrue("its newest: ${pages.asked}", google in pages.asked && pages.asked.any { it.startsWith("$other@") })
        assertEquals(listOf("live conversations kept count=1 unrevised=0", "live conversations not kept count=1", "live merge cache display=waiting drew=0"), phone.diary().take(3))
        phone.inbox.close()
    }

    /** One member's page refused while the other's comes: the thread says it couldn't load, and Try again asks for that member alone. */
    @Test
    fun oneMembersPageFailingIsSaidAndAskedAgainAlone() = runBlocking {
        val phone = Phone()
        val becca = phone.becca("the inbox")
        pages.refused = setOf(google)
        phone.inbox.open(becca.id).join()
        val failed = phone.becca("the failure said") { it.loadFailed }
        assertFalse(failed.loaded || failed.fresh)
        assertEquals(emptyList<String>(), failed.thread().map { it.id })
        assertEquals(2, pages.asked.size)
        // Refused again: said again. Then taken.
        phone.inbox.retryPage(becca.id).join()
        assertTrue(phone.becca("still failed").loadFailed)
        pages.refused = emptySet()
        val hold = CompletableDeferred<Unit>().also { pages.held = it }
        val retry = phone.inbox.retryPage(becca.id)
        assertFalse("loading while asked again", phone.becca("asked again") { !it.loadFailed }.loaded)
        pages.held = null
        hold.complete(Unit)
        retry.join()
        val whole = phone.becca("whole") { it.loaded && it.fresh && !it.loadFailed }
        assertEquals(2, whole.thread().map { it.service }.toSet().size)
        assertEquals("only the one that failed", listOf(google, google), pages.asked.drop(2))
        // Nothing failed any more: a tap asks nothing.
        phone.inbox.retryPage(becca.id).join()
        assertEquals(4, pages.asked.size)
        assertEquals(listOf("live history sync failed type=ServerRefused", "live history retry read=0 of=1", "live history retry read=1 of=1"),
            phone.diary().filter { it.startsWith("live history ") }.drop(1))
        phone.drew(mapOf("open_page" to 1, "open_read_early" to 1, "page_retry" to 4))
        phone.inbox.close()
    }

    /** Left while its pages are on the way: they are taken as they come, and the merge opened again draws whole with nothing asked. */
    @Test
    fun aMergeLeftWhileItsPagesComeIsWholeWhenOpenedAgain() = runBlocking {
        val phone = Phone()
        val becca = phone.becca("the inbox")
        assertTrue(becca.unread > 0)
        val hold = CompletableDeferred<Unit>().also { pages.held = it }
        val opening = phone.inbox.open(becca.id)
        phone.until("both pages asked for") { pages.asked.size == 2 }
        phone.inbox.close(becca.id).join()
        assertTrue("unread again as it is left", phone.becca("left").unread > 0)
        pages.held = null
        hold.complete(Unit)
        opening.join()
        assertTrue(phone.becca("its pages taken") { it.loaded }.fresh)
        assertTrue(phone.diary().toString(), phone.diary().any { it.startsWith("live read early taken back count=") && it.endsWith(" stayed_ms=n page=not_yet") })
        phone.inbox.open(becca.id).join()
        assertTrue(phone.becca("opened again") { it.unread == 0 }.let { it.loaded && it.fresh })
        assertEquals("nothing asked again", 2, pages.asked.size)
        phone.inbox.close()
    }

    /** The connection lost with a merge open: it goes on drawing the same, and each member is asked once for what changed since. */
    @Test
    fun anOpenMergeIsReadOnceAfterTheConnectionIsLost() = runBlocking {
        val phone = Phone()
        val becca = phone.becca("the inbox")
        phone.inbox.open(becca.id).join()
        val before = phone.becca("Becca opened") { it.loaded && it.fresh }.thread().map { it.id }
        assertTrue(phone.diary().none { it.startsWith("via=reconnect") })
        pages.asked.clear()
        pages.away = true
        pages.drop()
        withTimeout(10_000) { phone.inbox.link.first { it !is Link.Connected } }
        assertEquals(before, phone.becca("away").thread().map { it.id })
        pages.away = false
        phone.until("read again") { phone.diary().count { it.startsWith("via=reconnect whole=true ") } == 2 }
        val after = phone.becca("Becca again") { it.loaded && it.fresh }
        assertEquals(before, after.thread().map { it.id })
        assertEquals("each once, from its copy: ${pages.asked}", becca.sourceChatIds.toSet(), pages.asked.map { it.substringBefore('@') }.toSet())
        assertTrue("each once, from its copy: ${pages.asked}", pages.asked.size == 2 && pages.asked.all { '@' in it })
        phone.drew(mapOf("open_page" to 1, "open_read_early" to 1, "reconnect" to 1))
        phone.inbox.close()
    }

    /** A page lost with its connection is no failure: the opening's own read goes on the next connection, and nothing reads the member beside it. */
    @Test
    fun aPageLostWithItsConnectionIsReadOnTheNextOne() = runBlocking {
        val phone = Phone()
        val becca = phone.becca("the inbox")
        pages.held = CompletableDeferred()
        phone.inbox.open(becca.id)
        phone.until("both pages asked for") { pages.asked.size == 2 }
        pages.drop()
        pages.held = null
        val opened = phone.becca("whole on the next connection") { it.loaded && it.fresh }
        assertFalse(opened.loadFailed)
        delay(500)
        assertEquals("each member once more: ${pages.asked}", becca.sourceChatIds.toSet(), pages.asked.drop(2).toSet())
        assertEquals("each member once more: ${pages.asked}", 4, pages.asked.size)
        phone.inbox.close()
    }

    /**
     * A search result already on the page is found while the opening still asks whether the conversation takes a message: the opening makes the one read,
     * when it always did, though the service is slow to answer it.
     */
    @Test
    fun aResultFoundWhileItsConversationOpensIsReadOnce() = runBlocking {
        val phone = Phone()
        phone.until("the inbox") { phone.inbox.chats.value.any { it.id == tommy } }
        val permission = CompletableDeferred<Unit>().also { pages.holding[Methods.ChatsSendPermission] = it }
        val answer = CompletableDeferred<Unit>().also { pages.holding[Methods.ChatsCanMarkRead] = it }
        fun asked() = pages.calls.toList().count { it == "${Methods.ChatsCanMarkRead} $tommy" }
        val opening = phone.inbox.open(tommy, atMessage = true)
        phone.until("permission asked") { "${Methods.ChatsSendPermission} $tommy" in pages.calls.toList() }
        phone.whole(tommy)
        val placed = phone.inbox.placed(tommy)
        delay(300)
        assertEquals("read before the opening decided", 0, asked())
        permission.complete(Unit)
        phone.until("the read asked for") { asked() > 0 }
        delay(300)
        assertEquals(1, asked())
        answer.complete(Unit)
        opening.join()
        placed.join()
        phone.reads("read once", tommy, 1)
        phone.inbox.close()
    }

    /** The next conversation opens before the last one's screen has gone: the window over the last goes with its visit, and holds back neither. */
    @Test
    fun aWindowGoesWithTheConversationItWasOver() = runBlocking {
        val phone = Phone()
        val dad = SampleWorld.google("dad")
        phone.until("the inbox") { phone.inbox.chats.value.any { it.id == dad } }
        phone.inbox.open(tommy).join()
        phone.window(tommy)
        val told = marked(tommy)
        phone.inbox.open(dad, atMessage = true).join()
        assertEquals("over the last conversation still", null, phone.inbox.shownWindow.value)
        phone.inbox.close(tommy).join()
        assertEquals("its own result not found yet", 0, marked(dad))
        phone.inbox.placed(dad).join()
        phone.reads("read once its newest show", dad, 1)
        // Opened again before the other has gone, it draws and reads its newest.
        phone.inbox.open(tommy).join()
        phone.inbox.close(dad).join()
        assertEquals(null, phone.inbox.shownWindow.value)
        saidElsewhere(tommy, "Said once it is open again")
        phone.until("read as it arrives") { marked(tommy) > told }
        phone.inbox.close()
    }

    /**
     * What arrived under a window is owed a read. The window closed while the copy is behind (its page refused after a lost connection), the read waits,
     * and is made once when the copy is the server's again, though nothing new came with it.
     */
    @Test
    fun aReadOwedWhenTheWindowClosesWaitsForItsPage() = runBlocking {
        val phone = Phone()
        phone.until("the inbox") { phone.inbox.chats.value.any { it.id == tommy } }
        phone.inbox.open(tommy).join()
        val window = phone.window(tommy)
        val told = marked(tommy)
        val before = phone.whole(tommy).thread().size
        saidElsewhere(tommy, "Said under the window")
        // The other side answers, the last that comes.
        phone.until("said and answered") { phone.inbox.chats.value.single { it.id == tommy }.thread().size == before + 2 }
        phone.until("held back") { phone.held("older") > 0 }
        pages.refused = setOf(tommy)
        phone.reconnects(tommy)
        phone.until("its copy behind") { !phone.inbox.chats.value.single { it.id == tommy }.fresh }
        phone.inbox.leaveWindow(window).join()
        phone.until("waiting for its page") { phone.held("stale") > 0 }
        assertEquals("read with its copy behind", told, marked(tommy))
        pages.refused = emptySet()
        phone.reconnects(tommy)
        phone.reads("read once its page came", tommy, told + 1)
        phone.reconnects(tommy)
        phone.reads("not again", tommy, told + 1)
        phone.inbox.close()
    }

    /**
     * Back from another app, its read waits for the check that the connection still answers. The window closed meanwhile, the read it held back is that
     * one, made once, though the service is slow to answer it.
     */
    @Test
    fun aWindowClosedAsTheAppComesBackIsReadOnce() = runBlocking {
        val phone = Phone()
        phone.until("the inbox") { phone.inbox.chats.value.any { it.id == tommy } }
        phone.inbox.open(tommy).join()
        val window = phone.window(tommy)
        val told = marked(tommy)
        val before = phone.whole(tommy).thread().size
        saidElsewhere(tommy, "Said under the window")
        phone.until("said and answered") { phone.inbox.chats.value.single { it.id == tommy }.thread().size == before + 2 }
        phone.until("held back") { phone.held("older") > 0 }
        phone.inbox.setForeground(false).join()
        val check = CompletableDeferred<Unit>().also { pages.holding[Methods.ClientState] = it }
        val answer = CompletableDeferred<Unit>().also { pages.holding[Methods.ChatsCanMarkRead] = it }
        fun asked() = pages.calls.toList().count { it == "${Methods.ChatsCanMarkRead} $tommy" }
        val once = asked() + 1
        val back = phone.inbox.setForeground(true)
        phone.inbox.leaveWindow(window)
        delay(300)
        check.complete(Unit)
        phone.until("the read asked for") { asked() >= once }
        delay(300)
        assertEquals("asked for once", once, asked())
        answer.complete(Unit)
        back.join()
        phone.reads("read once", tommy, told + 1)
        phone.inbox.close()
    }
}
