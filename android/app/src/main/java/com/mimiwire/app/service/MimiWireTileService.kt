package com.mimiwire.app.service

import android.app.PendingIntent
import android.content.ComponentName
import android.content.Intent
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import com.mimiwire.app.ui.MainActivity

internal data class TileUi(val state: Int, val subtitle: String)

private val activeFlows = setOf(StreamFlow.ActiveSilent, StreamFlow.ActiveAudible)

internal fun computeTileUi(state: Dashboard): TileUi {
    if (!state.listening) return TileUi(Tile.STATE_INACTIVE, "点击开启监听")
    if (state.link.state != "Connected") return TileUi(Tile.STATE_ACTIVE, "等待电脑连接")
    val streaming = state.flow in activeFlows || state.stream2Flow in activeFlows ||
        state.micFlow in activeFlows || state.stream4Flow in activeFlows
    return TileUi(Tile.STATE_ACTIVE, if (streaming) "音频共享中" else "已连接 · ${state.link.peer ?: "电脑"}")
}

class MimiWireTileService : TileService() {
    override fun onStartListening() {
        super.onStartListening()
        refreshTile(MimiWireRuntime.state.value)
    }

    override fun onClick() {
        super.onClick()
        if (isLocked) {
            unlockAndRun { toggleServer() }
        } else {
            toggleServer()
        }
    }

    private fun toggleServer() {
        val state = MimiWireRuntime.state.value
        if (state.listening) {
            val stopped = MimiWireService.dispatch(this, Commands.STOP_SERVER)
            refreshTile(if (stopped) state.copy(listening = false) else MimiWireRuntime.state.value)
        } else if (!MimiWireService.dispatch(this, Commands.START_SERVER)) {
            launchStartActivity()
        }
    }

    private fun refreshTile(state: Dashboard) {
        val tile = qsTile ?: return
        val ui = computeTileUi(state)
        tile.state = ui.state
        tile.label = "MimiWire"
        tile.subtitle = ui.subtitle
        tile.updateTile()
    }

    @Suppress("DEPRECATION")
    private fun launchStartActivity() {
        val intent = Intent().setPackage(packageName)
            .setComponent(ComponentName(packageName, MainActivity.TILE_START_COMPONENT))
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
            .putExtra(MainActivity.EXTRA_TILE_START, true)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            val pending = PendingIntent.getActivity(this, 0, intent,
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_ONE_SHOT)
            startActivityAndCollapse(pending)
        } else {
            startActivityAndCollapse(intent)
        }
    }
}
