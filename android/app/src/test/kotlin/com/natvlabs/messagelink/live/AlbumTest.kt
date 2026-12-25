package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.SharedLinks
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.MessageReaction
import com.natvlabs.messagelink.protocol.NoticeAction
import com.natvlabs.messagelink.ui.common.messageWords
import com.natvlabs.messagelink.ui.conversation.ThreadRow
import com.natvlabs.messagelink.ui.conversation.buildRows
import com.natvlabs.messagelink.ui.conversation.photoRuns
import com.natvlabs.messagelink.ui.conversation.pickedAllow
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** A message carrying several photos and videos, as the thread draws it. */
class AlbumTest {
    private fun photo(id: String) = MessageAttachment(type = "img", id = "instagram-media:$id", sourceUrl = "instagram-media:preview:$id", width = 640.0, height = 480.0)
    private fun clip(id: String) = photo(id).copy(type = "video", play = true, width = 360.0, height = 640.0)

    private fun drawn(vararg sent: MessageAttachment, text: String? = null): List<com.natvlabs.messagelink.model.Message> {
        val message = ChatMessage("instagram:a:msg:m", "instagram:a:chat:c", "instagram:a:user:1", "Kim", Instant.parse("2026-12-01T12:00:00Z"), "", text, "media",
            attachments = sent.toList(), reactions = listOf(MessageReaction("❤️", "instagram:a:user:2")))
        return albumOf(message, messageOf(message, null)!!)
    }

    @Test
    fun photosAndVideosSentTogetherAreEachDrawnInOrder() {
        val parts = drawn(photo("1"), clip("2"), photo("3"), photo("4"))
        val bodies = parts.map { it.body as Body.Photo }
        assertEquals(listOf("1", "2", "3", "4").map { "instagram-media:$it" }, bodies.map { it.picture!!.key })
        // The video plays, at its own shape, and stands alone; the photos on either side of it are sets of their own.
        assertEquals(listOf(false, true, false, false), bodies.map { it.video })
        assertEquals(360f / 640f, bodies[1].aspect, 0.001f)
        assertEquals(listOf(1, 1, 2), photoRuns(parts).map { it.size })
        assertEquals(4, parts.map { it.id }.distinct().size)
        assertTrue(parts.first().reactions.isNotEmpty() && parts.drop(1).all { it.reactions.isEmpty() })
    }

    @Test
    fun aVideoFirstIsStillFollowedByTheRest() {
        assertEquals(listOf(true, false), drawn(clip("1"), photo("2")).map { (it.body as Body.Photo).video })
    }

    @Test
    fun whoHasReadItIsShownOnceUnderTheLastItem() {
        val message = ChatMessage("instagram:a:msg:m", "instagram:a:chat:c", "instagram:a:user:1", "Kim", Instant.parse("2026-12-01T12:00:00Z"), "", null, "media",
            attachments = listOf(photo("1"), clip("2"), photo("3")))
        val tess = Person("instagram:a:user:2", "Tess", 0)
        assertEquals(listOf(emptyList(), emptyList(), listOf(tess)), albumOf(message, messageOf(message, null)!!.copy(readBy = listOf(tess))).map { it.readBy })
    }

    @Test
    fun theWordsStayBesideWhatIsShown() {
        val parts = drawn(photo("1"), clip("2"), text = "Someone sent attachments.")
        assertEquals(listOf("Someone sent attachments.", null), parts.map { (it.body as Body.Photo).caption })
    }

    private val file = MessageAttachment(name = "Trip plan.pdf", type = "file", id = "instagram-media:plan", mimeType = "application/pdf", size = 2048)
    private val recording = MessageAttachment(type = "audio", id = "instagram-media:voice", isVoiceNote = true, durationSeconds = 4.0)
    private val card = MessageAttachment(name = "Harbor walk", type = "img", id = "instagram-media:card", link = "https://example.com/harbor")

    private fun mixed(vararg sent: MessageAttachment, status: Status? = null, outgoing: Boolean = false): List<com.natvlabs.messagelink.model.Message> {
        val message = ChatMessage("instagram:a:msg:m", "instagram:a:chat:c", "instagram:a:user:1", "Kim", Instant.parse("2026-12-01T12:00:00Z"), "", "For Saturday", "media", isOutgoing = outgoing,
            attachments = sent.toList(), reactions = listOf(MessageReaction("❤️", "instagram:a:user:2")), replyToId = "asked",
            action = NoticeAction("Answer in Instagram", "https://example.com/answer"))
        return albumOf(message, messageOf(message, null)!!.copy(status = status, readBy = listOf(Person("instagram:a:user:2", "Tess", 0))))
    }

    // Whatever a message holds, all of it is there: the phone drew the first and left the rest out.
    @Test
    fun everyKindSentTogetherIsDrawn() {
        val parts = mixed(photo("1"), file, recording, card)
        assertEquals(listOf(Body.Photo::class, Body.File::class, Body.VoiceNote::class, Body.Link::class), parts.map { it.body::class })
        assertEquals("Trip plan.pdf", (parts[1].body as Body.File).name)
        assertEquals("instagram-media:voice", (parts[2].body as Body.VoiceNote).media!!.key)
        // The card alone, as one whose message is only its address: the words are not said again above it.
        val link = parts[3].body as Body.Link
        assertEquals("https://example.com/harbor", link.url)
        assertTrue(SharedLinks.onlyTheLink(link.text, link.url!!))
    }

    @Test
    fun aFileOrARecordingFirstIsFollowedByTheRest() {
        assertEquals(listOf(Body.File::class, Body.Photo::class, Body.Photo::class), mixed(file, photo("1"), photo("2")).map { it.body::class })
        assertEquals(listOf(Body.VoiceNote::class, Body.File::class), mixed(recording, file).map { it.body::class })
        assertEquals(listOf(Body.Link::class, Body.Photo::class), mixed(card, photo("1")).map { it.body::class })
    }

    // They are parts of one message: its words, reply, reactions and answer link are said once, with the first, and each part names the message it is of.
    @Test
    fun whatTheMessageSaysIsSaidOnce() {
        val parts = mixed(photo("1"), file, recording)
        assertEquals(listOf("For Saturday", "File", "Voice message"), parts.map(::messageWords))
        assertEquals(listOf("asked", null, null), parts.map { it.replyTo })
        assertEquals(listOf(1, 0, 0), parts.map { it.reactions.size })
        assertEquals(listOf(true, false, false), parts.map { it.answer != null })
        assertEquals(listOf(0, 0, 1), parts.map { it.readBy.size })
        assertEquals(listOf("For Saturday", null, null), parts.map { it.ownText })
        assertEquals(listOf("instagram:a:msg:m"), parts.map { it.wholeId }.distinct())
        assertEquals(3, parts.map { it.id }.distinct().size)
        assertEquals(listOf("instagram:a:msg:m"), parts.map { it.sourceId }.distinct())
    }

    // One the service gave no id cannot be read, and is a gray tile among the others, which are still drawn.
    @Test
    fun aPhotoWithNoIdKeepsTheOthers() {
        val parts = drawn(photo("1"), photo("2").copy(id = null), photo("3"))
        assertEquals(listOf("instagram-media:1", null, "instagram-media:3"), parts.map { (it.body as Body.Photo).picture?.key })
        assertEquals(listOf(3), photoRuns(parts).map { it.size })
    }

    @Test
    fun wordsOfItsOwnStayWithTheirPhoto() {
        val parts = drawn(photo("1").copy(caption = "The pier"), photo("2").copy(caption = "The boats"), photo("3").copy(caption = "The pier"))
        assertEquals(listOf("The pier", "The boats", null), parts.map { (it.body as Body.Photo).caption })
        assertEquals(listOf("The pier", "The boats", null), parts.map { it.ownText })
        // Only the very words said already go: ones that are a piece of them are this photo's own.
        val said = "Dinner with the kids at the pier"
        val dinner = drawn(photo("1"), photo("2").copy(caption = "kids"), photo("3").copy(caption = " $said "), photo("4").copy(caption = "kids"), text = said)
        assertEquals(listOf(said, "kids", null, null), dinner.map { (it.body as Body.Photo).caption })
        assertEquals(listOf(said, "kids", null, null), dinner.map { it.ownText })
        assertEquals("${said}\nkids", pickedAllow(Chat("instagram:a:chat:c", "Kim", emptyList(), emptyList(), messages = dinner), setOf("instagram:a:msg:m"), emptyMap()).words)
    }

    // The conversation's row says what the message says, not what its last part is, and a deleted message is one line whatever it held.
    @Test
    fun theRowSaysTheMessage() {
        val parts = mixed(photo("1"), file, recording)
        val chat = Chat("instagram:a:chat:c", "Kim", emptyList(), emptyList(), messages = parts)
        assertEquals("For Saturday", RowSummary.of(chat).words)
        val message = ChatMessage("m", "messenger:c", "a", "Kim", Instant.parse("2026-12-01T12:00:00Z"), "", null, isDeleted = true, attachments = listOf(photo("1"), file))
        assertEquals(listOf("Message deleted"), albumOf(message, messageOf(message, null)!!).map { (it.body as Body.Text).text })
    }

    // Not sent, or not known to be, is said once under the message, not under each of its parts.
    @Test
    fun whatBecameOfItIsSaidUnderItsLastPart() {
        val rows = buildRows(Chat("instagram:a:chat:c", "Kim", emptyList(), emptyList(), messages = mixed(photo("1"), file, recording, status = Status.Failed, outgoing = true)))
        assertEquals(listOf(null, null, Status.Failed), rows.filterIsInstance<ThreadRow.Said>().map { it.status })
        assertNull(rows.filterIsInstance<ThreadRow.Item>().last().message.replyTo)
    }
}
