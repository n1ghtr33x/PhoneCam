package app.phonecam.protocol

import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject

enum class Lens(val id: String, val title: String) {
    WIDE("wide", "Широкий"), ULTRAWIDE("ultrawide", "Сверхширокий"), TELE("tele", "Теле"), FRONT("front", "Фронтальная");

    companion object {
        fun of(id: String) = entries.firstOrNull { it.id == id } ?: throw JSONException("Неизвестный объектив $id")
    }
}

enum class Resolution(val id: String, val title: String, val width: Int, val height: Int) {
    HD720("720p", "720p", 1280, 720), HD1080("1080p", "1080p", 1920, 1080), UHD4K("4k", "4K", 3840, 2160);

    companion object {
        fun of(id: String) = entries.firstOrNull { it.id == id } ?: throw JSONException("Неизвестное разрешение $id")
    }
}

enum class Stabilization(val id: String, val title: String) {
    OFF("off", "Выключена"), STANDARD("standard", "Обычная");

    companion object {
        /** «cinematic» есть только на iPhone, здесь это обычная. */
        fun of(id: String) = if (id == "off") OFF else STANDARD
    }
}

/** [degrees] — на сколько телефон повёрнут по часовой стрелке; null — по датчику. */
enum class CaptureOrientation(val id: String, val title: String, val degrees: Int?) {
    AUTO("auto", "Авто", null), LANDSCAPE("landscape", "Горизонтально", 270),
    LANDSCAPE_FLIPPED("landscapeFlipped", "Горизонтально, 180°", 90), PORTRAIT("portrait", "Вертикально", 0);

    companion object {
        fun of(id: String) = entries.firstOrNull { it.id == id } ?: throw JSONException("Неизвестная ориентация $id")
    }
}

data class CameraSettings(
    val lens: Lens = Lens.WIDE,
    val resolution: Resolution = Resolution.HD1080,
    val fps: Int = 30,
    val bitrateKbps: Int = 10_000,
    val keyframeInterval: Int = 2,
    val zoom: Double = 1.0,
    val exposureBias: Double = 0.0,
    val aeLock: Boolean = false,
    val afLock: Boolean = false,
    val wbLock: Boolean = false,
    val torch: Double = 0.0,
    val stabilization: Stabilization = Stabilization.OFF,
    val mirror: Boolean = false,
    val orientation: CaptureOrientation = CaptureOrientation.AUTO,
    val audio: Boolean = false,
    val dimScreen: Boolean = false,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("lens", lens.id)
        .put("resolution", resolution.id)
        .put("fps", fps)
        .put("bitrateKbps", bitrateKbps)
        .put("keyframeInterval", keyframeInterval)
        .put("zoom", zoom)
        .put("exposureBias", exposureBias)
        .put("aeLock", aeLock)
        .put("afLock", afLock)
        .put("wbLock", wbLock)
        .put("torch", torch)
        .put("stabilization", stabilization.id)
        .put("mirror", mirror)
        .put("orientation", orientation.id)
        .put("audio", audio)
        .put("dimScreen", dimScreen)

    /** Частичное изменение из сообщения `set`. Неизвестные поля пропускаются, неверное значение — [JSONException]. */
    fun merged(patch: JSONObject): CameraSettings {
        val json = toJson()
        for (key in patch.keys()) if (json.has(key)) json.put(key, patch.get(key))
        return fromJson(json)
    }

    companion object {
        fun fromJson(json: JSONObject) = CameraSettings(
            lens = Lens.of(json.getString("lens")),
            resolution = Resolution.of(json.getString("resolution")),
            fps = if (json.getInt("fps") >= 45) 60 else 30,
            bitrateKbps = json.getInt("bitrateKbps").coerceIn(1_000, 50_000),
            keyframeInterval = json.getInt("keyframeInterval").coerceIn(1, 2),
            zoom = finite(json, "zoom").coerceAtLeast(1.0),
            exposureBias = finite(json, "exposureBias"),
            aeLock = json.getBoolean("aeLock"),
            afLock = json.getBoolean("afLock"),
            wbLock = json.getBoolean("wbLock"),
            torch = finite(json, "torch").coerceIn(0.0, 1.0),
            stabilization = Stabilization.of(json.getString("stabilization")),
            mirror = json.getBoolean("mirror"),
            orientation = CaptureOrientation.of(json.getString("orientation")),
            audio = json.getBoolean("audio"),
            dimScreen = json.getBoolean("dimScreen"),
        )

        private fun finite(json: JSONObject, key: String): Double {
            val value = json.getDouble(key)
            if (value.isNaN() || value.isInfinite()) throw JSONException("Неверное число $key")
            return value
        }
    }
}

data class FormatCapability(val resolution: Resolution, val maxFps: Int)

data class LensCapability(
    val lens: Lens,
    val maxZoom: Double,
    val hasTorch: Boolean,
    val minExposureBias: Double,
    val maxExposureBias: Double,
    val formats: List<FormatCapability>,
    val stabilization: List<Stabilization>,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("id", lens.id)
        .put("name", lens.title)
        .put("minZoom", 1)
        .put("maxZoom", maxZoom)
        .put("hasTorch", hasTorch)
        .put("minExposureBias", minExposureBias)
        .put("maxExposureBias", maxExposureBias)
        .put("formats", JSONArray(formats.map { JSONObject().put("resolution", it.resolution.id).put("maxFps", it.maxFps) }))
        .put("stabilization", JSONArray(stabilization.map { it.id }))
}

data class PhoneStatus(
    val battery: Double = -1.0,
    val charging: Boolean = false,
    val thermal: String = "nominal",
    val camera: String = "stopped",
    val actualBitrateKbps: Int = 0,
) {
    fun toJson(): JSONObject = JSONObject()
        .put("battery", battery)
        .put("charging", charging)
        .put("thermal", thermal)
        .put("camera", camera)
        .put("actualBitrateKbps", actualBitrateKbps)
}

data class DeviceInfo(val id: String, val name: String, val model: String, val system: String) {
    fun toJson(): JSONObject = JSONObject().put("id", id).put("name", name).put("model", model).put("system", system)
}
