package com.natvlabs.messagelink.ui.join

import com.natvlabs.messagelink.protocol.JoinFailure
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** What the phone says once a request to join ended without it joining: when asking again can work, and what to do when waiting can't help. */
class JoinWordsTest {
    @Test
    fun saysHowLongTheServerHoldsAPhoneThatDidNotJoin() {
        // JoinRequests.UnansweredSpacing on the server.
        for (failure in listOf(JoinFailure.Expired(), JoinFailure.FinishMismatch(), JoinFailure.Failed(), JoinFailure.Paced())) {
            val said = JoinWords.failure(failure)
            assertTrue("${failure.javaClass.simpleName} hides the wait: $said", said.contains("5 minutes"))
        }
        assertTrue("the short wait went missing", JoinWords.failure(JoinFailure.Paced()).contains("Try again in a minute"))
    }

    @Test
    fun saysThatRequestsAreTurnedOff() {
        val said = JoinWords.failure(JoinFailure.NotOffered(paused = true))
        assertTrue(said, said.contains("turned off") && said.contains("scan your server's code"))
        assertFalse("told to wait for a setting: $said", said.contains("minute"))
    }
}
