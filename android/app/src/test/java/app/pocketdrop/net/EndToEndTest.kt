package app.pocketdrop.net

import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.File
import java.io.InputStream
import java.io.OutputStream
import java.util.UUID
import kotlin.random.Random

/**
 * Runs the Android sender against the real PC receiver.
 *
 * Start the receiver first (pairing stays open with code 123456, or POCKETDROP_PAIR_CODE):
 *   dotnet run --project desktop/PocketDrop.TestReceiver -- <folder> 300
 * then run with POCKETDROP_E2E_FOLDER=<folder>:
 *   gradlew :app:testDebugUnitTest --tests "*EndToEndTest*"
 * Skipped when POCKETDROP_E2E_FOLDER is not set. The CI workflow starts the receiver and sets it.
 */
class EndToEndTest {
    private val folder: String? = System.getenv("POCKETDROP_E2E_FOLDER")
    private val host = System.getenv("POCKETDROP_E2E_HOST") ?: "127.0.0.1"
    private val code = System.getenv("POCKETDROP_PAIR_CODE") ?: "123456"
    /** The file the receiver puts in every newly paired phone's outbox (same machine, so the test can compare). */
    private val outboxFile: String? = System.getenv("POCKETDROP_OUTBOX_FILE")

    /** The pairing of this run's phone, like a phone that paired once. */
    private class Pairing(val secret: ByteArray, val fingerprint: String)

    companion object {
        /** A new phone id every run, so the receiver has never seen it. */
        private val phoneId = "junit-" + UUID.randomUUID()
        private var pairing: Pairing? = null
    }

    private fun connect(pinned: String? = null): Connection {
        val opened = Tls.connect(host, PocketDrop.TCP_PORT, pinned, 6000, 30_000)
        return object : Connection {
            override val input: InputStream = opened.socket.getInputStream().buffered()
            override val output: OutputStream = opened.socket.getOutputStream().buffered()
            override val binding = opened.binding
            override val fingerprint: String? = opened.fingerprint
            override fun close() = opened.socket.close()
        }
    }

    /** Pairs this run's phone with the receiver (only the first time). */
    private fun paired(): Pairing = synchronized(EndToEndTest::class) {
        pairing ?: connect().use { conn ->
            val client = SenderClient(conn, "JUnit Phone", phoneId)
            client.hello()
            assertEquals(LoginResult.NotPaired, client.login(ByteArray(32)))
            val result = client.pair(code)
            assertTrue("Pairing failed: $result", result is PairResult.Paired)
            Pairing((result as PairResult.Paired).secret, conn.fingerprint!!).also { pairing = it }
        }
    }

    /** A connection where the paired phone is logged in, with the PC's certificate pinned. */
    private fun session(): Pair<Connection, SenderClient> {
        val p = paired()
        val conn = connect(pinned = p.fingerprint)
        val client = SenderClient(conn, "JUnit Phone", phoneId)
        assertEquals("E2E-PC", client.hello().name)
        assertEquals(LoginResult.Ok, client.login(p.secret))
        return conn to client
    }

    @Test
    fun discovery_finds_the_pc() = runBlocking {
        assumeTrue(folder != null)
        val found = Discovery.scan(1500)
        assertTrue("PC not discovered: $found", found.any { it.name == "E2E-PC" })
    }

    @Test
    fun unpaired_phone_cannot_send() {
        assumeTrue(folder != null)
        connect().use { conn ->
            val client = SenderClient(conn, "Stranger", "stranger-" + UUID.randomUUID())
            client.hello()
            val result = client.send(
                FolderChoice(existing = false, name = "Should not exist"),
                listOf(SendFile("x.txt", 1, null)),
                open = { ByteArrayInputStream(byteArrayOf(1)) },
                onPhase = {},
                onProgress = { _, _ -> },
            )
            assertEquals(SendResult.Rejected("not_paired"), result)
        }
        assertFalse(File(folder!!, "Should not exist").exists())
    }

    @Test
    fun wrong_code_fails_and_the_right_code_works_after_it() {
        assumeTrue(folder != null)
        val id = "junit-wrong-" + UUID.randomUUID()
        val wrong = if (code == "000000") "111111" else "000000"
        synchronized(EndToEndTest::class) { // the receiver counts attempts per code
            connect().use { conn ->
                val client = SenderClient(conn, "JUnit Phone", id)
                client.hello()
                assertEquals(PairResult.WrongCode, client.pair(wrong))
            }
            connect().use { conn ->
                val client = SenderClient(conn, "JUnit Phone", id)
                client.hello()
                assertTrue(client.pair(code) is PairResult.Paired) // also resets the attempt count
            }
        }
    }

    @Test
    fun another_certificate_is_refused_after_pairing() {
        assumeTrue(folder != null)
        paired()
        assertThrows(PcIdentityChangedException::class.java) { connect(pinned = "00".repeat(32)) }
    }

    @Test
    fun sends_files_into_new_and_existing_folders() {
        assumeTrue(folder != null)
        val small = "Здравей от телефона".toByteArray()
        val big = Random(7).nextBytes(5_000_000)
        val files = listOf(
            SendFile("hello.txt", small.size.toLong(), 1_700_000_000_000),
            SendFile("video.mp4", big.size.toLong(), null),
        )
        val data = listOf(small, big)
        val folderName = "E2E " + System.currentTimeMillis()

        val (conn, client) = session()
        conn.use {
            var lastProgress = 0L
            val phases = mutableListOf<SendPhase>()
            val result = client.send(
                FolderChoice(existing = false, name = folderName),
                files,
                open = { ByteArrayInputStream(data[it]) },
                onPhase = { phases += it },
                onProgress = { sent, _ -> lastProgress = sent },
            )
            assertEquals(SendResult.Done(2, folderName), result)
            assertEquals(small.size + big.size.toLong(), lastProgress)
            assertEquals(SendPhase.WaitingForAccept, phases.first())

            // Same connection: list folders and add to the existing one.
            assertTrue(client.listFolders().any { it.name == folderName && it.files == 2 })
            val again = client.send(
                FolderChoice(existing = true, name = folderName),
                listOf(SendFile("hello.txt", small.size.toLong(), null)),
                open = { ByteArrayInputStream(small) },
                onPhase = {},
                onProgress = { _, _ -> },
            )
            assertEquals(SendResult.Done(1, folderName), again)
        }

        val dir = File(folder!!, folderName)
        assertArrayEquals(small, File(dir, "hello.txt").readBytes())
        assertArrayEquals(big, File(dir, "video.mp4").readBytes())
        assertTrue(File(dir, "hello (1).txt").exists())
    }

    @Test
    fun pc_sends_a_file_to_the_phone() {
        assumeTrue(folder != null && outboxFile != null)
        val expected = File(outboxFile!!).readBytes()
        val (conn, client) = session()
        conn.use {
            val file = client.outbox().single { it.name == File(outboxFile).name }
            assertEquals(expected.size.toLong(), file.size)

            // Whole file, then the second half again as if the first download had been cut off in the middle.
            val whole = java.io.ByteArrayOutputStream()
            var last = 0L
            assertTrue(client.get(file, 0, whole) { last = it })
            assertArrayEquals(expected, whole.toByteArray())
            assertEquals(expected.size.toLong(), last)
            val half = expected.size / 2
            val rest = java.io.ByteArrayOutputStream()
            assertTrue(client.get(file, half.toLong(), rest) {})
            assertArrayEquals(expected.copyOfRange(half, expected.size), rest.toByteArray())

            client.got(file)
            assertTrue(client.outbox().none { it.id == file.id })
            assertFalse(client.get(file, 0, java.io.ByteArrayOutputStream()) {}) // gone from the PC's list
        }
    }

    @Test
    fun declined_offer_returns_rejected() {
        assumeTrue(folder != null)
        val (conn, client) = session()
        conn.use {
            val result = client.send(
                FolderChoice(existing = false, name = "Decline me"),
                listOf(SendFile("x.txt", 1, null)),
                open = { ByteArrayInputStream(byteArrayOf(1)) },
                onPhase = {},
                onProgress = { _, _ -> },
            )
            assertEquals(SendResult.Rejected("declined"), result)
        }
    }
}
