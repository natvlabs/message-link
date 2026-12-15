package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.live.KeptConversation
import com.natvlabs.messagelink.live.Remembered
import kotlinx.coroutines.runBlocking
import com.natvlabs.messagelink.protocol.HistoryChange
import com.natvlabs.messagelink.protocol.HistoryFeedResult
import com.natvlabs.messagelink.protocol.MessageAttachment
import org.junit.Assert.assertEquals
import org.junit.Test

class PushPicturesTest {
    @Test fun everyGeneratedMessengerChunkNeedsTheProtectedRead() {
        val image = photo("messenger-media:account:0123456789abcdef0123456789abcdef:link-preview:picture", link = "https://example.org/")
        for (offset in listOf(0L, 1048576L)) {
            assertEquals(null, PushPictures.request(image, offset, 39))
            val request = PushPictures.request(image, offset, 40)!!
            assertEquals(offset, request.offset)
            assertEquals(true, request.inline && request.prefetch && !request.save)
            assertEquals(false, PushPictures.request(image.copy(id = "messenger-media:photo"), offset, 39)!!.prefetch)
        }
    }

    private fun photo(id: String, type: String = "img", availability: String? = null, link: String? = null, mime: String? = "image/jpeg") =
        MessageAttachment(type = type, id = id, availability = availability, link = link, mimeType = mime)

    private fun change(chatId: String, vararg messages: ChatMessage) = HistoryChange(chatId = chatId, messages = messages.toList())

    // A photo that came by push is read ahead, so its conversation does not open on a grey tile.
    @Test fun someoneElsesPhotosAreReadAhead() {
        val result = HistoryFeedResult(changes = listOf(
            change("google-direct:1", ChatMessage(attachments = listOf(photo("a"), photo("b")))),
            change("messenger:2", ChatMessage(attachments = listOf(photo("c")))),
            change("gvoice:3", ChatMessage(attachments = listOf(photo("d")))),
        ))
        assertEquals(listOf("a", "b", "c", "d"), PushPictures.wanted(result).map { it.id })
    }

    @Test fun whatIsNotAPhotoOfSomeoneElsesIsLeft() {
        val result = HistoryFeedResult(changes = listOf(
            // Instagram's background reads are budgeted.
            change("instagram:1", ChatMessage(attachments = listOf(photo("ig")))),
            change("google-direct:1",
                ChatMessage(isOutgoing = true, attachments = listOf(photo("mine"))),
                ChatMessage(isDeleted = true, attachments = listOf(photo("gone"))),
                ChatMessage(attachments = listOf(
                    photo("clip", type = "video"), photo("gif-clip", mime = "video/mp4"), photo("preview", availability = "preview"),
                    photo("card", link = "https://example.com/"), photo("voice", type = "audio"), MessageAttachment(type = "img"),
                )),
            ),
        ))
        assertEquals(emptyList<String>(), PushPictures.wanted(result).map { it.id })
    }

    @Test fun aFewAtMostAndEachOnce() {
        val many = (1..10).map { photo("p$it") }
        val result = HistoryFeedResult(changes = listOf(change("google-direct:1", ChatMessage(attachments = many), ChatMessage(attachments = many))))
        assertEquals((1..6).map { "p$it" }, PushPictures.wanted(result).map { it.id })
    }

    @Test fun closedAppUsesOnlyRecentCopiesAndTheReplayedPrivacyChoices() = runBlocking {
        val chats = (1..16).map { ChatSummary(id = "google-direct:$it") }
        val head = Remembered(chats + ChatSummary(id = "instagram:1"), owed = listOf(chats.first().id))
        val prepared = mutableListOf<String>()
        PushPictures.recentLinks(head, listOf("instagram:1", chats.last().id), { id ->
            val image = photo("google-media:link-preview:$id", link = "https://example.org/")
            val mine = ChatMessage(chatId = id, id = "mine", isOutgoing = true, attachments = listOf(image))
            KeptConversation(listOf(mine, mine.copy(id = "received", isOutgoing = false, attachments = listOf(image.copy(id = "google-media:link-preview:private")))))
        }) { prepared.add(it.id!!) }
        assertEquals(listOf(16, 2, 3, 4, 5, 6).map { "google-media:link-preview:google-direct:$it" }, prepared)
    }
}
