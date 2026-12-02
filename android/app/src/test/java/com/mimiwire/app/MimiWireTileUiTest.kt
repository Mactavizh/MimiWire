package com.mimiwire.app

import android.service.quicksettings.Tile
import com.mimiwire.app.net.LinkInfo
import com.mimiwire.app.service.CaptureAuth
import com.mimiwire.app.service.CaptureMode
import com.mimiwire.app.service.Dashboard
import com.mimiwire.app.service.StreamFlow
import com.mimiwire.app.service.TileUi
import com.mimiwire.app.service.computeTileUi
import org.junit.Assert.assertEquals
import org.junit.Test

class MimiWireTileUiTest {
    private val connected = Dashboard(listening = true, link = LinkInfo(state = "Connected", peer = "PC"))

    @Test fun stoppedTileIsInactive() {
        assertEquals(TileUi(Tile.STATE_INACTIVE, "点击开启监听"), computeTileUi(connected.copy(listening = false)))
    }

    @Test fun tileWaitsForConnectedPeerEvenWhenCaptureIsActive() {
        val waiting = connected.copy(link = LinkInfo(state = "Handshaking"), flow = StreamFlow.ActiveAudible)
        assertEquals(TileUi(Tile.STATE_ACTIVE, "等待电脑连接"), computeTileUi(waiting))
    }

    @Test fun connectedTileShowsPeerAndDefaultName() {
        assertEquals(TileUi(Tile.STATE_ACTIVE, "已连接 · PC"), computeTileUi(connected.copy(flow = StreamFlow.Starting)))
        val unnamed = connected.copy(link = connected.link.copy(peer = null))
        assertEquals(TileUi(Tile.STATE_ACTIVE, "已连接 · 电脑"), computeTileUi(unnamed))
    }

    @Test fun anyActiveStreamShowsSharing() {
        for (flow in listOf(StreamFlow.ActiveSilent, StreamFlow.ActiveAudible)) {
            val sharing = TileUi(Tile.STATE_ACTIVE, "音频共享中")
            assertEquals(sharing, computeTileUi(connected.copy(flow = flow)))
            assertEquals(sharing, computeTileUi(connected.copy(stream2Flow = flow)))
            assertEquals(sharing, computeTileUi(connected.copy(micFlow = flow)))
            assertEquals(sharing, computeTileUi(connected.copy(stream4Flow = flow)))
        }
    }

    @Test fun persistentRootCaptureShowsSharingWhenConnected() {
        val root = connected.copy(mode = CaptureMode.RootSubmix, auth = CaptureAuth.AuthorizedPersistent)
        assertEquals(TileUi(Tile.STATE_ACTIVE, "已连接 · PC"), computeTileUi(root.copy(flow = StreamFlow.Starting)))
        for (flow in listOf(StreamFlow.ActiveSilent, StreamFlow.ActiveAudible)) {
            assertEquals(TileUi(Tile.STATE_ACTIVE, "音频共享中"), computeTileUi(root.copy(flow = flow)))
        }
    }
}
