package app.phonecam

import android.Manifest
import android.annotation.SuppressLint
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.hardware.camera2.CameraAccessException
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.BatteryManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.os.SystemClock
import android.provider.Settings
import android.util.Log
import android.view.OrientationEventListener
import android.view.Surface
import androidx.core.content.ContextCompat
import app.phonecam.camera.AudioCapture
import app.phonecam.camera.CameraController
import app.phonecam.camera.CameraLens
import app.phonecam.camera.GlRenderer
import app.phonecam.camera.VideoEncoder
import app.phonecam.net.ClientSummary
import app.phonecam.net.MdnsResponder
import app.phonecam.net.PendingClient
import app.phonecam.net.StreamServer
import app.phonecam.protocol.CameraSettings
import app.phonecam.protocol.DeviceInfo
import app.phonecam.protocol.Lens
import app.phonecam.protocol.LensCapability
import app.phonecam.protocol.PhoneStatus
import app.phonecam.protocol.Protocol
import app.phonecam.protocol.Resolution
import app.phonecam.protocol.Stabilization
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.update
import org.json.JSONException
import org.json.JSONObject
import java.net.Inet4Address
import java.util.UUID

data class UiState(
    val settings: CameraSettings = CameraSettings(),
    val lenses: List<LensCapability> = emptyList(),
    val status: PhoneStatus = PhoneStatus(),
    val client: ClientSummary? = null,
    val pending: PendingClient? = null,
    val serverError: String? = null,
    val address: String? = null,
    val deviceName: String = "",
    val cameraGranted: Boolean = false,
    /** Нужно спросить разрешение на микрофон. */
    val askMicrophone: Boolean = false,
    /** Снимать 720p скоростным режимом ради меньшей задержки. */
    val highSpeed: Boolean = false,
    val highSpeedFailed: Boolean = false,
    /** Чем закончилась проверка 1080p 60 к/с. */
    val probe: String? = null,
    /** Скоростной режим снимает не в том разрешении, что выбрано. */
    val capture: Resolution = Resolution.HD1080,
) {
    val lens: LensCapability? get() = lenses.firstOrNull { it.lens == settings.lens }
}

/**
 * Связывает камеру, кодер, сервер и экран. Живёт дольше экрана: пока ПК подключён, работает служба, и видео идёт
 * со свёрнутым приложением и выключенным экраном. Всё состояние меняется на главном потоке.
 */
class Engine private constructor(private val context: Context) : StreamServer.Listener, CameraController.Listener, VideoEncoder.Listener {
    private val main = Handler(Looper.getMainLooper())
    private val preferences: SharedPreferences = context.getSharedPreferences("phonecam", Context.MODE_PRIVATE)
    private val mutableState = MutableStateFlow(UiState(deviceName = preferences.getString("name", null) ?: defaultName()))
    val state: StateFlow<UiState> = mutableState

    private val deviceId = preferences.getString("id", null) ?: UUID.randomUUID().toString().also { preferences.edit().putString("id", it).apply() }
    private var renderer: GlRenderer? = null
    private var camera: CameraController? = null
    private var openLens: CameraLens? = null
    private var encoder: VideoEncoder? = null
    private var encoderView: Pair<Int, Boolean>? = null
    private var audio: AudioCapture? = null
    private var server: StreamServer? = null
    private var mdns: MdnsResponder? = null
    private var visible = false
    private var serviceRunning = false
    private var deviceRotation = 0
    private var preview: Preview? = null
    private var bitrate = 0

    private class Preview(val surface: Surface, val width: Int, val height: Int, val rotation: Int)

    private val current get() = mutableState.value

    init {
        val saved = preferences.getString("settings", null)?.let {
            try {
                CameraSettings.fromJson(JSONObject(it))
            } catch (e: JSONException) {
                null
            }
        } ?: CameraSettings()
        mutableState.update { it.copy(settings = saved.copy(dimScreen = false, torch = 0.0), highSpeed = preferences.getBoolean("highSpeed", false)) }
        observeBattery()
        observeNetwork()
        if (Build.VERSION.SDK_INT >= 29) {
            (context.getSystemService(Context.POWER_SERVICE) as PowerManager).addThermalStatusListener { level ->
                val name = when {
                    level >= PowerManager.THERMAL_STATUS_CRITICAL -> "critical"
                    level >= PowerManager.THERMAL_STATUS_SEVERE -> "serious"
                    level >= PowerManager.THERMAL_STATUS_MODERATE -> "fair"
                    else -> "nominal"
                }
                main.post { changeStatus { it.copy(thermal = name) } }
            }
        }
    }

    private val orientation = object : OrientationEventListener(context) {
        override fun onOrientationChanged(degrees: Int) {
            if (degrees == ORIENTATION_UNKNOWN) return // лежит на столе: остаётся прежняя
            val nearest = (degrees + 45) / 90 * 90 % 360
            val distance = Math.floorMod(degrees - nearest + 180, 360) - 180
            // Запас у границы, чтобы картинка не прыгала от небольшого наклона.
            if (nearest == deviceRotation || distance !in -30..30) return
            deviceRotation = nearest
            refresh()
        }
    }

    // ------------------------------------------------------------ жизненный цикл

    fun setVisible(value: Boolean) {
        visible = value
        main.removeCallbacks(idleStop)
        if (value) {
            if (current.client == null) stopService()
        } else {
            mutableState.update { it.copy(settings = it.settings.copy(dimScreen = false)) }
            if (serviceRunning && current.client == null) main.postDelayed(idleStop, IDLE_MS)
        }
        refresh()
    }

    fun permissionsChanged() {
        mutableState.update { it.copy(cameraGranted = granted(Manifest.permission.CAMERA)) }
        refresh()
    }

    /** Ответ на запрос микрофона. */
    fun microphoneAnswered(allowed: Boolean) {
        mutableState.update { it.copy(askMicrophone = false) }
        if (allowed) changeSettings { it.copy(audio = true) }
    }

    /** Кнопка в уведомлении или закрытие приложения. */
    fun stopStreaming() {
        stopService()
        if (!visible) refresh() else server?.let {
            it.stop("stopped")
            server = null
            refresh()
        }
    }

    internal fun serviceStarted() {
        serviceRunning = true
    }

    internal fun serviceStopped() {
        serviceRunning = false
        refresh()
    }

    private val idleStop = Runnable { if (!visible && current.client == null) stopService() }

    private fun startService() {
        try {
            ContextCompat.startForegroundService(context, Intent(context, StreamingService::class.java))
        } catch (e: IllegalStateException) { // из фона службу с камерой запускать нельзя
            Log.w("PhoneCam", "Служба не запущена: ${e.message}")
        }
    }

    private fun stopService() {
        if (serviceRunning) context.stopService(Intent(context, StreamingService::class.java))
        serviceRunning = false
    }

    // ---------------------------------------------------------------- настройки

    fun changeSettings(change: (CameraSettings) -> CameraSettings) {
        val old = current.settings
        var new = change(old)
        if (new.lens != old.lens) new = new.copy(zoom = 1.0)
        if (new.audio && !granted(Manifest.permission.RECORD_AUDIO)) {
            new = new.copy(audio = false)
            mutableState.update { it.copy(askMicrophone = true) }
        }
        new = supported(new)
        if (new == old) {
            server?.update(snapshot(), force = true) // студия должна увидеть действующие значения
            return
        }
        mutableState.update { it.copy(settings = new) }
        preferences.edit().putString("settings", new.toJson().toString()).apply()
        server?.update(snapshot())
        refresh()
    }

    /** Хранится только на телефоне: студия об этой настройке не знает. */
    fun setHighSpeed(value: Boolean) {
        mutableState.update { it.copy(highSpeed = value, highSpeedFailed = false) }
        preferences.edit().putBoolean("highSpeed", value).apply()
        refresh()
    }

    private var probing = false

    /** Включает 1080p 60 к/с, даже если телефон их не обещает, и считает кадры. Удачный результат запоминается для объектива. */
    fun probeFullHd60() {
        val lens = openLens?.lens
        if (probing || openedFormat == null || lens == null) return
        probing = true
        mutableState.update { it.copy(probe = "Проверяю, около 6 секунд…") }
        refresh()
        main.postDelayed({
            val from = renderer?.received ?: 0
            val start = SystemClock.elapsedRealtime()
            main.postDelayed({
                val fps = ((renderer?.received ?: 0) - from).coerceAtLeast(0) * 1000.0 / (SystemClock.elapsedRealtime() - start)
                probing = false
                val works = fps >= 50 && openLens?.lens == lens
                if (works) {
                    preferences.edit().putStringSet("fullHd60", preferences.getStringSet("fullHd60", null).orEmpty() + lens.id).apply()
                    mutableState.update { it.copy(lenses = camera?.lenses.orEmpty().map(::capability)) }
                }
                val result = "1080p: просили 60 к/с, камера дала %.0f. ".format(fps) + if (works) "Работает, выберите 60 в разделе «Видео»." else "Не работает."
                mutableState.update { it.copy(probe = result) }
                refresh()
            }, 3000)
        }, 3000)
    }

    /** Возможности объектива вместе с удачно проверенными 1080p 60 к/с. */
    private fun capability(lens: CameraLens): LensCapability {
        if (lens.lens.id !in preferences.getStringSet("fullHd60", null).orEmpty()) return lens.capability
        return lens.capability.copy(formats = lens.capability.formats.map { if (it.resolution == Resolution.HD1080) it.copy(maxFps = 60) else it })
    }

    fun canHighSpeed(lens: Lens) = camera?.lenses?.firstOrNull { it.lens == lens }?.highSpeedRange != null

    /** Сколько времени кадр проводит в телефоне. */
    fun timings(): String {
        val gl = renderer?.takeIf { openedFormat != null } ?: return "камера выключена"
        val (fastest, slowest) = gl.takeSpread()
        val camera = "камера %.0f мс (%.0f–%.0f)".format(gl.cameraMs, fastest, slowest)
        val ready = encoder?.encodedMs?.takeIf { it > 0 } ?: return camera
        return "$camera, сжатие %.0f мс".format(ready - gl.cameraMs)
    }

    fun cameraModes(): String = try {
        "${Build.MANUFACTURER} ${Build.MODEL}, Android ${Build.VERSION.RELEASE}\n\n" + (camera?.describeModes() ?: "Камера выключена")
    } catch (e: CameraAccessException) {
        "Камера недоступна: ${e.message}"
    }

    fun rename(name: String) {
        mutableState.update { it.copy(deviceName = name) }
        preferences.edit().putString("name", name).apply()
        mdns?.stop()
        mdns = null
        server?.update(snapshot())
        refresh()
    }

    fun resolvePending(client: PendingClient, allow: Boolean) {
        val target = server ?: return
        Thread { target.resolvePending(client.id, allow) }.start()
    }

    fun forgetComputers() = server?.forgetTrusted()

    /** Ближайшее, что умеет выбранный объектив. */
    private fun supported(s: CameraSettings): CameraSettings {
        val lens = current.lenses.firstOrNull { it.lens == s.lens } ?: current.lenses.firstOrNull() ?: return s
        val format = lens.formats.firstOrNull { it.resolution == s.resolution }
            ?: lens.formats.lastOrNull { it.resolution.width < s.resolution.width } ?: lens.formats.first()
        return s.copy(
            lens = lens.lens,
            resolution = format.resolution,
            fps = minOf(s.fps, format.maxFps),
            zoom = s.zoom.coerceIn(1.0, lens.maxZoom),
            exposureBias = s.exposureBias.coerceIn(lens.minExposureBias, lens.maxExposureBias),
            torch = if (lens.hasTorch) s.torch else 0.0,
            stabilization = if (s.stabilization in lens.stabilization) s.stabilization else Stabilization.OFF,
        )
    }

    // ------------------------------------------------------------------- экран

    /** [displayRotation] — Surface.ROTATION_*. */
    fun setPreview(surface: Surface?, width: Int, height: Int, displayRotation: Int) {
        // Экран повёрнут против часовой стрелки, а телефон при этом — по часовой.
        preview = surface?.let { Preview(it, width, height, (360 - displayRotation * 90) % 360) }
        updatePreview()
    }

    private fun updatePreview() {
        val target = renderer ?: return
        val p = preview
        val lens = openLens
        if (p == null || lens == null) return target.setPreview(null, 0, 0, 1, 1, 0, false)
        val (w, h) = outputSize(lens, p.rotation)
        target.setPreview(p.surface, p.width, p.height, w, h, p.rotation, lens.isFront)
    }

    /** Точка 0…1 на картинке превью. */
    fun focusPreview(x: Float, y: Float) {
        val lens = openLens ?: return
        val rotation = preview?.rotation ?: return
        focus(lens, x, y, rotation, lens.isFront)
    }

    private fun focus(lens: CameraLens, x: Float, y: Float, rotation: Int, mirror: Boolean) {
        val turned = if (lens.isFront) (360 - rotation) % 360 else rotation
        val (nx, ny) = CameraController.toSensor(if (mirror) 1 - x else x, y, turned)
        camera?.focus(nx, ny)
    }

    // ---------------------------------------------------------------- конвейер

    /** Приводит камеру, кодер, микрофон и сервер в соответствие с текущим состоянием. */
    private fun refresh() {
        val s = current
        val cameraWanted = s.cameraGranted && (visible || s.client != null)
        val serverWanted = s.cameraGranted && (visible || serviceRunning)

        if (cameraWanted) startCamera() else stopCamera()
        if (serverWanted) startServer() else stopServer()
        updateEncoder()

        val audioWanted = s.client != null && s.settings.audio && granted(Manifest.permission.RECORD_AUDIO)
        if (audioWanted && audio == null) {
            if (serviceRunning) startService() // служба добавит себе тип «микрофон»
            audio = AudioCapture { data, rate, time -> server?.sendAudio(data, rate, time) }
        } else if (!audioWanted) {
            audio?.stop()
            audio = null
        }
    }

    private var openedFormat: List<Any>? = null

    private fun startCamera() {
        val controller = camera ?: CameraController(context, this).also { created ->
            camera = created
            mutableState.update { it.copy(lenses = created.lenses.map(::capability)) }
            mutableState.update { it.copy(settings = supported(it.settings)) }
        }
        val lens = controller.lenses.firstOrNull { it.lens == current.settings.lens } ?: return
        val gl = renderer ?: GlRenderer().also { renderer = it }
        val s = if (probing) current.settings.copy(resolution = Resolution.HD1080, fps = 60) else current.settings
        val fast = !probing && lens.highSpeedRange != null &&
            (current.highSpeed || s.resolution == Resolution.HD720 && lens.needsHighSpeed(s.fps))
        val resolution = if (fast) Resolution.HD720 else s.resolution
        val format = listOf(lens, resolution, s.fps, fast)
        if (format == openedFormat) {
            controller.update(s)
            return
        }
        openedFormat = format
        openLens = lens
        mutableState.update { it.copy(capture = resolution) }
        gl.timestampOffsetNs = CameraController.clockOffsetNs(lens.characteristics)
        gl.configureInput(resolution.width, resolution.height, lens.isFront, if (fast || probing) current.settings.fps else 0)
        controller.open(lens, gl.input, s, fast)
        updatePreview()
        if (orientation.canDetectOrientation()) orientation.enable()
        server?.update(snapshot())
    }

    private fun stopCamera() {
        if (openedFormat == null) return
        openedFormat = null
        orientation.disable()
        camera?.close()
    }

    private fun updateEncoder() {
        val gl = renderer ?: return
        val lens = openLens
        val s = current.settings
        if (current.client == null || openedFormat == null || lens == null) {
            encoder?.let {
                gl.setEncoder(null, 0, 0, 0, false)
                it.release()
            }
            encoder = null
            encoderView = null
            return
        }
        val rotation = s.orientation.degrees ?: deviceRotation
        val (w, h) = outputSize(lens, rotation)
        var active = encoder
        if (active == null || active.width != w || active.height != h || active.fps != s.fps || active.keyframeInterval != s.keyframeInterval) {
            gl.setEncoder(null, 0, 0, 0, false)
            active?.release()
            encoderView = null
            active = try {
                VideoEncoder(w, h, s.fps, s.keyframeInterval, if (bitrate > 0) bitrate else s.bitrateKbps * 1000, this)
            } catch (e: IllegalStateException) {
                encoderFailed(e.message ?: "Кодер не запустился")
                return
            }
            encoder = active
        }
        val view = rotation to s.mirror
        if (view != encoderView) {
            encoderView = view
            gl.setEncoder(active.input, w, h, rotation, s.mirror)
            active.requestKeyframe()
        }
    }

    /** Разрешение или частота не по силам кодеру: снижаем, чтобы видео всё же пошло. */
    private fun encoderFailed(message: String) {
        Log.e("PhoneCam", message)
        encoder = null
        val s = current.settings
        val lower = current.lens?.formats?.lastOrNull { it.resolution.width < s.resolution.width }
        when {
            s.fps > 30 -> changeSettings { it.copy(fps = 30) }
            lower != null -> changeSettings { it.copy(resolution = lower.resolution) }
        }
    }

    /** Размер кадра при повороте телефона на [rotation]. */
    private fun outputSize(lens: CameraLens, rotation: Int): Pair<Int, Int> {
        val r = current.capture
        val naturalPortrait = lens.sensorOrientation % 180 == 90
        val landscape = (rotation % 180 == 90) == naturalPortrait
        return if (landscape) r.width to r.height else r.height to r.width
    }

    private fun startServer() {
        if (server == null) {
            server = StreamServer(Protocol.PORT, this, snapshot(), preferences.getStringSet("trusted", null)?.toSet() ?: emptySet())
                .also { it.start() }
        }
        if (mdns == null) {
            mdns = MdnsResponder(context, Protocol.SERVICE, name(), Protocol.PORT,
                mapOf("v" to Protocol.VERSION.toString(), "id" to deviceId, "model" to Build.MODEL)).also { it.start() }
        }
    }

    private fun stopServer() {
        mdns?.stop()
        mdns = null
        server?.stop("background")
        server = null
    }

    private fun snapshot() = StreamServer.Snapshot(
        DeviceInfo(deviceId, name(), "${Build.MANUFACTURER} ${Build.MODEL}", "Android ${Build.VERSION.RELEASE}"),
        current.lenses, current.settings, current.status)

    private fun name() = current.deviceName.trim().ifEmpty { Build.MODEL }

    private fun changeStatus(change: (PhoneStatus) -> PhoneStatus) {
        mutableState.update { it.copy(status = change(it.status)) }
        server?.update(snapshot())
    }

    // --------------------------------------------------------- события конвейера

    override fun onCameraState(state: String) {
        main.post { changeStatus { it.copy(camera = state) } }
    }

    override fun onHighSpeedFailed() {
        main.post {
            // Частоту 60 к/с при 720p тоже даёт этот режим.
            changeSettings { it.copy(fps = 30) }
            setHighSpeed(false)
            mutableState.update { it.copy(highSpeedFailed = true) }
        }
    }

    override fun onConfig(encoder: VideoEncoder, parameterSets: ByteArray) {
        server?.sendConfig(encoder.width, encoder.height, encoder.fps, parameterSets)
    }

    override fun onFrame(data: ByteArray, keyframe: Boolean, timestampUs: Long) {
        server?.sendFrame(data, keyframe, timestampUs)
    }

    override fun onEncoderError(message: String) {
        main.post {
            if (encoder == null) return@post
            renderer?.setEncoder(null, 0, 0, 0, false)
            encoder?.release()
            encoderView = null
            encoderFailed(message)
            refresh()
        }
    }

    // ----------------------------------------------------------- события сервера

    override fun onServerError(message: String?) {
        mutableState.update { it.copy(serverError = message) }
    }

    override fun onClient(client: ClientSummary?) {
        main.post {
            mutableState.update { it.copy(client = client) }
            main.removeCallbacks(idleStop)
            if (client != null) {
                if (!serviceRunning) startService()
            } else {
                bitrate = 0
                if (visible) stopService() else main.postDelayed(idleStop, IDLE_MS)
            }
            refresh()
        }
    }

    override fun onPending(pending: PendingClient?) {
        mutableState.update { it.copy(pending = pending) }
    }

    override fun onTrusted(trusted: Set<String>) = preferences.edit().putStringSet("trusted", trusted).apply()

    override fun onSet(patch: JSONObject) {
        main.post {
            changeSettings {
                try {
                    it.merged(patch)
                } catch (e: JSONException) {
                    Log.w("PhoneCam", "Неверные настройки: ${e.message}")
                    it
                }
            }
        }
    }

    override fun onFocus(x: Double, y: Double) {
        main.post {
            val lens = openLens ?: return@post
            val s = current.settings
            focus(lens, x.toFloat(), y.toFloat(), s.orientation.degrees ?: deviceRotation, s.mirror)
        }
    }

    override fun onNeedConfig() {
        main.post { encoder?.resendConfig() }
    }

    override fun onNeedKeyframe() {
        main.post { encoder?.requestKeyframe() }
    }

    override fun onBitrate(bitsPerSecond: Int) {
        main.post {
            bitrate = bitsPerSecond
            encoder?.setBitrate(bitsPerSecond)
            changeStatus { it.copy(actualBitrateKbps = bitsPerSecond / 1000) }
        }
    }

    // ------------------------------------------------------------------ система

    private fun granted(permission: String) =
        ContextCompat.checkSelfPermission(context, permission) == PackageManager.PERMISSION_GRANTED

    internal fun microphoneGranted() = granted(Manifest.permission.RECORD_AUDIO)

    private fun defaultName() = Settings.Global.getString(context.contentResolver, Settings.Global.DEVICE_NAME) ?: Build.MODEL

    private fun observeBattery() {
        context.registerReceiver(object : BroadcastReceiver() {
            override fun onReceive(context: Context, intent: Intent) {
                val level = intent.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
                val scale = intent.getIntExtra(BatteryManager.EXTRA_SCALE, 100)
                val charging = intent.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) != 0
                // Система присылает и изменения температуры: лишние сообщения студии не нужны.
                val new = current.status.copy(battery = if (level < 0) -1.0 else level.toDouble() / scale, charging = charging)
                if (new != current.status) changeStatus { new }
            }
        }, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
    }

    private fun observeNetwork() {
        val manager = context.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        val request = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI).build()
        manager.registerNetworkCallback(request, object : ConnectivityManager.NetworkCallback() {
            private var latest: Network? = null

            override fun onLinkPropertiesChanged(network: Network, properties: LinkProperties) {
                val address = properties.linkAddresses.map { it.address }.filterIsInstance<Inet4Address>().firstOrNull()?.hostAddress
                latest = network
                main.post { networkChanged(address) }
            }

            override fun onLost(network: Network) {
                // При переходе между сетями старая пропадает уже после появления новой.
                if (network == latest) main.post { networkChanged(null) }
            }
        })
    }

    private fun networkChanged(address: String?) {
        if (address == current.address) return
        mutableState.update { it.copy(address = address) }
        // Ответчик подписан на интерфейсы, которые были при запуске.
        mdns?.stop()
        mdns = null
        refresh()
    }

    companion object {
        private const val IDLE_MS = 10 * 60_000L

        @SuppressLint("StaticFieldLeak") // хранится только контекст приложения
        private var instance: Engine? = null

        /** Вызывать с главного потока. */
        fun get(context: Context): Engine = instance ?: Engine(context.applicationContext).also { instance = it }
    }
}
