import SwiftUI

@main
struct SoloApp: App {
    #if os(macOS)
    @NSApplicationDelegateAdaptor private var delegate: SoloAppDelegate
    private let library = InstanceLibrary.shared
    #else
    @State private var model = AppModel()
    #endif

    init() {
        SoloImages.configure()
        Perf.start()
        // Both before launch finishes: a tap that launched the app is handed over as it
        // does, and the system takes a background refresh's handler no later.
        DeviceNotifications.shared.install()
        #if os(iOS)
        BackgroundSync.install()
        #else
        PressurePresence.watchTrackpad()
        FieldSpelling.watch()
        LookUpPanel.leaveKeyboard()
        #endif
    }

    var body: some Scene {
        #if os(macOS)
        // A window for each instance showing, as the desktop app has: any number of instances
        // at once, and one window each at most. A window is opened on its instance's address,
        // and asking for an address that has a window brings that window forward. A window
        // opened on nothing — the first, at launch — shows the instance last shown.
        WindowGroup(id: MainWindow.scene, for: String.self) { $address in
            // No narrower than a board's three columns can be read in beside the task panel.
            MainWindow(address: $address).frame(minWidth: 960, minHeight: 600).windowBarBacked().withoutBarLine()
        } defaultValue: {
            InstanceLibrary.shared.launchAddress
        }
        .defaultSize(width: 1360, height: 880)
        .commands { SoloCommands() }

        // The account, the instance's admin pages and what extensions add beside them: on a
        // Mac these are Settings, in the app's menu and on Command-comma (`SoloCommands`). A
        // window of the app's own and not the system's Settings scene: that one keeps its
        // bar for a row of tabs, and puts a page's Back button in the middle of a second row.
        Window("Settings", id: SettingsWindow.scene) {
            SettingsWindow()
        }
        .defaultSize(width: 900, height: 640)
        .windowResizability(.contentMinSize)
        .restorationBehavior(.disabled)

        // A sketch or a picture opened from a note: see `CoverWindow`.
        WindowGroup(id: CoverWindow.scene, for: UUID.self) { $id in
            CoverWindow(id: id)
                .frame(minWidth: 560, minHeight: 420)
        }
        .defaultSize(width: 1040, height: 800)
        // What such a window shows is the page's to say, and the page is not there at the next launch.
        .restorationBehavior(.disabled)
        .commandsRemoved()

        // About Solo, in place of AppKit's panel and shaped like it: see `AboutWindow`.
        Window("About \(AboutWindow.appName)", id: AboutWindow.scene) {
            AboutWindow()
                .preferredColorScheme(library.frontmost?.themes.preference.colorScheme)
                // The panel is only ever closed.
                .windowMinimizeBehavior(.disabled)
                .windowFullScreenBehavior(.disabled)
        }
        .windowStyle(.hiddenTitleBar)
        .windowResizability(.contentSize)
        // The panel moves by its background.
        .windowBackgroundDragBehavior(.enabled)
        .restorationBehavior(.disabled)
        .commandsRemoved()
        #else
        WindowGroup {
            RootView()
                .environment(model)
                .environment(model.themes)
                .preferredColorScheme(model.themes.preference.colorScheme)
                .task { await model.launch() }
        }
        .backgroundTask(.urlSession(matching: { $0.hasPrefix(ArtCourier.prefix) })) { identifier in
            await OfflineErrands.run(identifier, showing: model.session?.docsOffline)
        }
        #endif
    }
}

#if os(macOS)
/// A main window: one instance, with a model of its own.
struct MainWindow: View {
    static let scene = "main"

    /// The instance the window shows, by address — the window's value, which is how asking
    /// for an instance finds the window that has it. Empty while it shows none.
    @Binding var address: String
    @State private var model: AppModel
    @Environment(\.openWindow) private var openWindow
    @Environment(\.appearsActive) private var appearsActive

    private var subtitle: String {
        let library = InstanceLibrary.shared
        guard library.instances.count > 1, let current = model.current else { return "" }
        return library.label(for: current)
    }

    init(address: Binding<String>) {
        _address = address
        _model = State(initialValue: AppModel(address: address.wrappedValue))
    }

    var body: some View {
        RootView()
            .environment(model)
            .environment(model.themes)
            .preferredColorScheme(model.themes.preference.colorScheme)
            .background(WindowReader { model.window = $0 })
            // Which instance the window is, once there is more than one it could be: the
            // desktop app says so after the page's name, for the windows to be told apart.
            .navigationSubtitle(subtitle)
            .task {
                InstanceLibrary.shared.openWindow = { [openWindow] in openWindow(id: Self.scene, value: $0) }
                model.onInstance = { address = $0.absoluteString }
                guard ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] == nil else { return }
                await model.launch()
            }
            .onChange(of: appearsActive, initial: true) { _, active in
                if active { InstanceLibrary.shared.cameForward(model) }
            }
            .onDisappear {
                let model = model
                Task { await model.close() }
            }
    }
}

/// The desktop app's rule: Solo's windows are the app, and closing the last of them quits
/// it — there is no living on in the Dock with nothing open.
final class SoloAppDelegate: NSObject, NSApplicationDelegate {
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }
}
#endif
