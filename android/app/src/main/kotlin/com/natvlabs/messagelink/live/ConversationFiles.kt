package com.natvlabs.messagelink.live

import java.io.File

/** Called under InboxCache's writer lock. Keep the current walk together without making a background read count as a visit. */
internal class ConversationFiles(private val directory: File, private val name: (String) -> String) {
    private var ahead: Set<File> = emptySet()

    fun file(id: String) = File(directory, name(id))

    fun missing(ids: List<String>): List<String> {
        val files = ids.associateWith(::file)
        ahead = files.values.toSet()
        return files.filterValues { !it.isFile }.keys.toList()
    }

    fun opened(ids: List<String>) {
        val now = System.currentTimeMillis()
        for (id in ids) file(id).takeIf { it.isFile }?.setLastModified(now)
    }

    fun delete(id: String) { file(id).delete() }

    fun write(id: String, seal: (File) -> Unit) {
        val target = file(id)
        val previous = target.lastModified()
        seal(target)
        // A feed event or a push can replace an old copy without anyone opening it.
        if (previous > 0) target.setLastModified(previous)
        val files = directory.listFiles()?.filter { it.isFile && !it.name.endsWith(".tmp") } ?: return
        if (files.size > LIMIT) {
            val oldest = files.associateWith { it.lastModified() }.entries.sortedWith(compareBy({ it.key in ahead }, { it.value }))
            oldest.take(files.size - LIMIT).forEach { it.key.delete() }
        }
    }

    private companion object {
        const val LIMIT = 300
    }
}
