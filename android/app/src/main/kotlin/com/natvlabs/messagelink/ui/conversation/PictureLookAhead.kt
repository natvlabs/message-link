package com.natvlabs.messagelink.ui.conversation

import kotlinx.coroutines.Job
import kotlinx.coroutines.cancelAndJoin
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/** Each tile owns its turn until it leaves the window, even when the rows around it move. */
internal suspend fun <T> Flow<List<T>>.prepareAhead(prepare: suspend (T) -> Unit) = coroutineScope {
    val turn = Mutex()
    val jobs = mutableMapOf<T, Job>()
    collect { items ->
        for (gone in jobs.keys - items.toSet()) jobs.remove(gone)?.cancelAndJoin()
        for (item in items) jobs.getOrPut(item) { launch { turn.withLock { prepare(item) } } }
    }
}
