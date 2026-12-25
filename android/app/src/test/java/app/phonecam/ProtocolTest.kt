package app.phonecam

import app.phonecam.camera.CameraController
import app.phonecam.camera.GlRenderer
import app.phonecam.net.MdnsResponder
import app.phonecam.protocol.CameraSettings
import app.phonecam.protocol.Lens
import app.phonecam.protocol.Packet
import app.phonecam.protocol.Protocol
import org.json.JSONException
import org.json.JSONObject
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.DataInputStream
import java.io.IOException

class ProtocolTest {
    private fun bytes(vararg values: Int) = ByteArray(values.size) { values[it].toByte() }

    /** Те же байты проверяют тесты студии и iOS. */
    @Test fun headerLayout() = assertArrayEquals(
        bytes(0x50, 0x43, 0x41, 0x4D, 2, 1, 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 2, 0xAA, 0xBB),
        Packet(Protocol.VIDEO_FRAME, 1, 0x0102030405060708, bytes(0xAA, 0xBB)).encode())

    @Test fun readsPackets() {
        val data = Packet(Protocol.CONTROL, 0, 7, "{}".toByteArray()).encode()
        val input = DataInputStream((data + data).inputStream())
        repeat(2) { assertEquals("{}", String(Packet.read(input)!!.payload)) }
        assertNull(Packet.read(input))
        assertThrows(IOException::class.java) { Packet.read(DataInputStream(ByteArray(40).inputStream())) }
        assertThrows(IOException::class.java) { Packet.read(DataInputStream(data.copyOf(19).inputStream())) }
    }

    @Test fun videoConfigLayout() = assertArrayEquals(bytes(1, 7, 0x80, 4, 0x38, 30, 9), Packet.videoConfig(1920, 1080, 30, bytes(9)))

    @Test fun patchChangesOnlyGivenFields() {
        val result = CameraSettings().merged(JSONObject("""{"zoom":2,"lens":"front","unknown":5}"""))
        assertEquals(CameraSettings(zoom = 2.0, lens = Lens.FRONT), result)
        assertThrows(JSONException::class.java) { CameraSettings().merged(JSONObject("""{"lens":"fisheye"}""")) }
        assertEquals(CameraSettings(), CameraSettings.fromJson(CameraSettings().toJson()))
    }

    @Test fun mdnsAnswerMatchesStudio() {
        val answer = MdnsResponder.buildAnswer("_phonecam._tcp.local", "Pixel", 47800, mapOf("id" to "abc"))
        val text = String(answer, Charsets.ISO_8859_1)
        assertEquals(1, answer[7].toInt())
        assertEquals(2, answer[11].toInt())
        assertTrue(text.contains("Pixel") && text.contains("id=abc") && text.contains("\u00ba\u00b8")) // порт 47800
    }

    @Test fun highSpeedFramesAreThinned() {
        // 120 к/с с дрожанием меток ±1 мс → ровно 30.
        val times = (1L..120).map { it * 8_333_333 + if (it % 2 == 0L) 1_000_000 else -1_000_000 }
        var drawn = 0L
        assertEquals(30, times.count { t -> GlRenderer.isDue(t, drawn, 1_000_000_000L / 30).also { if (it) drawn = t } })
        assertTrue(GlRenderer.isDue(5, 5, 0) && GlRenderer.isDue(1, 100, 33)) // без прореживания и после смены камеры
    }

    @Test fun focusPointFollowsSensor() {
        // Левый верхний угол вертикальной картинки — левый нижний угол сенсора, повёрнутого на 90°.
        assertEquals(0f to 1f, CameraController.toSensor(0f, 0f, 90))
        assertEquals(1f to 0f, CameraController.toSensor(0f, 0f, 270))
        assertEquals(1f to 1f, CameraController.toSensor(0f, 0f, 180))
    }
}
