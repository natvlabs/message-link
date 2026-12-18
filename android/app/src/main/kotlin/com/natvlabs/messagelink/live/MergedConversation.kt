package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.car.CarConversations
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import java.time.Instant

/**
 * A merged conversation as this device holds it: its members, which of them the device holds a row of and which are the merge's saved copies, its row
 * ([MergedRow]), its settings ([ConversationPreferences]) and what a read of it tells each member. The phone's list (RowDrawing), the phone's read
 * (LiveInbox.markReadNow), Drafts (through LiveInbox), the car (CarConversations, through OfflineInbox) and the notifications ask this, so none puts
 * a merge's members together its own way. Its rules are held to the harness's tables of cases (tests/MessageLink.ContractTests/Fixtures):
 * merge-read-cases.json for which members a read reaches and up to which message (MergedConversationTest; MergeReadChecks on the PC),
 * merged-row-cases.json for the row, and conversation-preferences-cases.json for the settings.
 */
class MergedConversation private constructor(
    /** The merge's own row: its id, title and settings, and its members as last seen. */
    val merge: MergeRow,
    /** Every member as the list shows it: each its row where the device holds one, otherwise the merge's saved copy, read and not marked. */
    val members: List<ChatSummary>,
    private val held: Set<String>,
    private val rows: Rows,
    private val unlisted: List<ChatSummary> = emptyList(),
) {
    /**
     * What a device's rows are: the whole list ([Whole], the phone's), or only its newest ([Newest], the inbox cache's head the car and notifications
     * read). A member the head does not hold may still be on the phone's list, so there its own mark as unread still marks the merge.
     */
    enum class Rows { Whole, Newest }

    /** Who reads: the phone on opening it, the phone's Mark as read, or the car's Mark as read. */
    enum class Reader { Opening, MarkAsRead, Car }

    /** A member a read tells, and the message it is read up to; null when it has none to be read up to. */
    class Read(val chat: ChatSummary, val upTo: ChatMessage?)

    val id: String get() = merge.id
    val ids: List<String> by lazy { members.map { it.id } }

    /** Whether the device holds [chatId]'s row; a member it does not is drawn from the merge's saved copy. */
    fun holds(chatId: String): Boolean = chatId in held

    /** Pinned, muted, archived, marked unread and its reminder at [now] (ConversationPreferences.ofMerge). */
    fun preferences(view: SharedView, now: Instant): ConversationPreferences.Shown =
        if (merge.voiceCalls != null) ConversationPreferences.of(members.first(), view, now)
        else ConversationPreferences.ofMerge(merge, if (rows == Rows.Whole) members.filter { holds(it.id) } else members, view, now)

    /** Its row (MergedRow), each member shown unread as [shown] says. */
    fun row(view: SharedView, now: Instant, shown: (ChatSummary) -> ShownUnread): MergedRow =
        MergedRow.of((members + unlisted).map { MergedRow.Member(it, shown(it), holds(it.id)) }, merge.markedUnread, preferences(view, now).markedUnread, settleCalls = merge.voiceCalls == null)

    /**
     * The members a read of it reaches, opened or marked read, on the phone or in the car: only those the device holds a row of, never one its service
     * files as spam (as the PC), and no call record this read settles (MergedRow.settled). Once the text members are read through their newest, an
     * older call record is not counted anywhere, and marking each on Google Voice one by one (hundreds, with the folded records) would change nothing
     * the person sees.
     */
    val toRead: List<ChatSummary> by lazy {
        val listed = members.filter { holds(it.id) }
        val through = if (merge.voiceCalls == null) MergedRow.readThrough(listed.map { it to 0 }) else null
        listed.filter { !it.isSpam && !MergedRow.settled(it, through) } + unlisted
    }

    /** Each member [toRead] reaches with the message [reader] reads it up to ([upTo]); [copyOf] gives the messages kept of a member, null for none. */
    fun reads(reader: Reader, copyOf: (String) -> List<ChatMessage>?): List<Read> = toRead.map { Read(it, upTo(it, copyOf(it.id), reader)) }

    /**
     * Same merge topology with each held member's current [ChatSummary] from [chats], returning this instance unchanged when no member object changed.
     */
    internal fun refreshed(chats: Map<String, ChatSummary>): MergedConversation {
        var changed = false
        val nextMembers = ArrayList<ChatSummary>(members.size)
        for (member in members) {
            val fresh = if (member.id in held) chats[member.id] ?: member else member
            if (fresh !== member) changed = true
            nextMembers.add(fresh)
        }
        if (!changed) return this
        val nextMerge = if (merge.voiceCalls != null && nextMembers.isNotEmpty() && merge.members.size == 1 && merge.members[0].id == nextMembers[0].id) {
            merge.copy(title = nextMembers[0].title, members = listOf(nextMembers[0]))
        } else merge
        return MergedConversation(nextMerge, nextMembers, held, rows, unlisted)
    }

    companion object {
        private class IndexedVoice(val order: Int, val chat: ChatSummary)

        /** [merge] over [chats], the rows the device holds by id. */
        fun of(merge: MergeRow, chats: Map<String, ChatSummary>, rows: Rows = Rows.Whole): MergedConversation =
            of(merge, chats, rows, voiceIndex = null)

        private fun of(
            merge: MergeRow,
            chats: Map<String, ChatSummary>,
            rows: Rows,
            voiceIndex: Map<MergeEdits.VoicePersonKey, List<IndexedVoice>>?,
        ): MergedConversation {
            val members = displayMembers(merge, chats, voiceIndex)
            return MergedConversation(merge, members, members.mapNotNullTo(HashSet()) { member -> member.id.takeIf { it in chats } }, rows)
        }

        /** Every merge [view] holds, over [chats]. */
        fun all(view: SharedView, chats: Map<String, ChatSummary>, rows: Rows = Rows.Whole): List<MergedConversation> {
            val manualMerges = view.merges
            val voiceIndex = if (manualMerges.any { m -> m.members.any { (chats[it.id] ?: it).network == "Google Voice" } }) {
                buildVoiceIndex(chats)
            } else null
            val manual = manualMerges.map { of(it, chats, rows, voiceIndex) }
            val links = view.links
            val autoGroups = links.groups(chats, manualMerges)
            if (autoGroups.isEmpty()) return manual
            val manualIds = manualMerges.flatMapTo(HashSet()) { m -> m.members.map { it.id } }
            val enabled = links.enabledSet
            val auto = autoGroups.map { group ->
                val members = displayMembers(group, chats, voiceIndex = null)
                val older = links.points(group.id).filter { it.chat !in chats &&
                    it.chat.split(':').getOrNull(1) in enabled && it.chat !in manualIds }
                MergedConversation(group, members, members.mapTo(HashSet()) { it.id }, rows, older.map { it.row() })
            }
            return manual + auto
        }

        /** The merge [chatId] names, or the first that shows it among its members; null when it is in none. */
        fun holding(chatId: String, view: SharedView, chats: Map<String, ChatSummary>, rows: Rows = Rows.Whole): MergedConversation? {
            val merges = all(view, chats, rows)
            return merges.firstOrNull { it.id == chatId } ?: merges.firstOrNull { chatId in it.ids }
        }

        /**
         * The message [chat] is read up to by [reader], from [copy], the messages kept of it (null for none), and its list line. A message still being
         * sent from here ("local:") has no id the service knows.
         * - The phone reads up to the newest message it holds, its own included; a call record its one record. With no copy kept, the list line.
         * - The phone's Mark as read, asked for by name, counts the list line beside the copy too, unless it is a stand-in (the service's own words).
         * - The car reads a member it keeps a copy of up to the newest message from someone else that the car would show (CarConversations.lines);
         *   one with none kept up to its list line, a stand-in included: the service knows the message a stand-in names (Instagram's read marker).
         */
        fun upTo(chat: ChatSummary, copy: List<ChatMessage>?, reader: Reader): ChatMessage? {
            val line = chat.preview
            if (reader == Reader.Car) {
                if (copy.isNullOrEmpty()) return line?.takeIf { !it.id.startsWith(LOCAL) }
                return CarConversations.lines(chat, copy).lastOrNull { !it.isOutgoing }
            }
            val listLine = listOfNotNull(line).filter { reader == Reader.MarkAsRead && !StandIns.isStandIn(it.id) }
            val held = line?.takeIf { MergeEdits.isCall(chat) }?.let { listOf(it) } ?: copy?.let { it + listLine } ?: listOfNotNull(line)
            return held.filter { !it.id.startsWith(LOCAL) }.maxWithOrNull(WholeHistory.order)
        }

        private const val LOCAL = "local:"

        private fun buildVoiceIndex(chats: Map<String, ChatSummary>): Map<MergeEdits.VoicePersonKey, List<IndexedVoice>> {
            val index = HashMap<MergeEdits.VoicePersonKey, MutableList<IndexedVoice>>()
            var order = 0
            for (candidate in chats.values) {
                val pos = order++
                if (candidate.isSpam) continue
                val key = MergeEdits.voicePersonKey(candidate) ?: continue
                index.getOrPut(key) { ArrayList() }.add(IndexedVoice(pos, candidate))
            }
            return index
        }

        /**
         * A merge's members as the PC's MergedConversations.Members has them: its named members, then every known one-to-one Google Voice conversation
         * of those same people (Voice keeps each call record as a conversation of its own). Only for showing and reading: the merge's row names its
         * members alone, and the folded ones are never written into it.
         */
        private fun displayMembers(
            merge: MergeRow,
            chats: Map<String, ChatSummary>,
            voiceIndex: Map<MergeEdits.VoicePersonKey, List<IndexedVoice>>?,
        ): List<ChatSummary> {
            val direct = merge.members.map { chats[it.id] ?: it.copy(unreadCount = 0, isMarkedUnread = false) }
            merge.voiceCalls?.let { calls ->
                return direct + calls.mapNotNull(chats::get).filter {
                    it.network == "Google Voice" && it.type == "single" && !it.isSpam && it.isCallHistory &&
                        (it.preview?.callKind == "missed" || it.preview?.callKind == "voicemail")
                }
            }
            val voice = direct.filter { it.network == "Google Voice" }
            if (voice.isEmpty()) return direct.distinctBy { it.id }
            val all = LinkedHashMap<String, ChatSummary>()
            direct.forEach { all[it.id] = it }
            if (voiceIndex != null) {
                val keys = voice.mapNotNullTo(LinkedHashSet()) { MergeEdits.voicePersonKey(it) }
                when (keys.size) {
                    0 -> {}
                    1 -> voiceIndex[keys.first()]?.forEach { all.putIfAbsent(it.chat.id, it.chat) }
                    else -> {
                        val matched = ArrayList<IndexedVoice>()
                        for (key in keys) voiceIndex[key]?.let { matched.addAll(it) }
                        matched.sortBy { it.order }
                        for (item in matched) all.putIfAbsent(item.chat.id, item.chat)
                    }
                }
            } else {
                for (candidate in chats.values) if (voice.any { MergeEdits.sameVoicePerson(it, candidate) }) all.putIfAbsent(candidate.id, candidate)
            }
            return all.values.toList()
        }
    }
}
