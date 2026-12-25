package app.phonecam.camera

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.util.Log
import android.view.Surface

/** Аппаратный H.264 без B-кадров. Android отдаёт Annex B, а SPS и PPS — отдельным буфером. */
class VideoEncoder(val width: Int, val height: Int, val fps: Int, val keyframeInterval: Int, val lowLatency: Boolean,
    bitrate: Int, private val listener: Listener) {

    interface Listener {
        fun onConfig(encoder: VideoEncoder, parameterSets: ByteArray)
        fun onFrame(data: ByteArray, keyframe: Boolean, timestampUs: Long)
        fun onEncoderError(message: String)
    }

    private val thread = HandlerThread("encoder").apply { start() }
    private val codec: MediaCodec
    private var parameterSets: ByteArray? = null
    private var configNeeded = true
    @Volatile private var released = false

    val input: Surface

    /** От съёмки до готового сжатого кадра, мс, сглажено. */
    @Volatile var encodedMs = 0.0
        private set

    init {
        val callback = object : MediaCodec.Callback() {
            override fun onInputBufferAvailable(codec: MediaCodec, index: Int) = Unit // кадры идут через Surface

            override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
                if (released) return
                try {
                    val buffer = codec.getOutputBuffer(index) ?: return
                    buffer.position(info.offset).limit(info.offset + info.size)
                    val data = ByteArray(info.size).also { buffer.get(it) }
                    codec.releaseOutputBuffer(index, false)
                    handle(data, info)
                } catch (e: IllegalStateException) {
                    if (!released) listener.onEncoderError(e.message ?: "Ошибка кодера")
                }
            }

            override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) = Unit

            override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) {
                if (!released) listener.onEncoderError(e.diagnosticInfo)
            }
        }
        codec = open(bitrate, callback)
        input = codec.createInputSurface()
        codec.start()
    }

    private fun open(bitrate: Int, callback: MediaCodec.Callback): MediaCodec {
        // Не каждый кодер принимает все пожелания, поэтому набор постепенно упрощается.
        var failure: Exception? = null
        for (level in (if (lowLatency) -1 else 0)..2) {
            val candidate = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            try {
                candidate.setCallback(callback, Handler(thread.looper))
                candidate.configure(format(bitrate, level), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
                return candidate
            } catch (e: IllegalArgumentException) {
                failure = e
            } catch (e: IllegalStateException) { // сюда входит и CodecException
                failure = e
            }
            Log.w("PhoneCam", "Кодер отклонил набор $level: ${failure.message}")
            candidate.release()
        }
        thread.quitSafely()
        throw IllegalStateException("Кодер не поддерживает $width×$height, $fps fps", failure)
    }
    private fun format(bitrate: Int, level: Int) = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height).apply {
        setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
        setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
        setInteger(MediaFormat.KEY_FRAME_RATE, fps)
        setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, keyframeInterval)
        if (level < 2) {
            setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709)
            setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED)
            setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO)
            setInteger(MediaFormat.KEY_PRIORITY, 0) // реальное время
        }
        // Просит кодер работать с запасом скорости: кадр готов раньше, но телефон греется сильнее.
        if (level < 0) setInteger(MediaFormat.KEY_OPERATING_RATE, fps * 4)
        if (level < 1) {
            setInteger(MediaFormat.KEY_LATENCY, 1)
            setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR)
            if (Build.VERSION.SDK_INT >= 29) setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
        }
    }

    private fun handle(data: ByteArray, info: MediaCodec.BufferInfo) {
        if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
            synchronized(this) {
                parameterSets = data
                configNeeded = true
            }
            return
        }
        if (data.isEmpty()) return
        encodedMs += ((SystemClock.elapsedRealtimeNanos() / 1000 - info.presentationTimeUs) / 1000.0 - encodedMs) * if (encodedMs == 0.0) 1.0 else 0.1
        val keyframe = info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
        val config = synchronized(this) {
            parameterSets.takeIf { keyframe && configNeeded }?.also { configNeeded = false }
        }
        config?.let { listener.onConfig(this, it) }
        listener.onFrame(data, keyframe, info.presentationTimeUs)
    }

    /** Новому клиенту конфигурация нужна заново вместе с ключевым кадром. */
    fun resendConfig() {
        synchronized(this) { configNeeded = true }
        requestKeyframe()
    }

    fun requestKeyframe() = setParameter(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0)

    fun setBitrate(bitsPerSecond: Int) = setParameter(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bitsPerSecond)

    private fun setParameter(key: String, value: Int) {
        if (released) return
        try {
            codec.setParameters(Bundle().apply { putInt(key, value) })
        } catch (e: IllegalStateException) {
            Log.w("PhoneCam", "$key: ${e.message}")
        }
    }

    fun release() {
        released = true
        try {
            codec.stop()
        } catch (_: IllegalStateException) {
        }
        codec.release()
        input.release()
        thread.quitSafely()
    }
}
