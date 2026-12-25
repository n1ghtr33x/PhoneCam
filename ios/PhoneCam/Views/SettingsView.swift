import SwiftUI

struct SettingsView: View {
    @EnvironmentObject private var model: AppModel
    @Environment(\.dismiss) private var dismiss
    @State private var confirmForget = false

    private var lens: LensCapability? { model.capabilities[model.settings.lens] }

    private var maxFps: Int {
        lens?.formats.first { $0.resolution == model.settings.resolution }?.maxFps ?? 30
    }

    var body: some View {
        NavigationStack {
            Form {
                captureSection
                imageSection
                connectionSection
                moreSection
            }
            .navigationTitle("Настройки")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) { Button("Готово") { dismiss() } }
            }
        }
    }

    private var captureSection: some View {
        Section {
            Picker("Объектив", selection: $model.settings.lens) {
                ForEach(model.capabilities.lenses) { Text($0.name).tag($0.id) }
            }
            Picker("Разрешение", selection: $model.settings.resolution) {
                ForEach(lens?.formats ?? [], id: \.resolution) { Text($0.resolution.title).tag($0.resolution) }
            }
            Picker("Кадров в секунду", selection: $model.settings.fps) {
                Text("30").tag(30)
                if maxFps >= 60 { Text("60").tag(60) }
            }
            Picker("Ориентация", selection: $model.settings.orientation) {
                ForEach(CaptureOrientation.allCases) { Text($0.title).tag($0) }
            }
            Toggle("Зеркально", isOn: $model.settings.mirror)
            Toggle("Передавать микрофон", isOn: $model.settings.audio)
        } header: {
            Text("Съёмка")
        } footer: {
            Text("На компьютере звук идёт в выбранное устройство вывода, например VB-Cable.")
        }
    }

    private var imageSection: some View {
        Section("Изображение") {
            LabeledSlider(title: "Зум", value: $model.settings.zoom, range: 1...max(lens?.maxZoom ?? 1, 1.1),
                          step: 0.1, text: String(format: "%.1f×", model.settings.zoom))
            LabeledSlider(title: "Экспозиция", value: $model.settings.exposureBias,
                          range: (lens?.minExposureBias ?? -2)...(lens?.maxExposureBias ?? 2), step: 0.1,
                          text: String(format: "%+.1f EV", model.settings.exposureBias))
            if lens?.hasTorch == true {
                LabeledSlider(title: "Фонарик", value: $model.settings.torch, range: 0...1, step: 0.1,
                              text: model.settings.torch > 0 ? "\(Int(model.settings.torch * 100))%" : "Выкл.")
            }
        }
    }

    private var connectionSection: some View {
        Section("Подключение") {
            TextField("Имя телефона", text: $model.deviceName)
            LabeledContent("Адрес", value: model.address ?? "нет Wi-Fi")
            LabeledContent("Порт", value: String(ProtocolInfo.port))
        }
    }

    /// Редкие настройки, свёрнутые до одной строки.
    private var moreSection: some View {
        Section {
            DisclosureGroup("Дополнительно") {
                LabeledSlider(title: "Битрейт", value: bitrate, range: 1...50, step: 1,
                              text: "\(model.settings.bitrateKbps / 1000) Мбит/с")
                Picker("Ключевой кадр", selection: $model.settings.keyframeInterval) {
                    Text("раз в 1 с").tag(1)
                    Text("раз в 2 с").tag(2)
                }
                VStack(alignment: .leading) {
                    Picker("Стабилизация", selection: $model.settings.stabilization) {
                        ForEach(lens?.stabilization ?? [.off]) { Text($0.title).tag($0) }
                    }
                    Text("Увеличивает задержку. На штативе её лучше выключить.")
                        .font(.footnote).foregroundStyle(.secondary)
                }
                Toggle("Зафиксировать экспозицию", isOn: $model.settings.aeLock)
                Toggle("Зафиксировать фокус", isOn: $model.settings.afLock)
                Toggle("Зафиксировать баланс белого", isOn: $model.settings.wbLock)
                Button("Забыть разрешённые компьютеры", role: .destructive) { confirmForget = true }
                    .confirmationDialog("Компьютеры снова попросят разрешение при подключении по Wi-Fi.",
                                        isPresented: $confirmForget, titleVisibility: .visible) {
                        Button("Забыть", role: .destructive) { model.forgetTrustedComputers() }
                    }
            }
        }
    }

    private var bitrate: Binding<Double> {
        Binding(get: { Double(model.settings.bitrateKbps) / 1000 },
                set: { model.settings.bitrateKbps = Int($0) * 1000 })
    }
}

private struct LabeledSlider: View {
    let title: String
    @Binding var value: Double
    let range: ClosedRange<Double>
    let step: Double
    let text: String

    var body: some View {
        VStack(alignment: .leading) {
            HStack {
                Text(title)
                Spacer()
                Text(text).foregroundStyle(.secondary).monospacedDigit()
            }
            Slider(value: $value, in: range, step: step) { Text(title) }
        }
    }
}
