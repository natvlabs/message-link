package com.natvlabs.messagelink.protocol

import kotlinx.serialization.KSerializer
import kotlinx.serialization.SerializationException
import kotlinx.serialization.descriptors.PrimitiveKind
import kotlinx.serialization.descriptors.PrimitiveSerialDescriptor
import kotlinx.serialization.descriptors.SerialDescriptor
import kotlinx.serialization.encoding.Decoder
import kotlinx.serialization.encoding.Encoder
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNamingStrategy
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.longOrNull
import kotlinx.serialization.json.put
import java.time.Instant
import java.time.OffsetDateTime
import java.time.ZoneOffset

// The protocol's wire, as src/MessageLink.Protocol speaks it (ProtocolJson.cs, Frames.cs): one JSON object per WebSocket text frame,
// its "t" naming the kind; camelCase names, enums as camelCase strings, null members left out, unknown members ignored.

/**
 * The protocol this phone speaks.
 * 39: a create-only state.put write may carry if: neverHeld, which holds only where the server never kept the row; the phone sends none
 * (a PC moving its old preference files does), so nothing here changes.
 * 40: media.read can preload a generated Messenger picture without refreshing the link card.
 * 41: automatic Google Voice missed call and voicemail links.
 */
const val PROTOCOL = 41
/** Older servers can remove a generated Messenger link card when its picture fails to load. */
const val MEDIA_PREFETCH = 40
/** The oldest server the phone accepts, the first public release's (0.1.514). An older one is refused at its hello, so nothing here keeps a path for it. */
const val MIN_PROTOCOL = 38

/** What the client calls itself in its hello, so the server's logs can tell a phone from a PC. */
const val CLIENT = "android"

/**
 * The wire's JSON. A member a record gives a default may be missing, and reads as that default, as .NET reads a missing value; one the server
 * sends that this client does not know is skipped, and an enum word it does not know reads as the member's default rather than failing the frame.
 * Value members are always written, since the server reads a missing one as its default and that can change what is asked.
 */
val WireJson = Json {
    ignoreUnknownKeys = true
    explicitNulls = false
    encodeDefaults = true
    coerceInputValues = true
}

/**
 * The JSON of a shared row's value. Rows are written by the PC with .NET's default options (PrivateState.cs), not the wire's: PascalCase names and
 * nulls written out. The same records read both: names are matched with their first letter in capitals.
 */
@OptIn(kotlinx.serialization.ExperimentalSerializationApi::class)
val RowJson = Json {
    ignoreUnknownKeys = true
    explicitNulls = false
    encodeDefaults = true
    coerceInputValues = true
    namingStrategy = object : JsonNamingStrategy {
        override fun serialNameForJson(descriptor: SerialDescriptor, elementIndex: Int, serialName: String) =
            serialName.replaceFirstChar { it.uppercaseChar() }
    }
}

/** ISO-8601 with an offset, as .NET writes a DateTimeOffset ("2026-10-16T07:07:57.418+00:00", up to seven decimals). */
object InstantSerializer : KSerializer<Instant> {
    override val descriptor = PrimitiveSerialDescriptor("Instant", PrimitiveKind.STRING)
    override fun deserialize(decoder: Decoder): Instant = try {
        OffsetDateTime.parse(decoder.decodeString()).toInstant()
    } catch (e: java.time.format.DateTimeParseException) {
        throw SerializationException("Not a date: ${e.message}")
    }
    override fun serialize(encoder: Encoder, value: Instant) = encoder.encodeString(OffsetDateTime.ofInstant(value, ZoneOffset.UTC).toString())
}

/** An error the server answered with (ProtocolError.cs). [code] is one of the fixed words; [message] is the server's sentence and is never logged. */
@kotlinx.serialization.Serializable
data class ProtocolError(
    val code: String = "",
    val message: String = "",
    val transient: Boolean = false,
    val done: Boolean = false,
    val outcomeUnknown: Boolean = false,
) {
    /**
     * Whether this answer leaves a change's fate open, as the PC reads it (ProtocolClient.Outcome): said so, an internal failure, or a code this build does
     * not know (a newer server). Never when the server says it was done.
     */
    val uncertain: Boolean get() = !done && (outcomeUnknown || code == ErrorCodes.OutcomeUnknown || code == ErrorCodes.Internal || code !in ErrorCodes.Known)
}

object ErrorCodes {
    const val AccountFailed = "account_failed"
    const val Forbidden = "forbidden"
    const val NotSupported = "not_supported"
    const val OutcomeUnknown = "outcome_unknown"
    const val FirstMessageRequired = "first_message_required"
    const val ProtocolUnsupported = "protocol_unsupported"
    const val Unavailable = "unavailable"
    const val NotReady = "not_ready"
    const val Internal = "internal"
    const val InvalidRequest = "invalid_request"

    // Every code the PC knows (ProtocolErrors.IsKnown: its BackendFailure names and its own words); any other says nothing certain about a change.
    val Known = setOf("unavailable", "authentication_required", "forbidden", "unsupported", "rate_limited", "invalid_response", "server_error", "not_ready",
        "send_failed", OutcomeUnknown, FirstMessageRequired, NotSupported, "cancelled", AccountFailed, InvalidRequest, "unknown_method", ProtocolUnsupported, Internal)
}

/** The server refused a call. Whether the thing was done is the server's to say ([ProtocolError.outcomeUnknown], [ProtocolError.done]). */
class ServerRefused(val error: ProtocolError) : Exception("The server refused: ${error.code}")

/** The connection ended before the call's answer. For a change, whether it was made is unknown: it is asked about, never made again. */
open class ConnectionLost(message: String = "The connection to the server was lost.", cause: Throwable? = null) : java.io.IOException(message, cause)

/** The request was never handed to the connection (it had ended): nothing reached the server, so a change can be sent on the next one. */
class NotSent : ConnectionLost("The request could not be handed to the connection.")

/** One frame from the server. */
sealed interface Incoming {
    data class Hello(val protocol: Int, val app: String, val server: String?, val error: ProtocolError?) : Incoming {
        /** Whether this phone and that server share no protocol, whichever of them says so. */
        val refused get() = error != null || protocol !in MIN_PROTOCOL..PROTOCOL
    }
    data class Response(val id: String, val result: JsonElement?, val error: ProtocolError?) : Incoming
    /** [kind] is one of [EventKinds]; [seq] 0 is outside the host's sequence (typing, progress). */
    data class Event(val seq: Long, val epoch: String, val kind: String, val payload: JsonElement?) : Incoming
}

object EventKinds {
    const val Realtime = "realtime"
    const val Resync = "resync"
    const val State = "state"
    const val Account = "account"
    const val Progress = "progress"
    const val Typing = "typing"
    const val CaughtUp = "caughtUp"
    const val Shared = "shared"
    /** A change to the server's whole copy of one conversation ([HistoryChange]), just after the realtime event that caused it (protocol 24). */
    const val History = "history"
    /** A conversation's list row as the server keeps it now (HistoryRowChange, protocol 25): its last message from the server's copy. */
    const val Row = "row"
}

/**
 * What this phone runs, said in the hello for the server page's list of devices only ("Android 17", "Samsung SM-S948U"). Filled by the application at start;
 * the protocol code itself stays free of Android classes so its checks run on a plain JVM.
 */
object ClientDevice {
    @Volatile var os: String? = null
    @Volatile var osVersion: String? = null
    @Volatile var model: String? = null
}

object Frames {
    fun hello(app: String): String = buildJsonObject {
        put("t", "hello")
        put("protocol", PROTOCOL)
        put("minProtocol", MIN_PROTOCOL)
        put("app", app)
        put("client", CLIENT)
        ClientDevice.os?.let { put("os", it) }
        ClientDevice.osVersion?.let { put("osVersion", it) }
        ClientDevice.model?.let { put("model", it) }
    }.toString()

    fun request(id: String, method: String, params: JsonObject?): String = buildJsonObject {
        put("t", "req")
        put("id", id)
        put("method", method)
        if (params != null) put("params", params)
    }.toString()

    fun cancel(id: String): String = buildJsonObject {
        put("t", "cancel")
        put("id", id)
    }.toString()

    /** One frame, or null for one this client cannot read (a kind it does not know, or a frame without what its kind needs). */
    fun parse(text: String): Incoming? {
        val frame = try { WireJson.parseToJsonElement(text).jsonObject } catch (e: Exception) { return null }
        fun string(name: String) = (frame[name] as? JsonPrimitive)?.contentOrNull
        fun error(name: String) = frame[name]?.takeIf { it !is JsonNull }?.let {
            try { WireJson.decodeFromJsonElement<ProtocolError>(it) } catch (e: SerializationException) { ProtocolError(ErrorCodes.Internal) }
        }
        return when (string("t")) {
            "hello" -> Incoming.Hello((frame["protocol"] as? JsonPrimitive)?.intOrNull ?: 0, string("app") ?: "", string("server"), error("error"))
            "res" -> {
                val id = string("id") ?: return null
                val result = frame["result"]
                val error = error("error")
                if ((result == null) == (error == null)) return null
                Incoming.Response(id, result, error)
            }
            "event" -> {
                val seq = (frame["seq"] as? JsonPrimitive)?.longOrNull ?: return null
                Incoming.Event(seq, string("epoch") ?: return null, string("kind") ?: return null, frame["payload"]?.takeIf { it !is JsonNull })
            }
            else -> null
        }
    }
}

/** A JSON object of a record's members, for a request's params. */
inline fun <reified T> paramsOf(value: T): JsonObject = WireJson.encodeToJsonElement(kotlinx.serialization.serializer<T>(), value).jsonObject

/** The string a hello's error or a refusal carries, for a code word an account_failed error uses (the join words). */
fun ProtocolError.word(): String? = if (code == ErrorCodes.AccountFailed) message else null

internal fun JsonElement.stringOrNull(): String? = (this as? JsonPrimitive)?.contentOrNull

internal fun JsonObject.long(name: String): Long? = this[name]?.jsonPrimitive?.longOrNull
