package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.InboxView
import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.MessageAttachment

/** Only a supplied thumbnail is safe ahead of a video. Asking for a generated frame can fetch the entire clip. */
internal object AheadPictures {
    fun recent(chats: List<Chat>): List<List<String>> = chats.filter { InboxViews.lists(it, InboxView.All) }
        .sortedByDescending { it.lastActivity }.take(8)
        .map { row -> row.sourceChatIds.ifEmpty { listOf(row.id) }.filter { serviceOf(it) != Service.Instagram } }

    const val MESSENGER = "messenger-media:"
    private const val GOOGLE_STILL = "google-preview:"

    fun mediaPrefix(service: Service?) = when (service) {
        Service.GoogleMessages -> "google-media:"
        Service.GoogleVoice -> "gvoice-media:"
        Service.Messenger -> MESSENGER
        Service.Hermes -> "hermes-media:"
        else -> null
    }

    fun allowed(chatId: String, image: MessageAttachment): Boolean {
        val id = image.id ?: return false
        if (image.link != null || image.availability != null || id.isBlank() || image.type != "img" && image.type != "video") return false
        val service = serviceOf(chatId)
        val prefix = mediaPrefix(service) ?: return false
        if (!id.startsWith(prefix) || LinkPictures.generated(id)) return false
        if (!Picture(id, image).isVideo) {
            val source = image.smaller ?: return true
            return source.startsWith(prefix) || service == Service.GoogleMessages && source.startsWith(GOOGLE_STILL)
        }
        if (image.type != "video" || image.isGif) return false
        val still = image.still ?: return false
        return when (service) {
            Service.GoogleMessages -> still.startsWith(GOOGLE_STILL)
            Service.Messenger -> still.startsWith(prefix)
            else -> false
        }
    }

    fun incoming(messages: Sequence<ChatMessage>): Sequence<Picture> = messages
        .filter { !it.isHidden && !it.isDeleted && !it.isOutgoing }
        .flatMap { message -> message.attachments.asSequence().filter { allowed(message.chatId, it) } }
        .distinctBy { it.id }
        .map { Picture(it.id!!, it) }
}
