import Foundation
import LocalAuthentication
import Security
import Synchronization

nonisolated protocol KeychainBackend {
    func copy(account: String, service: String, useDataProtection: Bool, allowInteraction: Bool) -> (status: OSStatus, token: String?)
    func write(_ data: Data, account: String, service: String, useDataProtection: Bool) -> OSStatus
    func delete(account: String, service: String, useDataProtection: Bool, allowInteraction: Bool) -> OSStatus
}

nonisolated protocol KeychainFlagStore {
    func bool(forKey key: String) -> Bool
    func set(_ value: Bool, forKey key: String)
}

extension UserDefaults: KeychainFlagStore {}

nonisolated struct KeychainStore {
    let backend: any KeychainBackend
    let flags: any KeychainFlagStore
    let service: String
    let isMacOS: Bool

    private var migratesLegacy: Bool {
        if isMacOS {
            // Migrate the store app and direct-download .dmg; keep preview isolated on macOS.
            return service == Keychain.legacyService || service == Keychain.nativeService
        }
        return service != Keychain.legacyService
    }

    private func suppressionKey(for account: String) -> String {
        "solo.keychain.legacySuppressed.\(service).\(account)"
    }

    func read(account: String) -> String? {
        if isMacOS {
            let (status, token) = backend.copy(account: account, service: service, useDataProtection: true, allowInteraction: true)
            if status == errSecMissingEntitlement {
                return backend.copy(account: account, service: service, useDataProtection: false, allowInteraction: true).token
            }
            if let token {
                return token
            }

            guard status == errSecItemNotFound, migratesLegacy, !flags.bool(forKey: suppressionKey(for: account)) else {
                return nil
            }
            // interactionNotAllowed prevents login-keychain prompts if another build owns the legacy ACL.
            guard let legacyToken = backend.copy(
                account: account,
                service: Keychain.legacyService,
                useDataProtection: false,
                allowInteraction: false
            ).token else {
                return nil
            }

            guard backend.write(Data(legacyToken.utf8), account: account, service: service, useDataProtection: true) == errSecSuccess else {
                return nil
            }
            cleanupLegacy(account: account)
            return legacyToken
        }

        let (status, token) = backend.copy(account: account, service: service, useDataProtection: true, allowInteraction: true)
        if let token {
            return token
        }
        guard status == errSecItemNotFound, migratesLegacy, !flags.bool(forKey: suppressionKey(for: account)) else {
            return nil
        }
        guard let legacyToken = backend.copy(
            account: account,
            service: Keychain.legacyService,
            useDataProtection: true,
            allowInteraction: true
        ).token else {
            return nil
        }
        guard backend.write(Data(legacyToken.utf8), account: account, service: service, useDataProtection: true) == errSecSuccess else {
            return nil
        }
        cleanupLegacy(account: account)
        return legacyToken
    }

    func write(_ value: String, account: String) {
        let data = Data(value.utf8)
        if isMacOS {
            let status = backend.write(data, account: account, service: service, useDataProtection: true)
            if status == errSecMissingEntitlement {
                _ = backend.write(data, account: account, service: service, useDataProtection: false)
                return
            }
            if status == errSecSuccess && migratesLegacy {
                cleanupLegacy(account: account)
            }
            return
        }

        if backend.write(data, account: account, service: service, useDataProtection: true) == errSecSuccess && migratesLegacy {
            cleanupLegacy(account: account)
        }
    }

    func delete(account: String) {
        if isMacOS {
            let status = backend.delete(account: account, service: service, useDataProtection: true, allowInteraction: true)
            if status == errSecMissingEntitlement {
                _ = backend.delete(account: account, service: service, useDataProtection: false, allowInteraction: true)
                return
            }
            if migratesLegacy {
                cleanupLegacy(account: account)
            }
            return
        }

        _ = backend.delete(account: account, service: service, useDataProtection: true, allowInteraction: true)
        if migratesLegacy {
            cleanupLegacy(account: account)
        }
    }

    private func cleanupLegacy(account: String) {
        let status = backend.delete(
            account: account,
            service: Keychain.legacyService,
            useDataProtection: !isMacOS,
            allowInteraction: !isMacOS
        )
        if status != errSecSuccess && status != errSecItemNotFound {
            // Suppress future imports if the legacy item survived so sign-out cannot be undone.
            flags.set(true, forKey: suppressionKey(for: account))
        }
    }
}

/// Per-instance session token storage backed by the system keychain.
nonisolated enum Keychain {
    static let legacyService = "com.hunterahlquist.solo.session"
    static let nativeService = "com.hunterahlquist.solo.native.session"

    private static let testStore = Mutex<[String: String]>([:])
    private static let systemBackend = SystemKeychainBackend()

    private static var isRunningTests: Bool {
        ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
    }

    static func serviceName(forBundleId bundleId: String?) -> String {
        guard let bundleId, !bundleId.isEmpty else { return legacyService }
        return "\(bundleId).session"
    }

    private static var store: KeychainStore {
        #if os(macOS)
        let isMacOS = true
        #else
        let isMacOS = false
        #endif
        return KeychainStore(
            backend: systemBackend,
            flags: UserDefaults.standard,
            service: serviceName(forBundleId: Bundle.main.bundleIdentifier),
            isMacOS: isMacOS
        )
    }

    static func read(account: String) -> String? {
        if isRunningTests {
            return testStore.withLock { $0[account] }
        }
        return store.read(account: account)
    }

    static func write(_ value: String, account: String) {
        if isRunningTests {
            testStore.withLock { $0[account] = value }
            return
        }
        store.write(value, account: account)
    }

    static func delete(account: String) {
        if isRunningTests {
            _ = testStore.withLock { $0.removeValue(forKey: account) }
            return
        }
        store.delete(account: account)
    }

    static func query(account: String, service: String, useDataProtection: Bool) -> [String: Any] {
        var result: [String: Any] = [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
        #if os(macOS)
        if useDataProtection {
            result[kSecUseDataProtectionKeychain as String] = true
        }
        #endif
        return result
    }
}

private nonisolated struct SystemKeychainBackend: KeychainBackend {
    func copy(account: String, service: String, useDataProtection: Bool, allowInteraction: Bool) -> (status: OSStatus, token: String?) {
        var request = Keychain.query(account: account, service: service, useDataProtection: useDataProtection)
        request[kSecReturnData as String] = true
        request[kSecMatchLimit as String] = kSecMatchLimitOne
        if !allowInteraction {
            let context = LAContext()
            context.interactionNotAllowed = true
            request[kSecUseAuthenticationContext as String] = context
        }
        var item: CFTypeRef?
        let status = SecItemCopyMatching(request as CFDictionary, &item)
        guard status == errSecSuccess, let data = item as? Data else {
            return (status, nil)
        }
        return (status, String(data: data, encoding: .utf8))
    }

    func write(_ data: Data, account: String, service: String, useDataProtection: Bool) -> OSStatus {
        let baseQuery = Keychain.query(account: account, service: service, useDataProtection: useDataProtection)
        // Update in place first so login-keychain ACLs ("Always Allow") survive token rotation.
        let attributes: [String: Any] = [
            kSecValueData as String: data,
            kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
        ]
        let updated = SecItemUpdate(baseQuery as CFDictionary, attributes as CFDictionary)
        if updated != errSecItemNotFound {
            return updated
        }

        var addQuery = baseQuery
        addQuery[kSecValueData as String] = data
        addQuery[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        return SecItemAdd(addQuery as CFDictionary, nil)
    }

    func delete(account: String, service: String, useDataProtection: Bool, allowInteraction: Bool) -> OSStatus {
        var request = Keychain.query(account: account, service: service, useDataProtection: useDataProtection)
        if !allowInteraction {
            let context = LAContext()
            context.interactionNotAllowed = true
            request[kSecUseAuthenticationContext as String] = context
        }
        return SecItemDelete(request as CFDictionary)
    }
}
