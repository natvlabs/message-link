package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.MediaChunk
import com.natvlabs.messagelink.protocol.MediaReadParams
import com.natvlabs.messagelink.protocol.MessageAttachment
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/** The server's media.read, one chunk of an attachment at a time (the inbox's session; an in-memory server in the checks). */
internal fun interface MediaRead {
    suspend fun read(params: MediaReadParams): MediaChunk
}

/** A file kept on the phone's shelf (a refused Send later's): read whole to open it or draw a photo, or only a clip's still to draw it. Null when there is none. */
internal interface ShelvedFile {
    suspend fun file(): OutgoingFile?
    suspend fun still(): ByteArray?
}

/**
 * The phone's own pixels for what it sends and shows, and the pictures read from the server. A file being sent is drawn from the phone's bytes under the key
 * its pending row draws it by ([hold]), and once matched to the server's copy ([matched]) under that copy's keys too, so a sent photo never draws the
 * service's preview while its upload settles ([dressed]). The rules that keep a sent photo from going sharp, blurred, sharp live here: Google renaming a
 * photo's key as its upload settles, the last [RECENT_SENDS] sends' pixels kept by copy id at any size, a photo being the phone's own only while its pixels
 * are here, and an album's photos matched by name alone. Pictures read from the server are kept within [PICTURE_CACHE_BYTES].
 */
internal class OwnPixels(private val media: MediaRead, private val log: (String) -> Unit = {}) {
    /** The pictures of files being sent, by the key their pending row draws them under: shown from the phone before the server has them. */
    private val localPictures = java.util.concurrent.ConcurrentHashMap<String, ByteArray>()
    private val localPosters = java.util.concurrent.ConcurrentHashMap<String, ByteArray>()
    // The phone's pixels for the last few sends, by the server copy's id. Google names a photo by its media ids, which change as the upload settles,
    // so the same photo comes back under two or three keys in its first seconds; each new one is drawn from these too. Keyed by the first only, the
    // second drew Google's preview blurred and the third faded in: sharp, blurred, sharp. Guarded by [pictures], as pictures are read off the inbox's thread.
    private val sentPixels = object : LinkedHashMap<String, SentPixels>() {
        override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, SentPixels>) = size > RECENT_SENDS
    }
    /** The width and height of pictures sent from here, by the server copy's id, for copies that arrive without them. */
    private val shapes = java.util.concurrent.ConcurrentHashMap<String, Pair<Int, Int>>()
    private val pictures = LinkedHashMap<String, ByteArray>(32, 0.75f, true)

    /** A send's pixels: one picture (a photo, or a video's still), or an album's files to match by name. [drawn]: by each of the server's keys they were drawn under. */
    private class SentPixels(val picture: ByteArray? = null, val album: List<OutgoingFile>? = null) { val drawn = HashMap<String, ByteArray>() }

    /** [file] drawn from the phone's own bytes under [key] (a pending row's, or a Send later stand-in's file by its place), until [release] or [forget]. */
    fun hold(key: String, file: OutgoingFile) {
        localPictures[key] = file.bytes
        file.thumbnail?.let { localPosters[key] = it }
    }

    /** The bytes held under [key] go; a photo's stay drawn, so the server's row shows it without reading it back. */
    fun release(key: String, file: OutgoingFile) {
        localPosters.remove(key)
        localPictures.remove(key)?.takeIf { file.isPicture }?.let { cachePicture(key + SENT, it) }
    }

    // Files kept on the phone's shelf rather than in memory (a refused Send later's), by the key their row draws them under: read when the row is
    // drawn or the file opened, so a start holds none of their bytes. A read that finds nothing is the source's to report.
    private val shelved = java.util.concurrent.ConcurrentHashMap<String, ShelvedFile>()

    /** [key]'s file read from [source] when it is drawn or opened, until [forget]. */
    fun shelve(key: String, source: ShelvedFile) { shelved[key] = source }

    /** A send's held bytes go: its row's, and its album's photos'. */
    fun forget(send: PendingSend) {
        localPictures.remove(send.localId); localPosters.remove(send.localId)
        shelved.remove(send.localId)
        send.album?.forEach { (key, _) -> localPictures.remove(key) }
    }

    /** [send]'s server copy (or album tiles) found: each keeps drawing the phone's pixels under its own keys, rather than blanking while read again. */
    fun matched(send: PendingSend, match: OutboxMatch): Unit = synchronized(pictures) {
        // An album kept as one message per photo: each copy keeps the phone's pixels of its tile.
        match.tiles?.forEachIndexed { i, copy ->
            // A tombstone or a row whose attachment has not arrived yet proves no pixels.
            if (copy == null || copy.isDeleted || copy.isHidden) return@forEachIndexed
            val bytes = send.album!![i].second.bytes
            val sent = SentPixels(picture = bytes).also { sentPixels[copy.id] = it }
            val photo = copy.attachments.singleOrNull()?.takeIf { it.type == "img" } ?: return@forEachIndexed
            drawSent(sent, photo.id ?: return@forEachIndexed, bytes)
        }
        val copy = match.copy ?: return
        val bytes = localPictures[send.localId]
        val key = copy.attachments.firstOrNull()?.id
        // A video's upload is not its still. Keep the frame made while picking it under the confirmed attachment's key, too.
        val poster = if (send.file?.isPicture == true) bytes else send.file?.thumbnail
        val sent = SentPixels(poster, send.album?.map { it.second })
        if (poster != null || sent.album != null) sentPixels[copy.id] = sent
        if (poster != null && key != null) drawSent(sent, key, poster)
        // And its shape, where the service's copy does not say it: the picture was measured when it was picked.
        val file = send.file
        if (file?.width != null && file.height != null && copy.attachments.firstOrNull()?.let { it.width == null || it.height == null } == true) shapes[copy.id] = file.width to file.height
        // An album's photos keep the phone's pixels too, each under its own key, where the copy's photos are certainly the ones sent in that
        // order: named as they were sent. A service that renames them (or reorders) draws its own copies; guessing could put one photo's pixels
        // on another (the PC's PhotoSend probe refuses the same guess).
        sent.album?.let { album -> albumPictureFiles(album, copy.attachments).forEach { (photo, file) -> drawSent(sent, photo.id!!, file.bytes) } }
    }

    /**
     * [message] as drawn: a recent send's photo come back under a key not drawn from the phone yet is drawn from it now, a photo the phone sent is never
     * marked a preview, and a copy that arrived without its shape takes the one measured when it was picked.
     */
    fun dressed(message: ChatMessage): ChatMessage {
        keepSentPixels(message)
        return shaped(message)
    }

    /** The bytes the phone has of the file named [key], which has no smaller copy: held, or drawn lately. */
    fun bytesOf(key: String): ByteArray? = localPictures[key] ?: sentUnder(key) ?: synchronized(pictures) { pictures[key + ONLY] }

    /** A video's still for [key]: the one picked with it, or one made from [video]. */
    fun posterOf(key: String, video: ByteArray): ByteArray? = localPosters[key] ?: runCatching { VideoFrames.of(video) }.getOrNull()

    /** A picture this phone sent, drawn from its own bytes until the server's copy is drawn. */
    fun own(picture: Picture): ByteArray? = localPosters[picture.key] ?: localPictures[picture.key]?.takeUnless { picture.isVideo }

    /**
     * [picture]: the phone's own, one drawn lately, or read from the server and kept ([inline]: the copy a conversation draws, Picture.copyName). Null
     * when it can't be read now, and for a video nobody has a still of: asked for one, the server answers with the whole video. The still the server
     * makes itself ([stillFromServer]) is given only [inline].
     */
    suspend fun picture(picture: Picture, inline: Boolean): ByteArray? {
        own(picture)?.let { return it }
        val key = picture.copyName(inline)
        (sentUnder(picture.key) ?: synchronized(pictures) { pictures[key] })?.let { return it }
        // Kept on the shelf: a photo's bytes, or a clip's still, never a clip whole.
        shelved[picture.key]?.let { source ->
            return withContext(Dispatchers.IO) { if (picture.isVideo) source.still() else source.file()?.bytes }
                ?.also { cachePicture(key, it) }
        }
        val made = picture.stillFromServer
        if (picture.isVideo && picture.attachment.still == null && !(made && inline)) return null
        val bytes = java.io.ByteArrayOutputStream()
        try {
            // A still the server made fits one chunk. A server that makes none may begin to send the video instead.
            val total = chunks({ MediaReadParams(picture.attachment, it, MEDIA_CHUNK, inline = inline) }, if (made) MEDIA_CHUNK.toLong() else MEDIA_LIMIT) { bytes.write(it) } ?: return null
            if (made && total > bytes.size()) return null
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            return null
        }
        return bytes.toByteArray().also { cachePicture(key, it) }
    }

    /** A scheduled file's bytes whole, as the service handed them over, read through [from]; null when they could not all be read. */
    suspend fun readWhole(attachment: MessageAttachment, from: MediaRead = media): ByteArray? = withContext(Dispatchers.IO) {
        val bytes = java.io.ByteArrayOutputStream()
        try {
            val total = chunks({ MediaReadParams(attachment, it, MEDIA_CHUNK, save = true) }, from = from) { bytes.write(it) } ?: return@withContext null
            if (bytes.size().toLong() < total) null else bytes.toByteArray()
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            log("live scheduled file read failed type=${e.javaClass.simpleName}")
            null
        }
    }

    /**
     * A message's file into [into]: the phone's own bytes while it holds them (a photo sent from here among them), else read from the server, with [save]
     * as the service hands it over (a clip, a recording, a photograph's original), which is not the still a read gives (MediaReadParams). False when it
     * could not be read whole; nothing partial is left behind.
     */
    suspend fun download(media: Picture, into: java.io.File, save: Boolean): Boolean = withContext(Dispatchers.IO) {
        // Of a sent video only the still is kept once it has gone.
        val own = localPictures[media.key] ?: if (media.attachment.type == "img" && !media.isVideo) sentUnder(media.key) else null
        own?.let { bytes -> into.writeBytes(bytes); return@withContext true }
        shelved[media.key]?.let { source -> into.writeBytes((source.file() ?: return@withContext false).bytes); return@withContext true }
        val partial = MediaFiles.partialOf(into)
        try {
            var receipt: String? = null
            partial.outputStream().use { out ->
                var written = 0L
                val total = chunks({ MediaReadParams(media.attachment, it, MEDIA_CHUNK, save = save) },
                    finished = { receipt = it }) { out.write(it); written += it.size } ?: return@withContext false
                if (written != total) return@withContext false
            }
            if (!partial.renameTo(into)) return@withContext false
            if (save) synchronized(receipts) {
                receipts.remove(into.path)
                receipt?.takeIf { it.length == 32 }?.let {
                    if (receipts.size >= 8) receipts.remove(receipts.keys.first())
                    receipts[into.path] = it
                }
            }
            true
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            log("live download failed type=${e.javaClass.simpleName}")
            false
        } finally {
            partial.delete()
        }
    }

    // The server holds at most eight recent downloads per connection. A poster may
    // finish first, so wait for the viewer to open that file before acknowledging it.
    private val receipts = LinkedHashMap<String, String>()

    suspend fun opened(picture: Picture, file: java.io.File) {
        val receipt = synchronized(receipts) { receipts.remove(file.path) } ?: return
        try { media.read(MediaReadParams(picture.attachment, file.length(), 0, save = true, receipt = receipt)) }
        catch (e: CancellationException) { throw e }
        catch (_: Exception) { /* The file is complete even if its receipt expired. */ }
    }

    // The one chunked read: chunks of the params [at] each offset gives, each handed to [take], until all [limit] or less is read. The total the
    // server named, or null when a chunk came empty.
    private suspend fun chunks(
        at: (Long) -> MediaReadParams, limit: Long = MEDIA_LIMIT, finished: (String?) -> Unit = {}, from: MediaRead = media, take: (ByteArray) -> Unit,
    ): Long? {
        var read = 0L
        var total: Long
        do {
            val chunk = from.read(at(read))
            val data = java.util.Base64.getDecoder().decode(chunk.data)
            if (data.isEmpty()) return null
            take(data)
            read += data.size
            total = chunk.total
            if (read == total) finished(chunk.receipt)
        } while (read < total && total <= limit)
        return total
    }

    private fun drawSent(sent: SentPixels, key: String, bytes: ByteArray) {
        sent.drawn[key] = bytes
        cachePicture(key + SENT, bytes)
    }

    // The phone's pixels of what it sent, under the server's [key]: kept to draw again, or a recent send's, which may be too large for that.
    private fun sentUnder(key: String): ByteArray? = synchronized(pictures) { pictures[key + SENT] ?: sentPixels.values.firstNotNullOfOrNull { it.drawn[key] } }

    // A recent send's copy whose photo has come back under a key not drawn from the phone yet.
    private fun keepSentPixels(message: ChatMessage): Unit = synchronized(pictures) {
        val sent = sentPixels[message.id] ?: return
        val photos = sent.album?.let { albumPictureFiles(it, message.attachments).map { (photo, file) -> photo to file.bytes } }
            ?: listOfNotNull(sent.picture?.let { bytes -> message.attachments.firstOrNull()?.let { it to bytes } })
        photos.forEach { (photo, bytes) -> photo.id?.takeIf { it !in sent.drawn }?.let { drawSent(sent, it, bytes) } }
    }

    private fun shaped(message: ChatMessage): ChatMessage {
        val first = message.attachments.firstOrNull() ?: return message
        // A photo sent from here is drawn from the phone's own bytes: never a preview, whatever Google says while its upload settles. Marked one, it
        // goes sharp, blurred, then sharp again a moment after sending. Once those bytes are gone it is what the service says: what is read for it then
        // is Google's preview, which would otherwise be kept, opened and saved as the photo.
        fun ours(photo: MessageAttachment) = photo.availability != null && photo.id?.let(::sentUnder) != null
        if (message.attachments.any(::ours)) return shaped(message.copy(attachments = message.attachments.map { if (ours(it)) it.copy(availability = null) else it }))
        val (width, height) = shapes[message.id] ?: return message
        if (first.width != null && first.height != null) return message
        return message.copy(attachments = listOf(first.copy(width = width.toDouble(), height = height.toDouble())) + message.attachments.drop(1))
    }

    // Kept to draw again soon, within [PICTURE_CACHE_BYTES]: one over a sixth of it (a clip, a long recording, a document) is not kept, and the least
    // recently drawn go until the rest fit (removeEldestEntry would take only one an insert, so a large one stayed far past the bound).
    private fun cachePicture(key: String, bytes: ByteArray) = synchronized(pictures) {
        if (bytes.size > PICTURE_CACHE_BYTES / 6) { pictures.remove(key); return@synchronized }
        pictures[key] = bytes
        var total = pictures.values.sumOf { it.size.toLong() }
        val oldest = pictures.entries.iterator()
        while (total > PICTURE_CACHE_BYTES && oldest.hasNext()) {
            total -= oldest.next().value.size
            oldest.remove()
        }
    }

    companion object {
        // What a picture sent from here is kept under, whichever copy of it is asked for.
        private const val SENT = "#sent"
        const val MEDIA_CHUNK = 1 shl 20
        const val MEDIA_LIMIT = 256L shl 20
        const val PICTURE_CACHE_BYTES = 48L shl 20
        /** How many recent sends keep their pixels by copy id. */
        const val RECENT_SENDS = 8
    }
}
