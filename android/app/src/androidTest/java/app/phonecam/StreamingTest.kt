package app.phonecam

import android.Manifest
import android.app.ActivityManager
import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.os.SystemClock
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.test.rule.GrantPermissionRule
import androidx.test.uiautomator.By
import androidx.test.uiautomator.BySelector
import androidx.test.uiautomator.UiDevice
import androidx.test.uiautomator.Until
import app.phonecam.net.MdnsResponder
import app.phonecam.protocol.Packet
import app.phonecam.protocol.Protocol
import org.json.JSONObject
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import java.io.DataInputStream
import java.io.File
import java.net.DatagramPacket
import java.net.Inet4Address
import java.net.InetSocketAddress
import java.net.MulticastSocket
import java.net.NetworkInterface
import java.net.Socket
import java.nio.ByteBuffer
import java.util.UUID
import kotlin.concurrent.thread

/** Ведёт себя как студия: подключается к приложению, получает видео с камеры эмулятора и меняет настройки. */
@RunWith(AndroidJUnit4::class)
class StreamingTest {
    @get:Rule val permissions: GrantPermissionRule = GrantPermissionRule.grant(*buildList {
        add(Manifest.permission.CAMERA)
        add(Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= 33) add(Manifest.permission.POST_NOTIFICATIONS)
    }.toTypedArray())

    private val device = UiDevice.getInstance(InstrumentationRegistry.getInstrumentation())
    private val shots = InstrumentationRegistry.getInstrumentation().targetContext.getExternalFilesDir(null)!!
    private var socket: Socket? = null
    private lateinit var input: DataInputStream

    @After fun close() {
        socket?.close()
    }

    private fun connect(host: String = "127.0.0.1", clientId: String = "test") {
        val deadline = SystemClock.elapsedRealtime() + 30_000
        while (true) {
            try {
                socket = Socket(host, Protocol.PORT).apply { soTimeout = 60_000 } // камера эмулятора медленная
                break
            } catch (e: java.io.IOException) {
                if (SystemClock.elapsedRealtime() > deadline) throw e
                Thread.sleep(200)
            }
        }
        input = DataInputStream(socket!!.getInputStream().buffered())
        send(JSONObject("""{"type":"hello","protocol":1,"minProtocol":1,"clientId":"$clientId","name":"Test PC"}"""))
        // Студия шлёт heartbeat независимо от видео: без него телефон через 5 секунд закрывает соединение.
        thread(isDaemon = true) {
            try {
                while (true) {
                    write(Packet(Protocol.HEARTBEAT, 0, 0, ByteArray(16)))
                    Thread.sleep(500)
                }
            } catch (_: java.io.IOException) {
            }
        }
    }

    private fun send(json: JSONObject) = write(Packet(Protocol.CONTROL, 0, 0, json.toString().toByteArray()))

    private fun set(field: String, value: Any) = send(JSONObject().put("type", "set").put("settings", JSONObject().put(field, value)))

    private fun write(packet: Packet) = synchronized(this) { socket!!.getOutputStream().write(packet.encode()) }

    /** Читает пакеты, пока условие не выполнится. */
    private fun until(what: String, seconds: Int = 90, done: (Packet) -> Boolean): Packet {
        val deadline = SystemClock.elapsedRealtime() + seconds * 1000
        while (SystemClock.elapsedRealtime() < deadline) {
            val packet = Packet.read(input) ?: throw AssertionError("Телефон закрыл соединение: $what")
            if (done(packet)) return packet
        }
        throw AssertionError("Не дождались: $what")
    }

    private fun control(type: String) = { p: Packet -> p.type == Protocol.CONTROL && JSONObject(String(p.payload)).getString("type") == type }

    private fun configSize(p: Packet) = ByteBuffer.wrap(p.payload).let { it.getShort(1).toInt() to it.getShort(3).toInt() }

    private fun config(width: Int, height: Int) = until("конфигурация $width×$height") {
        it.type == Protocol.VIDEO_CONFIG && configSize(it) == width to height
    }

    private fun frames(count: Int) {
        var seen = 0
        until("$count кадров") { if (it.type == Protocol.VIDEO_FRAME) seen++; seen >= count }
    }

    /** Ждёт элемент и в любом случае сохраняет снимок: по нему видно, что помешало. */
    private fun waitForUi(name: String, selector: BySelector) {
        val found = device.wait(Until.hasObject(selector), 45_000)
        assertTrue(device.takeScreenshot(File(shots, "$name.png")))
        assertTrue("На экране нет $selector", found == true)
    }
    @Test fun streamsCameraToComputer() {
        ActivityScenario.launch(MainActivity::class.java).use {
            connect()
            val welcome = JSONObject(String(until("welcome", done = control("welcome")).payload))
            val lenses = welcome.getJSONObject("capabilities").getJSONArray("lenses")
            assertTrue("камер: ${lenses.length()}", lenses.length() > 0)
            assertEquals(1, welcome.getInt("protocol"))

            // Фиксированная ориентация: датчик эмулятора на результат не влияет.
            set("resolution", "720p")
            set("orientation", "landscape")
            val config = config(1280, 720)
            val sets = config.payload.copyOfRange(6, config.payload.size)
            assertEquals("стартовый код и SPS", listOf(0, 0, 0, 1, 7), sets.take(4).map { it.toInt() } + (sets[4].toInt() and 0x1F))
            val key = until("ключевой кадр") { it.type == Protocol.VIDEO_FRAME }
            assertEquals("первый кадр — ключевой", Protocol.FLAG_KEYFRAME, key.flags)
            assertDecodes(sets, key.payload)

            // Часы: возраст кадра по pong должен быть разумным.
            val pong = until("pong") { it.type == Protocol.HEARTBEAT }
            assertEquals(Protocol.FLAG_PONG, pong.flags)
            val frame = until("кадр") { it.type == Protocol.VIDEO_FRAME }
            val age = (SystemClock.elapsedRealtimeNanos() / 1000 - frame.timestamp) / 1000
            assertTrue("возраст кадра $age мс", age in 0..10_000) // эмулятор рисует камеру процессором
            frames(20)
            waitForUi("main", By.textContains("Test PC"))

            set("orientation", "portrait")
            config(720, 1280)
            frames(5)

            set("mirror", true)
            set("zoom", 2)
            send(JSONObject().put("type", "focus").put("x", 0.5).put("y", 0.5))
            // Камера эмулятора может не уметь зум: тогда приложение обязано вернуть ближайшее значение.
            val zoom = minOf(2.0, lenses.getJSONObject(0).getDouble("maxZoom"))
            until("зеркало и зум в state") {
                control("state")(it) && JSONObject(String(it.payload)).getJSONObject("settings").let { s ->
                    s.getBoolean("mirror") && s.getDouble("zoom") == zoom
                }
            }

            set("audio", true)
            val audio = until("формат звука") { it.type == Protocol.AUDIO_CONFIG }
            assertEquals(48_000, ByteBuffer.wrap(audio.payload).getInt(2))
            until("звук") { it.type == Protocol.AUDIO_FRAME && it.payload.size == 1920 }

            // Свёрнутое приложение продолжает передавать видео.
            device.pressHome()
            device.wait(Until.gone(By.pkg("app.phonecam")), 5000)
            SystemClock.sleep(1000) // кадры, накопленные до сворачивания, не считаются
            val hiddenAt = SystemClock.elapsedRealtimeNanos() / 1000
            until("кадр из фона") { it.type == Protocol.VIDEO_FRAME && it.timestamp > hiddenAt }
            frames(20)

            send(JSONObject().put("type", "bye"))
        }
    }

    /** Смахнули из недавних: камера и передача должны остановиться, хотя свёрнутое приложение работает дальше. */
    @Test fun stopsWhenClosedFromRecents() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        ActivityScenario.launch(MainActivity::class.java).use {
            connect()
            frames(5)
            device.pressHome()
            device.wait(Until.gone(By.pkg("app.phonecam")), 5000)
            frames(20)
            context.getSystemService(ActivityManager::class.java).appTasks.forEach { it.finishAndRemoveTask() }

            val deadline = SystemClock.elapsedRealtime() + 15_000
            var closed = false
            while (!closed && SystemClock.elapsedRealtime() < deadline)
                closed = try { Packet.read(input) == null } catch (_: java.io.IOException) { true }
            assertTrue("Телефон продолжает передавать", closed)
            val engine = Engine.get(context)
            while (engine.state.value.status.camera != "stopped" && SystemClock.elapsedRealtime() < deadline) Thread.sleep(100)
            assertEquals("stopped", engine.state.value.status.camera)
        }
    }

    /** Адрес телефона в Wi-Fi. Соединение на него приложение видит как сетевое, а не как USB. */
    private fun wifiAddress(): Inet4Address {
        val deadline = SystemClock.elapsedRealtime() + 60_000
        while (SystemClock.elapsedRealtime() < deadline) {
            NetworkInterface.getByName("wlan0")?.takeIf { it.isUp }?.inetAddresses?.toList()
                ?.filterIsInstance<Inet4Address>()?.firstOrNull()?.let { return it }
            Thread.sleep(500)
        }
        throw AssertionError("Нет Wi-Fi")
    }

    /** Спрашивает так же, как студия. Возвращает true, если телефон ответил. */
    private fun discovers(target: InetSocketAddress, seconds: Int = 20): Boolean {
        val query = byteArrayOf(0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0) + MdnsResponder.encodeName(Protocol.SERVICE) +
            byteArrayOf(0, 12, 0x80.toByte(), 1)
        val deadline = SystemClock.elapsedRealtime() + seconds * 1000
        while (SystemClock.elapsedRealtime() < deadline) {
            try {
                MulticastSocket(InetSocketAddress(wifiAddress(), 0)).use { studio ->
                    studio.networkInterface = NetworkInterface.getByName("wlan0")
                    studio.soTimeout = 1000
                    studio.send(DatagramPacket(query, query.size, target))
                    val answer = DatagramPacket(ByteArray(9000), 9000)
                    studio.receive(answer)
                    if (String(answer.data, 0, answer.length, Charsets.ISO_8859_1).contains("_phonecam")) return true
                }
            } catch (_: java.io.IOException) {
                Thread.sleep(300)
            }
        }
        return false
    }

    @Test fun connectsOverWifiAfterApproval() {
        val id = UUID.randomUUID().toString()
        ActivityScenario.launch(MainActivity::class.java).use {
            connect(wifiAddress().hostAddress!!, id)
            until("запрос разрешения", done = control("pending"))
            waitForUi("approve", By.text("Разрешить"))
            device.findObject(By.text("Разрешить")).click()
            until("welcome", done = control("welcome"))
            frames(5)
            socket!!.close()

            // Второй раз телефон уже не спрашивает.
            connect(wifiAddress().hostAddress!!, id)
            val first = until("ответ") { it.type == Protocol.CONTROL }
            assertEquals("welcome", JSONObject(String(first.payload)).getString("type"))
            send(JSONObject().put("type", "bye"))
        }
    }

    @Test fun isFoundAgainAfterWifiReturns() {
        val multicast = InetSocketAddress("224.0.0.251", 5353)
        val own = { InetSocketAddress(wifiAddress(), Protocol.PORT) } // сюда приходит широковещательный запрос
        ActivityScenario.launch(MainActivity::class.java).use {
            assertTrue("не найден", discovers(multicast))
            assertTrue("не найден без multicast", discovers(own()))
            device.executeShellCommand("svc wifi disable")
            try {
                SystemClock.sleep(3000)
            } finally {
                device.executeShellCommand("svc wifi enable")
            }
            assertTrue("не найден после возврата Wi-Fi", discovers(multicast, 60))
            assertTrue("не найден без multicast после возврата Wi-Fi", discovers(own()))
            connect(wifiAddress().hostAddress!!, UUID.randomUUID().toString())
            until("запрос разрешения", done = control("pending"))
        }
    }

    @Test fun showsSettings() {
        ActivityScenario.launch(MainActivity::class.java).use {
            waitForUi("start", By.desc("Настройки"))
            device.findObject(By.desc("Настройки")).click()
            waitForUi("settings", By.text("Объектив"))
            assertTrue("редкие настройки должны быть свёрнуты", !device.hasObject(By.text("Битрейт")))
        }
    }

    private fun scrollTo(text: String) = repeat(4) {
        if (!device.hasObject(By.text(text))) device.swipe(device.displayWidth / 2, device.displayHeight * 3 / 4,
            device.displayWidth / 2, device.displayHeight / 3, 30)
    }

    /** Проверка 60 к/с на время перезапускает камеру: после неё видео должно продолжиться как раньше. */
    @Test fun listsModesAndProbes60() {
        ActivityScenario.launch(MainActivity::class.java).use {
            connect()
            until("welcome", done = control("welcome"))
            set("lens", "front") // у неё в эмуляторе есть 1080p
            frames(5)
            waitForUi("start2", By.desc("Настройки"))
            device.findObject(By.desc("Настройки")).click()
            waitForUi("video", By.text("Зеркально"))
            scrollTo("Дополнительно")
            device.findObject(By.text("Дополнительно")).click()
            scrollTo("Проверить 1080p 60 к/с")
            waitForUi("timings", By.textContains("сжатие"))
            device.findObject(By.text("Режимы камеры")).click()
            waitForUi("modes", By.textContains("Частоты:"))
            device.findObject(By.text("Закрыть")).click()
            device.wait(Until.findObject(By.text("Проверить 1080p 60 к/с")), 5000).click()
            waitForUi("probe", By.textContains("просили 60"))
            val now = SystemClock.elapsedRealtimeNanos() / 1000
            until("кадр после проверки") { it.type == Protocol.VIDEO_FRAME && it.timestamp > now }
            frames(20)
            send(JSONObject().put("type", "bye"))
        }
    }

    private fun assertDecodes(parameterSets: ByteArray, frame: ByteArray) {
        val decoder = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
        try {
            val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, 1280, 720)
            decoder.configure(format, null, null, 0)
            decoder.start()
            for ((data, flags) in listOf(parameterSets to MediaCodec.BUFFER_FLAG_CODEC_CONFIG, frame to 0, ByteArray(0) to MediaCodec.BUFFER_FLAG_END_OF_STREAM)) {
                val index = decoder.dequeueInputBuffer(5_000_000)
                assertTrue(index >= 0)
                decoder.getInputBuffer(index)!!.put(data)
                decoder.queueInputBuffer(index, 0, data.size, 0, flags)
            }
            val info = MediaCodec.BufferInfo()
            val deadline = SystemClock.elapsedRealtime() + 10_000
            while (SystemClock.elapsedRealtime() < deadline) {
                val index = decoder.dequeueOutputBuffer(info, 100_000)
                if (index >= 0 && info.size > 0) return
                if (index >= 0) decoder.releaseOutputBuffer(index, false)
            }
            throw AssertionError("Кадр не декодируется")
        } finally {
            decoder.release()
        }
    }
}
