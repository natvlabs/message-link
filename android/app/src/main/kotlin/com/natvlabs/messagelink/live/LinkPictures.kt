package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MEDIA_PREFETCH
import com.natvlabs.messagelink.protocol.MessageAttachment
import kotlinx.coroutines.withTimeoutOrNull

internal object LinkPictures {
    const val CHATS = 12
    private const val MOST = 6

    fun generated(id: String) = id.contains("link-preview:")

    fun generatedMessenger(image: MessageAttachment) =
        image.id?.let { it.startsWith(AheadPictures.MESSENGER) && generated(it) } == true

    fun supports(id: String) = serviceOf(id) == Service.GoogleMessages || serviceOf(id) == Service.Messenger

    fun wanted(chat: ChatSummary, messages: List<ChatMessage>, privateReading: Boolean, ahead: MessageAttachment? = null, version: Int = 0): List<MessageAttachment> {
        if (chat.isSpam || !supports(chat.id)) return emptyList()
        val account = AccountHealths.scopeOf(chat.id)?.substringAfter(':') ?: return emptyList()
        val prefix = (AheadPictures.mediaPrefix(serviceOf(chat.id)) ?: return emptyList()) + account
        fun belongs(id: String): Boolean {
            if (!id.startsWith(prefix)) return false
            val native = id.removePrefix(prefix)
            return native.isNotBlank() && !native.startsWith("account:")
        }
        val written = messages.any { it.chatId == chat.id && it.isOutgoing && !it.isHidden && !it.id.startsWith("local:") }
        return ThreadCopy.withRowLine(messages, chat.preview).asReversed().asSequence()
            .filter { it.chatId == chat.id && !it.isDeleted && !it.isHidden }
            .filter { ahead == null || it.attachments.firstOrNull() == ahead }
            .filter { message ->
                message.isOutgoing || !privateReading && (written || chat.participants.any {
                    it.id == message.senderId && it.isSelf != true && it.isContact == true
                })
            }
            .mapNotNull { it.attachments.firstOrNull() }
            .filter { it.type == "img" && !it.link.isNullOrBlank() && it.availability == null &&
                it.mimeType?.startsWith("image/", ignoreCase = true) == true && (it.size ?: 0) in 0..PictureFiles.MAX_PICTURE }
            .filter { image ->
                val id = image.id ?: return@filter false
                if (!belongs(id)) return@filter false
                // Older servers can remove a generated Messenger card and revisit its page on failure.
                if (serviceOf(chat.id) == Service.GoogleMessages) id.startsWith(prefix + "link-preview:") && image.sourceUrl == null
                else if (generatedMessenger(image)) version >= MEDIA_PREFETCH && id.startsWith(prefix + "link-preview:") && image.sourceUrl == null
                else image.sourceUrl?.let { belongs(it) && !generated(it) } != false
            }
            .distinctBy { it.id }
            .take(MOST)
            .toList()
    }

    /** A short pass through existing copies. No history or link requests, even on a cache miss. */
    suspend fun recent(ids: List<String>, candidates: suspend (String) -> List<MessageAttachment>, prepare: suspend (MessageAttachment) -> Boolean) {
        val seen = mutableSetOf<String>()
        var attempts = 0
        withTimeoutOrNull(8_000) {
            for (id in ids.take(CHATS)) {
                kotlinx.coroutines.yield()
                var inChat = 0
                for (image in candidates(id)) {
                    if (!seen.add(image.id!!)) continue
                    if (!prepare(image)) continue
                    if (++attempts == MOST) return@withTimeoutOrNull
                    if (++inChat == 2) break
                }
            }
        }
    }
}
