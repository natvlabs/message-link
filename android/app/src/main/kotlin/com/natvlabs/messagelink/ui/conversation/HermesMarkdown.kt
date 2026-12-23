package com.natvlabs.messagelink.ui.conversation

import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.LinkAnnotation
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.TextLinkStyles
import com.natvlabs.messagelink.ui.theme.Mono
import androidx.compose.ui.text.font.FontStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.em
import com.natvlabs.messagelink.model.LinkWords
import com.natvlabs.messagelink.model.SharedLinks
import org.commonmark.ext.gfm.strikethrough.Strikethrough
import org.commonmark.ext.gfm.strikethrough.StrikethroughExtension
import org.commonmark.ext.gfm.tables.TableCell
import org.commonmark.ext.task.list.items.TaskListItemMarker
import org.commonmark.ext.task.list.items.TaskListItemsExtension
import org.commonmark.node.BlockQuote
import org.commonmark.node.BulletList
import org.commonmark.node.Code
import org.commonmark.node.Emphasis
import org.commonmark.node.FencedCodeBlock
import org.commonmark.node.HardLineBreak
import org.commonmark.node.Heading
import org.commonmark.node.HtmlBlock
import org.commonmark.node.HtmlInline
import org.commonmark.node.Image
import org.commonmark.node.IndentedCodeBlock
import org.commonmark.node.ListBlock
import org.commonmark.node.ListItem
import org.commonmark.node.Node
import org.commonmark.node.OrderedList
import org.commonmark.node.Paragraph
import org.commonmark.node.SoftLineBreak
import org.commonmark.node.StrongEmphasis
import org.commonmark.node.Text
import org.commonmark.node.ThematicBreak
import org.commonmark.parser.Parser

/**
 * A Hermes message's words as the bubble draws them: the Markdown Hermes writes, read by commonmark-java with GitHub's
 * tables, strikethrough and task lists, mapped to the bubble's own text styles. Raw HTML stays the words it is (the PC's
 * HermesMarkdown.cs); a picture is never loaded, its description stands in; a link is a link as a bare address is,
 * never previewed or opened by itself, and never under words that name another site ([LinkWords]). Copy keeps the words as
 * written. Written half way (a reply still coming in), it still reads: an open code fence is code to the end, and an unclosed
 * `**` shows as typed until it closes.
 */
object HermesMarkdown {
    // One for each message, whose tables share what it may draw (MessageTables).
    private val parser get() = Parser.builder()
        .customBlockParserFactory(MessageTables())
        .extensions(listOf(StrikethroughExtension.builder().requireTwoTildes(true).build(), TaskListItemsExtension.create()))
        .build()

    /** What the words become: blocks in reading order. [ink] is the bubble's text colour, which links and code take their look from. */
    fun blocksOf(text: String, ink: Color): List<MarkdownBlock> = blocks(parser.parse(LinkWords.spoken(text)), Inks(ink), depth = 0)

    /**
     * The words without their marks, a block a line (the PC's HermesMarkdown.PlainText): for the list's preview line, a reply's quote and a
     * notification, where "## Saturday at the lake trail" would otherwise show its marks. A list item keeps its bullet or number; a rule is left out.
     */
    fun plainText(text: String): String = buildList { lines(blocksOf(text, Color.Black), this) }.joinToString("\n")

    private fun lines(blocks: List<MarkdownBlock>, into: MutableList<String>) {
        for (block in blocks) when (block) {
            is MarkdownBlock.Words -> into += block.text.text
            is MarkdownBlock.Quote -> lines(block.blocks, into)
            is MarkdownBlock.Items -> for (item in block.items) {
                val inner = buildList { lines(item.blocks, this) }
                into += item.marker + " " + inner.firstOrNull().orEmpty()
                into += inner.drop(1)
            }
            MarkdownBlock.Rule -> Unit
        }
    }

    /** How many characters the blocks show, in the order [MarkdownBlock.Words] come: what a reply's reveal counts through. */
    fun lengthOf(blocks: List<MarkdownBlock>): Int = blocks.sumOf { block ->
        when (block) {
            is MarkdownBlock.Words -> block.length
            is MarkdownBlock.Quote -> lengthOf(block.blocks)
            is MarkdownBlock.Items -> block.items.sumOf { lengthOf(it.blocks) }
            MarkdownBlock.Rule -> 0
        }
    }

    private class Inks(ink: Color) {
        val link = TextLinkStyles(SpanStyle(color = ink, textDecoration = TextDecoration.Underline))
        val code = SpanStyle(fontFamily = Mono, fontSize = 0.9.em, background = ink.copy(alpha = ink.alpha * 0.12f))
    }

    private fun blocks(parent: Node, inks: Inks, depth: Int): List<MarkdownBlock> = buildList {
        var node = parent.firstChild
        while (node != null) {
            block(node, inks, depth)?.let(::add)
            node = node.next
        }
    }

    private fun block(node: Node, inks: Inks, depth: Int): MarkdownBlock? = when (node) {
        // A lone pipe under a table is a row only just begun (a reply streaming in stopped at it), read on its own as a paragraph: a taller line, with a
        // gap above it, than the row it becomes, so the bubble would shrink when the row's words come. It shows nothing until then.
        is Paragraph -> inline(node, inks).takeUnless { node.previous is WrittenTable && it.text.trim() == "|" }?.let { MarkdownBlock.Words(it) }
        // Bold at the body's size: a reply's "## Summary" is a line of it, not a title over the bubble.
        is Heading -> MarkdownBlock.Words(AnnotatedString.Builder().apply { withStyle(SpanStyle(fontWeight = FontWeight.Bold)) { append(inline(node, inks)) } }.toAnnotatedString())
        is FencedCodeBlock -> MarkdownBlock.Words(AnnotatedString(node.literal.orEmpty().removeSuffix("\n")), MarkdownBlock.Kind.Code)
        is IndentedCodeBlock -> MarkdownBlock.Words(AnnotatedString(node.literal.orEmpty().removeSuffix("\n")), MarkdownBlock.Kind.Code)
        is HtmlBlock -> MarkdownBlock.Words(AnnotatedString(node.literal.orEmpty().trimEnd('\n')))
        is BlockQuote -> MarkdownBlock.Quote(blocks(node, inks, depth))
        is ListBlock -> {
            val start = (node as? OrderedList)?.markerStartNumber ?: 1
            val items = buildList {
                var item = node.firstChild
                var at = 0
                while (item != null) {
                    if (item is ListItem) {
                        // A task's box stands in for its bullet or number: "- [x] Done" is a ticked box, as GitHub draws it.
                        val task = item.firstChild as? TaskListItemMarker
                        val marker = when {
                            task != null -> if (task.isChecked) "☑" else "☐"
                            node is BulletList -> Bullets[depth % Bullets.size]
                            else -> "${start + at}."
                        }
                        add(MarkdownBlock.Item(marker, blocks(item, inks, depth + 1)))
                        at++
                    }
                    item = item.next
                }
            }
            MarkdownBlock.Items(items, node.isTight)
        }
        is WrittenTable -> grid(node) ?: MarkdownBlock.Words(AnnotatedString(node.lines.joinToString("\n")), MarkdownBlock.Kind.Code)
        is ThematicBreak -> MarkdownBlock.Rule
        else -> null
    }

    private fun inline(parent: Node, inks: Inks): AnnotatedString = Line(inks).apply { children(parent) }.drawn()

    // A link in a line: the characters [from, to) and what they open. [inside]: for one written in Markdown, the addresses in its own words; null for a bare one.
    private class Link(val from: Int, val to: Int, val target: String, val inside: List<Link>?)

    // A line of a block as its nodes come. Which links stand is told only once it is whole ([LinkWords]): words that name another site are shown as the words
    // they are, an address in them linked to itself.
    private class Line(private val inks: Inks) {
        private val text = AnnotatedString.Builder()
        private val links = ArrayList<Link>()
        // Where each piece of it starts, for [LinkWords].
        private val pieces = ArrayList<Int>()

        fun drawn(): AnnotatedString {
            val line = LinkWords(text.toAnnotatedString().text, pieces)
            // A mail address opens a new mail to itself.
            fun stands(link: Link) = link.inside == null && LinkWords.siteOf(link.target) == null || line.standFor(link.from, link.to, link.target)
            for (link in links) (if (stands(link)) listOf(link) else link.inside.orEmpty().filter(::stands))
                .forEach { text.addLink(LinkAnnotation.Url(it.target, inks.link), it.from, it.to) }
            return text.toAnnotatedString()
        }

        fun children(parent: Node) {
            var node = parent.firstChild
            while (node != null) {
                inline(node)
                node = node.next
            }
        }

        private fun inline(node: Node) {
            pieces += text.length
            when (node) {
                // An entity in the words is decoded by the parser, after the text itself was cleaned.
                is Text -> words(LinkWords.spoken(node.literal))
                is Emphasis -> text.withStyle(SpanStyle(fontStyle = FontStyle.Italic)) { children(node) }
                is StrongEmphasis -> text.withStyle(SpanStyle(fontWeight = FontWeight.Bold)) { children(node) }
                is Strikethrough -> text.withStyle(SpanStyle(textDecoration = TextDecoration.LineThrough)) { children(node) }
                is Code -> text.withStyle(inks.code) { append(node.literal) }
                is org.commonmark.node.Link -> {
                    val from = text.length
                    val target = node.destination.orEmpty()
                    val opens = LinkWords.siteOf(target) != null
                    val words = Line(inks).apply { children(node) }
                    val shown = words.text.toAnnotatedString()
                    if (opens && shown.isBlank()) text.append(target) else text.append(shown)
                    if (!shown.isBlank()) words.pieces.mapTo(pieces) { from + it }
                    val inside = words.links.map { Link(from + it.from, from + it.to, it.target, it.inside) }
                    if (opens) links += Link(from, text.length, target, inside) else links += inside
                }
                // Never loaded: its description, or where it is when it has none.
                is Image -> {
                    val alt = Line(inks).apply { children(node) }.text.toAnnotatedString()
                    if (alt.isNotEmpty()) text.append(alt) else text.append(node.destination.orEmpty())
                }
                is HtmlInline -> text.append(node.literal)
                // A line break in a chat message is meant, as everywhere else in the app: kept rather than run into a space.
                is SoftLineBreak, is HardLineBreak -> text.append('\n')
                else -> children(node)
            }
        }

        /** Plain words with their bare addresses linked, as every other bubble links them (Bubbles.kt's linked). */
        private fun words(words: String) {
            for (link in SharedLinks.inText(words)) {
                pieces += text.length + link.start
                links += Link(text.length + link.start, text.length + link.end, link.target, inside = null)
            }
            text.append(words)
        }
    }

    /**
     * A table as a monospace grid: each column as wide as its widest cell, the heading row ruled off. A reply's reveal counts the cells' characters and the
     * rule as one, never the padding: a wider cell coming in later widens every line above it, and counted padding would put the same count a line
     * further up the grid, so a table still streaming in would lose a line. Null for a table with more cells than its message draws, and for one whose grid
     * would be longer than [MAX_GRID], as a very wide cell pads every row: either shows the lines it was written in.
     */
    private fun grid(table: WrittenTable): MarkdownBlock.Words? {
        val rows = ArrayList<List<Pair<String, TableCell.Alignment?>>>()
        var header = -1
        fun walk(node: Node) {
            var child = node.firstChild
            while (child != null) {
                if (child is org.commonmark.ext.gfm.tables.TableRow) {
                    val cells = ArrayList<Pair<String, TableCell.Alignment?>>()
                    var cell = child.firstChild
                    while (cell != null) {
                        if (cell is TableCell) {
                            if (cell.isHeader) header = rows.size
                            cells += inline(cell, Inks(Color.Black)).text.replace('\n', ' ').trim() to cell.alignment
                        }
                        cell = cell.next
                    }
                    rows += cells
                } else walk(child)
                child = child.next
            }
        }
        walk(table)
        val columns = rows.maxOfOrNull { it.size } ?: 0
        val widths = IntArray(columns) { column -> rows.maxOf { it.getOrNull(column)?.first?.length ?: 0 } }
        if (rows.isEmpty() || rows.size * (widths.sumOf { it.toLong() } + 3L * columns) > MAX_GRID) return null
        val text = StringBuilder()
        // For each character of the grid: a cell's own, padding that comes with the cell's character after it, or the rule's rest, which comes with its
        // first character.
        val marks = StringBuilder()
        fun put(part: String, mark: Char) { text.append(part); repeat(part.length) { marks.append(mark) } }
        fun endLine() { while (text.isNotEmpty() && text.last() == ' ') { text.setLength(text.length - 1); marks.setLength(marks.length - 1) } }
        rows.forEachIndexed { r, cells ->
            if (r > 0) put("\n", PADDING)
            for (column in 0 until columns) {
                if (column > 0) put(" | ", PADDING)
                val (words, alignment) = cells.getOrNull(column) ?: ("" to null)
                val room = widths[column] - words.length
                when (alignment) {
                    TableCell.Alignment.RIGHT -> { put(" ".repeat(room), PADDING); put(words, CELL) }
                    TableCell.Alignment.CENTER -> { put(" ".repeat(room / 2), PADDING); put(words, CELL); put(" ".repeat(room - room / 2), PADDING) }
                    else -> { put(words, CELL); put(" ".repeat(room), PADDING) }
                }
            }
            endLine()
            if (r == header) {
                put("\n", PADDING)
                val rule = (0 until columns).joinToString("-+-") { "-".repeat(widths[it]) }
                if (rule.isNotEmpty()) { put(rule.take(1), CELL); put(rule.drop(1), RULE) }
            }
        }
        var counted = 0
        val at = List(text.length) { i ->
            when (marks[i]) {
                CELL -> counted++
                RULE -> counted - 1
                else -> counted
            }
        }
        return MarkdownBlock.Words(AnnotatedString(text.toString()), MarkdownBlock.Kind.Table, MarkdownBlock.Counted(at, counted))
    }

    private const val MAX_GRID = 200_000
    private const val CELL = 'c'
    private const val PADDING = 'p'
    private const val RULE = 'r'

    private val Bullets = listOf("•", "◦", "▪")
}

/** A block of a Hermes message's words, as [HermesMarkdown] reads them. */
sealed interface MarkdownBlock {
    enum class Kind { Text, Code, Table }
    /**
     * Words in one style family: a paragraph or heading ([Kind.Text]), a code block, or a table laid out as a grid (both monospace and never wrapped).
     * A reply's reveal counts every character of them, except where [counted] says otherwise (a table's padding).
     */
    data class Words(val text: AnnotatedString, val kind: Kind = Kind.Text, private val counted: Counted? = null) : MarkdownBlock {
        /** How many characters a reply's reveal counts through. */
        val length get() = counted?.length ?: text.length

        /** Where character [index] of [text] falls in the reveal's count. */
        fun countAt(index: Int) = counted?.at?.get(index) ?: index

        /** How many characters of [text] come before the reveal's count [count]: those counted before it, and the layout that goes with them. */
        fun before(count: Int): Int {
            val at = counted?.at ?: return count.coerceIn(0, text.length)
            var low = 0
            var high = at.size
            while (low < high) {
                val mid = (low + high) ushr 1
                if (at[mid] < count) low = mid + 1 else high = mid
            }
            return low
        }
    }

    /** For each character of a table's grid, where it falls in the reveal's count; [length], how many the grid counts in all. */
    data class Counted(val at: List<Int>, val length: Int)
    data class Quote(val blocks: List<MarkdownBlock>) : MarkdownBlock
    data class Item(val marker: String, val blocks: List<MarkdownBlock>)
    /** A list; [tight]: its items sit close, as written without blank lines between them. */
    data class Items(val items: List<Item>, val tight: Boolean) : MarkdownBlock
    data object Rule : MarkdownBlock
}
