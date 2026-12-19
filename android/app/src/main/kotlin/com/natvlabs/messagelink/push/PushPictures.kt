package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.live.AheadPictures
import com.natvlabs.messagelink.live.WholeHistory
import com.natvlabs.messagelink.live.PictureReads
import com.natvlabs.messagelink.live.tileName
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
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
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
 * Only incoming photos and supplied thumbnails, using the copy a conversation draws. Never Instagram's: its background reads are budgeted.
 */
internal object PushPictures {
    private const val MOST = 6
    private const val CHUNK = 1 shl 20
    private const val PICTURE_MS = 20_000L

    /** One budget across all feed pages and the job's linger. A later edit or removal replaces the earlier candidate. */
    class Batch(private val ahead: List<String>, rows: List<ChatSummary> = emptyList()) {
        private val spam = rows.filter { it.isSpam }.mapTo(mutableSetOf()) { it.id }
        private val pending = mutableMapOf<String, MutableMap<String, ChatMessage>>()
        private val tried = mutableSetOf<String>()
        private var first = true

        suspend fun take(result: HistoryFeedResult, done: Boolean, sync: suspend (String) -> List<ChatMessage>?,
            has: (Picture) -> Boolean, prepare: suspend (Picture) -> Unit) {
            if (tried.size == MOST) return
            if (result.reset) pending.clear()
            for (row in result.rows) {
                if (row.isSpam) spam.add(row.id) else spam.remove(row.id)
            }
            for (change in result.changes) {
                val id = change.chatId
                if (change.reset || change.truncated) pending.remove(id)
                for (message in change.messages) {
                    if (message.chatId != id) continue
                    if (message.attachments.isEmpty() || message.isHidden || message.isDeleted) pending[id]?.remove(message.id)
                    else pending.getOrPut(id) { mutableMapOf() }[message.id] = message
                }
                for (removed in change.removed) pending[id]?.remove(removed)
            }
            for (id in result.removedRows) pending.remove(id)
            if (!done) return
            if (first) {
                first = false
                // The just-synced copy also supplies photos when the feed cursor was already up to date.
                for (id in ahead) sync(id)?.let { messages ->
                    pending[id] = messages.filter { it.chatId == id }.associateByTo(mutableMapOf()) { it.id }
                }
            }
            for (id in spam) pending.remove(id)
            val newest = pending.values.asSequence().flatMap { it.values }
                .sortedWith(compareByDescending<ChatMessage> { it.chatId in ahead }.then(WholeHistory.order.reversed()))
            val wanted = AheadPictures.incoming(newest)
                .filterNot { it.key in tried || has(it) }
                .take(MOST - tried.size).toList()
            pending.clear()
            for (picture in wanted) {
                tried += picture.key
                prepare(picture)
            }
        }
    }

    suspend fun recentLinks(head: Remembered, ahead: List<String>, copy: (String) -> KeptConversation?,
        target: PushTarget? = null, version: Int = 0, prepare: suspend (Picture) -> Boolean) {
        val inbox = OfflineInbox(head)
        val ids = (ahead + head.chats.sortedByDescending { it.lastActivity }.map { it.id }).distinct()
            .filter { it !in head.owed && LinkPictures.supports(it) }
        LinkPictures.recent(ids, { id ->
            val row = inbox.chat(id) ?: return@recent emptyList()
            val privateReading = inbox.readsPrivately(wordOf(serviceOf(id)!!))
            target?.linksWhileAway(id, privateReading, version) ?: LinkPictures.wanted(row, copy(id)?.messages.orEmpty(), privateReading, version = version)
        }) { image ->
            val picture = Picture(image.id!!, image)
            PictureReads.reading(picture.tileName) { prepare(picture) }
        }
    }

    suspend fun keep(connection: Connection, files: PictureFiles, picture: Picture, current: () -> Boolean): Boolean {
        if (!current() || files.has(picture)) return false
        val bytes = try {
            withTimeoutOrNull(PICTURE_MS) { read(connection, picture.attachment, current) }
        } catch (e: CancellationException) { throw e } catch (_: Exception) { null } ?: return false
        if (!isPicture(bytes) || !current()) return false
        files.write(picture.tileName, bytes, current)
        return true
    }

    internal fun request(photo: MessageAttachment, offset: Long, version: Int): MediaReadParams? {
        val protect = LinkPictures.generatedMessenger(photo)
        if (protect && version < com.natvlabs.messagelink.protocol.MEDIA_PREFETCH) return null
        return MediaReadParams(photo, offset, CHUNK, inline = true, prefetch = protect)
    }

    // Use one connection throughout. A retry after reconnect could reach an older server.
    suspend fun read(connection: Connection, photo: MessageAttachment, current: () -> Boolean): ByteArray? {
        val bytes = java.io.ByteArrayOutputStream()
        do {
            if (!current()) return null
            val chunk = connection.call(Methods.MediaRead, paramsOf(request(photo, bytes.size().toLong(), connection.version) ?: return null), MediaChunk.serializer())
            val data = java.util.Base64.getDecoder().decode(chunk.data)
            if (data.isEmpty() || chunk.total !in 1..PictureFiles.MAX_PICTURE || bytes.size().toLong() + data.size > chunk.total) return null
            bytes.write(data)
        } while (bytes.size() < chunk.total)
        return bytes.toByteArray()
    }
}
