package app.pocketdrop

import android.content.ContentValues
import android.content.Context
import android.media.MediaScannerConnection
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import android.webkit.MimeTypeMap
import androidx.annotation.RequiresApi
import app.pocketdrop.net.OutboxFile
import app.pocketdrop.net.Spake2
import java.io.File
import java.io.IOException

/**
 * Saves files the PC sends to this phone. A download goes to a temporary ".part" file first (so a broken connection can
 * continue where it stopped), then is copied to where people look for it:
 * photos and videos → Pictures/PocketDrop (shown in the gallery), everything else → Download/PocketDrop.
 */
class IncomingSaver(private val context: Context) {

    /** The temporary file for one download. Same PC and file id → same file, so it can be continued. */
    fun partFile(pcId: String, file: OutboxFile): File {
        val dir = File(context.cacheDir, "incoming").apply { mkdirs() }
        val pc = Spake2.hex(Spake2.sha256(pcId.toByteArray())).take(16)
        return File(dir, "$pc-${file.id.filter { it.isLetterOrDigit() }}.part")
    }

    /** Copies a finished download to the gallery or Downloads. */
    fun save(part: File, file: OutboxFile) {
        val name = safeName(file.name)
        val ext = name.substringAfterLast('.', "").lowercase()
        val mime = MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext) ?: "application/octet-stream"
        val image = mime.startsWith("image/")
        val video = mime.startsWith("video/")
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) saveToMediaStore(part, name, mime, image, video, file.modified)
        else saveToFolder(part, name, image || video, file.modified)
    }

    @RequiresApi(Build.VERSION_CODES.Q)
    private fun saveToMediaStore(part: File, name: String, mime: String, image: Boolean, video: Boolean, modified: Long?) {
        val volume = MediaStore.VOLUME_EXTERNAL_PRIMARY
        val collection = when {
            image -> MediaStore.Images.Media.getContentUri(volume)
            video -> MediaStore.Video.Media.getContentUri(volume)
            else -> MediaStore.Downloads.getContentUri(volume)
        }
        val folder = if (image || video) Environment.DIRECTORY_PICTURES else Environment.DIRECTORY_DOWNLOADS
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, name) // a name that exists already gets " (1)" added
            put(MediaStore.MediaColumns.MIME_TYPE, mime)
            put(MediaStore.MediaColumns.RELATIVE_PATH, "$folder/PocketDrop")
            put(MediaStore.MediaColumns.IS_PENDING, 1) // hidden from other apps until it is complete
            // Keeps the photo's own time, so it is sorted with the right day in the gallery.
            if ((image || video) && modified != null) put(MediaStore.MediaColumns.DATE_TAKEN, modified)
        }
        val resolver = context.contentResolver
        val uri = resolver.insert(collection, values) ?: throw IOException("Could not create \"$name\".")
        try {
            (resolver.openOutputStream(uri) ?: throw IOException("Could not write \"$name\".")).use { out ->
                part.inputStream().use { it.copyTo(out, 256 * 1024) }
            }
            resolver.update(uri, ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }, null, null)
        } catch (e: Exception) {
            runCatching { resolver.delete(uri, null, null) }
            throw e
        }
    }

    /** Android 9 and older: plain folders (needs the storage permission), then tell the gallery about the file. */
    @Suppress("DEPRECATION")
    private fun saveToFolder(part: File, name: String, media: Boolean, modified: Long?) {
        val base = Environment.getExternalStoragePublicDirectory(
            if (media) Environment.DIRECTORY_PICTURES else Environment.DIRECTORY_DOWNLOADS)
        val dir = File(base, "PocketDrop")
        if (!dir.isDirectory && !dir.mkdirs()) throw IOException("Could not create ${dir.path}.")
        var target = File(dir, name)
        var n = 1
        while (target.exists()) {
            val stem = name.substringBeforeLast('.')
            val ext = name.substringAfterLast('.', "")
            target = File(dir, if (ext.isEmpty()) "$stem ($n)" else "$stem ($n).$ext")
            n++
        }
        part.copyTo(target)
        if (modified != null) target.setLastModified(modified)
        MediaScannerConnection.scanFile(context, arrayOf(target.path), null, null)
    }

    /** No folders, no characters Android can't store, never empty. */
    private fun safeName(name: String): String {
        val cleaned = name.substringAfterLast('/').substringAfterLast('\\')
            .filter { it >= ' ' && it !in "\"*:<>?|" }.trim().trimStart('.')
        return cleaned.take(120).ifEmpty { "file" }
    }
}
