package app.phonecam.protocol

import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.nio.ByteBuffer

/** Формат описан в /protocol/PROTOCOL.md. */
object Protocol {
    const val VERSION = 1
    const val MIN_VERSION = 1
    const val PORT = 47800
    const val SERVICE = "_phonecam._tcp.local"
    const val HEADER_SIZE = 18
    const val MAX_PAYLOAD = 16 * 1024 * 1024
    const val MAGIC = 0x5043414D // «PCAM»

    const val VIDEO_CONFIG = 1
    const val VIDEO_FRAME = 2
    const val AUDIO_CONFIG = 3
    const val AUDIO_FRAME = 4
    const val CONTROL = 5
    const val HEARTBEAT = 6

    const val FLAG_KEYFRAME = 1
    const val FLAG_PONG = 1
}

/** [timestamp] — микросекунды монотонных часов телефона. */
class Packet(val type: Int, val flags: Int, val timestamp: Long, val payload: ByteArray) {

    fun encode(): ByteArray = ByteBuffer.allocate(Protocol.HEADER_SIZE + payload.size)
        .putInt(Protocol.MAGIC)
        .put(type.toByte())
        .put(flags.toByte())
        .putLong(timestamp)
        .putInt(payload.size)
        .put(payload)
        .array()

    companion object {
        /** null — поток закрыт на границе пакета. */
        fun read(input: DataInputStream): Packet? {
            val first = input.read()
            if (first < 0) return null
            val header = ByteArray(Protocol.HEADER_SIZE)
            header[0] = first.toByte()
            input.readFully(header, 1, header.size - 1)
            val buffer = ByteBuffer.wrap(header)
            if (buffer.getInt() != Protocol.MAGIC) throw IOException("Неверная сигнатура пакета")
            val type = buffer.get().toInt() and 0xFF
            val flags = buffer.get().toInt() and 0xFF
            val timestamp = buffer.getLong()
            val length = buffer.getInt()
            if (length < 0 || length > Protocol.MAX_PAYLOAD) throw IOException("Слишком большой пакет")
            val payload = ByteArray(length)
            try {
                input.readFully(payload)
            } catch (e: EOFException) {
                throw IOException("Обрезанный пакет", e)
            }
            return Packet(type, flags, timestamp, payload)
        }

        fun videoConfig(width: Int, height: Int, fps: Int, parameterSets: ByteArray): ByteArray =
            ByteBuffer.allocate(6 + parameterSets.size)
                .put(1) // H.264
                .putShort(width.toShort())
                .putShort(height.toShort())
                .put(fps.toByte())
                .put(parameterSets)
                .array()

        fun audioConfig(channels: Int, sampleRate: Int): ByteArray =
            ByteBuffer.allocate(6).put(1).put(channels.toByte()).putInt(sampleRate).array()
    }
}
