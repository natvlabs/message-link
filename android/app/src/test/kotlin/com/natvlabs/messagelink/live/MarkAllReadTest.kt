package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.MarkReadParams
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.WireJson
import com.natvlabs.messagelink.sample.SampleServer
import com.natvlabs.messagelink.sample.SampleWorld
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.Collections

/** Mark all read, over the demo's server: which conversations a service is told of, how far apart, and what is left out. */
class MarkAllReadTest {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    /** Each read marker a service was sent: the conversation, and when. */
    private val told = Collections.synchronizedList(mutableListOf<Pair<String, Long>>())
    private var onTold: (String) -> Unit = {}
    private val server: SampleServer = SampleServer(scope, SampleServer.Pace(100, 100, 200)) { method, params ->
        if (method == Methods.ChatsMarkRead) {
            val chatId = WireJson.decodeFromJsonElement(MarkReadParams.serializer(), params!!).chatId
            told += chatId to System.nanoTime() / 1_000_000
            onTold(chatId)
        }
    }
    private val inbox = LiveInbox(scope, server, "0.1-test")
    private val jess = SampleWorld.instagram("jess")
    private val courtney = SampleWorld.instagram("courtney")
    private val dad = SampleWorld.google("dad")
    private val danielle = SampleWorld.messenger("danielle")

    @After
    fun stop() {
        inbox.close()
        server.close()
        scope.cancel()
    }

    private suspend fun until(what: String, condition: (List<com.natvlabs.messagelink.model.Chat>) -> Boolean) = try {
        withTimeout(10_000) { inbox.chats.first(condition) }
    } catch (e: Exception) {
        throw AssertionError("$what never held; last: ${inbox.chats.value.joinToString { "${it.id}=${it.unread}" }}", e)
    }

    private fun unread(id: String) = inbox.chats.value.single { it.id == id }.unread

    /** The demo with a new message in each of [unread], and Instagram read [privately] or not. */
    private suspend fun started(privately: Boolean, vararg unread: String) {
        inbox.start()
        until("the demo's list") { list -> list.any { it.id.startsWith("merged:") } && list.any { it.draft != null } }
        val before = inbox.chats.value.sumOf { it.unread }
        unread.forEach { server.says(it, "New") }
        until("unread") { list -> list.sumOf { it.unread } == before + unread.size }
        if (!privately) {
            inbox.setPrivateReading(Service.Instagram, false).join()
            withTimeout(10_000) { while (inbox.readsPrivately(Service.Instagram)) kotlinx.coroutines.delay(20) }
        }
        told.clear()
    }

    @Test
    fun instagramIsLeftOutAndTheRestAreToldOneAfterAnother() = runBlocking<Unit> {
        started(privately = false, jess, courtney, dad, danielle)
        val words = scope.async(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) { inbox.notices.first() }
        inbox.markAllRead(listOf(jess, dad, courtney, danielle)).join()
        assertEquals("markers sent to Instagram", 0, told.count { it.first in setOf(jess, courtney) })
        assertEquals(listOf(dad, danielle), told.map { it.first })
        assertTrue("a pause between them", told[1].second - told[0].second >= LiveInbox.READ_PACE_MS)
        assertEquals(LiveInbox.INSTAGRAM_LEFT_OUT, withTimeout(1_000) { words.await() })
        assertEquals("still unread, as Instagram has them", listOf(1, 1, 0, 0), listOf(jess, courtney, dad, danielle).map(::unread))
    }

    /** Read privately, Instagram is told nothing, so its conversations are read with the others and nothing was left out. */
    @Test
    fun instagramReadPrivatelyIsReadHereAndToldNothing() = runBlocking<Unit> {
        started(privately = true, jess, dad)
        val words = scope.async(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) { inbox.notices.first() }
        inbox.markAllRead(listOf(jess, dad)).join()
        assertEquals(listOf(dad), told.map { it.first })
        until("both read") { list -> list.filter { it.id == jess || it.id == dad }.all { it.unread == 0 } }
        assertTrue("nothing to say", words.isActive)
        words.cancel()
    }

    /** In a merge the other services' conversations are read and Instagram's stays, so the merge stays unread, and keeps its reminder. */
    @Test
    fun aMergeIsReadWithoutItsInstagramConversation() = runBlocking<Unit> {
        val instagram = SampleWorld.instagram("becca")
        val google = SampleWorld.google("becca")
        started(privately = false, instagram, google)
        val becca = inbox.chats.value.single { it.merged && it.title == "Becca" }.id
        inbox.snooze(becca, java.time.Instant.now().plusSeconds(3600))
        until("a reminder") { list -> list.single { it.id == becca }.snoozed }
        // Opened, so the merge holds its Instagram conversation: one held is told again even when it already reads as read.
        inbox.setForeground(false).join()
        inbox.open(becca).join()
        inbox.close(becca).join()
        inbox.markAllRead(listOf(becca)).join()
        assertEquals(listOf(google), told.map { it.first })
        until("only Instagram's left") { list -> list.single { it.id == becca }.let { it.unread == 1 && it.snoozed } }
    }

    /** A message that comes while the others are read was not there to be read when it was asked for. */
    @Test
    fun aMessageArrivingMeanwhileStaysUnread() = runBlocking<Unit> {
        started(privately = false, dad, danielle)
        onTold = { if (it == dad) server.says(danielle, "Newer") }
        inbox.markAllRead(listOf(dad, danielle)).join()
        until("the new message") { list -> list.single { it.id == danielle }.unread == 2 }
        assertEquals(listOf(dad), told.map { it.first })
        assertEquals(2, unread(danielle))
    }
}
