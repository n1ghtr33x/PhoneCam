import AVFoundation
import Foundation

struct AudioFormatInfo: Equatable {
    var channels: UInt8
    var sampleRate: UInt32

    func payload() -> Data {
        var data = Data(capacity: 6)
        data.append(1) // PCM s16le
        data.append(channels)
        data.appendBigEndian(sampleRate)
        return data
    }
}

/// Превращает буферы микрофона в PCM s16le interleaved.
enum AudioPacketizer {
    static func convert(_ sampleBuffer: CMSampleBuffer) -> (format: AudioFormatInfo, timestamp: UInt64, data: Data)? {
        guard let description = CMSampleBufferGetFormatDescription(sampleBuffer),
              let asbd = CMAudioFormatDescriptionGetStreamBasicDescription(description)?.pointee,
              asbd.mFormatID == kAudioFormatLinearPCM,
              asbd.mChannelsPerFrame > 0 else { return nil }

        let frames = CMSampleBufferGetNumSamples(sampleBuffer)
        guard frames > 0,
              let sourceFormat = AVAudioFormat(cmAudioFormatDescription: description) as AVAudioFormat?,
              let source = AVAudioPCMBuffer(pcmFormat: sourceFormat, frameCapacity: AVAudioFrameCount(frames))
        else { return nil }
        source.frameLength = AVAudioFrameCount(frames)
        guard CMSampleBufferCopyPCMDataIntoAudioBufferList(
            sampleBuffer, at: 0, frameCount: Int32(frames), into: source.mutableAudioBufferList) == noErr
        else { return nil }

        let info = AudioFormatInfo(channels: UInt8(clamping: asbd.mChannelsPerFrame),
                                   sampleRate: UInt32(asbd.mSampleRate))
        let timestamp = CMSampleBufferGetPresentationTimeStamp(sampleBuffer).microseconds
        guard let data = interleavedInt16(source) else { return nil }
        return (info, timestamp, data)
    }

    private static func interleavedInt16(_ buffer: AVAudioPCMBuffer) -> Data? {
        let frames = Int(buffer.frameLength)
        let channels = Int(buffer.format.channelCount)
        let interleaved = buffer.format.isInterleaved
        var output = [Int16](repeating: 0, count: frames * channels)

        if let samples = buffer.int16ChannelData {
            for channel in 0..<channels {
                let pointer = interleaved ? samples[0] + channel : samples[channel]
                let step = interleaved ? channels : 1
                for frame in 0..<frames { output[frame * channels + channel] = pointer[frame * step] }
            }
        } else if let samples = buffer.floatChannelData {
            for channel in 0..<channels {
                let pointer = interleaved ? samples[0] + channel : samples[channel]
                let step = interleaved ? channels : 1
                for frame in 0..<frames {
                    let value = min(max(pointer[frame * step], -1), 1)
                    output[frame * channels + channel] = Int16(value * 32767)
                }
            }
        } else {
            return nil
        }
        // Все устройства Apple little-endian.
        return output.withUnsafeBytes { Data($0) }
    }
}
