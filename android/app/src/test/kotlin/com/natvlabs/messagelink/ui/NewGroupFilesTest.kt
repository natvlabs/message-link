package com.natvlabs.messagelink.ui

import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.protocol.GroupOptions
import com.natvlabs.messagelink.protocol.WireJson
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** What New group says, before the group is made, of shared files that can't go to it. */
class NewGroupFilesTest {
    private val most = 25L * 1024 * 1024
    private fun file(length: Long, type: String = "video/mp4") = OutgoingFile("name", type, ByteArray(0), length = length)
    private fun said(vararg files: OutgoingFile) = cannotGo(InboxStore.Shared("", files.toList(), null), "Messenger", most)

    @Test
    fun saysOnlyWhatIsOverTheLimit() {
        assertNull("nothing shared", said())
        assertNull("the limit itself is taken", said(file(most), file(1)))
        assertEquals("This video is too large for Messenger, which takes files up to 25 MB.", said(file(most + 1)))
        assertEquals("This photo is too large for Messenger, which takes files up to 25 MB.", said(file(most + 1, "image/jpeg")))
        assertEquals("This file is too large for Messenger, which takes files up to 25 MB.", said(file(most + 1, "application/pdf")))
        assertEquals("1 of these 3 files is too large for Messenger, which takes files up to 25 MB.", said(file(1), file(most + 1), file(most)))
        assertEquals("2 of these 3 files are too large for Messenger, which takes files up to 25 MB.", said(file(most + 9), file(most + 1), file(most)))
        assertEquals("These files are too large for Messenger, which takes files up to 25 MB.", said(file(most + 9), file(most + 1)))
    }

    /** A file over the phone's own limit never reaches the form's list: the reason it was left out is said instead, whatever the server says of sizes. */
    @Test
    fun saysWhatThePhoneLeftOut() {
        val left = "clip.mp4 is too large to send from here."
        assertEquals(left, cannotGo(InboxStore.Shared("Look at this", listOf(file(1, "image/jpeg")), left), "Messenger", null))
        assertEquals("named, so it is not taken for the one left out", "$left\nname is too large for Messenger, which takes files up to 25 MB.",
            cannotGo(InboxStore.Shared("", listOf(file(most + 1)), left), "Messenger", most))
    }

    /** A server from before it said so: nothing is known, so nothing is said. One that does is read by an older phone, which skips what it does not know. */
    @Test
    fun saysNothingWhenTheServerDoesNot() {
        val older = WireJson.decodeFromString(GroupOptions.serializer(), """{"allowed":true,"reason":"","maximum":50}""")
        assertNull(cannotGo(InboxStore.Shared("", listOf(file(Long.MAX_VALUE)), null), "Messenger", older.fileBytesMaximum))
        val newer = WireJson.decodeFromString(GroupOptions.serializer(), """{"allowed":true,"reason":"","fileBytesMaximum":26214400,"laterStill":{"a":1}}""")
        assertEquals(most, newer.fileBytesMaximum)
    }
}
