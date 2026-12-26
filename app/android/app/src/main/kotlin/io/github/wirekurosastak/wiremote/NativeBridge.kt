package io.github.wirekurosastak.wiremote

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.ImageDecoder
import android.net.Uri
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.provider.Settings
import android.webkit.MimeTypeMap
import androidx.core.content.FileProvider
import io.flutter.plugin.common.BinaryMessenger
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.InputStream
import java.io.OutputStream
import java.util.concurrent.Executors

/** What the Dart side (native_io.dart) needs from Android. */
@SuppressLint("StaticFieldLeak") // the application context, and an activity that clears itself
object NativeBridge {
    private const val CHUNK = 256 * 1024
    private const val MAX_PIXELS = 24_000_000

    private lateinit var app: Context
    private lateinit var channel: MethodChannel
    private lateinit var discovery: Discovery
    private val main = Handler(Looper.getMainLooper())
    /** File access can be slow, e.g. for a file in a cloud folder. */
    private val worker = Executors.newSingleThreadExecutor()

    var activity: Activity? = null

    private var pickResult: MethodChannel.Result? = null
    private var serviceResult: MethodChannel.Result? = null
    private var incoming: Map<String, Any?>? = null

    // Used on the worker thread only.
    private var nextHandle = 1
    private val readers = HashMap<Int, InputStream>()
    private val downloads = HashMap<Int, Pair<Uri, OutputStream>>()

    fun attach(context: Context, messenger: BinaryMessenger) {
        app = context
        channel = MethodChannel(messenger, "wiremote/native")
        channel.setMethodCallHandler(::onCall)
        discovery = Discovery(context) { pc -> main.post { channel.invokeMethod("found", pc) } }
    }

    private fun onCall(call: MethodCall, result: MethodChannel.Result) {
        when (call.method) {
            "deviceName" -> result.success(deviceName())
            "readClipboard" -> result.success(readClipboard())
            "readClipboardPicture" -> {
                // Only reading the clip itself needs the focus; the picture behind it is loaded on the worker.
                val clip = app.getSystemService(ClipboardManager::class.java).primaryClip
                onWorker(result) { readClipboardPicture(clip, call.argument("maxBytes")!!) }
            }
            "writeClipboardPicture" -> onWorker(result) { writeClipboardPicture(call.argument("png")!!); null }
            "pickFiles" -> pickFiles(result)
            "takeIncoming" -> takeIncoming(result)
            "startService" -> startService(result)
            "stopService" -> {
                app.stopService(Intent(app, ConnectionService::class.java))
                result.success(null)
            }
            "startDiscovery" -> { discovery.start(); result.success(null) }
            "stopDiscovery" -> { discovery.stop(); result.success(null) }
            "openRead" -> onWorker(result) {
                val stream = app.contentResolver.openInputStream(Uri.parse(call.argument("uri")!!)) ?: error("no stream")
                nextHandle++.also { readers[it] = stream }
            }
            "read" -> onWorker(result) { readChunk(readers.getValue(call.argument("handle")!!)) }
            "closeRead" -> onWorker(result) { readers.remove(call.argument<Int>("handle"))?.close(); null }
            "createDownload" -> onWorker(result) { createDownload(call.argument("name")!!) }
            "writeDownload" -> onWorker(result) {
                downloads.getValue(call.argument("handle")!!).second.write(call.argument<ByteArray>("bytes")!!)
                null
            }
            "finishDownload" -> onWorker(result) { finishDownload(call.argument("handle")!!) }
            "discardDownload" -> onWorker(result) {
                downloads.remove(call.argument<Int>("handle"))?.let { (uri, stream) ->
                    stream.close()
                    app.contentResolver.delete(uri, null, null)
                }
                null
            }
            else -> result.notImplemented()
        }
    }

    private fun onWorker(result: MethodChannel.Result, work: () -> Any?) = worker.execute {
        try {
            val value = work()
            main.post { result.success(value) }
        } catch (e: Exception) {
            main.post { result.error("failed", e.javaClass.simpleName, null) }
        }
    }

    private fun deviceName(): String =
        Settings.Global.getString(app.contentResolver, Settings.Global.DEVICE_NAME)?.takeIf { it.isNotBlank() } ?: Build.MODEL

    /** Works only while the app has focus; Android returns nothing otherwise. */
    private fun readClipboard(): Map<String, Any?>? {
        val clip = app.getSystemService(ClipboardManager::class.java).primaryClip ?: return null
        val description = clip.description
        if (clip.itemCount == 0 || !(description.hasMimeType(ClipDescription.MIMETYPE_TEXT_PLAIN) || description.hasMimeType(ClipDescription.MIMETYPE_TEXT_HTML))) return null
        // The constant exists from Android 13 on, but password managers set it on older versions too.
        val sensitive = description.extras?.getBoolean("android.content.extra.IS_SENSITIVE") == true
        return mapOf("text" to if (sensitive) "-" else clip.getItemAt(0).text?.toString(), "sensitive" to sensitive)
    }

    /** The picture as PNG, whatever format the other app offers. */
    private fun readClipboardPicture(clip: ClipData?, maxBytes: Int): Map<String, Any?>? {
        if (clip == null || clip.itemCount == 0) return null
        if (clip.description.extras?.getBoolean("android.content.extra.IS_SENSITIVE") == true) return mapOf("sensitive" to true)
        val uri = clip.getItemAt(0).uri?.takeIf { it.scheme == "content" } ?: return null
        val type = app.contentResolver.getType(uri) ?: return null
        if (!type.startsWith("image/")) return null
        if (type == "image/png") {
            val bytes = app.contentResolver.openInputStream(uri)?.use { readUpTo(it, maxBytes + 1) } ?: return null
            return mapOf("png" to bytes)
        }
        val bitmap = ImageDecoder.decodeBitmap(ImageDecoder.createSource(app.contentResolver, uri)) { decoder, info, _ ->
            decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE
            // A 200 megapixel photo would not fit into memory.
            var sample = 1
            while (info.size.width.toLong() * info.size.height / (sample * sample) > MAX_PIXELS) sample *= 2
            decoder.setTargetSampleSize(sample)
        }
        val png = ByteArrayOutputStream()
        bitmap.compress(Bitmap.CompressFormat.PNG, 100, png)
        bitmap.recycle()
        return mapOf("png" to png.toByteArray())
    }

    private fun readUpTo(stream: InputStream, limit: Int): ByteArray {
        val out = ByteArrayOutputStream()
        val buffer = ByteArray(CHUNK)
        while (out.size() < limit) {
            val n = stream.read(buffer, 0, minOf(CHUNK, limit - out.size()))
            if (n < 0) break
            out.write(buffer, 0, n)
        }
        return out.toByteArray()
    }

    /** The clipboard holds only a reference; the app that pastes may read this one file. */
    private fun writeClipboardPicture(png: ByteArray) {
        val folder = File(app.cacheDir, "clipboard").apply { mkdirs() }
        folder.listFiles()?.forEach { it.delete() }
        // A new name each time, or other apps would show the previous picture from their cache.
        val file = File(folder, "picture-${System.currentTimeMillis()}.png").apply { writeBytes(png) }
        val uri = FileProvider.getUriForFile(app, "${app.packageName}.clipboard", file)
        app.getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newUri(app.contentResolver, "Picture", uri))
    }

    // Things shared to the app

    fun incoming(action: String, text: String?, files: List<Uri>) {
        incoming = mapOf("action" to action, "text" to text, "uris" to files)
        channel.invokeMethod("incoming", null)
    }

    private fun takeIncoming(result: MethodChannel.Result) {
        val taken = incoming
        incoming = null
        if (taken == null) return result.success(null)
        @Suppress("UNCHECKED_CAST")
        onWorker(result) { mapOf("action" to taken["action"], "text" to taken["text"], "files" to describe(taken["uris"] as List<Uri>)) }
    }

    /** Leaves out what cannot be read, e.g. because the other app did not allow it. */
    private fun describe(uris: List<Uri>): List<Map<String, Any>> = uris.mapNotNull { uri ->
        try { describe(uri) } catch (e: Exception) { null }
    }

    private fun describe(uri: Uri): Map<String, Any>? {
        var name = uri.lastPathSegment ?: "file"
        var size = -1L
        app.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use {
            if (it.moveToFirst()) {
                if (!it.isNull(0)) name = it.getString(0)
                if (!it.isNull(1)) size = it.getLong(1)
            }
        }
        if (size < 0) size = app.contentResolver.openAssetFileDescriptor(uri, "r")?.use { it.length } ?: -1
        return if (size < 0) null else mapOf("uri" to uri.toString(), "name" to name, "size" to size)
    }

    // Files

    private fun pickFiles(result: MethodChannel.Result) {
        val a = activity ?: return result.success(emptyList<Any>())
        pickResult?.success(emptyList<Any>())
        pickResult = result
        val intent = Intent(Intent.ACTION_OPEN_DOCUMENT).setType("*/*").addCategory(Intent.CATEGORY_OPENABLE)
            .putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
        @Suppress("DEPRECATION")
        a.startActivityForResult(intent, MainActivity.PICK_FILES)
    }

    fun onPicked(data: Intent?) {
        val result = pickResult ?: return
        pickResult = null
        val clip = data?.clipData
        val uris = if (clip != null) (0 until clip.itemCount).map { clip.getItemAt(it).uri } else listOfNotNull(data?.data)
        onWorker(result) { describe(uris) }
    }

    private fun readChunk(stream: InputStream): ByteArray? {
        val buffer = ByteArray(CHUNK)
        var length = 0
        while (length < CHUNK) {
            val n = stream.read(buffer, length, CHUNK - length)
            if (n < 0) break
            length += n
        }
        return if (length == 0) null else if (length == CHUNK) buffer else buffer.copyOf(length)
    }

    /** Android keeps a pending file hidden, and gives it another name if this one is taken. */
    private fun createDownload(name: String): Int {
        val type = MimeTypeMap.getSingleton().getMimeTypeFromExtension(name.substringAfterLast('.', "").lowercase())
        val values = ContentValues().apply {
            put(MediaStore.Downloads.DISPLAY_NAME, name)
            put(MediaStore.Downloads.MIME_TYPE, type ?: "application/octet-stream")
            put(MediaStore.Downloads.IS_PENDING, 1)
        }
        val uri = app.contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values) ?: error("no file")
        val stream = app.contentResolver.openOutputStream(uri) ?: error("no stream")
        return nextHandle++.also { downloads[it] = uri to stream }
    }

    private fun finishDownload(handle: Int): String {
        val (uri, stream) = downloads.getValue(handle)
        stream.close()
        downloads.remove(handle)
        app.contentResolver.update(uri, ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }, null, null)
        return app.contentResolver.query(uri, arrayOf(MediaStore.Downloads.DISPLAY_NAME), null, null, null)
            ?.use { if (it.moveToFirst()) it.getString(0) else null } ?: "file"
    }

    // Staying connected in the background

    private val mayNotify
        get() = Build.VERSION.SDK_INT < 33 || app.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED

    private fun startService(result: MethodChannel.Result) {
        val a = activity
        if (mayNotify || a == null || Build.VERSION.SDK_INT < 33) return result.success(mayNotify && launchService())
        serviceResult?.success(false)
        serviceResult = result
        a.requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), MainActivity.ASK_NOTIFICATIONS)
    }

    /** Without a visible notification the service does not run at all. */
    fun onNotificationAnswer() {
        serviceResult?.success(mayNotify && launchService())
        serviceResult = null
    }

    private fun launchService(): Boolean = try {
        app.startForegroundService(Intent(app, ConnectionService::class.java))
        true
    } catch (e: IllegalStateException) {
        false // Android allows the start only while the app is visible
    }

    fun onServiceStopped() = main.post { channel.invokeMethod("serviceStopped", null) }
}
