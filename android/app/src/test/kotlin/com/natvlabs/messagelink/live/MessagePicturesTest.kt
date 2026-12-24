package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.MediaChunk
import com.natvlabs.messagelink.protocol.MediaReadParams
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.serialization.Serializable
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.yield
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant

/** What drawing, opening, saving and sharing a message's pictures reads from the server (MessagePictures), over an in-memory media.read and real folders. */
class MessagePicturesTest {
    private val cache = java.nio.file.Files.createTempDirectory("pictures").toFile()
    private val context = object : android.content.ContextWrapper(null) { override fun getCacheDir() = cache }
    private val whole = ByteArray(3000) { 1 }
    private val small = ByteArray(300) { 2 }
    private val log = ArrayList<String>()
    private var metered = false

    @After fun clean() { cache.deleteRecursively() }

    /** media.read as the server answers it: only Messenger and Instagram hand over the smaller copy a photo names, or a video's still; every other read is the file. */
    private inner class Server(private val file: ByteArray = whole, val makesStills: Boolean = false) : MediaRead {
        val asked = ArrayList<MediaReadParams>()
        /** How many times something was read from its beginning. */
        val reads get() = asked.filter { it.offset == 0L }
        /** Reads of these ids wait until let go. */
        val held = HashMap<String, CompletableDeferred<Unit>>()
        @Volatile var stopped = 0
        override suspend fun read(params: MediaReadParams): MediaChunk {
            synchronized(asked) { asked += params }
            try { held[params.attachment.id]?.await() } catch (e: kotlinx.coroutines.CancellationException) { stopped++; throw e }
            val id = params.attachment.id!!
            val sizes = id.startsWith("messenger-media:") || id.startsWith("instagram-media:") || params.attachment.type == "video"
            // A server that makes none refuses Google's and begins to send Voice's whole.
            val asksForOne = params.inline && !params.save && params.attachment.type == "video" && params.attachment.sourceUrl == null
            if (asksForOne && id.startsWith("google-media:") && !makesStills) throw java.io.IOException("media_unavailable")
            val bytes = if (asksForOne && makesStills) small else if (!params.save && params.attachment.sourceUrl != null && sizes && (params.inline || params.attachment.type == "video")) small
                else if (params.attachment.availability == "preview") small else file
            val from = params.offset.toInt()
            return MediaChunk(java.util.Base64.getEncoder().encodeToString(bytes.copyOfRange(from, minOf(from + params.count, bytes.size))), bytes.size.toLong())
        }
    }

    /** The screens' pictures over [server], as after the app starts: nothing in memory, the folders as they were left. */
    private fun started(
        server: MediaRead, pixels: OwnPixels = OwnPixels(server),
        capability: MutableStateFlow<Boolean?> = MutableStateFlow((server as? Server)?.makesStills == true),
    ): MessagePictures {
        val source = object : PictureSource {
            override val makesVideoStills = capability
            override fun ownPicture(picture: Picture) = pixels.own(picture)
            override suspend fun picture(picture: Picture, inline: Boolean) = pixels.picture(picture, inline)
            override suspend fun download(media: Picture, into: File, save: Boolean) = pixels.download(media, into, save)
            override suspend fun opened(media: Picture, file: File) = pixels.opened(media, file)
        }
        val files = PictureFiles(context)
        val media = MediaFiles(context)
        return MessagePictures(files, media, VideoPosters(media, files, { metered }, frameOf = { FRAME }, isStill = { it.size == small.size || it.contentEquals(FRAME) }, log = { log += it }),
            Semaphore(4), { source }, drawable = { true })
    }

    private fun photo(id: String, smaller: String? = null, availability: String? = null, mime: String = "image/jpeg", name: String = "garden.jpg") =
        Picture(id, MessageAttachment(name = name, type = "img", mimeType = mime, isGif = mime == "image/gif", id = id, sourceUrl = smaller, availability = availability))

    private fun video(id: String, still: String? = null, size: Long? = 3000) =
        Picture(id, MessageAttachment(name = "walk.mp4", type = "video", mimeType = "video/mp4", id = id, sourceUrl = still, size = size))

    /** As each service names them: Google a smaller copy it never hands over, Hermes the photo itself, Voice none. */
    private val oneSize = listOf(photo("google-media:a", "google-preview:a"), photo("gvoice-media:b"), photo("hermes-media:c", "hermes-media:c"))

    @Test fun aPreloadLeavesTheLastSlotToATile() = runBlocking {
        val slots = Semaphore(2, acquiredPermits = 1)
        val preload = async(start = kotlinx.coroutines.CoroutineStart.UNDISPATCHED) {
            PictureReads.ahead(slots) { slots.availablePermits }
        }
        assertTrue(slots.tryAcquire())
        slots.release()
        slots.release()
        assertEquals(1, withTimeout(2000) { preload.await() })
        assertEquals(2, slots.availablePermits)
    }

    @Test fun aForgottenServersReadDoesNotRefillTheCache() {
        val files = PictureFiles(context)
        files.write(oneSize.first().tileName, small) { false }
        assertEquals(0L, files.size())
    }

    @Test fun scrollingCanDecodeLocalInstagramPhotosAndVideoPostersWithoutARequest() = runBlocking {
        val server = Server()
        val screens = started(server)
        val photo = photo("instagram-media:cached")
        val video = video("gvoice-media:played")
        val files = PictureFiles(context)
        files.write(photo.tileName, whole)
        files.write(video.tileName, small)
        assertArrayEquals(whole, screens.cachedTile(photo))
        assertArrayEquals(small, screens.cachedTile(video))
        assertNull(screens.cachedTile(photo("instagram-media:missing")))
        assertEquals(0, server.reads.size)
    }

    @Test fun aTileUsesTheCopyAPushIsFinishing() = runBlocking {
        val server = Server()
        val screens = started(server)
        val picture = oneSize.first()
        val files = PictureFiles(context)
        PictureReads.reading(picture.tileName) {
            val tile = async { screens.picture(picture, inline = true) }
            kotlinx.coroutines.delay(50)
            files.write(picture, true, whole)
            assertArrayEquals(whole, withTimeout(2000) { tile.await() })
        }
        assertEquals(0, server.reads.size)
    }

    @Test fun aPhotoWithOneSizeIsReadOnceToShowOpenSaveAndShare() = runBlocking {
        // The second is too large for memory, the third for the pictures' store too.
        for (size in listOf(3000, (OwnPixels.PICTURE_CACHE_BYTES / 6).toInt() + 1, PictureFiles.MAX_PICTURE.toInt() + 1)) for (picture in oneSize) {
            val server = Server(ByteArray(size) { 1 })
            val pictures = started(server)
            assertEquals(size, pictures.picture(picture, inline = true)!!.size)
            assertEquals(size, pictures.picture(picture, inline = false)!!.size)
            repeat(2) { assertEquals(size.toLong(), pictures.file(picture)!!.length()) }
            assertEquals("${picture.key} of $size", 1, server.reads.size)
            cache.deleteRecursively()
        }
    }

    @Test fun aPhotoShownBeforeTheAppEndedOpensAndSavesWithoutAnotherRead() = runBlocking {
        for (picture in oneSize + photo("messenger-media:e2ee")) {
            started(Server()).picture(picture, inline = true)
            val server = Server()
            assertArrayEquals(whole, started(server).picture(picture, inline = false))
            assertArrayEquals(whole, started(server).file(picture)!!.readBytes())
            assertEquals(picture.key, 0, server.reads.size)
        }
    }

    @Test fun aSavedPhotoOpensWithoutAnotherRead() = runBlocking {
        for (picture in oneSize + photo("messenger-media:d", "messenger-media:d-small")) {
            val server = Server()
            started(server).file(picture)
            assertArrayEquals(whole, started(server).picture(picture, inline = false))
            assertEquals(picture.key, 1, server.reads.size)
        }
    }

    @Test fun aGifFileIsReadOnceToShowAndAnimate() = runBlocking {
        val gif = photo("google-media:gif", "google-preview:gif", mime = "image/gif", name = "wave.gif")
        val server = Server().apply { held["google-media:gif"] = CompletableDeferred() }
        val pictures = started(server)
        // The still and the moving picture ask in the same frame.
        val still = async { pictures.picture(gif, inline = true) }
        val moving = async { pictures.picture(gif, inline = false) }
        withTimeout(5_000) { while (server.asked.isEmpty()) yield() }
        kotlinx.coroutines.delay(100)
        server.held.getValue("google-media:gif").complete(Unit)
        assertArrayEquals(whole, still.await())
        assertArrayEquals(whole, moving.await())
        assertEquals(1, server.reads.size)
    }

    @Test fun aReadLetGoOfLeavesTheNextAskerToRead() = runBlocking {
        val picture = oneSize.first()
        val server = Server().apply { held[picture.key] = CompletableDeferred() }
        val pictures = started(server)
        val scrolledAway = async { pictures.picture(picture, inline = true) }
        withTimeout(5_000) { while (server.asked.isEmpty()) yield() }
        val opened = async { pictures.picture(picture, inline = false) }
        kotlinx.coroutines.delay(100)
        scrolledAway.cancelAndJoin()
        server.held.getValue(picture.key).complete(Unit)
        assertArrayEquals(whole, withTimeout(5_000) { opened.await() })
        assertEquals("taken over, not begun again", 1, server.reads.size)
    }

    @Test fun aReadNobodyWaitsForStops() = runBlocking {
        val picture = oneSize.first()
        val server = Server().apply { held[picture.key] = CompletableDeferred() }
        val pictures = started(server)
        val scrolledAway = async { pictures.picture(picture, inline = true) }
        withTimeout(5_000) { while (server.asked.isEmpty()) yield() }
        scrolledAway.cancelAndJoin()
        withTimeout(5_000) { while (server.stopped == 0) yield() }
        server.held.clear()
        assertArrayEquals(whole, pictures.picture(picture, inline = false))
    }

    @Test fun savingAPhotoWhileItOpensTakesTheSameRead() = runBlocking {
        for (picture in listOf(oneSize.first(), photo("instagram-media:d", "instagram-media:d-small"))) {
            val server = Server().apply { held[picture.key] = CompletableDeferred() }
            val pictures = started(server)
            val opened = async { pictures.picture(picture, inline = false) }
            withTimeout(5_000) { while (server.asked.isEmpty()) yield() }
            val saved = async { pictures.file(picture) }
            kotlinx.coroutines.delay(100)
            server.held.getValue(picture.key).complete(Unit)
            assertArrayEquals(whole, opened.await())
            assertArrayEquals(whole, saved.await()!!.readBytes())
            assertEquals(1, server.reads.size)
        }
    }

    @Test fun aTileTakesOverTheStillBeingReadAheadOfIt() = runBlocking {
        val clip = video("instagram-media:v", "instagram-media:v-still", size = null)
        val server = Server().apply { held[clip.key] = CompletableDeferred() }
        val pictures = started(server)
        val ahead = async { pictures.picture(clip, inline = true, onScreen = false) }
        withTimeout(5_000) { while (server.asked.isEmpty()) yield() }
        val tile = async { pictures.picture(clip, inline = true) }
        kotlinx.coroutines.delay(100)
        ahead.cancelAndJoin()
        server.held.getValue(clip.key).complete(Unit)
        assertArrayEquals(small, withTimeout(5_000) { tile.await() })
        assertEquals(1, server.reads.size)
    }

    @Test fun aPhotoWithASmallerCopyOpensAndSavesWhole() = runBlocking {
        for (service in listOf("messenger-media", "instagram-media")) {
            val picture = photo("$service:d", "$service:d-small")
            val server = Server()
            val pictures = started(server)
            assertArrayEquals(small, pictures.picture(picture, inline = true))
            assertArrayEquals(whole, pictures.picture(picture, inline = false))
            assertArrayEquals(whole, pictures.file(picture)!!.readBytes())
            assertEquals("the smaller copy, then the whole one", listOf(true, false), server.reads.map { it.inline })
            val later = Server()
            assertArrayEquals(small, started(later).picture(picture, inline = true))
            assertArrayEquals(whole, started(later).picture(picture, inline = false))
            assertEquals(0, later.reads.size)
        }
    }

    @Test fun aSmallerCopyIsNeverOpenedAsThePhotoOnceItsServiceStopsNamingOne() = runBlocking {
        started(Server()).picture(photo("messenger-media:d", "messenger-media:d-small"), inline = true)
        val server = Server()
        assertArrayEquals(whole, started(server).picture(photo("messenger-media:d"), inline = false))
        assertEquals(1, server.reads.size)
    }

    @Test fun aPhotoFirstNamedByItsSmallCopyAloneOpensWholeOnceItsServiceHasIt() = runBlocking {
        val first = started(Server(small))
        assertArrayEquals(small, first.picture(photo("messenger-media:d"), inline = true))
        assertArrayEquals(small, first.picture(photo("messenger-media:d"), inline = false))
        val later = started(Server())
        assertArrayEquals(whole, later.picture(photo("messenger-media:d", "messenger-media:d-small"), inline = false))
        assertArrayEquals(whole, later.file(photo("messenger-media:d", "messenger-media:d-small"))!!.readBytes())
    }

    @Test fun copiesKeptUnderTheOldNamesAreStillDrawn() = runBlocking {
        for (picture in oneSize + photo("messenger-media:e2ee") + photo("instagram-media:d", "instagram-media:d-small")) {
            PictureFiles(context).write(picture.key + "#inline", small)
            val server = Server()
            assertArrayEquals(small, started(server).picture(picture, inline = true))
            assertEquals(picture.key, 0, server.reads.size)
            assertTrue("nor read ahead again", PictureFiles(context).has(picture))
        }
        // Only drawn: under that name a photo without a smaller copy may be held by one its service named before.
        assertArrayEquals(whole, started(Server()).picture(photo("messenger-media:e2ee"), inline = false))
    }

    @Test fun aPreviewIsNeverKeptAsThePhoto() = runBlocking {
        val server = Server()
        val pictures = started(server)
        val preview = photo("google-media:a", "google-preview:a", availability = "preview")
        assertArrayEquals(small, pictures.picture(preview, inline = true))
        assertArrayEquals(small, pictures.picture(preview, inline = false))
        assertArrayEquals(small, pictures.file(preview)!!.readBytes())
        assertEquals("opened and saved, it is asked for again: the service may have the whole photo by now", 3, server.reads.size)
        val arrived = photo("google-media:a", "google-preview:a")
        assertArrayEquals(whole, pictures.picture(arrived, inline = true))
        assertArrayEquals(whole, pictures.picture(arrived, inline = false))
        assertArrayEquals(whole, pictures.file(arrived)!!.readBytes())
        assertEquals(4, server.reads.size)
    }

    @Test fun onlyAnOpenedDownloadReturnsTheReceipt() = runBlocking {
        val receipt = "a".repeat(32)
        val server = Server()
        val pictures = started(MediaRead { params -> server.read(params).copy(receipt = receipt) })
        assertArrayEquals(FRAME, pictures.picture(video("messenger-media:poster", size = 3000), inline = true))
        assertTrue(server.asked.none { it.receipt != null })
        assertArrayEquals(whole, pictures.file(video("messenger-media:play", size = 3000))!!.readBytes())
        val confirm = server.asked.single { it.receipt != null }
        assertEquals(receipt, confirm.receipt)
        assertEquals(3000L, confirm.offset)
        assertEquals(0, confirm.count)
        val poster = video("messenger-media:poster")
        assertArrayEquals(whole, pictures.file(poster)!!.readBytes())
        pictures.file(poster)
        assertEquals(1, server.asked.count { it.receipt != null && it.attachment == poster.attachment })
        assertEquals(1, server.reads.count { it.attachment == poster.attachment && it.save })
    }

    @Test fun aSmallVideoOnScreenIsDownloadedForItsStillAndNeverAskedForOne() = runBlocking {
        val server = Server()
        val pictures = started(server)
        val clip = video("hermes-media:v", size = 8L shl 20)
        assertArrayEquals(FRAME, pictures.picture(clip, inline = true))
        assertTrue("only as the video", server.reads.single().save)
        assertArrayEquals(FRAME, pictures.picture(clip, inline = false))
        assertArrayEquals("the video is here to play", whole, pictures.file(clip)!!.readBytes())
        assertArrayEquals(FRAME, started(server).picture(clip, inline = true))
        assertEquals(1, server.reads.size)
    }

    @Test fun aWholeVideoIsNotDownloadedAheadOnAMeteredNetworkOrWithoutAKnownSmallSize() = runBlocking {
        val server = Server()
        val pictures = started(server)
        assertNull("not on screen yet", pictures.picture(video("hermes-media:v"), inline = true, onScreen = false))
        assertNull("over 8 MB", pictures.picture(video("hermes-media:v", size = (8L shl 20) + 1), inline = true))
        assertNull("no size", pictures.picture(video("hermes-media:v", size = null), inline = true))
        assertNull("a size of nothing", pictures.picture(video("hermes-media:v", size = 0), inline = true))
        metered = true
        assertNull("metered", pictures.picture(video("hermes-media:v"), inline = true))
        assertEquals(0, server.asked.size)
    }

    @Serializable private data class Example(val ask: Boolean, val video: MessageAttachment)

    @Test fun thePhoneAndWindowsAskForTheSameVideoStills() {
        val examples = javaClass.getResourceAsStream("/video-stills.json")!!.bufferedReader().use { it.readText() }
        for ((ask, attachment) in WireJson.decodeFromString<List<Example>>(examples))
            assertEquals(attachment.id, ask, Picture(attachment.id!!, attachment).stillFromServer)
    }

    @Test fun theFirstTileWaitsForTheServersChoiceBeforeDownloading() = runBlocking {
        val server = Server(makesStills = true)
        val capability = MutableStateFlow<Boolean?>(null)
        val pictures = started(server, capability = capability)
        val tile = async { pictures.picture(video("google-media:opening"), inline = true) }
        withTimeout(5_000) { capability.subscriptionCount.first { it > 0 } }
        assertTrue(server.asked.isEmpty())
        capability.value = true
        assertArrayEquals(small, tile.await())
        assertEquals(listOf(true to false), server.reads.map { it.inline to it.save })
    }

    @Test fun aMissingServerStillKeepsThePhonesDownloadLimits() = runBlocking {
        val server = Server()
        val pictures = started(server, capability = MutableStateFlow(true))
        metered = true
        assertNull(pictures.picture(video("google-media:metered"), inline = true))
        metered = false
        assertNull(pictures.picture(video("google-media:large", size = (8L shl 20) + 1), inline = true))
        assertNull(pictures.picture(video("google-media:unknown", size = null), inline = true))
        assertTrue(server.reads.size == 3 && server.reads.all { it.inline && !it.save })
        assertArrayEquals(FRAME, pictures.picture(video("google-media:small", size = 8L shl 20), inline = true))
        assertEquals(listOf(false, true), server.reads.takeLast(2).map { it.save })
    }

    @Test fun aGoogleVideoSentWithoutAStillShowsTheOneTheServerMakes() = runBlocking {
        metered = true
        for (clip in listOf(video("google-media:v", size = 90L shl 20), video("gvoice-media:v", size = null))) {
            val server = Server(makesStills = true)
            assertNull("the server reads the whole video for it: not ahead", started(server).picture(clip, inline = true, onScreen = false))
            assertEquals(0, server.asked.size)
            assertArrayEquals("opened first", small, started(server).picture(clip, inline = false))
            assertArrayEquals(small, started(server).picture(clip, inline = true))
            assertArrayEquals(small, started(server).picture(clip, inline = true, onScreen = false))
            assertEquals(clip.key, listOf(true to false), server.reads.map { it.inline to it.save })
            cache.deleteRecursively()
        }
    }

    @Test fun aServerThatMakesNoStillsLeavesTheVideoToThePhone() = runBlocking {
        val server = Server()
        assertArrayEquals(FRAME, started(server).picture(video("google-media:v"), inline = true))
        assertEquals("no inline request to a server that makes none", listOf(true), server.reads.map { it.save })
        // Voice would answer with the video itself.
        val voice = Server(ByteArray(3 * OwnPixels.MEDIA_CHUNK) { 1 })
        assertNull(started(voice).picture(video("gvoice-media:v", size = null), inline = true))
        assertEquals(0, voice.asked.size)
    }

    @Test fun aDownloadBegunAgainAtOnceIsNotLostToTheOneGivenUp() = runBlocking {
        val clip = video("messenger-media:v")
        val closing = CompletableDeferred<Unit>()
        val begun = java.util.concurrent.atomic.AtomicInteger()
        val media = MediaRead { params ->
            if (begun.getAndIncrement() == 0) try { kotlinx.coroutines.awaitCancellation() } finally { kotlinx.coroutines.withContext(kotlinx.coroutines.NonCancellable) { closing.await() } }
            MediaChunk(java.util.Base64.getEncoder().encodeToString(whole), whole.size.toLong())
        }
        val pictures = started(media)
        val givenUp = async { pictures.file(clip) }
        withTimeout(5_000) { while (begun.get() == 0) yield() }
        givenUp.cancelAndJoin()
        val file = withTimeout(5_000) { pictures.file(clip) }
        closing.complete(Unit)
        assertArrayEquals(whole, file!!.readBytes())
    }

    @Test fun aNamedStillIsReadAheadAndOnAMeteredNetwork() = runBlocking {
        metered = true
        val server = Server()
        assertArrayEquals(small, started(server).picture(video("google-media:v", "google-preview:v", size = 90L shl 20), inline = true, onScreen = false))
        assertEquals(listOf(false), server.reads.map { it.save })
    }

    @Test fun aPlayedVideoSuppliesItsOwnStill() = runBlocking {
        val server = Server()
        val large = video("google-media:v", "google-preview:v", size = 90L shl 20)
        started(server).file(large)
        metered = true
        assertArrayEquals(FRAME, started(server).picture(large, inline = true))
        assertEquals("only the play itself", 1, server.reads.size)
    }

    @Test fun aSentVideoKeepsThePickedStill() = runBlocking {
        val server = Server()
        val pixels = OwnPixels(server)
        val sent = OutgoingFile("walk.mp4", "video/mp4", whole, thumbnail = small)
        val clip = video("google-media:v", size = 90L shl 20)
        pixels.hold("local:1", sent)
        pixels.matched(PendingSend("local:1", "google-direct:1", "", null, Instant.EPOCH, "op-1", file = sent),
            OutboxMatch("local:1", ChatMessage(id = "m1", chatId = "google-direct:1", isOutgoing = true, attachments = listOf(clip.attachment))))
        pixels.release("local:1", sent)
        assertArrayEquals(small, started(server, pixels).picture(clip, inline = true))
        assertArrayEquals("after the app ended too", small, started(server).picture(clip, inline = true))
        assertEquals(0, server.asked.size)
    }

    @Test fun aSentPhotoIsDrawnAndOpenedFromThePhone() = runBlocking {
        for (copy in oneSize + photo("messenger-media:e2ee") + photo("messenger-media:d", "messenger-media:d-small")) {
            val server = Server()
            val pixels = OwnPixels(server)
            val sent = OutgoingFile("garden.jpg", "image/jpeg", ByteArray(500) { 7 })
            pixels.hold("local:1", sent)
            pixels.matched(PendingSend("local:1", "messenger:1", "", null, Instant.EPOCH, "op-1", file = sent),
                OutboxMatch("local:1", ChatMessage(id = "m1", chatId = "messenger:1", isOutgoing = true, attachments = listOf(copy.attachment))))
            pixels.release("local:1", sent)
            val pictures = started(server, pixels)
            assertArrayEquals(sent.bytes, pictures.picture(copy, inline = true))
            assertArrayEquals(sent.bytes, pictures.picture(copy, inline = false))
            assertEquals(copy.key, 0, server.asked.size)
        }
    }

    /** [bytes] sent as [local] and back from Google as message [local], its photo [key] a preview while the upload settles: the photo as its row draws it. */
    private fun OwnPixels.sent(local: String, key: String, bytes: ByteArray): Picture {
        val file = OutgoingFile("garden.jpg", "image/jpeg", bytes)
        val copy = ChatMessage(id = local, chatId = "gmessages:1", isOutgoing = true, attachments = listOf(photo(key, "google-preview:$key", "preview").attachment))
        val send = PendingSend(local, "gmessages:1", "", null, Instant.EPOCH, "op-$local", file = file)
        hold(local, file)
        matched(send, OutboxMatch(local, copy))
        forget(send)
        return Picture(key, dressed(copy).attachments.single())
    }

    @Test fun aSentPhotoOfAnySizeIsThePhonesOwnWhileItsUploadSettles() = runBlocking {
        for (size in listOf(500, (OwnPixels.PICTURE_CACHE_BYTES / 6).toInt() + 1, PictureFiles.MAX_PICTURE.toInt() + 1)) {
            val bytes = ByteArray(size) { 7 }
            for (read in listOf<suspend (MessagePictures, Picture) -> ByteArray?>(
                { pictures, photo -> pictures.picture(photo, inline = true) }, { pictures, photo -> pictures.picture(photo, inline = false) },
                { pictures, photo -> pictures.file(photo)?.readBytes() })) {
                val server = Server()
                val pixels = OwnPixels(server)
                val sent = pixels.sent("local:1", "google-media:a", bytes)
                assertEquals(null, sent.attachment.availability)
                assertArrayEquals(bytes, read(started(server, pixels), sent))
                assertEquals("$size", 0, server.asked.size)
                cache.deleteRecursively()
            }
        }
    }

    @Test fun aSentPhotoThePhoneNoLongerHoldsIsAPreviewAgain() = runBlocking {
        val server = Server()
        val pixels = OwnPixels(server)
        val large = ByteArray((OwnPixels.PICTURE_CACHE_BYTES / 6).toInt() + 1) { 7 }
        pixels.sent("local:0", "google-media:a", large)
        for (i in 1..OwnPixels.RECENT_SENDS) pixels.sent("local:$i", "google-media:$i", ByteArray(500) { 7 })
        val attachment = photo("google-media:a", "google-preview:a", "preview").attachment
        val shown = Picture("google-media:a", pixels.dressed(ChatMessage(id = "local:0", chatId = "gmessages:1", isOutgoing = true, attachments = listOf(attachment))).attachments.single())
        assertEquals("preview", shown.attachment.availability)
        val pictures = started(server, pixels)
        assertArrayEquals(small, pictures.picture(shown, inline = true))
        // The whole photo, once Google has it under the same name, is read rather than taken from the preview.
        assertArrayEquals(whole, pictures.picture(photo("google-media:a", "google-preview:a"), inline = false))
    }

    @Test fun aVideoWhoseOnlyFileIsItsStillShowsIt() = runBlocking {
        metered = true
        for (id in listOf("messenger-media:v", "instagram-media:v")) {
            val video = video(id, size = null).let { it.copy(attachment = it.attachment.copy(stillOnly = true)) }
            val server = Server(file = small)
            val pictures = started(server)
            assertArrayEquals(small, pictures.picture(video, inline = true, onScreen = false))
            for (inline in listOf(true, false)) assertArrayEquals(small, pictures.picture(video, inline))
            assertArrayEquals(small, pictures.file(video)!!.readBytes())
            assertArrayEquals("after the app ended", small, started(server).picture(video, inline = true))
            assertEquals("$id: ahead, tile, viewer and Save are one read", 1, server.reads.size)
            // Its clip, once the service has it, comes under the same id: it is read, not the still kept as the file.
            val clip = Server()
            assertArrayEquals(whole, started(clip).file(video(id))!!.readBytes())
            cache.deleteRecursively()
        }
    }

    @Test fun aStillThatCannotBeReadIsNotTriedAgainAsAVideo() = runBlocking {
        var asked = 0
        val video = video("instagram-media:v").let { it.copy(attachment = it.attachment.copy(stillOnly = true)) }
        val pictures = started(MediaRead { asked++; throw java.io.IOException("lost") })
        // A frame made from its file would wait for itself: the file is the still.
        assertEquals(null, withTimeout(5_000) { pictures.picture(video, inline = true) })
        assertEquals(1, asked)
    }

    @Test fun aVideoFromAServerThatDoesNotSayStillOpens() = runBlocking {
        val server = Server()
        val pictures = started(server)
        val video = video("messenger-media:old", size = null)
        assertEquals(null, pictures.picture(video, inline = true))
        assertEquals(0, server.asked.size)
        assertArrayEquals(whole, pictures.file(video)!!.readBytes())
    }

    @Test fun aReadyStillDoesNotWaitForAnotherVideosDownload() = runBlocking {
        val server = Server().apply { held["hermes-media:slow"] = CompletableDeferred() }
        val pictures = started(server)
        val slow = async { pictures.picture(video("hermes-media:slow"), inline = true) }
        withTimeout(5_000) { while (server.asked.isEmpty()) yield() }
        assertArrayEquals(small, withTimeout(5_000) { pictures.picture(video("google-media:v", "google-preview:v"), inline = true) })
        // A second download does: one whole video at a time.
        val next = async { pictures.picture(video("hermes-media:next"), inline = true) }
        kotlinx.coroutines.delay(100)
        assertEquals(0, server.reads.count { it.attachment.id == "hermes-media:next" })
        server.held.getValue("hermes-media:slow").complete(Unit)
        assertArrayEquals(FRAME, slow.await())
        assertArrayEquals(FRAME, next.await())
    }

    @Test fun aLineSaysWhereAStillCameFromAndNeverWhose() = runBlocking {
        val pictures = started(Server())
        pictures.picture(video("google-media:v", "google-preview:v"), inline = true)
        pictures.picture(video("google-media:v", "google-preview:v"), inline = true)
        pictures.picture(video("hermes-media:w"), inline = true)
        pictures.picture(video("hermes-media:x", size = null), inline = true)
        pictures.picture(video("hermes-media:x", size = null), inline = true, onScreen = false)
        assertEquals(listOf(
            "video thumbnail from=thumbnail bytes=300 video_bytes=0 waited_ms=#",
            "video thumbnail from=kept bytes=300 video_bytes=0 waited_ms=#",
            "video thumbnail from=video bytes=${FRAME.size} video_bytes=3000 waited_ms=#",
            "video thumbnail from=none bytes=0 video_bytes=0 waited_ms=#",
        ), log.map { it.replace(Regex("waited_ms=\\d+$"), "waited_ms=#") })
    }

    private companion object {
        val FRAME = ByteArray(20) { 9 }
    }
}
