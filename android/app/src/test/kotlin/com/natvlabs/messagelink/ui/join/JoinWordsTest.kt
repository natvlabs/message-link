package com.natvlabs.messagelink.ui.join

import com.natvlabs.messagelink.protocol.ConnectionLost
import com.natvlabs.messagelink.protocol.JoinFailure
import com.natvlabs.messagelink.protocol.OpenFailure
import com.natvlabs.messagelink.protocol.PairFailure
import org.junit.Assert.assertEquals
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
    fun saysThatTailscaleIsAWayInFromAway() {
        assertEquals(
            "The server takes requests to join only from its home network or through Tailscale. Ask from there, or scan your server's code instead.",
            JoinWords.failure(JoinFailure.NotOffered(notHome = true)),
        )
    }

    @Test
    fun aCodeTheServerTookIsNotOfferedAgain() {
        // Too old is said in the server's hello, and a phone that couldn't save had already joined: both after the code was taken.
        for (failure in listOf(PairFailure.CodeRefused(), PairFailure.Full(), PairFailure.Interrupted(ConnectionLost()), OpenFailure.TooOld(null), java.io.IOException("save")))
            assertTrue("$failure", JoinWords.needsNewCode(failure) && JoinWords.codeSpent(failure))
        // Another server answered: the code never went out, so the other route may still reach the right one.
        assertTrue(JoinWords.needsNewCode(OpenFailure.WrongCertificate()) && !JoinWords.codeSpent(OpenFailure.WrongCertificate()))
        for (failure in listOf(null, PairFailure.Paced(), OpenFailure.Unreachable(null), OpenFailure.Refused(503))) assertFalse("$failure", JoinWords.needsNewCode(failure))
    }

    @Test
    fun saysThatRequestsAreTurnedOff() {
        val said = JoinWords.failure(JoinFailure.NotOffered(paused = true))
        assertTrue(said, said.contains("turned off") && said.contains("scan your server's code"))
        assertFalse("told to wait for a setting: $said", said.contains("minute"))
    }
}
