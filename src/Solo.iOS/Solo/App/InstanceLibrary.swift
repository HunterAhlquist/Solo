import SwiftUI

/// The instances kept on this device, and on a Mac which window shows which of them.
///
/// Each window has a model of its own (`AppModel`): the instance it shows, its session, its
/// theme. What is the device's and not a window's is here, once — the list, the addresses
/// removed and offered again, and where a notification tapped for an instance is to go.
///
/// A Mac shows an instance in a window of its own, as the desktop app does: any number of
/// instances at once, and one window each at most. Asked for an instance that already has a
/// window, the app brings that window forward; asked for one that hasn't, it offers a new
/// window or the one in front, which then stops showing what it was showing.
@MainActor @Observable
final class InstanceLibrary {
    static let shared = InstanceLibrary()

    nonisolated private static let instancesKey = "solo.instances"
    private static let recentsKey = "solo.instance.recents"
    /// The instance last shown, by address: the one the app opens on next time.
    static let lastKey = "solo.instance.url"

    /// Every instance kept on this device, in the order they were added.
    private(set) var instances: [SavedInstance]
    /// Addresses connected to before and since removed, offered again when adding one.
    private(set) var recentInstances: [String]

    /// The windows' models, while their windows are open.
    @ObservationIgnored private var models: [WeakModel] = []
    /// The window whose instance the Settings window and the menu bar are about: the main
    /// window that was last in front.
    private(set) weak var frontmost: AppModel?
    /// Opens a main window on an instance, by address. Set by the first main window to
    /// appear: a window is opened through a view's environment, and the library has none.
    @ObservationIgnored var openWindow: ((String) -> Void)?

    private struct WeakModel { weak var model: AppModel? }

    private init() {
        recentInstances = UserDefaults.standard.stringArray(forKey: Self.recentsKey) ?? []
        let stored = UserDefaults.standard.data(forKey: Self.instancesKey)
            .flatMap { try? JSONDecoder().decode([SavedInstance].self, from: $0) }
        let showing = UserDefaults.standard.string(forKey: Self.lastKey).flatMap(URL.init)
        if let stored {
            instances = stored
        } else if let showing {
            // From before there was a list: the one instance the app knew is its first entry.
            instances = [SavedInstance(url: showing, name: showing.host() ?? showing.absoluteString,
                                       signedInAs: Keychain.read(account: showing.absoluteString) == nil ? nil : "")]
        } else {
            instances = []
        }
        DeviceNotifications.shared.deliver = { [weak self] tap in self?.deliver(tap) ?? false }
    }

    /// The instances kept on this device, for what runs without the app's own model: a
    /// background refresh reads each of them (`BackgroundSync`).
    nonisolated static func storedInstances() -> [SavedInstance] {
        UserDefaults.standard.data(forKey: instancesKey)
            .flatMap { try? JSONDecoder().decode([SavedInstance].self, from: $0) } ?? []
    }

    /// The address a window opened with nothing asked of it shows: the instance last shown,
    /// or the first kept, or none — and then the window asks for one.
    var launchAddress: String {
        if let last = UserDefaults.standard.string(forKey: Self.lastKey), !last.isEmpty,
           !models.contains(where: { $0.model?.showing?.absoluteString == last }) {
            return last
        }
        return instances.first { instance in !models.contains { $0.model?.showing == instance.url } }?
            .url.absoluteString ?? ""
    }

    /// What to call an instance where only its name is shown. Two can go by one name —
    /// production and staging, say — and then the address is what tells them apart.
    func label(for instance: SavedInstance) -> String {
        instances.contains { $0.url != instance.url && $0.name == instance.name }
            ? "\(instance.name) (\(instance.address))" : instance.name
    }

    // MARK: Windows

    func register(_ model: AppModel) {
        models.removeAll { $0.model == nil || $0.model === model }
        models.append(WeakModel(model: model))
        if frontmost == nil { frontmost = model }
    }

    func unregister(_ model: AppModel) {
        models.removeAll { $0.model == nil || $0.model === model }
        if frontmost === model { frontmost = models.last?.model }
    }

    func cameForward(_ model: AppModel) {
        frontmost = model
    }

    /// The window showing an instance, if one is.
    func model(showing url: URL) -> AppModel? {
        models.first { $0.model?.showing == url }?.model
    }

    /// How many main windows are open.
    var windowCount: Int { models.filter { $0.model != nil }.count }

    /// Whether an instance has a window.
    func isOpen(_ url: URL) -> Bool { model(showing: url) != nil }

    /// Shows an instance, from a menu or a list of them. One with a window already has that
    /// window brought forward. Otherwise, on a Mac, the window in front shows it if it shows
    /// nothing yet, and if it does, the person chooses between a new window and that one —
    /// the desktop app's question. An iPhone or iPad has the one window, which shows it.
    func open(_ url: URL, from model: AppModel?) async {
        if let shown = self.model(showing: url) {
            shown.bringForward()
            return
        }
        guard let model else {
            openWindow?(url.absoluteString)
            return
        }
        #if os(macOS)
        guard model.instanceURL != nil, let name = instances.first(where: { $0.url == url }).map(label(for:)),
              let current = model.current.map(label(for:)) ?? model.instanceURL?.host() else {
            await model.switchTo(url)
            return
        }
        let alert = NSAlert()
        alert.messageText = "Open \(name)"
        alert.informativeText = "Open it in a new window, or in the current window in place of \(current)?"
        alert.addButton(withTitle: "New Window")
        alert.addButton(withTitle: "Current Window")
        alert.addButton(withTitle: "Cancel")
        let answer: NSApplication.ModalResponse
        if let window = model.window {
            answer = await alert.beginSheetModal(for: window)
        } else {
            answer = alert.runModal()
        }
        switch answer {
        case .alertFirstButtonReturn:
            // The question was awaited: the instance may have been opened meanwhile.
            if let shown = self.model(showing: url) { shown.bringForward() } else { openWindow?(url.absoluteString) }
        case .alertSecondButtonReturn:
            await model.switchTo(url)
        default:
            break
        }
        #else
        await model.switchTo(url)
        #endif
    }

    /// A notification on the device was tapped: the window showing its instance follows it,
    /// and with none showing it, it is kept until one does — a window opened for it on a
    /// Mac, the one window turning to it on an iPhone or iPad.
    private func deliver(_ tap: DeviceNotifications.Tap) -> Bool {
        let address = DeviceNotifications.address(of: tap.instance)
        guard let instance = instances.first(where: { DeviceNotifications.address(of: $0.url) == address })?.url else {
            return true
        }
        var tap = tap
        tap.instance = instance
        if let shown = model(showing: instance) {
            shown.bringForward()
            return shown.take(tap)
        }
        #if os(macOS)
        DeviceNotifications.shared.hold(tap)
        openWindow?(instance.absoluteString)
        return true
        #else
        guard let model = models.last?.model ?? frontmost else {
            DeviceNotifications.shared.hold(tap)
            return true
        }
        return model.take(tap)
        #endif
    }

    // MARK: The list

    /// Keeps an instance that answered, under the name it gave.
    func keep(_ url: URL, name: String) {
        if let index = instances.firstIndex(where: { $0.url == url }) {
            guard instances[index].name != name else { return }
            instances[index].name = name
        } else {
            instances.append(SavedInstance(url: url, name: name))
            forgetRecent(url.absoluteString)
        }
        save()
    }

    /// Adds an instance signed in some other way than through a window: the second test
    /// instance handed in by the environment.
    func add(_ url: URL, name: String, signedInAs: String?) {
        guard !instances.contains(where: { $0.url == url }) else { return }
        instances.append(SavedInstance(url: url, name: name, signedInAs: signedInAs))
        save()
    }

    /// Everything the device holds of a session that has ended, however it ended — signed out,
    /// refused by the instance, the instance removed: the session itself, the reminders and
    /// announcements made for that person, and the cache of what they could see. The next
    /// person to sign in here starts clean, offline as well.
    func forgetSession(_ url: URL, api: APIClient) async {
        Keychain.delete(account: url.absoluteString)
        DeviceNotifications.forget(url)
        api.token = nil
        signedIn(url, as: nil)
        await api.clearCache()
    }

    func signedIn(_ url: URL, as name: String?) {
        guard let index = instances.firstIndex(where: { $0.url == url }), instances[index].signedInAs != name else { return }
        instances[index].signedInAs = name
        save()
    }

    /// Takes an instance off the list: its session revoked there and dropped here, with
    /// everything kept of it. Every window showing it hears of it.
    func remove(_ url: URL) async {
        for entry in models {
            if let model = entry.model, model.showing == url { await model.instanceRemoved(url) }
        }
        let api = APIClient(baseURL: url, token: Keychain.read(account: url.absoluteString))
        if api.token != nil {
            try? await api.send("DELETE", "api/auth/sessions/current")
        }
        // Signed out already or not, what was cached of it is still on the device.
        await forgetSession(url, api: api)
        instances.removeAll { $0.url == url }
        save()
        // Still offered when adding one: an instance removed by mistake is one tap from back.
        recentInstances = [url.absoluteString] + recentInstances.filter { $0 != url.absoluteString }.prefix(4)
        UserDefaults.standard.set(recentInstances, forKey: Self.recentsKey)
        if UserDefaults.standard.string(forKey: Self.lastKey) == url.absoluteString {
            UserDefaults.standard.removeObject(forKey: Self.lastKey)
        }
    }

    /// The recent addresses worth offering: the ones that aren't kept already.
    var recentsToOffer: [String] {
        recentInstances.filter { address in !instances.contains { $0.url.absoluteString == address } }
    }

    func forgetRecent(_ address: String) {
        recentInstances.removeAll { $0 == address }
        UserDefaults.standard.set(recentInstances, forKey: Self.recentsKey)
    }

    private func save() {
        UserDefaults.standard.set(try? JSONEncoder().encode(instances), forKey: Self.instancesKey)
    }
}
