package com.natvlabs.messagelink.ui.conversation

import org.commonmark.ext.gfm.tables.internal.TableBlockParser
import org.commonmark.internal.BlockStartImpl
import org.commonmark.node.Block
import org.commonmark.node.CustomBlock
import org.commonmark.parser.InlineParser
import org.commonmark.parser.SourceLine
import org.commonmark.parser.block.AbstractBlockParserFactory
import org.commonmark.parser.block.BlockParser
import org.commonmark.parser.block.BlockStart
import org.commonmark.parser.block.MatchedBlockParser
import org.commonmark.parser.block.ParserState

/** A table and the [lines] it was written in. commonmark's own TableBlock is its one child, or it has none: the table asks for more cells than its message draws. */
internal class WrittenTable : CustomBlock() {
    val lines = ArrayList<CharSequence>()
}

/**
 * The tables of one message. commonmark pads every row to its ruled line's columns, so a short message can ask for millions of cells; it draws [MESSAGE_CELLS]
 * at most, heading rows counted, as on the PC (HermesMarkdown.cs, Fixtures/hermes-table-cases.json). A table is counted before one of its cells is made. The
 * library's own limit (maxCells) counts each table alone and fails the whole message.
 */
internal class MessageTables : AbstractBlockParserFactory() {
    private val tables = TableBlockParser.Factory(null)
    private var cellsLeft = MESSAGE_CELLS

    override fun tryStart(state: ParserState, matched: MatchedBlockParser): BlockStart? {
        val table = (tables.tryStart(state, matched) as BlockStartImpl? ?: return BlockStart.none()).blockParsers.single()
        // The ruled line has one run of dashes for each column.
        val columns = Dashes.findAll(state.line.content).count()
        return BlockStart.of(Counted(table, matched.paragraphLines.lines.last(), columns)).atIndex(state.index).replaceParagraphLines(1)
    }

    private inner class Counted(private val table: BlockParser, heading: SourceLine, private val columns: Int) : BlockParser by table {
        private val written = WrittenTable().apply { lines += heading.content }

        override fun getBlock(): Block = written

        // The ruled line, then each row.
        override fun addLine(line: SourceLine) {
            written.lines += line.content
            table.addLine(line)
        }

        override fun parseInlines(inlineParser: InlineParser) {
            val cells = columns.toLong() * (written.lines.size - 1)
            if (cells > cellsLeft) return
            cellsLeft -= cells.toInt()
            table.parseInlines(inlineParser)
            written.appendChild(table.block)
        }
    }

    private companion object {
        const val MESSAGE_CELLS = 2000
        val Dashes = Regex("-+")
    }
}
