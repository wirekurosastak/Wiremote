package io.github.wirekurosastak.wiremote

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import io.flutter.embedding.android.FlutterActivity
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.embedding.engine.FlutterEngineCache
import io.flutter.embedding.engine.dart.DartExecutor

class MainActivity : FlutterActivity() {
    companion object {
        private const val ENGINE = "main"
        const val PICK_FILES = 1
        const val ASK_NOTIFICATIONS = 2
    }

    /** One engine for the whole process, so the connection can outlive this screen. */
    override fun provideFlutterEngine(context: Context): FlutterEngine {
        val cache = FlutterEngineCache.getInstance()
        return cache.get(ENGINE) ?: FlutterEngine(context.applicationContext).also {
            NativeBridge.attach(context.applicationContext, it.dartExecutor.binaryMessenger)
            it.dartExecutor.executeDartEntrypoint(DartExecutor.DartEntrypoint.createDefault())
            cache.put(ENGINE, it)
        }
    }

    override fun shouldDestroyEngineWithHost() = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        NativeBridge.activity = this
        // After a rotation or from the recent apps list, the old intent comes again.
        val old = savedInstanceState != null || intent.flags and Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY != 0
        if (!old) handle(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handle(intent)
    }

    override fun onDestroy() {
        if (NativeBridge.activity === this) NativeBridge.activity = null
        super.onDestroy()
    }

    private fun handle(intent: Intent) {
        if (SendClipboardTile.takeRequest()) {
            NativeBridge.incoming("send_clipboard", null, emptyList())
            return
        }
        when (intent.action) {
            Intent.ACTION_PROCESS_TEXT ->
                intent.getCharSequenceExtra(Intent.EXTRA_PROCESS_TEXT)?.toString()?.let {
                    if (it.isNotEmpty()) NativeBridge.incoming("send_text", it, emptyList())
                }
            Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE -> {
                val files = sharedFiles(intent)
                val text = intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()
                if (files.isNotEmpty()) NativeBridge.incoming("files", null, files)
                else if (!text.isNullOrEmpty()) NativeBridge.incoming("text", text, emptyList())
            }
        }
    }

    @Suppress("DEPRECATION")
    private fun sharedFiles(intent: Intent): List<Uri> {
        val many = intent.action == Intent.ACTION_SEND_MULTIPLE
        val uris: List<Uri?> = if (Build.VERSION.SDK_INT >= 33) {
            if (many) intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java).orEmpty()
            else listOf(intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java))
        } else {
            if (many) intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM).orEmpty()
            else listOf(intent.getParcelableExtra(Intent.EXTRA_STREAM))
        }
        // Only references another app handed out. A plain path could point at our own private files.
        return uris.filterNotNull().filter { it.scheme == "content" && it.authority?.startsWith(packageName) != true }
    }

    @Deprecated("The replacement needs another base class")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (requestCode == PICK_FILES) NativeBridge.onPicked(if (resultCode == RESULT_OK) data else null)
        else @Suppress("DEPRECATION") super.onActivityResult(requestCode, resultCode, data)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        if (requestCode == ASK_NOTIFICATIONS) NativeBridge.onNotificationAnswer()
        else super.onRequestPermissionsResult(requestCode, permissions, grantResults)
    }
}
