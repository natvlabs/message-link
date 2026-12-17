package com.natvlabs.messagelink.ui.common

import androidx.compose.runtime.AbstractApplier
import androidx.compose.runtime.BroadcastFrameClock
import androidx.compose.runtime.Composition
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.Recomposer
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.snapshots.Snapshot
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.ImageBitmapConfig
import androidx.compose.ui.graphics.colorspace.ColorSpace
import androidx.compose.ui.graphics.colorspace.ColorSpaces
import androidx.compose.ui.unit.IntSize
import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.protocol.MessageAttachment
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger

/** A photo arriving in stages: what is drawn of it, when it is blurred, and when it is read. What the screen shows of it is ArrivingPhotoTest's, on the emulator. */
class PhotoStagesTest {
    private class Pixels(override val width: Int, override val height: Int) : ImageBitmap {
        override val colorSpace: ColorSpace = ColorSpaces.Srgb
        override val config = ImageBitmapConfig.Argb8888
        override val hasAlpha = false
        override fun prepareToDraw() {}
        override fun readPixels(buffer: IntArray, startX: Int, startY: Int, width: Int, height: Int, bufferOffset: Int, stride: Int) {}
    }

    /** A picture of [width] x [height] decoded for a tile, at [scale] of its own size. */
    private fun copy(width: Int, height: Int, scale: Float = 1f) =
        DecodedPictures.Decoded(Pixels((width * scale).toInt(), (height * scale).toInt()), whole = scale == 1f, from = IntSize(width, height))

    private fun photo(id: String, availability: String?, type: String = "img", source: String? = null) =
        Picture(id, MessageAttachment(type = type, id = id, availability = availability, sourceUrl = source))

    @Test
    fun theTableOfCasesSaysWhichPreviewsAreBlurred() {
        // Gradle runs unit tests from the app module's folder.
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/photo-preview-cases.json")
        val cases = Json.parseToJsonElement(file.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 10)
        for (case in cases) {
            val stage = PhotoStages().of(photo("p", case.getValue("availability").jsonPrimitive.contentOrNull),
                copy(case.getValue("width").jsonPrimitive.int, case.getValue("height").jsonPrimitive.int))!!
            assertEquals(case.getValue("name").jsonPrimitive.content, case.getValue("soft").jsonPrimitive.boolean, stage.soft)
        }
    }

    @Test
    fun aSharpPreviewDecodedSmallForAGridsTileIsStillSharp() {
        assertFalse(PhotoStages().of(photo("p", "preview"), copy(480, 640, scale = 0.2f))!!.soft)
    }

    @Test
    fun eachStageStaysUntilTheNextIsReadyAndThenLiesUnderIt() {
        val stages = PhotoStages()
        assertNull("nothing yet", stages.of(photo("a", "downloading"), null))
        val tiny = stages.of(photo("a", "preview"), copy(60, 80))!!
        assertNull("nothing to fade over", tiny.under)
        assertEquals(1f, tiny.strength)

        assertSame("kept, blurred, while the sharp preview is read", tiny, stages.of(photo("b", "preview"), null))
        assertTrue(tiny.soft)
        val sharp = stages.of(photo("b", "preview"), copy(480, 640))!!
        assertSame(tiny, sharp.under)
        assertEquals("its first frame is still the one before", 0f, sharp.strength)
        assertFalse(sharp.soft)

        assertSame("kept while the whole photo is read", sharp, stages.of(photo("c", null), null))
        val whole = stages.of(photo("c", null), copy(3000, 4000, scale = 0.25f))!!
        assertSame(sharp, whole.under)
        assertFalse(whole.soft)
    }

    @Test
    fun aPhotoSentFromHereIsSwappedForItsConfirmedCopyWithoutAFade() {
        val stages = PhotoStages()
        val own = stages.of(photo("pending", null), copy(120, 90))!!
        assertSame("its own picture stays", own, stages.of(photo("confirmed", null), null))
        val confirmed = stages.of(photo("confirmed", null), copy(120, 90))!!
        assertNull(confirmed.under)
        assertFalse(confirmed.soft)
    }

    @Test
    fun aSharperDecodeOfTheSamePreviewDoesNotFade() {
        val stages = PhotoStages()
        stages.of(photo("a", "preview"), copy(480, 640, scale = 0.5f))
        assertNull(stages.of(photo("a", "preview"), copy(480, 640))!!.under)
    }

    @Test
    fun nothingIsReadWhileThePhoneDownloadsIt() = runBlocking {
        val reads = CopyOnWriteArrayList<String>()
        suspend fun ask(picture: Picture) = DecodedPictures.prepare(picture, inline = true, { p, _ -> reads += p.key; null }, want = IntSize(675, 506))
        ask(photo("photo", "downloading"))
        // Even one that says where its thumbnail will come from.
        ask(photo("thumbnail", "downloading", source = "google-preview:1"))
        ask(photo("clip", "downloading", type = "video"))
        assertEquals(emptyList<String>(), reads)
        // A clip's still can come before the clip itself; and every other state is asked about.
        ask(photo("still", "downloading", type = "video", source = "google-preview:1"))
        listOf("preview", "manual", "failed", null).forEach { ask(photo("p-$it", it)) }
        assertEquals(listOf("still", "p-preview", "p-manual", "p-failed", "p-null"), reads)
    }

    @Test
    fun aTileReadsAPreviewThatComesUnderTheIdItWasDownloadingUnder() {
        val picture = mutableStateOf(photo("same", "downloading"))
        val reads = CopyOnWriteArrayList<String?>()
        val missed = AtomicInteger()
        composing({
            CompositionLocalProvider(LocalPictures provides { p: Picture, _: Boolean -> reads += p.attachment.availability; null }) {
                tileStage(picture.value, inline = true, box = mutableStateOf(IntSize(675, 506)), missed = { missed.incrementAndGet() })
            }
        }) { eventually ->
            delay(200)
            assertEquals("nothing to read yet", emptyList<String?>(), reads)
            assertEquals("so nothing has failed", 0, missed.get())
            picture.value = photo("same", "preview")
            assertTrue("read once its preview is there", eventually { reads.size == 1 && missed.get() == 1 })
            picture.value = photo("same", null)
            assertTrue("and again when it is whole", eventually { reads.size == 2 })
            assertEquals(listOf("preview", null), reads)
        }
    }

    /** Composes [content], which draws nothing, as a screen would, while [check] runs. */
    private fun composing(content: @androidx.compose.runtime.Composable () -> Unit, check: suspend (eventually: suspend (() -> Boolean) -> Boolean) -> Unit) = runBlocking {
        val frames = BroadcastFrameClock()
        val recomposer = Recomposer(coroutineContext + frames)
        val running = launch(frames) { recomposer.runRecomposeAndApplyChanges() }
        val composition = Composition(object : AbstractApplier<Unit>(Unit) {
            override fun insertTopDown(index: Int, instance: Unit) {}
            override fun insertBottomUp(index: Int, instance: Unit) {}
            override fun remove(index: Int, count: Int) {}
            override fun move(from: Int, to: Int, count: Int) {}
            override fun onClear() {}
        }, recomposer)
        val ticking = launch { while (true) { Snapshot.sendApplyNotifications(); frames.sendFrame(System.nanoTime()); delay(5) } }
        try {
            composition.setContent(content)
            check { condition -> withTimeoutOrNull(5_000) { while (!condition()) delay(5); true } ?: false }
        } finally {
            composition.dispose(); ticking.cancel(); recomposer.cancel(); running.cancel()
        }
    }
}
