package com.natvlabs.messagelink

import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import com.natvlabs.messagelink.live.LiveInbox
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class OpenRequestLineTest {
    // A conversation asked for (a tapped notification, a search result, a share): how long it waited, whether the list had rows, whether it slid in,
    // and from where.
    @Test fun saysWaitListedAnimatedAndWhereFrom() {
        fun line(waited: Long, listed: Boolean, animated: Boolean, via: OpenRequest.Via) = OpenRequest("a", via, 100, listed).line(100 + waited, animated)
        assertEquals("open request waited_ms=1240 listed=no animated=yes via=notification", line(1240, false, true, OpenRequest.Via.Notification))
        assertEquals("open request waited_ms=16 listed=yes animated=yes via=search", line(16, true, true, OpenRequest.Via.Search))
        assertEquals("open request waited_ms=40 listed=yes animated=no via=share", line(40, true, false, OpenRequest.Via.Share))
    }

    // A share or an sms: link opens its conversation unread, whatever app sent it; one the person tapped is read. Asked for before there is an inbox (a
    // cold start), and opened as the merge the list shows it in.
    @Test fun whatAnotherAppOpensIsNotReadUntilTouched() {
        for (via in OpenRequest.Via.entries) {
            val request = OpenRequest("dad", via, 0, listed = false)
            val gate = com.natvlabs.messagelink.live.ReadGate { listOf("dad", "dad-text") }
            request.opening("merge:dad", { id, another -> if (another) gate.hold(id) else gate.touched(id) }) { _, _ -> }
            gate.open("merge:dad")
            val another = via == OpenRequest.Via.Share || via == OpenRequest.Via.Texting
            assertEquals(via.word, another, gate.heldBack("merge:dad", explicit = false))
            assertEquals(via.word, !another, gate.readsEarly("merge:dad"))
            gate.touched("merge:dad")
            assertFalse(via.word, gate.heldBack("merge:dad", explicit = false))
        }
    }

    // What another app sent waits with the request: filed as it was asked for, it would stay under the id of a conversation merged before it opened.
    @Test fun whatWasSentIsFiledWhereItOpens() {
        val sent = InboxStore.Shared("Running late", emptyList(), null)
        val filed = mutableListOf<Pair<String, InboxStore.Shared>>()
        OpenRequest("dad", OpenRequest.Via.Share, 0, listed = true, sent).opening("merge:dad", { _, _ -> }) { id, words -> filed += id to words }
        assertEquals(listOf("merge:dad" to sent), filed)
        OpenRequest("dad", OpenRequest.Via.Notification, 0, listed = true).opening("dad", { _, _ -> }) { id, words -> filed += id to words }
        assertEquals("nothing sent, nothing filed", 1, filed.size)
    }

    // Two shares can come before the composer opens, one asked for by the service's own id before the list had it and one by the merge's: neither goes
    // without a word, and both reach the merge's composer in order.
    @Test fun everyShareWaitsForItsComposer() {
        var merge: String? = null
        val listId = { id: String -> when (id) { "dad-text", "merge:dad" -> merge; else -> id } }
        val waiting = WaitingShares(listId)
        val requests = OpenRequests(listId, waiting::add)
        val photo = com.natvlabs.messagelink.model.OutgoingFile("photo.jpg", "image/jpeg", ByteArray(4))
        val sent = listOf(InboxStore.Shared("First", listOf(photo), null), InboxStore.Shared("Second", emptyList(), "One file could not be read."),
            InboxStore.Shared("Third", emptyList(), null))
        requests.ask(OpenRequest("dad-text", OpenRequest.Via.Share, 0, listed = false, sent[0]))
        requests.ask(OpenRequest("merge:dad", OpenRequest.Via.Share, 0, listed = false, sent[1]))
        waiting.add("mom", InboxStore.Shared("To Mom", emptyList(), null))
        merge = "merge:dad"
        val (request, row) = requests.listed!!
        assertTrue(requests.open(request, row) { _, _ -> })
        waiting.add("dad-text", sent[2])
        assertEquals(sent, waiting.take("merge:dad"))
        assertEquals("given once", emptyList<InboxStore.Shared>(), waiting.take("merge:dad"))
        assertEquals("another conversation's stays", listOf("To Mom"), waiting.take("mom").map { it.text })
    }

    // Words shared while a large photo shared before them is still being read wait for it, and both are read at once.
    @Test fun sharesAreHandedOnInTheOrderTheyCame() = kotlinx.coroutines.runBlocking {
        val photo = kotlinx.coroutines.CompletableDeferred<Unit>()
        val read = mutableListOf<String>()
        val handed = mutableListOf<String>()
        fun share(words: String, reading: suspend () -> Unit = {}) = InboxStore.Shared(words, emptyList(), null).let { shared ->
            val turn: suspend ((() -> KeptShare) -> Unit) -> InboxStore.Shared? = { reading(); read += words; shared.takeIf { words.isNotEmpty() } }
            turn
        }
        val shares = SharesInTurn(this)
        shares.add(share("Photo") { photo.await() }) { delay(10); handed += it.text }
        shares.add(share("")) { handed += "nothing" }
        shares.add(share("Words")) { handed += it.text }
        delay(50)
        assertEquals("read while the photo is", listOf("", "Words"), read)
        assertEquals("nothing goes before it", emptyList<String>(), handed)
        photo.complete(Unit)
        coroutineContext[kotlinx.coroutines.Job]!!.children.forEach { it.join() }
        assertEquals(listOf("Photo", "Words"), handed)
    }

    // Two shares can come before the app has asked about the first: it asks about each. One it asked about and got no answer to gives way, as the person
    // went back for another.
    @Test fun aShareIsReplacedOnlyOnceItWasAskedAbout() {
        val (photo, words, link) = listOf("Photo", "Words", "Link").map { InboxStore.Shared(it, emptyList(), null) }
        val unplaced = UnplacedShares()
        unplaced.add(photo)
        unplaced.add(words)
        assertEquals(photo, unplaced.current)
        unplaced.asked(photo)
        assertTrue(unplaced.settle(photo))
        assertEquals("the next is asked about", words, unplaced.current)
        unplaced.asked(photo)
        unplaced.add(link)
        assertEquals("not shown yet", words, unplaced.current)
        unplaced.asked(words)
        unplaced.add(photo)
        assertEquals("shown and left", listOf(link, photo, null), List(3) { unplaced.current?.also(unplaced::settle) })
    }

    // A group is made for a share over several seconds. From the tap on, one that comes meanwhile waits for it, and nothing else answers it: Android can
    // rebuild the sheet that asked (a change of theme), and what comes of the group is still heard, once.
    @Test fun aShareWhoseGroupIsBeingMadeIsHeldUntilItGoesThere() = runTest(UnconfinedTestDispatcher()) {
        val (photo, words) = listOf("Photo", "Words").map { InboxStore.Shared(it, emptyList(), null) }
        val placed = mutableListOf<String>()
        val made = CompletableDeferred<LiveInbox.Started>()
        val unplaced = UnplacedShares()
        unplaced.add(photo)
        unplaced.asked(photo)
        assertEquals("no group asked for", null, unplaced.making(photo))
        assertTrue(unplaced.make(photo, this, { made.await() }, placed::add))
        unplaced.add(words)
        assertEquals("not replaced", photo, unplaced.current)
        unplaced.asked(photo) // a rebuilt sheet
        assertEquals("told that it is being made", null, unplaced.making(photo)!!.outcome)
        assertFalse("nor dropped", unplaced.settle(photo))
        assertFalse("nor asked for twice", unplaced.make(photo, this, { error("a second group") }, placed::add))
        assertFalse("nor is another's", unplaced.make(words, this, { error("a second group") }, placed::add))
        assertEquals(emptyList<String>(), placed)
        made.complete(LiveInbox.Started.Opened("group"))
        assertEquals("it goes there once", listOf("group"), placed)
        assertEquals("then the next is asked about", words, unplaced.current)
        assertEquals(null, unplaced.making(words))
        assertFalse("answered already", unplaced.settle(photo))
        assertEquals(words, unplaced.current)
    }

    // Not made, or perhaps made: the share is still asked about, with what came of it, and can go elsewhere, be tried again or give way as before.
    @Test fun aShareWhoseGroupWasNotMadeIsStillAskedAbout() = runTest(UnconfinedTestDispatcher()) {
        val (photo, words) = listOf("Photo", "Words").map { InboxStore.Shared(it, emptyList(), null) }
        val no = LiveInbox.Started.Failed("No.")
        val unplaced = UnplacedShares()
        fun refused() = assertTrue(unplaced.make(photo, this, { no }, { error("placed") }))
        unplaced.add(photo)
        unplaced.asked(photo)
        refused()
        val first = unplaced.making(photo)!!
        assertEquals(no, first.outcome)
        assertEquals(photo, unplaced.current)
        refused()
        assertTrue("another try, refused alike, is told apart", first !== unplaced.making(photo))
        unplaced.add(words)
        assertEquals("left, it gives way", words, unplaced.current)
        assertEquals("and its files are let go", null, unplaced.making(photo))
        assertEquals("and its group is nothing to the next", null, unplaced.making(words))
        assertTrue(unplaced.settle(words))
        // The inbox it was asked of goes away: nothing is heard, and nothing stays held.
        unplaced.add(photo)
        val asking = launch { awaitCancellation() }
        assertTrue(unplaced.make(photo, CoroutineScope(coroutineContext + asking), { awaitCancellation() }, { error("placed") }))
        asking.cancel()
        assertTrue(unplaced.settle(photo))
    }

    // Nothing in it could be read: no group is made for it, whatever a form offers, and closing it lets the next be asked about.
    @Test fun noGroupIsMadeForAShareWithNothingInIt() = runTest(UnconfinedTestDispatcher()) {
        val clip = InboxStore.Shared("", emptyList(), "clip.mp4 is too large to send from here.")
        val unplaced = UnplacedShares()
        unplaced.add(clip)
        unplaced.asked(clip)
        assertFalse(unplaced.make(clip, this, { error("a group") }, { error("placed") }))
        assertEquals(null, unplaced.making(clip))
        assertTrue(unplaced.settle(clip))
        val photo = com.natvlabs.messagelink.model.OutgoingFile("photo.jpg", "image/jpeg", ByteArray(4))
        assertTrue(InboxStore.Shared(" ", emptyList(), "Not read.").isEmpty)
        assertFalse("some of it can go", InboxStore.Shared("", listOf(photo), "Not read.").isEmpty)
        assertFalse(InboxStore.Shared("Look", emptyList(), "Not read.").isEmpty)
    }

    // Another conversation can be asked for between the row being found and the opening: the second must not open, or have its words filed, as the first.
    @Test fun oneAskedForMeanwhileIsNotOpenedAsTheOther() {
        val filed = mutableListOf<Pair<String, InboxStore.Shared>>()
        val asked = mutableListOf<Pair<String, Boolean>>()
        val requests = OpenRequests({ id -> "merge:$id".takeIf { id != "later" } }) { id, words -> filed += id to words }
        val first = InboxStore.Shared("To Dad", emptyList(), null)
        val second = InboxStore.Shared("To Mom", emptyList(), null)
        requests.ask(OpenRequest("dad", OpenRequest.Via.Share, 0, listed = true, first))
        val (dad, dadRow) = requests.listed!!
        requests.ask(OpenRequest("mom", OpenRequest.Via.Share, 0, listed = true, second))
        assertEquals("what came with the first waits where it was going", listOf("merge:dad" to first), filed)
        assertFalse(requests.open(dad, dadRow) { id, another -> asked += id to another })
        assertEquals("nothing of the second is filed as the first", 1, filed.size)
        assertTrue(asked.isEmpty())
        val (mom, momRow) = requests.listed!!
        assertTrue(requests.open(mom, momRow) { id, another -> asked += id to another })
        assertEquals(listOf("merge:dad" to first, "merge:mom" to second), filed)
        assertEquals(listOf("merge:mom" to true), asked)
        assertEquals("open, it is asked for no more", null, requests.current)
        requests.ask(OpenRequest("later", OpenRequest.Via.Notification, 0, listed = false))
        assertEquals("no row yet", null, requests.listed)
    }

    // A conversation just started opens as soon as the list has it; one the list never shows is given up, so that what came for it can be asked about.
    @Test fun oneAskedForWaitsForTheListAndNoLonger() = kotlinx.coroutines.runBlocking {
        var listed by androidx.compose.runtime.mutableStateOf<String?>(null)
        var coming by androidx.compose.runtime.mutableStateOf(true)
        fun changed(change: () -> Unit) { change(); androidx.compose.runtime.snapshots.Snapshot.sendApplyNotifications() }
        assertEquals("never listed", null, listedWithin(50) { listed })
        val waiting = async { listedWithin(10_000, { coming }) { listed } }
        delay(50)
        assertFalse(waiting.isCompleted)
        changed { listed = "merge:dad" }
        assertEquals("merge:dad", waiting.await())
        assertEquals("already listed", "merge:dad", listedWithin(0) { listed })
        changed { listed = null }
        val given = async { listedWithin(10_000, { coming }) { listed } }
        delay(50)
        changed { coming = false }
        assertEquals("the list can no longer bring it", null, given.await())
    }

    // A message asked for and not reached goes with the conversation it is in: opened again later, that one opens as any other does.
    @Test fun theMessageToOpenAtGoesWithItsConversation() {
        val target = com.natvlabs.messagelink.live.OpenAt("a", "message", "a", java.time.Instant.parse("2026-12-10T12:00:00Z"))
        assertEquals("left before it was reached", null, openAtAfter(closed = "a", target, recreating = false))
        assertEquals("set for the conversation opening as another closes", target, openAtAfter(closed = "b", target, recreating = false))
        assertEquals("the screen made again, still on it", target, openAtAfter(closed = "a", target, recreating = true))
        assertEquals(null, openAtAfter(closed = "a", null, recreating = false))
    }

    // On a phone it slides in over the list, Settings or another conversation; not when it is the one already open, nor beside the list.
    @Test fun slidesOnlyOnAPhoneAndOnlyWhenSomethingElseShows() {
        assertTrue(openSlides(twoPane = false, last = InboxKey, id = "a"))
        assertTrue(openSlides(twoPane = false, last = SettingsKey, id = "a"))
        assertTrue(openSlides(twoPane = false, last = ConversationKey("b"), id = "a"))
        assertTrue(openSlides(twoPane = false, last = null, id = "a"))
        assertFalse(openSlides(twoPane = false, last = ConversationKey("a"), id = "a"))
        assertFalse(openSlides(twoPane = true, last = InboxKey, id = "a"))
        assertFalse(openSlides(twoPane = true, last = ConversationKey("b"), id = "a"))
    }
}
