package com.natvlabs.messagelink

import com.natvlabs.messagelink.live.LiveInbox
import com.natvlabs.messagelink.protocol.Link
import com.natvlabs.messagelink.tailnet.TailnetHolds
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch

/** The screens hold Tailscale from their return until the end of their background grace. */
internal class InboxScreens(
    private val scope: CoroutineScope,
    private val holds: TailnetHolds,
    private val awaitSetup: suspend () -> Unit,
) {
    private var leaving: Job? = null

    fun setForeground(foreground: Boolean, inbox: LiveInbox?) {
        leaving?.cancel()
        if (foreground) holds.screensReturned()
        inbox?.setForeground(foreground)
        if (foreground) {
            // Pushes turned on at the server while this connection was open are offered only when asked (no event says so): asked again on coming back.
            inbox?.session?.start()
            inbox?.session?.wake()
            inbox?.recheckPush()
            return
        }
        // Kept now rather than when the grace ends: swiping the app away ends it before then.
        inbox?.keep()
        // A cold start or a keystore retry can still be opening the saved server. The screens already hold the node.
        leaving = scope.launch {
            val left = android.os.SystemClock.uptimeMillis()
            // Android cuts the network of an app away from the screen within seconds (9 s on the emulator's Android 17), though its process
            // runs on: once the connection goes, trying again before the app is back only spends battery, and a try under way when it comes back would
            // hold up the new one. Tailscale stays for the grace: a return within it finds the node running.
            val lost = if (inbox == null) null else launch {
                inbox.link.first { it !is Link.Connected }
                inbox.session.stop()
            }
            delay(BACKGROUND_GRACE_MS)
            lost?.cancel()
            // Late by far: Android froze the app (its cached-app freezer, seen freezing one 10 s after a push woke it) and has
            // just let it run again, most often because it is coming back to the front, and the overdue end of the grace runs
            // before the app hears so. A moment for that to arrive (it cancels this), rather than letting Tailscale and the
            // connection go only to start them again at once.
            val late = android.os.SystemClock.uptimeMillis() - left - BACKGROUND_GRACE_MS
            if (late > THAWED_LATE_MS) delay(THAWED_WAIT_MS)
            android.util.Log.i("MessageLink", "background grace ended late_ms=$late")
            // The join screen can still be waiting for approval on another device. Returning cancels this wait, leaving setup alone.
            if (inbox == null) awaitSetup() else inbox.stop()
            // Tailscale goes with the connection, unless something else holds it (TailnetHolds).
            holds.screensLeft()
        }
    }

    private companion object {
        /**
         * How long Tailscale stays after the app leaves the screen (the connection itself goes when Android cuts the app's
         * network, within seconds). Three minutes covers a quick round trip to another app (a link, a photo) and saves
         * Tailscale's 1-2 s start on the way back; pushes bring the message itself, so a longer wait buys little.
         */
        const val BACKGROUND_GRACE_MS = 180_000L
        /** The grace's end this late came after Android let a frozen app run again. */
        const val THAWED_LATE_MS = 2_000L
        /** How long such a late end waits for the app to come to the front before letting the connection go. */
        const val THAWED_WAIT_MS = 1_000L
    }
}
