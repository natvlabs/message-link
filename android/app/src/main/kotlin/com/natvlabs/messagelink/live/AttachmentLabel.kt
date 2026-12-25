package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.MessageAttachment

/**
 * One attachment in a word or two, wherever its message is told in a line: a row, a quote, a reply being written, a car's screen. The PC's AttachmentLabel,
 * held to the same table of cases (tests/MessageLink.ContractTests/Fixtures/row-summary-cases.json, RowSummaryTest).
 */
internal object AttachmentLabel {
    /** What a file deleted from the server's store is called: the line under its name on its card, and a preview of its message. */
    const val DELETED = "File deleted"
    const val VOICE_MESSAGE = "Voice message"

    fun of(media: MessageAttachment): String = when {
        media.isDeleted -> DELETED
        media.isGif -> "GIF"
        media.isSticker -> "Sticker"
        media.isVoiceNote -> VOICE_MESSAGE
        media.type == "img" || media.mimeType?.startsWith("image/", ignoreCase = true) == true -> "Photo"
        media.type == "video" -> "Video"
        media.type == "audio" -> recording(media.name)
        else -> "File"
    }

    /**
     * What a recording is called by its [name] (the PC's RecordingLabel.Preview). Messenger and Instagram hand a voice message over as plain audio named
     * "Voice message", so a name that reads as words is said as it is; a file's name or a service's identifier (Google Messages' GUIDs) is "Audio".
     */
    private fun recording(name: String?): String {
        val words = name?.trim().orEmpty()
        return if (words.length in 1..NAME_MOST && !fileEnding.containsMatchIn(words) && '/' !in words && '\\' !in words && !identifier(words)) words
        else "Audio"
    }

    private const val NAME_MOST = 40
    private val fileEnding = Regex("\\.[A-Za-z0-9]{1,5}$")

    /** Hexadecimal and separators, long enough that nobody typed it (RecordingLabel.IsIdentifier). */
    private fun identifier(value: String): Boolean {
        if (value.length < 16) return false
        var digits = 0
        for (character in value) {
            if (character == '-' || character == '_') continue
            if (character !in '0'..'9' && character.lowercaseChar() !in 'a'..'f') return false
            digits++
        }
        return digits >= 16
    }
}
