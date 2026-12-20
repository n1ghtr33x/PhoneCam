import Combine
import Network
import SwiftUI
import UIKit

/// Связывает камеру, кодер, сервер и интерфейс.
@MainActor
final class AppModel: ObservableObject {
    @Published var settings: CameraSettings {
        didSet { settingsChanged(from: oldValue) }
    }
    @Published var deviceName: String {
        didSet { deviceNameChanged(from: oldValue) }
    }
    @Published private(set) var capabilities: Capabilities
    @Published private(set) var status = DeviceStatus()
    @Published private(set) var serverState: ServerState = .stopped
    @Published private(set) var client: ClientSummary?
    @Published private(set) var address: String?
    @Published var pending: PendingClient?

    let camera = CameraController()

    private let encoder = VideoEncoder()
    private let server: StreamServer
    private let clientFlag = AtomicFlag()
    private let pathMonitor = NWPathMonitor()
    private var applyingEffective = false
    private var isActive = false
    private var brightnessBeforeDim: CGFloat?
    private var cancellables: Set<AnyCancellable> = []

    private static let settingsKey = "cameraSettings"
    private static let nameKey = "deviceName"

    init() {
        var saved = UserDefaults.standard.data(forKey: Self.settingsKey)
            .flatMap { try? JSONDecoder().decode(CameraSettings.self, from: $0) } ?? CameraSettings()
        saved.dimScreen = false
        saved.torch = 0
        let name = UserDefaults.standard.string(forKey: Self.nameKey) ?? UIDevice.current.name
        let capabilities = CameraController.capabilities()

        settings = saved
        deviceName = name
        self.capabilities = capabilities
        server = StreamServer(snapshot: .init(device: DeviceIdentity.info(name: name), capabilities: capabilities,
                                              settings: saved, status: DeviceStatus()))
        encoder.configure(fps: saved.fps, keyframeInterval: saved.keyframeInterval)
        encoder.setBitrate(saved.bitrateKbps * 1000)

        connectPipeline()
        connectServer()
        observeDevice()
    }

    // MARK: - Жизненный цикл

    func scenePhaseChanged(_ phase: ScenePhase) {
        switch phase {
        case .active: activate()
        case .background: deactivate()
        default: break // Пункт управления и звонки баннером камеру не останавливают.
        }
    }

    private func activate() {
        guard !isActive else { return }
        isActive = true
        UIApplication.shared.isIdleTimerDisabled = true
        UIDevice.current.beginGeneratingDeviceOrientationNotifications()
        camera.setDeviceOrientation(UIDevice.current.orientation)
        camera.start(with: settings)
        server.start()
        refreshStatus()
    }

    private func deactivate() {
        guard isActive else { return }
        isActive = false
        settings.dimScreen = false
        UIApplication.shared.isIdleTimerDisabled = false
        // iOS всё равно остановит камеру в фоне. Закрываем соединение сами, чтобы ПК
        // сразу узнал причину и начал переподключаться.
        server.stop(reason: "background")
        camera.stop()
        encoder.invalidate()
    }

    func resolvePending(_ client: PendingClient, allow: Bool) {
        server.resolvePending(id: client.id, allow: allow)
    }

    func forgetTrustedComputers() { server.forgetTrusted() }

    // MARK: - Связи

    private func connectPipeline() {
        let encoder = encoder, server = server, flag = clientFlag
        camera.onVideo = { buffer, time in
            if flag.value { encoder.encode(buffer, time: time) }
        }
        camera.onAudio = { sample in
            guard flag.value, let packet = AudioPacketizer.convert(sample) else { return }
            server.send(audio: packet.format, timestamp: packet.timestamp, data: packet.data)
        }
        encoder.onConfig = { server.send(config: $0) }
        encoder.onFrame = { server.send(frame: $0) }
        server.onNeedConfig = { encoder.resendConfig() }
        server.onNeedKeyframe = { encoder.requestKeyframe() }

        camera.onState = { [weak self] state in
            self?.status.camera = state
            self?.pushSnapshot()
        }
        camera.onApplied = { [weak self] requested, effective in
            guard let self, self.settings == requested, requested != effective else { return }
            self.applyingEffective = true
            self.settings = effective
            self.applyingEffective = false
        }
    }

    private func connectServer() {
        server.onServerState = { [weak self] in self?.serverState = $0 }
        server.onPending = { [weak self] in self?.pending = $0 }
        server.onClient = { [weak self] summary in
            self?.client = summary
            self?.clientFlag.value = summary != nil
            if summary == nil { self?.status.actualBitrateKbps = 0 }
        }
        server.onBitrate = { [weak self] bitrate in
            self?.encoder.setBitrate(bitrate)
            self?.status.actualBitrateKbps = bitrate / 1000
        }
        server.onMessage = { [weak self] in self?.handle($0) }
    }

    private func handle(_ message: ClientMessage) {
        switch message {
        case .set(let patch):
            if let merged = try? settings.merging(patch: patch), merged != settings {
                settings = merged
            } else {
                // Запрос не изменил настройки: возвращаем студии действующие значения.
                pushSnapshot(force: true)
            }
        case .focus(let x, let y):
            camera.focus(atImagePoint: CGPoint(x: x, y: y))
        default:
            break
        }
    }

    private func settingsChanged(from old: CameraSettings) {
        guard settings != old else { return }
        if settings.lens != old.lens, settings.zoom != 1, !applyingEffective {
            settings.zoom = 1 // didSet сработает ещё раз, повторное применение безвредно
        }
        if let data = try? JSONEncoder().encode(settings) {
            UserDefaults.standard.set(data, forKey: Self.settingsKey)
        }
        encoder.configure(fps: settings.fps, keyframeInterval: settings.keyframeInterval)
        if settings.bitrateKbps != old.bitrateKbps { encoder.setBitrate(settings.bitrateKbps * 1000) }
        if settings.dimScreen != old.dimScreen { updateDimming() }
        if !applyingEffective { camera.apply(settings) }
        pushSnapshot()
    }

    private func deviceNameChanged(from old: String) {
        guard deviceName != old else { return }
        UserDefaults.standard.set(deviceName, forKey: Self.nameKey)
        pushSnapshot()
    }

    private func pushSnapshot(force: Bool = false) {
        let name = deviceName.trimmingCharacters(in: .whitespaces)
        server.update(snapshot: .init(device: DeviceIdentity.info(name: name.isEmpty ? "iPhone" : name),
                                      capabilities: capabilities, settings: settings, status: status),
                      force: force)
    }

    // MARK: - Экран и состояние устройства

    private func updateDimming() {
        if settings.dimScreen {
            brightnessBeforeDim = UIScreen.main.brightness
            UIScreen.main.brightness = 0
        } else if let previous = brightnessBeforeDim {
            UIScreen.main.brightness = previous
            brightnessBeforeDim = nil
        }
    }

    private func observeDevice() {
        UIDevice.current.isBatteryMonitoringEnabled = true
        let center = NotificationCenter.default
        center.publisher(for: UIDevice.orientationDidChangeNotification)
            .sink { [weak self] _ in self?.camera.setDeviceOrientation(UIDevice.current.orientation) }
            .store(in: &cancellables)
        let names: [Notification.Name] = [
            UIDevice.batteryLevelDidChangeNotification,
            UIDevice.batteryStateDidChangeNotification,
            ProcessInfo.thermalStateDidChangeNotification,
        ]
        for name in names {
            center.publisher(for: name)
                .receive(on: DispatchQueue.main)
                .sink { [weak self] _ in self?.refreshStatus() }
                .store(in: &cancellables)
        }
        pathMonitor.pathUpdateHandler = { [weak self] _ in
            DispatchQueue.main.async { self?.address = NetworkInfo.wifiAddress() }
        }
        pathMonitor.start(queue: DispatchQueue(label: "phonecam.path"))
    }

    private func refreshStatus() {
        let device = UIDevice.current
        status.battery = Double(device.batteryLevel)
        status.charging = device.batteryState == .charging || device.batteryState == .full
        switch ProcessInfo.processInfo.thermalState {
        case .fair: status.thermal = "fair"
        case .serious: status.thermal = "serious"
        case .critical: status.thermal = "critical"
        default: status.thermal = "nominal"
        }
        pushSnapshot()
    }
}

/// Флаг, который читают очереди захвата, а меняет главная.
final class AtomicFlag {
    private let lock = NSLock()
    private var storage = false

    var value: Bool {
        get { lock.lock(); defer { lock.unlock() }; return storage }
        set { lock.lock(); storage = newValue; lock.unlock() }
    }
}
