package app.pocketdrop.net

import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

/** The PC showed a different certificate than the one saved when the phone was paired with it. */
class PcIdentityChangedException : IOException("This PC's identity changed. Pair it again.")

/**
 * Wi-Fi connections to the PC are TLS. The PC uses its own (self-signed) certificate, so there is no certificate
 * authority to ask. Instead:
 * - before pairing, any certificate is accepted and its fingerprint is mixed into the pairing (the "binding"),
 *   so someone in the middle with a different certificate makes the pairing fail;
 * - after pairing, the phone remembers the fingerprint and refuses any other certificate (pinning).
 */
object Tls {
    /** SHA-256 of the certificate (DER), lowercase hex. Same as Identity.FingerprintOf on the PC. */
    fun fingerprintOf(certDer: ByteArray): String = Spake2.hex(Spake2.sha256(certDer))

    /** The value both sides mix into the pairing and login proofs. Same as Identity.TlsBinding on the PC. */
    fun binding(fingerprint: String): String = "tls:$fingerprint"

    /** @throws PcIdentityChangedException if [pinned] is set and [actual] is different. */
    fun checkPin(actual: String, pinned: String?) {
        if (pinned != null && !actual.equals(pinned, ignoreCase = true)) throw PcIdentityChangedException()
    }

    /** Records the PC's certificate and, when [pinned] is set, accepts only that one. */
    private class PinningTrustManager(private val pinned: String?) : X509TrustManager {
        @Volatile var fingerprint: String? = null
        @Volatile var mismatch = false

        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            val cert = chain?.firstOrNull() ?: throw CertificateException("The PC sent no certificate.")
            val fp = fingerprintOf(cert.encoded)
            try {
                checkPin(fp, pinned)
            } catch (e: PcIdentityChangedException) {
                mismatch = true
                throw CertificateException(e.message)
            }
            fingerprint = fp
        }

        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) =
            throw CertificateException("Not used.")

        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }

    /** An open TLS socket and the PC's certificate fingerprint. */
    class Opened(val socket: SSLSocket, val fingerprint: String) {
        val binding get() = binding(fingerprint)
    }

    /**
     * Connects to the PC and does the TLS handshake. Blocking.
     * @param pinned the fingerprint saved when this PC was paired, or null if it is not paired yet.
     * @throws PcIdentityChangedException if the PC's certificate is not the pinned one.
     */
    fun connect(host: String, port: Int, pinned: String?, connectTimeoutMs: Int, readTimeoutMs: Int): Opened {
        val plain = Socket()
        try {
            plain.tcpNoDelay = true
            plain.sendBufferSize = 1 shl 20
            plain.connect(InetSocketAddress(host, port), connectTimeoutMs)
            plain.soTimeout = readTimeoutMs

            val trust = PinningTrustManager(pinned)
            val context = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trust), null) }
            val tls = context.socketFactory.createSocket(plain, host, port, true) as SSLSocket
            try {
                tls.startHandshake()
            } catch (e: IOException) {
                tls.close()
                if (trust.mismatch) throw PcIdentityChangedException()
                throw e
            }
            val fp = trust.fingerprint
            if (fp == null) {
                tls.close()
                throw IOException("TLS handshake did not check the PC's certificate.")
            }
            return Opened(tls, fp)
        } catch (e: Exception) {
            try { plain.close() } catch (_: Exception) {}
            throw e
        }
    }
}
