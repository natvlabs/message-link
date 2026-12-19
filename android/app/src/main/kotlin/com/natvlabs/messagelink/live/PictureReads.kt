package com.natvlabs.messagelink.live

import kotlinx.coroutines.delay
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withTimeoutOrNull

/** Shared by the push connection and the screens, which use separate inboxes but the same picture files. */
internal object PictureReads {
    /** Give a near-complete preload time to fill the cache, but never hold a visible tile behind a stalled read. */
    private class Read(val lock: Mutex = Mutex(), var users: Int = 0)
    private val reading = mutableMapOf<String, Read>()
    suspend fun <T> reading(id: String, visible: Boolean = false, read: suspend () -> T): T {
        val active = synchronized(reading) { reading.getOrPut(id) { Read() }.also { it.users++ } }
        var locked = false
        try {
            if (visible) withTimeoutOrNull(250) { active.lock.lock(); locked = true }
            else { active.lock.lock(); locked = true }
            return read()
        } finally {
            if (locked) active.lock.unlock()
            synchronized(reading) { if (--active.users == 0) reading.remove(id) }
        }
    }

    private val preparing = Mutex()

    /** Serialize list and scroll requests. Never queue in front of a visible read or use its last slot. */
    suspend fun <T> ahead(reads: Semaphore, read: suspend () -> T): T = preparing.withLock {
        while (true) {
            if (reads.tryAcquire()) {
                if (reads.availablePermits > 0) break
                reads.release()
            }
            delay(50)
        }
        try { read() } finally { reads.release() }
    }

    private val failed = linkedMapOf<String, Long>()

    /** Only speculative reads back off. A visible card can always try its normal read. */
    suspend fun attempt(id: String, fetch: suspend () -> Boolean): Boolean {
        synchronized(failed) {
            val last = failed[id]
            if (last != null && System.nanoTime() - last < 60_000_000_000L) return false
            failed.remove(id)
        }
        if (!fetch()) synchronized(failed) {
            if (failed.size >= 256) failed.remove(failed.keys.first())
            failed[id] = System.nanoTime()
        }
        return true
    }
}
