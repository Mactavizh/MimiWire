package com.mimiwire.app

import com.mimiwire.app.service.classifyInterface
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class NetworkAddressesTest {
    @Test fun classifiesWifiAndHotspotInterfaces() {
        for (name in listOf("wlan0", "ap0", "SWLAN1")) {
            assertEquals(name, "Wi-Fi" to false, classifyInterface(name))
        }
    }

    @Test fun distinguishesUsbTetheringFromEthernet() {
        for (name in listOf("rndis0", "ncm0", "usb0", "RNDIS1")) {
            assertEquals(name, "USB 共享" to true, classifyInterface(name))
        }
        assertEquals("有线" to false, classifyInterface("Eth0"))
    }

    @Test fun excludesLoopbackCellularAndTunnelInterfaces() {
        for (name in listOf("rmnet_data0", "ccmni0", "tun0", "dummy0", "lo")) {
            assertTrue(name, classifyInterface(name).first.isEmpty())
        }
    }
}
