import Foundation
import Security
import SignalRClient
import Testing
@testable import Solo

// What the app keeps of a session where something else reads it — its widgets, a second
// Solo app beside it — and when the live connection lets go of what it was holding.

@Suite struct WidgetSignInTests {
    private let instance = WidgetInstance(url: URL(string: "https://solo.example.com")!, name: "Studio",
                                          accentLight: "#336699", accentDark: nil)

    @Test func theInstanceAndItsSessionAreOneRecord() throws {
        let record = try JSONEncoder().encode(WidgetSignIn(instance: instance, token: "solo_a"))
        let read = WidgetStore.decode(record: record, instance: nil, token: nil)
        #expect(read == WidgetSignIn(instance: instance, token: "solo_a"))
    }

    @Test func theRecordIsReadOverWhatWasKeptBeforeIt() throws {
        // The two items of an older install, left behind for another instance: never paired
        // with the record's.
        let other = WidgetInstance(url: URL(string: "https://other.example.com")!, name: "Other")
        let record = try JSONEncoder().encode(WidgetSignIn(instance: instance, token: nil))
        let legacy = try JSONEncoder().encode(other)
        let read = WidgetStore.decode(record: record, instance: legacy, token: Data("solo_b".utf8))
        #expect(read == WidgetSignIn(instance: instance, token: nil))
    }

    @Test func anOlderInstallIsReadUntilTheAppWritesAgain() throws {
        let legacy = try JSONEncoder().encode(instance)
        #expect(WidgetStore.decode(record: nil, instance: legacy, token: Data("solo_a".utf8))
            == WidgetSignIn(instance: instance, token: "solo_a"))
        #expect(WidgetStore.decode(record: nil, instance: legacy, token: nil) == WidgetSignIn(instance: instance, token: nil))
        #expect(WidgetStore.decode(record: nil, instance: nil, token: Data("solo_a".utf8)) == nil)
    }

    @Test func eachAppHasItsOwnGroupAndScheme() throws {
        // Both come from the bundle id, which the preview and the store app don't share.
        let bundle = try #require(Bundle.main.bundleIdentifier)
        let group = try #require(Bundle.main.object(forInfoDictionaryKey: "SoloKeychainGroup") as? String)
        #expect(group.hasSuffix("\(bundle).shared"))
        #expect(WidgetLink.scheme == bundle)
        #expect(WidgetLink.yourTasks.scheme == bundle)
    }
}

@Suite struct HubOutcomeTests {
    @Test func onlyTheServerRefusingForgetsATopic() {
        // What the server throws (a HubException) comes back as an invocation error.
        #expect(HubClient.Outcome(SignalRError.invocationError("Not a member of this project.")) == .refused)
        // The connection going under the call says nothing of the topic.
        #expect(HubClient.Outcome(SignalRError.connectionAborted) == .failed)
        #expect(HubClient.Outcome(SignalRError.serverTimeout(30)) == .failed)
        #expect(HubClient.Outcome(URLError(.networkConnectionLost)) == .failed)
        #expect(HubClient.Outcome(CancellationError()) == .failed)
    }
}

// The box a comment is typed in, when one couldn't be sent.
@Suite struct UnsentCommentTests {
    @Test func whatTheEditorSentLeavesWhatCameBackAheadOfIt() {
        #expect("typed".withoutEnding("typed") == "")
        #expect("came back\ntyped".withoutEnding("typed") == "came back")
        #expect("came back\ntwo\nlines".withoutEnding("two\nlines") == "came back")
        // Opened on an empty box, there is nothing of it to take out.
        #expect("came back\n".withoutEnding("") == "came back\n")
        #expect("something else".withoutEnding("typed") == "something else")
        #expect("mistyped".withoutEnding("typed") == "mistyped")
    }

    @MainActor @Test func itComesBackToItsOwnTaskAheadOfWhatWasTypedSince() {
        let (server, person) = (URL(string: "https://kept-\(UUID().api).invalid")!, UUID())
        func session(_ server: URL, _ person: UUID) -> Session {
            Session(api: APIClient(baseURL: server), config: AuthConfig(authority: "", clientId: "", provider: "", setupCompleted: true),
                    user: User(id: person, email: "someone@example.com", isSuperAdmin: false))
        }
        let (first, one, other) = (session(server, person), UUID(), UUID())
        first.returnComment("first", on: one)
        #expect(first.commentDraft(on: one) == "first")
        first.setCommentDraft("typed", on: one)

        // Another instance was looked at meanwhile, and the comment fails after that.
        let again = session(server, person)
        first.returnComment("second", on: one)
        #expect(again.commentDraft(on: one) == "second\ntyped")
        #expect(again.commentDraft(on: other) == "")
        #expect(session(server, UUID()).commentDraft(on: one) == "")
        #expect(session(URL(string: "https://other-\(UUID().api).invalid")!, person).commentDraft(on: one) == "")

        again.forgetCommentDrafts()
        #expect(again.commentDraft(on: one) == "")
    }
}

@Suite struct KeychainTests {
    @Test func serviceNameIsScopedByBundleIdentifier() {
        #expect(Keychain.serviceName(forBundleId: "com.hunterahlquist.solo") == "com.hunterahlquist.solo.session")
        #expect(Keychain.serviceName(forBundleId: "com.hunterahlquist.solo.preview") == "com.hunterahlquist.solo.preview.session")
        #expect(Keychain.serviceName(forBundleId: "com.hunterahlquist.solo.native") == "com.hunterahlquist.solo.native.session")
        #expect(Keychain.serviceName(forBundleId: nil) == Keychain.legacyService)
        #expect(Keychain.serviceName(forBundleId: "") == Keychain.legacyService)
    }

    @Test func queryPrefersDataProtectionOnMacAndOmitsItOnFallback() {
        let preferred = Keychain.query(account: "https://solo.example.com", service: "com.example.session", useDataProtection: true)
        let fallback = Keychain.query(account: "https://solo.example.com", service: "com.example.session", useDataProtection: false)
        #if os(macOS)
        #expect(preferred[kSecUseDataProtectionKeychain as String] as? Bool == true)
        #expect(fallback[kSecUseDataProtectionKeychain as String] == nil)
        #else
        #expect(preferred[kSecAttrService as String] as? String == "com.example.session")
        #expect(fallback[kSecAttrAccount as String] as? String == "https://solo.example.com")
        #endif
    }

    @Test func testsUseIsolatedInMemoryStore() {
        let account = "https://keychain-test-\(UUID().uuidString).invalid"
        defer { Keychain.delete(account: account) }
        #expect(Keychain.read(account: account) == nil)
        Keychain.write("token-1", account: account)
        #expect(Keychain.read(account: account) == "token-1")
        Keychain.write("token-2", account: account)
        #expect(Keychain.read(account: account) == "token-2")
        Keychain.delete(account: account)
        #expect(Keychain.read(account: account) == nil)
    }

    private final class FakeBackend: KeychainBackend {
        struct Key: Hashable {
            let service: String
            let account: String
            let dp: Bool
        }
        var items: [Key: Data] = [:]
        var writeStatuses: [Key: OSStatus] = [:]
        var deleteStatuses: [Key: OSStatus] = [:]
        var deletedKeys: [(Key, allowInteraction: Bool)] = []

        func copy(account: String, service: String, useDataProtection: Bool, allowInteraction: Bool) -> (status: OSStatus, token: String?) {
            let key = Key(service: service, account: account, dp: useDataProtection)
            guard let data = items[key] else { return (errSecItemNotFound, nil) }
            return (errSecSuccess, String(data: data, encoding: .utf8))
        }

        func write(_ data: Data, account: String, service: String, useDataProtection: Bool) -> OSStatus {
            let key = Key(service: service, account: account, dp: useDataProtection)
            if let status = writeStatuses[key], status != errSecSuccess { return status }
            items[key] = data
            return errSecSuccess
        }

        func delete(account: String, service: String, useDataProtection: Bool, allowInteraction: Bool) -> OSStatus {
            let key = Key(service: service, account: account, dp: useDataProtection)
            deletedKeys.append((key, allowInteraction))
            if let status = deleteStatuses[key], status != errSecSuccess { return status }
            guard items.removeValue(forKey: key) != nil else { return errSecItemNotFound }
            return errSecSuccess
        }
    }

    private final class MemoryFlags: KeychainFlagStore {
        var values: [String: Bool] = [:]
        func bool(forKey key: String) -> Bool { values[key] ?? false }
        func set(_ value: Bool, forKey key: String) { values[key] = value }
    }

    @Test func macStoreMigrationMovesLegacyTokenAndDeletesOldCopy() {
        let backend = FakeBackend()
        let flags = MemoryFlags()
        let account = "https://solo.example.com"
        let legacyKey = FakeBackend.Key(service: Keychain.legacyService, account: account, dp: false)
        let dpKey = FakeBackend.Key(service: Keychain.legacyService, account: account, dp: true)
        backend.items[legacyKey] = Data("legacy-token".utf8)

        let store = KeychainStore(backend: backend, flags: flags, service: Keychain.legacyService, isMacOS: true)
        #expect(store.read(account: account) == "legacy-token")
        #expect(backend.items[dpKey] == Data("legacy-token".utf8))
        #expect(backend.items[legacyKey] == nil)
        #expect(backend.deletedKeys.contains { $0.0 == legacyKey && !$0.allowInteraction })
    }

    @Test func macMigrationWriteFailureDoesNotReturnUnmigratedToken() {
        let backend = FakeBackend()
        let flags = MemoryFlags()
        let account = "https://solo.example.com"
        let legacyKey = FakeBackend.Key(service: Keychain.legacyService, account: account, dp: false)
        let dpKey = FakeBackend.Key(service: Keychain.legacyService, account: account, dp: true)
        backend.items[legacyKey] = Data("legacy-token".utf8)
        backend.writeStatuses[dpKey] = errSecInternalError

        let store = KeychainStore(backend: backend, flags: flags, service: Keychain.legacyService, isMacOS: true)
        #expect(store.read(account: account) == nil)
        #expect(backend.items[dpKey] == nil)
    }

    @Test func macSignOutSuppressesSurvivingLegacyTokenFromResurrecting() {
        let backend = FakeBackend()
        let flags = MemoryFlags()
        let account = "https://solo.example.com"
        let legacyKey = FakeBackend.Key(service: Keychain.legacyService, account: account, dp: false)
        backend.items[legacyKey] = Data("signed-out-token".utf8)
        backend.deleteStatuses[legacyKey] = errSecAuthFailed

        let store = KeychainStore(backend: backend, flags: flags, service: Keychain.legacyService, isMacOS: true)
        store.delete(account: account)
        #expect(backend.items[legacyKey] != nil)
        #expect(store.read(account: account) == nil)
    }

    @Test func macNativeMigratesLegacyWhilePreviewStaysIsolated() {
        let backend = FakeBackend()
        let flags = MemoryFlags()
        let account = "https://solo.example.com"
        let legacyKey = FakeBackend.Key(service: Keychain.legacyService, account: account, dp: false)
        backend.items[legacyKey] = Data("native-token".utf8)

        let preview = KeychainStore(backend: backend, flags: flags, service: "com.hunterahlquist.solo.preview.session", isMacOS: true)
        #expect(preview.read(account: account) == nil)
        #expect(backend.items[legacyKey] == Data("native-token".utf8))

        let native = KeychainStore(backend: backend, flags: flags, service: Keychain.nativeService, isMacOS: true)
        #expect(native.read(account: account) == "native-token")
        #expect(backend.items[FakeBackend.Key(service: Keychain.nativeService, account: account, dp: true)] == Data("native-token".utf8))
        #expect(backend.items[legacyKey] == nil)
    }

    @Test func iosPreviewMigratesLegacyTokenAndDeletesOldCopy() {
        let backend = FakeBackend()
        let flags = MemoryFlags()
        let account = "https://solo.example.com"
        let legacyKey = FakeBackend.Key(service: Keychain.legacyService, account: account, dp: true)
        let previewService = "com.hunterahlquist.solo.preview.session"
        let previewKey = FakeBackend.Key(service: previewService, account: account, dp: true)
        backend.items[legacyKey] = Data("ios-token".utf8)

        let store = KeychainStore(backend: backend, flags: flags, service: previewService, isMacOS: false)
        #expect(store.read(account: account) == "ios-token")
        #expect(backend.items[previewKey] == Data("ios-token".utf8))
        #expect(backend.items[legacyKey] == nil)
    }
}
