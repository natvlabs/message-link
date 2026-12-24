package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.live.OlderEnd
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class OpenAtSavedTest {
    /** A message not reached is said to be further back only when it could be: a page that did not come says that instead. */
    @Test
    fun saysWhyAMessageAskedForWasNotReached() {
        assertEquals("That message is further back. Keep scrolling up to reach it.", notReached(OlderEnd.Limit))
        assertEquals("That message couldn't be loaded. Try again.", notReached(OlderEnd.Failed))
        assertNull(notReached(OlderEnd.Found))
        assertNull(notReached(OlderEnd.Start))
    }
}
