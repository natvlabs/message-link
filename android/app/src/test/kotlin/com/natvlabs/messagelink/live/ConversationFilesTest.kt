package com.natvlabs.messagelink.live

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.nio.file.Files

class ConversationFilesTest {
    @Test
    fun aDeletedConversationsFileGoesAndNoOther() {
        val dir = Files.createTempDirectory("conversation-files").toFile()
        try {
            val cache = ConversationFiles(dir) { it }
            for (id in listOf("a", "b")) cache.write(id) { it.writeText("sample") }
            cache.delete("a")
            cache.delete("never kept")
            assertEquals(listOf("b"), dir.list()!!.toList())
            assertEquals(listOf("a"), cache.missing(listOf("a", "b")))
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun openingRefreshesEveryMemberAndFillingTheInboxDoesNotEvictItsOwnCopies() {
        val dir = Files.createTempDirectory("conversation-files").toFile()
        try {
            val cache = ConversationFiles(dir) { it }
            fun write(id: String) = cache.write(id) { it.writeText("sample") }
            val ids = (1..300).map { "history-$it" }
            ids.forEachIndexed { index, id -> dir.resolve(id).apply { createNewFile(); setLastModified(1_000_000L + index * 1000) } }
            val oldest = dir.resolve(ids[0])
            val quiet = dir.resolve(ids[1])
            val incidental = dir.resolve(ids[2])
            val wanted = ids.take(1) + "new"
            assertEquals(listOf("new"), cache.missing(wanted))
            assertEquals(1_000_000L, oldest.lastModified())
            cache.opened(listOf(ids[1], ids[3], "absent"))
            assertTrue(quiet.lastModified() > 2_000_000L && dir.resolve(ids[3]).lastModified() > 2_000_000L)
            assertFalse(dir.resolve("absent").exists())
            write(ids[2])
            assertEquals(1_002_000L, incidental.lastModified())
            write("new")
            assertEquals(300, dir.listFiles()!!.size)
            assertTrue(quiet.isFile && oldest.isFile && !incidental.exists())
            assertTrue(cache.missing(wanted).isEmpty())
        } finally {
            dir.deleteRecursively()
        }
    }
}
