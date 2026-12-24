package com.natvlabs.messagelink.live

/**
 * When an automatic read may fire, one the person did not ask for by name: the conversation is open on screen with the app in front, on the visit that
 * decided it, not held by another app's link, its thread draws its newest messages, and its copy has reached the server's newest. It owns what is open on
 * screen, whether the app is in front, each opening's visit (what its thread draws, and the read it still owes) and the hold; LiveInbox asks it before each
 * read it makes by itself and keeps no copy of the rule. Its public markAllRead is a read asked for by name (Mark all read) and asks only [heldBack] and
 * [waiting]. A mistake here marks a real conversation read, so each answer is pinned by ReadGateTest, LiveInboxTest and ConversationOpeningTest.
 *
 * Changed on LiveInbox's own thread. A connection's thread asks [stillLooking]'s check and [heldBack] right before a mark leaves.
 */
internal class ReadGate(
    /** The provider conversations behind what the list shows as an id: a merge's members, or the one conversation. */
    private val membersOf: (String) -> List<String>,
) {
    /** What the list shows as open on screen, in front or not; null when nothing is. */
    var visible: String? = null
        private set

    /** Whether the app is in front. */
    var foreground = true
        private set
    // Back in front, with the return's own read still to be made.
    private var returning = false

    /**
     * What the open thread draws: its newest messages, or not those, while a search result is still being found or a window of older history is over it
     * (the PC's VisibleRead: neither is the newest message, however far down it is read).
     */
    enum class Draws { Newest, Finding, Window }

    /** The read a visit makes by itself: still its opening's to make, none left, or one that older history alone held back, owed until it is made. */
    enum class Due { Opening, None, Owed }

    /**
     * One opening: an automatic read belongs to the visit that decided it. Left and opened again while its mark waited for a connection, the new visit
     * marks for itself once its own page is in (Google Voice marks the whole thread, so the old mark could take in what arrived since).
     */
    class Visit(@Volatile var draws: Draws) { var due = Due.Opening }
    @Volatile private var visit = Visit(Draws.Newest)

    // A conversation another app opened (a share, an sms: link, the dialer's Message), as the list shows it: not read by being on screen until the person
    // touches or types in it, or asks for it by name, as any app or web page can open one. It goes with the visit: over once that is left ([close]).
    @Volatile private var hold: String? = null

    /**
     * [id] opens on screen: a new visit, [atMessage] when at one of its messages (a search result), whose place is still to be found. A hold is
     * for the conversation it was set for, under whichever id that now opens: its own, or the merge it became part of.
     */
    fun open(id: String, atMessage: Boolean = false): Visit {
        val opened = Visit(if (atMessage) Draws.Finding else Draws.Newest)
        visible = id
        visit = opened
        hold = id.takeIf(::holdsPartOf)
        return opened
    }

    /** [id] left the screen; true when it was the one open. [goesOn]: the visit does not end, as its screen is about to be made again, for it or the merge it became. */
    fun close(id: String, goesOn: Boolean = false): Boolean {
        if (visible != id) return false
        visible = null
        if (!goesOn && hold == id) hold = null
        return true
    }

    /** [id] has no message left to find: its thread draws its newest, unless a window is over it. */
    fun found(id: String) { if (visible == id && visit.draws == Draws.Finding) visit.draws = Draws.Newest }

    /** A window of older history covers the open thread: nothing in it is read automatically until [windowClosed]. */
    fun windowOpened() { visit.draws = Draws.Window }

    /** The window over the open thread is gone: it draws its newest messages again. */
    fun windowClosed() { if (visit.draws == Draws.Window) visit.draws = Draws.Newest }

    /** The opening of [visit] makes its read now, or is held back ([owe]). Until then none is owed, as this one takes in whatever came first. */
    fun openingReads(visit: Visit) { if (visit.due == Due.Opening) visit.due = Due.None }

    /** Older history alone held back a read of [id]: the visit owes it. One another app's link holds is made when that ends ([touched]). */
    fun owe(id: String) { if (visible == id && !holds(id) && visit.due == Due.None) visit.due = Due.Owed }

    /** [id] is read, so nothing is owed. */
    fun readMade(id: String) { if (visible == id && visit.due == Due.Owed) visit.due = Due.None }

    /** Whether what is open on screen in front owes a read that older history no longer holds back. */
    fun readDue() = foreground && !returning && visible != null && visit.due == Due.Owed && visit.draws == Draws.Newest

    /** The app came to the front, or went behind. Come back, it reads what is open once [returnReads] says so, and nothing owed is read beside that. */
    fun setForeground(value: Boolean) { foreground = value; returning = value }

    /** The return to the front makes its read now, which takes in one owed. */
    fun returnReads() { returning = false }

    /** [id] is about to open, or is open, at another app's asking: it is not read automatically until [touched]. Set before the screen opens it. */
    fun hold(id: String) { hold = id }

    /** Whether [id] is held by another app's link. */
    fun holds(id: String) = hold == id

    // Whether what is held is [id], a member of it, or the merge it is in: one conversation, under the id it had before a merge changed.
    private fun holdsPartOf(id: String) = hold?.let { it == id || it in membersOf(id) || id in membersOf(it) } == true

    /** The person touched or typed in [id], or asked for it by name; true when that ended its hold. */
    fun touched(id: String): Boolean {
        if (!holdsPartOf(id)) return false
        hold = null
        return true
    }

    /** Whether [id] is the one open on screen with the app in front. */
    fun inFront(id: String) = foreground && visible == id

    /** Whether the provider conversation [chatId] is behind what is open on screen with the app in front. */
    fun onScreen(chatId: String) = foreground && visible?.let { chatId in membersOf(it) } == true

    /** What is open on screen with the app in front, as long as [wanted] still holds; null otherwise. */
    fun inFrontWhile(wanted: () -> Boolean): String? = visible?.takeIf { foreground && wanted() }

    /** Whether the person is still on the visit to [open] that is on screen now: asked again right before an automatic read leaves. */
    fun stillLooking(open: String): () -> Boolean {
        val decided = visit
        return { foreground && visible == open && visit === decided }
    }

    /** Whether opening [id] shows it read on the phone at once, before its page has come and the service is told. */
    fun readsEarly(id: String) = inFront(id) && !heldBack(id, explicit = false)

    /**
     * Whether a read of [id] is held back by another app's link, or by older history drawn over it: an automatic one is; one asked for by name ([explicit])
     * never is.
     */
    fun heldBack(id: String, explicit: Boolean) = !explicit && (holds(id) || visible == id && visit.draws != Draws.Newest)

    /**
     * How many of [id]'s members an automatic read waits for, as their copies have not reached the server's newest: those older than the server's
     * ([stale]), and, open on screen, those with no copy yet whose thread shows none of their messages ([unheld]). Read sooner, the service would take
     * it as read up to the list's newest line, unseen. One asked for by name ([explicit]) waits for none.
     */
    fun waiting(id: String, explicit: Boolean, stale: (String) -> Boolean, unheld: () -> List<String>): Int =
        if (explicit) 0 else (membersOf(id).filter(stale) + if (id == visible) unheld() else emptyList()).distinct().size
}
