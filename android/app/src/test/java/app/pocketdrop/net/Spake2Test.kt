package app.pocketdrop.net

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException
import java.math.BigInteger

/** Same reference values as TransferTests.Spake2_matches_the_reference_values in the PC tests. */
class Spake2Test {
    @Test
    fun matchesTheReferenceValues() {
        val x = BigInteger("0e1efec2c532788712ac6dfa033a6630a5c2b2c710534840d1397054ad7a2d710ab3", 16)
        val y = BigInteger("01873379ba25551041ca49d5dea2d5e780fa6cd45248efc229d6a06b15d8f3e551019e", 16)
        val w = Spake2.passwordScalar("483920")
        assertTrue(Spake2.toHex(Spake2.M).startsWith("745e9a066783a4d1744da96f578d75cd"))
        assertTrue(Spake2.toHex(Spake2.N).startsWith("e952cca7a5b141d0998cc6d28fea17e2"))

        val xMsg = Spake2.clientMessage(x, w)
        val yMsg = Spake2.serverMessage(y, w)
        assertTrue(Spake2.toHex(xMsg).startsWith("8379f642c328b81511735487f88d59b7"))
        val kClient = Spake2.clientSharedKey(x, w, yMsg)
        assertEquals(kClient, Spake2.serverSharedKey(y, w, xMsg))

        val keys = Spake2.deriveKeys("phone-1", "pc-1", xMsg, yMsg, kClient, w, "web")
        assertEquals("207ced66d6ed12dc983f68dfa25085e4e2efb9ca9afa26f57da0b1d8a110cf7e", Spake2.hex(keys.transcript))
        assertEquals("1c1a9e2935afaa1696dab56bb55e85be5363e69b0d72b5013fbc43116dba26cf", Spake2.hex(keys.serverConfirm))
        assertEquals("7c7c94a1f9666b4132612db9acd69a7e4f87767900166bfe3ec60146eb1f4f4d", Spake2.hex(keys.clientConfirm))
        assertEquals("67bcac175fd6c0c8696ee50da700de3e9313f2b1b655496d28b6ab12c03aefa4", Spake2.hex(keys.secret))

        val challenge = "00112233445566778899aabbccddeeff"
        val proof = Spake2.hex(Spake2.authProof(keys.secret, challenge, "web"))
        assertEquals("8d8437afe092f0f35a3d8973ec2ee7b5739a8604fac04e2a42f5e73217d9f009", proof)
        assertEquals(
            "89d48d96da698d28740ac57c1cf811d6682e584d3ac10a188d5147d4ddb82c47",
            Spake2.hex(Spake2.authServerProof(keys.secret, challenge, "web", proof)),
        )
        val nc = ByteArray(16) { it.toByte() }
        val ns = ByteArray(16) { (it + 16).toByte() }
        assertEquals(
            "aeffa888b59d89571ecd1ead548e928322a73939af99955f9c927e20a0960248",
            Spake2.hex(Spake2.sessionKey(keys.secret, nc, ns, "phone-1")),
        )
    }

    @Test
    fun aWrongCodeGivesDifferentKeys() {
        val x = Spake2.randomScalar()
        val y = Spake2.randomScalar()
        val xMsg = Spake2.clientMessage(x, Spake2.passwordScalar("111111"))
        val yMsg = Spake2.serverMessage(y, Spake2.passwordScalar("222222"))
        assertNotEquals(
            Spake2.clientSharedKey(x, Spake2.passwordScalar("111111"), yMsg),
            Spake2.serverSharedKey(y, Spake2.passwordScalar("222222"), xMsg),
        )
        assertThrows(IOException::class.java) { Spake2.parseElement(Spake2.toHex(BigInteger.ONE)) }
        assertThrows(IOException::class.java) { Spake2.parseElement("00") }
        assertEquals(xMsg, Spake2.parseElement(Spake2.toHex(xMsg)))
    }

    @Test
    fun hexEqualsChecksLengthAndContent() {
        val b = byteArrayOf(1, 2, 0xab.toByte())
        assertTrue(Spake2.hexEquals(b, "0102ab"))
        assertTrue(Spake2.hexEquals(b, "0102AB"))
        assertFalse(Spake2.hexEquals(b, "0102ac"))
        assertFalse(Spake2.hexEquals(b, "0102"))
        assertFalse(Spake2.hexEquals(b, "0102zz"))
        assertFalse(Spake2.hexEquals(b, null))
    }
}
