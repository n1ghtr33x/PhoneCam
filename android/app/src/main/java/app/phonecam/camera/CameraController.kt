package app.phonecam.camera

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Rect
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraAccessException
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraConstrainedHighSpeedCaptureSession
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CameraMetadata
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.params.MeteringRectangle
import android.hardware.camera2.params.OutputConfiguration
import android.hardware.camera2.params.SessionConfiguration
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.util.Log
import android.util.Range
import android.util.Size
import android.view.Surface
import app.phonecam.protocol.CameraSettings
import app.phonecam.protocol.FormatCapability
import app.phonecam.protocol.Lens
import app.phonecam.protocol.LensCapability
import app.phonecam.protocol.Resolution
import app.phonecam.protocol.Stabilization
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * Объектив в понятиях протокола. На многих телефонах сверхширокий и теле доступны только через общую камеру
 * и масштаб, тогда [baseZoom] — масштаб, с которого этот объектив начинается.
 */
class CameraLens(val lens: Lens, val cameraId: String, val baseZoom: Float, val capability: LensCapability,
    val characteristics: CameraCharacteristics) {
    val isFront get() = lens == Lens.FRONT
    val sensorOrientation get() = characteristics.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 90

    /** Скоростной режим 720p: есть не у каждого телефона. */
    val highSpeedRange get() = CameraController.highSpeedRange(characteristics)

    /** Без скоростного режима такую частоту при 720p не получить. */
    fun needsHighSpeed(fps: Int) = fps > CameraController.normalFps(characteristics, Resolution.HD720)
}

/** Camera2. Все операции выполняются на своём потоке. */
class CameraController(context: Context, private val listener: Listener) {

    interface Listener {
        /** running, interrupted, stopped. */
        fun onCameraState(state: String)
        /** Скоростной режим не включился: нужно открыть камеру обычным способом. */
        fun onHighSpeedFailed()
    }

    private val manager = context.getSystemService(Context.CAMERA_SERVICE) as CameraManager
    private val thread = HandlerThread("camera").apply { start() }
    private val handler = Handler(thread.looper)

    val lenses: List<CameraLens> = findLenses()

    private var lens: CameraLens? = null
    private var output: Surface? = null
    private var settings = CameraSettings()
    private var highSpeed = false
    private var device: CameraDevice? = null
    private var session: CameraCaptureSession? = null
    private var opening = false
    private var wanted = false
    private var focusRegion: MeteringRectangle? = null

    /** Открывает камеру или переключает её. Размер кадра задаёт поверхность. */
    fun open(lens: CameraLens, output: Surface, settings: CameraSettings, highSpeed: Boolean) = handler.post {
        wanted = true
        val sameCamera = this.lens?.cameraId == lens.cameraId && device != null
        this.lens = lens
        this.output = output
        this.settings = settings
        this.highSpeed = highSpeed
        focusRegion = null
        if (sameCamera) createSession() else {
            closeDevice()
            openDevice()
        }
    }

    fun update(settings: CameraSettings) = handler.post {
        val old = this.settings
        this.settings = settings
        if (settings.afLock != old.afLock) trigger(if (settings.afLock) CameraMetadata.CONTROL_AF_TRIGGER_START else CameraMetadata.CONTROL_AF_TRIGGER_CANCEL)
        repeat()
    }

    fun close() = handler.post {
        wanted = false
        handler.removeCallbacks(retry)
        closeDevice()
        listener.onCameraState("stopped")
    }

    /** Точка 0…1 на вертикальной неотражённой картинке, как её видит человек. */
    fun focus(x: Float, y: Float) = handler.post {
        val lens = lens ?: return@post
        val active = lens.characteristics.get(CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE) ?: return@post
        val (sx, sy) = toSensor(x, y, lens.sensorOrientation)
        // Видеокадр 16:9 вырезается из середины сенсора.
        val crop = visibleArea(active)
        val size = (crop.width() * 0.12f).toInt()
        val cx = crop.left + (sx * crop.width()).toInt()
        val cy = crop.top + (sy * crop.height()).toInt()
        val region = Rect((cx - size / 2).coerceIn(0, active.width() - size), (cy - size / 2).coerceIn(0, active.height() - size), 0, 0)
        focusRegion = MeteringRectangle(region.left, region.top, size, size, MeteringRectangle.METERING_WEIGHT_MAX - 1)
        trigger(CameraMetadata.CONTROL_AF_TRIGGER_CANCEL)
        repeat()
        trigger(CameraMetadata.CONTROL_AF_TRIGGER_START)
        handler.removeCallbacks(endFocus)
        if (!settings.afLock) handler.postDelayed(endFocus, 3000)
    }

    fun release() {
        handler.post { closeDevice() }
        thread.quitSafely()
    }

    private val endFocus: Runnable = Runnable {
        trigger(CameraMetadata.CONTROL_AF_TRIGGER_CANCEL)
        repeat()
    }

    private val retry: Runnable = Runnable { if (wanted && device == null) openDevice() }

    @SuppressLint("MissingPermission") // разрешение проверяет движок
    private fun openDevice() {
        val lens = lens ?: return
        if (opening) return
        opening = true
        try {
            manager.openCamera(lens.cameraId, object : CameraDevice.StateCallback() {
                override fun onOpened(camera: CameraDevice) {
                    opening = false
                    // Пока камера открывалась, её могли закрыть или сменить.
                    if (!wanted || this@CameraController.lens?.cameraId != camera.id) {
                        camera.close()
                        if (wanted) openDevice()
                        return
                    }
                    device = camera
                    createSession()
                }

                override fun onDisconnected(camera: CameraDevice) = lost(camera)

                override fun onError(camera: CameraDevice, error: Int) {
                    Log.e("PhoneCam", "Ошибка камеры $error")
                    lost(camera)
                    if (highSpeed) highSpeedFailed(null)
                }
            }, handler)
        } catch (e: CameraAccessException) {
            opening = false
            failed(e)
        } catch (e: SecurityException) {
            opening = false
            failed(e)
        } catch (e: IllegalArgumentException) {
            opening = false
            failed(e)
        }
    }

    /** Камеру забрало другое приложение: пробуем вернуть. */
    private fun lost(camera: CameraDevice) {
        opening = false
        camera.close()
        if (device === camera || device == null) {
            device = null
            session = null
            if (wanted) failed(null)
        }
    }

    private fun failed(e: Exception?) {
        if (e != null) Log.w("PhoneCam", "Камера недоступна: ${e.message}")
        listener.onCameraState("interrupted")
        handler.removeCallbacks(retry)
        handler.postDelayed(retry, 1500)
    }

    private fun closeDevice() {
        session = null
        device?.close()
        device = null
    }

    @Suppress("DEPRECATION") // новая сигнатура есть только с Android 9
    private fun createSession() {
        val camera = device ?: return
        val surface = output ?: return
        val fast = highSpeed
        val broken = { e: Exception? -> if (fast) highSpeedFailed(e) else failed(e) }
        try {
            val callback = object : CameraCaptureSession.StateCallback() {
                override fun onConfigured(created: CameraCaptureSession) {
                    // Пока сессия создавалась, режим могли сменить: её место займёт следующая.
                    if (device !== camera || fast != highSpeed) return
                    session = created
                    repeat()
                    if (settings.afLock) trigger(CameraMetadata.CONTROL_AF_TRIGGER_START)
                    listener.onCameraState("running")
                }

                override fun onConfigureFailed(failed: CameraCaptureSession) {
                    if (device === camera && fast == highSpeed) broken(null)
                }
            }
            if (fast) camera.createConstrainedHighSpeedCaptureSession(listOf(surface), callback, handler)
            else if (Build.VERSION.SDK_INT >= 28) {
                // Частоту, которой нет в списке, часть телефонов включает, только если знает о ней до начала съёмки.
                val config = SessionConfiguration(SessionConfiguration.SESSION_REGULAR, listOf(OutputConfiguration(surface)), { handler.post(it) }, callback)
                if (isUndeclared(lens?.characteristics, settings.fps)) request()?.let { config.sessionParameters = it.build() }
                camera.createCaptureSession(config)
            } else camera.createCaptureSession(listOf(surface), callback, handler)
        } catch (e: CameraAccessException) {
            broken(e)
        } catch (e: IllegalStateException) {
            broken(e)
        } catch (e: IllegalArgumentException) {
            broken(e)
        } catch (e: UnsupportedOperationException) {
            broken(e)
        }
    }

    private fun highSpeedFailed(e: Exception?) {
        Log.w("PhoneCam", "Скоростной режим не включился: ${e?.message}")
        session = null
        highSpeed = false // повторный отказ о том же не нужен
        listener.onHighSpeedFailed()
    }

    private fun request(): CaptureRequest.Builder? {
        val camera = device ?: return null
        val lens = lens ?: return null
        val c = lens.characteristics
        val s = settings
        return camera.createCaptureRequest(CameraDevice.TEMPLATE_RECORD).apply {
            addTarget(output ?: return null)
            set(CaptureRequest.CONTROL_MODE, CameraMetadata.CONTROL_MODE_AUTO)
            set(CaptureRequest.CONTROL_AE_MODE, CameraMetadata.CONTROL_AE_MODE_ON)
            set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, lens.highSpeedRange?.takeIf { highSpeed } ?: fpsRange(c, s.fps))
            set(CaptureRequest.CONTROL_AE_LOCK, s.aeLock)
            set(CaptureRequest.CONTROL_AWB_LOCK, s.wbLock)
            val step = c.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_STEP)?.toDouble() ?: 0.0
            val range = c.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_RANGE)
            if (step > 0 && range != null)
                set(CaptureRequest.CONTROL_AE_EXPOSURE_COMPENSATION, (s.exposureBias / step).roundToInt().coerceIn(range.lower, range.upper))
            val modes = c.get(CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES) ?: intArrayOf()
            val region = focusRegion
            set(CaptureRequest.CONTROL_AF_MODE, when {
                region != null && CameraMetadata.CONTROL_AF_MODE_AUTO in modes -> CameraMetadata.CONTROL_AF_MODE_AUTO
                CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_VIDEO in modes -> CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_VIDEO
                else -> modes.firstOrNull() ?: CameraMetadata.CONTROL_AF_MODE_OFF
            })
            if (region != null) {
                if ((c.get(CameraCharacteristics.CONTROL_MAX_REGIONS_AF) ?: 0) > 0) set(CaptureRequest.CONTROL_AF_REGIONS, arrayOf(region))
                if ((c.get(CameraCharacteristics.CONTROL_MAX_REGIONS_AE) ?: 0) > 0) set(CaptureRequest.CONTROL_AE_REGIONS, arrayOf(region))
            }
            if (lens.capability.hasTorch)
                set(CaptureRequest.FLASH_MODE, if (s.torch > 0.01) CameraMetadata.FLASH_MODE_TORCH else CameraMetadata.FLASH_MODE_OFF)
            val stabilized = !highSpeed && s.stabilization != Stabilization.OFF && Stabilization.STANDARD in lens.capability.stabilization
            set(CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE,
                if (stabilized) CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON else CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_OFF)
            val zoom = lens.baseZoom * s.zoom.toFloat().coerceIn(1f, lens.capability.maxZoom.toFloat())
            if (Build.VERSION.SDK_INT >= 30 && c.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE) != null) {
                set(CaptureRequest.CONTROL_ZOOM_RATIO, zoom)
            } else {
                c.get(CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE)?.let { set(CaptureRequest.SCALER_CROP_REGION, cropFor(it, zoom)) }
            }
        }
    }

    private fun repeat(): Unit = guarded { session ->
        val request = request()?.build() ?: return@guarded
        // Скоростная сессия принимает только пачки запросов.
        if (session is CameraConstrainedHighSpeedCaptureSession) session.setRepeatingBurst(session.createHighSpeedRequestList(request), null, handler)
        else session.setRepeatingRequest(request, null, handler)
    }

    private fun trigger(value: Int): Unit = guarded { session ->
        if (value == CameraMetadata.CONTROL_AF_TRIGGER_CANCEL && !settings.afLock) {
            handler.removeCallbacks(endFocus)
        }
        request()?.let {
            it.set(CaptureRequest.CONTROL_AF_TRIGGER, value)
            if (session is CameraConstrainedHighSpeedCaptureSession) session.captureBurst(session.createHighSpeedRequestList(it.build()), null, handler)
            else session.capture(it.build(), null, handler)
        }
    }

    private fun guarded(action: (CameraCaptureSession) -> Unit) {
        val current = session ?: return
        try {
            action(current)
        } catch (e: CameraAccessException) {
            Log.w("PhoneCam", "Камера: ${e.message}")
            if (highSpeed) highSpeedFailed(e)
        } catch (e: IllegalStateException) {
            Log.w("PhoneCam", "Камера закрывается: ${e.message}")
        } catch (e: IllegalArgumentException) {
            Log.w("PhoneCam", "Камера отклонила настройку: ${e.message}")
            if (highSpeed) highSpeedFailed(e)
        }
    }

    /** Область сенсора, которая попадает в видео: 16:9 по центру, а без CONTROL_ZOOM_RATIO ещё и с учётом зума. */
    private fun visibleArea(active: Rect): Rect {
        val lens = lens ?: return active
        val byRatio = Build.VERSION.SDK_INT >= 30 && lens.characteristics.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE) != null
        val area = if (byRatio) Rect(0, 0, active.width(), active.height()) else cropFor(active, settings.zoom.toFloat())
        val height = minOf(area.height(), area.width() * 9 / 16)
        val width = minOf(area.width(), area.height() * 16 / 9)
        return Rect(area.centerX() - width / 2, area.centerY() - height / 2, area.centerX() + width / 2, area.centerY() + height / 2)
    }

    private fun cropFor(active: Rect, zoom: Float): Rect {
        val w = (active.width() / zoom).toInt()
        val h = (active.height() / zoom).toInt()
        val x = (active.width() - w) / 2
        val y = (active.height() - h) / 2
        return Rect(x, y, x + w, y + h)
    }

    // ------------------------------------------------------------- возможности

    /** Что телефон сообщает о своих камерах: по этому списку видно, доступны ли приложениям 60 к/с. */
    fun describeModes(): String = manager.cameraIdList.joinToString("\n\n") { id ->
        val c = manager.getCameraCharacteristics(id)
        val map = c.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
        val side = if (c.get(CameraCharacteristics.LENS_FACING) == CameraMetadata.LENS_FACING_FRONT) "фронтальная" else "задняя"
        val rates = c.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES)?.joinToString { "${it.lower}–${it.upper}" }
        val sizes = Resolution.entries.mapNotNull { r ->
            val size = Size(r.width, r.height)
            if (map?.getOutputSizes(SurfaceTexture::class.java)?.contains(size) != true) return@mapNotNull null
            val frame = map.getOutputMinFrameDuration(SurfaceTexture::class.java, size)
            "${r.title} до ${if (frame > 0) (1e9 / frame).roundToInt() else "?"}"
        }
        val fast = map?.highSpeedVideoSizes?.joinToString { size ->
            "${size.width}×${size.height}: " + map.getHighSpeedVideoFpsRangesFor(size).joinToString("/") { "${it.lower}–${it.upper}" }
        }
        """
            Камера $id, $side
            Частоты: ${rates ?: "нет"}
            Размеры: ${sizes.joinToString().ifEmpty { "нет" }}
            Скоростной режим: ${fast.orEmpty().ifEmpty { "нет" }}
            Уровень ${c.get(CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL)}, очередь до ${c.get(CameraCharacteristics.REQUEST_PIPELINE_MAX_DEPTH)} кадров, часы ${c.get(CameraCharacteristics.SENSOR_INFO_TIMESTAMP_SOURCE)}
        """.trimIndent()
    }

    private fun findLenses(): List<CameraLens> {
        val cameras = manager.cameraIdList.mapNotNull { id ->
            val c = manager.getCameraCharacteristics(id)
            val types = c.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES) ?: intArrayOf()
            // Камеры глубины и чёрно-белые помощники видео не дают.
            if (CameraMetadata.REQUEST_AVAILABLE_CAPABILITIES_BACKWARD_COMPATIBLE !in types || formats(c).isEmpty()) null else id to c
        }
        val back = cameras.filter { it.second.get(CameraCharacteristics.LENS_FACING) != CameraMetadata.LENS_FACING_FRONT }
        val front = cameras.firstOrNull { it.second.get(CameraCharacteristics.LENS_FACING) == CameraMetadata.LENS_FACING_FRONT }
        val result = mutableListOf<CameraLens>()
        back.firstOrNull()?.let { (mainId, main) ->
            result += lens(Lens.WIDE, mainId, main, 1f)
            val mainFocal = equivalentFocal(main)
            val others = back.drop(1).mapNotNull { (id, c) -> equivalentFocal(c)?.let { Triple(id, c, it / (mainFocal ?: return@mapNotNull null)) } }
            val ratios = if (Build.VERSION.SDK_INT >= 30) main.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE) else null

            val ultra = others.filter { it.third < 0.8f }.minByOrNull { it.third }
            if (ultra != null) result += lens(Lens.ULTRAWIDE, ultra.first, ultra.second, 1f)
            else if (ratios != null && ratios.lower < 0.95f) result += lens(Lens.ULTRAWIDE, mainId, main, ratios.lower)

            val tele = others.filter { it.third > 1.5f }.maxByOrNull { it.third }
            if (tele != null) result += lens(Lens.TELE, tele.first, tele.second, 1f)
            else physicalTele(main, mainFocal)?.let { if (ratios != null && it < ratios.upper) result += lens(Lens.TELE, mainId, main, it) }
        }
        front?.let { (id, c) -> result += lens(Lens.FRONT, id, c, 1f) }
        return result
    }

    /** Телеобъектив, спрятанный внутри логической камеры: во сколько раз он длиннее основного. */
    private fun physicalTele(main: CameraCharacteristics, mainFocal: Float?): Float? {
        if (Build.VERSION.SDK_INT < 28 || mainFocal == null) return null
        return main.physicalCameraIds.mapNotNull { id ->
            try {
                equivalentFocal(manager.getCameraCharacteristics(id))?.div(mainFocal)
            } catch (e: CameraAccessException) {
                null
            } catch (e: IllegalArgumentException) {
                null
            }
        }.filter { it > 1.5f }.maxOrNull()
    }

    /** Фокусное расстояние относительно размера сенсора: чем больше, тем уже угол. */
    private fun equivalentFocal(c: CameraCharacteristics): Float? {
        val focal = c.get(CameraCharacteristics.LENS_INFO_AVAILABLE_FOCAL_LENGTHS)?.minOrNull() ?: return null
        val size = c.get(CameraCharacteristics.SENSOR_INFO_PHYSICAL_SIZE) ?: return null
        return if (size.width > 0) focal / size.width else null
    }

    private fun lens(lens: Lens, id: String, c: CameraCharacteristics, baseZoom: Float): CameraLens {
        val limit = (if (Build.VERSION.SDK_INT >= 30) c.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE)?.upper else null)
            ?: c.get(CameraCharacteristics.SCALER_AVAILABLE_MAX_DIGITAL_ZOOM) ?: 1f
        val step = c.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_STEP)?.toDouble() ?: 0.0
        val bias = c.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_RANGE) ?: Range(0, 0)
        val stable = CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON in
            (c.get(CameraCharacteristics.CONTROL_AVAILABLE_VIDEO_STABILIZATION_MODES) ?: intArrayOf())
        return CameraLens(lens, id, baseZoom, LensCapability(
            lens = lens,
            maxZoom = (limit / baseZoom).toDouble().coerceIn(1.0, 10.0),
            hasTorch = c.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true,
            minExposureBias = bias.lower * step,
            maxExposureBias = bias.upper * step,
            formats = formats(c),
            stabilization = if (stable) listOf(Stabilization.OFF, Stabilization.STANDARD) else listOf(Stabilization.OFF),
        ), c)
    }

    private fun formats(c: CameraCharacteristics): List<FormatCapability> {
        val map = c.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP) ?: return emptyList()
        val sizes = map.getOutputSizes(SurfaceTexture::class.java)?.toSet() ?: return emptyList()
        return Resolution.entries.mapNotNull { r ->
            val size = Size(r.width, r.height)
            if (size !in sizes) return@mapNotNull null
            FormatCapability(r, if (r == Resolution.HD720 && highSpeedRange(c) != null) 60 else normalFps(c, r))
        }
    }

    private fun fpsRange(c: CameraCharacteristics, fps: Int): Range<Int> {
        val ranges = c.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES) ?: return Range(fps, fps)
        if (isUndeclared(c, fps)) return Range(fps, fps)
        // Постоянная частота лучше плавающей, а потом — ближайшая по верхней границе.
        return ranges.minBy { abs(it.upper - fps) * 1000 + (fps - it.lower).coerceAtLeast(0) }
    }

    /** Список телефона бывает неполным: 60 к/с включаются и без него, если проверка в приложении удалась. */
    private fun isUndeclared(c: CameraCharacteristics?, fps: Int) =
        fps > 30 && c?.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES)?.any { it.upper >= fps } == false

    companion object {
        /** Частота обычной съёмки: 60 или 30. */
        fun normalFps(c: CameraCharacteristics, r: Resolution): Int {
            val maxRange = c.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES)?.maxOfOrNull { it.upper } ?: 30
            val frame = c.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
                ?.getOutputMinFrameDuration(SurfaceTexture::class.java, Size(r.width, r.height)) ?: 0
            return if (maxRange >= 60 && frame in 1..17_000_000L) 60 else 30
        }

        /** Постоянная скоростная частота для 720p. */
        fun highSpeedRange(c: CameraCharacteristics): Range<Int>? {
            val map = c.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP) ?: return null
            val size = Size(Resolution.HD720.width, Resolution.HD720.height)
            if (map.highSpeedVideoSizes?.contains(size) != true) return null
            return map.getHighSpeedVideoFpsRangesFor(size).filter { it.lower == it.upper && it.upper >= 60 }.minByOrNull { it.upper }
        }

        /** Точка вертикальной картинки → точка сенсора: картинка получена поворотом по часовой стрелке на [orientation]. */
        fun toSensor(x: Float, y: Float, orientation: Int): Pair<Float, Float> = when (orientation) {
            90 -> y to 1 - x
            180 -> 1 - x to 1 - y
            270 -> 1 - y to x
            else -> x to y
        }

        /** Сдвиг от часов камеры к [SystemClock.elapsedRealtimeNanos]. */
        fun clockOffsetNs(c: CameraCharacteristics): Long =
            if (c.get(CameraCharacteristics.SENSOR_INFO_TIMESTAMP_SOURCE) == CameraMetadata.SENSOR_INFO_TIMESTAMP_SOURCE_REALTIME) 0
            else SystemClock.elapsedRealtimeNanos() - System.nanoTime()
    }
}
