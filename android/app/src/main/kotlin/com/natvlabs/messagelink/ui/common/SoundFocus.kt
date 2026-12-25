package com.natvlabs.messagelink.ui.common

import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFocusRequest
import android.media.AudioManager

/**
 * One sound's turn at the phone's speaker, from just before it starts until [leave]: another app's sound stops meanwhile and goes on after, which neither
 * MediaPlayer nor MediaRecorder asks Android for. When another app takes the turn (a call, music started elsewhere) it is over: it is given back and
 * [onLost] is told once, to stop. Nothing starts again by itself. For a short sound over it, a notification or directions, [onQuiet] is told true, and
 * false when that has passed. Android refusing the turn changes nothing: the sound plays as it would have. On the main thread.
 */
internal class SoundFocus(ask: (heard: (Int) -> Unit) -> () -> Unit, private val onQuiet: (Boolean) -> Unit = {}, private val onLost: () -> Unit) {
    private var over = false
    private var quiet = false
    private val giveBack = ask(::heard)

    private fun heard(change: Int) {
        // Android's word can already be on its way when the turn is given back: it is about nothing of ours any more.
        if (over) return
        when (change) {
            AudioManager.AUDIOFOCUS_LOSS, AudioManager.AUDIOFOCUS_LOSS_TRANSIENT -> { leave(); onLost() }
            AudioManager.AUDIOFOCUS_LOSS_TRANSIENT_CAN_DUCK -> quieten(true)
            AudioManager.AUDIOFOCUS_GAIN -> quieten(false)
        }
    }

    private fun quieten(on: Boolean) { if (quiet != on) { quiet = on; onQuiet(on) } }

    fun leave() {
        if (over) return
        over = true
        quieten(false)
        giveBack()
    }

    companion object {
        /** How loud a recording plays on under a notification's sound. */
        const val QUIET = 0.2f

        /** A recording or a clip: whatever else is playing pauses until it ends. */
        fun toPlay(context: Context, attributes: AudioAttributes) = asking(context, attributes, AudioManager.AUDIOFOCUS_GAIN_TRANSIENT)

        /** The microphone: nothing else makes a sound, notifications included, so none of it is recorded. */
        fun toRecord(context: Context) = asking(context, attributes(AudioAttributes.CONTENT_TYPE_SPEECH), AudioManager.AUDIOFOCUS_GAIN_TRANSIENT_EXCLUSIVE)

        /** What the app's players say they play. */
        fun attributes(content: Int): AudioAttributes = AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(content).build()

        private fun asking(context: Context, attributes: AudioAttributes, gain: Int): (heard: (Int) -> Unit) -> () -> Unit = { heard ->
            val audio = context.applicationContext.getSystemService(AudioManager::class.java)
            val request = AudioFocusRequest.Builder(gain).setAudioAttributes(attributes).setOnAudioFocusChangeListener { heard(it) }.build()
            audio.requestAudioFocus(request)
            val back = { audio.abandonAudioFocusRequest(request); Unit }
            back
        }
    }
}
