package app.phonecam.net

import android.os.SystemClock
import app.phonecam.protocol.CameraSettings
import app.phonecam.protocol.DeviceInfo
import app.phonecam.protocol.LensCapability
import app.phonecam.protocol.Packet
import app.phonecam.protocol.PhoneStatus
import app.phonecam.protocol.Protocol
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.DataInputStream
import java.io.IOException
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.ByteBuffer
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread

data class ClientSummary(val name: String, val isUsb: Boolean)

data class PendingClient(val id: String, val name: String)

/** Часы телефона: микросекунды с загрузки, идут и во сне. */
fun phoneNowUs(): Long = SystemClock.elapsedRealtimeNanos() / 1000

/** TCP-сервер: handshake, раздача кадров одному клиенту и контроль очереди отправки. */
class StreamServer(private val port: Int, private val listener: Listener, @Volatile private var snapshot: Snapshot,
    trusted: Set<String>) {

    data class Snapshot(val device: DeviceInfo, val lenses: List<LensCapability>, val settings: CameraSettings, val status: PhoneStatus)

    /** Вызывается на потоках сервера. */
    interface Listener {
        fun onServerError(message: String?)
        fun onClient(client: ClientSummary?)
        fun onPending(pending: PendingClient?)
        fun onTrusted(trusted: Set<String>)
        fun onSet(patch: JSONObject)
        fun onFocus(x: Double, y: Double)
        /** Клиенту нужны конфигурация и ключевой кадр. */
        fun onNeedConfig()
        fun onNeedKeyframe()
        fun onBitrate(bitsPerSecond: Int)
    }

    private val lock = Any()
    private val clients = mutableListOf<Client>()
    private val trusted = trusted.toMutableSet()
    private var active: Client? = null
    private var server: ServerSocket? = null
    @Volatile private var running = false

    private var waitingForKeyframe = true
    private var audioConfigured = false
    private var lastVideoSent = 0L
    private var targetBitrate = snapshot.settings.bitrateKbps * 1000
    private var currentBitrate = targetBitrate

    fun start() {
        if (running) return
        running = true
        thread(name = "server", isDaemon = true) {
            while (running) {
                try {
                    val socket = ServerSocket()
                    synchronized(lock) {
                        if (!running) {
                            socket.close()
                            return@thread
                        }
                        server = socket
                    }
                    socket.reuseAddress = true
                    socket.bind(InetSocketAddress(port))
                    listener.onServerError(null)
                    while (running) accept(socket.accept())
                } catch (e: IOException) {
                    if (!running) break
                    listener.onServerError("Не удалось открыть порт $port")
                    Thread.sleep(2000)
                }
            }
        }
    }

    fun stop(reason: String) {
        running = false
        val closing = synchronized(lock) {
            server?.close()
            server = null
            clients.toList()
        }
        closing.forEach { it.closeAfter(JSONObject().put("type", "bye").put("reason", reason)) }
    }

    fun resolvePending(id: String, allow: Boolean) {
        val client = synchronized(lock) { clients.firstOrNull { it.pending && it.id == id } } ?: return
        client.pending = false
        if (allow) {
            val all = synchronized(lock) {
                trusted += id
                trusted.toSet()
            }
            listener.onTrusted(all)
            // Пока решали, телефон мог занять другой ПК.
            activate(client)
        } else {
            client.closeAfter(reject("denied", "Доступ отклонён на телефоне"))
        }
        reportPending()
    }

    fun forgetTrusted() {
        synchronized(lock) { trusted.clear() }
        listener.onTrusted(emptySet())
    }

    fun update(new: Snapshot, force: Boolean = false) {
        val changed = force || new.settings != snapshot.settings || new.status != snapshot.status
        snapshot = new
        val target = new.settings.bitrateKbps * 1000
        val client = synchronized(lock) {
            if (target != targetBitrate) {
                targetBitrate = target
                changeBitrate(target)
            }
            active
        }
        if (changed) {
            client?.sendControl(JSONObject().put("type", "state").put("settings", new.settings.toJson()).put("status", new.status.toJson()))
        }
    }

    // ---------------------------------------------------------------- данные

    fun sendConfig(width: Int, height: Int, fps: Int, parameterSets: ByteArray) {
        val client = synchronized(lock) { active } ?: return
        client.send(Packet(Protocol.VIDEO_CONFIG, 0, phoneNowUs(), Packet.videoConfig(width, height, fps, parameterSets)))
    }

    fun sendFrame(data: ByteArray, keyframe: Boolean, timestampUs: Long) {
        synchronized(lock) {
            val client = active ?: return
            if (waitingForKeyframe) {
                if (!keyframe) return
                waitingForKeyframe = false
            }
            // Очередь длиннее ~200 мс: старые кадры бесполезны, ждём новый ключевой.
            if (client.pendingBytes.get() > maxOf(currentBitrate / 8 / 5, 200_000)) {
                waitingForKeyframe = true
                changeBitrate(reduced())
                thread(isDaemon = true) {
                    Thread.sleep(100) // очередь должна опустеть, иначе ключевой кадр отбросится тоже
                    listener.onNeedKeyframe()
                }
                return
            }
            lastVideoSent = timestampUs
            client.send(Packet(Protocol.VIDEO_FRAME, if (keyframe) Protocol.FLAG_KEYFRAME else 0, timestampUs, data))
        }
    }

    fun sendAudio(data: ByteArray, sampleRate: Int, timestampUs: Long) {
        synchronized(lock) {
            val client = active ?: return
            if (!audioConfigured) {
                audioConfigured = true
                client.send(Packet(Protocol.AUDIO_CONFIG, 0, timestampUs, Packet.audioConfig(1, sampleRate)))
            }
            client.send(Packet(Protocol.AUDIO_FRAME, 0, timestampUs, data))
        }
    }

    // ------------------------------------------------------------ подключения

    private fun accept(socket: Socket) {
        val client = Client(socket)
        synchronized(lock) { clients += client }
        client.start()
    }

    private fun handle(client: Client, packet: Packet) {
        when (packet.type) {
            Protocol.HEARTBEAT -> if (packet.flags and Protocol.FLAG_PONG == 0) {
                client.send(Packet(Protocol.HEARTBEAT, Protocol.FLAG_PONG, phoneNowUs(), packet.payload))
                if (packet.payload.size >= 16) updateCongestion(client, ByteBuffer.wrap(packet.payload).getLong(8))
            }
            Protocol.CONTROL -> {
                val json = try {
                    JSONObject(String(packet.payload))
                } catch (e: JSONException) {
                    if (!client.accepted) client.closeAfter(reject("bad_request", "Неверное сообщение"))
                    return
                }
                handle(client, json)
            }
        }
    }

    private fun handle(client: Client, json: JSONObject) {
        val type = json.optString("type")
        if (type == "hello") return hello(client, json)
        if (type == "bye") return client.close()
        if (!client.accepted) return
        when (type) {
            "keyframe" -> listener.onNeedConfig()
            "set" -> json.optJSONObject("settings")?.let(listener::onSet)
            "focus" -> {
                val x = json.optDouble("x")
                val y = json.optDouble("y")
                if (x in 0.0..1.0 && y in 0.0..1.0) listener.onFocus(x, y)
            }
        }
    }

    private fun hello(client: Client, json: JSONObject) {
        if (client.accepted || client.pending) return
        val version = json.optInt("protocol", -1)
        val id = json.optString("clientId")
        if (version < 0 || id.isEmpty()) return client.closeAfter(reject("bad_request", "Неверное приветствие"))
        if (json.optInt("minProtocol", version) > Protocol.VERSION || version < Protocol.MIN_VERSION)
            return client.closeAfter(reject("version", "Обновите PhoneCam на телефоне и на компьютере"))
        client.id = id
        client.name = json.optString("name", "ПК").take(64)
        if (client.isLoopback || synchronized(lock) { id in trusted }) return activate(client)
        synchronized(lock) { active }?.let { if (it.id != id) return client.closeAfter(busy(it)) }
        client.pending = true
        client.sendControl(JSONObject().put("type", "pending"))
        reportPending()
    }

    private fun busy(by: Client) = reject("busy", "Телефон занят: ${by.name}")

    private fun reject(reason: String, message: String) =
        JSONObject().put("type", "reject").put("reason", reason).put("message", message)

    private fun activate(client: Client) {
        val replaced: Client?
        synchronized(lock) {
            val current = active
            if (current != null && current !== client && current.id != client.id) {
                client.closeAfter(busy(current))
                return
            }
            replaced = current.takeIf { it !== client }
            val s = snapshot
            // welcome уходит раньше, чем соединение начнёт получать кадры.
            client.sendControl(JSONObject()
                .put("type", "welcome")
                .put("protocol", Protocol.VERSION)
                .put("device", s.device.toJson())
                .put("capabilities", JSONObject().put("lenses", JSONArray(s.lenses.map { it.toJson() })))
                .put("settings", s.settings.toJson())
                .put("status", s.status.toJson()))
            client.accepted = true
            active = client
            waitingForKeyframe = true
            audioConfigured = false
            lastVideoSent = 0
            changeBitrate(targetBitrate)
        }
        replaced?.closeAfter(JSONObject().put("type", "bye").put("reason", "replaced"))
        listener.onClient(ClientSummary(client.name, client.isLoopback))
        listener.onNeedConfig()
    }

    private fun closed(client: Client) {
        val wasActive = synchronized(lock) {
            clients -= client
            (active === client).also { if (it) active = null }
        }
        if (client.pending) reportPending()
        if (wasActive) listener.onClient(null)
    }

    private fun reportPending() = listener.onPending(synchronized(lock) {
        clients.firstOrNull { it.pending }?.let { PendingClient(it.id, it.name) }
    })

    // -------------------------------------------------------- адаптация к сети

    private fun updateCongestion(client: Client, lastReceived: Long) = synchronized(lock) {
        if (client !== active || lastReceived <= 0 || lastVideoSent <= 0) return@synchronized
        val backlog = lastVideoSent - lastReceived
        if (backlog > 300_000) changeBitrate(reduced())
        else if (backlog < 150_000 && currentBitrate < targetBitrate)
            changeBitrate(minOf(currentBitrate + targetBitrate / 20, targetBitrate))
    }

    private fun reduced() = maxOf(currentBitrate / 10 * 7, minOf(1_000_000, targetBitrate))

    private fun changeBitrate(value: Int) {
        if (value == currentBitrate) return
        currentBitrate = value
        listener.onBitrate(value)
    }

    /** Одно соединение: поток чтения и поток отправки. */
    private inner class Client(private val socket: Socket) {
        val isLoopback = socket.inetAddress.isLoopbackAddress // adb подключается через loopback
        val pendingBytes = AtomicInteger()
        @Volatile var id = ""
        @Volatile var name = ""
        @Volatile var accepted = false
        @Volatile var pending = false

        private val queue = LinkedBlockingQueue<ByteArray>()
        private val closed = AtomicBoolean()
        @Volatile private var finishing = false

        fun start() {
            socket.tcpNoDelay = true
            socket.sendBufferSize = 256 * 1024 // большой буфер ядра прятал бы задержку
            socket.soTimeout = 5000 // ПК шлёт heartbeat дважды в секунду
            thread(name = "client-read", isDaemon = true) {
                try {
                    val input = DataInputStream(socket.getInputStream().buffered())
                    while (true) handle(this, Packet.read(input) ?: break)
                } catch (_: IOException) {
                    // разрыв или тайм-аут: закрываем ниже
                } finally {
                    close()
                }
            }
            thread(name = "client-write", isDaemon = true) {
                try {
                    val output = socket.getOutputStream()
                    while (!closed.get()) {
                        val data = queue.poll(200, TimeUnit.MILLISECONDS)
                        if (data == null) {
                            if (finishing) break
                            continue
                        }
                        output.write(data)
                        pendingBytes.addAndGet(-data.size)
                    }
                    if (finishing) {
                        socket.shutdownOutput()
                        Thread.sleep(200) // даём ПК дочитать прощание
                    }
                } catch (_: IOException) {
                } finally {
                    close()
                }
            }
        }

        fun send(packet: Packet) {
            if (closed.get() || finishing) return
            val data = packet.encode()
            pendingBytes.addAndGet(data.size)
            queue.add(data)
        }

        fun sendControl(json: JSONObject) = send(Packet(Protocol.CONTROL, 0, phoneNowUs(), json.toString().toByteArray()))

        fun closeAfter(json: JSONObject) {
            sendControl(json)
            finishing = true
        }

        fun close() {
            if (!closed.compareAndSet(false, true)) return
            try {
                socket.close()
            } catch (_: IOException) {
            }
            closed(this)
        }
    }
}
