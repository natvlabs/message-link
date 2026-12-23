package com.natvlabs.messagelink.live

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** When an automatic read may fire (ReadGate): open and in front, on the visit that decided it, not held by another app's link, its copy caught up. */
class ReadGateTest {
    private val merge = "merged:becca"
    private val gate = ReadGate { id -> if (id == merge) listOf("google:becca", "instagram:becca") else listOf(id) }

    @Test
    fun aConversationOpenInFrontIsReadAndShownReadEarly() {
        gate.open("dad")
        assertTrue(gate.inFront("dad"))
        assertTrue(gate.readsEarly("dad"))
        assertTrue(gate.onScreen("dad"))
        assertTrue(gate.stillLooking("dad")())
        assertEquals("dad", gate.inFrontWhile { true })
        assertNull("one the read no longer wants", gate.inFrontWhile { false })
        assertFalse("another conversation", gate.inFront("tommy"))
        assertFalse(gate.onScreen("tommy"))
        assertFalse(gate.stillLooking("tommy")())
    }

    @Test
    fun nothingIsReadBeforeAnythingOpens() {
        assertNull(gate.visible)
        assertTrue(gate.foreground)
        assertFalse(gate.inFront("dad"))
        assertFalse(gate.onScreen("dad"))
        assertNull(gate.inFrontWhile { true })
        assertFalse(gate.stillLooking("dad")())
    }

    @Test
    fun aMergeIsOnScreenThroughEachMember() {
        gate.open(merge)
        assertTrue(gate.onScreen("google:becca"))
        assertTrue(gate.onScreen("instagram:becca"))
        assertFalse("the merge's own id names no member", gate.onScreen(merge))
        assertTrue(gate.inFront(merge))
        assertFalse(gate.inFront("google:becca"))
    }

    @Test
    fun withTheAppBehindNothingIsReadUntilItComesBack() {
        gate.open("dad")
        val looking = gate.stillLooking("dad")
        gate.setForeground(false)
        assertFalse(gate.inFront("dad"))
        assertFalse(gate.readsEarly("dad"))
        assertFalse(gate.onScreen("dad"))
        assertNull(gate.inFrontWhile { true })
        assertFalse(looking())
        assertEquals("still open behind", "dad", gate.visible)
        gate.setForeground(true)
        assertTrue("the same visit, back in front", looking())
        assertTrue(gate.inFront("dad"))
    }

    @Test
    fun openedBehindItIsNotShownReadEarly() {
        gate.setForeground(false)
        gate.open("dad")
        assertFalse(gate.readsEarly("dad"))
        assertFalse(gate.stillLooking("dad")())
    }

    @Test
    fun aConversationLeftIsNotRead() {
        gate.open("dad")
        val looking = gate.stillLooking("dad")
        assertFalse("another conversation left", gate.close("tommy"))
        assertTrue(looking())
        assertTrue(gate.close("dad"))
        assertNull(gate.visible)
        assertFalse(looking())
        assertFalse(gate.inFront("dad"))
        assertFalse(gate.onScreen("dad"))
        assertFalse("left twice", gate.close("dad"))
    }

    @Test
    fun aReadDecidedOnOneVisitIsNotMadeOnTheNext() {
        gate.open("dad")
        val first = gate.stillLooking("dad")
        gate.close("dad")
        gate.open("dad")
        assertFalse("decided on the first visit", first())
        assertTrue(gate.stillLooking("dad")())
        // Opened again without leaving (another app's link to the one on screen): a visit of its own too.
        val second = gate.stillLooking("dad")
        gate.open("dad")
        assertFalse(second())
        // Another conversation between: the first one's check never comes back.
        val third = gate.stillLooking("dad")
        gate.open("tommy")
        gate.open("dad")
        assertFalse(third())
    }

    @Test
    fun aConversationAnotherAppOpenedIsReadOnlyOnceTouched() {
        gate.hold("dad")
        gate.open("dad")
        assertTrue(gate.holds("dad"))
        assertTrue(gate.heldBack("dad", explicit = false))
        assertFalse("asked for by name", gate.heldBack("dad", explicit = true))
        assertFalse(gate.readsEarly("dad"))
        assertTrue("in front, as the screen shows it", gate.inFront("dad"))
        gate.setForeground(false)
        gate.setForeground(true)
        assertTrue("back in front", gate.heldBack("dad", explicit = false))
        assertFalse("a touch elsewhere", gate.touched("tommy"))
        assertTrue(gate.heldBack("dad", explicit = false))
        assertTrue(gate.touched("dad"))
        assertFalse(gate.holds("dad"))
        assertFalse(gate.heldBack("dad", explicit = false))
        assertTrue(gate.readsEarly("dad"))
        assertFalse("touched again", gate.touched("dad"))
    }

    @Test
    fun aHoldLastsForTheVisitItOpened() {
        gate.hold("dad")
        gate.open("dad")
        gate.close("dad")
        gate.open("dad")
        assertFalse("opened again", gate.holds("dad"))
        assertFalse(gate.heldBack("dad", explicit = false))
    }

    @Test
    fun aHoldEndsWhenAnotherConversationOpens() {
        gate.hold("dad")
        gate.open("tommy")
        assertFalse(gate.holds("dad"))
        assertFalse(gate.holds("tommy"))
        gate.open("dad")
        assertFalse(gate.heldBack("dad", explicit = false))
    }

    @Test
    fun aHoldSetOnTheOneOnScreenHoldsItsNextVisit() {
        gate.open("dad")
        gate.hold("dad")
        assertTrue(gate.heldBack("dad", explicit = false))
        gate.open("dad")
        assertTrue("its screen made again", gate.heldBack("dad", explicit = false))
        gate.close("dad")
        gate.open("dad")
        assertFalse("a later visit", gate.heldBack("dad", explicit = false))
        // Shared to while on screen, with no screen made again: the hold is this visit's, not the next one's.
        gate.hold("dad")
        gate.close("dad")
        gate.open("dad")
        assertFalse("a later visit", gate.heldBack("dad", explicit = false))
    }

    /** A hold belongs to the visit: the screen made again, or the conversation becoming a merge's row while it is open, ends nothing the person began. */
    @Test
    fun aHoldGoesOnWithItsVisit() {
        val member = "google:becca"
        gate.hold(member)
        gate.open(member)
        gate.close(member, goesOn = true)
        gate.open(member)
        assertTrue("the screen made again", gate.heldBack(member, explicit = false))
        // Merged while open, its old screen gone before the merge's comes.
        gate.close(member, goesOn = true)
        gate.open(merge)
        assertTrue("the merge it became", gate.heldBack(merge, explicit = false))
        assertFalse(gate.readsEarly(merge))
        gate.close(merge)
        gate.open(merge)
        assertFalse("a later visit", gate.heldBack(merge, explicit = false))
        // The merge's screen first, and the old one gone after it.
        gate.hold(member)
        gate.open(member)
        gate.open(merge)
        gate.close(member, goesOn = true)
        assertTrue(gate.heldBack(merge, explicit = false))
        assertTrue("touched in the merge", gate.touched(merge))
        assertFalse(gate.heldBack(merge, explicit = false))
        // The other way: a merge opened held, taken apart to one of its members.
        gate.hold(merge)
        gate.open(merge)
        gate.open("instagram:becca")
        assertTrue(gate.heldBack("instagram:becca", explicit = false))
        // Another conversation is no part of the visit, whatever its screen says as it goes.
        gate.close("instagram:becca", goesOn = true)
        gate.open("dad")
        gate.open("instagram:becca")
        assertFalse(gate.heldBack("instagram:becca", explicit = false))
    }

    /** What the person asked for by name (a tapped notification) is read, though the list shows the held one under the merge it has just become. */
    @Test
    fun askedForAsTheMergeItBecameEndsTheHold() {
        gate.hold("google:becca")
        gate.open("google:becca")
        assertTrue(gate.touched(merge))
        gate.open(merge)
        assertFalse(gate.heldBack(merge, explicit = false))
    }

    @Test
    fun aHeldConversationHoldsNoOther() {
        gate.hold("dad")
        gate.open("dad")
        assertFalse(gate.heldBack("tommy", explicit = false))
        assertFalse(gate.touched("tommy"))
    }

    /** The PC's rule (VisibleRead): a window of older history is not the newest message, however far down it is read. */
    @Test
    fun olderHistoryOverTheThreadHoldsItsReadsBack() {
        gate.open(merge)
        gate.windowOpened()
        assertTrue(gate.heldBack(merge, explicit = false))
        assertFalse("asked for by name", gate.heldBack(merge, explicit = true))
        assertFalse("another conversation", gate.heldBack("dad", explicit = false))
        assertTrue("still the one on screen", gate.inFront(merge))
        gate.setForeground(false)
        gate.setForeground(true)
        assertTrue("back in front", gate.heldBack(merge, explicit = false))
        gate.found(merge)
        assertTrue("nothing left to find, but the window is over it", gate.heldBack(merge, explicit = false))
        gate.windowClosed()
        assertFalse("its newest messages again", gate.heldBack(merge, explicit = false))
        gate.windowOpened()
        gate.open("dad")
        assertFalse("for the thread it was drawn over alone", gate.heldBack("dad", explicit = false))
    }

    @Test
    fun aConversationOpenedAtAMessageIsHeldBackUntilItsNewestShow() {
        gate.open("dad", atMessage = true)
        assertFalse(gate.readsEarly("dad"))
        assertTrue(gate.heldBack("dad", explicit = false))
        gate.windowClosed()
        gate.found("tommy")
        assertTrue("the last conversation's window or result", gate.heldBack("dad", explicit = false))
        gate.found("dad")
        assertFalse(gate.heldBack("dad", explicit = false))
        // A hold from another app's link is its own reason, and outlasts it.
        gate.hold("dad")
        gate.open("dad", atMessage = true)
        gate.found("dad")
        assertTrue(gate.heldBack("dad", explicit = false))
    }

    @Test
    fun aReadOlderHistoryHeldBackIsOwedUntilItIsMade() {
        val visit = gate.open("dad", atMessage = true)
        gate.owe("dad")
        gate.found("dad")
        assertFalse("its opening has still to read it", gate.readDue())
        gate.openingReads(visit)
        assertFalse("nothing held back since", gate.readDue())
        gate.windowOpened()
        gate.owe("tommy")
        gate.windowClosed()
        assertFalse("another conversation's", gate.readDue())
        gate.windowOpened()
        gate.owe("dad")
        assertFalse("older history over it still", gate.readDue())
        gate.windowClosed()
        gate.setForeground(false)
        assertFalse("the app behind", gate.readDue())
        gate.setForeground(true)
        assertFalse("the return's to make", gate.readDue())
        gate.returnReads()
        assertTrue(gate.readDue())
        gate.readMade("dad")
        assertFalse("made once", gate.readDue())
        gate.owe("dad")
        gate.close("dad")
        assertFalse("left", gate.readDue())
        // An opening of an earlier visit decides nothing for this one.
        gate.open("dad", atMessage = true)
        gate.openingReads(visit)
        gate.owe("dad")
        gate.found("dad")
        assertFalse(gate.readDue())
        // Held by another app's link too, it is read when that ends.
        gate.hold("dad")
        gate.openingReads(gate.open("dad", atMessage = true))
        gate.owe("dad")
        gate.touched("dad")
        gate.found("dad")
        assertFalse(gate.readDue())
    }

    @Test
    fun aReadWaitsForEachMemberWhoseCopyIsBehind() {
        gate.open(merge)
        val stale = setOf("instagram:becca")
        assertEquals(1, gate.waiting(merge, explicit = false, stale::contains) { emptyList() })
        assertEquals("one with no copy yet, on screen", 2, gate.waiting(merge, explicit = false, stale::contains) { listOf("google:becca") })
        assertEquals("counted once", 1, gate.waiting(merge, explicit = false, stale::contains) { listOf("instagram:becca") })
        assertEquals("asked for by name", 0, gate.waiting(merge, explicit = true, stale::contains) { listOf("google:becca") })
        assertEquals(0, gate.waiting(merge, explicit = false, { false }) { emptyList() })
    }

    @Test
    fun oneWithNoCopyYetWaitsOnlyWhileOnScreen() {
        gate.open("dad")
        var asked = false
        assertEquals("not the one open", 0, gate.waiting("tommy", explicit = false, { false }) { asked = true; listOf("tommy") })
        assertFalse("its copy not asked after", asked)
        assertEquals(1, gate.waiting("tommy", explicit = false, { it == "tommy" }) { listOf("tommy") })
        gate.setForeground(false)
        assertEquals("open behind still waits", 1, gate.waiting("dad", explicit = false, { false }) { listOf("dad") })
    }
}
