package com.natvlabs.messagelink

import kotlinx.serialization.Serializable
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.Json

/**
 * A share still to be answered, as Android keeps it while the app is closed (MainActivity.onSaveInstanceState): its words and its files' [addresses], which
 * are read again when the app comes back. Never the files themselves: a share can hold 100 MB, and none of it goes to disk.
 */
@Serializable
data class KeptShare(
    val text: String,
    val addresses: List<String> = emptyList(),
    /** How many of its files were refused (ShareIntake), which the person may not have been told yet. */
    val refused: Int = 0,
    /** Those of [addresses] whose sender Android said could read them itself (ShareIntake), which it can't be asked again. */
    val vouched: List<String> = emptyList(),
    /** The conversation it was sent to; null when the person is still to be asked. */
    val to: String? = null,
    /** It waits for [to]'s composer ([WaitingShares]) and opens nothing: the person may have gone elsewhere since. */
    val placed: Boolean = false,
    /** The person was shown the question about it ([UnplacedShares.asked]). */
    val asked: Boolean = false,
    /** A group was asked for with it and may have been made, which a new run of the app remembers nowhere else. */
    val tried: Boolean = false,
    /** Its files were still being read as it came: once read it takes the place of one asked about and left, as it would have. */
    val coming: Boolean = false,
    /** [SharePort.serverTurn] as [to] was kept; null from before it was, when [to] may be on a server this phone has left. */
    val turn: Int? = null,
) {
    /** To be asked about again, taking no other's place: [to] was on a server this phone has left. A group asked for with it is still not made again. */
    fun withoutPlace() = if (to == null) this else copy(to = null, placed = false, coming = false, turn = null)
}

/** The shares Android kept, given back once: a change of theme makes the activity again, with the same saved state, while the store still holds them. */
class KeptShares {
    private var restored = false

    /** The shares in [saved] on the first call, whatever it holds; none after it. */
    fun restore(saved: String?): List<KeptShare> {
        if (restored) return emptyList()
        restored = true
        return decode(saved)
    }

    companion object {
        /** The most characters kept. Android ends an app whose saved state, the screens' included, comes to about 1 MB (TransactionTooLargeException). */
        const val MOST = 100_000

        private val json = Json { ignoreUnknownKeys = true }
        private val list = ListSerializer(KeptShare.serializer())

        /** Null for none. A share that would take it past [MOST] is left out whole, rather than come back without some of its files or words. */
        fun encode(shares: List<KeptShare>): String? {
            val fitting = ArrayList<String>()
            var length = 1
            for (share in shares) {
                val written = json.encodeToString(KeptShare.serializer(), share)
                if (length + written.length + 1 > MOST) continue
                fitting += written
                length += written.length + 1
            }
            return if (fitting.isEmpty()) null else fitting.joinToString(",", "[", "]")
        }

        /** What [encode] wrote; anything else is no shares. */
        fun decode(saved: String?): List<KeptShare> =
            saved?.let { runCatching { json.decodeFromString(list, it) }.getOrNull() }.orEmpty()
    }
}
