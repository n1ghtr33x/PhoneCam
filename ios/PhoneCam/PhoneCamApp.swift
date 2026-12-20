import SwiftUI

@main
struct PhoneCamApp: App {
    @StateObject private var model = AppModel()
    @Environment(\.scenePhase) private var scenePhase

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(model)
                .preferredColorScheme(.dark)
                .onAppear { model.scenePhaseChanged(.active) }
        }
        .onChange(of: scenePhase) { model.scenePhaseChanged($0) }
    }
}
