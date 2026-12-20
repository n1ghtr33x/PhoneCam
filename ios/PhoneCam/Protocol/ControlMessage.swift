import Foundation

/// Сообщения ПК → телефон.
enum ClientMessage {
    case hello(protocolVersion: Int, minProtocol: Int, clientId: String, name: String)
    case set([String: Any])
    case focus(x: Double, y: Double)
    case keyframe
    case bye
    case unknown(String)

    static func parse(_ data: Data) -> ClientMessage? {
        guard let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let type = object["type"] as? String else { return nil }
        switch type {
        case "hello":
            guard let version = object["protocol"] as? Int,
                  let clientId = object["clientId"] as? String, !clientId.isEmpty else { return nil }
            return .hello(
                protocolVersion: version,
                minProtocol: object["minProtocol"] as? Int ?? version,
                clientId: clientId,
                name: String((object["name"] as? String ?? "ПК").prefix(64))
            )
        case "set":
            guard let settings = object["settings"] as? [String: Any] else { return nil }
            return .set(settings)
        case "focus":
            guard let x = object["x"] as? Double, let y = object["y"] as? Double,
                  (0...1).contains(x), (0...1).contains(y) else { return nil }
            return .focus(x: x, y: y)
        case "keyframe": return .keyframe
        case "bye": return .bye
        default: return .unknown(type)
        }
    }
}

/// Сообщения телефон → ПК.
enum ServerMessage {
    private struct Simple: Encodable {
        var type: String
        var reason: String?
        var message: String?
    }

    private struct Welcome: Encodable {
        var type = "welcome"
        var `protocol`: Int
        var device: DeviceInfo
        var capabilities: Capabilities
        var settings: CameraSettings
        var status: DeviceStatus
    }

    private struct State: Encodable {
        var type = "state"
        var settings: CameraSettings
        var status: DeviceStatus
    }

    static func pending() -> Data { encode(Simple(type: "pending")) }

    static func reject(reason: String, message: String) -> Data {
        encode(Simple(type: "reject", reason: reason, message: message))
    }

    static func bye(reason: String) -> Data { encode(Simple(type: "bye", reason: reason)) }

    static func welcome(version: Int, device: DeviceInfo, capabilities: Capabilities,
                        settings: CameraSettings, status: DeviceStatus) -> Data {
        encode(Welcome(protocol: version, device: device, capabilities: capabilities,
                       settings: settings, status: status))
    }

    static func state(settings: CameraSettings, status: DeviceStatus) -> Data {
        encode(State(settings: settings, status: status))
    }

    private static func encode<T: Encodable>(_ value: T) -> Data {
        // Все поля — обычные числа, строки и Bool, поэтому ошибка кодирования невозможна,
        // кроме нечисловых Double, которые отсекает CameraSettings.sanitized().
        (try? JSONEncoder().encode(value)) ?? Data("{\"type\":\"error\"}".utf8)
    }
}
