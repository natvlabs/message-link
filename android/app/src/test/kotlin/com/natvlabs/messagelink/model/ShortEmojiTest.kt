package com.natvlabs.messagelink.model

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

/** Which messages are drawn large with no bubble, held to the PC's table of cases (Fixtures/short-emoji-cases.json, which ComposerPolishChecks holds EmojiText to). */
class ShortEmojiTest {
    @Test fun theTableOfCasesIsDrawnAsThePcDrawsIt() {
        val table = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/short-emoji-cases.json").readText()).jsonObject
        fun texts(kind: String) = table.getValue(kind).jsonArray.map { it.jsonPrimitive.content }
        assertTrue("the table is there", texts("large").size >= 9 && texts("ordinary").size >= 16)
        assertEquals("drawn large", texts("large"), texts("large").filter { Body.Text(it).shortEmoji })
        assertEquals("ordinary words", emptyList<String>(), texts("ordinary").filter { Body.Text(it).shortEmoji })
    }
}
