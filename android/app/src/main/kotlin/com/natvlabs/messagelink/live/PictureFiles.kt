package com.natvlabs.messagelink.live

import android.content.Context
import android.graphics.BitmapFactory
import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.protocol.MessageAttachment
import java.io.File
import java.security.MessageDigest

/** The smaller copy of a photo, or the still of a video, that its service names; null when it names none. */
internal val MessageAttachment.smaller: String? get() = sourceUrl?.takeIf { it.isNotBlank() && it != id }

/**
 * What reads a video's still: its smaller copy, or the video's own id where its service gave no clip ([MessageAttachment.stillOnly]). Null when its service
 * names none: then the server can make one ([stillFromServer]), or it is made here from the whole video.
 */
internal val MessageAttachment.still: String? get() = smaller ?: id.takeIf { stillOnly }

/**
 * Whether the server makes the still of this video, which its service sent without one, when a conversation's copy of it is asked for: the two services
 * the server makes them for (docs/protocol.md, media.read). Any other video asked for is answered whole.
 */
internal val Picture.stillFromServer: Boolean get() =
    isVideo && !attachment.isGif && attachment.still == null && STILLS_MADE.any { attachment.id?.startsWith(it) == true }

private val STILLS_MADE = listOf("google-media:", "gvoice-media:")

// These services have one size of a photo and answer every read with it, whatever smaller copy they name (Google names one for each of its photos).
private val ONE_SIZE = listOf("google-media:", "gvoice-media:", "hermes-media:")

/** Ends the name of a photo its service has in one copy (Picture.copyName). */
internal const val ONLY = "#only"

/**
 * The name of the copy of this picture a read gives: with [inline] the one a conversation draws, otherwise the whole one (the viewer, a moving GIF, Save
 * and Share). Where both are the same bytes they have one name, so what one reader brought the next one finds.
 *
 * What the service says of a photo can change under one id, and the bytes with it, so each has names of its own: a preview (Google's, until its phone has
 * handed over the whole photo), a photo with a smaller copy, and one without (Messenger first names some by their small copy alone). None is ever opened or
 * saved as another.
 */
internal fun Picture.copyName(inline: Boolean): String = when {
    attachment.availability != null -> if (inline) "$key#preview#inline" else "$key#preview"
    ONE_SIZE.any { attachment.id?.startsWith(it) == true } -> "$key#inline"
    attachment.smaller == null -> key + ONLY
    inline -> "$key#inline"
    else -> key
}

internal val Picture.tileName: String get() = if (isVideo) "$key#video-poster" else copyName(inline = true)

/** Whether [bytes] are a picture: an error page or a cut-off read kept as one would be drawn as nothing for good. */
internal fun isPicture(bytes: ByteArray): Boolean =
    BitmapFactory.Options().apply { inJustDecodeBounds = true }.also { BitmapFactory.decodeByteArray(bytes, 0, bytes.size, it) }.outWidth > 0

/**
 * The pictures conversations drew, in the app's own cache folder (which Android keeps private to it) under one-way names, so a conversation seen before
 * draws its photos at once after the app was ended, without reading them from the server again, as the PC's media cache does (30 days there, renewed on
 * each read). At most [LIMIT] bytes: the least recently drawn go first. Android may clear the folder; then pictures are read again.
 */
class PictureFiles(context: Context) {
    private val folder = File(context.cacheDir, "pictures").apply { mkdirs() }
    @Volatile private var since = 0L

    fun read(key: String): ByteArray? = try {
        val file = fileOf(key)
        if (!file.isFile) null else file.readBytes().also { file.setLastModified(System.currentTimeMillis()) }
    } catch (e: Exception) {
        null
    }

    /** The copy of [picture] a read gives ([copyName]); null when it is not kept, as a preview never is. */
    internal fun read(picture: Picture, inline: Boolean): ByteArray? {
        if (picture.attachment.availability != null) return null
        // A conversation also draws what it kept while the service named a smaller copy, or before a photo without one had a name of its own.
        return read(picture.copyName(inline)) ?: if (inline) read(picture.key + "#inline") else null
    }

    /** Whether the copy of [picture] a conversation draws is kept, without reading it or counting it as drawn. */
    internal fun has(picture: Picture): Boolean = runCatching { fileOf(picture.tileName).isFile || !picture.isVideo && fileOf(picture.key + "#inline").isFile }.getOrDefault(false)

    internal fun write(picture: Picture, inline: Boolean, bytes: ByteArray) {
        if (picture.attachment.availability == null) write(picture.copyName(inline), bytes)
    }

    fun write(key: String, bytes: ByteArray, current: () -> Boolean = { true }) {
        if (bytes.isEmpty() || bytes.size > MAX_PICTURE) return
        runCatching {
            val file = fileOf(key)
            val temporary = File(folder, file.name + "." + Thread.currentThread().id + ".tmp")
            temporary.writeBytes(bytes)
            // Forgetting the server while bytes were in flight must not put them back after the cache was cleared.
            if (!current()) temporary.delete()
            else if (!temporary.renameTo(file)) { file.delete(); temporary.renameTo(file) }
        }
        // Trimmed every few megabytes written, not on every write.
        since += bytes.size
        if (since > TRIM_EVERY) { since = 0; trim() }
    }

    fun forget() {
        folder.listFiles()?.forEach { it.delete() }
    }

    /** What the pictures kept take on the phone. */
    fun size(): Long = folder.listFiles()?.sumOf { it.length() } ?: 0

    private fun trim() {
        val files = folder.listFiles()?.filter { it.isFile } ?: return
        var total = files.sumOf { it.length() }
        if (total <= LIMIT) return
        for (file in files.sortedBy { it.lastModified() }) {
            if (total <= LIMIT * 3 / 4) break
            total -= file.length()
            file.delete()
        }
    }

    private fun fileOf(key: String) =
        File(folder, MessageDigest.getInstance("SHA-256").digest(key.toByteArray()).joinToString("") { "%02x".format(it) })

    companion object {
        private const val LIMIT = 256L * 1024 * 1024
        internal const val MAX_PICTURE = LIMIT / 16
        private const val TRIM_EVERY = 8L * 1024 * 1024
    }
}
