package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Service
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Test

/** How far back a screen looking for something reads a conversation by itself, counted over one with no end of older messages. */
class OlderPagesTest {
    private val messenger = Chat("messenger:a", "Sample", emptyList(), listOf(Member(Service.Messenger, chatId = "messenger:a")), messages = emptyList(), olderAvailable = true)
    private val instagram = Chat("instagram:k:chat:a", "Sample", emptyList(), listOf(Member(Service.Instagram, chatId = "instagram:k:chat:a")), messages = emptyList(), olderAvailable = true)
    private val merged = Chat("merged:a", "Sample", emptyList(), messenger.members + instagram.members, messages = emptyList(), olderAvailable = true,
        sourceChatIds = listOf(messenger.id, instagram.id))
    /** A merge whose Instagram conversation takes no message, so it is no member to send through, but its older pages are read with the rest. */
    private val readOnly = merged.copy(id = "merged:b", members = messenger.members)

    /** Counts the pages asked for; each is one history.older, about three requests where the server reads it from Instagram (50 messages, 20 at a time). */
    private inner class Counted(var chat: Chat, private val pages: Int = Int.MAX_VALUE, private val comes: Boolean = true) {
        var asked = 0
        val older = OlderPages({ chat.takeIf { c -> c.id == it } }, {
            asked++
            if (comes && asked >= pages) chat = chat.copy(olderAvailable = false)
            comes
        })
        suspend fun look(reason: OlderFor, found: () -> Boolean = { false }) = older.look(chat.id, reason, found)
    }

    private suspend fun asked(chat: Chat, reason: OlderFor) = Counted(chat).also { assertEquals(OlderEnd.Limit, it.look(reason)) }.asked

    @Test
    fun detailsReadsNothingByItselfWhereInstagramIsPartOfTheConversation() = runTest {
        assertEquals("Instagram alone, merged, and merged but read-only", listOf(0, 0, 0), listOf(instagram, merged, readOnly).map { asked(it, OlderFor.Filling) })
        assertEquals("elsewhere as many as the PC's gallery", 5, asked(messenger, OlderFor.Filling))
    }

    @Test
    fun aPhotoOrAMessageAskedForIsLookedForInAFewPagesOfInstagram() = runTest {
        for (reason in listOf(OlderFor.Photo, OlderFor.Message)) {
            assertEquals("$reason", listOf(3, 3, 3), listOf(instagram, merged, readOnly).map { asked(it, reason) })
            assertEquals("$reason elsewhere", 10, asked(messenger, reason))
        }
    }

    @Test
    fun aQuoteIsNeverLookedForOnInstagram() = runTest {
        assertEquals(listOf(0, 0, 0), listOf(instagram, merged, readOnly).map { asked(it, OlderFor.Quote) })
        assertEquals(3, asked(messenger, OlderFor.Quote))
    }

    @Test
    fun aLookEndsAsSoonAsItCan() = runTest {
        val there = Counted(messenger)
        assertEquals(OlderEnd.Found, there.look(OlderFor.Message) { true })
        assertEquals("already there", 0, there.asked)
        val second = Counted(messenger)
        assertEquals(OlderEnd.Found, second.look(OlderFor.Message) { second.asked == 2 })
        assertEquals(2, second.asked)
        val short = Counted(messenger, pages = 2)
        assertEquals(OlderEnd.Start, short.look(OlderFor.Message))
        assertEquals("read to its start", 2, short.asked)
        val failing = Counted(instagram, comes = false)
        assertEquals(OlderEnd.Failed, failing.look(OlderFor.Message))
        assertEquals("a page that did not come is not asked again", 1, failing.asked)
    }

    /** The rows a page brought are drawn a moment after it answers: looked for until then, not in another page. */
    @Test
    fun aPageIsGivenTimeToBeDrawn() = runTest {
        val slow = Counted(messenger)
        var looks = 0
        assertEquals(OlderEnd.Found, slow.look(OlderFor.Quote) { slow.asked == 1 && ++looks > 5 })
        assertEquals(1, slow.asked)
    }

    /** A conversation merged with an Instagram one while it is looked through is read no further. */
    @Test
    fun aMergeWithInstagramMeanwhileStopsIt() = runTest {
        val joined = Counted(messenger)
        assertEquals(OlderEnd.Limit, joined.look(OlderFor.Filling) {
            if (joined.asked == 2) joined.chat = messenger.copy(sourceChatIds = readOnly.sourceChatIds)
            false
        })
        assertEquals(2, joined.asked)
    }
}
