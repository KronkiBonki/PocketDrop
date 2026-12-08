package app.pocketdrop.net

import java.io.ByteArrayOutputStream
import java.io.IOException
import java.math.BigInteger
import java.security.MessageDigest
import java.security.SecureRandom
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * Pairing with a 6-digit code, without ever sending the code: SPAKE2 over the RFC 3526 2048-bit group.
 *
 * Both sides mix the code into a Diffie-Hellman exchange. They only end up with the same key when both used
 * the same code. Someone watching the connection learns nothing about the code, and each attempt lets an
 * attacker test only one guess, so the PC allows only a few attempts per code.
 *
 * Same math as Spake2.cs in the PC app and the web page (index.html); docs/PROTOCOL.md describes it.
 */
object Spake2 {
    const val LABEL = "PocketDrop-SPAKE2-v1"
    const val ELEMENT_SIZE = 256

    private val TWO: BigInteger = BigInteger.valueOf(2)

    val P = BigInteger(
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA051015728E5A8AACAA68FFFFFFFFFFFFFFFF",
        16,
    )
    val Q: BigInteger = P.subtract(BigInteger.ONE).shiftRight(1)
    val G: BigInteger = TWO
    val M: BigInteger = hashToGroup("M")
    val N: BigInteger = hashToGroup("N")

    private val random = SecureRandom()

    /** The result of one side of the exchange. */
    class Keys(val transcript: ByteArray, val serverConfirm: ByteArray, val clientConfirm: ByteArray, val secret: ByteArray)

    // ---- Encoding ------------------------------------------------------------------------

    /** 256-byte big-endian encoding. */
    fun toBytes(v: BigInteger): ByteArray {
        var raw = v.toByteArray()
        if (raw.size > 1 && raw[0] == 0.toByte()) raw = raw.copyOfRange(1, raw.size) // sign byte
        require(v.signum() >= 0 && raw.size <= ELEMENT_SIZE) { "Value out of range." }
        val result = ByteArray(ELEMENT_SIZE)
        System.arraycopy(raw, 0, result, ELEMENT_SIZE - raw.size, raw.size)
        return result
    }

    fun fromBytes(b: ByteArray): BigInteger = BigInteger(1, b)

    fun toHex(v: BigInteger): String = hex(toBytes(v))

    /** Parses a group element sent by the PC; throws if it is not a valid element. */
    fun parseElement(hexValue: String?): BigInteger {
        if (hexValue == null || hexValue.length != ELEMENT_SIZE * 2) throw IOException("Bad pairing message.")
        val v = fromBytes(unhex(hexValue) ?: throw IOException("Bad pairing message."))
        if (v <= BigInteger.ONE || v >= P.subtract(BigInteger.ONE) || v.modPow(Q, P) != BigInteger.ONE)
            throw IOException("Bad pairing message.")
        return v
    }

    // ---- Math -----------------------------------------------------------------------------

    private fun hashToGroup(name: String): BigInteger {
        val data = ByteArrayOutputStream()
        for (i in 0 until 9) data.write(sha256("$LABEL-$name-$i".toByteArray(Charsets.US_ASCII)))
        val v = fromBytes(data.toByteArray()).mod(P)
        return v.modPow(TWO, P)
    }

    fun passwordScalar(code: String): BigInteger =
        fromBytes(sha256("PocketDrop-code-v1:$code".toByteArray(Charsets.UTF_8))).mod(Q)

    /** A random secret exponent in [1, q). */
    fun randomScalar(): BigInteger {
        while (true) {
            val b = ByteArray(ELEMENT_SIZE + 8).also { random.nextBytes(it) }
            val v = fromBytes(b).mod(Q)
            if (v.signum() != 0) return v
        }
    }

    /** The phone's message: X = g^x · M^w. */
    fun clientMessage(x: BigInteger, w: BigInteger): BigInteger =
        G.modPow(x, P).multiply(M.modPow(w, P)).mod(P)

    /** The PC's message: Y = g^y · N^w (the phone only needs this for tests). */
    fun serverMessage(y: BigInteger, w: BigInteger): BigInteger =
        G.modPow(y, P).multiply(N.modPow(w, P)).mod(P)

    fun clientSharedKey(x: BigInteger, w: BigInteger, serverMessage: BigInteger): BigInteger =
        serverMessage.multiply(N.modPow(Q.subtract(w), P)).mod(P).modPow(x, P)

    fun serverSharedKey(y: BigInteger, w: BigInteger, clientMessage: BigInteger): BigInteger =
        clientMessage.multiply(M.modPow(Q.subtract(w), P)).mod(P).modPow(y, P)

    fun deriveKeys(
        clientId: String, serverId: String, clientMessage: BigInteger, serverMessage: BigInteger,
        k: BigInteger, w: BigInteger, binding: String,
    ): Keys {
        val ms = ByteArrayOutputStream()
        fun put(b: ByteArray) {
            val n = b.size
            ms.write(byteArrayOf((n ushr 24).toByte(), (n ushr 16).toByte(), (n ushr 8).toByte(), n.toByte()))
            ms.write(b)
        }
        put(LABEL.toByteArray(Charsets.US_ASCII))
        put(clientId.toByteArray(Charsets.UTF_8))
        put(serverId.toByteArray(Charsets.UTF_8))
        put(toBytes(clientMessage))
        put(toBytes(serverMessage))
        put(toBytes(k))
        put(toBytes(w))
        val tt = sha256(ms.toByteArray())

        val bind = binding.toByteArray(Charsets.UTF_8)
        return Keys(
            tt,
            hmac(hmac(tt, "server-confirm".toByteArray()), bind),
            hmac(hmac(tt, "client-confirm".toByteArray()), bind),
            hmac(tt, "pairing-secret".toByteArray()),
        )
    }

    // ---- After pairing: proving that both sides know the pairing secret ----------------------

    fun authProof(secret: ByteArray, challenge: String, binding: String): ByteArray =
        hmac(secret, "PocketDrop-auth-v1|$challenge|$binding".toByteArray(Charsets.UTF_8))

    fun authServerProof(secret: ByteArray, challenge: String, binding: String, clientProofHex: String): ByteArray =
        hmac(secret, "PocketDrop-auth-server-v1|$challenge|$binding|$clientProofHex".toByteArray(Charsets.UTF_8))

    /** Key for one browser session (only the web page uses it; here for the shared test values). */
    fun sessionKey(secret: ByteArray, clientNonce: ByteArray, serverNonce: ByteArray, deviceId: String): ByteArray =
        hmac(secret, "PocketDrop-session-v1|".toByteArray() + clientNonce + serverNonce + deviceId.toByteArray(Charsets.UTF_8))

    /** Constant-time comparison of [expected] with a hex string from the PC. */
    fun hexEquals(expected: ByteArray, givenHex: String?): Boolean {
        if (givenHex == null || givenHex.length != expected.size * 2) return false
        val given = unhex(givenHex) ?: return false
        return MessageDigest.isEqual(expected, given)
    }

    // ---- Helpers ----------------------------------------------------------------------------

    fun sha256(data: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(data)

    fun hmac(key: ByteArray, data: ByteArray): ByteArray =
        Mac.getInstance("HmacSHA256").run {
            init(SecretKeySpec(key, "HmacSHA256"))
            doFinal(data)
        }

    fun hex(b: ByteArray): String {
        val digits = "0123456789abcdef"
        val sb = StringBuilder(b.size * 2)
        for (x in b) {
            val v = x.toInt() and 0xff
            sb.append(digits[v ushr 4]).append(digits[v and 0x0f])
        }
        return sb.toString()
    }

    /** @return the bytes, or null if [s] is not valid hex. */
    fun unhex(s: String): ByteArray? {
        if (s.length % 2 != 0) return null
        val out = ByteArray(s.length / 2)
        for (i in out.indices) {
            val hi = Character.digit(s[2 * i], 16)
            val lo = Character.digit(s[2 * i + 1], 16)
            if (hi < 0 || lo < 0) return null
            out[i] = ((hi shl 4) or lo).toByte()
        }
        return out
    }
}
