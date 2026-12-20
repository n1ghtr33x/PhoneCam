import Foundation
import Network

struct ClientSummary: Equatable {
    var name: String
    var isUSB: Bool
}

struct PendingClient: Equatable, Identifiable {
    var id: String
    var name: String
}

enum ServerState: Equatable {
    case stopped
    case listening
    case failed(String)
}

/// TCP-сервер телефона: handshake, раздача кадров одному клиенту и контроль очереди отправки.
final class StreamServer {
    struct Snapshot {
        var device: DeviceInfo
        var capabilities: Capabilities
        var settings: CameraSettings
        var status: DeviceStatus
    }

    // Вызываются на главной очереди.
    var onServerState: ((ServerState) -> Void)?
    var onClient: ((ClientSummary?) -> Void)?
    var onPending: ((PendingClient?) -> Void)?
    var onMessage: ((ClientMessage) -> Void)?
    /// Битрейт, который сейчас держит сеть, бит/с.
    var onBitrate: ((Int) -> Void)?

    /// Вызывается на очереди сервера, когда нужен ключевой кадр вместе с конфигурацией.
    var onNeedConfig: (() -> Void)?
    /// Вызывается на очереди сервера, когда достаточно ключевого кадра.
    var onNeedKeyframe: (() -> Void)?

    private let queue = DispatchQueue(label: "phonecam.server", qos: .userInteractive)
    private let port: UInt16
    private var listener: NWListener?
    private var shouldRun = false
    private var connections: [ClientConnection] = []
    private var active: ClientConnection?
    private var timer: DispatchSourceTimer?
    private var snapshot: Snapshot
    private var trusted: Set<String>
    private var serviceName: String
    /// false, если пользователь запретил локальную сеть: тогда остаётся только USB.
    private var advertises = true

    private var waitingForKeyframe = true
    private var audioFormat: AudioFormatInfo?
    private var lastVideoSent: UInt64 = 0
    private var targetBitrate: Int
    private var currentBitrate: Int

    private static let trustedKey = "trustedClients"

    init(snapshot: Snapshot, port: UInt16 = ProtocolInfo.port) {
        self.snapshot = snapshot
        self.port = port
        serviceName = snapshot.device.name
        targetBitrate = snapshot.settings.bitrateKbps * 1000
        currentBitrate = targetBitrate
        trusted = Set(UserDefaults.standard.stringArray(forKey: Self.trustedKey) ?? [])
    }

    // MARK: - Запуск

    func start() {
        queue.async { [self] in
            shouldRun = true
            advertises = true
            if listener == nil { startListener() }
        }
    }

    func stop(reason: String) {
        queue.async { [self] in
            shouldRun = false
            timer?.cancel()
            timer = nil
            listener?.stateUpdateHandler = nil
            listener?.cancel()
            listener = nil
            for client in connections { client.close(after: ServerMessage.bye(reason: reason)) }
            report(.stopped)
        }
    }

    private func startListener() {
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true
        tcp.enableKeepalive = true
        tcp.keepaliveIdle = 5
        let parameters = NWParameters(tls: nil, tcp: tcp)
        parameters.allowLocalEndpointReuse = true
        parameters.serviceClass = .interactiveVideo

        guard let nwPort = NWEndpoint.Port(rawValue: port),
              let listener = try? NWListener(using: parameters, on: nwPort) else {
            retryListener(after: "Не удалось открыть порт \(port)")
            return
        }
        if advertises { listener.service = makeService() }
        listener.stateUpdateHandler = { [weak self, weak listener] state in
            guard let self, let listener, listener === self.listener else { return }
            switch state {
            case .ready:
                self.report(self.advertises ? .listening
                    : .failed("Нет доступа к локальной сети. Работает только USB"))
            case .waiting(.dns), .failed(.dns):
                // Запрет локальной сети ломает Bonjour, но не должен мешать USB.
                listener.cancel()
                self.listener = nil
                if self.advertises {
                    self.advertises = false
                    self.startListener()
                } else {
                    self.retryListener(after: "Сервер не запустился")
                }
            case .failed(let error):
                listener.cancel()
                self.listener = nil
                self.retryListener(after: error.localizedDescription)
            default:
                break
            }
        }
        listener.newConnectionHandler = { [weak self] in self?.accept($0) }
        self.listener = listener
        listener.start(queue: queue)
        startTimer()
    }

    private func makeService() -> NWListener.Service {
        let txt = NWTXTRecord([
            "v": String(ProtocolInfo.version),
            "id": snapshot.device.id,
            "model": snapshot.device.model,
        ])
        return NWListener.Service(name: serviceName, type: ProtocolInfo.serviceType, domain: nil, txtRecord: txt)
    }

    private func retryListener(after message: String) {
        report(.failed(message))
        queue.asyncAfter(deadline: .now() + 2) { [weak self] in
            guard let self, self.shouldRun, self.listener == nil else { return }
            self.startListener()
        }
    }

    private func startTimer() {
        timer?.cancel()
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + 1, repeating: 1)
        timer.setEventHandler { [weak self] in self?.checkTimeouts() }
        timer.resume()
        self.timer = timer
    }

    private func checkTimeouts() {
        let now = Date()
        for client in connections where !client.isPending && now.timeIntervalSince(client.lastReceived) > 5 {
            client.close()
        }
    }

    // MARK: - Подключения

    private func accept(_ connection: NWConnection) {
        let client = ClientConnection(connection, queue: queue)
        connections.append(client)
        client.onPacket = { [weak self, weak client] packet in
            guard let self, let client else { return }
            self.handle(packet, from: client)
        }
        client.onClosed = { [weak self, weak client] in
            guard let self, let client else { return }
            self.connections.removeAll { $0 === client }
            if client.isPending { self.reportPending() }
            if self.active === client {
                self.active = nil
                self.reportClient()
            }
        }
        client.start()
    }

    private func handle(_ packet: Packet, from client: ClientConnection) {
        switch PacketType(rawValue: packet.type) {
        case .heartbeat where packet.flags & Packet.flagPong == 0:
            client.send(Packet(type: .heartbeat, flags: Packet.flagPong,
                               timestamp: HostClock.microseconds, payload: packet.payload))
            if client === active, packet.payload.count >= 16 {
                updateCongestion(lastReceivedVideo: packet.payload.readBigEndian(UInt64.self, at: 8))
            }
        case .control:
            guard let message = ClientMessage.parse(packet.payload) else {
                if !client.isAccepted {
                    client.close(after: ServerMessage.reject(reason: "bad_request", message: "Неверное сообщение"))
                }
                return
            }
            handle(message, from: client)
        default:
            break
        }
    }

    private func handle(_ message: ClientMessage, from client: ClientConnection) {
        switch message {
        case .hello(let version, let minProtocol, let clientId, let name):
            guard !client.isAccepted, !client.isPending else { return }
            guard minProtocol <= ProtocolInfo.version, version >= ProtocolInfo.minVersion else {
                client.close(after: ServerMessage.reject(
                    reason: "version", message: "Обновите PhoneCam на телефоне и на компьютере"))
                return
            }
            client.clientId = clientId
            client.name = name
            if let active, active !== client, active.clientId != clientId {
                client.close(after: ServerMessage.reject(reason: "busy", message: "Телефон занят: \(active.name)"))
            } else if client.isLoopback || trusted.contains(clientId) {
                activate(client)
            } else {
                client.isPending = true
                client.sendControl(ServerMessage.pending())
                reportPending()
            }
        case .bye:
            client.close()
        case .keyframe:
            if client === active { onNeedConfig?() }
        default:
            guard client === active else { return }
            DispatchQueue.main.async { self.onMessage?(message) }
        }
    }

    func resolvePending(id: String, allow: Bool) {
        queue.async { [self] in
            guard let client = connections.first(where: { $0.isPending && $0.clientId == id }) else { return }
            client.isPending = false
            if allow {
                trusted.insert(id)
                UserDefaults.standard.set(Array(trusted), forKey: Self.trustedKey)
                activate(client)
            } else {
                client.close(after: ServerMessage.reject(reason: "denied", message: "Доступ отклонён на телефоне"))
            }
            reportPending()
        }
    }

    func forgetTrusted() {
        queue.async { [self] in
            trusted.removeAll()
            UserDefaults.standard.removeObject(forKey: Self.trustedKey)
        }
    }

    private func activate(_ client: ClientConnection) {
        if let old = active, old !== client {
            active = nil
            old.close(after: ServerMessage.bye(reason: "replaced"))
        }
        client.isAccepted = true
        client.isPending = false
        active = client
        waitingForKeyframe = true
        audioFormat = nil
        lastVideoSent = 0
        setCurrentBitrate(targetBitrate)
        client.sendControl(ServerMessage.welcome(
            version: ProtocolInfo.version, device: snapshot.device, capabilities: snapshot.capabilities,
            settings: snapshot.settings, status: snapshot.status))
        onNeedConfig?()
        reportClient()
    }

    // MARK: - Данные

    func update(snapshot new: Snapshot, force: Bool = false) {
        queue.async { [self] in
            let stateChanged = force || new.settings != snapshot.settings || new.status != snapshot.status
            let target = new.settings.bitrateKbps * 1000
            snapshot = new
            if target != targetBitrate {
                targetBitrate = target
                setCurrentBitrate(target)
            }
            if stateChanged {
                active?.sendControl(ServerMessage.state(settings: new.settings, status: new.status))
            }
            if new.device.name != serviceName {
                serviceName = new.device.name
                if advertises { listener?.service = makeService() }
            }
        }
    }

    func send(config: EncodedConfig) {
        queue.async { [self] in
            active?.send(Packet(type: .videoConfig, timestamp: HostClock.microseconds, payload: config.payload()))
        }
    }

    func send(frame: EncodedFrame) {
        queue.async { [self] in
            guard let active else { return }
            if waitingForKeyframe {
                guard frame.isKeyframe else { return }
                waitingForKeyframe = false
            }
            // Очередь длиннее ~200 мс: старые кадры уже бесполезны, ждём новый ключевой.
            let limit = max(currentBitrate / 8 / 5, 200_000)
            if active.pendingBytes > limit {
                dropUntilKeyframe()
                return
            }
            lastVideoSent = frame.timestamp
            active.send(Packet(type: .videoFrame, flags: frame.isKeyframe ? Packet.flagKeyframe : 0,
                               timestamp: frame.timestamp, payload: frame.data))
        }
    }

    func send(audio format: AudioFormatInfo, timestamp: UInt64, data: Data) {
        queue.async { [self] in
            guard let active else { return }
            if audioFormat != format {
                audioFormat = format
                active.send(Packet(type: .audioConfig, timestamp: timestamp, payload: format.payload()))
            }
            active.send(Packet(type: .audioFrame, timestamp: timestamp, payload: data))
        }
    }

    // MARK: - Адаптация к сети

    private func updateCongestion(lastReceivedVideo: UInt64) {
        guard lastReceivedVideo > 0, lastVideoSent > 0 else { return }
        let backlog = lastVideoSent > lastReceivedVideo ? lastVideoSent - lastReceivedVideo : 0
        if backlog > 300_000 {
            setCurrentBitrate(max(currentBitrate * 7 / 10, min(1_000_000, targetBitrate)))
        } else if backlog < 150_000, currentBitrate < targetBitrate {
            setCurrentBitrate(min(currentBitrate + targetBitrate / 20, targetBitrate))
        }
    }

    private func dropUntilKeyframe() {
        waitingForKeyframe = true
        setCurrentBitrate(max(currentBitrate * 7 / 10, min(1_000_000, targetBitrate)))
        // Даём очереди опустеть, иначе новый ключевой кадр сразу попадёт под тот же лимит.
        queue.asyncAfter(deadline: .now() + 0.1) { [weak self] in self?.onNeedKeyframe?() }
    }

    private func setCurrentBitrate(_ value: Int) {
        guard value != currentBitrate else { return }
        currentBitrate = value
        DispatchQueue.main.async { self.onBitrate?(value) }
    }

    // MARK: - Отчёты

    private func report(_ state: ServerState) {
        DispatchQueue.main.async { self.onServerState?(state) }
    }

    private func reportClient() {
        let summary = active.map { ClientSummary(name: $0.name, isUSB: $0.isLoopback) }
        DispatchQueue.main.async { self.onClient?(summary) }
    }

    private func reportPending() {
        let pending = connections.first { $0.isPending }.map { PendingClient(id: $0.clientId, name: $0.name) }
        DispatchQueue.main.async { self.onPending?(pending) }
    }
}
