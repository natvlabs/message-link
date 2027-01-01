package com.natvlabs.messagelink.ui.conversation

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** The line beside the dots, held to the cases the PC's is (HermesRevealChecks). */
class SayingRevealTest {
    private fun SayingReveal.frames(count: Int) = repeat(count) { advance(15) }

    @Test fun wordsFlowInWhole() {
        val line = SayingReveal("")
        line.take("Let me check the logs.")
        assertEquals("the first word at once", "Let", line.visible)
        line.frames(5)
        assertEquals("half way at 75 ms, in whole words", "Let me check", line.visible)
        line.frames(6)
        assertEquals("all of it by 165 ms", "Let me check the logs.", line.visible)
        assertFalse(line.moving)
    }

    @Test fun startsWholeAndCarriesOn() {
        val line = SayingReveal("Let me check the logs.")
        assertEquals("Let me check the logs.", line.visible)
        assertFalse(line.moving)
        line.take("Let me check the logs. Then")
        assertEquals("Let me check the logs.", line.visible)
        line.finish()
        assertEquals("Let me check the logs. Then", line.visible)
    }

    @Test fun anotherSentenceStartsOver() {
        val line = SayingReveal("Let me check the logs.")
        line.take("Nothing odd there.")
        assertEquals("Nothing", line.visible)
    }

    @Test fun marksThatCloseLeaveTheWordsBeforeThem() {
        val line = SayingReveal("Look at **logs")
        line.take("Look at logs first.")
        assertEquals("Look at ", line.visible)
    }

    @Test fun neverStandsStillBetweenUpdates() {
        val line = SayingReveal("")
        var said = ""
        repeat(12) { lump ->
            said += "four five "
            line.take(said)
            repeat(5) { line.advance(20) }
            assertTrue("moving after lump $lump", line.moving)
        }
    }
}
