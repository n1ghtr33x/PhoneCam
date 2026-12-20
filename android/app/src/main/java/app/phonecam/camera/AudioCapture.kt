package app.phonecam.camera

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.util.Log
import app.phonecam.net.phoneNowUs
import kotlin.concurrent.thread

/** Микрофон: PCM 16 бит, моно, 48 кГц, порциями по 20 мс. */
class AudioCapture(private val onAudio: (data: ByteArray, sampleRate: Int, timestampUs: Long) -> Unit) {
    @Volatile private var running = true

    @SuppressLint("MissingPermission") // разрешение проверяет движок до создания
    private val worker = thread(name = "audio", isDaemon = true) {
        val minimum = AudioRecord.getMinBufferSize(RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
        val record = try {
            AudioRecord(MediaRecorder.AudioSource.CAMCORDER, RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT,
                maxOf(minimum, CHUNK * 4))
        } catch (e: IllegalArgumentException) {
            Log.e("PhoneCam", "Микрофон", e)
            return@thread
        }
        if (record.state != AudioRecord.STATE_INITIALIZED) {
            record.release()
            return@thread
        }
        try {
            record.startRecording()
            while (running) {
                val data = ByteArray(CHUNK)
                val read = record.read(data, 0, data.size)
                if (read <= 0) break
                // Метка — время первого сэмпла, а read возвращается после последнего.
                onAudio(if (read == data.size) data else data.copyOf(read), RATE, phoneNowUs() - read * 1_000_000L / 2 / RATE)
            }
            record.stop()
        } catch (e: IllegalStateException) {
            Log.e("PhoneCam", "Микрофон", e)
        } finally {
            record.release()
        }
    }

    fun stop() {
        running = false
        worker.join(500)
    }

    private companion object {
        const val RATE = 48_000
        const val CHUNK = RATE / 50 * 2
    }
}
