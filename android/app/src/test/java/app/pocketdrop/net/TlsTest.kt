package app.pocketdrop.net

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class TlsTest {
    @Test
    fun fingerprintIsSha256OfTheCertificateInHex() {
        // SHA-256("abc"), the standard test vector.
        assertEquals(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            Tls.fingerprintOf("abc".toByteArray()),
        )
        assertEquals("tls:ab12", Tls.binding("ab12"))
    }

    @Test
    fun pinAcceptsTheSameCertificateAndRefusesAnother() {
        Tls.checkPin("ab12", null) // not paired yet: anything goes
        Tls.checkPin("ab12", "ab12")
        Tls.checkPin("ab12", "AB12")
        assertThrows(PcIdentityChangedException::class.java) { Tls.checkPin("ab12", "cd34") }
    }
}
