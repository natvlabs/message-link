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

    private fun change(chatId: String, vararg messages: ChatMessage) = HistoryChange(chatId = chatId, messages = messages.mapIndexed { index, message -> message.copy(chatId = chatId, id = message.id.ifEmpty { "$index" }) })

    private fun wanted(result: HistoryFeedResult, ahead: List<String> = emptyList(),
        has: (com.natvlabs.messagelink.model.Picture) -> Boolean = { false }) = runBlocking {
        val prepared = mutableListOf<MessageAttachment>()
        PushPictures.Batch(ahead).take(result, true, { null }, has) { prepared += it.attachment }
        prepared
    }

    // A photo that came by push is read ahead, so its conversation does not open on a grey tile.
    @Test fun someoneElsesPhotosAreReadAhead() {
        val result = HistoryFeedResult(changes = listOf(
            change("google-direct:1", ChatMessage(attachments = listOf(photo("google-media:a"), photo("google-media:b")))),
            change("messenger:2", ChatMessage(attachments = listOf(photo("messenger-media:c")))),
            change("gvoice:3", ChatMessage(attachments = listOf(photo("gvoice-media:d")))),
        ))
        assertEquals(listOf("google-media:a", "google-media:b", "messenger-media:c", "gvoice-media:d"), wanted(result).map { it.id })
    }

    @Test fun whatIsNotAPhotoOfSomeoneElsesIsLeft() {
        val result = HistoryFeedResult(changes = listOf(
            // Instagram's background reads are budgeted.
            change("instagram:1", ChatMessage(attachments = listOf(photo("instagram-media:ig")))),
            change("google-direct:1",
                ChatMessage(isOutgoing = true, attachments = listOf(photo("google-media:mine"))),
                ChatMessage(isDeleted = true, attachments = listOf(photo("google-media:gone"))),
                ChatMessage(attachments = listOf(
                    photo("google-media:clip", type = "video"), photo("google-media:gif-clip", mime = "video/mp4"), photo("google-media:preview", availability = "preview"),
                    photo("google-media:card", link = "https://example.com/"), photo("google-media:voice", type = "audio"), MessageAttachment(type = "img"),
                )),
            ),
        ))
        assertEquals(emptyList<String>(), wanted(result).map { it.id })
    }

    @Test fun newestMessagesFirstEvenWhenTheFeedIsOldestFirst() {
        val burst = (1..9).map { ChatMessage(id = "$it", timestamp = java.time.Instant.ofEpochSecond(it.toLong()), attachments = listOf(photo("google-media:p$it"))) }
        val result = HistoryFeedResult(changes = listOf(change("google-direct:1", *burst.toTypedArray())))
        assertEquals((9 downTo 4).map { "google-media:p$it" }, wanted(result).map { it.id })
    }

    @Test fun onlyIncomingVisiblePicturesAndSuppliedVideoStills() {
        val result = HistoryFeedResult(changes = listOf(
            change("messenger:1",
                ChatMessage(isHidden = true, attachments = listOf(photo("messenger-media:hidden"))),
                ChatMessage(attachments = listOf(
                    photo("messenger-media:clip", "video").copy(sourceUrl = "messenger-media:still"),
                    photo("messenger-media:only", "video").copy(stillOnly = true),
                    photo("messenger-media:none", "video").copy(sourceUrl = "messenger-media:none"),
                    photo("instagram-media:private"),
                ))),
            change("google-direct:1", ChatMessage(attachments = listOf(
                photo("google-media:clip", "video").copy(sourceUrl = "google-preview:still"),
                photo("google-media:gif", "video").copy(sourceUrl = "google-preview:still", isGif = true),
                photo("google-media:no-still", "video"),
            ))),
        ))
        assertEquals(listOf("messenger-media:clip", "messenger-media:only", "google-media:clip"), wanted(result).map { it.id })
    }

    @Test fun pushedChatsFirstAndKeptPicturesCostNoSlots() {
        val pushed = (1..8).map { photo("google-media:p$it") }
        val result = HistoryFeedResult(changes = listOf(
            change("messenger:2", ChatMessage(attachments = listOf(photo("messenger-media:new")))),
            change("google-direct:1", ChatMessage(attachments = pushed)),
        ))
        val wanted = wanted(result, listOf("google-direct:1")) { it.key in setOf("google-media:p1", "google-media:p2") }
        assertEquals((3..8).map { "google-media:p$it" }, wanted.map { it.id })
    }

    @Test fun aPushTakesAllPagesAndSyncsEveryPushedChatBeforePreparingSix() = runBlocking {
        val pushed = listOf("google-direct:a", "google-direct:b")
        val batch = PushPictures.Batch(pushed)
        val steps = mutableListOf<String>()
        suspend fun take(done: Boolean) {
            val messages = (1..8).map { ChatMessage(id = "$it", chatId = "google-direct:c", attachments = listOf(photo("google-media:$it"))) }
            batch.take(HistoryFeedResult(changes = listOf(change("google-direct:c", *messages.toTypedArray()))), done, { id ->
                steps += id
                listOf(ChatMessage(id = "sync", chatId = id, attachments = listOf(photo("google-media:$id"))))
            }, { it.key == "google-media:8" }) { steps += it.key }
        }
        take(false)
        assertEquals(emptyList<String>(), steps)
        take(true)
        take(true)
        assertEquals(pushed + listOf("google-direct:a", "google-direct:b", "7", "6", "5", "4").map { "google-media:$it" }, steps)
    }

    @Test fun aLaterFeedPageCanHideOrRemoveAPhotoBeforeItIsRead() = runBlocking {
        val batch = PushPictures.Batch(emptyList())
        val id = "google-direct:1"
        val photo = ChatMessage(id = "a", chatId = id, attachments = listOf(photo("google-media:a")))
        suspend fun take(change: HistoryChange, done: Boolean) {
            batch.take(HistoryFeedResult(changes = listOf(change)), done, { null }, { false }) { error("Unexpected read") }
        }
        take(change(id, photo, photo.copy(id = "b")), false)
        take(change(id, photo.copy(isHidden = true)).copy(removed = listOf("b")), true)
    }

    @Test fun spamRowsFromTheHeadAndFeedDoNotPreparePictures() = runBlocking {
        val known = "messenger:known"
        val changed = "messenger:changed"
        val batch = PushPictures.Batch(emptyList(), listOf(ChatSummary(id = known, isSpam = true)))
        val messages = listOf(known, changed).map { id -> change(id, ChatMessage(attachments = listOf(photo("messenger-media:$id")))) }
        batch.take(HistoryFeedResult(rows = listOf(ChatSummary(id = changed, isSpam = true)), changes = messages),
            true, { null }, { false }) { error("Spam picture read") }
    }

    @Test fun aFewAtMostAndEachOnce() {
        val many = (1..10).map { photo("google-media:p$it") }
        val result = HistoryFeedResult(changes = listOf(change("google-direct:1", ChatMessage(attachments = many), ChatMessage(attachments = many))))
        assertEquals((1..6).map { "google-media:p$it" }, wanted(result).map { it.id })
    }

    @Test fun closedAppUsesOnlyRecentCopiesAndTheReplayedPrivacyChoices() = runBlocking {
        val chats = (1..16).map { ChatSummary(id = "google-direct:$it") }
        val head = Remembered(chats + ChatSummary(id = "instagram:1"), owed = listOf(chats.first().id))
        val prepared = mutableListOf<String>()
        PushPictures.recentLinks(head, listOf("instagram:1", chats.last().id), { id ->
            val image = photo("google-media:link-preview:$id", link = "https://example.org/")
            val mine = ChatMessage(chatId = id, id = "mine", isOutgoing = true, attachments = listOf(image))
            KeptConversation(listOf(mine, mine.copy(id = "received", isOutgoing = false, attachments = listOf(image.copy(id = "google-media:link-preview:private")))))
        }) { prepared.add(it.key) }
        assertEquals(listOf(16, 2, 3, 4, 5, 6).map { "google-media:link-preview:google-direct:$it" }, prepared)
    }
}
