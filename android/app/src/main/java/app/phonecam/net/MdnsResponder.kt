package app.phonecam.net

import android.content.Context
import android.net.wifi.WifiManager
import android.util.Log
import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.io.IOException
import java.net.DatagramPacket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.MulticastSocket
import java.net.NetworkInterface
import kotlin.concurrent.thread

/**
 * Отвечает студии на поиск `_phonecam._tcp`. Системный NsdManager не подходит: студия спрашивает с обычного порта и
 * ждёт ответ прямо на него (RFC 6762, 6.7), а встроенный ответчик Android так делает не на всех версиях.
 */
class MdnsResponder(context: Context, private val service: String, private val instance: String, private val port: Int,
    private val text: Map<String, String>) {

    private val lock = (context.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager)
        .createMulticastLock("phonecam-mdns").apply { setReferenceCounted(false) }

    @Volatile private var socket: MulticastSocket? = null
    @Volatile private var running = false

    fun start() {
        running = true
        lock.acquire()
        thread(name = "mdns", isDaemon = true) {
            while (running) {
                try {
                    listen()
                } catch (e: IOException) {
                    if (!running) break
                    Log.w("PhoneCam", "mDNS: ${e.message}")
                    Thread.sleep(2000) // сеть пропала или сменилась
                }
            }
        }
    }

    fun stop() {
        running = false
        socket?.close()
        if (lock.isHeld) lock.release()
    }

    private fun listen() {
        val group = InetSocketAddress(InetAddress.getByName("224.0.0.251"), MDNS_PORT)
        MulticastSocket(MDNS_PORT).use { opened ->
            socket = opened
            for (network in NetworkInterface.getNetworkInterfaces()) {
                try {
                    if (network.isUp && network.supportsMulticast()) opened.joinGroup(group, network)
                } catch (e: IOException) {
                    Log.d("PhoneCam", "mDNS не слушает ${network.name}: ${e.message}")
                }
            }
            val question = encodeName(service)
            val answer = buildAnswer(service, instance, port, text)
            val packet = DatagramPacket(ByteArray(9000), 9000)
            while (running) {
                packet.length = packet.data.size
                opened.receive(packet)
                val isQuery = packet.length > 12 && packet.data[2].toInt() and 0x80 == 0
                if (!isQuery || !contains(packet.data, packet.length, question)) continue
                val target = if (packet.port == MDNS_PORT) group else InetSocketAddress(packet.address, packet.port)
                opened.send(DatagramPacket(answer, answer.size, target))
            }
        }
    }

    companion object {
        private const val MDNS_PORT = 5353
        private const val PTR = 12
        private const val TXT = 16
        private const val SRV = 33

        private fun contains(data: ByteArray, length: Int, part: ByteArray): Boolean =
            (12..length - part.size).any { start -> part.indices.all { data[start + it] == part[it] } }

        fun encodeName(name: String): ByteArray {
            val output = ByteArrayOutputStream()
            for (label in name.split('.')) {
                val bytes = label.toByteArray()
                output.write(bytes.size)
                output.write(bytes)
            }
            output.write(0)
            return output.toByteArray()
        }

        /** PTR и к нему SRV и TXT. Адрес студия берёт из самого пакета. */
        fun buildAnswer(service: String, instance: String, port: Int, text: Map<String, String>): ByteArray {
            val bytes = ByteArrayOutputStream()
            val output = DataOutputStream(bytes)
            for (value in intArrayOf(0, 0x8400, 0, 1, 0, 2)) output.writeShort(value)
            val serviceOffset = bytes.size()
            output.write(encodeName(service))

            // Имя экземпляра — одна метка не длиннее 63 байт и ссылка на имя службы.
            var label = instance.toByteArray()
            var name = instance
            while (label.size > 63) {
                name = name.dropLast(1)
                label = name.toByteArray()
            }
            val fullName = byteArrayOf(label.size.toByte()) + label +
                byteArrayOf((0xC0 or (serviceOffset shr 8)).toByte(), serviceOffset.toByte())

            fun record(type: Int, body: ByteArray) {
                output.writeShort(type)
                output.writeShort(1)
                output.writeInt(10)
                output.writeShort(body.size)
                output.write(body)
            }
            record(PTR, fullName)
            output.write(fullName)
            record(SRV, byteArrayOf(0, 0, 0, 0, (port shr 8).toByte(), port.toByte()) + encodeName("phonecam-android.local"))
            output.write(fullName)
            val pairs = ByteArrayOutputStream()
            for ((key, value) in text) {
                val pair = "$key=$value".toByteArray().let { if (it.size > 255) it.copyOf(255) else it }
                pairs.write(pair.size)
                pairs.write(pair)
            }
            record(TXT, pairs.toByteArray())
            return bytes.toByteArray()
        }
    }
}
