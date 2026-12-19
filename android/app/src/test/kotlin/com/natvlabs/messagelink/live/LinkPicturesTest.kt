package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.MessageAttachment
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Test

class LinkPicturesTest {
    private val google = ChatSummary(id = "google-direct:1")
    private val messenger = ChatSummary(id = "messenger:2")
    private fun card(chat: ChatSummary, id: String) = ChatMessage(id = id, chatId = chat.id, isOutgoing = true,
        attachments = listOf(MessageAttachment(id = id, type = "img", mimeType = "image/jpeg", link = "https://example.org/")))

    @Test fun cachedPicturesLeaveRoomForOlderChats() = runBlocking {
        val kept = mutableSetOf<String>()
        val chats = listOf("new", "older", "last")
        suspend fun pass() = LinkPictures.recent(chats, { id ->
            (1..6).map { card(google, "google-media:link-preview:$id:$it").attachments.single() }
        }) { kept.add(it.id!!) }
        pass()
        assertEquals(6, kept.size)
        pass()
        assertEquals(12, kept.size)
        assertEquals(4, kept.count { it.contains(":last:") })
    }

    @Test fun attachedPicturesOnlyOnceNewestFirst() {
        val first = card(google, "google-media:link-preview:1")
        val last = card(google, "google-media:link-preview:2")
        val shared = card(messenger, "messenger-media:3")
        assertEquals(listOf(last.id, first.id), LinkPictures.wanted(google.copy(preview = last), listOf(first, last), false).map { it.id })
        assertEquals(listOf(shared.id), LinkPictures.wanted(messenger, listOf(shared), false).map { it.id })
    }

    @Test fun incomingNeedsAKnownSenderAndPublicReadingInTheSameConversation() {
        val incoming = card(google, "google-media:link-preview:1").copy(isOutgoing = false, senderId = "sender")
        val contact = google.copy(participants = listOf(ChatParticipant(id = "sender", isContact = true)))
        val mine = ChatMessage(chatId = google.id, isOutgoing = true)
        fun ids(chat: ChatSummary, privateReading: Boolean, prior: ChatMessage? = null) =
            LinkPictures.wanted(chat, listOfNotNull(prior, incoming), privateReading).map { it.id }
        assertEquals(emptyList<String>(), ids(google, false))
        assertEquals(emptyList<String>(), ids(google, false, mine.copy(chatId = messenger.id)))
        assertEquals(emptyList<String>(), ids(contact, true, mine))
        assertEquals(emptyList<String>(), ids(contact.copy(isSpam = true), false))
        assertEquals(listOf(incoming.id), ids(contact, false))
        assertEquals(listOf(incoming.id), ids(google, false, mine))
    }

    @Test fun generatedMessengerPicturesNeedAServerThatCanLeaveTheCardIntact() {
        val generated = card(messenger, "messenger-media:link-preview:1")
        val picture = generated.attachments.single()
        for (ahead in listOf(null, picture)) {
            assertEquals(emptyList<MessageAttachment>(), LinkPictures.wanted(messenger, listOf(generated), false, ahead, 39))
            assertEquals(listOf(picture), LinkPictures.wanted(messenger, listOf(generated), false, ahead, 40))
        }
    }

    @Test fun noGeneratedMessengerReadsVideosOrUnavailablePictures() {
        val shared = card(messenger, "messenger-media:picture")
        val image = shared.attachments.single()
        val generated = "messenger-media:link-preview:1"
        val unsafe = listOf(image.copy(id = generated), image.copy(sourceUrl = generated), image.copy(id = null),
            image.copy(id = "instagram-media:1"), image.copy(sourceUrl = "instagram-media:1"), image.copy(type = "video"),
            image.copy(mimeType = "video/mp4"), image.copy(availability = "preview"), image.copy(link = null))
        val messages = unsafe.map { shared.copy(attachments = listOf(it)) } + shared.copy(isHidden = true) + shared.copy(isDeleted = true)
        assertEquals(emptyList<MessageAttachment>(), LinkPictures.wanted(messenger, messages, false))
        val slot = "account:0123456789abcdef0123456789abcdef:"
        val added = messenger.copy(id = "messenger:${slot}1")
        val made = card(added, "messenger-media:${slot}link-preview:1")
        val supplied = card(added, "messenger-media:${slot}picture")
        assertEquals(supplied.attachments, LinkPictures.wanted(added, listOf(made, supplied), false))
        assertEquals(emptyList<MessageAttachment>(), LinkPictures.wanted(messenger.copy(isSpam = true), listOf(shared), false))
        val ig = ChatSummary(id = "instagram:1")
        assertEquals(emptyList<MessageAttachment>(), LinkPictures.wanted(ig, listOf(card(ig, "instagram-media:1")), false))
    }

    @Test fun anOldRowCanPrepareItsPictureEvenWhenNewerCardsFillTheRecentBudget() {
        val cards = (1..12).map { card(google, "google-media:link-preview:$it") }
        val older = cards.first().attachments.single()
        assertEquals(6, LinkPictures.wanted(google, cards, false).size)
        assertEquals(listOf(older), LinkPictures.wanted(google, cards, false, older))
        assertEquals(emptyList<MessageAttachment>(), LinkPictures.wanted(google, cards.drop(1), false, older))
    }

    @Test fun failedPictureLeavesSubsequentPreloadSlotsFree() = runBlocking {
        assertEquals(true, PictureReads.attempt("expired") { false })
        assertEquals(false, PictureReads.attempt("expired") { error("retried expired image") })
        assertEquals(true, PictureReads.attempt("other-picture") { true })
        assertEquals("visible", PictureReads.reading("expired", visible = true) { "visible" })
    }

    @Test fun stalledPreloadDoesNotBlockAnOpenedCard() = runBlocking {
        val release = CompletableDeferred<Unit>()
        val preload = async(start = CoroutineStart.UNDISPATCHED) { PictureReads.reading("slow") { release.await() } }
        try {
            assertEquals("shown", kotlinx.coroutines.withTimeoutOrNull(1500) {
                PictureReads.reading("slow", visible = true) { "shown" }
            })
        } finally { release.complete(Unit); preload.await() }
    }

    @Test fun aVisibleCardSharesItsReadButOtherPicturesDoNotWait() = runBlocking {
        val ready = CompletableDeferred<Unit>()
        val cache = mutableSetOf<String>()
        val downloads = mutableListOf<String>()
        suspend fun load(id: String, visible: Boolean = false) = PictureReads.reading(id, visible) {
            if (id !in cache) {
                downloads += id
                if (id == "card") ready.await()
                cache += id
            }
        }
        val preload = async(start = CoroutineStart.UNDISPATCHED) { load("card") }
        val visible = async(start = CoroutineStart.UNDISPATCHED) { load("card", visible = true) }
        load("other")
        ready.complete(Unit)
        preload.await()
        visible.await()
        assertEquals(listOf("card", "other"), downloads)
    }

    @Test fun anImageMustBelongToTheChatsAccountAndHaveAnImageSource() {
        val slot = "account:0123456789abcdef0123456789abcdef:"
        val chat = google.copy(id = "google-direct:${slot}1")
        val card = card(chat, "google-media:${slot}link-preview:1")
        val image = card.attachments.single()
        val wrong = listOf(image.copy(id = "google-media:link-preview:1"), image.copy(sourceUrl = "instagram-media:1"),
            image.copy(id = "google-media:${slot}"), image.copy(id = "google-media:${slot}link-preview:2", size = 20L shl 20))
        assertEquals(listOf(image), LinkPictures.wanted(chat, listOf(card) + wrong.map { card.copy(attachments = listOf(it)) }, false))
    }
}
