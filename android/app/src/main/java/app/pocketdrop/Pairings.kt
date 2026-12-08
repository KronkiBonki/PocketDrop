package app.pocketdrop

import android.content.Context
import app.pocketdrop.net.Spake2
import org.json.JSONObject

/**
 * A PC this phone has paired with.
 * @param fingerprint the PC's TLS certificate fingerprint, pinned for Wi-Fi; null until the phone has seen it
 *   over Wi-Fi (for example when the pairing was done over Bluetooth).
 */
class SavedPairing(val pcId: String, val name: String, val secret: ByteArray, val fingerprint: String?)

/**
 * Saved pairings, one per PC id, in the app's private storage (the app does not allow backups, so the
 * secrets never leave the phone).
 */
class PairingStore(context: Context) {
    private val prefs = context.getSharedPreferences("pairings", Context.MODE_PRIVATE)

    fun get(pcId: String): SavedPairing? {
        val raw = prefs.getString(pcId, null) ?: return null
        return runCatching {
            val o = JSONObject(raw)
            SavedPairing(
                pcId = pcId,
                name = o.optString("name", "PC"),
                secret = Spake2.unhex(o.getString("secret")) ?: return null,
                fingerprint = o.optString("fingerprint").ifEmpty { null },
            )
        }.getOrNull()
    }

    fun save(p: SavedPairing) {
        val o = JSONObject().put("name", p.name).put("secret", Spake2.hex(p.secret))
        if (p.fingerprint != null) o.put("fingerprint", p.fingerprint)
        prefs.edit().putString(p.pcId, o.toString()).apply()
    }

    fun remove(pcId: String) = prefs.edit().remove(pcId).apply()
}
