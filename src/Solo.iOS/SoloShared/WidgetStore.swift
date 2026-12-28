import Foundation
import Security

// What the app and its widgets share. A widget runs in its own process and
// can't see the app's memory or its files; what the two have in common here
// is one keychain access group, named in both targets' entitlements. The app
// puts the little a widget needs there — which instance, a copy of the
// session, the instance's accent — and the widget adds the last summary it
// drew, to fall back on when the instance can't be reached.
//
// The keychain rather than an app group's container because it is all small,
// one piece of it is a credential, and a keychain group needs nothing
// registered: any development profile for the team already allows it.

/// The instance a widget shows, as the app last described it.
nonisolated struct WidgetInstance: Codable, Equatable, Sendable {
    var url: URL
    var name: String
    /// The instance theme's accent for light and for dark, as `#rrggbb`; nil where the theme has none.
    var accentLight: String?
    var accentDark: String?
}

/// The instance a widget shows and the session it asks that instance with, kept as one
/// keychain item. Written as two, a widget refreshing between the writes — the app turning
/// from one instance to another — could send the first one's session to the second.
nonisolated struct WidgetSignIn: Codable, Equatable, Sendable {
    var instance: WidgetInstance
    /// A copy of the app's session, or nil while nobody is signed in to the instance here.
    var token: String?
}

nonisolated enum WidgetStore {
    private static let service = "com.hunterahlquist.solo.widget"

    /// `<team>.<group>`, from Info.plist, where the build setting that knows the team fills it in.
    private static let group = Bundle.main.object(forInfoDictionaryKey: "SoloKeychainGroup") as? String

    // MARK: What the app writes

    /// Read once for each refresh, so that the instance asked and the session it is asked
    /// with are always the pair the app wrote.
    static var signIn: WidgetSignIn? {
        get { decode(record: read("signIn"), instance: read("instance"), token: read("token")) }
        set {
            // A summary belongs to the session it was fetched with.
            if newValue?.token != signIn?.token { summary = nil }
            write("signIn", newValue.flatMap { try? JSONEncoder().encode($0) })
            write("instance", nil)
            write("token", nil)
        }
    }

    /// The record as kept. An install from before the two were one item has them as two,
    /// until the app next writes: read as they are meanwhile, so its widget still draws.
    static func decode(record: Data?, instance: @autoclosure () -> Data?, token: @autoclosure () -> Data?) -> WidgetSignIn? {
        if let record { return try? JSONDecoder().decode(WidgetSignIn.self, from: record) }
        guard let instance = instance().flatMap({ try? JSONDecoder().decode(WidgetInstance.self, from: $0) }) else { return nil }
        return WidgetSignIn(instance: instance, token: token().map { String(decoding: $0, as: UTF8.self) })
    }

    /// The instance a widget shows, as the app last described it.
    static var instance: WidgetInstance? { signIn?.instance }

    /// The session a widget asks the instance with: a copy of the app's, which goes when the
    /// app signs out. Taken away alone, by the widget when the instance refuses it, or by the
    /// app signing out while the instance stays the one shown.
    static var token: String? {
        get { signIn?.token }
        set {
            guard var record = signIn, record.token != newValue else { return }
            record.token = newValue
            signIn = record
        }
    }

    // MARK: What a widget keeps

    /// The last summary drawn, for when the instance doesn't answer.
    static var summary: WorkSummary? {
        get { read("summary").flatMap { try? JSONDecoder().decode(WorkSummary.self, from: $0) } }
        set { write("summary", newValue.flatMap { try? JSONEncoder().encode($0) }) }
    }

    // MARK: Keychain

    private static func query(_ account: String) -> [String: Any] {
        var query: [String: Any] = [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
                                    kSecAttrAccount as String: account]
        if let group, !group.isEmpty { query[kSecAttrAccessGroup as String] = group }
        return query
    }

    private static func read(_ account: String) -> Data? {
        var query = query(account)
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        var item: CFTypeRef?
        guard SecItemCopyMatching(query as CFDictionary, &item) == errSecSuccess else { return nil }
        return item as? Data
    }

    private static func write(_ account: String, _ data: Data?) {
        SecItemDelete(query(account) as CFDictionary)
        guard let data else { return }
        var item = query(account)
        item[kSecValueData as String] = data
        // A widget refreshes while the device is locked, so: readable after the first unlock.
        // Never synced or restored elsewhere — a session is this device's.
        item[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        SecItemAdd(item as CFDictionary, nil)
    }
}
