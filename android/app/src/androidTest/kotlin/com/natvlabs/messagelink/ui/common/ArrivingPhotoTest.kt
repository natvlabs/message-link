package com.natvlabs.messagelink.ui.common

import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.size
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.lifecycle.ViewModelProvider
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.ui.conversation.MediaViewer
import kotlinx.coroutines.CompletableDeferred
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import java.io.ByteArrayOutputStream
import java.io.File
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList

/**
 * Device checks: a photo arriving in stages (nothing yet, a tiny preview, a sharp one, the whole photo), in a conversation's tile and in the viewer. Made-up
 * pictures, no server, pairing or conversation. Run on the named emulator only.
 */
@RunWith(AndroidJUnit4::class)
class ArrivingPhotoTest {
    private val instrumentation = InstrumentationRegistry.getInstrumentation()
    private val density = instrumentation.targetContext.resources.displayMetrics.density
    private val run = UUID.randomUUID().toString()

    /** What the server answers, by the picture's id; a read of one not answered yet waits for it. */
    private val answers = ConcurrentHashMap<String, CompletableDeferred<ByteArray?>>()
    private val reads = CopyOnWriteArrayList<Picture>()
    private val load: suspend (Picture, Boolean) -> ByteArray? = { picture, _ -> reads += picture; answer(picture.key).await() }
    private fun answer(key: String) = answers.getOrPut(key) { CompletableDeferred() }

    @Before fun emulatorOnly() {
        check(android.os.Build.FINGERPRINT.contains("generic") || android.os.Build.MODEL.contains("sdk")) { "Emulator only" }
        check(!File(instrumentation.targetContext.noBackupFilesDir, "server.json").exists()) { "Use an unjoined installation" }
    }

    private fun photo(id: String, availability: String?) =
        Picture("$run-$id", MessageAttachment(type = "img", mimeType = "image/png", id = "$run-$id", availability = availability))

    /** A picture [left] on its left half and [right] on its right, so the edge down its middle says whether it is blurred. */
    private fun halves(width: Int, height: Int, left: Int, right: Int): ByteArray {
        val bitmap = Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        Canvas(bitmap).apply {
            drawColor(right)
            drawRect(0f, 0f, width / 2f, height.toFloat(), Paint().apply { color = left })
        }
        return ByteArrayOutputStream().also { bitmap.compress(Bitmap.CompressFormat.PNG, 100, it); bitmap.recycle() }.toByteArray()
    }

    private fun plain(width: Int, height: Int, color: Int) = halves(width, height, color, color)

    /** The screen's pixel [dp] right of its middle, [down] of the way down it. */
    private fun pixel(dp: Float = 0f, down: Float = 0.5f): Int {
        val image = instrumentation.uiAutomation.takeScreenshot()!!
        return image.getPixel((image.width / 2 + dp * density).toInt(), (image.height * down).toInt()).also { image.recycle() }
    }

    private fun near(a: Int, b: Int) = maxOf(kotlin.math.abs(Color.red(a) - Color.red(b)), kotlin.math.abs(Color.green(a) - Color.green(b)),
        kotlin.math.abs(Color.blue(a) - Color.blue(b))) < 24

    private fun eventually(check: () -> Boolean): Boolean {
        val end = android.os.SystemClock.uptimeMillis() + 10_000
        while (android.os.SystemClock.uptimeMillis() < end) { if (check()) return true; Thread.sleep(50) }
        return false
    }

    /** Looks at the screen for a while: every frame seen is [allowed]. */
    private fun holds(ms: Long, what: String, allowed: (Int) -> Boolean) {
        val end = android.os.SystemClock.uptimeMillis() + ms
        while (android.os.SystemClock.uptimeMillis() < end) pixel().let { assertTrue("$what: drew #${Integer.toHexString(it)}", allowed(it)) }
    }

    /** An empty tile is magenta here, which no picture is. */
    private val colours = lightColorScheme(surfaceContainerHighest = androidx.compose.ui.graphics.Color.Magenta)

    private fun tile(picture: androidx.compose.runtime.State<Picture>, check: () -> Unit) {
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity ->
                activity.setContent {
                    MaterialTheme(colours) {
                        CompositionLocalProvider(LocalPictures provides load) {
                            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { RemotePicture(picture.value, Modifier.size(240.dp, 180.dp)) }
                        }
                    }
                }
            }
            check()
        }
    }

    private fun set(picture: androidx.compose.runtime.MutableState<Picture>, next: Picture) = instrumentation.runOnMainSync { picture.value = next }

    private fun blurredAtTheEdge(id: String, width: Int, height: Int): Boolean {
        val picture = photo(id, "preview")
        answer(picture.key).complete(halves(width, height, Color.BLACK, Color.WHITE))
        var dark = 0
        tile(mutableStateOf(picture)) {
            assertTrue("$id is drawn", eventually { near(pixel(-60f), Color.BLACK) && near(pixel(60f), Color.WHITE) })
            dark = Color.red(pixel(-5f))
        }
        return dark > 40
    }

    @Test fun onlyAPreviewOf160PixelsOrLessIsBlurred() {
        assertTrue("a 160 px preview is blurred", blurredAtTheEdge("at", 160, 120))
        assertTrue("a 161 px preview is sharp", !blurredAtTheEdge("over", 161, 120))
    }

    @Test fun aPhotoStillDownloadingIsNotReadAndItsPreviewIsDrawnUnderTheSameId() {
        val picture = mutableStateOf(photo("same", "downloading"))
        answer(picture.value.key).complete(plain(80, 60, Color.RED))
        tile(picture) {
            assertTrue("empty", eventually { near(pixel(), Color.MAGENTA) })
            holds(700, "still downloading") { near(it, Color.MAGENTA) }
            assertEquals("no read while the phone downloads it", 0, reads.size)
            set(picture, photo("same", "preview"))
            assertTrue("the preview is drawn", eventually { near(pixel(), Color.RED) })
            assertEquals(1, reads.size)
        }
    }

    @Test fun eachStageStaysUntilTheNextIsDrawn() {
        val picture = mutableStateOf(photo("tiny", "preview"))
        answer(picture.value.key).complete(plain(80, 60, Color.RED))
        tile(picture) {
            assertTrue(eventually { near(pixel(), Color.RED) })
            val sharp = photo("sharp", "preview")
            set(picture, sharp)
            assertTrue(eventually { reads.any { it.key == sharp.key } })
            holds(400, "while the sharp preview is read") { near(it, Color.RED) }
            answer(sharp.key).complete(plain(640, 480, Color.BLUE))
            // From red to blue there is no green; an empty tile's magenta comes as red and blue both at full.
            assertTrue("the sharp preview is drawn", eventually {
                val now = pixel()
                assertTrue("between the previews", Color.red(now) + Color.blue(now) < 400)
                near(now, Color.BLUE)
            })
            val whole = photo("whole", null)
            set(picture, whole)
            assertTrue(eventually { reads.any { it.key == whole.key } })
            holds(400, "while the whole photo is read") { near(it, Color.BLUE) }
            answer(whole.key).complete(plain(1600, 1200, Color.RED))
            assertTrue(eventually { near(pixel(), Color.RED) })
        }
    }

    @Test fun aPhotoSentFromHereKeepsItsPictureAndStaysSharpWhenItIsConfirmed() {
        val picture = mutableStateOf(photo("pending", null))
        answer(picture.value.key).complete(halves(120, 90, Color.BLACK, Color.WHITE))
        tile(picture) {
            assertTrue(eventually { near(pixel(-60f), Color.BLACK) && near(pixel(60f), Color.WHITE) })
            val confirmed = photo("confirmed", null)
            set(picture, confirmed)
            assertTrue(eventually { reads.any { it.key == confirmed.key } })
            assertTrue("its own picture stays, sharp", near(pixel(-5f), Color.BLACK) && near(pixel(5f), Color.WHITE))
            answer(confirmed.key).complete(halves(120, 90, Color.BLACK, Color.WHITE))
            Thread.sleep(400)
            assertTrue("and after", near(pixel(-5f), Color.BLACK) && near(pixel(5f), Color.WHITE))
        }
    }

    @Test fun theViewerKeepsThePhotoWhileItBecomesWhole() {
        fun chatOf(picture: Picture) = Chat("google-direct:sample", "Sample", emptyList(), emptyList(), messages = listOf(
            Message("photo", false, null, Service.GoogleMessages, null, Body.Photo(0, picture = picture), java.time.Instant.EPOCH)))
        val waiting = photo("viewed", "downloading")
        val chat = mutableStateOf(chatOf(waiting))
        val preview = photo("viewed", "preview")
        answer(preview.key).complete(plain(80, 60, Color.RED))
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity ->
                val store = ViewModelProvider(activity)[InboxStore::class.java]
                activity.setContent {
                    MaterialTheme(colours) { CompositionLocalProvider(LocalPictures provides load) { MediaViewer(store, chat.value, "photo", onClose = {}) } }
                }
            }
            // All of this within the 3 s before the viewer's bar goes, and the backdrop with it.
            Thread.sleep(400)
            assertEquals("no read while the phone downloads it", 0, reads.size)
            instrumentation.runOnMainSync { chat.value = chatOf(preview) }
            assertTrue("the preview under the same id is drawn", eventually { near(pixel(), Color.RED) })
            // Between the bar and the photo: the backdrop, the photo darkened.
            val behind = 0.25f
            assertTrue("and behind it", eventually { pixel(down = behind).let { Color.red(it) > 60 && Color.blue(it) < 24 } })
            val whole = photo("viewed-whole", null)
            instrumentation.runOnMainSync { chat.value = chatOf(whole) }
            assertTrue(eventually { reads.any { it.key == whole.key } })
            repeat(4) {
                assertTrue("the photo stays while the whole one is read", near(pixel(), Color.RED))
                assertTrue("and so does the backdrop", pixel(down = behind).let { Color.red(it) > 60 && Color.blue(it) < 24 })
            }
            answer(whole.key).complete(plain(1600, 1200, Color.BLUE))
            assertTrue("the whole photo takes its place", eventually { near(pixel(), Color.BLUE) })
        }
    }
}
