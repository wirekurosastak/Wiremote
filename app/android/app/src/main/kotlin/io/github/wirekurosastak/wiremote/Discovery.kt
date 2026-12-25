package io.github.wirekurosastak.wiremote

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import java.net.Inet4Address

/** Finds PCs that announce _wiremote._tcp with Android's own mDNS. Used on the main thread. */
class Discovery(context: Context, private val onFound: (Map<String, Any>) -> Unit) {
    private val nsd = context.getSystemService(NsdManager::class.java)
    private var listener: NsdManager.DiscoveryListener? = null
    /** Android resolves only one service at a time. */
    private val waiting = ArrayDeque<NsdServiceInfo>()
    private var resolving = false

    fun start() {
        if (listener != null) return
        val l = object : NsdManager.DiscoveryListener {
            override fun onDiscoveryStarted(type: String) {}
            override fun onDiscoveryStopped(type: String) {}
            override fun onStartDiscoveryFailed(type: String, code: Int) { synchronized(waiting) { if (listener === this) listener = null } }
            override fun onStopDiscoveryFailed(type: String, code: Int) {}
            override fun onServiceLost(info: NsdServiceInfo) {}
            override fun onServiceFound(info: NsdServiceInfo) {
                synchronized(waiting) { if (waiting.size < 50) waiting.add(info) }
                resolveNext()
            }
        }
        listener = l
        nsd.discoverServices("_wiremote._tcp", NsdManager.PROTOCOL_DNS_SD, l)
    }

    fun stop() {
        val l = listener ?: return
        listener = null
        synchronized(waiting) { waiting.clear() }
        try { nsd.stopServiceDiscovery(l) } catch (e: IllegalArgumentException) { } // it never really started
    }

    @Suppress("DEPRECATION") // the replacement needs Android 14
    private fun resolveNext() {
        val next = synchronized(waiting) {
            if (resolving) return
            waiting.removeFirstOrNull()?.also { resolving = true }
        } ?: return
        nsd.resolveService(next, object : NsdManager.ResolveListener {
            override fun onResolveFailed(info: NsdServiceInfo, code: Int) = done()
            override fun onServiceResolved(info: NsdServiceInfo) {
                val id = info.attributes["id"]?.toString(Charsets.US_ASCII)
                val host = info.host
                if (id != null && host is Inet4Address) {
                    onFound(mapOf("id" to id, "name" to info.serviceName, "host" to host.hostAddress!!, "port" to info.port))
                }
                done()
            }
            private fun done() {
                synchronized(waiting) { resolving = false }
                resolveNext()
            }
        })
    }
}
