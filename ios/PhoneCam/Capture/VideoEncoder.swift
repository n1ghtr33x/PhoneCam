import CoreMedia
import Foundation
import VideoToolbox

struct EncodedConfig: Equatable {
    var width: Int
    var height: Int
    var fps: Int
    /// SPS и PPS в Annex B.
    var parameterSets: Data

    func payload() -> Data {
        var data = Data(capacity: 6 + parameterSets.count)
        data.append(1) // H.264
        data.appendBigEndian(UInt16(width))
        data.appendBigEndian(UInt16(height))
        data.append(UInt8(clamping: fps))
        data.append(parameterSets)
        return data
    }
}

struct EncodedFrame {
    var isKeyframe: Bool
    /// Микросекунды host-часов.
    var timestamp: UInt64
    /// NAL-юниты в Annex B.
    var data: Data
}

/// Аппаратный H.264 без B-кадров. Сессия создаётся по размеру первого кадра и
/// пересоздаётся при его изменении (смена разрешения или поворот телефона).
final class VideoEncoder {
    var onConfig: ((EncodedConfig) -> Void)?
    var onFrame: ((EncodedFrame) -> Void)?

    private let lock = NSLock()
    private var session: VTCompressionSession?
    private var sessionWidth: Int32 = 0
    private var sessionHeight: Int32 = 0
    private var sessionFps = 0
    private var sessionInterval = 0
    private var fps = 30
    private var keyframeInterval = 2
    private var bitrate = 10_000_000
    private var needsKeyframe = true
    private var lastConfig: EncodedConfig?

    private static let startCode: [UInt8] = [0, 0, 0, 1]

    deinit { invalidate() }

    func configure(fps: Int, keyframeInterval: Int) {
        lock.lock(); defer { lock.unlock() }
        self.fps = fps
        self.keyframeInterval = keyframeInterval
    }

    func setBitrate(_ bitsPerSecond: Int) {
        lock.lock(); defer { lock.unlock() }
        guard bitrate != bitsPerSecond else { return }
        bitrate = bitsPerSecond
        if let session { Self.applyBitrate(bitsPerSecond, to: session) }
    }

    func requestKeyframe() {
        lock.lock(); defer { lock.unlock() }
        needsKeyframe = true
    }

    /// Новому клиенту конфигурация нужна заново, даже если она не изменилась.
    func resendConfig() {
        lock.lock(); defer { lock.unlock() }
        lastConfig = nil
        needsKeyframe = true
    }

    func invalidate() {
        lock.lock()
        let old = session
        session = nil
        lastConfig = nil
        needsKeyframe = true
        lock.unlock()
        if let old { VTCompressionSessionInvalidate(old) }
    }

    func encode(_ pixelBuffer: CVPixelBuffer, time: CMTime) {
        let width = Int32(CVPixelBufferGetWidth(pixelBuffer))
        let height = Int32(CVPixelBufferGetHeight(pixelBuffer))

        lock.lock()
        var stale: VTCompressionSession?
        if session == nil || width != sessionWidth || height != sessionHeight
            || fps != sessionFps || keyframeInterval != sessionInterval {
            stale = session
            session = Self.makeSession(width: width, height: height, fps: fps,
                                       interval: keyframeInterval, bitrate: bitrate)
            sessionWidth = width
            sessionHeight = height
            sessionFps = fps
            sessionInterval = keyframeInterval
            needsKeyframe = true
        }
        let current = session
        let frameFps = fps
        let forceKeyframe = needsKeyframe
        needsKeyframe = false
        lock.unlock()

        // Вне блокировки: Invalidate ждёт обработчики, а они берут тот же lock.
        if let stale { VTCompressionSessionInvalidate(stale) }
        guard let current else { return }

        let properties: CFDictionary? = forceKeyframe
            ? [kVTEncodeFrameOptionKey_ForceKeyFrame: true] as CFDictionary
            : nil
        let status = VTCompressionSessionEncodeFrame(
            current,
            imageBuffer: pixelBuffer,
            presentationTimeStamp: time,
            duration: .invalid,
            frameProperties: properties,
            infoFlagsOut: nil
        ) { [weak self] status, _, sampleBuffer in
            guard let self else { return }
            guard status == noErr, let sampleBuffer, CMSampleBufferDataIsReady(sampleBuffer) else {
                if forceKeyframe { self.requestKeyframe() }
                return
            }
            self.handle(sampleBuffer, fps: frameFps)
        }

        if status != noErr {
            // Обычно kVTInvalidSessionErr после возврата из фона.
            invalidate()
        }
    }

    private func handle(_ sampleBuffer: CMSampleBuffer, fps: Int) {
        let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false)
            as? [[CFString: Any]]
        let notSync = attachments?.first?[kCMSampleAttachmentKey_NotSync] as? Bool ?? false
        let isKeyframe = !notSync

        if isKeyframe, let format = CMSampleBufferGetFormatDescription(sampleBuffer),
           let sets = Self.parameterSets(from: format) {
            let dimensions = CMVideoFormatDescriptionGetDimensions(format)
            let config = EncodedConfig(width: Int(dimensions.width), height: Int(dimensions.height),
                                       fps: fps, parameterSets: sets)
            lock.lock()
            let changed = config != lastConfig
            lastConfig = config
            lock.unlock()
            if changed { onConfig?(config) }
        }

        guard let block = CMSampleBufferGetDataBuffer(sampleBuffer),
              let data = Self.annexB(from: block) else { return }
        let time = CMSampleBufferGetPresentationTimeStamp(sampleBuffer)
        onFrame?(EncodedFrame(isKeyframe: isKeyframe, timestamp: time.microseconds, data: data))
    }

    private static func makeSession(width: Int32, height: Int32, fps: Int,
                                    interval: Int, bitrate: Int) -> VTCompressionSession? {
        let lowLatency = [kVTVideoEncoderSpecification_EnableLowLatencyRateControl: true] as CFDictionary
        var session: VTCompressionSession?
        for specification in [lowLatency, nil] as [CFDictionary?] {
            let status = VTCompressionSessionCreate(
                allocator: nil, width: width, height: height, codecType: kCMVideoCodecType_H264,
                encoderSpecification: specification, imageBufferAttributes: nil, compressedDataAllocator: nil,
                outputCallback: nil, refcon: nil, compressionSessionOut: &session)
            if status == noErr, session != nil { break }
            session = nil
        }
        guard let session else { return nil }

        // Неподдержанное свойство возвращает ошибку и не мешает остальным.
        func set(_ key: CFString, _ value: Any) {
            VTSessionSetProperty(session, key: key, value: value as CFTypeRef)
        }
        set(kVTCompressionPropertyKey_RealTime, true)
        set(kVTCompressionPropertyKey_AllowFrameReordering, false)
        set(kVTCompressionPropertyKey_ProfileLevel, kVTProfileLevel_H264_High_AutoLevel)
        set(kVTCompressionPropertyKey_ExpectedFrameRate, fps)
        set(kVTCompressionPropertyKey_MaxKeyFrameInterval, fps * interval)
        set(kVTCompressionPropertyKey_MaxKeyFrameIntervalDuration, interval)
        set(kVTCompressionPropertyKey_PrioritizeEncodingSpeedOverQuality, true)
        set(kVTCompressionPropertyKey_ColorPrimaries, kCVImageBufferColorPrimaries_ITU_R_709_2)
        set(kVTCompressionPropertyKey_TransferFunction, kCVImageBufferTransferFunction_ITU_R_709_2)
        set(kVTCompressionPropertyKey_YCbCrMatrix, kCVImageBufferYCbCrMatrix_ITU_R_709_2)
        applyBitrate(bitrate, to: session)
        VTCompressionSessionPrepareToEncodeFrames(session)
        return session
    }

    private static func applyBitrate(_ bitrate: Int, to session: VTCompressionSession) {
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_AverageBitRate, value: bitrate as CFNumber)
        // Не больше 1,5 среднего битрейта за секунду, иначе ключевые кадры забивают Wi-Fi.
        let limits = [bitrate * 3 / 16, 1] as CFArray
        VTSessionSetProperty(session, key: kVTCompressionPropertyKey_DataRateLimits, value: limits)
    }

    private static func parameterSets(from format: CMFormatDescription) -> Data? {
        var count = 0
        guard CMVideoFormatDescriptionGetH264ParameterSetAtIndex(
            format, parameterSetIndex: 0, parameterSetPointerOut: nil, parameterSetSizeOut: nil,
            parameterSetCountOut: &count, nalUnitHeaderLengthOut: nil) == noErr, count >= 2 else { return nil }
        var result = Data()
        for index in 0..<count {
            var pointer: UnsafePointer<UInt8>?
            var size = 0
            guard CMVideoFormatDescriptionGetH264ParameterSetAtIndex(
                format, parameterSetIndex: index, parameterSetPointerOut: &pointer, parameterSetSizeOut: &size,
                parameterSetCountOut: nil, nalUnitHeaderLengthOut: nil) == noErr, let pointer else { return nil }
            result.append(contentsOf: startCode)
            result.append(pointer, count: size)
        }
        return result
    }

    /// VideoToolbox отдаёт AVCC: перед каждым NAL — длина в 4 байта. Стартовый код
    /// такой же длины, поэтому достаточно заменить длины на месте.
    private static func annexB(from block: CMBlockBuffer) -> Data? {
        let length = CMBlockBufferGetDataLength(block)
        guard length > 4 else { return nil }
        var data = Data(count: length)
        let status = data.withUnsafeMutableBytes { buffer in
            CMBlockBufferCopyDataBytes(block, atOffset: 0, dataLength: length, destination: buffer.baseAddress!)
        }
        guard status == noErr else { return nil }

        var offset = 0
        while offset + 4 <= length {
            let nalLength = Int(data.readBigEndian(UInt32.self, at: offset))
            guard nalLength > 0, offset + 4 + nalLength <= length else { return nil }
            data.replaceSubrange(offset..<offset + 4, with: startCode)
            offset += 4 + nalLength
        }
        return data
    }
}

extension CMTime {
    var microseconds: UInt64 {
        guard isNumeric else { return HostClock.microseconds }
        let value = CMTimeConvertScale(self, timescale: 1_000_000, method: .default).value
        return UInt64(max(value, 0))
    }
}

enum HostClock {
    static var microseconds: UInt64 {
        let time = CMClockGetTime(CMClockGetHostTimeClock())
        return UInt64(max(CMTimeConvertScale(time, timescale: 1_000_000, method: .default).value, 0))
    }
}
