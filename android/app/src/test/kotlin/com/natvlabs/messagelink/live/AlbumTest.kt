package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.MessageReaction
import com.natvlabs.messagelink.ui.conversation.photoRuns
import org.junit.Assert.assertEquals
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
}
