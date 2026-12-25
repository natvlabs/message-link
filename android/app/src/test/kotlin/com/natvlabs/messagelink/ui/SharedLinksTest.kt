package com.natvlabs.messagelink.ui

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.LinkSite
import com.natvlabs.messagelink.model.SharedLinks
import com.natvlabs.messagelink.ui.conversation.linkAspect
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

class SharedLinksTest {
    // A Facebook reel whose description is the middle of its title: drawn under it, the words would show twice.
    @Test fun aDescriptionInsideTheTitleIsDropped() {
        val title = "12K views · 900 reactions | Ten-minute pasta for a weeknight dinner #pasta #easydinner | Sample Kitchen"
        assertNull(SharedLinks.description(title, "Ten-minute pasta for a weeknight dinner #pasta #easydinner"))
        assertNull(SharedLinks.description("Why book clubs are back", "Why book clubs are back."))
        assertNull(SharedLinks.description("Title", "  "))
        assertNull(SharedLinks.description("Minimal desk setups", "instagram.com", "instagram.com"))
        assertEquals("Membership is up for the third year running.",
            SharedLinks.description("Why book clubs are back", "Membership is up for the third year running."))
    }

    @Test fun clipsAreKnownByTheirAddress() {
        listOf(
            "https://www.facebook.com/share/r/7KqTz3WmPa/", "https://fb.watch/abc/", "https://www.facebook.com/reel/123",
            "https://www.instagram.com/reel/Cx1/", "https://www.youtube.com/watch?v=x", "https://youtu.be/x", "https://m.youtube.com/shorts/x",
            "https://www.tiktok.com/@a/video/1", "https://vm.tiktok.com/ZM1/",
        ).forEach { assertTrue(it, SharedLinks.plays(it)) }
        listOf("https://www.facebook.com/groups/1", "https://www.instagram.com/p/Cx1/", "https://www.youtube.com/@channel", "https://example.com/watch")
            .forEach { assertFalse(it, SharedLinks.plays(it)) }
    }

    @Test fun sitesAndHosts() {
        assertEquals(LinkSite.Facebook, SharedLinks.siteOf("https://m.facebook.com/share/r/x"))
        assertEquals(LinkSite.X, SharedLinks.siteOf("https://twitter.com/a/status/1"))
        assertEquals(LinkSite.Reddit, SharedLinks.siteOf("https://old.reddit.com/r/a"))
        assertEquals(LinkSite.Other, SharedLinks.siteOf("https://notfacebook.com/"))
        assertEquals("facebook.com", SharedLinks.hostOf("https://www.facebook.com/share/r/x"))
        assertEquals("youtube.com", SharedLinks.hostOf("https://m.youtube.com/watch?v=x"))
    }

    @Test fun aBareAddressIsTheCardAlone() {
        assertTrue(SharedLinks.onlyTheLink("https://www.facebook.com/share/r/7KqTz3WmPa/", "https://facebook.com/share/r/7KqTz3WmPa"))
        assertTrue(SharedLinks.onlyTheLink(" facebook.com/share/r/x ", "https://www.facebook.com/share/r/x/"))
        assertFalse(SharedLinks.onlyTheLink("look https://facebook.com/share/r/x", "https://facebook.com/share/r/x"))
    }

    private fun linksIn(text: String) = SharedLinks.inText(text).map { text.substring(it.start, it.end) to it.target }

    // The name sent beside a file is not a link: underlined, it would lead nowhere.
    @Test fun fileNamesAndDottedProseAreNotLinks() {
        listOf("Invoice Number_12345.pdf", "report.pdf", "IMG_0042.jpeg", "Budget.final.xlsx", "ok.thanks see you", "e.g. this", "v1.2.3").forEach {
            assertEquals(it, emptyList<Pair<String, String>>(), linksIn(it))
        }
    }

    /** The PC's cases (MessageTextChecks). */
    @Test fun anAddressEndsWhereItDoesOnThePc() {
        fun text(value: JsonElement): String = when (value) {
            is JsonPrimitive -> value.content
            is JsonArray -> value.joinToString("") { text(it) }
            else -> value.jsonObject.let { it.getValue("part").jsonPrimitive.content.repeat(it.getValue("times").jsonPrimitive.int) }
        }
        val fixture = File("../../tests/MessageLink.ContractTests/Fixtures/link-end-cases.json")
        val cases = Json.parseToJsonElement(fixture.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue(cases.size >= 21)
        for (case in cases) {
            val name = case.getValue("case").jsonPrimitive.content
            val words = text(case.getValue("words"))
            val started = System.nanoTime()
            val links = linksIn(words)
            assertTrue("$name took too long", System.nanoTime() - started < 1_000_000_000)
            assertTrue(name, links.single().first == text(case.getValue("link")))
        }
    }

    @Test fun addressesInWordsAreLinks() {
        assertEquals(listOf("https://example.com/a" to "https://example.com/a"), linksIn("see https://example.com/a."))
        assertEquals(listOf("www.example.com" to "https://www.example.com"), linksIn("try www.example.com, it works"))
        assertEquals(listOf("example.com/x?y=1" to "https://example.com/x?y=1"), linksIn("example.com/x?y=1"))
        assertEquals(listOf("https://en.wikipedia.org/wiki/A_(b)" to "https://en.wikipedia.org/wiki/A_(b)"), linksIn("(https://en.wikipedia.org/wiki/A_(b))"))
        assertEquals(listOf("a.b@example.com" to "mailto:a.b@example.com"), linksIn("mail a.b@example.com today"))
    }

    @Test fun whatMustNotOpenAsAWebPageStaysPlain() {
        assertEquals(emptyList<Pair<String, String>>(), linksIn("javascript:example.com/x"))
        assertEquals(emptyList<Pair<String, String>>(), linksIn("https://bank.com@example.com/"))
    }

    @Test fun pictureShapesAreKeptWithinBounds() {
        fun link(url: String, aspect: Float? = null) = Body.Link("", "t", "s", 0, url = url, aspect = aspect)
        assertEquals(1.91f, linkAspect(link("https://example.com/a")), 0.001f)
        assertEquals(16f / 9f, linkAspect(link("https://youtube.com/watch?v=x", 16f / 9f)), 0.001f)
        // An upright reel's still, given or guessed, stops at the card's tallest picture.
        assertEquals(280f / 440f, linkAspect(link("https://www.instagram.com/reel/x/", 9f / 16f)), 0.001f)
        assertEquals(280f / 440f, linkAspect(link("https://www.facebook.com/share/r/x/")), 0.001f)
        assertEquals(2f, linkAspect(link("https://example.com/a", 4f)), 0.001f)
    }
}
