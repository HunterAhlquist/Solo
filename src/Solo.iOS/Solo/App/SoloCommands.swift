#if os(macOS)
import SwiftUI

/// The menu bar. What the sidebar and the bars do with a click, by name and by key: where to
/// go, the way back, a new task on the board that is showing, and Settings.
struct SoloCommands: Commands {
    private var library = InstanceLibrary.shared
    @FocusedValue(\.newTask) private var newTask
    @FocusedValue(\.noteLayout) private var noteLayout
    @Environment(\.openWindow) private var openWindow

    /// The window the menus act on: the main window last in front.
    private var model: AppModel? { library.frontmost }
    private var navigator: Navigator? { model?.session?.navigator }

    var body: some Commands {
        SidebarCommands()

        CommandGroup(replacing: .newItem) {
            Button("New Task") { newTask?() }
                .keyboardShortcut("n")
                .disabled(newTask == nil)
        }

        // The instances kept on this Mac, each with a window ticked: the Settings window's
        // list, a key away. One with a window comes forward; one without opens in a new window
        // or the one in front, as the desktop app asks (`InstanceLibrary.open`). The first nine
        // are on Control and their number.
        CommandGroup(after: .newItem) {
            Divider()
            Menu("Open Instance") {
                ForEach(Array(library.instances.enumerated()), id: \.element.id) { index, instance in
                    Toggle(isOn: Binding(get: { library.isOpen(instance.url) },
                                         set: { _ in Task { await library.open(instance.url, from: model) } })) {
                        let unread = library.isOpen(instance.url) ? 0 : model?.unreadElsewhere[instance.url] ?? 0
                        Text(unread > 0 ? "\(library.label(for: instance)) — \(unread) unread" : library.label(for: instance))
                    }
                    .keyboardShortcut(index < 9
                        ? KeyboardShortcut(KeyEquivalent(Character("\(index + 1)")), modifiers: .control) : nil)
                }
                if library.instances.isEmpty {
                    Text("No Instances")
                }
                Divider()
                Button("Add Instance…") {
                    if let model {
                        model.bringForward()
                        model.addingInstance = true
                    } else {
                        openWindow(id: MainWindow.scene, value: "")
                    }
                }
                .disabled(library.instances.isEmpty)
            }
        }

        CommandGroup(after: .sidebar) {
            Button("Reload") { Task { await ReloadCenter.shared.reload() } }
                .keyboardShortcut("r")
                .disabled(navigator == nil)
            Divider()
            // The note showing, a step of its menu's sizes at a time, on the keys a Mac has
            // for it everywhere else.
            Button("Make Text Bigger") { step(1) }
                .keyboardShortcut("+")
                .disabled(noteLayout?.wrappedValue.stepped(1) == nil)
            Button("Make Text Smaller") { step(-1) }
                .keyboardShortcut("-")
                .disabled(noteLayout?.wrappedValue.stepped(-1) == nil)
            Button("Actual Size") { noteLayout?.wrappedValue.scale = 100 }
                .keyboardShortcut("0")
                .disabled(noteLayout == nil || noteLayout?.wrappedValue.scale == 100)
        }

        CommandGroup(replacing: .appInfo) {
            Button("About \(AboutWindow.appName)") { openWindow(id: AboutWindow.scene) }
        }

        // Where a Mac keeps such things, and under the key it keeps them on.
        CommandGroup(replacing: .appSettings) {
            Button("Settings…") { openWindow(id: SettingsWindow.scene) }
                .keyboardShortcut(",")
        }

        CommandMenu("Go") {
            Group {
                Button("Back") { navigator?.back() }
                    .keyboardShortcut("[")
                    .disabled(navigator?.current == nil)
                Divider()
                // Places that need the instance: with it out of reach there is nowhere to go
                // but what is on this Mac, which the window is already showing.
                Group {
                    Button("Your Tasks") { navigator?.popToRoot(.work) }
                        .keyboardShortcut("1")
                    Button("All Projects") { navigator?.popToRoot(.projects) }
                        .keyboardShortcut("2")
                    Button("Inbox") { navigator?.popToRoot(.inbox) }
                        .keyboardShortcut("3")
                }
                .disabled(model?.session?.offlineMode == true)
            }
            .disabled(navigator == nil)
        }
    }
}

extension SoloCommands {
    private func step(_ by: Int) {
        guard let noteLayout, let next = noteLayout.wrappedValue.stepped(by) else { return }
        noteLayout.wrappedValue = next
    }
}

extension FocusedValues {
    /// How the note in the window is set, where there is one, for the View menu to change.
    @Entry var noteLayout: Binding<NoteLayout>?

    /// Starts a new task on the board in the window, where there is one and it may be written to.
    @Entry var newTask: (() -> Void)?
}
#endif
