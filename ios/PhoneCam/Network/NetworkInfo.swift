import Foundation
import UIKit

enum NetworkInfo {
    /// IPv4-адрес Wi-Fi (en0) или nil, если Wi-Fi не подключён.
    static func wifiAddress() -> String? {
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0 else { return nil }
        defer { freeifaddrs(list) }

        var current = list
        while let item = current {
            defer { current = item.pointee.ifa_next }
            guard let address = item.pointee.ifa_addr, address.pointee.sa_family == UInt8(AF_INET),
                  String(cString: item.pointee.ifa_name) == "en0" else { continue }
            var host = [CChar](repeating: 0, count: Int(NI_MAXHOST))
            if getnameinfo(address, socklen_t(address.pointee.sa_len), &host, socklen_t(host.count),
                           nil, 0, NI_NUMERICHOST) == 0 {
                return String(cString: host)
            }
        }
        return nil
    }
}

enum DeviceIdentity {
    private static let idKey = "deviceId"

    static var id: String {
        if let saved = UserDefaults.standard.string(forKey: idKey) { return saved }
        let new = UUID().uuidString
        UserDefaults.standard.set(new, forKey: idKey)
        return new
    }

    /// Идентификатор модели, например iPhone15,2.
    static var model: String {
        var info = utsname()
        uname(&info)
        return withUnsafePointer(to: &info.machine) {
            $0.withMemoryRebound(to: CChar.self, capacity: Int(_SYS_NAMELEN)) { String(cString: $0) }
        }
    }

    static func info(name: String) -> DeviceInfo {
        DeviceInfo(id: id, name: name, model: model,
                   system: "\(UIDevice.current.systemName) \(UIDevice.current.systemVersion)")
    }
}
