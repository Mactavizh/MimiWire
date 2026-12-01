package com.mimiwire.app.service

import java.net.Inet4Address
import java.net.NetworkInterface

internal data class LocalEndpointAddress(val label: String, val address: String, val isUsbTether: Boolean)

internal fun classifyInterface(name: String): Pair<String, Boolean> = when {
    name.startsWith("wlan", ignoreCase = true) || name.startsWith("ap", ignoreCase = true) ||
        name.startsWith("swlan", ignoreCase = true) -> "Wi-Fi" to false
    name.startsWith("rndis", ignoreCase = true) || name.startsWith("usb", ignoreCase = true) ||
        name.startsWith("ncm", ignoreCase = true) -> "USB 共享" to true
    name.startsWith("eth", ignoreCase = true) -> "有线" to false
    else -> "" to false
}

internal fun localEndpointAddresses(): List<LocalEndpointAddress> = runCatching {
    val addresses = NetworkInterface.getNetworkInterfaces()?.toList().orEmpty().flatMap { network ->
        val (label, isUsbTether) = classifyInterface(network.name)
        if (label.isEmpty() || !network.isUp || network.isLoopback) emptyList()
        else network.inetAddresses.toList().filterIsInstance<Inet4Address>()
            .filterNot { it.isLoopbackAddress || it.isLinkLocalAddress }
            .mapNotNull { address -> address.hostAddress?.let { LocalEndpointAddress(label, it, isUsbTether) } }
    }
    addresses.distinct().sortedWith(compareBy<LocalEndpointAddress> {
        when {
            it.isUsbTether -> 1
            it.label == "Wi-Fi" -> 0
            else -> 2
        }
    }.thenBy { it.address })
}.getOrDefault(emptyList())
