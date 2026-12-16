package com.natvlabs.messagelink.live

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/**
 * Whether the server has this phone's push address as it is now. One [register] runs at a time. Anything that changed while one ran is followed by one
 * more, however many changes there were, since the running one may have read the old values. A failed one waits for the next [ensure] or [changed], as
 * nothing here tries again by itself. Called on LiveInbox's one thread only; ends with [scope].
 */
internal class PushRegistration(
    private val scope: CoroutineScope,
    /** Reads the values afresh and tells the server; false when that did not finish and is still owed. */
    private val register: suspend () -> Boolean,
) {
    private var current = false
    private var changedSince = false
    private var running: Job? = null

    /** What the server has may be old, whatever it was told; asked again by the next [ensure], or after a run under way. */
    fun expire() {
        current = false
        changedSince = true
    }

    /** Registers unless the server is up to date or is being told now. */
    fun ensure() {
        if (current || running?.isActive == true) return
        running = scope.launch {
            do {
                changedSince = false
                val done = register()
                current = done && !changedSince
            } while (changedSince && isActive)
        }
    }

    /** Something a registration is made of changed: registered again now, or once after a run under way. */
    fun changed() {
        expire()
        ensure()
    }
}
