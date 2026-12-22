package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.PushMessage
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

class ConversationNotificationsTest {
    private val google = "gmessages:1"
    private val messenger = "messenger:2"
    private val other = "gvoice:3"
    private val merges = Merges(mapOf("merge:a" to listOf(google, messenger)))

    private class FakeShade(var off: Set<Kind> = emptySet()) : Shade {
        val shown = LinkedHashMap<String, Long>()
        val posted = mutableListOf<Pair<String, Kind>>()
        /** Run once a look at the shade was taken, before anything is done about it. */
        var looked: () -> Unit = {}
        override fun showing(): Map<String, Long> = synchronized(shown) { shown.toMap() }.also { looked() }
        override fun cancel(tag: String) { synchronized(shown) { shown.remove(tag) } }
        override fun allows(kind: Kind) = kind !in off
        override fun ready(push: PushMessage, kind: Kind): () -> Unit = {
            posted += push.chatId to kind
            synchronized(shown) { shown[NotificationIdentity.tag(kind.tag, push.chatId)] = push.at?.toEpochMilli() ?: 0 }
        }
        fun show(chatId: String, at: Long, tag: String? = null) { shown[NotificationIdentity.tag(tag, chatId)] = at }
        fun has(chatId: String, tag: String? = null) = NotificationIdentity.tag(tag, chatId) in shown
    }

    private fun row(id: String, at: Long, unread: Int = 0, markedUnread: Boolean = false) =
        ChatSummary(id = id, network = id.substringBefore(':'), title = "", lastActivity = Instant.ofEpochMilli(at), unreadCount = unread, isMarkedUnread = markedUnread)

    private fun push(chatId: String, at: Long = 10, callKind: String? = null) =
        PushMessage(kind = "message", chatId = chatId, messageId = "m", text = "hi", at = Instant.ofEpochMilli(at), callKind = callKind)

    @Test
    fun `reactions respect the message channel and open chat and clear with the conversation`() {
        val shade = FakeShade(setOf(Kind.Message))
        val notifications = ConversationNotifications(shade, merges) { it == google }
        val reaction = push(messenger).copy(kind = "reaction")
        assertEquals(ConversationNotifications.Posted.Off, notifications.posted(reaction))
        shade.off = emptySet()
        assertEquals(ConversationNotifications.Posted.OnScreen, notifications.posted(reaction.copy(chatId = google)))
        assertEquals(ConversationNotifications.Posted.Shown, notifications.posted(reaction))
        shade.show(messenger, 10, "reaction")
        notifications.read(google)
        assertTrue(shade.shown.isEmpty())
    }

    @Test
    fun `a read of one member, as the shade, car and read push name it, clears every member`() {
        val shade = FakeShade().apply { show(google, 10); show(messenger, 20, "missed"); show(other, 5) }
        ConversationNotifications(shade, merges).read(messenger)
        assertTrue(!shade.has(google) && !shade.has(messenger, "missed"))
        assertTrue("another conversation keeps its own", shade.has(other))
    }

    @Test
    fun `a read of the merge, as the phone names it, clears every member and its reminder and held scheduled message`() {
        val shade = FakeShade().apply {
            show(google, 10); show(messenger, 20, "voicemail"); show(messenger, 1, ConversationNotifications.SCHEDULED_TAG)
            // Remind me later posts under the id the list shows: the merge's own.
            show("merge:a", 1, ConversationNotifications.REMINDER_TAG)
        }
        ConversationNotifications(shade, merges).read("merge:a")
        assertEquals(emptyMap<String, Long>(), shade.shown)
    }

    @Test
    fun `a row read elsewhere clears its merge's other members as far as its own time, where theirs are read too`() {
        val kept = mapOf(messenger to row(messenger, 20))
        val shade = FakeShade().apply { show(google, 10); show(messenger, 20) }
        assertEquals(1, ConversationNotifications(shade, merges).rowsSeen(listOf(row(google, 15)), kept))
        assertTrue(!shade.has(google))
        assertTrue("a message newer than the read stays", shade.has(messenger))
        assertEquals(2, ConversationNotifications(FakeShade().apply { show(google, 10); show(messenger, 20) }, merges).rowsSeen(listOf(row(google, 25)), kept))
    }

    @Test
    fun `a member the phone kept as unread, or knows nothing of, keeps its notification when another member's row is read`() {
        val shade = FakeShade().apply { show(google, 10); show(messenger, 20) }
        ConversationNotifications(shade, merges).rowsSeen(listOf(row(google, 25)), mapOf(messenger to row(messenger, 20, unread = 1)))
        assertTrue(!shade.has(google))
        assertTrue(shade.has(messenger))
        val unknown = FakeShade().apply { show(messenger, 20) }
        ConversationNotifications(unknown, merges).rowsSeen(listOf(row(google, 25)))
        assertTrue(unknown.has(messenger))
    }

    @Test
    fun `a member whose own row still has unread keeps its notification`() {
        val shade = FakeShade().apply { show(google, 10); show(messenger, 5) }
        ConversationNotifications(shade, merges).rowsSeen(listOf(row(google, 15), row(messenger, 5, unread = 1)))
        assertTrue(!shade.has(google))
        assertTrue(shade.has(messenger))
    }

    @Test
    fun `a row marked unread still clears`() {
        val shade = FakeShade().apply { show(google, 10) }
        assertEquals(1, ConversationNotifications(shade, Merges.none).rowsSeen(listOf(row(google, 10, markedUnread = true))))
        assertTrue(!shade.has(google))
    }

    @Test
    fun `a row from before the newest message shown never clears it`() {
        val shade = FakeShade().apply { show(google, 10); show(google, 30, "missed") }
        assertEquals(1, ConversationNotifications(shade, Merges.none).rowsSeen(listOf(row(google, 20))))
        assertTrue(!shade.has(google))
        assertTrue(shade.has(google, "missed"))
    }

    @Test
    fun `a catch-up never clears a reminder or a held scheduled message`() {
        val shade = FakeShade().apply { show(google, 1, ConversationNotifications.REMINDER_TAG); show(google, 1, ConversationNotifications.SCHEDULED_TAG) }
        assertEquals(0, ConversationNotifications(shade, Merges.none).rowsSeen(listOf(row(google, 50))))
        assertEquals(2, shade.shown.size)
    }

    @Test
    fun `a read-here mark clears a conversation's message, missed call and voicemail as far as it reaches`() {
        val shade = FakeShade().apply { show(google, 10); show(google, 20, "missed"); show(google, 21, "voicemail"); show(other, 5) }
        val notifications = ConversationNotifications(shade, Merges.none)
        assertEquals("a mark from before the newest message shown", 0, notifications.marksSeen(mapOf(google to Instant.ofEpochMilli(9))))
        assertEquals(1, notifications.marksSeen(mapOf(google to Instant.ofEpochMilli(20))))
        assertTrue(!shade.has(google) && !shade.has(google, "missed"))
        assertTrue("one newer than the mark stays", shade.has(google, "voicemail"))
        assertTrue("a conversation with no mark stays", shade.has(other))
    }

    @Test
    fun `a read-here mark clears its own conversation alone, never its merge's other members`() {
        val shade = FakeShade().apply { show(google, 10); show(messenger, 5) }
        assertEquals(1, ConversationNotifications(shade, merges).marksSeen(mapOf(google to Instant.ofEpochMilli(50))))
        assertTrue(!shade.has(google) && shade.has(messenger))
    }

    @Test
    fun `a read-here mark never clears a reminder, a held scheduled message or a reaction`() {
        val kept = listOf(ConversationNotifications.REMINDER_TAG, ConversationNotifications.SCHEDULED_TAG, ConversationNotifications.REACTION_TAG)
        val shade = FakeShade().apply { for (tag in kept) show(google, 1, tag) }
        assertEquals(0, ConversationNotifications(shade, merges).marksSeen(mapOf(google to Instant.ofEpochMilli(50))))
        assertTrue(kept.all { shade.has(google, it) })
    }

    /** The message comes on Firebase's own thread, right after the shade was looked at to take away what was read before it. */
    @Test
    fun `a message posted while its conversation's read notification is taken away stays`() {
        for (look in 1..2) for (byRow in listOf(true, false)) {
            val shade = FakeShade().apply { show(google, 10) }
            var looks = 0
            val coming = Thread { ConversationNotifications(shade, Merges.none).posted(push(google, 30)) }
            // Time for the message to be posted, unless it has to wait for the look to be acted on.
            shade.looked = { if (++looks == look) { coming.start(); coming.join(300) } }
            val notifications = ConversationNotifications(shade, Merges.none)
            if (byRow) notifications.rowsSeen(listOf(row(google, 20))) else notifications.marksSeen(mapOf(google to Instant.ofEpochMilli(20)))
            coming.join(5000)
            assertEquals("posted after look $look, by row $byRow", mapOf(NotificationIdentity.tag(null, google) to 30L), shade.shown)
        }
    }

    @Test
    fun `a conversation open on screen posts nothing, and a turned-off category shows nothing`() {
        val shade = FakeShade(off = setOf(Kind.Missed))
        val notifications = ConversationNotifications(shade, merges, onScreen = { it == google })
        assertEquals(ConversationNotifications.Posted.OnScreen, notifications.posted(push(google)))
        assertEquals(ConversationNotifications.Posted.Off, notifications.posted(push(messenger, callKind = "missed")))
        assertEquals(ConversationNotifications.Posted.Shown, notifications.posted(push(messenger, callKind = "voicemail")))
        assertEquals(ConversationNotifications.Posted.Shown, notifications.posted(push(other)))
        assertEquals(listOf(messenger to Kind.Voicemail, other to Kind.Message), shade.posted)
    }

    @Test
    fun `merges are found from a member or the merge, and a conversation in none is itself`() {
        assertEquals(listOf("merge:a", google, messenger), merges.of(messenger))
        assertEquals(listOf("merge:a", google, messenger), merges.of("merge:a"))
        assertEquals(listOf(other), merges.of(other))
    }
}
