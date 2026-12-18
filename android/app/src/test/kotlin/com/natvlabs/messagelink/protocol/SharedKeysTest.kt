package com.natvlabs.messagelink.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertSame
import org.junit.Test
import java.security.MessageDigest

/** The keys the PC reads (ProtocolMethods.SharedState.cs) come out the same as the byte-at-a-time hex they were made with, kept or not. */
class SharedKeysTest {
    private fun formatted(bytes: ByteArray, upper: Boolean) = bytes.joinToString("") { (if (upper) "%02X" else "%02x").format(it) }

    @Test
    fun hexIsTheFormattersHex() {
        val random = java.util.Random(7)
        for (size in listOf(0, 1, 16, 32, 33)) repeat(50) {
            val bytes = ByteArray(size).also(random::nextBytes)
            assertEquals(formatted(bytes, true), Hex.upper(bytes))
            assertEquals(formatted(bytes, false), Hex.lower(bytes))
        }
    }

    @Test
    fun keysAreTheDigestsAndKeptPerProfile() {
        fun made(profile: String, category: String, id: String) =
            "$category:" + formatted(MessageDigest.getInstance("SHA-256").digest("$profile\n$id".toByteArray(Charsets.UTF_8)), true)
        val profile = SharedKeys.profileOf("sample:local-key")!!
        assertEquals(formatted(MessageDigest.getInstance("SHA-256").digest("desktop:127.0.0.1:23373\nsample:local-key".toByteArray()), true), profile)
        for (id in listOf("messenger:sam", "google-direct:maya", "é ✓ 🎂")) repeat(2) {
            assertEquals(made(profile, SharedKeys.ChatPreference.category, id), SharedKeys.ChatPreference.keyOf(profile, id))
            assertEquals(made(profile, SharedKeys.Draft.category, id), SharedKeys.Draft.keyOf(profile, id))
        }
        assertNotEquals(SharedKeys.Draft.keyOf(profile, "messenger:sam"), SharedKeys.Draft.keyOf(profile + "\nowner:x", "messenger:sam"))
        // A large inbox (~5,000 conversations) stays memoized without LRU eviction.
        val first = SharedKeys.keyOf("p-large", SharedKeys.ChatPreference.category, "chat0")
        repeat(5_000) { SharedKeys.keyOf("p-large", SharedKeys.ChatPreference.category, "chat$it") }
        assertSame(first, SharedKeys.keyOf("p-large", SharedKeys.ChatPreference.category, "chat0"))
        // Past what is kept (> 16,000), keys are still right.
        repeat(16_100) { SharedKeys.keyOf("p-evict", SharedKeys.Snooze.category, "chat$it") }
        assertEquals(made("p-evict", SharedKeys.Snooze.category, "chat1"), SharedKeys.keyOf("p-evict", SharedKeys.Snooze.category, "chat1"))
    }
}
