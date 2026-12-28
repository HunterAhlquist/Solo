import Foundation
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
