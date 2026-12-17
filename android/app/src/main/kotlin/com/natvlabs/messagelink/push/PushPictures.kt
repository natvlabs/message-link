package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.live.PictureFiles
import com.natvlabs.messagelink.live.KeptConversation
import com.natvlabs.messagelink.live.LinkPictures
import com.natvlabs.messagelink.live.OfflineInbox
import com.natvlabs.messagelink.live.PushTarget
import com.natvlabs.messagelink.live.Remembered
import com.natvlabs.messagelink.live.wordOf
import com.natvlabs.messagelink.live.serviceOf
import com.natvlabs.messagelink.live.isPicture
import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.Connection
import com.natvlabs.messagelink.protocol.HistoryFeedResult
import com.natvlabs.messagelink.protocol.MediaChunk
import com.natvlabs.messagelink.protocol.MediaReadParams
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.withTimeoutOrNull

/**
 * The photos a push's catch-up brought, read into the phone's picture store (PictureFiles, as the copy MessagePictures reads) while the catch-up's
 * connection is open. Opened later, the conversation draws them at once rather than as a grey tile until a new connection is made, which can take
 * seconds (a 7 s reconnect left a photo grey for 3 s).
 *
 * Only photos someone else sent, the smaller copy a conversation draws, a few a read. Never Instagram's: its background reads are budgeted.
 */
internal object PushPictures {
    private const val MOST = 6
    private const val CHUNK = 1 shl 20
    private const val PICTURE_MS = 20_000L

    /** The photos in [result] worth reading ahead, in order. */
    fun wanted(result: HistoryFeedResult): List<MessageAttachment> =
        result.changes.asSequence()
            .filter { serviceOf(it.chatId).let { service -> service != null && service != Service.Instagram } }
            .flatMap { it.messages.asSequence() }
            .filter { !it.isOutgoing && !it.isDeleted }
            .flatMap { it.attachments.asSequence() }
            // A preview Google holds while its phone fetches the whole photo is never kept (PictureFiles), so it is not read ahead either.
            .filter { it.type == "img" && it.id != null && it.link == null && it.availability == null && it.mimeType?.startsWith("video/") != true }
            .distinctBy { it.id }
            .take(MOST)
            .toList()

    suspend fun recentLinks(head: Remembered, ahead: List<String>, copy: (String) -> KeptConversation?,
        target: PushTarget? = null, version: Int = 0, prepare: suspend (MessageAttachment) -> Boolean) {
        val inbox = OfflineInbox(head)
        val ids = (ahead + head.chats.sortedByDescending { it.lastActivity }.map { it.id }).distinct()
            .filter { it !in head.owed && LinkPictures.supports(it) }
        LinkPictures.recent(ids, { id ->
            val row = inbox.chat(id) ?: return@recent emptyList()
            val privateReading = inbox.readsPrivately(wordOf(serviceOf(id)!!))
            target?.linksWhileAway(id, privateReading, version) ?: LinkPictures.wanted(row, copy(id)?.messages.orEmpty(), privateReading, version = version)
        }) { image -> LinkPictures.reading(image.id!!) { prepare(image) } }
    }

    /** Reads each of [photos] the store does not hold yet; how many it kept. A photo that cannot be read is left to the conversation. */
    suspend fun keep(connection: Connection, files: PictureFiles, photos: List<MessageAttachment>, current: () -> Boolean = { true }): Int {
        var kept = 0
        for (photo in photos) {
            val picture = Picture(photo.id!!, photo)
            if (files.has(picture)) continue
            // Each bounded: one the server stalls is left to the conversation rather than holding up the catch-up and the photos after it.
            val bytes = try { withTimeoutOrNull(PICTURE_MS) { read(connection, photo) } } catch (e: CancellationException) { throw e } catch (e: Exception) { null } ?: continue
            if (!isPicture(bytes) || !current()) continue
            files.write(picture, inline = true, bytes)
            kept++
        }
        return kept
    }

    internal fun request(photo: MessageAttachment, offset: Long, version: Int): MediaReadParams? {
        val protect = LinkPictures.generatedMessenger(photo)
        if (protect && version < com.natvlabs.messagelink.protocol.MEDIA_PREFETCH) return null
        return MediaReadParams(photo, offset, CHUNK, inline = true, prefetch = protect)
    }

    // Use one connection throughout. A retry after reconnect could reach an older server.
    suspend fun read(connection: Connection, photo: MessageAttachment): ByteArray? {
        val bytes = java.io.ByteArrayOutputStream()
        do {
            val chunk = connection.call(Methods.MediaRead, paramsOf(request(photo, bytes.size().toLong(), connection.version) ?: return null), MediaChunk.serializer())
            val data = java.util.Base64.getDecoder().decode(chunk.data)
            if (data.isEmpty() || chunk.total !in 1..PictureFiles.MAX_PICTURE || bytes.size().toLong() + data.size > chunk.total) return null
            bytes.write(data)
        } while (bytes.size() < chunk.total)
        return bytes.toByteArray()
    }
}
