package com.natvlabs.messagelink.live

import android.graphics.Bitmap
import android.media.MediaDataSource
import android.media.MediaMetadataRetriever
import com.natvlabs.messagelink.model.Picture
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import java.io.ByteArrayOutputStream
import java.io.File

/**
 * A video's still for its tile and the viewer, kept once made: from the video when it was played on this phone, else the one its service names. Without
 * either, and only for a tile on screen, the one the server makes; failing that the whole video is downloaded for a frame, at most [MOST] bytes and on a
 * network that is not metered. Otherwise the tile shows its play button alone.
 */
class VideoPosters internal constructor(
    private val media: MediaFiles, private val pictures: PictureFiles, private val metered: () -> Boolean,
    private val frameOf: (File) -> ByteArray? = VideoFrames::of, private val isStill: (ByteArray) -> Boolean = ::isPicture,
    private val log: (String) -> Unit = { android.util.Log.i("MessageLink", it) },
) {
    // What takes a whole video, one at a time: the server making a still from one, and a download with the frame made from it. A still its service names never
    // waits behind either.
    private val downloading = Semaphore(1)
    // The tile, the viewer and the look-ahead can ask for the same still at once. A video is downloaded apart from a still that is only read, so what is
    // read ahead never downloads one and a tile never takes the look-ahead's "none" for its answer.
    private val thumbnails = SharedReads<ByteArray>()
    private val frames = SharedReads<Found>()

    /** [thumbnail] gives the still the phone or the service has, null for none; [made] has the server make one from the video, null when it can't; [original] downloads the video. */
    suspend fun read(
        picture: Picture, onScreen: Boolean, thumbnail: suspend () -> ByteArray?,
        serverStills: StateFlow<Boolean?>? = null, made: suspend () -> ByteArray? = { null }, original: suspend () -> File?,
    ): ByteArray? = withContext(Dispatchers.IO) {
        val began = System.nanoTime()
        val found = find(picture, onScreen, thumbnail, serverStills, made, original)
        if (found != null || onScreen) log("video thumbnail from=${found?.from ?: "none"} bytes=${found?.still?.size ?: 0} " +
            "video_bytes=${found?.downloaded ?: 0} waited_ms=${(System.nanoTime() - began) / 1_000_000}")
        found?.still
    }

    private class Found(val from: String, val still: ByteArray, val downloaded: Long = 0)

    private suspend fun find(
        picture: Picture, onScreen: Boolean, thumbnail: suspend () -> ByteArray?,
        serverStills: StateFlow<Boolean?>?, made: suspend () -> ByteArray?, original: suspend () -> File?,
    ): Found? {
        val key = picture.tileName
        pictures.read(key)?.takeIf(isStill)?.let { return Found("kept", it) }
        media.fileOf(picture, save = true).takeIf { it.length() > 0 }?.let(frameOf)?.let { pictures.write(key, it); return Found("played", it) }
        thumbnails.of(key) {
            PictureReads.reading(key, visible = onScreen) {
                pictures.read(key)?.takeIf(isStill) ?: thumbnail()?.takeIf(isStill)?.also { pictures.write(key, it) }
            }
        }?.let { return Found("thumbnail", it) }
        // No clip to make one from where the still is all there is.
        if (!onScreen || picture.attachment.stillOnly) return null
        return frames.of(key) {
            // A kept conversation can open before the first state. Wait without occupying a download or picture slot.
            val ask = picture.stillFromServer && serverStills?.filterNotNull()?.first() == true
            downloading.withPermit {
                if (ask) made()?.takeIf(isStill)?.let { pictures.write(key, it); return@withPermit Found("server", it) }
                if ((picture.attachment.size ?: 0) !in 1..MOST) return@withPermit null
                // Asked once its turn comes: the phone may have left Wi-Fi while it waited.
                val video = if (metered()) null else original()
                video?.let(frameOf)?.let { pictures.write(key, it); Found("video", it, video.length()) }
            }
        }
    }

    private companion object {
        const val MOST = 8L shl 20
    }
}

/** A bounded, upright JPEG from a clip, off the UI thread at every caller. No copy of the whole decoded video is held. */
object VideoFrames {
    fun of(file: File): ByteArray? = frame { setDataSource(file.path) }

    fun of(bytes: ByteArray): ByteArray? = object : MediaDataSource() {
        override fun getSize(): Long = bytes.size.toLong()
        override fun close() = Unit
        override fun readAt(position: Long, buffer: ByteArray, offset: Int, size: Int): Int {
            if (position < 0 || position >= bytes.size) return -1
            val count = minOf(size, bytes.size - position.toInt())
            bytes.copyInto(buffer, offset, position.toInt(), position.toInt() + count)
            return count
        }
    }.use { source -> frame { setDataSource(source) } }

    private fun frame(source: MediaMetadataRetriever.() -> Unit): ByteArray? = try {
        MediaMetadataRetriever().use { retriever ->
            retriever.source()
            // Avoid a camera's black first frame; for a short clip choose its middle, for longer clips at most a second in.
            val millis = retriever.extractMetadata(MediaMetadataRetriever.METADATA_KEY_DURATION)?.toLongOrNull() ?: 0
            val at = (millis / 2).coerceIn(0, 1000) * 1000
            val bitmap = retriever.getScaledFrameAtTime(at, MediaMetadataRetriever.OPTION_CLOSEST_SYNC, 960, 960) ?: return null
            try {
                ByteArrayOutputStream().use { out -> if (bitmap.compress(Bitmap.CompressFormat.JPEG, 85, out)) out.toByteArray() else null }
            } finally { bitmap.recycle() }
        }
    } catch (e: Exception) {
        android.util.Log.i("MessageLink", "video thumbnail failed type=${e.javaClass.simpleName}")
        null
    }
}
