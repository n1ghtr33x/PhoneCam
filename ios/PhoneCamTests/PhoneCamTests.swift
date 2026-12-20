import AVFoundation
import CoreMedia
import Network
import XCTest
@testable import PhoneCam

final class PacketTests: XCTestCase {
    func testHeaderLayout() {
        let packet = Packet(type: .videoFrame, flags: 1, timestamp: 0x0102_0304_0506_0708, payload: Data([0xAA, 0xBB]))
        XCTAssertEqual([UInt8](packet.encoded()),
                       [0x50, 0x43, 0x41, 0x4D, 2, 1, 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 2, 0xAA, 0xBB])
    }

    func testParserHandlesArbitraryChunks() throws {
        let packets = (0..<5).map { Packet(type: .control, timestamp: UInt64($0), payload: Data(repeating: UInt8($0), count: $0 * 7)) }
        let stream = packets.reduce(Data()) { $0 + $1.encoded() }
        for chunk in [1, 3, 17, 18, 19, 1000] {
            var parser = PacketParser()
            var parsed: [Packet] = []
            for offset in stride(from: 0, to: stream.count, by: chunk) {
                parser.append(stream[offset..<min(offset + chunk, stream.count)])
                while let packet = try parser.next() { parsed.append(packet) }
            }
            XCTAssertEqual(parsed.map(\.payload), packets.map(\.payload))
            XCTAssertEqual(parsed.map(\.timestamp), packets.map(\.timestamp))
        }
    }

    func testParserRejectsGarbage() {
        var parser = PacketParser()
        parser.append(Data(repeating: 0x41, count: 32))
        XCTAssertThrowsError(try parser.next())
    }
}

final class SettingsTests: XCTestCase {
    func testPatchChangesOnlyGivenFields() throws {
        let result = try CameraSettings().merging(patch: ["zoom": 2, "lens": "front", "unknown": 5])
        XCTAssertEqual(result.zoom, 2)
        XCTAssertEqual(result.lens, .front)
        XCTAssertEqual(result.resolution, .hd1080)
    }

    func testInvalidPatchThrows() {
        XCTAssertThrowsError(try CameraSettings().merging(patch: ["lens": "fisheye"]))
    }

    func testDevicePointMapping() {
        func map(_ orientation: AVCaptureVideoOrientation, mirrored: Bool = false, front: Bool = false) -> [CGFloat] {
            let point = CameraController.devicePoint(fromImage: CGPoint(x: 0.25, y: 0), orientation: orientation,
                                                     mirrored: mirrored, front: front)
            return [point.x, point.y]
        }
        XCTAssertEqual(map(.landscapeRight), [0.25, 0])
        XCTAssertEqual(map(.landscapeRight, mirrored: true), [0.75, 0])
        XCTAssertEqual(map(.landscapeLeft), [0.75, 1])
        XCTAssertEqual(map(.portrait), [0, 0.75])
        XCTAssertEqual(map(.landscapeLeft, front: true), [0.25, 0])
    }
}

final class EncoderTests: XCTestCase {
    func testProducesAnnexBWithoutReordering() throws {
        let encoder = VideoEncoder()
        encoder.configure(fps: 30, keyframeInterval: 1)
        encoder.setBitrate(4_000_000)
        let done = expectation(description: "кадры")
        done.expectedFulfillmentCount = 10
        done.assertForOverFulfill = false
        let lock = NSLock()
        var config: EncodedConfig?
        var frames: [EncodedFrame] = []
        encoder.onConfig = { value in lock.withLock { config = value } }
        encoder.onFrame = { frame in
            lock.withLock { frames.append(frame) }
            done.fulfill()
        }
        for index in 0..<30 {
            encoder.encode(try makeFrame(luma: UInt8(40 + index * 5)), time: CMTime(value: CMTimeValue(index), timescale: 30))
            Thread.sleep(forTimeInterval: 0.02)
        }
        wait(for: [done], timeout: 20)

        lock.withLock {
            XCTAssertEqual(config?.width, 1280)
            XCTAssertEqual(config?.height, 720)
            let sets = [UInt8](config?.parameterSets ?? Data())
            XCTAssertEqual(Array(sets.prefix(4)), [0, 0, 0, 1])
            XCTAssertEqual(sets[4] & 0x1F, 7, "первым идёт SPS")
            XCTAssertTrue(frames[0].isKeyframe)
            XCTAssertEqual([UInt8](frames[0].data.prefix(4)), [0, 0, 0, 1])
            XCTAssertEqual(frames.map(\.timestamp), frames.map(\.timestamp).sorted())
        }
        encoder.invalidate()
    }

    private func makeFrame(luma: UInt8) throws -> CVPixelBuffer {
        var buffer: CVPixelBuffer?
        let attributes = [kCVPixelBufferIOSurfacePropertiesKey: [:] as CFDictionary] as CFDictionary
        CVPixelBufferCreate(nil, 1280, 720, kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange, attributes, &buffer)
        let result = try XCTUnwrap(buffer)
        CVPixelBufferLockBaseAddress(result, [])
        for plane in 0..<2 {
            memset(CVPixelBufferGetBaseAddressOfPlane(result, plane), Int32(plane == 0 ? luma : 128),
                   CVPixelBufferGetBytesPerRowOfPlane(result, plane) * CVPixelBufferGetHeightOfPlane(result, plane))
        }
        CVPixelBufferUnlockBaseAddress(result, [])
        return result
    }
}

final class ServerTests: XCTestCase {
    /// Полный handshake, heartbeat и кадр через настоящий TCP на loopback.
    func testHandshakeAndStreaming() throws {
        let port: UInt16 = 47911
        let device = DeviceInfo(id: "test", name: "Test", model: "iPhone0,0", system: "iOS")
        let server = StreamServer(snapshot: .init(device: device, capabilities: Capabilities(),
                                                  settings: CameraSettings(), status: DeviceStatus()), port: port)
        let listening = expectation(description: "слушает")
        listening.assertForOverFulfill = false
        server.onServerState = { if $0 == .listening { listening.fulfill() } }
        let needConfig = expectation(description: "нужна конфигурация")
        needConfig.assertForOverFulfill = false
        server.onNeedConfig = {
            server.send(config: EncodedConfig(width: 1280, height: 720, fps: 30, parameterSets: Data([0, 0, 0, 1, 0x67])))
            server.send(frame: EncodedFrame(isKeyframe: false, timestamp: 1, data: Data([9])))
            server.send(frame: EncodedFrame(isKeyframe: true, timestamp: 2, data: Data([1, 2, 3])))
            needConfig.fulfill()
        }
        server.start()
        wait(for: [listening], timeout: 10)

        let client = NWConnection(host: "127.0.0.1", port: NWEndpoint.Port(rawValue: port)!, using: .tcp)
        let finished = expectation(description: "все пакеты")
        finished.assertForOverFulfill = false
        var parser = PacketParser()
        var received: [Packet] = []
        func receive() {
            client.receive(minimumIncompleteLength: 1, maximumLength: 65_536) { data, _, complete, error in
                if let data { parser.append(data) }
                while let packet = try? parser.next() { received.append(packet) }
                if received.count >= 4 { finished.fulfill() }
                if !complete, error == nil { receive() }
            }
        }
        client.start(queue: .main)
        receive()
        let hello = #"{"type":"hello","protocol":1,"minProtocol":1,"clientId":"abc","name":"PC"}"#
        client.send(content: Packet(type: .control, timestamp: 0, payload: Data(hello.utf8)).encoded(),
                    completion: .idempotent)
        client.send(content: Packet(type: .heartbeat, timestamp: 0, payload: Data(repeating: 7, count: 16)).encoded(),
                    completion: .idempotent)
        wait(for: [needConfig, finished], timeout: 10)

        let welcome = received.first { $0.type == PacketType.control.rawValue }
        let object = try JSONSerialization.jsonObject(with: try XCTUnwrap(welcome).payload) as? [String: Any]
        XCTAssertEqual(object?["type"] as? String, "welcome")
        XCTAssertEqual(object?["protocol"] as? Int, 1)
        let frames = received.filter { $0.type == PacketType.videoFrame.rawValue }
        XCTAssertEqual(frames.count, 1, "кадры до первого ключевого не отправляются")
        XCTAssertEqual(frames.first?.flags, Packet.flagKeyframe)
        let pong = received.first { $0.type == PacketType.heartbeat.rawValue }
        XCTAssertEqual(pong?.payload, Data(repeating: 7, count: 16))
        XCTAssertEqual(pong?.flags, Packet.flagPong)
        client.cancel()
        server.stop(reason: "stopped")
    }
}
