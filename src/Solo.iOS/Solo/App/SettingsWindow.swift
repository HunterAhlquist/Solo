#if os(macOS)
import SwiftUI

/// What the Settings scene shows: the signed-in app's settings (`SettingsShell`), with the
/// environment a page of the app expects — a window starts with none of the main one's. With
/// nobody signed in it is the list of instances alone. With an instance in each of several
/// windows, it is the settings of the one last in front.
struct SettingsWindow: View {
    static let scene = "settings"

    private var library = InstanceLibrary.shared

    var body: some View {
        if let model = library.frontmost {
            settings(model)
                // Another window's instance is another instance's settings from the top.
                .id(ObjectIdentifier(model))
        } else {
            Color.clear.frame(minWidth: 760, minHeight: 500)
        }
    }

    private func settings(_ model: AppModel) -> some View {
        Group {
            if let session = model.session {
                ThemedRoot {
                    SettingsShell()
                        .environment(session)
                        .environment(session.toasts)
                        .environment(session.settingsNavigator)
                        .overlay { ToastOverlay().environment(session.toasts) }
                }
                // Another session is another instance's settings from the top.
                .id(ObjectIdentifier(session))
            } else {
                // Nobody signed in, or the moment between one instance and the next: the one
                // section that needs no session, which is also the way to one.
                ThemedRoot {
                    InstancesOnlySettings()
                }
            }
        }
        .environment(model)
        .environment(model.themes)
        // Beside the main window, not it: the theme's picture is the main window's alone.
        .withoutBackdropPicture()
        .preferredColorScheme(model.themes.preference.colorScheme)
        .frame(minWidth: 760, minHeight: 500)
        // Its pages draw the bar's backing and its line themselves, as the main window's do.
        .windowBarBacked()
        .withoutBarLine()
    }
}
#endif
