package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Service
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** How far back a screen looking for something reads a conversation by itself, counted over one with no end of older messages. */
@OptIn(kotlinx.coroutines.ExperimentalCoroutinesApi::class)
class OlderPagesTest {
    private val messenger = Chat("messenger:a", "Sample", emptyList(), listOf(Member(Service.Messenger, chatId = "messenger:a")), messages = emptyList(), olderAvailable = true)
    private val instagram = Chat("instagram:k:chat:a", "Sample", emptyList(), listOf(Member(Service.Instagram, chatId = "instagram:k:chat:a")), messages = emptyList(), olderAvailable = true)
    private val merged = Chat("merged:a", "Sample", emptyList(), messenger.members + instagram.members, messages = emptyList(), olderAvailable = true,
        sourceChatIds = listOf(messenger.id, instagram.id))
    /** A merge whose Instagram conversation takes no message, so it is no member to send through, but its older pages are read with the rest. */
    private val readOnly = merged.copy(id = "merged:b", members = messenger.members)

    /** Counts the pages asked for; each is one history.older, about three requests where the server reads it from Instagram (50 messages, 20 at a time). */
    private inner class Counted(var chat: Chat, private val pages: Int = Int.MAX_VALUE, private val comes: Boolean = true, private val read: () -> Unit = {}) {
        var asked = 0
        val older = OlderPages({ chat.takeIf { c -> c.id == it } }, {
            asked++
            read()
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

    /** Details open over [chat], its grid as [steps] leave it in turn, each settled before the next: the pages read by itself, and how it last stood. */
    private suspend fun TestScope.opened(chat: Counted, vararg steps: OlderRoom): Pair<Int, OlderEnd?> {
        val room = MutableStateFlow(OlderRoom.Short)
        var last: OlderEnd? = null
        val open = launch { chat.older.fill(chat.chat.id, room) { last = it } }
        advanceUntilIdle()
        for (step in steps) { room.value = step; advanceUntilIdle() }
        open.cancel()
        return chat.asked to last
    }

    /** A photo opened over the grid and closed is a pause: one opening of Details reads its few pages once, however many photos are looked at. */
    @Test
    fun photosOpenedAndClosedNeverStartTheCountAgain() = runTest {
        val nine = Array(18) { if (it % 2 == 0) OlderRoom.Covered else OlderRoom.Short }
        assertEquals(5 to OlderEnd.Limit, opened(Counted(messenger), *nine))
        assertEquals("nor on Instagram", listOf(0, 0, 0), listOf(instagram, merged, readOnly).map { opened(Counted(it), *nine).first })
    }

    /** Nor does a grid scrolled away from its end and back, though it goes on by itself while there are pages left to read. */
    @Test
    fun aGridScrolledToItsEndAgainGoesOnFromTheCountItHad() = runTest {
        val away = Array(18) { if (it % 2 == 0) OlderRoom.Filled else OlderRoom.Short }
        assertEquals(5 to OlderEnd.Limit, opened(Counted(messenger), *away))
        // Each page here fills the grid until it is scrolled to its end again.
        val room = MutableStateFlow(OlderRoom.Short)
        val chat = Counted(messenger) { room.value = OlderRoom.Filled }
        val open = launch { chat.older.fill(messenger.id, room) {} }
        val read = List(9) { room.value = OlderRoom.Short; advanceUntilIdle(); chat.asked }
        open.cancel()
        assertEquals(listOf(1, 2, 3, 4, 5, 5, 5, 5, 5), read)
    }

    /** A page that did not come is asked for again only once the grid was filled or scrolled away, not for a photo opened over it. */
    @Test
    fun aPageThatFailedIsNotAskedAgainForAPhotoClosed() = runTest {
        assertEquals(1 to OlderEnd.Failed, opened(Counted(messenger, comes = false), OlderRoom.Covered, OlderRoom.Short, OlderRoom.Covered, OlderRoom.Short))
        assertEquals(2 to OlderEnd.Failed, opened(Counted(messenger, comes = false), OlderRoom.Filled, OlderRoom.Short))
    }

    /** The rows a page brought are drawn a moment after it answers: looked for until then, not in another page. */
    @Test
    fun aPageIsGivenTimeToBeDrawn() = runTest {
        val slow = Counted(messenger)
        var looks = 0
        assertEquals(OlderEnd.Found, slow.look(OlderFor.Quote) { slow.asked == 1 && ++looks > 5 })
        assertEquals(1, slow.asked)
    }

    // A page's one message, further back than the last's.
    private fun reached(chat: Chat, page: Int) = chat.copy(messages = listOf(com.natvlabs.messagelink.model.Message("page$page", false, null, Service.Messenger, null,
        com.natvlabs.messagelink.model.Body.Text("Sample"), java.time.Instant.parse("2026-12-01T12:00:00Z"))) + chat.messages)

    /** A slow phone takes over a second to make a page's rows, and a few frames more to draw them: they are waited for, not read past. */
    @Test
    fun aSlowPhoneReadsNoPageMoreThanItNeeds() = runTest {
        var drawn = false
        lateinit var slow: Counted
        slow = Counted(messenger) { launch { delay(1_200); slow.chat = reached(slow.chat, slow.asked); delay(100); drawn = true } }
        assertEquals(OlderEnd.Found, slow.look(OlderFor.Quote) { drawn })
        assertEquals(1, slow.asked)
    }

    /** A page that came soon with nothing looked for in it holds the next back only for its drawing, not for as long as a slow one may take. */
    @Test
    fun aPageDrawnWithoutItDoesNotHoldTheNext() = runTest {
        lateinit var quick: Counted
        quick = Counted(messenger) { launch { delay(100); quick.chat = reached(quick.chat, quick.asked) } }
        assertEquals(OlderEnd.Limit, quick.look(OlderFor.Quote))
        assertEquals(3, quick.asked)
        assertTrue("took ${testScheduler.currentTime} ms", testScheduler.currentTime <= 3 * 450)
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
