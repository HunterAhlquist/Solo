import Foundation
import LocalAuthentication
import Security
import Synchronization

/// Per-instance session token storage backed by the system keychain.
nonisolated enum Keychain {
    static let legacyService = "com.hunterahlquist.solo.session"

    private static let testStore = Mutex<[String: String]>([:])

    private static var isRunningTests: Bool {
        ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
    }

    static func serviceName(forBundleId bundleId: String?) -> String {
        guard let bundleId, !bundleId.isEmpty else { return legacyService }
        return "\(bundleId).session"
    }

    private static var service: String {
        serviceName(forBundleId: Bundle.main.bundleIdentifier)
    }

    static func read(account: String) -> String? {
        if isRunningTests {
            return testStore.withLock { $0[account] }
        }

        #if os(macOS)
        let (status, token) = copyItem(account: account, service: service, useDataProtection: true, allowInteraction: true)
        if status == errSecMissingEntitlement {
            return copyItem(account: account, service: service, useDataProtection: false, allowInteraction: true).token
        }
        if let token {
            return token
        }

        // One-time silent upgrade for the store app moving from the login keychain to Data Protection.
        // interactionNotAllowed prevents prompting if another build owns the legacy ACL, and preview/dev
        // builds stay isolated under their own bundle-scoped service name.
        if status == errSecItemNotFound, service == legacyService,
           let legacyToken = readLegacySilently(account: account, service: legacyService) {
            if writeItem(Data(legacyToken.utf8), account: account, service: service, useDataProtection: true) == errSecSuccess {
                SecItemDelete(query(account: account, service: legacyService, useDataProtection: false) as CFDictionary)
            }
            return legacyToken
        }

        return nil
        #else
        return copyItem(account: account, service: service, useDataProtection: true, allowInteraction: true).token
        #endif
    }

    static func write(_ value: String, account: String) {
        if isRunningTests {
            testStore.withLock { $0[account] = value }
            return
        }

        let data = Data(value.utf8)
        #if os(macOS)
        if writeItem(data, account: account, service: service, useDataProtection: true) == errSecMissingEntitlement {
            _ = writeItem(data, account: account, service: service, useDataProtection: false)
        }
        #else
        _ = writeItem(data, account: account, service: service, useDataProtection: true)
        #endif
    }

    static func delete(account: String) {
        if isRunningTests {
            _ = testStore.withLock { $0.removeValue(forKey: account) }
            return
        }

        #if os(macOS)
        if SecItemDelete(query(account: account, service: service, useDataProtection: true) as CFDictionary)
            == errSecMissingEntitlement {
            SecItemDelete(query(account: account, service: service, useDataProtection: false) as CFDictionary)
        }
        #else
        SecItemDelete(query(account: account, service: service, useDataProtection: true) as CFDictionary)
        #endif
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

    #if os(macOS)
    private static func readLegacySilently(account: String, service: String) -> String? {
        copyItem(account: account, service: service, useDataProtection: false, allowInteraction: false).token
    }
    #endif

    private static func copyItem(
        account: String,
        service: String,
        useDataProtection: Bool,
        allowInteraction: Bool
    ) -> (status: OSStatus, token: String?) {
        var request = query(account: account, service: service, useDataProtection: useDataProtection)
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

    private static func writeItem(_ data: Data, account: String, service: String, useDataProtection: Bool) -> OSStatus {
        let baseQuery = query(account: account, service: service, useDataProtection: useDataProtection)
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
}
