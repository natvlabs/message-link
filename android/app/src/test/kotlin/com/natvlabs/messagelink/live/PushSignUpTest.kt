package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.Connection
import com.natvlabs.messagelink.protocol.ErrorCodes
import com.natvlabs.messagelink.protocol.EventKinds
import com.natvlabs.messagelink.protocol.EventsSubscribed
import com.natvlabs.messagelink.protocol.HostState
import com.natvlabs.messagelink.protocol.InProcessPeer
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.PROTOCOL
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.PushApp
import com.natvlabs.messagelink.protocol.PushOffer
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Test

/**
 * What the server is told of this phone's push address when something changes while it is being told (LiveInbox over PushRegistration): a whole inbox
 * against a made-up server in this process, which answers the feed and the pushes and declines the rest.
 */
class PushSignUpTest {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    @After
    fun stop() = scope.cancel()

    private class Server(scope: CoroutineScope) : InboxServer {
        /** The Firebase project the server's files name now. */
        @Volatile var project = "first"
        /** Each token the phone registered, in order. */
        val registered = Channel<String>(Channel.UNLIMITED)
        private val answers = CoroutineScope(scope.coroutineContext + Dispatchers.Default.limitedParallelism(1))
        private lateinit var deliver: (String) -> Unit
        private var seq = 0L

        override suspend fun connect(app: String) = Connection.inProcess(app) { deliver, _ ->
            this.deliver = deliver
            object : InProcessPeer {
                override fun receive(text: String) { answers.launch { take(WireJson.parseToJsonElement(text).jsonObject) } }
                override fun close() {}
            }
        }

        /** The server's files were replaced by [next]'s: every open phone is told. */
        fun replaceFiles(next: String) {
            project = next
            answers.launch { event(EventKinds.Account, buildJsonObject { put("name", "push") }) }
        }

        private fun event(kind: String, payload: JsonElement) =
            deliver(buildJsonObject { put("t", "event"); put("seq", ++seq); put("epoch", "run"); put("kind", kind); put("payload", payload) }.toString())

        private fun JsonObject.word(name: String) = (get(name) as? JsonPrimitive)?.contentOrNull.orEmpty()

        private fun take(frame: JsonObject) {
            if (frame.word("t") == "hello") return deliver(buildJsonObject { put("t", "hello"); put("protocol", PROTOCOL); put("app", "check"); put("server", "Check") }.toString())
            val result: JsonElement? = when (frame.word("method")) {
                Methods.EventsSubscribe -> WireJson.encodeToJsonElement(EventsSubscribed.serializer(), EventsSubscribed("run", seq, true))
                Methods.PushOffer -> WireJson.encodeToJsonElement(PushOffer.serializer(), PushOffer(true, project, "0", "made-up", listOf(PushApp(PACKAGE, "made-up"))))
                Methods.PushRegister -> { registered.trySend(frame["params"]!!.jsonObject.word("token")); JsonObject(emptyMap()) }
                else -> null
            }
            deliver(buildJsonObject {
                put("t", "res"); put("id", frame.word("id"))
                if (result != null) put("result", result)
                else put("error", WireJson.encodeToJsonElement(ProtocolError.serializer(), ProtocolError(ErrorCodes.NotSupported, "Not here.")))
            }.toString())
            if (frame.word("method") == Methods.EventsSubscribe) event(EventKinds.State, WireJson.encodeToJsonElement(HostState.serializer(), HostState()))
        }
    }

    /** Firebase on the phone: the first token asked for is held until [release]; a token is [generation] and its project's. */
    private class Phone : PushAddress {
        @Volatile var generation = "a"
        val asked = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        private val changes = Channel<CompletableDeferred<Unit>>(Channel.UNLIMITED)
        override val packageName = PACKAGE
        override fun publicKey() = ByteArray(65)
        override fun auth() = ByteArray(16)
        override suspend fun tokenFor(offer: PushOffer): String {
            val token = "$generation of ${offer.projectId}"
            if (asked.complete(Unit)) release.await()
            return token
        }
        override val tokenChanges = flow { for (taken in changes) { emit(Unit); taken.complete(Unit) } }

        /** Firebase made a new token, and the inbox has been told. */
        suspend fun renew() {
            generation = "b"
            CompletableDeferred<Unit>().also { changes.send(it) }.await()
        }
    }

    @Test
    fun filesReplacedWhileThePhoneSignsUpAreSignedUpForNext() = runBlocking {
        val server = Server(scope)
        val phone = Phone()
        val told = CompletableDeferred<Unit>()
        val inbox = LiveInbox(scope, server, "0.1-test", pushes = phone, log = { if (it == "live push changed") told.complete(Unit) })
        inbox.start()
        withTimeout(10_000) {
            phone.asked.await()
            server.replaceFiles("second")
            told.await()
            phone.release.complete(Unit)
            assertEquals("a of first", server.registered.receive())
            assertEquals("a of second", server.registered.receive())
        }
        inbox.close()
    }

    @Test
    fun aTokenChangedWhileThePhoneSignsUpIsRegisteredNext() = runBlocking {
        val server = Server(scope)
        val phone = Phone()
        val inbox = LiveInbox(scope, server, "0.1-test", pushes = phone)
        inbox.start()
        withTimeout(10_000) {
            phone.asked.await()
            phone.renew()
            phone.release.complete(Unit)
            assertEquals("a of first", server.registered.receive())
            assertEquals("b of first", server.registered.receive())
        }
        inbox.close()
    }

    private companion object {
        const val PACKAGE = "com.natvlabs.messagelink.dev"
    }
}
