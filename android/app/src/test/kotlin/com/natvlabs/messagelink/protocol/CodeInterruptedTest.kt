package com.natvlabs.messagelink.protocol

import com.natvlabs.messagelink.ui.join.JoinWords
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.io.File
import java.net.InetAddress
import java.nio.file.Files
import java.security.KeyStore
import java.security.MessageDigest
import java.util.Base64
import java.util.concurrent.TimeUnit
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket
import javax.net.ssl.SSLSocket

/**
 * Joining with a server's code when the server takes the code and the phone still doesn't join: the code is spent, so the phone says to scan a new one, and
 * never that it couldn't reach the server. Only a server that says its device list is full is said to be, and one that never answered the upgrade took no code.
 */
class CodeInterruptedTest {
    private enum class Ending { DropsBeforeHello, DropsAfterHello, QuietBeforeHello, QuietAfterHello, CannotSave, AnswersNonsense, IsFull, NeverUpgrades }

    @Test
    fun aCodeTakenWithoutJoiningAsksForANewCode() {
        val certificate = Certificate()
        // Each ending at once: the quiet ones run out the phone's own waits.
        runBlocking {
            (Ending.entries - Ending.IsFull - Ending.NeverUpgrades).map { ending ->
                async(Dispatchers.IO) {
                    UpgradingServer(certificate, ending).use { server ->
                        val failure = runCatching {
                            CodePairing.pair(ServerAddress("127.0.0.1", server.port), certificate.pin, "ABCDE-FGHJK", "Pixel 10", "0.1-test") { fail("kept a device") }
                        }.exceptionOrNull()!!
                        assertEquals("$ending", 1, server.upgrades)
                        for (byAddress in listOf(true, false)) {
                            val said = JoinWords.codeFailure(failure, byAddress)
                            assertEquals("$ending: $failure", "Message Link reached your server, but joining didn't finish. Show a new code on your server, then scan it again.", said)
                        }
                        assertTrue("$ending offers the spent code again", JoinWords.needsNewCode(failure))
                    }
                }
            }.awaitAll()
        }
    }

    @Test
    fun onlyAFullDeviceListIsSaidToBeFull() = runBlocking {
        val certificate = Certificate()
        UpgradingServer(certificate, Ending.IsFull).use { server ->
            val failure = runCatching { CodePairing.pair(ServerAddress("127.0.0.1", server.port), certificate.pin, "ABCDE-FGHJK", "Pixel 10", "0.1-test") { } }.exceptionOrNull()!!
            assertTrue("$failure", JoinWords.codeFailure(failure, byAddress = true).startsWith("Your server has reached its limit of devices."))
            assertTrue(JoinWords.needsNewCode(failure))
        }
    }

    @Test
    fun aServerThatNeverAnsweredTheUpgradeTookNoCode() {
        val certificate = Certificate()
        // Giving up closes the socket, whose own failure comes at the same moment: many at once, so either can come first.
        runBlocking {
            List(24) {
                async(Dispatchers.IO) {
                    UpgradingServer(certificate, Ending.NeverUpgrades).use { server ->
                        val failure = runCatching { CodePairing.pair(ServerAddress("127.0.0.1", server.port), certificate.pin, "ABCDE-FGHJK", "Pixel 10", "0.1-test") { } }.exceptionOrNull()!!
                        assertTrue("the code never went out", server.asked)
                        failure
                    }
                }
            }.awaitAll()
        }.let { failures ->
            val blamed = failures.count { JoinWords.needsNewCode(it) || !JoinWords.codeFailure(it, byAddress = true).startsWith("Message Link couldn't reach your server at its home address.") }
            assertEquals("said the code was spent", 0, blamed)
        }
    }

    @Test
    fun aServerThatNeverAnsweredKeepsItsOwnWords() = runBlocking {
        // Nothing listens: the code was never presented, so the address is what to check.
        val port = java.net.ServerSocket(0, 1, InetAddress.getByName("127.0.0.1")).use { it.localPort }
        val failure = runCatching { CodePairing.pair(ServerAddress("127.0.0.1", port), ByteArray(32), "ABCDE-FGHJK", "Pixel 10", "0.1-test") { } }.exceptionOrNull()!!
        assertTrue("$failure", JoinWords.codeFailure(failure, byAddress = true).startsWith("Message Link couldn't reach your server at its home address."))
        assertFalse("a code never presented was given up", JoinWords.needsNewCode(failure))
    }

    /** A certificate of its own, made by the JDK's keytool. */
    private class Certificate {
        private val store: KeyStore
        val context: SSLContext
        val pin: ByteArray

        init {
            val folder = Files.createTempDirectory("messages-upgrading").toFile()
            try {
                val file = File(folder, "server.p12")
                val made = ProcessBuilder(
                    File(System.getProperty("java.home"), "bin/keytool").path, "-genkeypair", "-keystore", file.path, "-storetype", "PKCS12", "-storepass", PASSWORD,
                    "-alias", "server", "-keyalg", "EC", "-groupname", "secp256r1", "-dname", "CN=upgrading",
                ).redirectErrorStream(true).start()
                made.inputStream.readBytes()
                check(made.waitFor(30, TimeUnit.SECONDS) && made.exitValue() == 0) { "keytool made no certificate" }
                store = KeyStore.getInstance("PKCS12").apply { file.inputStream().use { load(it, PASSWORD.toCharArray()) } }
            } finally {
                folder.deleteRecursively()
            }
            pin = MessageDigest.getInstance("SHA-256").digest(store.getCertificate("server").encoded)
            val keys = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).apply { init(store, PASSWORD.toCharArray()) }
            context = SSLContext.getInstance("TLS").apply { init(keys.keyManagers, null, null) }
        }
    }

    /** A server on 127.0.0.1 that takes the code by answering the upgrade, then ends the pairing as [ending] says. */
    private class UpgradingServer(certificate: Certificate, private val ending: Ending) : AutoCloseable {
        private val listener = certificate.context.serverSocketFactory.createServerSocket(0, 1, InetAddress.getByName("127.0.0.1")) as SSLServerSocket
        @Volatile private var phone: SSLSocket? = null
        @Volatile var upgrades = 0
            private set
        /** The request that carries the code was read. */
        @Volatile var asked = false
            private set
        val port: Int get() = listener.localPort

        init {
            Thread { runCatching { serve() } }.apply { isDaemon = true }.start()
        }

        private fun serve() = (listener.accept() as SSLSocket).use { socket ->
            phone = socket
            val input = socket.inputStream
            val output = socket.outputStream
            val head = StringBuilder()
            while (!head.endsWith("\r\n\r\n")) head.append(input.read().also { if (it < 0) return@use }.toChar())
            asked = true
            if (ending == Ending.NeverUpgrades) {
                while (input.read() >= 0) { }
                return@use
            }
            val key = Regex("Sec-WebSocket-Key: *(\\S+)", RegexOption.IGNORE_CASE).find(head)!!.groupValues[1]
            val accept = Base64.getEncoder().encodeToString(MessageDigest.getInstance("SHA-1").digest((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").toByteArray()))
            output.write("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: $accept\r\n\r\n".toByteArray())
            output.flush()
            upgrades++
            readFrame(input)
            if (ending == Ending.DropsBeforeHello) return@use
            if (ending != Ending.QuietBeforeHello) {
                writeFrame(output, """{"t":"hello","protocol":$PROTOCOL,"minProtocol":$MIN_PROTOCOL,"app":"9.9.9","server":"messages"}""")
                readFrame(input)
                when (ending) {
                    Ending.DropsAfterHello -> return@use
                    Ending.CannotSave -> writeFrame(output, """{"t":"res","id":"1","error":{"code":"server_error","message":"The server could not do that."}}""")
                    Ending.AnswersNonsense -> writeFrame(output, """{"t":"res","id":"1","result":{"odd":true}}""")
                    Ending.IsFull -> writeFrame(output, """{"t":"res","id":"1","error":{"code":"forbidden","message":"This server has as many devices as it keeps. Revoke one first."}}""")
                    else -> {}
                }
            }
            while (input.read() >= 0) { }
        }

        private fun writeFrame(output: java.io.OutputStream, text: String) {
            val bytes = text.toByteArray()
            val size = if (bytes.size < 126) byteArrayOf(bytes.size.toByte()) else byteArrayOf(126, (bytes.size shr 8).toByte(), bytes.size.toByte())
            output.write(byteArrayOf(0x81.toByte()) + size + bytes)
            output.flush()
        }

        // One of the phone's frames, read whole so that closing ends the connection rather than resetting it half read.
        private fun readFrame(input: java.io.InputStream) {
            input.read()
            val short = input.read() and 0x7f
            val length = if (short == 126) (input.read() shl 8) or input.read() else short
            input.readNBytes(4 + length)
        }

        override fun close() {
            listener.close()
            runCatching { phone?.close() }
        }
    }

    private companion object {
        const val PASSWORD = "invented"
    }
}
