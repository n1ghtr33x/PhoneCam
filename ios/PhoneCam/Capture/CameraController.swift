import AVFoundation
import UIKit

/// Управляет AVCaptureSession. Вся работа с камерой идёт на `sessionQueue`.
final class CameraController: NSObject {
    let session = AVCaptureSession()

    /// Вызываются на очередях захвата.
    var onVideo: ((CVPixelBuffer, CMTime) -> Void)?
    var onAudio: ((CMSampleBuffer) -> Void)?
    /// Вызываются на главной очереди.
    var onState: ((CameraState) -> Void)?
    var onApplied: ((_ requested: CameraSettings, _ effective: CameraSettings) -> Void)?

    private let sessionQueue = DispatchQueue(label: "phonecam.session")
    private let videoQueue = DispatchQueue(label: "phonecam.video", qos: .userInteractive)
    private let audioQueue = DispatchQueue(label: "phonecam.audio", qos: .userInteractive)

    private let videoOutput = AVCaptureVideoDataOutput()
    private let audioOutput = AVCaptureAudioDataOutput()
    private var videoInput: AVCaptureDeviceInput?
    private var audioInput: AVCaptureDeviceInput?

    private var applied: CameraSettings?
    private var requested = CameraSettings()
    private var shouldRun = false
    private var outputsReady = false
    private var deviceOrientation: AVCaptureVideoOrientation = .landscapeRight
    private var observers: [NSObjectProtocol] = []

    override init() {
        super.init()
        observe()
    }

    deinit { observers.forEach(NotificationCenter.default.removeObserver) }

    // MARK: - Возможности

    static func device(for lens: Lens) -> AVCaptureDevice? {
        switch lens {
        case .wide: return .default(.builtInWideAngleCamera, for: .video, position: .back)
        case .ultrawide: return .default(.builtInUltraWideCamera, for: .video, position: .back)
        case .tele: return .default(.builtInTelephotoCamera, for: .video, position: .back)
        case .front: return .default(.builtInWideAngleCamera, for: .video, position: .front)
        }
    }

    static func capabilities() -> Capabilities {
        Capabilities(lenses: Lens.allCases.compactMap { lens in
            guard let device = device(for: lens) else { return nil }
            let formats: [FormatCapability] = Resolution.allCases.compactMap { resolution in
                let best = matchingFormats(device, resolution).map(maxFps).max() ?? 0
                guard best >= 30 else { return nil }
                return FormatCapability(resolution: resolution, maxFps: best >= 60 ? 60 : 30)
            }
            let stabilization = Stabilization.allCases.filter { mode in
                mode == .off || device.formats.contains { $0.isVideoStabilizationModeSupported(mode.avMode) }
            }
            return LensCapability(
                id: lens, name: lens.title, minZoom: 1, maxZoom: maxZoom(device), hasTorch: device.hasTorch,
                minExposureBias: Double(max(device.minExposureTargetBias, -4)),
                maxExposureBias: Double(min(device.maxExposureTargetBias, 4)),
                formats: formats, stabilization: stabilization)
        })
    }

    private static func maxZoom(_ device: AVCaptureDevice) -> Double {
        let limit = device.formats.map(\.videoMaxZoomFactor).max() ?? 1
        return Double(min(limit, 10))
    }

    private static func maxFps(_ format: AVCaptureDevice.Format) -> Double {
        format.videoSupportedFrameRateRanges.map(\.maxFrameRate).max() ?? 0
    }

    private static func matchingFormats(_ device: AVCaptureDevice, _ resolution: Resolution) -> [AVCaptureDevice.Format] {
        device.formats.filter { format in
            let dimensions = CMVideoFormatDescriptionGetDimensions(format.formatDescription)
            let type = CMFormatDescriptionGetMediaSubType(format.formatDescription)
            return dimensions.width == resolution.width && dimensions.height == resolution.height
                && type == kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        }
    }

    // MARK: - Управление

    func start(with settings: CameraSettings) {
        sessionQueue.async { [self] in
            requested = settings
            shouldRun = true
            switch AVCaptureDevice.authorizationStatus(for: .video) {
            case .authorized:
                startAuthorized()
            case .notDetermined:
                AVCaptureDevice.requestAccess(for: .video) { granted in
                    self.sessionQueue.async {
                        if granted { self.startAuthorized() } else { self.report(.denied) }
                    }
                }
            default:
                report(.denied)
            }
        }
    }

    func stop() {
        sessionQueue.async { [self] in
            shouldRun = false
            if session.isRunning { session.stopRunning() }
            report(.stopped)
        }
    }

    func apply(_ settings: CameraSettings) {
        sessionQueue.async { [self] in
            requested = settings
            guard shouldRun, AVCaptureDevice.authorizationStatus(for: .video) == .authorized else { return }
            configure(settings)
        }
    }

    func setDeviceOrientation(_ orientation: UIDeviceOrientation) {
        let value: AVCaptureVideoOrientation
        switch orientation {
        case .portrait: value = .portrait
        case .portraitUpsideDown: value = .portraitUpsideDown
        // У UIDevice и AVFoundation «лево» и «право» противоположны.
        case .landscapeLeft: value = .landscapeRight
        case .landscapeRight: value = .landscapeLeft
        default: return // лежит на столе — оставляем прежнюю
        }
        sessionQueue.async { [self] in
            guard deviceOrientation != value else { return }
            deviceOrientation = value
            if let applied { updateConnection(applied) }
        }
    }

    /// Точка в координатах сенсора (как у `captureDevicePointConverted`).
    func focus(atDevicePoint point: CGPoint) {
        sessionQueue.async { [self] in focusOnQueue(point) }
    }

    /// Точка 0…1 в координатах передаваемого кадра.
    func focus(atImagePoint point: CGPoint) {
        sessionQueue.async { [self] in
            guard let connection = videoOutput.connection(with: .video) else { return }
            focusOnQueue(Self.devicePoint(fromImage: point, orientation: connection.videoOrientation,
                                          mirrored: connection.isVideoMirrored,
                                          front: videoInput?.device.position == .front))
        }
    }

    /// Координаты сенсора: (0,0) — левый верхний угол кадра при «родной» ориентации,
    /// это landscapeRight для задних камер и landscapeLeft для фронтальной.
    static func devicePoint(fromImage point: CGPoint, orientation: AVCaptureVideoOrientation,
                            mirrored: Bool, front: Bool) -> CGPoint {
        let x = mirrored ? 1 - point.x : point.x
        let y = point.y
        let result: CGPoint
        switch orientation {
        case .landscapeLeft: result = CGPoint(x: 1 - x, y: 1 - y)
        case .portrait: result = CGPoint(x: y, y: 1 - x)
        case .portraitUpsideDown: result = CGPoint(x: 1 - y, y: x)
        default: result = CGPoint(x: x, y: y)
        }
        // Фронтальная камера смотрит в обратную сторону: в вертикальном положении поворот тот же,
        // а два горизонтальных меняются местами.
        guard front, orientation == .landscapeLeft || orientation == .landscapeRight else { return result }
        return CGPoint(x: 1 - result.x, y: 1 - result.y)
    }

    // MARK: - Настройка сессии

    private func startAuthorized() {
        guard shouldRun else { return }
        configure(requested)
        guard videoInput != nil else {
            report(.stopped)
            return
        }
        if !session.isRunning { session.startRunning() }
        // Фонарик гаснет при остановке сессии, поэтому включаем его после запуска.
        if let applied, let device = videoInput?.device { applyTorch(applied.torch, to: device) }
        report(session.isRunning ? .running : .interrupted)
    }

    private func configure(_ settings: CameraSettings) {
        var effective = settings.sanitized()
        let previous = applied
        let needsFormat = previous == nil || videoInput == nil || previous?.lens != effective.lens
            || previous?.resolution != effective.resolution || previous?.fps != effective.fps

        if needsFormat || previous?.audio != effective.audio {
            session.beginConfiguration()
            prepareOutputs()
            if needsFormat { configureVideo(&effective) }
            configureAudio(&effective)
            session.commitConfiguration()
        }
        guard let device = videoInput?.device else { return }

        effective.zoom = min(max(effective.zoom, 1), Self.maxZoom(device))
        effective.exposureBias = min(max(effective.exposureBias, Double(device.minExposureTargetBias)),
                                     Double(device.maxExposureTargetBias))
        if !device.hasTorch { effective.torch = 0 }
        if !device.activeFormat.isVideoStabilizationModeSupported(effective.stabilization.avMode) {
            effective.stabilization = .off
        }

        applyDeviceControls(effective, previous: needsFormat ? nil : previous, device: device)
        updateConnection(effective)
        applied = effective
        DispatchQueue.main.async { self.onApplied?(settings, effective) }
    }

    private func prepareOutputs() {
        guard !outputsReady else { return }
        outputsReady = true
        session.automaticallyConfiguresCaptureDeviceForWideColor = false
        videoOutput.videoSettings = [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        ]
        videoOutput.alwaysDiscardsLateVideoFrames = true
        videoOutput.setSampleBufferDelegate(self, queue: videoQueue)
        if session.canAddOutput(videoOutput) { session.addOutput(videoOutput) }
        audioOutput.setSampleBufferDelegate(self, queue: audioQueue)
    }

    private func configureVideo(_ settings: inout CameraSettings) {
        guard let device = Self.device(for: settings.lens) ?? Self.device(for: .wide) else { return }
        if device.deviceType == .builtInWideAngleCamera && device.position == .back { settings.lens = .wide }

        if videoInput?.device.uniqueID != device.uniqueID {
            guard let input = try? AVCaptureDeviceInput(device: device) else { return }
            let old = videoInput
            if let old { session.removeInput(old) }
            if session.canAddInput(input) {
                session.addInput(input)
                videoInput = input
            } else {
                if let old, session.canAddInput(old) { session.addInput(old) }
                return
            }
        }

        guard let choice = Self.chooseFormat(device, resolution: settings.resolution, fps: settings.fps),
              (try? device.lockForConfiguration()) != nil else { return }
        defer { device.unlockForConfiguration() }
        device.activeFormat = choice.format
        let duration = CMTime(value: 1, timescale: CMTimeScale(choice.fps))
        device.activeVideoMinFrameDuration = duration
        device.activeVideoMaxFrameDuration = duration
        settings.resolution = choice.resolution
        settings.fps = choice.fps
    }

    private static func chooseFormat(_ device: AVCaptureDevice, resolution: Resolution, fps: Int)
        -> (format: AVCaptureDevice.Format, resolution: Resolution, fps: Int)? {
        let smaller = Resolution.allCases.filter { $0.width < resolution.width }.reversed()
        for candidate in [resolution] + smaller {
            for rate in fps > 30 ? [fps, 30] : [30] {
                let formats = matchingFormats(device, candidate).filter { maxFps($0) >= Double(rate) }
                // Сначала самый широкий угол, затем формат с меньшим максимумом fps:
                // высокоскоростные форматы хуже по качеству из-за биннинга.
                let best = formats.max { a, b in
                    if abs(a.videoFieldOfView - b.videoFieldOfView) > 0.5 {
                        return a.videoFieldOfView < b.videoFieldOfView
                    }
                    return maxFps(a) > maxFps(b)
                }
                if let best { return (best, candidate, rate) }
            }
        }
        return nil
    }

    private func configureAudio(_ settings: inout CameraSettings) {
        if settings.audio, audioInput == nil {
            guard AVCaptureDevice.authorizationStatus(for: .audio) == .authorized,
                  let device = AVCaptureDevice.default(for: .audio),
                  let input = try? AVCaptureDeviceInput(device: device), session.canAddInput(input) else {
                settings.audio = false
                if AVCaptureDevice.authorizationStatus(for: .audio) == .notDetermined { requestMicrophone() }
                return
            }
            session.addInput(input)
            audioInput = input
            if !session.outputs.contains(audioOutput), session.canAddOutput(audioOutput) {
                session.addOutput(audioOutput)
            }
        } else if !settings.audio, let input = audioInput {
            session.removeInput(input)
            session.removeOutput(audioOutput)
            audioInput = nil
        }
    }

    private func requestMicrophone() {
        AVCaptureDevice.requestAccess(for: .audio) { granted in
            guard granted else { return }
            self.sessionQueue.async {
                guard self.shouldRun else { return }
                var settings = self.applied ?? self.requested
                settings.audio = true
                self.requested = settings
                self.configure(settings)
                // Пользователь включал звук до ответа на запрос: возвращаем переключатель.
                if let applied = self.applied {
                    var before = applied
                    before.audio = false
                    DispatchQueue.main.async { self.onApplied?(before, applied) }
                }
            }
        }
    }

    private func applyDeviceControls(_ settings: CameraSettings, previous: CameraSettings?, device: AVCaptureDevice) {
        guard (try? device.lockForConfiguration()) != nil else { return }
        if previous?.zoom != settings.zoom {
            device.videoZoomFactor = min(max(CGFloat(settings.zoom), device.minAvailableVideoZoomFactor),
                                         device.maxAvailableVideoZoomFactor)
        }
        if previous?.exposureBias != settings.exposureBias {
            device.setExposureTargetBias(Float(settings.exposureBias), completionHandler: nil)
        }
        if previous?.aeLock != settings.aeLock {
            let mode: AVCaptureDevice.ExposureMode = settings.aeLock ? .locked : .continuousAutoExposure
            if device.isExposureModeSupported(mode) { device.exposureMode = mode }
        }
        if previous?.afLock != settings.afLock {
            let mode: AVCaptureDevice.FocusMode = settings.afLock ? .locked : .continuousAutoFocus
            if device.isFocusModeSupported(mode) { device.focusMode = mode }
        }
        if previous?.wbLock != settings.wbLock {
            let mode: AVCaptureDevice.WhiteBalanceMode = settings.wbLock ? .locked : .continuousAutoWhiteBalance
            if device.isWhiteBalanceModeSupported(mode) { device.whiteBalanceMode = mode }
        }
        device.unlockForConfiguration()
        if previous?.torch != settings.torch { applyTorch(settings.torch, to: device) }
    }

    private func applyTorch(_ level: Double, to device: AVCaptureDevice) {
        guard device.hasTorch, device.isTorchAvailable, (try? device.lockForConfiguration()) != nil else { return }
        if level > 0.01 {
            let clamped = min(Float(level), AVCaptureDevice.maxAvailableTorchLevel)
            try? device.setTorchModeOn(level: clamped)
        } else if device.torchMode != .off {
            device.torchMode = .off
        }
        device.unlockForConfiguration()
    }

    private func updateConnection(_ settings: CameraSettings) {
        guard let connection = videoOutput.connection(with: .video) else { return }
        let orientation: AVCaptureVideoOrientation
        switch settings.orientation {
        case .auto: orientation = deviceOrientation
        case .landscape: orientation = .landscapeRight
        case .landscapeFlipped: orientation = .landscapeLeft
        case .portrait: orientation = .portrait
        }
        if connection.isVideoOrientationSupported, connection.videoOrientation != orientation {
            connection.videoOrientation = orientation
        }
        if connection.isVideoMirroringSupported {
            if connection.automaticallyAdjustsVideoMirroring { connection.automaticallyAdjustsVideoMirroring = false }
            if connection.isVideoMirrored != settings.mirror { connection.isVideoMirrored = settings.mirror }
        }
        if connection.isVideoStabilizationSupported,
           connection.preferredVideoStabilizationMode != settings.stabilization.avMode {
            connection.preferredVideoStabilizationMode = settings.stabilization.avMode
        }
    }

    private func focusOnQueue(_ point: CGPoint) {
        guard let device = videoInput?.device, (try? device.lockForConfiguration()) != nil else { return }
        defer { device.unlockForConfiguration() }
        let locked = applied
        if device.isFocusPointOfInterestSupported {
            device.focusPointOfInterest = point
            // .autoFocus наводится один раз и сам фиксируется — это и нужно при AF-lock.
            let mode: AVCaptureDevice.FocusMode = locked?.afLock == true ? .autoFocus : .continuousAutoFocus
            if device.isFocusModeSupported(mode) { device.focusMode = mode }
        }
        if device.isExposurePointOfInterestSupported {
            device.exposurePointOfInterest = point
            let mode: AVCaptureDevice.ExposureMode = locked?.aeLock == true ? .autoExpose : .continuousAutoExposure
            if device.isExposureModeSupported(mode) { device.exposureMode = mode }
        }
    }

    // MARK: - Прерывания

    private func observe() {
        let center = NotificationCenter.default
        func on(_ name: Notification.Name, _ body: @escaping (Notification) -> Void) {
            observers.append(center.addObserver(forName: name, object: session, queue: nil, using: body))
        }
        on(.AVCaptureSessionWasInterrupted) { [weak self] _ in self?.report(.interrupted) }
        on(.AVCaptureSessionInterruptionEnded) { [weak self] _ in self?.resume() }
        on(.AVCaptureSessionRuntimeError) { [weak self] _ in
            self?.sessionQueue.asyncAfter(deadline: .now() + 0.5) { self?.resumeOnQueue() }
        }
    }

    private func resume() {
        sessionQueue.async { [self] in resumeOnQueue() }
    }

    private func resumeOnQueue() {
        guard shouldRun else { return }
        startAuthorized()
    }

    private func report(_ state: CameraState) {
        DispatchQueue.main.async { self.onState?(state) }
    }
}

extension CameraController: AVCaptureVideoDataOutputSampleBufferDelegate, AVCaptureAudioDataOutputSampleBufferDelegate {
    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer,
                       from connection: AVCaptureConnection) {
        if output === videoOutput {
            guard let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
            onVideo?(pixelBuffer, CMSampleBufferGetPresentationTimeStamp(sampleBuffer))
        } else {
            onAudio?(sampleBuffer)
        }
    }
}

extension Stabilization {
    var avMode: AVCaptureVideoStabilizationMode {
        switch self {
        case .off: return .off
        case .standard: return .standard
        case .cinematic: return .cinematic
        }
    }
}
