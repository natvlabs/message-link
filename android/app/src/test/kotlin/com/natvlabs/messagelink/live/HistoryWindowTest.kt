package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.HistoryWindowReply
import com.natvlabs.messagelink.protocol.MessageReaction
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** A window of older history over a made-up server's kept messages: how it opens, grows and meets the conversation's own messages. */
class HistoryWindowTest {
    private val start = Instant.parse("2020-01-01T00:00:00Z")
    private fun m(chat: String, n: Int, minute: Int = n) =
        ChatMessage(id = "$chat$n", chatId = chat, timestamp = start.plusSeconds(minute * 60L), sortKey = "%05d".format(n), text = "$n")

    /** What the server keeps of each conversation; one not here refuses, as Instagram does. */
    private inner class Kept(var chats: Map<String, List<ChatMessage>>) {
        val asked = ArrayList<String>()
        var failing: String? = null
        suspend fun read(member: String, at: Instant, older: Int, newer: Int): HistoryWindowReply? {
            asked += member
            val all = chats[member]?.takeIf { member != failing } ?: return null
            val before = all.filter { it.timestamp < at }
            val after = all.filter { it.timestamp >= at }
            return HistoryWindowReply(before.takeLast(older) + after.take(newer), before.size > older, after.size > newer)
        }
    }

    private fun at(message: ChatMessage, listId: String = message.chatId) = OpenAt(listId, message.id, message.chatId, message.timestamp)
    private fun wholeRun(messages: List<ChatMessage>) = messages.zipWithNext().all { (a, b) -> b.text!!.toInt() == a.text!!.toInt() + 1 }

    @Test
    fun opensAroundAMessageAtAnyDepthInOneRead() = runBlocking<Unit> {
        val all = (0 until 5000).map { m("a", it) }
        val kept = Kept(mapOf("a" to all))
        val window = HistoryWindow("a", kept::read)
        assertTrue(window.open(listOf("a"), at(all[700])))
        assertEquals(listOf("a"), kept.asked)
        assertEquals("a640", window.messages.first().id)
        assertEquals("a879", window.messages.last().id)
        val live = all.takeLast(50)
        assertTrue(window.moreOlder && window.moreNewer(live))
        assertFalse(window.atNewest(live))
    }

    @Test
    fun aMessageNoWindowHoldsOpensNone() = runBlocking<Unit> {
        val kept = Kept(mapOf("a" to (100 until 200).map { m("a", it) }))
        assertFalse("kept only from later on", HistoryWindow("a", kept::read).open(listOf("a"), at(m("a", 20))))
        assertFalse("not kept at all", HistoryWindow("b", kept::read).open(listOf("b"), at(m("b", 20))))
    }

    @Test
    fun growsBothWaysWithNoGapToTheConversationsOwnNewest() = runBlocking<Unit> {
        val all = (0 until 1000).map { m("a", it) }
        val kept = Kept(mapOf("a" to all))
        val window = HistoryWindow("a", kept::read)
        window.open(listOf("a"), at(all[300]))
        var live = all.takeLast(200)
        repeat(100) { if (window.moreOlder) window.older() }
        assertEquals("a0", window.messages.first().id)
        var reads = 0
        while (window.moreNewer(live)) { val before = kept.asked.size; window.newer { live }; reads += kept.asked.size - before }
        assertTrue(window.atNewest(live))
        assertEquals(1000, window.messages.size)
        assertTrue(wholeRun(window.messages))
        // 480 to 799 is read from the server, at most a page past where the two meet; the rest is the conversation's own.
        assertEquals(6, reads)
        // Something arrives: the window is no longer at the newest, and goes on into it with nothing read.
        live = live + m("a", 1000)
        assertFalse(window.atNewest(live))
        assertTrue(window.moreNewer(live))
        window.newer { live }
        assertTrue(window.atNewest(live))
    }

    @Test
    fun aMergeReadsItsMembersTogetherAndPassesOverOneNotKept() = runBlocking<Unit> {
        val a = (0 until 900).map { m("a", it, it * 2) }
        val b = (0 until 300).map { m("b", it, it * 6 + 1) }
        val call = ChatMessage(id = "call", chatId = "v", timestamp = start.plusSeconds(601 * 60L), sortKey = "", text = "0")
        val kept = Kept(mapOf("a" to a, "b" to b))
        val window = HistoryWindow("merged:x", kept::read, calls = { listOf(call) })
        assertTrue(window.open(listOf("a", "b", "instagram"), at(a[300], "merged:x")))
        fun whole() = (a + b + call).filter { it.timestamp >= window.messages.first().timestamp && it.timestamp <= window.messages.last().timestamp }.sortedWith(WholeHistory.order)
        assertEquals("nothing of either member missing between its ends", whole().map { it.id }, window.messages.map { it.id })
        kept.asked.clear()
        window.older(); window.newer { emptyList() }
        assertEquals("the one that keeps nothing is not asked again", setOf("a", "b"), kept.asked.toSet())
        assertEquals(whole().map { it.id }, window.messages.map { it.id })
        // A member that does not answer: nothing joins, rather than a stretch without it.
        kept.failing = "b"
        val before = window.messages
        assertFalse(window.older())
        assertFalse(window.newer { emptyList() })
        assertEquals(before, window.messages)
        assertTrue(window.moreOlder)
    }

    @Test
    fun besideTheConversationsOwnMessagesItDrawsEveryMember() = runBlocking<Unit> {
        // Instagram keeps nothing around the moment, but the conversation itself has read its messages, which fall between the other's.
        val a = (0 until 300).map { m("a", it, it * 2) }
        val instagram = (0 until 300).map { m("i", it, it * 2 + 1) }
        val window = HistoryWindow("merged:x", Kept(mapOf("a" to a))::read)
        assertTrue(window.open(listOf("a", "i"), at(a[50], "merged:x")))
        val live = (a + instagram).sortedWith(WholeHistory.order).takeLast(200)
        while (window.moreNewer(live)) window.newer { live }
        assertEquals("none of either is passed over", live.map { it.id }, window.drawn(live).takeLast(200).map { it.id })
        assertEquals("before them, as it was read", a.take(200).map { it.id }, window.drawn(live).dropLast(200).map { it.id })
    }

    @Test
    fun aSearchResultInAMemberNotKeptOpensNoWindow() = runBlocking<Unit> {
        val kept = Kept(mapOf("a" to (0 until 500).map { m("a", it) }))
        assertFalse(HistoryWindow("merged:x", kept::read).open(listOf("a", "instagram"), at(m("instagram", 40), "merged:x")))
    }

    @Test
    fun messagesOfOneMomentAreNeverSplit() = runBlocking<Unit> {
        // Three messages each minute: a page is asked for by its time alone, so one cut inside a minute would skip the rest of it.
        val all = (0 until 900).map { m("a", it, it / 3) }
        // As the server answers: a page takes the whole of the moment it ends in.
        val window = HistoryWindow("a", { _, at, older, newer ->
            val before = all.filter { it.timestamp < at }
            val after = all.filter { it.timestamp >= at }
            val first = before.takeLast(older).firstOrNull()?.timestamp
            val last = after.take(newer).lastOrNull()?.timestamp
            val shown = (if (first == null) emptyList() else before.filter { it.timestamp >= first }) + if (last == null) emptyList() else after.filter { it.timestamp <= last }
            HistoryWindowReply(shown, before.isNotEmpty() && shown.first() !== all.first(), after.isNotEmpty() && shown.last() !== all.last())
        })
        assertTrue(window.open(listOf("a"), at(all[401])))
        repeat(30) { window.older(); window.newer { emptyList() } }
        assertEquals(all.map { it.id }, window.messages.map { it.id })
    }

    @Test
    fun drawsTheConversationsOwnCopyAndTakesChanges() = runBlocking<Unit> {
        val all = (0 until 100).map { m("a", it) }
        val tokens = ArrayList<String>()
        val window = HistoryWindow("a", { _, _, _, _ -> HistoryWindowReply(all, refresh = "token") }, refresh = { tokens += it })
        window.open(listOf("a"), at(all[10]))
        assertEquals(listOf("token"), tokens)
        val live = all.takeLast(20).map { it.copy(text = "edited") }
        assertEquals("edited", window.drawn(live).last().text)
        assertEquals("10", window.drawn(live)[10].text)
        window.replace("a", listOf(all[5].copy(text = "fresher"), m("a", 5000)), removed = listOf("a6"))
        assertEquals("fresher", window.message("a", "a5")!!.text)
        assertEquals("one it lacks is not added, one that went is taken out", 99, window.messages.size)
        window.replace("other", listOf(all[7].copy(chatId = "other", text = "not this one")))
        assertEquals("7", window.message("a", "a7")!!.text)
    }

    @Test
    fun aReactionMadeHereTakesThePlaceOfTheOneBefore() {
        val chat = ChatSummary(id = "a", accountId = "account", participants = listOf(ChatParticipant("me", isSelf = true), ChatParticipant("them")))
        val theirs = MessageReaction("😂", "them")
        val message = m("a", 1).copy(reactions = listOf(theirs, MessageReaction("👍", "me")))
        assertEquals(listOf("😂", "❤"), message.reacted("❤", remove = false, chat).reactions.map { it.key })
        assertEquals("taken off again", listOf(theirs), message.reacted("❤", remove = false, chat).reacted("❤", remove = true, chat).reactions)
    }

    @Test
    fun onePageAtATimeEachWay() = runBlocking<Unit> {
        val all = (0 until 1000).map { m("a", it) }
        val kept = Kept(mapOf("a" to all))
        var gate: CompletableDeferred<Unit>? = null
        val window = HistoryWindow("a", { member, at, older, newer -> gate?.await(); kept.read(member, at, older, newer) })
        window.open(listOf("a"), at(all[500]))
        kept.asked.clear()
        gate = CompletableDeferred()
        val first = async { window.older() }
        val second = async { window.older() }
        yield()
        gate!!.complete(Unit)
        assertTrue(first.await() && second.await())
        assertEquals(1, kept.asked.size)
    }
}
