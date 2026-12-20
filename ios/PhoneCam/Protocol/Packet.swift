import Foundation

/// Описание формата — /protocol/PROTOCOL.md.
enum ProtocolInfo {
    static let version = 1
    static let minVersion = 1
    static let port: UInt16 = 47800
    static let serviceType = "_phonecam._tcp"
    static let magic: [UInt8] = [0x50, 0x43, 0x41, 0x4D]
    static let headerSize = 18
    static let maxPayload = 16 * 1024 * 1024
}

enum PacketType: UInt8 {
    case videoConfig = 1
    case videoFrame = 2
    case audioConfig = 3
    case audioFrame = 4
    case control = 5
    case heartbeat = 6
}

struct Packet {
    static let flagKeyframe: UInt8 = 0x01
    static let flagPong: UInt8 = 0x01

    var type: UInt8
    var flags: UInt8
    var timestamp: UInt64
    var payload: Data

    init(type: PacketType, flags: UInt8 = 0, timestamp: UInt64, payload: Data) {
        self.init(rawType: type.rawValue, flags: flags, timestamp: timestamp, payload: payload)
    }

    init(rawType: UInt8, flags: UInt8, timestamp: UInt64, payload: Data) {
        self.type = rawType
        self.flags = flags
        self.timestamp = timestamp
        self.payload = payload
    }

    func encoded() -> Data {
        var data = Data(capacity: ProtocolInfo.headerSize + payload.count)
        data.append(contentsOf: ProtocolInfo.magic)
        data.append(type)
        data.append(flags)
        data.appendBigEndian(timestamp)
        data.appendBigEndian(UInt32(payload.count))
        data.append(payload)
        return data
    }
}

enum PacketError: Error {
    case badMagic
    case tooLarge
}

/// Собирает пакеты из потока байтов TCP.
struct PacketParser {
    private var buffer = Data()

    mutating func append(_ data: Data) {
        buffer.append(data)
    }

    mutating func next() throws -> Packet? {
        guard buffer.count >= ProtocolInfo.headerSize else { return nil }
        let start = buffer.startIndex
        guard buffer[start..<start + 4].elementsEqual(ProtocolInfo.magic) else { throw PacketError.badMagic }
        let length = Int(buffer.readBigEndian(UInt32.self, at: 14))
        guard length <= ProtocolInfo.maxPayload else { throw PacketError.tooLarge }
        let total = ProtocolInfo.headerSize + length
        guard buffer.count >= total else { return nil }

        let packet = Packet(
            rawType: buffer[start + 4],
            flags: buffer[start + 5],
            timestamp: buffer.readBigEndian(UInt64.self, at: 6),
            payload: Data(buffer[(start + ProtocolInfo.headerSize)..<(start + total)])
        )
        // Копия остатка сбрасывает startIndex, чтобы буфер не рос бесконечно.
        buffer = Data(buffer[(start + total)...])
        return packet
    }
}

extension Data {
    mutating func appendBigEndian<T: FixedWidthInteger>(_ value: T) {
        Swift.withUnsafeBytes(of: value.bigEndian) { append(contentsOf: $0) }
    }

    /// `offset` считается от начала данных, а не от `startIndex == 0`.
    func readBigEndian<T: FixedWidthInteger>(_ type: T.Type, at offset: Int) -> T {
        var value: T = 0
        for i in 0..<MemoryLayout<T>.size {
            value = (value << 8) | T(truncatingIfNeeded: self[startIndex + offset + i])
        }
        return value
    }
}
