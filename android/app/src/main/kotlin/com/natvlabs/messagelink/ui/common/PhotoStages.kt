package com.natvlabs.messagelink.ui.common

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.blur
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Picture

/**
 * Whether a picture of [width] x [height] of its own pixels is drawn blurred: a preview a few dozen pixels across, while the whole photo is on its way.
 * Stretched sharp over its tile it is a mess of squares. The sharper preview that follows it, and a small picture somebody sent, are drawn as they are. The
 * PC keeps the same rule (PictureSizing.Softens), held to the same cases (tests/MessageLink.ContractTests/Fixtures/photo-preview-cases.json).
 */
internal fun softened(availability: String?, width: Int, height: Int) =
    (availability == "preview" || availability == "downloading") && maxOf(width, height) <= TINY_PREVIEW_SIDE

private const val TINY_PREVIEW_SIDE = 160

/**
 * The person's phone is still fetching it. A photo's previews come only once it has, so a read before then fails and has the server look its message up again
 * for nothing. A clip that names its still can have that read before the clip is there.
 */
internal val Picture.nothingToRead: Boolean
    get() = attachment.availability == "downloading" && (!isVideo || attachment.sourceUrl == null)

/** One picture a photo is drawn as while it arrives; [under], the preview it fades in over, until it has ([appear]). */
internal class PhotoStage(val copy: DecodedPictures.Decoded, val key: String, val preview: Boolean, val soft: Boolean, under: PhotoStage?) {
    var under by mutableStateOf(under)
        private set
    private val fade = Animatable(0f)
    /** How strongly it is drawn: not at all in the first frame of a fade, so it never flashes before one, and fully with nothing under it. */
    val strength get() = if (under == null) 1f else fade.value

    suspend fun appear() {
        if (under == null) return
        try { fade.animateTo(1f, tween(STAGE_FADE_MS)) } finally { under = null }
    }
}

/**
 * What a tile or a page of the viewer draws of one photo as it arrives: Google hands over a tiny preview, then a sharp one, then the whole photo, each
 * usually under an id of its own. The last picture drawn stays until the next one can be, and a preview gives way to what follows it in a fade. A photo sent
 * from here is no preview, so it is swapped for the service's copy without one.
 */
internal class PhotoStages {
    /** What is drawn now; null until a first picture. */
    var now: PhotoStage? = null
        private set

    /** What to draw of [picture], given its [copy] when one is decoded: told in each composition. */
    fun of(picture: Picture, copy: DecodedPictures.Decoded?): PhotoStage? {
        val last = now
        if (copy == null || copy === last?.copy) return last
        val availability = picture.attachment.availability
        return PhotoStage(copy, picture.key, preview = availability != null, soft = softened(availability, copy.from.width, copy.from.height),
            under = last?.takeIf { it.preview && it.key != picture.key }).also { now = it }
    }
}

/** [stage] filling its space, cropped to it, over the preview it takes the place of. */
@Composable
internal fun StagedPhoto(stage: PhotoStage) {
    LaunchedEffect(stage) { stage.appear() }
    stage.under?.let { Layer(it) }
    Layer(stage, Modifier.graphicsLayer { alpha = stage.strength })
}

@Composable
private fun Layer(stage: PhotoStage, modifier: Modifier = Modifier) = Image(stage.copy.image, contentDescription = null, contentScale = ContentScale.Crop,
    modifier = Modifier.fillMaxSize().then(if (stage.soft) Modifier.blur(PREVIEW_BLUR) else Modifier).then(modifier))

private val PREVIEW_BLUR = 12.dp
private const val STAGE_FADE_MS = 220
