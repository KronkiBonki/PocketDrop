package app.pocketdrop.net

import org.json.JSONObject
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.InputStream
import java.io.OutputStream
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.concurrent.thread

/**
 * hello / auth / pairing against a fake PC that follows StreamProtocol.cs (one connection per test step).
 * The real PC is covered by EndToEndTest.
 */
class HandshakeTest {
    private val binding = "tls:" + "ab".repeat(32)

    /** What the fake PC knows and does. */
    private class FakePc(
        val code: String? = "483920",
        val version: Int = 2,
        val lieInAuth: Boolean = false,
    ) {
        val id = "pc-1"
        val paired = java.util.concurrent.ConcurrentHashMap<String, ByteArray>() // phone id -> secret
        val received = CopyOnWriteArrayList<String>() // message types from the phone

        fun serve(input: InputStream, output: OutputStream, binding: String) {
            var clientId: String? = null
            val challenge = "00112233445566778899aabbccddeeff"
            var pending: Spake2.Keys? = null
            while (true) {
                val msg = Frames.read(input) ?: return
                val type = msg.optString("type")
                received += type
                when (type) {
                    "hello" -> {
                        clientId = msg.optString("id")
                        val reply = JSONObject().put("type", "hello").put("v", version).put("name", "Test PC")
                        if (version >= 2) reply.put("id", id).put("challenge", challenge)
                        Frames.write(output, reply)
                    }
                    "auth" -> {
                        val secret = paired[msg.optString("id")]
                        if (secret == null) {
                            Frames.write(output, JSONObject().put("type", "auth_error").put("reason", "not_paired"))
                            continue
                        }
                        val proof = msg.optString("proof")
                        if (!Spake2.hexEquals(Spake2.authProof(secret, challenge, binding), proof)) {
                            Frames.write(output, JSONObject().put("type", "auth_error").put("reason", "bad_proof"))
                            return
                        }
                        val serverProof = if (lieInAuth) ByteArray(32)
                        else Spake2.authServerProof(secret, challenge, binding, proof)
                        Frames.write(output, JSONObject().put("type", "auth_ok").put("proof", Spake2.hex(serverProof)))
                    }
                    "pair_start" -> {
                        if (code == null) {
                            Frames.write(output, JSONObject().put("type", "pair_error").put("reason", "not_pairing"))
                            continue
                        }
                        val w = Spake2.passwordScalar(code)
                        val xMsg = Spake2.parseElement(msg.optString("x"))
                        val y = Spake2.randomScalar()
                        val yMsg = Spake2.serverMessage(y, w)
                        val keys = Spake2.deriveKeys(clientId!!, id, xMsg, yMsg, Spake2.serverSharedKey(y, w, xMsg), w, binding)
                        pending = keys
                        Frames.write(output, JSONObject().put("type", "pair_reply")
                            .put("y", Spake2.toHex(yMsg)).put("confirm", Spake2.hex(keys.serverConfirm)))
                    }
                    "pair_confirm" -> {
                        val keys = pending
                        if (keys == null || !Spake2.hexEquals(keys.clientConfirm, msg.optString("confirm"))) {
                            Frames.write(output, JSONObject().put("type", "pair_error").put("reason", "wrong_code"))
                            return
                        }
                        paired[clientId!!] = keys.secret
                        Frames.write(output, JSONObject().put("type", "paired").put("name", "Test PC"))
                    }
                }
            }
        }
    }

    private val server = ServerSocket(0)
    private val sockets = mutableListOf<Socket>()

    @After
    fun closeAll() {
        sockets.forEach { runCatching { it.close() } }
        server.close()
    }

    /** One connection to [pc]; the fake PC serves it on a background thread. */
    private fun connect(pc: FakePc): Connection {
        thread(isDaemon = true) {
            server.accept().use { s -> runCatching { pc.serve(s.getInputStream(), s.getOutputStream(), binding) } }
        }
        val socket = Socket("127.0.0.1", server.localPort).also { it.soTimeout = 10_000; sockets += it }
        return object : Connection {
            override val input: InputStream = socket.getInputStream().buffered()
            override val output: OutputStream = socket.getOutputStream().buffered()
            override val binding = this@HandshakeTest.binding
            override val fingerprint: String? = "ab".repeat(32)
            override fun close() = socket.close()
        }
    }

    @Test
    fun pairWithTheRightCodeThenLogIn() {
        val pc = FakePc()
        val secret = connect(pc).use { conn ->
            val client = SenderClient(conn, "Phone", "phone-1")
            val hello = client.hello()
            assertEquals("Test PC", hello.name)
            assertEquals("pc-1", hello.id)
            assertEquals(LoginResult.NotPaired, client.login(ByteArray(32)))
            val result = client.pair(" 483920 ")
            assertTrue(result is PairResult.Paired)
            (result as PairResult.Paired).secret
        }
        assertArrayEquals(pc.paired["phone-1"], secret)

        connect(pc).use { conn ->
            val client = SenderClient(conn, "Phone", "phone-1")
            client.hello()
            assertEquals(LoginResult.Ok, client.login(secret))
        }
    }

    @Test
    fun wrongCodeIsCaughtBeforeThePhoneSendsItsConfirm() {
        val pc = FakePc()
        connect(pc).use { conn ->
            val client = SenderClient(conn, "Phone", "phone-1")
            client.hello()
            assertEquals(PairResult.WrongCode, client.pair("111111"))
        }
        assertFalse(pc.received.contains("pair_confirm"))
        assertTrue(pc.paired.isEmpty())
    }

    @Test
    fun pcNotShowingACode() {
        connect(FakePc(code = null)).use { conn ->
            val client = SenderClient(conn, "Phone", "phone-1")
            client.hello()
            assertEquals(PairResult.NotPairing, client.pair("483920"))
        }
    }

    @Test
    fun aPcThatCannotProveTheSecretIsRefused() {
        val pc = FakePc(lieInAuth = true)
        pc.paired["phone-1"] = ByteArray(32) { 7 }
        connect(pc).use { conn ->
            val client = SenderClient(conn, "Phone", "phone-1")
            client.hello()
            assertThrows(PcNotTrustedException::class.java) { client.login(ByteArray(32) { 7 }) }
        }
    }

    @Test
    fun aSecretThePcDoesNotAcceptIsRefused() {
        val pc = FakePc()
        pc.paired["phone-1"] = ByteArray(32) { 1 }
        connect(pc).use { conn ->
            val client = SenderClient(conn, "Phone", "phone-1")
            client.hello()
            assertEquals(LoginResult.Refused, client.login(ByteArray(32) { 2 }))
        }
    }

    @Test
    fun oldPcIsReported() {
        connect(FakePc(version = 1)).use { conn ->
            assertThrows(PcTooOldException::class.java) { SenderClient(conn, "Phone", "phone-1").hello() }
        }
    }
}
