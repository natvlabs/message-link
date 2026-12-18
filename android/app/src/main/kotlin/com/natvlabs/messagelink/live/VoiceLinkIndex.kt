package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.Hex
import com.natvlabs.messagelink.protocol.Iso
import com.natvlabs.messagelink.protocol.RowJson
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonPrimitive
import java.io.ByteArrayOutputStream
import java.util.Base64
import java.util.zip.GZIPInputStream
import java.security.MessageDigest

@Serializable
data class VoiceReadPoint(val owner: String, val chat: String, val message: String, val at: Iso, val kind: String) {
    fun row() = ChatSummary(id = chat, accountId = chat.substringBeforeLast(':'), network = "Google Voice",
        lastActivity = at, unreadCount = 1, isCallHistory = true,
        preview = ChatMessage(id = message, chatId = chat, timestamp = at, callKind = kind))
}

/** The server has already ruled out ambiguous numbers across the entire inbox. */
@Serializable
data class VoiceLinkIndex(
    val enabled: List<String> = emptyList(),
    val targets: Map<String, String> = emptyMap(),
    val unread: List<VoiceReadPoint> = emptyList(),
) {
    companion object {
        private val digests = ThreadLocal.withInitial { MessageDigest.getInstance("SHA-256") }
        private const val HASH_CACHE_LIMIT = 4_096
        private val phoneHashes = object : LinkedHashMap<String, String>(256, 0.75f, true) {
            override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, String>?) = size > HASH_CACHE_LIMIT
        }

        internal fun callerHash(number: String): String {
            synchronized(phoneHashes) { phoneHashes[number] }?.let { return it }
            val hashed = Hex.upper(digests.get()!!.digest(number.toByteArray(Charsets.UTF_8)))
            synchronized(phoneHashes) { phoneHashes[number] = hashed }
            return hashed
        }

        fun decode(value: JsonElement): VoiceLinkIndex {
            if (value !is JsonPrimitive) return RowJson.decodeFromJsonElement(serializer(), value)
            val plain = ByteArrayOutputStream()
            GZIPInputStream(Base64.getDecoder().decode(value.content).inputStream()).use { gzip ->
                val buffer = ByteArray(8192)
                while (true) {
                    val count = gzip.read(buffer)
                    if (count < 0) break
                    require(plain.size() + count <= 32 * 1024 * 1024)
                    plain.write(buffer, 0, count)
                }
            }
            return RowJson.decodeFromString(serializer(), plain.toString("UTF-8"))
        }
    }

    internal val enabledSet by lazy { enabled.toHashSet() }
    private val callers by lazy { targets.entries.associate { it.value to it.key } }
    private val byConversation by lazy { unread.groupBy { it.owner } }
    fun points(id: String) = byConversation[id].orEmpty()
    fun caller(id: String) = callers[id]

    fun groups(chats: Map<String, ChatSummary>, manual: List<MergeRow>): List<MergeRow> {
        if (enabled.isEmpty() || targets.isEmpty()) return emptyList()
        val held = HashSet<String>()
        val takenVoice = HashSet<MergeEdits.VoicePersonKey>()
        for (merge in manual) {
            for (member in merge.members) {
                held += member.id
                MergeEdits.voicePersonKey(member)?.let { takenVoice += it }
            }
        }
        val byOwner = LinkedHashMap<String, MutableList<String>>()
        for (call in chats.values) {
            if (!call.isCallHistory || call.network != "Google Voice" || call.type != "single" || call.isSpam ||
                call.memberChatIds.isNotEmpty()) continue
            val preview = call.preview ?: continue
            if (preview.isOutgoing || preview.isHidden || preview.isDeleted || preview.id.isEmpty()) continue
            val kind = preview.callKind
            if (kind != "missed" && kind != "voicemail") continue
            if (call.id in held) continue
            val account = call.accountId
            if (!account.startsWith("gvoice:") || account.removePrefix("gvoice:") !in enabledSet ||
                !call.id.startsWith("$account:") || call.id.startsWith("$account:t.")) continue
            val person = call.participants.singleOrNull { it.isSelf != true } ?: continue
            val number = person.phone ?: continue
            if (!number.startsWith("+") || person.id != "$account:person:$number") continue
            val owner = targets[callerHash(number)] ?: continue
            if (owner !in held && (takenVoice.isEmpty() || MergeEdits.VoicePersonKey(account, listOf(person.id)) !in takenVoice))
                byOwner.getOrPut(owner) { mutableListOf() }.add(call.id)
        }
        for (point in unread) if (point.chat !in chats && point.chat !in held && point.owner !in held &&
            point.owner in callers && point.chat.split(':').getOrNull(1) in enabledSet)
            if (point.owner !in byOwner) byOwner[point.owner] = mutableListOf()
        return byOwner.mapNotNull { (id, calls) ->
            val text = chats[id]?.takeIf { it.network == "Google Messages" && it.type == "single" && !it.isSpam && !it.isReadOnly } ?: return@mapNotNull null
            MergeRow(id, text.title, listOf(text), voiceCalls = calls)
        }
    }
}
