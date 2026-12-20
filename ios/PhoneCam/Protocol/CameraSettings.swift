import Foundation

enum Lens: String, Codable, CaseIterable, Identifiable {
    case wide, ultrawide, tele, front

    var id: String { rawValue }

    var title: String {
        switch self {
        case .wide: return "Широкий"
        case .ultrawide: return "Сверхширокий"
        case .tele: return "Теле"
        case .front: return "Фронтальный"
        }
    }
}

enum Resolution: String, Codable, CaseIterable, Identifiable {
    case hd720 = "720p"
    case hd1080 = "1080p"
    case uhd4k = "4k"

    var id: String { rawValue }

    var width: Int32 {
        switch self {
        case .hd720: return 1280
        case .hd1080: return 1920
        case .uhd4k: return 3840
        }
    }

    var height: Int32 { width / 16 * 9 }

    var title: String { self == .uhd4k ? "4K" : rawValue }
}

enum Stabilization: String, Codable, CaseIterable, Identifiable {
    case off, standard, cinematic

    var id: String { rawValue }

    var title: String {
        switch self {
        case .off: return "Выключена"
        case .standard: return "Обычная"
        case .cinematic: return "Кинематографичная"
        }
    }
}

enum CaptureOrientation: String, Codable, CaseIterable, Identifiable {
    case auto, landscape, landscapeFlipped, portrait

    var id: String { rawValue }

    var title: String {
        switch self {
        case .auto: return "Авто"
        case .landscape: return "Горизонтально"
        case .landscapeFlipped: return "Горизонтально, 180°"
        case .portrait: return "Вертикально"
        }
    }
}

struct CameraSettings: Codable, Equatable {
    var lens: Lens = .wide
    var resolution: Resolution = .hd1080
    var fps: Int = 30
    var bitrateKbps: Int = 10_000
    var keyframeInterval: Int = 2
    var zoom: Double = 1
    var exposureBias: Double = 0
    var aeLock = false
    var afLock = false
    var wbLock = false
    var torch: Double = 0
    var stabilization: Stabilization = .off
    var mirror = false
    var orientation: CaptureOrientation = .auto
    var audio = false
    var dimScreen = false

    /// Применяет частичный JSON из сообщения `set`. Неизвестные поля игнорируются,
    /// а неверный тип или значение перечисления даёт ошибку, и настройки не меняются.
    func merging(patch: [String: Any]) throws -> CameraSettings {
        let current = try JSONEncoder().encode(self)
        guard var object = try JSONSerialization.jsonObject(with: current) as? [String: Any] else { return self }
        for (key, value) in patch where object[key] != nil {
            object[key] = value
        }
        let merged = try JSONSerialization.data(withJSONObject: object)
        return try JSONDecoder().decode(CameraSettings.self, from: merged).sanitized()
    }

    func sanitized() -> CameraSettings {
        var result = self
        result.fps = fps >= 45 ? 60 : 30
        result.bitrateKbps = min(max(bitrateKbps, 1_000), 50_000)
        result.keyframeInterval = min(max(keyframeInterval, 1), 2)
        result.zoom = zoom.isFinite ? max(zoom, 1) : 1
        result.exposureBias = exposureBias.isFinite ? exposureBias : 0
        result.torch = torch.isFinite ? min(max(torch, 0), 1) : 0
        return result
    }
}

struct FormatCapability: Codable, Equatable {
    var resolution: Resolution
    var maxFps: Int
}

struct LensCapability: Codable, Equatable, Identifiable {
    var id: Lens
    var name: String
    var minZoom: Double
    var maxZoom: Double
    var hasTorch: Bool
    var minExposureBias: Double
    var maxExposureBias: Double
    var formats: [FormatCapability]
    var stabilization: [Stabilization]
}

struct Capabilities: Codable, Equatable {
    var lenses: [LensCapability] = []

    subscript(lens: Lens) -> LensCapability? { lenses.first { $0.id == lens } }
}

enum CameraState: String, Codable {
    case running, interrupted, stopped, denied
}

struct DeviceStatus: Codable, Equatable {
    var battery: Double = -1
    var charging = false
    var thermal = "nominal"
    var camera: CameraState = .stopped
    var actualBitrateKbps = 0
}

struct DeviceInfo: Codable, Equatable {
    var id: String
    var name: String
    var model: String
    var system: String
}
