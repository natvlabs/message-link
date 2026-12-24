package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.live.KeptReminder
import com.natvlabs.messagelink.live.PreferenceRows
import com.natvlabs.messagelink.live.Remembered
import com.natvlabs.messagelink.live.SharedWriter
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.SharedKeys
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Instant

class RemindersTest {
    private val now = Instant.parse("2026-11-01T12:00:00Z")

    // The list names only what is still to come. One it stops naming at its time still fires; one it stops naming before then was called off.
    @Test fun oneReachingItsTimeIsKeptToFireAndOneCalledOffIsNot() {
        val reached = KeptReminder("a", "A", now.minusSeconds(1))
        val calledOff = KeptReminder("b", "B", now.plusSeconds(600))
        val moved = KeptReminder("c", "C", now.plusSeconds(60))
        val later = moved.copy(at = now.plusSeconds(900))
        assertEquals(listOf(later, reached), Reminders.merged(listOf(reached, calledOff, moved), listOf(later), now))
    }

    // A background catch-up reads the rows with the app closed: what was set, moved or called off on another device meanwhile holds here at once.
    @Test fun aCatchUpBringsTheKeptRemindersLevelWithTheRowsItRead() {
        val profile = SharedKeys.profileOf("synthetic-reminders")!!
        fun chat(id: String, name: String) = ChatSummary(id = id, title = name, network = "Google Messages")
        fun set(id: String, minutes: Long) = SharedKeys.Snooze.keyOf(profile, id) to PreferenceRows.snooze(profile, id, now.plusSeconds(minutes * 60))
        val head = Remembered(listOf(chat("set", "Set there"), chat("moved", "Moved"), chat("off", "Called off"), chat("mine", "Set here")), profile = profile)
        fun held(id: String, name: String, minutes: Long) = KeptReminder(id, name, now.plusSeconds(minutes * 60))
        val before = listOf(held("moved", "Moved", 5), held("off", "Called off", 5), held("old", "An older conversation", 5), held("gone", "Another", 5), held("due", "Just due", 0))
        val rows = mapOf(set("set", 20), set("moved", 30), set("old", 40), set("never", 50))
        // Set and called off on this phone, and not at the server yet.
        val unsent = listOf(
            SharedWriter.Kept(set("mine", 10).first, set("mine", 10).second, opId = "a"),
            SharedWriter.Kept(set("set", 20).first, null, opId = "b"),
        )
        fun level(unsent: List<SharedWriter.Kept>) = Reminders.merged(before, Reminders.wanted(before, head, rows, unsent, now), now).toSet()
        val there = setOf(held("moved", "Moved", 30), held("old", "An older conversation", 40), held("due", "Just due", 0))
        assertEquals(there + held("set", "Set there", 20), level(emptyList()))
        assertEquals(there + held("mine", "Set here", 10), level(unsent))
    }

    @Test fun onlyWhatHasComeDueFires() {
        val past = KeptReminder("a", "A", now.minusSeconds(60))
        val exactly = KeptReminder("b", "B", now)
        val later = KeptReminder("c", "C", now.plusSeconds(60))
        val (due, waiting) = Reminders.due(listOf(past, exactly, later), now)
        assertEquals(listOf(past, exactly), due)
        assertEquals(listOf(later), waiting)
    }
}
