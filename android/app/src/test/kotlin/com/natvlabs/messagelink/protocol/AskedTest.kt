package com.natvlabs.messagelink.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.time.Instant

/** How long what a person asked for may go on (ProtocolSession.Asked), over every call it takes. */
class AskedTest {
    private var at = Instant.parse("2026-11-26T10:00:00Z")
    private val asked = ProtocolSession.Asked { at }

    @Test fun eachCallHasSecondsToFindAConnectionHoweverManyThereAre() = repeat(20) {
        assertEquals(at.plusSeconds(10), asked.connectBy())
        // The slowest a call can be: its connection at the last moment, then every second the server has to answer.
        at = at.plusSeconds(10 + ProtocolSession.CHANGE_SECONDS)
    }

    @Test fun nothingGoesOnAfterTheAppWasFrozen() {
        asked.connectBy()
        at = at.plusSeconds(3600)
        assertThrows(NoConnectionInTime::class.java) { asked.connectBy() }
        assertThrows("nor the call after it", NoConnectionInTime::class.java) { asked.connectBy() }
    }

    @Test fun nothingIsAskedLongAfterItWasAskedFor() {
        at = at.plusSeconds(3600)
        assertThrows(NoConnectionInTime::class.java) { asked.connectBy() }
    }
}
