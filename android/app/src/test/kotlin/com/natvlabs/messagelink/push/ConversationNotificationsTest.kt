package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.PushMessage
import com.natvlabs.messagelink.protocol.WireJson
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

class ConversationNotificationsTest {
    private val google = "gmessages:1"
    private val messenger = "messenger:2"
    private val other = "gvoice:3"
    private val merges = Merges(mapOf("merge:a" to listOf(google, messenger)))

    private class FakeShade(var off: Set<String> = emptySet(), val appAllowed: Boolean = true) : Shade {
        val shown = LinkedHashMap<String, Long>()
        /** The phone's own line in a notification: a reply, or what became of it. */
        val own = HashMap<String, Shade.Line>()
        val posted = mutableListOf<Pair<String, Kind>>()
        /** Run once a look at the shade was taken, before anything is done about it. */
        var looked: () -> Unit = {}
        override fun showing(): Map<String, List<Shade.Line>> = synchronized(shown) {
            shown.mapValues { (tag, at) -> listOf(Shade.Line(at)) + listOfNotNull(own[tag]) }
        }.also { looked() }
        override fun cancel(tag: String) { synchronized(shown) { shown.remove(tag); own.remove(tag) } }
        override fun allows(kind: Kind) = kind.allowed(appAllowed) { it !in off }
        /** What was added to a message notification that is up, and what was said in a notice of its own. */
        val noted = mutableListOf<String>()
        val told = mutableListOf<Pair<String, String>>()
        override fun note(chatId: String, words: String, replacing: String, unsettled: Boolean): Boolean = synchronized(shown) {
            val tag = NotificationIdentity.tag(null, chatId)
            (tag in shown).also { if (it) { noted += words; own[tag] = Shade.Line(40, own = true, unsettled = unsettled) } }
        }
        override fun tell(chatId: String, words: String) { told += chatId to words }
        override fun ready(push: PushMessage, kind: Kind): () -> Unit = {
            posted += push.chatId to kind
            synchronized(shown) { shown[NotificationIdentity.tag(kind.tag, push.chatId)] = push.at?.toEpochMilli() ?: 0 }
        }
        fun show(chatId: String, at: Long, tag: String? = null) { shown[NotificationIdentity.tag(tag, chatId)] = at }
        fun reply(chatId: String, at: Long) { own[NotificationIdentity.tag(null, chatId)] = Shade.Line(at, own = true) }
        fun has(chatId: String, tag: String? = null) = NotificationIdentity.tag(tag, chatId) in shown
    }

    private fun row(id: String, at: Long, unread: Int = 0, markedUnread: Boolean = false) =
        ChatSummary(id = id, network = id.substringBefore(':'), title = "", lastActivity = Instant.ofEpochMilli(at), unreadCount = unread, isMarkedUnread = markedUnread)

    private fun push(chatId: String, at: Long = 10, callKind: String? = null) =
        PushMessage(kind = "message", chatId = chatId, messageId = "m", text = "hi", at = Instant.ofEpochMilli(at), callKind = callKind)

    private fun readPush(chatId: String, at: Long?) = PushMessage(kind = "read", chatId = chatId, at = at?.let(Instant::ofEpochMilli))

    /** Each way the phone hears that [google] was read elsewhere, here through [at]. */
    private fun readsThrough(at: Long) = mapOf<String, (ConversationNotifications) -> Unit>(
        "a read push" to { it.readElsewhere(readPush(google, at), sentAt = Instant.ofEpochMilli(at + 40)) },
        "a read row" to { it.rowsSeen(listOf(row(google, at))) },
        "a read-here mark" to { it.marksSeen(mapOf(google to Instant.ofEpochMilli(at))) },
    )

    @Test
    fun `reactions respect the message channel and open chat and clear with the conversation`() {
        val shade = FakeShade(setOf("messages"))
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

    /** A Messenger row with nothing unread whose read time Facebook has not said, [mine] when its newest message is the account's own. */
    private fun unsaid(at: Long, mine: Boolean = false) = row(messenger, at).copy(preview = ChatMessage(text = "hi", isOutgoing = mine))

    @Test
    fun `a Messenger chat with nothing unread and no read time keeps its notification`() {
        val shade = FakeShade().apply { show(messenger, 20) }
        val notifications = ConversationNotifications(shade, merges)
        assertEquals(0, notifications.rowsSeen(listOf(unsaid(20))))
        assertEquals("nor does a merge's other member read it", 0, notifications.rowsSeen(listOf(row(google, 30)), mapOf(messenger to unsaid(20))))
        assertEquals("a read time does", 1, notifications.rowsSeen(listOf(unsaid(20).copy(readUpTo = Instant.ofEpochMilli(20)))))
    }

    @Test
    fun `a Messenger chat with no read time clears once answered, or once its last message is gone`() {
        for (row in listOf(unsaid(20, mine = true), row(messenger, 20)))
            assertEquals(1, ConversationNotifications(FakeShade().apply { show(messenger, 20) }, Merges.none).rowsSeen(listOf(row)))
    }

    @Test
    fun `every other service's row with nothing unread clears, with no read time too, as after a message is taken back`() {
        for (id in listOf("instagram:4", "google-direct:1", "gvoice:3", "hermes:5"))
            assertEquals(id, 1, ConversationNotifications(FakeShade().apply { show(id, 20) }, Merges.none).rowsSeen(listOf(unsaid(20).copy(id = id))))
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
    fun `a read push held back leaves what came after the read, and a reminder or held scheduled message`() {
        val shade = FakeShade().apply {
            show(google, 30); show(google, 20, "missed"); show(messenger, 20); show(messenger, 21, "voicemail"); show(other, 5)
            show(google, 1, ConversationNotifications.REMINDER_TAG); show(google, 1, ConversationNotifications.SCHEDULED_TAG)
            show(google, 23, ConversationNotifications.REACTION_TAG); show(messenger, 26, ConversationNotifications.REACTION_TAG)
        }
        ConversationNotifications(shade, merges).readElsewhere(readPush(google, at = 20), sentAt = Instant.ofEpochMilli(25))
        assertTrue("a message newer than the read stays", shade.has(google) && shade.has(messenger, "voicemail"))
        assertTrue("what the read covers goes, in every member", !shade.has(google, "missed") && !shade.has(messenger))
        assertTrue("a reaction shown before the push was sent goes",
            !shade.has(google, ConversationNotifications.REACTION_TAG) && shade.has(messenger, ConversationNotifications.REACTION_TAG))
        assertTrue(shade.has(google, ConversationNotifications.REMINDER_TAG) && shade.has(google, ConversationNotifications.SCHEDULED_TAG))
        assertTrue("another conversation keeps its own", shade.has(other))
    }

    @Test
    fun `a read push the server had to send again leaves a reaction shown since the read`() {
        val shade = FakeShade().apply { show(google, 23, ConversationNotifications.REACTION_TAG); show(messenger, 26, ConversationNotifications.REACTION_TAG) }
        // As the server writes it (PushNotifier).
        val push = WireJson.decodeFromString(PushMessage.serializer(), """{"v":1,"kind":"read","chatId":"$google","at":"1970-01-01T00:00:00.020+00:00","heldMs":90000}""")
        ConversationNotifications(shade, merges).readElsewhere(push, sentAt = Instant.ofEpochMilli(90_025))
        assertTrue(!shade.has(google, ConversationNotifications.REACTION_TAG) && shade.has(messenger, ConversationNotifications.REACTION_TAG))
    }

    @Test
    fun `a read push naming no message takes everything of the conversation`() {
        val shade = FakeShade().apply { show(google, 30); show(google, 40, ConversationNotifications.REACTION_TAG); show(google, 1, ConversationNotifications.REMINDER_TAG) }
        ConversationNotifications(shade, merges).readElsewhere(readPush(google, at = null), sentAt = Instant.ofEpochMilli(25))
        assertTrue(shade.shown.isEmpty())
    }

    /** Replied to from the shade or the car, then read on another device: the phone's own lines are newer than any message the read names. */
    @Test
    fun `the phone's own reply never keeps a notification its conversation's read covers`() {
        for ((way, read) in readsThrough(20)) {
            val answered = FakeShade().apply { show(google, 20); reply(google, 40) }
            read(ConversationNotifications(answered, merges))
            assertTrue("$way clears one answered since", !answered.has(google))
            val newer = FakeShade().apply { show(google, 50); reply(google, 40) }
            read(ConversationNotifications(newer, merges))
            assertTrue("$way leaves a message that came after the reply", newer.has(google))
        }
    }

    /** Refused and Not sent, which certainly did not go, and one that may not have. */
    @Test
    fun `a reply that did not plainly go stays said in its notification whatever read covers it, and one that went does not`() {
        val lost = mutableListOf<String>()
        for (words in listOf("Not sent: the service didn't take it", NotificationReplies.NOT_QUEUED, NotificationReplies.MAYBE))
            // Read through the message it answers, or later than the reply itself.
            for (at in listOf(20L, 90L)) for ((way, read) in readsThrough(at)) {
                val shade = FakeShade().apply { show(google, 20) }
                val notifications = ConversationNotifications(shade, merges)
                notifications.replied(google, words, went = false)
                read(notifications)
                if (!shade.has(google)) lost += "$words / $way through $at"
                assertTrue("said once", shade.noted == listOf(words) && shade.told.isEmpty())
            }
        assertEquals(emptyList<String>(), lost)
        for ((way, read) in readsThrough(20)) {
            val shade = FakeShade().apply { show(google, 20) }
            val notifications = ConversationNotifications(shade, merges)
            notifications.replied(google, "See you there", went = true)
            read(notifications)
            assertTrue("$way clears one whose reply went", !shade.has(google))
        }
    }

    @Test
    fun `a reply still going when its notification is read away is said in a notice of its own once it did not go`() {
        for ((way, read) in readsThrough(20)) {
            val shade = FakeShade().apply { show(google, 20); note(google, NotificationReplies.SENDING, replacing = "", unsettled = false) }
            val notifications = ConversationNotifications(shade, merges)
            read(notifications)
            assertTrue("$way clears one still sending", !shade.has(google))
            notifications.replied(google, NotificationReplies.MAYBE, went = false)
            assertEquals(way, listOf(google to NotificationReplies.MAYBE), shade.told)
        }
    }

    /** The reply's job ends on a thread of its own, right after the shade was looked at to take away what was read. */
    @Test
    fun `a reply that fails while its notification is taken away is still said, once`() {
        for (look in 1..2) for ((way, read) in readsThrough(20)) {
            val shade = FakeShade().apply { show(google, 20); reply(google, 30) }
            var looks = 0
            val failing = Thread { ConversationNotifications(shade, merges).replied(google, "Not sent", went = false) }
            // Time for the outcome to be said, unless it has to wait for the look to be acted on.
            shade.looked = { if (++looks == look) { failing.start(); failing.join(300) } }
            read(ConversationNotifications(shade, merges))
            failing.join(5000)
            assertEquals("$way, failing after look $look", 1, (if (shade.has(google)) shade.noted.size else 0) + shade.told.size)
        }
    }

    @Test
    fun `a reply that did not plainly go is always said, once`() {
        val shade = FakeShade().apply { show(google, 10) }
        val notifications = ConversationNotifications(shade, merges)
        notifications.replied(google, "Not sent", went = false)
        assertEquals("beside the message it answered", listOf("Not sent") to emptyList<Pair<String, String>>(), shade.noted to shade.told)
        // Swiped away, or read on another device, while the reply was on its way.
        shade.cancel(NotificationIdentity.tag(null, google))
        notifications.replied(google, "It may not have gone", went = false)
        notifications.replied(google, "See you there", went = true)
        assertEquals("in a notice of its own, and only when it did not go", listOf(google to "It may not have gone"), shade.told)
        assertEquals(1, shade.noted.size)
        // Reading the conversation takes that notice away with the rest.
        shade.show(google, 1, ConversationNotifications.REPLY_TAG)
        notifications.read(google)
        assertTrue(shade.shown.isEmpty())
    }

    @Test
    fun `only a message's notification offers Reply, as a call's own conversation takes none`() {
        assertEquals(listOf(Kind.Message), Kind.entries.filter { it.replies })
        // Their Mark as read stays, and is still known by its conversation.
        for (kind in Kind.entries) assertTrue(NotificationIdentity.matches(NotificationIdentity.action(NotificationIdentity.tag(kind.tag, other), "phone"), other, "phone"))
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

    private fun postedKinds(shade: FakeShade): List<Kind> {
        val notifications = ConversationNotifications(shade, Merges.none)
        notifications.posted(push(other))
        notifications.posted(push(other, callKind = "missed"))
        notifications.posted(push(other, callKind = "voicemail"))
        return shade.posted.map { it.second }
    }

    @Test
    fun `turning off one channel leaves the other two on`() {
        assertEquals(listOf(Kind.Missed, Kind.Voicemail), postedKinds(FakeShade(off = setOf("messages"))))
        assertEquals(listOf(Kind.Message, Kind.Voicemail), postedKinds(FakeShade(off = setOf("missed-calls"))))
        assertEquals(listOf(Kind.Message, Kind.Missed), postedKinds(FakeShade(off = setOf("voicemail"))))
    }

    @Test
    fun `blocking app notifications silences every channel`() {
        assertTrue(postedKinds(FakeShade(appAllowed = false)).isEmpty())
    }

    @Test
    fun `a conversation open on screen posts nothing, and a turned-off category shows nothing`() {
        val shade = FakeShade(off = setOf("missed-calls"))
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
