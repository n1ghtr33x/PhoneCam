import SwiftUI

struct ContentView: View {
    @EnvironmentObject private var model: AppModel
    @State private var showSettings = false

    var body: some View {
        ZStack {
            PreviewView(
                session: model.camera.session,
                zoom: model.settings.zoom,
                maxZoom: model.capabilities[model.settings.lens]?.maxZoom ?? 1,
                onFocus: { model.camera.focus(atDevicePoint: $0) },
                onZoom: { model.settings.zoom = $0 }
            )
            .ignoresSafeArea()

            VStack(spacing: 12) {
                StatusPanel()
                cameraNotice
                Spacer()
                controls
            }
            .padding()

            if model.settings.dimScreen { DimOverlay() }
        }
        .sheet(isPresented: $showSettings) { SettingsView() }
        .alert("Подключить компьютер?", isPresented: pendingBinding, presenting: model.pending) { client in
            Button("Разрешить") { model.resolvePending(client, allow: true) }
            Button("Отклонить", role: .cancel) { model.resolvePending(client, allow: false) }
        } message: { client in
            Text("«\(client.name)» хочет получать видео с этого телефона. Телефон запомнит выбор.")
        }
    }

    private var pendingBinding: Binding<Bool> {
        Binding(get: { model.pending != nil }, set: { if !$0 { model.pending = nil } })
    }

    @ViewBuilder private var cameraNotice: some View {
        switch model.status.camera {
        case .denied:
            VStack(spacing: 8) {
                Text("Нет доступа к камере").font(.headline)
                Button("Открыть Настройки") {
                    if let url = URL(string: UIApplication.openSettingsURLString) { UIApplication.shared.open(url) }
                }
                .buttonStyle(.borderedProminent)
            }
            .padding()
            .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 14))
        case .interrupted:
            Label("Камеру занял другой процесс. Видео вернётся само.", systemImage: "pause.circle")
                .font(.footnote)
                .padding(10)
                .background(.ultraThinMaterial, in: Capsule())
        default:
            EmptyView()
        }
    }

    private var controls: some View {
        HStack(spacing: 16) {
            lensPicker
            Spacer()
            if model.capabilities[model.settings.lens]?.hasTorch == true {
                CircleButton(icon: model.settings.torch > 0 ? "bolt.fill" : "bolt.slash", label: "Фонарик") {
                    model.settings.torch = model.settings.torch > 0 ? 0 : 1
                }
            }
            CircleButton(icon: "moon.fill", label: "Погасить экран") { model.settings.dimScreen = true }
            CircleButton(icon: "slider.horizontal.3", label: "Настройки") { showSettings = true }
        }
    }

    private var lensPicker: some View {
        Menu {
            Picker("Объектив", selection: $model.settings.lens) {
                ForEach(model.capabilities.lenses) { Text($0.name).tag($0.id) }
            }
        } label: {
            Label("\(model.settings.lens.title) · \(model.settings.zoom, specifier: "%.1f")×", systemImage: "camera.aperture")
                .font(.subheadline.weight(.medium))
                .padding(.horizontal, 14)
                .frame(height: 48)
                .background(.ultraThinMaterial, in: Capsule())
        }
        .tint(.white)
    }
}

private struct StatusPanel: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        HStack(spacing: 10) {
            Circle().fill(color).frame(width: 10, height: 10)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.subheadline.weight(.semibold))
                Text(detail).font(.caption.monospacedDigit()).foregroundStyle(.secondary)
            }
            Spacer()
            Text("\(model.settings.resolution.title) · \(model.settings.fps) к/с")
                .font(.caption.monospacedDigit())
        }
        .padding(12)
        .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 14))
    }

    private var color: Color {
        if case .failed = model.serverState { return .red }
        return model.client != nil ? .green : .orange
    }

    private var title: String {
        if let client = model.client {
            return "\(client.isUSB ? "USB" : "Wi-Fi"): \(client.name)"
        }
        if case .failed(let message) = model.serverState { return message }
        return "Ожидание компьютера"
    }

    private var detail: String {
        if let address = model.address { return "\(address):\(ProtocolInfo.port)" }
        return "Нет Wi-Fi, доступно подключение по USB"
    }
}

private struct CircleButton: View {
    let icon: String
    let label: String
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            Image(systemName: icon)
                .font(.system(size: 18, weight: .medium))
                .frame(width: 48, height: 48)
                .background(.ultraThinMaterial, in: Circle())
        }
        .tint(.white)
        .accessibilityLabel(label)
    }
}

/// Чёрный экран с минимальной яркостью. Выключить экран совсем нельзя: iOS остановит камеру.
private struct DimOverlay: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        Color.black
            .ignoresSafeArea()
            .overlay {
                Text("Коснитесь, чтобы включить экран")
                    .font(.footnote)
                    .foregroundStyle(Color(white: 0.25))
            }
            .contentShape(Rectangle())
            .onTapGesture { model.settings.dimScreen = false }
            .statusBarHidden()
            .persistentSystemOverlays(.hidden)
    }
}
