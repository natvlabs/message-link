package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.DraftReply
import com.natvlabs.messagelink.model.DraftStanding
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.RowJson
import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.coroutines.async
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.serialization.json.JsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * A conversation's draft on the phone (Drafts), through its interface alone: the shared rows a map, the inbox a fake, and the time the test's own.
 * No sample server and no whole inbox. Run by android/Test-Protocol.ps1.
 */
class DraftsTest {
    private val me = "profile"
    private val sam = "google-direct:sam"
    private val samOnVoice = "google-voice:sam"
    private val dad = "google-direct:dad"
    private val merge = "merged:00000000000000000000000000000001"

    // A wall clock, as the phone's is: the first write of a conversation waits for nothing.
    private val EPOCH = 1_800_000_000_000L

    private fun key(chatId: String) = DraftRows.key(me, chatId, null)!!

    /** The shared rows as the phone holds them: every write lands at once, and each is recorded. */
    private class Rows : DraftWriter {
        val rows = HashMap<String, JsonElement>()
        val writes = ArrayList<Pair<String, JsonElement?>>()
        var pendingKeys = emptySet<String>()
        var refusedKeys = emptySet<String>()
        override fun row(key: String) = rows[key]
        override fun set(key: String, value: JsonElement?) {
            writes += key to value
            if (value == null) rows.remove(key) else rows[key] = value
        }
        override fun pending(key: String) = key in pendingKeys
        override fun refused(key: String) = key in refusedKeys
        override suspend fun flush() {}
    }

    private inner class Inbox(private val rows: Rows) : DraftHost {
        var merges = mapOf<String, List<String>>()
        var route: String? = null
        val held = HashMap<String, List<ChatMessage>>()
        val redrawn = ArrayList<String>()
        override var profile: String? = me
        override val messengerScope: String? = null
        override fun view() = SharedView(rows.rows.toMap(), me)
        override fun membersOf(id: String) = merges[id] ?: listOf(id)
        override fun filingRoute(mergeId: String) = route
        override fun held(chatId: String) = held[chatId].orEmpty()
        override fun shownId(real: String) = real
        override fun realOf(shown: String) = shown
        var onRedraw: (String) -> Unit = {}
        override fun redraw(id: String) { redrawn += id; onRedraw(id) }
        var open: String? = null
        override fun isOpen(id: String) = id == open
        override val rowsWhole = true
        override var rowsCurrent = true
        override fun redrawAll() {}
        override suspend fun ready() {}
        var keeps = true
        override suspend fun keepWrites() = keeps
    }

    private inner class World(scope: TestScope) {
        val rows = Rows()
        val inbox = Inbox(rows)
        val drafts = Drafts(rows, inbox, scope, clock = { EPOCH + scope.testScheduler.currentTime })
        fun shown(id: String) = drafts.shown(id, inbox.view())
        /** The composer of merge [id] has the draft shown, and says so, as it does when it opens on one or takes another device's. */
        fun take(id: String) { shown(id).from?.let { drafts.taken(id, it) } }
        fun written(chatId: String) = inbox.view().draftRow(chatId)
    }

    /** Words show at once and are shared 400 ms after typing pauses, and a conversation is written at most once every 2 s. */
    @Test
    fun typingPausesBeforeTheDraftIsShared() = runTest {
        val w = World(this)
        w.drafts.set(sam, "Hel")
        assertEquals("Hel", w.shown(sam).text)
        advanceTimeBy(300)
        w.drafts.set(sam, "Hello")
        advanceTimeBy(399)
        assertTrue("nothing while typing", w.rows.writes.isEmpty())
        advanceTimeBy(2)
        assertEquals(listOf(key(sam) to DraftRows.value("Hello")), w.rows.writes)

        // Typed again at once: past the pause, it waits out the 2 s since the last write.
        w.drafts.set(sam, "Hello there")
        advanceTimeBy(1_900)
        assertEquals(1, w.rows.writes.size)
        advanceTimeBy(200)
        assertEquals("Hello there", w.written(sam)?.text)
        assertEquals(2, w.rows.writes.size)
    }

    /** Left before the pause is over, the conversation's draft is shared at once. */
    @Test
    fun leavingSharesTheDraftNow() = runTest {
        val w = World(this)
        w.drafts.set(sam, "On my way")
        w.drafts.left(sam)
        assertEquals("On my way", w.written(sam)?.text)
        advanceTimeBy(5_000)
        assertEquals("the timed write was called off", 1, w.rows.writes.size)
    }

    /** A merge's draft follows its route: filed under the member it sends with, and that member's row goes when the route moves to another. */
    @Test
    fun aMergesDraftMovesToAnotherMember() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "See you")
        advanceTimeBy(500)
        assertEquals("See you", w.written(sam)?.text)

        w.inbox.route = samOnVoice
        w.drafts.set(merge, "See you soon")
        advanceTimeBy(3_000)
        assertEquals("See you soon", w.written(samOnVoice)?.text)
        assertNull("the row it moved from goes", w.written(sam))
        assertEquals("See you soon", w.shown(merge).text)
    }

    /**
     * While a merge's route waits on its look-back with none picked, its composer sends with no member, as the PC's has none then: words typed there are
     * filed under no member, not the previews' guess, until the composer has a route, then under that one.
     */
    @Test
    fun aMergesDraftWaitsForItsComposersRoute() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "See you", route = ComposerRoute.Waiting)
        advanceTimeBy(3_000)
        assertTrue("nothing filed under the guess", w.rows.writes.isEmpty())
        assertEquals("the words still show", "See you", w.shown(merge).text)

        w.drafts.route(merge, ComposerRoute.Waiting)
        assertTrue("still none: nothing yet", w.rows.writes.isEmpty())
        w.drafts.route(merge, ComposerRoute.Via(samOnVoice))
        runCurrent()
        assertEquals("See you", w.written(samOnVoice)?.text)
        assertNull(w.written(sam))
        assertEquals(1, w.rows.writes.size)

        // With a route, typing files under it.
        w.drafts.set(merge, "See you soon", route = ComposerRoute.Via(samOnVoice))
        advanceTimeBy(3_000)
        assertEquals("See you soon", w.written(samOnVoice)?.text)
    }

    /** The composer's route is where its draft goes, as on the PC: one it holds (a Send later taken back, one picked) though the list's route is another. */
    @Test
    fun aMergesDraftFilesUnderTheComposersRoute() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "Taken back", route = ComposerRoute.Via(samOnVoice))
        advanceTimeBy(500)
        assertEquals("Taken back", w.written(samOnVoice)?.text)
        assertNull(w.written(sam))
        // Picked while a write is still to come: it goes under the new one.
        w.drafts.set(merge, "Taken back, changed", route = ComposerRoute.Via(samOnVoice))
        w.drafts.route(merge, ComposerRoute.Via(sam))
        advanceTimeBy(3_000)
        assertEquals("Taken back, changed", w.written(sam)?.text)
        assertNull("the row it moved from goes", w.written(samOnVoice))
    }

    /** Taking the words out is no filing: while the route waits the draft still goes from every device once typing pauses, not when a route comes. */
    @Test
    fun erasingAMergesDraftWhileItsRouteWaitsTakesItAway() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.rows.rows[key(samOnVoice)] = DraftRows.value("Saved earlier")!!
        w.take(merge)
        w.drafts.set(merge, "", route = ComposerRoute.Waiting)
        advanceTimeBy(500)
        assertNull(w.written(samOnVoice))
        assertNull(w.shown(merge).text)
    }

    /** Erased with another of its conversations picked than the draft was filed under, and left at once: it is drawn again without the old words. */
    @Test
    fun aMergesDraftErasedUnderAnotherRouteIsDrawnGone() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.rows.rows[key(sam)] = DraftRows.value("Saved earlier")!!
        w.take(merge)
        var drawn: String? = null
        w.inbox.onRedraw = { drawn = w.shown(it).text }
        w.drafts.set(merge, "", route = ComposerRoute.Via(samOnVoice))
        w.drafts.left(merge)
        assertNull(w.written(sam))
        assertNull(drawn)
    }

    /**
     * Left (or unmerged) while the route still waits, the words are not kept in memory alone: they are filed where a merge's draft with no composer goes
     * (its route as the list knows it), as words given back are.
     */
    @Test
    fun leavingAMergeWhoseRouteWaitsFilesItsDraft() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "On my way", route = ComposerRoute.Waiting)
        advanceTimeBy(3_000)
        assertTrue(w.rows.writes.isEmpty())
        w.drafts.left(merge)
        assertEquals("On my way", w.written(sam)?.text)
    }

    /**
     * Kept while its composer stays open (a Send later taken back mid-edit), a merge's draft still goes by the composer's route: words given back after
     * file under it, not the list's. Only the composer leaving ends its word on the route.
     */
    @Test
    fun keepingAMergesDraftWithItsComposerOpenKeepsTheComposersRoute() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.rows.rows[SharedKeys.Merges.keyOf(me)] = RowJson.encodeToJsonElement(
            ListSerializer(MergeRow.serializer()), listOf(MergeRow(merge, "Sam", listOf(ChatSummary(sam), ChatSummary(samOnVoice)))),
        )
        w.drafts.set(merge, "Taken back", route = ComposerRoute.Via(samOnVoice))
        w.drafts.keep(merge)
        assertEquals("Taken back", w.written(samOnVoice)?.text)
        assertEquals(DraftBack.Kept, w.drafts.giveBack(merge, samOnVoice, "Not sent"))
        assertEquals("Taken back\nNot sent", w.written(samOnVoice)?.text)
        assertNull(w.written(sam))

        // Left, a draft with no composer goes by the merge's route as the list knows it.
        w.drafts.left(merge)
        w.drafts.giveBack(merge, samOnVoice, "Later")
        assertEquals("Taken back\nNot sent\nLater", w.written(sam)?.text)
    }

    /** The app going behind may be the last it runs: words held for a merge's route, and a draft still to be shared, are filed then too. */
    @Test
    fun goingBehindFilesWhatWaits() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "Running late", route = ComposerRoute.Waiting)
        advanceTimeBy(3_000)
        w.drafts.set(dad, "Typed just now")
        w.drafts.keepAll()
        assertEquals("Running late", w.written(sam)?.text)
        assertEquals("Typed just now", w.written(dad)?.text)
        advanceTimeBy(5_000)
        assertEquals("nothing written twice", 2, w.rows.writes.size)
    }

    /** A reply chosen while the route waits is a route: the composer sends through the conversation its message came in on, so the draft files there. */
    @Test
    fun aReplyFilesAMergesDraftWhileItsRouteWaits() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = sam
        w.drafts.set(merge, "Yes", DraftReply("m1", "Coming?", samOnVoice), ComposerRoute.Waiting)
        advanceTimeBy(500)
        assertEquals("Yes", w.written(samOnVoice)?.text)
    }

    /** Once the shared row holds the words, it is the draft again: another device's words show, in the conversation on screen too. */
    @Test
    fun anotherDevicesDraftTakesOverOnceTheRowHasTheWords() = runTest {
        val w = World(this)
        w.drafts.set(sam, "Typed here")
        // Not yet written: what is typed here stays.
        w.drafts.letGo()
        assertEquals("Typed here", w.shown(sam).text)
        advanceTimeBy(500)

        w.rows.rows[key(sam)] = DraftRows.value("Typed on the PC")!!
        w.rows.pendingKeys = setOf(key(sam))
        w.drafts.letGo()
        assertEquals("a write still on its way", "Typed here", w.shown(sam).text)
        w.rows.pendingKeys = emptySet()
        w.inbox.open = sam
        w.drafts.letGo()
        assertEquals("Typed on the PC", w.shown(sam).text)
        assertTrue(sam in w.inbox.redrawn)
    }

    /**
     * Leaving a conversation whose draft the shared row already holds writes nothing: the row stays as it was, words and reply. The screen's way out hands the
     * draft back first (letGo) and tells the composer's leaving after (left).
     */
    @Test
    fun leavingKeepsADraftAlreadyShared() = runTest {
        val w = World(this)
        val reply = DraftReply("m1", "Dinner?", sam)
        w.drafts.set(sam, "On my way", reply)
        advanceTimeBy(500)
        val saved = w.rows.rows[key(sam)]
        assertEquals(DraftRows.value("On my way", "m1", "Dinner?"), saved)

        w.drafts.letGo()
        w.drafts.left(sam)
        advanceTimeBy(5_000)
        assertEquals(saved, w.rows.rows[key(sam)])
        assertEquals(ShownDraft("On my way", reply), w.shown(sam))
        assertEquals("written once", 1, w.rows.writes.size)
    }

    /** What another device wrote since this phone's last word on the draft stays when the phone leaves, whether the phone's words were shared or erased. */
    @Test
    fun leavingKeepsAnotherDevicesNewerDraft() = runTest {
        val w = World(this)
        val newer = DraftRows.value("Typed on the PC")!!
        w.drafts.set(sam, "Typed here")
        w.drafts.set(dad, "Typed here")
        advanceTimeBy(500)
        w.drafts.set(dad, "")
        advanceTimeBy(3_000)
        assertNull("erased on every device", w.written(dad))
        for (id in listOf(sam, dad)) {
            w.rows.rows[key(id)] = newer
            w.drafts.letGo()
            w.drafts.left(id)
            assertEquals(newer, w.rows.rows[key(id)])
            assertEquals("Typed on the PC", w.shown(id).text)
        }
    }

    /** Words whose write found no profile to file them under are still owed: leaving files them once it is known, and so does the app going behind. */
    @Test
    fun wordsTypedBeforeTheProfileIsKnownAreFiledLater() = runTest {
        val w = World(this)
        w.inbox.profile = null
        w.drafts.set(sam, "Typed early")
        w.drafts.set(dad, "Early too")
        advanceTimeBy(3_000)
        assertTrue(w.rows.writes.isEmpty())
        w.inbox.profile = me
        w.drafts.left(sam)
        assertEquals("Typed early", w.written(sam)?.text)
        w.drafts.keepAll()
        assertEquals("Early too", w.written(dad)?.text)
    }

    /**
     * The open conversation's box is told when its draft is the server's row and nothing from here waits, as of which word from here: not before the pause,
     * nor while the write is on its way or the rows are behind, and apart when the server refused it. Any other conversation's says nothing.
     */
    @Test
    fun theOpenDraftSaysHowItStands() = runTest {
        val w = World(this)
        fun standing() = w.shown(sam).standing
        assertNull("not open", standing())
        w.inbox.open = sam
        assertEquals(DraftStanding(DraftStanding.State.Shared, 0), standing())
        w.drafts.set(sam, "Typed here")
        w.rows.pendingKeys = setOf(key(sam))
        assertEquals(DraftStanding(DraftStanding.State.Waiting, 1), standing())
        advanceTimeBy(500)
        w.drafts.letGo()
        assertEquals("on its way", DraftStanding.State.Waiting, standing()?.state)
        w.rows.pendingKeys = emptySet()
        w.drafts.letGo()
        assertEquals(DraftStanding(DraftStanding.State.Shared, 1), standing())
        w.inbox.rowsCurrent = false
        assertEquals("no connection", DraftStanding.State.Waiting, standing()?.state)
        w.inbox.rowsCurrent = true
        w.rows.refusedKeys = setOf(key(sam))
        assertEquals(DraftStanding.State.Refused, standing()?.state)
        w.rows.refusedKeys = emptySet()
        w.inbox.profile = null
        assertNull("whose draft it is is not known", standing())
    }

    /** Drawn as they are taken out, words or a reply alone still in the row are not the draft as it stands: the taking out is on its way. */
    @Test
    fun aDraftTakenOutIsDrawnAsWaiting() = runTest {
        val w = World(this)
        w.inbox.open = sam
        val drawn = ArrayList<DraftStanding?>()
        w.inbox.onRedraw = { drawn += w.shown(it).standing }
        for (draft in listOf(DraftRows.value("On my way"), DraftRows.value("", "m1", "Dinner?"))) {
            w.rows.rows[key(sam)] = draft!!
            drawn.clear()
            w.drafts.set(sam, "")
            assertEquals(listOf(DraftStanding.State.Waiting), drawn.map { it?.state })
            advanceTimeBy(3_000)
            assertEquals(DraftStanding.State.Shared, drawn.last()?.state)
            assertNull(w.written(sam))
        }
    }

    /** Typed back to what the row holds already, nothing is written and no answer comes: the draft is the row's again all the same. */
    @Test
    fun wordsTheRowHoldsAlreadyAreSharedAtOnce() = runTest {
        val w = World(this)
        w.inbox.open = sam
        w.rows.rows[key(sam)] = DraftRows.value("On my way")!!
        w.drafts.set(sam, "On my way")
        advanceTimeBy(500)
        assertTrue(w.rows.writes.isEmpty())
        assertEquals(DraftStanding(DraftStanding.State.Shared, 1), w.shown(sam).standing)
    }

    /**
     * In an open merge the draft written here is the one shown once the row has it, though another of its conversations holds one too. Sent from another
     * device it gives way to that one, and once the composer has that, what is typed on it leaves no copy behind. Sent from here, the other one is not the
     * emptied box's to take.
     */
    @Test
    fun anOpenMergeShowsTheDraftWrittenHereFirst() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.open = merge
        val here = ComposerRoute.Via(samOnVoice)
        w.drafts.route(merge, here)
        w.drafts.clear(merge)
        w.rows.rows[key(sam)] = DraftRows.value("Another")!!
        assertEquals("sent from here", DraftStanding.State.Waiting, w.shown(merge).standing?.state)

        w.drafts.set(merge, "Typed here", route = here)
        advanceTimeBy(3_000)
        w.drafts.letGo()
        assertEquals("Typed here", w.shown(merge).text)
        assertEquals(samOnVoice, w.shown(merge).from)
        assertEquals(DraftStanding.State.Shared, w.shown(merge).standing?.state)

        w.rows.rows.remove(key(samOnVoice))
        w.drafts.letGo()
        assertEquals("Another", w.shown(merge).text)
        assertEquals(DraftStanding.State.Shared, w.shown(merge).standing?.state)
        w.take(merge)
        w.drafts.set(merge, "Another, longer", route = here)
        advanceTimeBy(3_000)
        assertEquals("Another, longer", w.written(samOnVoice)?.text)
        assertNull("the row it moved from goes", w.written(sam))
    }

    /** A reply chosen with no words is the shared row's again too, once the row has it: used or canceled on another device, it goes here as well. */
    @Test
    fun aReplyAloneFollowsTheRowOnceTheRowHasIt() = runTest {
        val w = World(this)
        val reply = DraftReply("m1", "Dinner?", sam)
        w.drafts.set(sam, "", reply)
        w.drafts.set(dad, "", DraftReply("m2", "Lunch?", dad))
        advanceTimeBy(500)
        w.drafts.letGo()
        assertEquals("the row holds it", reply, w.shown(sam).reply)

        w.drafts.set(sam, "", reply)
        advanceTimeBy(3_000)
        w.rows.rows.remove(key(sam))
        w.rows.rows[key(dad)] = DraftRows.value("Typed on the PC", "m3", "Coffee?")!!
        w.drafts.letGo()
        assertEquals(ShownDraft(null, null), w.shown(sam))
        assertEquals(ShownDraft("Typed on the PC", DraftReply("m3", "Coffee?", dad)), w.shown(dad))
    }

    /**
     * A merge's draft from another device goes from the member it is under once its words are sent or written on here, though this phone filed an earlier
     * draft under another member: what it filed is forgotten once that draft is gone and its composer has left.
     */
    @Test
    fun aMergesDraftFromAnotherDeviceLeavesItsMember() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice))
        w.inbox.route = samOnVoice
        val here = ComposerRoute.Via(samOnVoice)
        fun visit(change: () -> Unit) {
            w.take(merge)
            w.drafts.route(merge, here)
            change()
            advanceTimeBy(3_000)
            w.drafts.letGo()
            w.drafts.left(merge)
        }
        visit { w.drafts.set(merge, "Sent from here", route = here); w.drafts.clear(merge) }
        assertNull(w.written(samOnVoice))

        w.rows.rows[key(sam)] = DraftRows.value("From the PC")!!
        assertEquals("From the PC", w.shown(merge).text)
        visit { w.drafts.clear(merge) }
        assertNull("sent, it is no draft anywhere", w.written(sam))
        assertNull(w.shown(merge).text)

        w.rows.rows[key(sam)] = DraftRows.value("From the PC")!!
        visit { w.drafts.set(merge, "From the PC, and here", route = here) }
        assertEquals("From the PC, and here", w.written(samOnVoice)?.text)
        assertNull("the row it moved from goes", w.written(sam))
    }

    /** A send takes one draft of a merge: the box emptied after it is no word on the draft another of its conversations holds. */
    @Test
    fun aMergesOtherDraftOutlivesASend() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(sam, samOnVoice, dad))
        val here = ComposerRoute.Via(samOnVoice)
        w.rows.rows[key(sam)] = DraftRows.value("The one shown")!!
        w.rows.rows[key(dad)] = DraftRows.value("Another")!!
        w.take(merge)
        w.drafts.route(merge, here)
        w.drafts.clear(merge)
        w.drafts.set(merge, "", route = here)
        advanceTimeBy(3_000)
        w.drafts.left(merge)
        assertNull(w.written(sam))
        assertEquals("Another", w.written(dad)?.text)
    }

    /** An added Messenger account's draft is read where it is filed: it shows once the phone lets go of it, and words given back join it. */
    @Test
    fun anAddedMessengerAccountsDraftIsFound() = runTest {
        val w = World(this)
        val pat = "messenger:account:" + "a".repeat(32) + ":pat"
        w.drafts.set(pat, "Typed here")
        advanceTimeBy(500)
        w.drafts.letGo()
        assertEquals("Typed here", w.shown(pat).text)
        w.drafts.giveBack(pat, pat, "Not sent")
        assertEquals(DraftRows.value("Typed here\nNot sent"), w.rows.rows[key(pat)])
    }

    /** Words that did not go come back after what the draft holds, with the message they answered, and an open composer is told. */
    @Test
    fun aRepliesWordsAreGivenBack() = runTest {
        val w = World(this)
        w.drafts.set(sam, "Also")
        val back = async { w.drafts.wordsBack.first() }
        runCurrent()
        // The message is held: the reply is worded as the PC words it, and names the conversation it is in.
        val message = ChatMessage(id = "m1", chatId = sam, text = "Dinner at the usual place?", type = "text")
        w.inbox.held[sam] = listOf(message)
        val reply = DraftReply("m1", DraftRows.replyPreview(message), sam)
        assertEquals(DraftBack.Kept, w.drafts.giveBack(sam, sam, "Yes, at seven", DraftReply("m1", "Dinner?"), via = sam))
        assertEquals(WordsBack(sam, "Also\nYes, at seven", reply, sam), back.await())
        assertEquals(ShownDraft("Also\nYes, at seven", reply), w.shown(sam))
        assertEquals(DraftRows.value("Also\nYes, at seven", "m1", reply.preview), w.rows.rows[key(sam)])

        // The same words again (a send the app ended before clearing them for) are not added twice.
        w.drafts.giveBack(sam, sam, "Also\nYes, at seven")
        assertEquals("Also\nYes, at seven", w.shown(sam).text)
    }

    /** A reply whose message is not held and whose words weren't kept saves none: the stand-in is only shown, so the PC's draft keeps its own. */
    @Test
    fun aReplyWithNoKeptWordsSavesNone() = runTest {
        val w = World(this)
        assertEquals(DraftBack.Kept, w.drafts.giveBack(sam, sam, "Yes", DraftReply("gone", null), via = sam))
        assertEquals(DraftRows.value("Yes", "gone", null), w.rows.rows[key(sam)])
    }

    /**
     * Words come back only to a draft that can be filed, and are kept only once the phone has kept it: one whose profile isn't known yet takes nothing,
     * and one the phone can't keep holds them in memory alone, which its caller is told so it keeps them too.
     */
    @Test
    fun wordsBackSayWhetherTheyAreKept() = runTest {
        val w = World(this)
        w.inbox.profile = null
        assertEquals(DraftBack.NotFiled, w.drafts.giveBack(sam, sam, "Home by six"))
        assertNull(w.shown(sam).text)
        assertTrue(w.rows.writes.isEmpty())
        w.inbox.profile = me
        w.inbox.keeps = false
        assertEquals(DraftBack.NotKept, w.drafts.giveBack(sam, sam, "Home by six"))
        assertEquals("Home by six", w.shown(sam).text)
        w.inbox.keeps = true
        assertEquals(DraftBack.Kept, w.drafts.giveBack(sam, sam, "Home by six"))
        assertEquals("the same words not added twice", "Home by six", w.shown(sam).text)
    }

    /** Words sent from a merge their conversation has since left go back to that conversation's own draft, not to the merge's. */
    @Test
    fun wordsBackGoToTheirConversationOnceItLeftItsMerge() = runTest {
        val w = World(this)
        w.inbox.merges = mapOf(merge to listOf(samOnVoice))
        assertEquals(DraftBack.Kept, w.drafts.giveBack(merge, sam, "From a merge"))
        assertEquals("From a merge", w.shown(sam).text)
        assertNull(w.shown(merge).text)
    }

    /** A send clears its draft only as it stood when Send was pressed: words typed since stay. */
    @Test
    fun aSentDraftClearsOnlyTheEditItTook() = runTest {
        val w = World(this)
        w.drafts.set(sam, "Sent words")
        advanceTimeBy(500)
        val pressed = w.drafts.edit(sam)
        w.drafts.set(sam, "Typed since")
        w.drafts.clearSent(sam, pressed)
        assertEquals("Typed since", w.shown(sam).text)

        val again = w.drafts.edit(sam)
        w.drafts.clearSent(sam, again)
        assertNull(w.shown(sam).text)
        assertNull("gone on every device", w.written(sam))
        advanceTimeBy(5_000)
        assertNull("the timed write was called off", w.written(sam))
    }
}
