package com.natvlabs.messagelink.ui.settings

import org.junit.Assert.assertEquals
import org.junit.Test

class TextLinkSetupTest {
    @Test fun onlyFirstJoinOffersSetup() {
        assertEquals(LinkStep.Done, textLinkStep(false, null, "ours"))
        assertEquals(LinkStep.Done, textLinkStep(true, "ours", "ours"))
        assertEquals(LinkStep.Choose, textLinkStep(true, null, "ours"))
    }

    @Test fun returningFromDefaultsChecksAgainUntilChosenOrSkipped() {
        assertEquals(LinkStep.Defaults, textLinkStep(true, "other", "ours"))
        assertEquals(LinkStep.Choose, textLinkStep(true, null, "ours"))
        assertEquals(LinkStep.Done, textLinkStep(true, "ours", "ours"))
        assertEquals(LinkStep.Done, textLinkStep(false, "other", "ours"))
    }
}
