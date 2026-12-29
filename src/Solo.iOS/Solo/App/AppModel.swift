import SwiftUI
import WidgetKit

/// An instance this device knows: where it is, and what was last heard of it.
nonisolated struct SavedInstance: Codable, Identifiable, Hashable, Sendable {
    var url: URL
    /// What the instance calls itself, as of the last time it was asked.
    var name: String
    /// Who is signed in to it here, or nil when nobody is.
    var signedInAs: String?

    var id: URL { url }

    /// The address as a person would say it: the host, and the port where it isn't the usual one.
    var address: String {
        let host = url.host() ?? url.absoluteString
        return url.port.map { "\(host):\($0)" } ?? host
    }
}

/// Where a window is between launch and a signed-in session. Any number of
/// instances are kept (`InstanceLibrary`), each with its own session, and a window
/// shows one of them: going to another leaves the first signed in, to come back to.
/// An iPhone or iPad has one window; a Mac has one for each instance it shows.
@Observable
final class AppModel {
    enum Phase: Equatable {
        case launching
        /// No instance chosen yet, or the person asked to change it.
        case needsInstance
        /// The instance answered but nobody has completed its first-run setup.
        case setupRequired
        case signedOut
        case signedIn
        /// The instance didn't answer and nothing is cached to show instead.
        case unreachable(String)
        /// The instance is on the local network, and Solo has been refused the local network.
        case localNetworkDenied
    }

    /// The instance last shown, by address.
    private static let instanceKey = InstanceLibrary.lastKey

    private(set) var phase: Phase = .launching
    private(set) var instanceURL: URL? {
        didSet { if let instanceURL, instanceURL != oldValue { onInstance?(instanceURL) } }
    }
    /// The instance a connection has begun to, before it has answered: the window has it
    /// from the start, so that another window asked for it meanwhile doesn't take it too.
    @ObservationIgnored private var claimed: URL?
    /// Counts the connections begun, and leaving: one that finds a newer number when its
    /// answer comes has been overtaken, and leaves the window to the newer.
    @ObservationIgnored private var connects = 0
    /// The instance the window shows or is on its way to.
    var showing: URL? { claimed ?? instanceURL }
    private(set) var config: AuthConfig?
    private(set) var session: Session?
    private(set) var api: APIClient?
    /// Why the last session ended, shown once on the sign-in screen.
    var notice: String?
    /// Every instance kept on this device, in the order they were added.
    var instances: [SavedInstance] { library.instances }
    /// Unread notifications on the instances that aren't showing, as of the last time each was asked.
    private(set) var unreadElsewhere: [URL: Int] = [:]
    /// True while the sheet that adds an instance is up. One sheet, on the main window, for
    /// every place that offers it.
    var addingInstance = false
    /// Files other apps handed over, still to be asked about (ArtInbox.swift).
    private(set) var received: [ReceivedArt] = []
    /// The one being asked about, on an iPhone or iPad.
    @ObservationIgnored var asking: UUID?
    /// Where a widget asked to go before there was a session to take it there.
    private var pendingLink: WidgetLink.Destination?
    #if os(macOS)
    /// True across a change of instance made from the Settings window's Instances page.
    @ObservationIgnored private var settingsOnInstances = false
    #endif

    let themes = ThemeStore()
    @ObservationIgnored private let library = InstanceLibrary.shared
    /// The instance this window was opened to show, if it was opened for one.
    @ObservationIgnored private let requested: URL?
    /// Told whenever the window comes to show another instance: the window keeps it, so
    /// that asking for that instance again brings this window forward.
    @ObservationIgnored var onInstance: ((URL) -> Void)?
    #if os(macOS)
    /// The window this is the model of.
    @ObservationIgnored weak var window: NSWindow? {
        didSet { if closing { window?.close() } }
    }
    /// The window is to close as soon as there is one: asked before it was attached.
    @ObservationIgnored private var closing = false

    private func closeWindow() {
        if let window { window.close() } else { closing = true }
    }
    #endif

    /// The instances kept on this device, for what runs without the app's own model: a
    /// background refresh reads each of them (`BackgroundSync`).
    nonisolated static func storedInstances() -> [SavedInstance] {
        InstanceLibrary.storedInstances()
    }

    /// `address` is the instance the window is to show, or empty for the one last shown.
    init(address: String? = nil) {
        requested = address.flatMap { $0.isEmpty ? nil : URL(string: $0) }
        themes.use(requested ?? UserDefaults.standard.string(forKey: Self.instanceKey).flatMap(URL.init))
        library.register(self)
    }

    /// A notification on the device was tapped, for the instance this window shows or —
    /// with only the one window — for another, which the window turns to. With no session to
    /// follow it with yet — a tap that launched the app — it is kept until there is one.
    func take(_ tap: DeviceNotifications.Tap) -> Bool {
        let instance = tap.instance
        // `showing`, not `instanceURL`: a tap that launched the app comes while the instance
        // it is for is still being connected to, before it is the one shown.
        if instance == showing {
            guard let session, phase == .signedIn else {
                DeviceNotifications.shared.hold(tap)
                return true
            }
            Task { await session.open(tap) }
        } else {
            // Another instance's: the app turns to it first, and it is followed from there.
            DeviceNotifications.shared.hold(tap)
            Task { await switchTo(instance) }
        }
        return true
    }

    /// The saved entry for the instance showing, when it has one: an address that has never
    /// answered isn't kept.
    var current: SavedInstance? {
        instances.first { $0.url == instanceURL }
    }

    var otherInstances: [SavedInstance] {
        instances.filter { $0.url != instanceURL }
    }

    /// What to call an instance where only its name is shown. Two can go by one name —
    /// production and staging, say — and then the address is what tells them apart.
    func label(for instance: SavedInstance) -> String {
        library.label(for: instance)
    }

    #if os(macOS)
    /// Brings this window forward, over the app's others and the app over others'.
    func bringForward() {
        window?.makeKeyAndOrderFront(nil)
        NSApp.activate()
    }
    #else
    func bringForward() {}
    #endif

    /// The window closed: its instance's live connection is put down, and it signs out of
    /// nothing — opened again, the instance is as it was left.
    func close() async {
        await leave()
        library.unregister(self)
    }

    // MARK: Launch

    func launch() async {
        Task { await ArtFiles.sweep() }
        #if DEBUG || PERF
        // Simulator verification without a provider round-trip: a session
        // minted straight into a development database is handed in through
        // the environment. Compiled out of release builds.
        let environment = ProcessInfo.processInfo.environment
        if let address = environment["SOLO_INSTANCE_URL"], let url = Self.normalize(address) {
            UserDefaults.standard.set(url.absoluteString, forKey: Self.instanceKey)
            if let token = environment["SOLO_SESSION_TOKEN"] {
                Keychain.write(token, account: url.absoluteString)
            }
        }
        // A second instance to switch to, signed in the same way.
        if let address = environment["SOLO_OTHER_INSTANCE_URL"], let url = Self.normalize(address),
           let token = environment["SOLO_OTHER_SESSION_TOKEN"] {
            Keychain.write(token, account: url.absoluteString)
            library.add(url, name: url.host() ?? address, signedInAs: "")
        }
        #endif

        if let requested {
            await connect(to: requested)
            return
        }

        #if DEBUG || PERF
        // One of the first-run screens, with whatever is kept left as it is.
        if Onboarding.forced != nil {
            phase = .needsInstance
            return
        }
        #endif

        // Windows that were asked for an instance — brought back at launch, say — take theirs
        // first; this one then shows the instance last shown, if no window has it, or the
        // first that none has.
        await Task.yield()
        await Task.yield()
        let address = library.launchAddress
        guard !address.isEmpty, let url = URL(string: address) else {
            phase = .needsInstance
            return
        }
        await connect(to: url)
    }

    /// Turns what someone typed into an instance address: a scheme is added
    /// when missing (http for a bare host on the local network, https otherwise).
    static func normalize(_ input: String) -> URL? {
        var text = input.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !text.isEmpty else { return nil }
        if !text.contains("://") {
            let host = text.split(separator: "/").first.map(String.init) ?? text
            let name = host.split(separator: ":").first.map(String.init) ?? host
            let isLocal = name == "localhost" || name.hasSuffix(".local") || !name.contains(".")
                || name.wholeMatch(of: /\d{1,3}(\.\d{1,3}){3}/) != nil
            text = (isLocal ? "http://" : "https://") + text
        }
        while text.hasSuffix("/") { text.removeLast() }
        guard let url = URL(string: text), url.host() != nil, ["http", "https"].contains(url.scheme) else { return nil }
        return url
    }

    /// Reads the instance's bootstrap config, then resumes a stored session if there is one.
    func connect(to url: URL) async {
        await connect(to: url, askedAlready: false)
    }

    /// `askedAlready` is true for the second try, made once the system's question about the local
    /// network has been answered: that one's failure is the answer, not another question.
    private func connect(to url: URL, askedAlready: Bool) async {
        // One window for each instance: one that has a window already is shown in it.
        if let shown = library.model(showing: url), shown !== self {
            #if os(macOS)
            // A window just opened, whose instance turned out to have a window already — two
            // brought back at launch on one instance: it shows one that has none, and with
            // none left, there is nothing for it to show.
            if instanceURL == nil, phase == .launching {
                let next = library.launchAddress
                if !next.isEmpty, let other = URL(string: next), other != url {
                    await connect(to: other, askedAlready: false)
                } else {
                    closeWindow()
                }
                return
            }
            #endif
            shown.bringForward()
            return
        }
        claimed = url
        connects += 1
        let attempt = connects
        phase = .launching
        let api = APIClient(baseURL: url)
        // Its own theme from the last time it was shown, while it is asked for the one it has now.
        themes.use(url)
        do {
            let config = try await api.authConfig()
            guard attempt == connects else { return }
            self.api = api
            self.config = config
            instanceURL = url
            UserDefaults.standard.set(url.absoluteString, forKey: Self.instanceKey)
            keep(url, name: config.siteName)
            await themes.load(from: api)
            guard attempt == connects else { return }

            guard config.setupCompleted else {
                phase = .setupRequired
                return
            }
            if let token = Keychain.read(account: url.absoluteString) {
                api.token = token
                do {
                    let user = try await api.currentUser()
                    guard attempt == connects else { return }
                    try await begin(api: api, config: config, user: user)
                    return
                } catch let error as APIError where error.isUnauthorized || error.isForbidden {
                    guard attempt == connects else { return }
                    // As much a session ended as a sign-out is, and it leaves as little behind.
                    await library.forgetSession(url, api: api)
                    guard attempt == connects else { return }
                    notice = "Your session ended. Sign in again."
                } catch {
                    guard attempt == connects else { return }
                    await failed(url, (error as? LocalizedError)?.errorDescription ?? "Couldn't reach the instance.",
                                 askedAlready: askedAlready)
                    return
                }
            } else {
                // No session here, though the list may still name someone: background sync
                // drops one the instance refused, and can't reach the list to say so.
                library.signedIn(url, as: nil)
            }
            phase = .signedOut
        } catch {
            guard attempt == connects else { return }
            instanceURL = url
            await failed(url, (error as? LocalizedError)?.errorDescription ?? "Couldn't reach \(url.host() ?? "the instance").",
                         askedAlready: askedAlready)
        }
    }

    /// The instance couldn't be reached. Before saying so: the first connection to an address on
    /// the local network fails by design, while the system asks whether Solo may use the local
    /// network at all. That failure isn't shown — the answer is waited for, and the connection
    /// made again. Only a refusal, or a failure that had nothing to do with the question, is.
    private func failed(_ url: URL, _ message: String, askedAlready: Bool) async {
        let attempt = connects
        if !askedAlready, await LocalNetworkAccess.alertCameAndWent() {
            guard attempt == connects else { return }
            await connect(to: url, askedAlready: true)
            return
        }
        let denied = await LocalNetworkAccess.isDenied(for: url)
        guard attempt == connects else { return }
        phase = denied ? .localNetworkDenied : .unreachable(message)
    }

    func retry() async {
        if let instanceURL {
            await connect(to: instanceURL)
        } else {
            phase = .needsInstance
        }
    }

    // MARK: Sign-in

    /// Runs the system sign-in sheet. Returns quietly when the person closes it.
    func signIn() async throws {
        guard let api, let config, let instanceURL else { return }
        guard let grant = try await SignInFlow(api: api).run() else { return }
        Keychain.write(grant.token, account: instanceURL.absoluteString)
        api.token = grant.token
        notice = nil
        try await begin(api: api, config: config, user: grant.user)
    }

    private func begin(api: APIClient, config: AuthConfig, user: User) async throws {
        let session = Session(api: api, config: config, user: user)
        api.onUnauthorized = { [weak self] in
            Task { await self?.sessionEnded() }
        }
        #if os(macOS)
        // The Settings window is where a Mac changes instance: it stays on that page across the change.
        if settingsOnInstances {
            settingsOnInstances = false
            session.settingsNavigator[.account] = [.instances]
        }
        #endif
        self.session = session
        phase = .signedIn
        if let instanceURL {
            signedIn(instanceURL, as: user.name)
            unreadElsewhere[instanceURL] = nil
        }
        publishToWidgets()
        if let pendingLink {
            self.pendingLink = nil
            follow(pendingLink)
        }
        if let instanceURL, let tap = DeviceNotifications.shared.takeTap(for: instanceURL) {
            Task { await session.open(tap) }
        }
        await session.start()
    }

    // MARK: Widgets

    /// Tells the widgets which instance to show and hands them a copy of the session to ask it
    /// with — or, signed out, takes both away. Called whenever either changes, and when the
    /// theme does, since the widgets wear its accent.
    func publishToWidgets() {
        // The widgets are an iPhone's and an iPad's: a Mac's build has none to tell.
        #if os(iOS)
        if let instanceURL, let token = api?.token, session != nil {
            let palette = themes.document
            WidgetStore.signIn = WidgetSignIn(
                instance: WidgetInstance(
                    url: instanceURL, name: config?.siteName ?? instanceURL.host() ?? "Solo",
                    accentLight: CSSColor(palette?.light?.primary ?? "")?.hex,
                    accentDark: CSSColor(palette?.dark?.primary ?? "")?.hex),
                token: token)
        } else if instanceURL == nil {
            WidgetStore.signIn = nil
        } else {
            WidgetStore.token = nil
        }
        WidgetCenter.shared.reloadAllTimelines()
        #endif
    }

    /// A widget was tapped. Before sign-in has finished there is nowhere to go yet, so the
    /// link is kept until there is.
    func open(_ url: URL) {
        if url.isFileURL {
            Task {
                do {
                    received.append(try await ReceivedArt.receive(url))
                } catch {
                    session?.toasts.error(error, fallback: "\(url.lastPathComponent) couldn\u{2019}t be read.")
                }
            }
            return
        }
        guard let destination = WidgetLink.parse(url) else { return }
        if session != nil { follow(destination) } else { pendingLink = destination }
    }

    /// Someone said where received art goes, or that it goes nowhere.
    func finished(_ art: ReceivedArt, keeping: Bool = false) {
        received.removeAll { $0.id == art.id }
        if !keeping { try? FileManager.default.removeItem(at: art.file.deletingLastPathComponent()) }
    }

    private func follow(_ destination: WidgetLink.Destination) {
        guard let navigator = session?.navigator else { return }
        switch destination {
        case .yourTasks:
            navigator.popToRoot(.work)
        case .task(let serial):
            if let reference = TaskReference(serial: serial) { navigator.open(reference) }
        }
    }

    /// Signing out revokes the session on the instance, then forgets it here regardless. The
    /// instance stays in the list, signed out.
    func signOut() async {
        guard let api, let instanceURL else { return }
        session?.forgetCommentDrafts()
        await session?.stop()
        try? await api.send("DELETE", "api/auth/sessions/current")
        await endSession(instanceURL: instanceURL, api: api)
        phase = .signedOut
    }

    /// A request came back 401: the session was revoked from another device, or expired.
    private func sessionEnded() async {
        guard phase == .signedIn, let api, let instanceURL else { return }
        await session?.stop()
        await endSession(instanceURL: instanceURL, api: api)
        notice = "You were signed out. Sign in again to continue."
        phase = .signedOut
    }

    private func endSession(instanceURL: URL, api: APIClient) async {
        api.onUnauthorized = nil
        session = nil
        publishToWidgets()
        await library.forgetSession(instanceURL, api: api)
    }

    // MARK: Instances

    /// Shows another instance. The one that was showing stays signed in, and is as it was
    /// left the next time it is shown; only its live connection is put down.
    func switchTo(_ url: URL) async {
        guard url != instanceURL || phase != .signedIn else { return }
        if let shown = library.model(showing: url), shown !== self {
            shown.bringForward()
            return
        }
        await leave()
        await connect(to: url)
        Task { await refreshElsewhere() }
    }

    /// Puts down the instance showing without signing out of it.
    private func leave() async {
        #if os(macOS)
        // With nobody signed in, that page is all the window has.
        settingsOnInstances = session.map { $0.settingsNavigator[.account].first == .instances } ?? true
        #endif
        if let session {
            // What it had unread is the last that is known of it once it isn't showing.
            if let instanceURL { unreadElsewhere[instanceURL] = session.notifications.unreadCount }
            await session.stop()
        }
        api?.onUnauthorized = nil
        session = nil
        api = nil
        config = nil
        notice = nil
        claimed = nil
        // A connection still on its way is to somewhere this window has left.
        connects += 1
    }

    /// Forgets an instance: its session is revoked there and dropped here, with everything
    /// kept of it. Every window showing it moves on (`instanceRemoved`).
    func remove(_ url: URL) async {
        await library.remove(url)
    }

    /// The instance this window showed was taken off the list. On a Mac with other windows
    /// open, this one closes, as a window has nothing to show without an instance; otherwise
    /// it shows another instance that has no window, or asks for one.
    func instanceRemoved(_ url: URL) async {
        await leave()
        instanceURL = nil
        unreadElsewhere[url] = nil
        themes.forget(url)
        publishToWidgets()
        #if os(macOS)
        if library.windowCount > 1 {
            closeWindow()
            return
        }
        #endif
        if let next = instances.first(where: { $0.url != url && !library.isOpen($0.url) }) {
            Task { await connect(to: next.url) }
        } else {
            themes.use(nil)
            phase = .needsInstance
        }
    }

    /// Asks an address whether a Solo instance answers there, without leaving the one that is
    /// showing: what adding an instance does first, so that a mistyped address costs nothing.
    /// Returns what went wrong, or nil.
    func probe(_ url: URL) async -> String? {
        let api = APIClient(baseURL: url)
        do {
            _ = try await api.authConfig()
            return nil
        } catch {
            // The first connection to the local network fails while the system asks about it: see `failed`.
            if await LocalNetworkAccess.alertCameAndWent(), (try? await api.authConfig()) != nil {
                return nil
            }
            if await LocalNetworkAccess.isDenied(for: url) {
                return "Solo hasn't been allowed to use your local network. Turn on Local Network for Solo in Settings."
            }
            return (error as? LocalizedError)?.errorDescription ?? "Couldn't reach \(url.host() ?? "that address")."
        }
    }

    /// Asks the instances that aren't showing how much each has unread. They have no live
    /// connection, so this is as current as the last time it was asked: when the app comes
    /// forward, when the instance showing changes, and every few minutes between.
    func refreshElsewhere() async {
        for instance in otherInstances {
            // One with a window of its own has a live connection, and knows already.
            if let shown = library.model(showing: instance.url) {
                unreadElsewhere[instance.url] = shown.session?.notifications.unreadCount
                continue
            }
            guard let token = Keychain.read(account: instance.url.absoluteString) else {
                unreadElsewhere[instance.url] = nil
                continue
            }
            let api = APIClient(baseURL: instance.url, token: token)
            do {
                // Asked of the instance itself: a count from the cache would be a guess. What
                // is new there is announced on the device, and its reminders scheduled, as
                // they would be with it showing: it has no live connection to hear over.
                let inbox = try await DeviceNotifications.sync(instance.url, api: api)
                unreadElsewhere[instance.url] = inbox.unreadCount
            } catch let error as APIError where error.isUnauthorized {
                // Its session ended while it wasn't showing.
                unreadElsewhere[instance.url] = nil
                await library.forgetSession(instance.url, api: api)
            } catch {
                // Out of reach: what was last known stands.
            }
        }
    }

    /// Everything unread on the instances that aren't showing.
    var unreadElsewhereTotal: Int {
        otherInstances.reduce(0) { $0 + (unreadElsewhere[$1.url] ?? 0) }
    }

    private func keep(_ url: URL, name: String) {
        library.keep(url, name: name)
    }

    private func signedIn(_ url: URL, as name: String?) {
        library.signedIn(url, as: name)
    }

    /// The recent addresses worth offering: the ones that aren't kept already.
    var recentsToOffer: [String] { library.recentsToOffer }

    func forgetRecent(_ address: String) {
        library.forgetRecent(address)
    }
}
