package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.protocol.ScheduledFiles
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import java.io.File

/** Where pictures and files come from when the phone keeps no copy on disk: the joined server's inbox (LiveInbox). */
interface PictureSource {
    /** Unknown until the first state arrives. */
    val makesVideoStills: StateFlow<Boolean?>
    /** A picture being sent, from the phone's own bytes. */
    fun ownPicture(picture: Picture): ByteArray?
    suspend fun picture(picture: Picture, inline: Boolean): ByteArray?
    suspend fun download(media: Picture, into: File, save: Boolean): Boolean
    suspend fun opened(media: Picture, file: File)
}

/**
 * One read at a time of each thing asked for by name: whoever asks while it is being read is given what that read brings. It goes on for as long as anyone
 * waits for it, so a tile coming on screen takes over the read begun ahead of it, and stops when the last one lets go.
 */
internal class SharedReads<T : Any> {
    private class Read<T : Any>(val job: Deferred<T?>) { var askers = 0 }
    private val reading = HashMap<String, Read<T>>()
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    suspend fun of(name: String, read: suspend () -> T?): T? =
        await(name, synchronized(reading) { reading.getOrPut(name) { Read(scope.async { read() }) }.also { it.askers++ } })

    /** What a read of [name] already under way brings; null when there is none. */
    suspend fun underWay(name: String): T? = synchronized(reading) { reading[name]?.also { it.askers++ } }?.let { await(name, it) }

    private suspend fun await(name: String, shared: Read<T>): T? {
        try {
            return shared.job.await()
        } finally {
            synchronized(reading) {
                if (--shared.askers == 0) { shared.job.cancel(); reading.remove(name) }
            }
        }
    }
}

/**
 * The pictures and files of messages, for every screen that draws, opens, saves or shares one: each copy (Picture.copyName) is read from the server once
 * and kept on the phone (PictureFiles; a file, or a photo too large for it, in MediaFiles), and a video is drawn by its still (VideoPosters). [reads] is
 * the turn a read of the server takes: what the phone holds is never kept waiting behind them.
 */
class MessagePictures internal constructor(
    private val files: PictureFiles, private val media: MediaFiles, private val posters: VideoPosters, private val reads: Semaphore,
    private val source: () -> PictureSource?, private val drawable: (ByteArray) -> Boolean = ::isPicture,
) {
    private val copies = SharedReads<ByteArray>()
    private val downloads = SharedReads<File>()

    /**
     * [picture] for a conversation ([inline]) or whole, and a video's still either way; null when it cannot be read now. [onScreen] false for one read
     * ahead of its row, for which no video is downloaded, here or by the server.
     */
    // Off the main thread throughout (the viewer and the avatars ask from their compositions): a read's answer is JSON and Base64 to unpack, and the
    // copy kept is a file.
    suspend fun picture(picture: Picture, inline: Boolean, onScreen: Boolean = true): ByteArray? = withContext(Dispatchers.IO) {
        val from = source() ?: return@withContext null
        from.ownPicture(picture)?.let { return@withContext it }
        // A scheduled message's file (protocol 37) is read from the server each time and kept in memory only: it is not sent yet, and no copy of it is written here.
        if (picture.attachment.id?.startsWith(ScheduledFiles.PREFIX) == true)
            return@withContext if (picture.isVideo) null else reads.withPermit { from.picture(picture, inline) }
        if (picture.isVideo) return@withContext posters.read(picture, onScreen,
            // Naming no still, only the phone's own can answer (a video sent from here), which takes no turn.
            thumbnail = { if (picture.attachment.still == null) from.picture(picture, inline = false) else reads.withPermit { from.picture(picture, inline) } },
            serverStills = from.makesVideoStills,
            made = { reads.withPermit { from.picture(picture, inline = true) } },
            original = { original(picture, from) })
        copy(from, picture, inline)
    }

    /** Decoding a row ahead can use local copies even when a network request is off limits. */
    internal fun cachedTile(picture: Picture): ByteArray? {
        source()?.ownPicture(picture)?.let { return it }
        if (picture.isVideo) return files.read(picture.tileName)
        return files.read(picture, inline = true) ?: if (picture.attachment.availability == null &&
            picture.tileName == picture.copyName(inline = false)) saved(picture) else null
    }

    private suspend fun copy(from: PictureSource, picture: Picture, inline: Boolean): ByteArray? {
        // Drawn from any copy kept, which is not always the one a read of the whole photo may be given.
        if (inline) files.read(picture, inline = true)?.let { return it }
        val whole = picture.copyName(inline) == picture.copyName(inline = false)
        val key = picture.copyName(inline)
        return copies.of(key) {
            PictureReads.reading(key, visible = true) {
                files.read(picture, inline) ?: (if (whole) saved(picture) else null)
                    ?: reads.withPermit { from.picture(picture, inline) }?.also { bytes ->
                        if (source() !== from || !drawable(bytes)) return@also
                        if (whole && bytes.size > PictureFiles.MAX_PICTURE) media.write(picture, bytes) else files.write(picture, inline, bytes)
                    }
            }
        }
    }

    // The photo as saved, shared or forwarded before, or too large for the pictures' store.
    private fun saved(picture: Picture): ByteArray? = try {
        media.fileOf(picture, save = true).takeIf { it.length() > 0 }?.let { file -> file.readBytes().also { file.setLastModified(System.currentTimeMillis()) } }
    } catch (e: java.io.IOException) {
        null
    }

    /** A message's file on this phone as its service hands it over (a clip, a recording, a photo's original), read from the server the first time; null when it cannot be read now. */
    // Off the main thread throughout (the viewer's Save, Share and Play ask from it): the file's name is a hash, and keeping the folder under its limit lists
    // and sorts every file in it.
    suspend fun file(picture: Picture): File? = withContext(Dispatchers.IO) {
        val from = source() ?: return@withContext null
        original(picture, from)?.also { from.opened(picture, it) }
    }

    private suspend fun original(picture: Picture, from: PictureSource): File? {
        val file = media.fileOf(picture, save = true)
        // One download a file at a time: a voice note and the viewer asking at once would otherwise write the same partial file over each other.
        return downloads.of(file.path) {
            if (file.length() > 0) { file.setLastModified(System.currentTimeMillis()); return@of file }
            // A photo's original is the whole copy the screens read, often here already or on its way.
            if (picture.isPhoto && picture.attachment.availability == null)
                (copies.underWay(picture.copyName(inline = false)) ?: files.read(picture, inline = false))?.let { bytes ->
                    return@of if (file.length() > 0) file else media.write(picture, bytes)
                }
            // A video that is only its still is the one the screens show.
            if (picture.attachment.stillOnly) return@of picture(picture, inline = false)?.let { media.write(picture, it) }
            // Each file has a folder of its own, so it can carry the sender's name (MediaFiles).
            file.parentFile?.mkdirs()
            if (!from.download(picture, file, save = true)) return@of null
            media.trim()
            file
        }
    }

    private val Picture.isPhoto get() = !isVideo && attachment.type == "img"
}
