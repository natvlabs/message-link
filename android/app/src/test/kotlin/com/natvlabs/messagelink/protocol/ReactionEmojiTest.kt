package com.natvlabs.messagelink.protocol

import java.io.File
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** The same rule as the PC's ReactionKey.IsEmoji (MessageActionChecks): any one emoji, never words, which would reach the other person as a text. */
class ReactionEmojiTest {
    private fun cases(name: String) = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/reaction-emoji-cases.json").readText())
        .jsonObject.getValue(name).jsonArray.map { it.jsonPrimitive.content }

    @Test fun oneEmojiIsAReaction() {
        for (emoji in cases("emoji")) assertTrue(emoji, isReactionEmoji(emoji))
    }

    @Test fun wordsAreNot() {
        for (text in cases("words") + "❤".repeat(33)) assertFalse(text, isReactionEmoji(text))
    }

    @Test fun anyEmojiOnlyWhereOffered() {
        val any = MessageActionOptions(addReactions = listOf("👍"), removeReactions = listOf("😂"), anyReaction = true)
        assertTrue(any.canAdd("👍") && any.canAdd("🖕"))
        assertFalse(any.canAdd("😂") || any.canAdd("hello"))
        assertFalse(MessageActionOptions(addReactions = listOf("👍")).canAdd("🖕"))
    }
}
