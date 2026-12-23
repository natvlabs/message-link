package com.natvlabs.messagelink.ui.conversation

import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.LinkAnnotation
import androidx.compose.ui.text.font.FontStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextDecoration
import com.natvlabs.messagelink.ui.theme.Mono
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

class HermesMarkdownTest {
    private fun blocks(text: String) = HermesMarkdown.blocksOf(text, Color.Black)
    private fun words(text: String) = (blocks(text).single() as MarkdownBlock.Words)

    private fun AnnotatedString.styled(part: String) = spanStyles.filter { substring(it.start, it.end) == part }.map { it.item }
    private fun AnnotatedString.links() = getLinkAnnotations(0, length).map { substring(it.start, it.end) to (it.item as LinkAnnotation.Url).url }

    @Test fun inlineStyles() {
        val text = words("Plain **bold** *italic* ~~gone~~ `code`").text
        assertEquals("Plain bold italic gone code", text.text)
        assertEquals(FontWeight.Bold, text.styled("bold").single().fontWeight)
        assertEquals(FontStyle.Italic, text.styled("italic").single().fontStyle)
        assertEquals(TextDecoration.LineThrough, text.styled("gone").single().textDecoration)
        assertEquals(Mono, text.styled("code").single().fontFamily)
    }

    /** What the server tells Hermes of a report's tables is drawn here too: the PC's harness (HermesTurnReportChecks) holds the same table to the PC's renderer. */
    @Test fun whatHermesIsToldOfATableIsDrawn() {
        val cases = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/report-table-cases.json").readText()).jsonObject.getValue("cases").jsonArray
        assertTrue("the table is there", cases.size >= 10)
        for (case in cases.map { it.jsonObject }) {
            val drawn = HermesMarkdown.plainText(case.getValue("posted").jsonPrimitive.content)
            for (word in Regex("[a-z0-9]+").findAll(case.getValue("told").jsonPrimitive.content)) assertTrue("${case["name"]}: ${word.value}", word.value in drawn)
        }
    }

    // Why a report's link with an entity in its words isn't told to Hermes (ReportWords): the entity is read here, and the name it makes is another site's.
    @Test fun anEntityMakesANameOfAnotherSite() {
        val text = words("[usps&#46;example](https://evil.example/x)").text
        assertEquals("usps.example", text.text)
        assertEquals(0, text.getLinkAnnotations(0, text.length).size)
    }

    @Test fun oneTildeIsATilde() = assertEquals("about ~5 minutes~", words("about ~5 minutes~").text.text)

    @Test fun headingIsBoldBodyText() {
        val heading = blocks("## Summary\n\nWords").first() as MarkdownBlock.Words
        assertEquals("Summary", heading.text.text)
        assertEquals(MarkdownBlock.Kind.Text, heading.kind)
        assertEquals(FontWeight.Bold, heading.text.styled("Summary").single().fontWeight)
        assertTrue(heading.text.spanStyles.all { it.item.fontSize == androidx.compose.ui.unit.TextUnit.Unspecified })
    }

    @Test fun fencedCodeKeepsItsLines() {
        val code = words("```kotlin\nval a = 1\n    indented **not bold**\n```")
        assertEquals(MarkdownBlock.Kind.Code, code.kind)
        assertEquals("val a = 1\n    indented **not bold**", code.text.text)
    }

    @Test fun anOpenFenceIsCodeToTheEnd() {
        val parts = blocks("Here:\n\n```\nfun main() {\n  println(1)")
        assertEquals(2, parts.size)
        val code = parts[1] as MarkdownBlock.Words
        assertEquals(MarkdownBlock.Kind.Code, code.kind)
        assertEquals("fun main() {\n  println(1)", code.text.text)
    }

    @Test fun halfWrittenBoldShowsAsTyped() = assertEquals("Now **bol", words("Now **bol").text.text)

    @Test fun lists() {
        val bullets = blocks("- one\n- two\n  - deeper").single() as MarkdownBlock.Items
        assertTrue(bullets.tight)
        assertEquals(listOf("•", "•"), bullets.items.map { it.marker })
        val nested = bullets.items[1].blocks[1] as MarkdownBlock.Items
        assertEquals("◦", nested.items.single().marker)
        val numbered = blocks("3. three\n4. four").single() as MarkdownBlock.Items
        assertEquals(listOf("3.", "4."), numbered.items.map { it.marker })
        assertEquals("four", (numbered.items[1].blocks.single() as MarkdownBlock.Words).text.text)
    }

    @Test fun tasks() {
        val tasks = blocks("- [x] done\n- [ ] still to do\n- plain").single() as MarkdownBlock.Items
        assertEquals(listOf("☑", "☐", "•"), tasks.items.map { it.marker })
        assertEquals("still to do", (tasks.items[1].blocks.single() as MarkdownBlock.Words).text.text)
    }

    @Test fun quote() {
        val quote = blocks("> quoted *words*").single() as MarkdownBlock.Quote
        assertEquals("quoted words", (quote.blocks.single() as MarkdownBlock.Words).text.text)
    }

    @Test fun linksWrittenAndBare() {
        val text = words("See [the docs](https://example.com/docs) or www.example.org/x and [run](javascript:alert(1))").text
        assertEquals("See the docs or www.example.org/x and run", text.text)
        assertEquals(listOf("the docs" to "https://example.com/docs", "www.example.org/x" to "https://www.example.org/x"), text.links())
    }

    @Test fun rawHtmlStaysLiteral() {
        assertEquals("a <b>bold</b> & <a href=\"https://x.com\">x</a>", words("a <b>bold</b> & <a href=\"https://x.com\">x</a>").text.text)
        assertEquals(emptyList<Any>(), words("<a href=\"https://x.com\">x</a> y").text.links())
        assertEquals("<div>\nhi\n</div>", words("<div>\nhi\n</div>").text.text)
    }

    @Test fun imagesAreNotLoaded() {
        assertEquals("Image: a chart", words("Image: ![a chart](https://example.com/c.png)").text.text)
        assertEquals("https://example.com/c.png", words("![](https://example.com/c.png)").text.text)
    }

    @Test fun lineBreaksAreKept() = assertEquals("one\ntwo", words("one\ntwo").text.text)

    @Test fun tableAsAGrid() {
        val table = words("| Name | Size |\n|:--|--:|\n| a | 1 |\n| **longer** | 200 |")
        assertEquals(MarkdownBlock.Kind.Table, table.kind)
        assertEquals(
            "Name   | Size\n" +
            "-------+-----\n" +
            "a      |    1\n" +
            "longer |  200",
            table.text.text,
        )
    }

    @Test fun aRowOnlyJustBegunShowsNothing() {
        // A reply streaming in stops at a new row's first pipe: read on its own it is a paragraph, a taller line than the row it becomes.
        val table = words("| Name |\n|:--|\n| a |\n|")
        assertEquals(MarkdownBlock.Kind.Table, table.kind)
        assertEquals("Name\n----\na", table.text.text)
    }

    /** The PC's cases (HermesMarkdownChecks). */
    @Test fun aMessageDrawsSoManyCellsAndShowsTheRestAsWritten() {
        val fixture = File("../../tests/MessageLink.ContractTests/Fixtures/hermes-table-cases.json")
        val cases = Json.parseToJsonElement(fixture.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue(cases.size >= 9)
        for (case in cases) {
            val name = case.getValue("case").jsonPrimitive.content
            val tables = case.getValue("tables").jsonArray.map { it.jsonObject }
            val lines = tables.map { table ->
                val columns = table.getValue("columns").jsonPrimitive.content.toInt()
                (listOf("|" + "h|".repeat(columns), "|" + "-|".repeat(columns)) + List(table.getValue("rows").jsonPrimitive.content.toInt() - 1) { "|x|" }).joinToString("\n")
            }
            val quoted = tables.map { it["quoted"]?.jsonPrimitive?.content == "true" }
            val text = lines.zip(quoted) { table, quote -> if (quote) "> " + table.replace("\n", "\n> ") else table }.joinToString("\n\nwords\n\n")
            val drawn = quickly(text, name).filterIndexed { index, _ -> index % 2 == 0 }
                .map { (if (it is MarkdownBlock.Quote) it.blocks.single() else it) as MarkdownBlock.Words }
            assertEquals(name, case.getValue("drawn").jsonArray.map { if (it.jsonPrimitive.content == "table") MarkdownBlock.Kind.Table else MarkdownBlock.Kind.Code }, drawn.map { it.kind })
            for ((block, written) in drawn.zip(lines)) if (block.kind == MarkdownBlock.Kind.Code) assertTrue("$name lost some of its lines", block.text.text == written)
        }
    }

    /** Every cell of a column is padded to its widest, so one long cell is as costly as many: few cells, and a grid of millions of characters. */
    @Test fun aTableWithAVeryWideCellShowsAsWritten() {
        fun table(width: Int) = "|h|h|\n|-|-|\n|" + "x".repeat(width) + "|x|" + "\n|x|x|".repeat(97)
        val wide = quickly(table(20_000), "a very wide cell").single() as MarkdownBlock.Words
        assertEquals(MarkdownBlock.Kind.Code, wide.kind)
        assertEquals(table(20_000), wide.text.text)
        assertEquals(MarkdownBlock.Kind.Table, (quickly(table(1_000), "a wide cell").single() as MarkdownBlock.Words).kind)
    }

    private fun quickly(text: String, name: String): List<MarkdownBlock> {
        val started = System.nanoTime()
        return blocks(text).also { assertTrue("$name took too long", System.nanoTime() - started < 1_000_000_000) }
    }

    @Test fun lengthCountsShownCharacters() {
        val parts = blocks("# Hi\n\n- a\n- bc\n\n---\n\n> d")
        assertEquals(2 + 1 + 2 + 1, HermesMarkdown.lengthOf(parts))
    }
}
