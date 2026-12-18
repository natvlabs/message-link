package com.natvlabs.messagelink.ui.settings

import org.junit.Assert.assertEquals
import org.junit.Test

class VoiceSettingsTest {
    @Test fun countAndConfirmationDistinguishOneRecord() {
        assertEquals("1 unread call or voicemail older than 7 days", oldCallsDetail(1))
        assertEquals("Mark 1 call or voicemail as read?", oldCallsQuestion(1))
        assertEquals("3 unread calls and voicemails older than 7 days", oldCallsDetail(3))
        assertEquals("Mark 3 calls and voicemails as read?", oldCallsQuestion(3))
    }

    @Test fun partialResultCountsOnlyTheRemainingRecords() {
        assertEquals("Marked 3 as read", oldCallsResult(3, 3))
        assertEquals("Marked 1 of 3 as read. Couldn't update the remaining 2.", oldCallsResult(1, 3))
    }
}
