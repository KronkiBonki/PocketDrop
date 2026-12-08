package app.pocketdrop.net

import org.json.JSONArray
import org.json.JSONObject
import java.io.Closeable
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.util.UUID

/** Constants shared with the PC app. See docs/PROTOCOL.md. */
object PocketDrop {
    const val APP = "PocketDrop"
    const val PROTOCOL_VERSION = 2
    const val DISCOVERY_PORT = 45454
    const val TCP_PORT = 45455
    const val HTTP_PORT = 45456
    const val DISCOVERY_REQUEST = "POCKETDROP_DISCOVER_V1"
    val BLUETOOTH_UUID: UUID = UUID.fromString("7a1c3e52-5d0b-4b8e-9f43-2c6a0d1e8b71")
}

/** Length-prefixed (4-byte big-endian) UTF-8 JSON frames. */
object Frames {
    private const val MAX_FRAME = 1 shl 20

    fun write(out: OutputStream, message: JSONObject) {
        val body = message.toString().toByteArray(Charsets.UTF_8)
        val frame = ByteArray(4 + body.size)
        frame[0] = (body.size ushr 24).toByte()
        frame[1] = (body.size ushr 16).toByte()
        frame[2] = (body.size ushr 8).toByte()
        frame[3] = body.size.toByte()
        System.arraycopy(body, 0, frame, 4, body.size)
        out.write(frame)
        out.flush()
    }

    /** @return the next frame, or null if the PC closed the connection cleanly. */
    fun read(input: InputStream): JSONObject? {
        val data = DataInputStream(input)
        val first = data.read()
        if (first < 0) return null
        val length = (first shl 24) or (data.readUnsignedByte() shl 16) or
            (data.readUnsignedByte() shl 8) or data.readUnsignedByte()
        if (length <= 0 || length > MAX_FRAME) throw IOException("Bad frame length $length")
        val body = ByteArray(length)
        data.readFully(body)
        return JSONObject(String(body, Charsets.UTF_8))
    }
}

/** A connection to the PC: TCP socket or Bluetooth RFCOMM socket. */
interface Connection : Closeable {
    val input: InputStream
    val output: OutputStream

    /** Mixed into the pairing and login proofs: "tls:<PC certificate fingerprint>" (Wi-Fi) or "bluetooth". */
    val binding: String

    /** The PC's certificate fingerprint (Wi-Fi), or null (Bluetooth). */
    val fingerprint: String?
}

data class RemoteFolder(val name: String, val files: Int)

data class SendFile(val name: String, val size: Long, val modified: Long?)

/** A file the PC is sending to this phone, waiting on the PC until the phone fetches it. */
data class OutboxFile(val id: String, val name: String, val size: Long, val modified: Long?)

data class FolderChoice(val existing: Boolean, val name: String)

sealed interface SendResult {
    data class Done(val saved: Int, val folder: String) : SendResult
    /** reason: declined, busy, timeout, invalid, no_space */
    data class Rejected(val reason: String) : SendResult
}

sealed interface SendPhase {
    data object WaitingForAccept : SendPhase
    data class Sending(val folder: String) : SendPhase
}

/** The PC's answer to hello. [id] is stable per PC: pairings are saved under it. */
data class PcHello(val name: String, val id: String, val challenge: String)

/** The PC runs an older PocketDrop without pairing; it must be updated. */
class PcTooOldException : IOException("The PC app is too old. Update PocketDrop on the PC.")

/** The PC could not prove it knows the pairing secret: not the PC this phone paired with. */
class PcNotTrustedException : IOException("The PC could not prove it is the one this phone paired with.")

sealed interface LoginResult {
    data object Ok : LoginResult
    /** The PC does not know this phone (never paired, or removed on the PC). Pair again. */
    data object NotPaired : LoginResult
    /** The PC has a different secret for this phone. It hangs up: connect again and pair. */
    data object Refused : LoginResult
}

sealed interface PairResult {
    /** [secret] must be saved for this PC, together with the connection's fingerprint. */
    class Paired(val secret: ByteArray, val pcName: String) : PairResult
    data object WrongCode : PairResult
    /** The PC is not showing a code (press "Pair a phone" on the PC first) or the code expired. */
    data object NotPairing : PairResult
    /** Too many wrong attempts for this code: make a new one on the PC. */
    data object TooMany : PairResult
}

/**
 * Talks the stream protocol over a [Connection]. Blocking: call it from a background thread.
 * Closing the connection from another thread aborts any call in progress.
 *
 * Order: [hello], then [login] with a saved pairing secret or [pair] with the code shown on the PC,
 * then [listFolders] / [send].
 *
 * @param phoneId stable random id of this phone; the PC saves pairings under it.
 */
class SenderClient(private val conn: Connection, private val deviceName: String, private val phoneId: String) {
    private var pc: PcHello? = null

    fun hello(): PcHello {
        Frames.write(conn.output, JSONObject()
            .put("type", "hello")
            .put("v", PocketDrop.PROTOCOL_VERSION)
            .put("device", deviceName)
            .put("id", phoneId))
        val reply = expect("hello")
        val challenge = reply.optString("challenge")
        val id = reply.optString("id")
        if (reply.optInt("v", 1) < PocketDrop.PROTOCOL_VERSION || challenge.isEmpty() || id.isEmpty())
            throw PcTooOldException()
        return PcHello(reply.optString("name", "PC"), id, challenge).also { pc = it }
    }

    /** Logs in with the secret saved when this phone paired with the PC. */
    fun login(secret: ByteArray): LoginResult {
        val hello = pc ?: throw IllegalStateException("Call hello() first.")
        val proof = Spake2.hex(Spake2.authProof(secret, hello.challenge, conn.binding))
        Frames.write(conn.output, JSONObject().put("type", "auth").put("id", phoneId).put("proof", proof))
        val reply = Frames.read(conn.input) ?: throw EOFException("The PC closed the connection.")
        return when (reply.optString("type")) {
            "auth_ok" -> {
                val expected = Spake2.authServerProof(secret, hello.challenge, conn.binding, proof)
                if (!Spake2.hexEquals(expected, reply.optString("proof"))) throw PcNotTrustedException()
                LoginResult.Ok
            }
            "auth_error" -> when (reply.optString("reason")) {
                "not_paired" -> LoginResult.NotPaired
                "bad_proof" -> LoginResult.Refused
                else -> throw IOException("Login failed: ${reply.optString("reason")}")
            }
            else -> throw IOException("Unexpected reply: ${reply.optString("type")}")
        }
    }

    /** Pairs with the 6-digit [code] the PC shows. After WrongCode the PC hangs up: connect again to retry. */
    fun pair(code: String): PairResult {
        val hello = pc ?: throw IllegalStateException("Call hello() first.")
        val w = Spake2.passwordScalar(code.trim())
        val x = Spake2.randomScalar()
        val xMsg = Spake2.clientMessage(x, w)
        Frames.write(conn.output, JSONObject().put("type", "pair_start").put("x", Spake2.toHex(xMsg)))

        val reply = Frames.read(conn.input) ?: throw EOFException("The PC closed the connection.")
        when (reply.optString("type")) {
            "pair_reply" -> Unit
            "pair_error" -> return when (reply.optString("reason")) {
                "not_pairing" -> PairResult.NotPairing
                "too_many" -> PairResult.TooMany
                else -> throw IOException("Pairing failed: ${reply.optString("reason")}")
            }
            else -> throw IOException("Unexpected reply: ${reply.optString("type")}")
        }
        val yMsg = Spake2.parseElement(reply.optString("y"))
        val k = Spake2.clientSharedKey(x, w, yMsg)
        val keys = Spake2.deriveKeys(phoneId, hello.id, xMsg, yMsg, k, w, conn.binding)

        // A different code (or someone in the middle) gives a different confirm. Don't send ours then.
        if (!Spake2.hexEquals(keys.serverConfirm, reply.optString("confirm"))) return PairResult.WrongCode

        Frames.write(conn.output, JSONObject().put("type", "pair_confirm").put("confirm", Spake2.hex(keys.clientConfirm)))
        val done = Frames.read(conn.input) ?: throw EOFException("The PC closed the connection.")
        return when (done.optString("type")) {
            "paired" -> PairResult.Paired(keys.secret, done.optString("name", hello.name))
            "pair_error" -> PairResult.WrongCode
            else -> throw IOException("Unexpected reply: ${done.optString("type")}")
        }
    }

    // ---- Files the PC is sending to this phone (after login) ----

    /** What the PC has waiting for this phone. */
    fun outbox(): List<OutboxFile> {
        Frames.write(conn.output, JSONObject().put("type", "outbox"))
        val arr = expect("outbox").optJSONArray("files") ?: JSONArray()
        return (0 until arr.length()).map {
            val o = arr.getJSONObject(it)
            OutboxFile(o.getString("id"), o.getString("name"), o.optLong("size"),
                o.optLong("modified").takeIf { m -> m > 0 })
        }
    }

    /**
     * Downloads one file into [sink], starting at byte [offset] (to continue an interrupted download).
     * @return false if the file is no longer on the PC (deleted, or fetched meanwhile).
     */
    fun get(file: OutboxFile, offset: Long, sink: OutputStream, onProgress: (received: Long) -> Unit): Boolean {
        Frames.write(conn.output, JSONObject().put("type", "get").put("id", file.id).put("offset", offset))
        val head = Frames.read(conn.input) ?: throw EOFException("The PC closed the connection.")
        when (head.optString("type")) {
            "file" -> Unit
            "get_error" -> if (head.optString("reason") == "not_found") return false
                else throw IOException("Download refused: ${head.optString("reason")}")
            else -> throw IOException("Unexpected reply: ${head.optString("type")}")
        }
        val size = head.optLong("size", -1)
        if (size < offset || head.optLong("offset", -1) != offset) throw IOException("Bad download header.")
        val buffer = ByteArray(256 * 1024)
        var received = offset
        while (received < size) {
            val read = conn.input.read(buffer, 0, minOf(buffer.size.toLong(), size - received).toInt())
            if (read < 0) throw EOFException("The PC closed the connection.")
            sink.write(buffer, 0, read)
            received += read
            onProgress(received)
        }
        return true
    }

    /** The file is saved on the phone: the PC takes it off the list. */
    fun got(file: OutboxFile) {
        Frames.write(conn.output, JSONObject().put("type", "got").put("id", file.id))
        expect("got_ok")
    }

    fun listFolders(): List<RemoteFolder> {
        Frames.write(conn.output, JSONObject().put("type", "list_folders"))
        val reply = expect("folders")
        val arr = reply.optJSONArray("folders") ?: JSONArray()
        return (0 until arr.length()).map {
            val o = arr.getJSONObject(it)
            RemoteFolder(o.getString("name"), o.optInt("files"))
        }
    }

    fun send(
        folder: FolderChoice,
        files: List<SendFile>,
        open: (index: Int) -> InputStream,
        onPhase: (SendPhase) -> Unit,
        onProgress: (sentBytes: Long, fileIndex: Int) -> Unit,
    ): SendResult {
        val list = JSONArray()
        files.forEach { f ->
            val o = JSONObject().put("name", f.name).put("size", f.size)
            if (f.modified != null && f.modified > 0) o.put("modified", f.modified)
            list.put(o)
        }
        Frames.write(conn.output, JSONObject()
            .put("type", "offer")
            .put("device", deviceName)
            .put("folder", JSONObject()
                .put("mode", if (folder.existing) "existing" else "new")
                .put("name", folder.name))
            .put("files", list))

        onPhase(SendPhase.WaitingForAccept)
        val answer = Frames.read(conn.input) ?: throw EOFException("The PC closed the connection.")
        when (answer.optString("type")) {
            "accept" -> Unit
            "reject" -> return SendResult.Rejected(answer.optString("reason", "declined"))
            else -> throw IOException("Unexpected reply: ${answer.optString("type")}")
        }
        val folderName = answer.optString("folder", folder.name)
        onPhase(SendPhase.Sending(folderName))

        val buffer = ByteArray(256 * 1024)
        var sent = 0L
        files.forEachIndexed { index, file ->
            onProgress(sent, index)
            open(index).use { input ->
                var remaining = file.size
                while (remaining > 0) {
                    val read = input.read(buffer, 0, minOf(buffer.size.toLong(), remaining).toInt())
                    if (read < 0) throw IOException("\"${file.name}\" is shorter than expected.")
                    conn.output.write(buffer, 0, read)
                    remaining -= read
                    sent += read
                    onProgress(sent, index)
                }
            }
        }
        conn.output.flush()

        val done = expect("done")
        return SendResult.Done(done.optInt("saved", files.size), done.optString("folder", folderName))
    }

    private fun expect(type: String): JSONObject {
        val msg = Frames.read(conn.input) ?: throw EOFException("The PC closed the connection.")
        if (msg.optString("type") != type) throw IOException("Expected $type, got ${msg.optString("type")}")
        return msg
    }
}
