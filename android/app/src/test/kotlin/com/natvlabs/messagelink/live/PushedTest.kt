package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.PushMessage
import com.natvlabs.messagelink.protocol.SharedKeys
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.time.Instant

/** What a push does to the phone's kept rows, and what it is called by the names the person gave. */
class PushedTest {
    private val read = Instant.parse("2026-12-01T12:00:00Z")
    private fun chat(minutes: Long, outgoing: Boolean = false) = ChatSummary(id = "google-direct:pat", title = "Pat", network = "Google Messages", unreadCount = 1,
        lastActivity = read.plusSeconds(minutes * 60), preview = ChatMessage(id = "m", chatId = "google-direct:pat", timestamp = read.plusSeconds(minutes * 60), text = "Hi", isOutgoing = outgoing))

    // Android can hold a read push for minutes: a message that came meanwhile was not read by it.
    @Test fun aReadPushLeavesARowThatHasMovedOn() {
        assertNull(Pushed.rowRead(chat(minutes = 1), read))
        assertEquals(0, Pushed.rowRead(chat(minutes = 0), read)!!.unreadCount)
        assertEquals("the person's own message after it", 0, Pushed.rowRead(chat(minutes = 1, outgoing = true), read)!!.unreadCount)
        // A conversation gone or filed as spam, or a server from before the time was sent.
        assertEquals(0, Pushed.rowRead(chat(minutes = 1), null)!!.unreadCount)
        assertNull("read already", Pushed.rowRead(chat(minutes = 0).copy(unreadCount = 0), read))
    }

    private val profile = SharedKeys.profileOf("synthetic-names")!!
    private val pat = chat(0).copy(participants = listOf(ChatParticipant("person:pat", "Pat")))
    private val group = ChatSummary(id = "google-direct:group", title = "Trip", network = "Google Messages", type = "group",
        participants = listOf(ChatParticipant("p1", "Sam"), ChatParticipant("p2", "Lee"), ChatParticipant("p3", "Lee")))
    private val named = OfflineInbox(Remembered(listOf(pat, group), profile = profile, shared = mapOf(
        NameRows.key(profile, AvatarRows.idOf(pat)) to NameRows.value("Patricia")!!,
        NameRows.key(profile, AvatarRows.personId(group.network, "p1")) to NameRows.value("Samantha")!!,
        NameRows.key(profile, AvatarRows.personId(group.network, "p2")) to NameRows.value("Leanne")!!,
    )))

    // A message's and a reaction's notification alike: a push carries the service's names.
    @Test fun aNotificationIsCalledByTheNamesGiven() {
        fun called(inbox: OfflineInbox?, push: PushMessage) = inbox.called(push).let { it.title to it.sender }
        val direct = PushMessage(kind = "reaction", chatId = pat.id, title = "Pat", sender = "Pat")
        val inGroup = PushMessage(kind = "reaction", chatId = group.id, title = "Trip", group = true, sender = "Sam")
        assertEquals("Patricia" to "Patricia", called(named, direct))
        assertEquals("Trip" to "Samantha", called(named, inGroup))
        assertEquals("two go by the pushed name, so the service's stands", "Trip" to "Lee", called(named, inGroup.copy(sender = "Lee")))
        // A conversation the phone keeps no row of, or no list at all: as pushed.
        assertEquals("Trip" to "Sam", called(null, inGroup))
        assertEquals("Kit" to "Kit", called(named, direct.copy(chatId = "google-direct:new", title = null, sender = "Kit")))
        assertEquals("Message Link" to "Message Link", called(null, direct.copy(title = null, sender = null)))
    }
}
