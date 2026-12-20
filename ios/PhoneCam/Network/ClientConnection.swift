import Foundation
import Network

/// Одно TCP-соединение со студией. Все методы вызываются на очереди сервера.
final class ClientConnection {
    let connection: NWConnection
    let isLoopback: Bool
    var clientId = ""
    var name = ""
    /// Клиент прошёл handshake и получает поток.
    var isAccepted = false
    /// hello уже обработан, ждём решения пользователя.
    var isPending = false

    var onPacket: ((Packet) -> Void)?
    var onClosed: (() -> Void)?

    private(set) var lastReceived = Date()
    private(set) var pendingBytes = 0
    private var parser = PacketParser()
    private var closed = false
    private let queue: DispatchQueue

    init(_ connection: NWConnection, queue: DispatchQueue) {
        self.connection = connection
        self.queue = queue
        isLoopback = Self.isLoopback(connection.endpoint)
    }

    func start() {
        connection.stateUpdateHandler = { [weak self] state in
            switch state {
            case .failed, .cancelled: self?.close()
            default: break
            }
        }
        connection.start(queue: queue)
        receive()
    }

    func send(_ packet: Packet) {
        guard !closed else { return }
        let data = packet.encoded()
        pendingBytes += data.count
        connection.send(content: data, completion: .contentProcessed { [weak self] error in
            guard let self else { return }
            self.pendingBytes -= data.count
            if error != nil { self.close() }
        })
    }

    func sendControl(_ json: Data) {
        send(Packet(type: .control, timestamp: HostClock.microseconds, payload: json))
    }

    /// Отправляет последнее сообщение и закрывает соединение после его ухода.
    func close(after json: Data) {
        guard !closed else { return }
        let data = Packet(type: .control, timestamp: HostClock.microseconds, payload: json).encoded()
        connection.send(content: data, contentContext: .finalMessage, isComplete: true,
                        completion: .contentProcessed { [weak self] _ in self?.close() })
        queue.asyncAfter(deadline: .now() + 1) { [weak self] in self?.close() }
    }

    func close() {
        guard !closed else { return }
        closed = true
        connection.cancel()
        onClosed?()
        onClosed = nil
        onPacket = nil
    }

    private func receive() {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 65_536) { [weak self] data, _, complete, error in
            guard let self, !self.closed else { return }
            if let data, !data.isEmpty {
                self.lastReceived = Date()
                self.parser.append(data)
                do {
                    while !self.closed, let packet = try self.parser.next() { self.onPacket?(packet) }
                } catch {
                    self.close()
                    return
                }
            }
            if complete || error != nil {
                self.close()
            } else {
                self.receive()
            }
        }
    }

    /// usbmuxd подключается к приложению через loopback.
    private static func isLoopback(_ endpoint: NWEndpoint) -> Bool {
        guard case .hostPort(let host, _) = endpoint else { return false }
        switch host {
        case .ipv4(let address): return address.isLoopback
        case .ipv6(let address): return address.isLoopback || (address.asIPv4?.isLoopback ?? false)
        default: return false
        }
    }
}
