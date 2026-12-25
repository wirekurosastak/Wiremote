package io.github.wirekurosastak.wiremote

import android.annotation.SuppressLint
import android.app.PendingIntent
import android.content.Intent
import android.os.Build
import android.service.quicksettings.TileService

/**
 * Quick Settings tile "Send clipboard to PC". A tile may not read the clipboard itself, so it opens the app, which may
 * once it has focus.
 */
class SendClipboardTile : TileService() {
    companion object {
        // A flag instead of an intent action: other apps can send intents, but they cannot set this.
        @Volatile private var requested = false
        fun takeRequest(): Boolean = requested.also { requested = false }
    }

    @SuppressLint("StartActivityAndCollapseDeprecated")
    override fun onClick() {
        requested = true
        val intent = Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (Build.VERSION.SDK_INT >= 34) {
            startActivityAndCollapse(PendingIntent.getActivity(this, 0, intent, PendingIntent.FLAG_IMMUTABLE))
        } else {
            @Suppress("DEPRECATION")
            startActivityAndCollapse(intent)
        }
    }
}
