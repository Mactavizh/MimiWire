package com.mimiwire.app.service

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.mimiwire.app.BuildConfig
import com.mimiwire.app.ui.MainActivity

/** Declared only in debug builds and callable by adb shell via the platform DUMP permission. */
class CommandReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (!BuildConfig.DEBUG || intent.action != Commands.ACTION_CMD) return
        val action = intent.getStringExtra(Commands.ACTION) ?: return
        if (action !in Commands.adb) return
        val extras = intent.extras
        val needsActivity = action in setOf(Commands.CAPTURE_START, Commands.MIC_START) &&
            intent.getStringExtra(Commands.SOURCE) != Commands.SYNTHETIC_TONE
        if (needsActivity || !MimiWireService.dispatch(context, action, extras)) {
            if (action == Commands.AUTO_SAS) return
            context.startActivity(Intent(context, MainActivity::class.java).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                if (extras != null) putExtras(extras)
                putExtra(Commands.DEBUG_TOKEN, MimiWireRuntime.issueDebugToken())
            })
        }
    }
}
