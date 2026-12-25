package com.natvlabs.messagelink.ui.settings

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** What a texting link asks for, read once: whose words hold a "&", a "%" or a "?" keeps them. */
class TextingLinksTest {
    // android.net.Uri has no body on this JVM; percent escapes alone, a "+" left as it is.
    private fun read(encoded: String) = TextingLinks.read(encoded) { java.net.URLDecoder.decode(it.replace("+", "%2B"), "UTF-8") }

    @Test fun theWordsAreReadAsTheyWereWritten() {
        assertEquals("Tom&Jerry", read("+12025550147?body=Tom%26Jerry").body)
        assertEquals("50% off & more", read("+12025550147?body=50%25%20off%20%26%20more").body)
        assertEquals("50%25", read("+12025550147?body=50%2525").body)
        assertEquals("Ready?", read("+12025550147?body=Ready%3F").body)
        assertEquals("One + one", read("+12025550147?body=One%20+%20one").body)
        assertEquals("Hi", read("+12025550147?subject=a%26body%3Dno&body=Hi").body)
    }

    @Test fun theFirstNumberIsTheOneTexted() {
        assertEquals("+12025550147", read("+12025550147").number)
        assertEquals("+12025550147", read("%2B12025550147,%20+12025550148?body=Hi").number)
        assertEquals("(202) 555-0147", read("(202)%20555-0147;+12025550148").number)
        assertNull(read("").number)
        assertNull(read("?body=Hi").number)
        assertNull(read("+12025550147").body)
    }

    // An app that builds the link from its parts escapes the "?" with the rest.
    @Test fun aLinkEscapedWholeIsReadToo() {
        val link = read("+12025550147%3Fbody%3DHi%2520there")
        assertEquals("+12025550147", link.number)
        assertEquals("Hi there", link.body)
    }
}
