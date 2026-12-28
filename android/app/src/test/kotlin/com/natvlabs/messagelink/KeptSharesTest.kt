package com.natvlabs.messagelink

import com.natvlabs.messagelink.live.LiveInbox
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** Shares still to be answered when Android ends the app behind another one, and what comes back of them. */
@OptIn(ExperimentalCoroutinesApi::class)
class KeptSharesTest {
    private fun shared(words: String) = InboxStore.Shared(words, emptyList(), null, KeptShare(words, listOf("content://gallery/$words")))
    private fun kept(words: String, to: String? = null, placed: Boolean = false, asked: Boolean = false, tried: Boolean = false) =
        shared(words).kept(to, placed, asked, tried)

    /** What is asked about, each in turn as the ones before it are answered. */
    private fun UnplacedShares.inTurn() = generateSequence { current?.also(::settle) }.map { it.text }.toList()
    private fun restored(vararg back: KeptShare) = UnplacedShares().also { unplaced -> back.forEach { unplaced.add(shared(it.text), it) } }

    private val unsure = LiveInbox.Started.Unsure(LiveInbox.GROUP_UNKNOWN)

    @Test fun keptSharesComeBackAsTheyWere() {
        val all = listOf(
            KeptShare("Words, \"quoted\"\nand 🙂"), KeptShare("", listOf("content://a/1", "content://b/2?x=%20"), refused = 2, vouched = listOf("content://a/1"), coming = true),
            kept("To Dad", to = "dad"), kept("Waiting", to = "merge:dad", placed = true), kept("Asked", asked = true, tried = true),
        )
        assertEquals(all, KeptShares.decode(KeptShares.encode(all)))
        assertEquals("nothing waits, nothing is kept", null, KeptShares.encode(emptyList()))
    }

    @Test fun anythingElseKeptIsNothing() {
        for (saved in listOf(null, "", "null", "{", "[{}]", "[{\"text\":3,\"addresses\":\"a\"}]", "words")) {
            assertEquals("$saved", emptyList<KeptShare>(), KeptShares.decode(saved))
        }
    }

    // Android ends an app that saves too much. One too large to keep is left out whole, never cut short, and the others still come back.
    @Test fun noMoreIsKeptThanAndroidTakes() {
        val book = kept("a".repeat(KeptShares.MOST))
        val saved = KeptShares.encode(listOf(kept("First"), book, kept("Last")))
        assertEquals(listOf("First", "Last"), KeptShares.decode(saved).map { it.text })
        assertEquals(null, KeptShares.encode(listOf(book)))
        // Counted as it is written: each of these takes two characters.
        val lines = List(4) { KeptShare("\n".repeat(KeptShares.MOST / 6)) }
        val most = KeptShares.encode(lines)!!
        assertEquals(2, KeptShares.decode(most).size)
        assertTrue("${most.length}", most.length <= KeptShares.MOST)
    }

    // A change of theme makes the activity again with the state it saved, while the store still holds every share.
    @Test fun keptSharesComeBackOnce() {
        val saved = KeptShares.encode(listOf(kept("Photo")))
        val shares = KeptShares()
        assertEquals(1, shares.restore(saved).size)
        assertEquals(emptyList<KeptShare>(), shares.restore(saved))
        val fresh = KeptShares()
        assertEquals(emptyList<KeptShare>(), fresh.restore(null))
        assertEquals("the app was opened with nothing kept", emptyList<KeptShare>(), fresh.restore(saved))
    }

    // One asked about and left gives way to a share that comes, but not to one that was waiting behind it.
    @Test fun aShareKeptTakesNoOthersPlace() {
        assertEquals(listOf("A", "B"), restored(kept("A", asked = true), kept("B")).inTurn())
        assertEquals(listOf("A", "B"), restored(kept("A"), kept("B")).inTurn())
        val shown = restored(kept("A"), kept("B"))
        shown.asked(shown.current!!)
        shown.add(shared("C"), kept("C"))
        assertEquals("shown before the next was read again", listOf("A", "B", "C"), shown.inTurn())
    }

    // Another shared while the question about A was left open, and the app ended while its photo was still coming from the cloud: it takes A's place all the same.
    @Test fun aShareStillComingTakesThePlaceOfOneLeft() {
        assertEquals(listOf("B"), restored(kept("A", asked = true), kept("B").copy(coming = true)).inTurn())
        val both = restored(kept("A"), kept("B").copy(coming = true))
        assertEquals("not of one never asked about", listOf("A", "B"), both.inTurn())
        val shown = restored(kept("A"))
        shown.asked(shown.current!!)
        shown.add(shared("B"), kept("B").copy(coming = true))
        assertEquals("nor of one first shown while it was read again", listOf("A", "B"), shown.inTurn())
        val again = restored(kept("B").copy(coming = true))
        assertEquals("read, it only waits", listOf(kept("B")), again.kept())
    }

    // Its files read, one sent straight to a conversation opens it; not over where the person has gone meanwhile (a tapped notification, a row).
    @Test fun aShareBroughtBackOpensNothingOverWhereThePersonWent() {
        val waiting = WaitingShares { it }
        val requests = OpenRequests({ it }, waiting::add)
        fun toDad() = OpenRequest("dad", OpenRequest.Via.Share, 0, listed = true, shared("To Dad"))
        var then = requests.visits
        requests.bring(toDad(), then)
        assertEquals("dad", requests.current?.chatId)
        requests.open(requests.current!!, "dad") { _, _ -> }
        assertEquals(1, waiting.take("dad").size)
        val another = OpenRequest("mom", OpenRequest.Via.Share, 0, listed = true, shared("To Mom"))
        requests.ask(another)
        requests.bring(toDad(), then)
        assertEquals("one share follows another as ever", "dad", requests.current?.chatId)
        assertEquals(listOf("To Mom"), waiting.take("mom").map { it.text })
        then = requests.visits
        requests.ask(OpenRequest("sam", OpenRequest.Via.Notification, 0, listed = true))
        waiting.take("dad")
        requests.bring(toDad(), then)
        assertEquals("the notification's stays", "sam", requests.current?.chatId)
        assertEquals("and it waits where it was going", listOf("To Dad"), waiting.take("dad").map { it.text })
        requests.open(requests.current!!, "sam") { _, _ -> }
        then = requests.visits
        requests.went()
        requests.bring(toDad(), then)
        assertEquals("nor over a row picked in the app", null, requests.current)
        assertEquals(1, waiting.take("dad").size)
    }

    @Test fun aNewShareReplacesOnlyOneAskedAbout() {
        val left = restored(kept("A", asked = true))
        left.add(shared("C"))
        assertEquals("before it was drawn again", listOf("C"), left.inTurn())
        val waiting = restored(kept("A"))
        waiting.add(shared("C"))
        assertEquals(listOf("A", "C"), waiting.inTurn())
    }

    // The group may be there: the form says so, and offers no other (NewChatState.finishGroup).
    @Test fun aGroupThatMayHaveBeenMadeIsRemembered() {
        val back = restored(kept("A", asked = true, tried = true), kept("B"))
        val first = back.current!!
        assertEquals("A", first.text)
        assertEquals(unsure.words, (back.making(first)!!.outcome as LiveInbox.Started.Unsure).words)
        assertEquals(listOf(kept("A", asked = true, tried = true), kept("B")), back.kept())
        assertTrue(back.settle(first))
        assertEquals("nothing to the next", null, back.making(back.current!!))
        // Behind another, it is still known once its turn comes.
        val behind = restored(kept("B"), kept("A", tried = true))
        assertTrue(behind.settle(behind.current!!))
        assertEquals(unsure.words, (behind.making(behind.current!!)!!.outcome as LiveInbox.Started.Unsure).words)
    }

    // Tried from the tap on, as nobody hears what came of it once the app has ended; not once the server said no.
    @Test fun aGroupIsTriedUntilItCertainlyWasNot() = runTest(UnconfinedTestDispatcher()) {
        val photo = shared("Photo")
        val unplaced = UnplacedShares()
        unplaced.add(photo)
        assertEquals(listOf(kept("Photo")), unplaced.kept())
        unplaced.asked(photo)
        for ((outcome, tried) in listOf(LiveInbox.Started.Failed("No.") to false, unsure to true)) {
            val made = CompletableDeferred<LiveInbox.Started>()
            assertTrue(unplaced.make(photo, this, { made.await() }, { error("placed") }))
            assertEquals(listOf(kept("Photo", asked = true, tried = true)), unplaced.kept())
            made.complete(outcome)
            assertEquals(listOf(kept("Photo", asked = true, tried = tried)), unplaced.kept())
        }
        assertFalse("one that may be there is never made again", unplaced.make(photo, this, { error("a second group") }, { error("placed") }))
    }

    // Kept by whatever holds it, once, until its composer has it.
    @Test fun onlyWhatStillWaitsIsKept() = runTest(UnconfinedTestDispatcher()) {
        val waiting = WaitingShares { it }
        val requests = OpenRequests({ it }, waiting::add)
        val unplaced = UnplacedShares()
        val (dropped, placed, grouped) = listOf("Dropped", "Placed", "Grouped").map(::shared)
        listOf(dropped, placed, grouped).forEach(unplaced::add)
        fun all() = waiting.kept() + unplaced.kept() + listOfNotNull(requests.current?.kept)
        assertEquals(listOf(kept("Dropped"), kept("Placed"), kept("Grouped")), all())
        unplaced.settle(dropped)
        unplaced.settle(placed)
        waiting.add("dad", placed)
        assertEquals(listOf(kept("Placed", to = "dad", placed = true), kept("Grouped")), all())
        assertEquals(listOf(placed), waiting.take("dad"))
        assertEquals(listOf(kept("Grouped")), all())
        unplaced.make(grouped, this, { LiveInbox.Started.Opened("group") }) { requests.ask(OpenRequest(it, OpenRequest.Via.Group, 0, listed = true, grouped)) }
        assertEquals("its group was made, and is not to be made again", listOf(kept("Grouped", to = "group", tried = true)), all())
        assertTrue(requests.open(requests.current!!, "group") { _, _ -> })
        assertEquals(listOf(grouped), waiting.take("group"))
        assertEquals(emptyList<KeptShare>(), all())
        requests.ask(OpenRequest("dad", OpenRequest.Via.Share, 0, listed = false, shared("To Dad")))
        assertEquals(listOf(kept("To Dad", to = "dad")), all())
        requests.ask(OpenRequest("mom", OpenRequest.Via.Notification, 0, listed = false))
        assertEquals("it waits where it was going", listOf(kept("To Dad", to = "dad", placed = true)), all())
    }

    // Cloud photos can take minutes to read. A share is kept from when its files are known until it is handed on, those waiting behind it too.
    @Test fun aShareStillBeingReadIsKept() = runTest(UnconfinedTestDispatcher()) {
        val sorted = CompletableDeferred<Unit>()
        val read = CompletableDeferred<Unit>()
        val shares = SharesInTurn(this)
        val handed = mutableListOf<String>()
        var left = false
        shares.add({ keep -> sorted.await(); keep { kept("Photo", to = "dad", placed = left) }; read.await(); shared("Photo") }) { handed += it.text }
        shares.add({ keep -> keep { kept("Words", asked = true) }; shared("Words") }) { handed += it.text }
        shares.add({ null }) { error("nothing came") }
        assertEquals("nothing is known of the first yet", listOf(kept("Words", asked = true)), shares.kept())
        sorted.complete(Unit)
        assertEquals(listOf(kept("Photo", to = "dad"), kept("Words", asked = true)), shares.kept())
        left = true
        assertEquals("as it stands when it is saved", listOf(kept("Photo", to = "dad", placed = true), kept("Words", asked = true)), shares.kept())
        read.complete(Unit)
        assertEquals(listOf("Photo", "Words"), handed)
        assertEquals(emptyList<KeptShare>(), shares.kept())
    }
}
