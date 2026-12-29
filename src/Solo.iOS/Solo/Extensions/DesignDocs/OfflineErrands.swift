import Foundation

/// Sees to concept art that arrived, or whose last piece was sent, while the app was not
/// running: iOS starts the app for that without showing it, with half a minute to finish in.
/// An upload is only part of a design doc once the instance is told that all of it is there.
@MainActor
enum OfflineErrands {
    /// Whose downloads a folder holds, for a start that has nobody signed in yet to say.
    nonisolated struct Owner: Codable {
        var instance: URL
        var userId: UUID

        /// What the session's token is kept under: the address as it was given, without the
        /// slash an `APIClient` has at its end.
        var account: String {
            var text = instance.absoluteString
            while text.hasSuffix("/") { text.removeLast() }
            return text
        }

        /// Whether the instance knows the token as this person's: its own answer, and not one kept from before.
        func isSignedIn(with api: APIClient) async -> Bool { (try? await api.send("GET", "api/users/me") as User)?.id == userId }
    }

    private static var made: [String: OfflineVaults] = [:]
    /// The one the app's own session last opened on each folder.
    private static var opened: [String: Weak] = [:]

    private struct Weak {
        weak var vaults: OfflineVaults?
    }

    /// `identifier` is the background session's, which the courier named after the folder.
    static func run(_ identifier: String, showing current: OfflineVaults?) async {
        let scope = String(identifier.dropFirst(ArtCourier.prefix.count))
        let folder = URL.applicationSupportDirectory.appending(path: "OfflineDocs/\(scope)/owner.json")
        guard let owner = (try? Data(contentsOf: folder)).flatMap({ try? JSONDecoder().decode(Owner.self, from: $0) }) else { return }
        var vaults: OfflineVaults
        if let current, current.art.scope == scope {
            vaults = current
        } else {
            // Signed out since: what was on its way has nobody to go on for.
            guard let token = Keychain.read(account: owner.account) else { return }
            // Said of the app's own to come, and not of this one.
            opened[scope] = nil
            let api = APIClient(baseURL: owner.instance, token: token)
            // Or someone else has signed in since, and it would be stored as theirs. It keeps for
            // when its owner is back.
            guard await owner.isSignedIn(with: api) else { return }
            if let own = opened[scope]?.vaults {
                vaults = own
            } else {
                vaults = OfflineVaults(api: api, userId: owner.userId, errand: true)
                made[scope] = vaults
            }
        }
        await finish(vaults, arriving: true)
        // Starting the app for this starts all of it, and its own session took over with this
        // half done. The rest is for that one to do, in the time this was given: an upload
        // whose last piece is there still has to be said to be whole.
        while vaults.art.stopped, let next = opened[scope]?.vaults, next !== vaults {
            vaults = next
            await finish(next, arriving: false)
        }
        made.removeValue(forKey: scope)?.stop()
    }

    private static func finish(_ vaults: OfflineVaults, arriving: Bool) async {
        await withTaskCancellationHandler {
            await vaults.art.catchUp(arriving: arriving)
        } onCancel: {
            Task { @MainActor in vaults.art.stopCatchingUp() }
        }
    }

    /// The app has opened, and its own session takes over from one that `run` made.
    static func opened(_ vaults: OfflineVaults, on scope: String) {
        opened[scope] = Weak(vaults: vaults)
        made.removeValue(forKey: scope)?.stop()
    }
}
