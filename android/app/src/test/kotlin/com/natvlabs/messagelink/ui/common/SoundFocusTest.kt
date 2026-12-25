package com.natvlabs.messagelink.ui.common

import android.media.AudioManager
import org.junit.Assert.assertEquals
import org.junit.Test

/** One sound's turn at the phone's speaker, with Android's answers given by hand. */
class SoundFocusTest {
    private val said = ArrayList<String>()
    private var android: (Int) -> Unit = {}
    private fun taken() = SoundFocus(ask = { heard -> said += "asked"; android = heard; { said += "given back" } },
        onQuiet = { said += if (it) "quiet" else "loud" }) { said += "lost" }

    @Test fun anotherAppsSoundEndsItOnceAndNothingStartsItAgain() {
        for (loss in listOf(AudioManager.AUDIOFOCUS_LOSS, AudioManager.AUDIOFOCUS_LOSS_TRANSIENT)) {
            said.clear()
            val focus = taken()
            android(loss)
            assertEquals(listOf("asked", "given back", "lost"), said)
            android(AudioManager.AUDIOFOCUS_GAIN)
            android(loss)
            focus.leave()
            assertEquals(listOf("asked", "given back", "lost"), said)
        }
    }

    @Test fun aShortSoundQuietensItAndThenItIsAsLoudAsBefore() {
        val focus = taken()
        android(AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK)
        android(AudioManager.AUDIOFOCUS_GAIN)
        assertEquals(listOf("asked", "quiet", "loud"), said)
        // Ended while quiet: the player it belongs to is loud again when next started.
        android(AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK)
        focus.leave()
        assertEquals(listOf("asked", "quiet", "loud", "quiet", "loud", "given back"), said)
    }

    @Test fun onceEndedItIsGivenBackOnceAndHearsNothing() {
        val focus = taken()
        focus.leave()
        focus.leave()
        android(AudioManager.AUDIOFOCUS_LOSS)
        android(AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK)
        assertEquals(listOf("asked", "given back"), said)
    }
}
