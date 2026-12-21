package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.ErrorCodes
import com.natvlabs.messagelink.protocol.HistorySyncParams
import com.natvlabs.messagelink.protocol.HistorySyncResult
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.ServerRefused
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Instant

class KeepAheadTest {
    private fun row(id: String, time: Long, vararg members: String) =
        Chat(id, "Sample", emptyList(), emptyList(), messages = emptyList(), lastActivity = Instant.ofEpochSecond(time), sourceChatIds = members.toList())

    @Test fun photosFollowTheEightNewestInboxRowsIncludingMergedMembers() {
        val rows = listOf(row("messenger:old", 1).copy(pinned = true), row("messenger:spam", 20).copy(spam = true),
            row("messenger:archive", 21).copy(archived = true), row("merged:1", 10, "google-direct:a", "instagram:b", "messenger:c")) +
            (2..8).map { row("messenger:$it", it.toLong()) }
        assertEquals(listOf(listOf("google-direct:a", "messenger:c")) + (8 downTo 2).map { listOf("messenger:$it") },
            AheadPictures.recent(rows))
    }

    @Test
    fun inboxOrderKeepsQuietMembersTogetherEvenAtTheLimit() {
        val pinned = row("merged:pin", 1, "messenger:p", "gvoice:call", "instagram:i").copy(pinned = true)
        val others = (1..197).map { row("messenger:$it", 1000L - it) }
        val last = row("merged:last", 3, "messenger:p", "messenger:a", "messenger:b", "google-direct:c")
        val chats = listOf(row("messenger:archive", 2000).copy(archived = true), row("messenger:spam", 2001).copy(spam = true),
            row("messenger:next", 2), last, pinned) + others.reversed()
        val summaries = chats.flatMap { it.sourceChatIds.ifEmpty { listOf(it.id) } }.associateWith { ChatSummary(id = it, isCallHistory = it == "gvoice:call") }
        assertEquals(listOf("messenger:p", "instagram:i") + others.map { it.id } + listOf("messenger:a", "messenger:b", "google-direct:c"),
            KeepAhead.wanted(chats, summaries))
    }

    @Test
    fun instagramOnlyAsksOnceForAHeldCopyOnAServerThatUnderstandsIt() = runBlocking {
        val asked = mutableListOf<HistorySyncParams>()
        val id = "instagram:sample"
        val memory = object : InboxMemory {
            override fun readHead(): Remembered? = null
            override fun read(): Remembered? = null
            override fun write(remembered: Remembered) {}
            override fun forget() {}
            override fun writeConversation(chatId: String, kept: KeptConversation) = error("No copy was supplied")
        }
        val copies = ThreadCopy(memory, this, {}, { true }, { _, _ -> error("Nothing is opened") })
        suspend fun run(version: Int, answer: () -> HistorySyncResult) =
            KeepAhead.run(version, listOf(id), copies, { asked += it; answer() }, { error("No link pictures") }, {})
        run(33) { error("A server below 34 can ignore heldOnly") }
        for (code in listOf(ErrorCodes.NotReady, ErrorCodes.NotSupported)) run(34) { throw ServerRefused(ProtocolError(code, "Unavailable")) }
        run(34) { HistorySyncResult("e.1", reset = true) }
        assertEquals(List(3) { HistorySyncParams(id, heldOnly = true) }, asked)
    }
}
