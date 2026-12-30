import Foundation
import Observation

// The concept art of downloaded design docs, as the web's download has it (js/offline/art.js).
// Its previews come with everything else. Its originals can be larger than all of that
// together, so they are kept apart — `art/<id>`, each the stored file it is — come after the
// design doc is ready to use, and only where they are wanted. Art added or replaced here is
// kept here first and sent when the instance can be reached, whole files going by the courier
// (ArtCourier.swift). A replacement made from a version that is no longer the current one ends
// up beside it, for someone to choose between, as it does when it is made online.

/// Art added or replaced on this device, and still to send.
nonisolated struct ArtChange: Codable, Identifiable, Sendable {
    /// Also the id of the version it is shown as until the instance has made one of it.
    var id = UUID()
    var vaultId: UUID
    var projectId: UUID
    var created = Date()
    /// Nil for new art, or the version it was made from.
    var basis: UUID?
    /// Saved on from `basis` in an app it is still open in, which is this person's own.
    var again: Bool?
    /// Handed over by another app (ArtInbox.swift). Its design doc need not be on this device.
    var shared: Bool?
    var artId: UUID
    var noteId: UUID
    var title: String
    var path: String
    /// What its file was called.
    var name: String
    var size: Int64
    /// Its file and its preview, under ids of this device's own until they are stored. A
    /// preview that is kept from the version before may have the instance's.
    var fileId: UUID
    var previewId: UUID?
    var previewName: String?
    /// The upload under way of the file, and what each became.
    var upload: UUID?
    var storedFile: UUID?
    var storedPreview: UUID?
    /// Why the instance refused it, when it did.
    var error: String?
    /// The version the art taken out of here was last known to be made from (`TakenArts`), before this
    /// took its place. It need not be `basis`, and what is made of that file later has to say so.
    var taken: UUID?

    static func order(_ first: ArtChange, _ second: ArtChange) -> Bool {
        first.created != second.created ? first.created < second.created : first.id.uuidString < second.id.uuidString
    }

    fileprivate func version(by user: UUID) -> DocArtVersion {
        DocArtVersion(id: id, fileId: fileId, previewFileId: previewId, name: name, size: size, createdBy: user, createdAt: created)
    }
}

nonisolated enum ArtChanges {
    /// A design doc's art as it is shown: as the instance last had it, with what is still to send done to it.
    static func projected(_ art: [DocArt], _ changes: [ArtChange], user: UUID) -> [DocArt] {
        var art = art
        for change in changes.sorted(by: ArtChange.order) {
            let version = change.version(by: user)
            guard change.basis != nil else {
                guard !art.contains(where: { $0.path == change.path }) else { continue }
                art.append(DocArt(id: change.artId, noteId: change.noteId, title: change.title, path: change.path, current: version,
                                  conflicts: [], version: 0, fileName: fileName(change.title, version)))
                continue
            }
            guard let index = art.firstIndex(where: { $0.id == change.artId }),
                  !([art[index].current] + art[index].conflicts).contains(where: { $0.fileId == change.storedFile }) else { continue }
            art[index].current = version
            art[index].fileName = fileName(art[index].title, version)
        }
        return art
    }

    private static func fileName(_ title: String, _ version: DocArtVersion) -> String {
        version.type.isEmpty ? title : "\(title).\(version.type)"
    }

    /// What the instance calls art made from a file of this name (`ArtNames.Title`).
    static func title(of name: String) -> String {
        var title = name
        if let end = name.wholeMatch(of: /(.+)\.[A-Za-z0-9]{1,10}/) { title = String(end.1) }
        let scalars = title.unicodeScalars.map { scalar -> Unicode.Scalar in
            CharacterSet.controlCharacters.contains(scalar) || "/\\:#[]|".unicodeScalars.contains(scalar) ? "-" : scalar
        }
        title = String(String.UnicodeScalarView(scalars)).trimmingCharacters(in: .whitespacesAndNewlines)
        title = String(title.prefix(200)).trimmingCharacters(in: .whitespacesAndNewlines)
        return ["", ".", ".."].contains(title) ? "Concept art" : title
    }

    /// The changes that can be sent next to nothing else: not refused, and with nothing before them about the same art.
    static func sendable(_ changes: [ArtChange]) -> [ArtChange] {
        let sorted = changes.sorted(by: ArtChange.order)
        return sorted.enumerated().filter { index, change in
            change.error == nil && !sorted[..<index].contains { $0.artId == change.artId }
        }.map(\.element)
    }

    /// The instance has taken `change`, as `art`: whatever comes after it is told what it became.
    static func settled(_ change: ArtChange, as art: DocArt, in changes: [ArtChange]) -> [ArtChange] {
        let mine = art.version(of: change.storedFile)
        // Kept beside another, or no longer there to see: theirs is still to be seen by whoever made the next one. Nor is
        // what it was made from named then: somebody may have gone back to that, before this answer or after.
        let basis = mine?.id == art.current.id ? art.current.id : DocArt.elsewhere
        return changes.filter { $0.id != change.id }.map { later in
            var later = later
            if later.artId == change.artId { later.artId = art.id }
            if later.basis == change.id { later.basis = later.again == true ? mine?.id ?? basis : basis }
            if later.taken == change.id { later.taken = mine?.id ?? DocArt.elsewhere }
            // Handed over with a picture of its own to send (`discarding`), it has it there by now.
            if let stored = change.storedPreview, later.previewId == change.previewId {
                (later.previewId, later.previewName, later.storedPreview) = (stored, nil, nil)
            }
            return later
        }
    }

    /// `shown`, for a file taken from that version or from one that this person has put it in the place of.
    static func basis(shown: UUID, taken: UUID?, _ replaced: [UUID: UUID]) -> UUID {
        guard let taken, taken != shown, latest(from: taken, replaced) != shown else { return shown }
        return DocArt.elsewhere
    }

    /// The last of the versions that were each put in the place of the one before.
    static func latest(from version: UUID, _ replaced: [UUID: UUID]) -> UUID {
        var version = version, seen: Set<UUID> = []
        while seen.insert(version).inserted, let next = replaced[version] { version = next }
        return version
    }

    /// Without `change`, and without what was only ever done to what it made.
    static func discarding(_ change: ArtChange, from changes: [ArtChange]) -> [ArtChange] {
        // Its picture, where one after it kept that, is now the first of those's to send. The rest are told what that became.
        let heir = change.previewName == nil ? nil
            : changes.filter { $0.id != change.id && $0.previewId == change.previewId && $0.previewName == nil }.min(by: ArtChange.order)?.id
        return changes.compactMap { later in
            guard later.id != change.id, !(change.basis == nil && later.artId == change.artId) else { return nil }
            var later = later
            // Once its file is stored the instance may have it as a version already, without this device having heard.
            if later.basis == change.id { later.basis = change.storedFile == nil ? change.basis : DocArt.elsewhere }
            if later.taken == change.id { later.taken = change.storedFile == nil ? change.taken : DocArt.elsewhere }
            if later.id == heir { (later.previewName, later.storedPreview) = (change.previewName, change.storedPreview) }
            return later
        }
    }
}

nonisolated private struct NewUpload: Encodable, Sendable {
    var projectId: UUID
    var extensionId = "design-docs"
    var name: String
    var size: Int64
}

@Observable
final class OfflineArt {
    struct Transfer: Equatable {
        var title: String
        /// The upload it is, or nil for an original that is being fetched.
        var upload: UUID?
        var share: Double

        var sending: Bool { upload != nil }
    }

    /// The file on its way that was last heard of.
    private(set) var transfer: Transfer?
    /// Why originals or uploads are waiting, when it is something a person can do about.
    private(set) var problem: String?
    private(set) var changes: [ArtChange] = [] {
        // What has to be on the device before anybody is told that it is goes through `keep(_:)`, which says when it isn't.
        didSet { if !saving, unread == nil { try? write(changes) } }
    }

    @ObservationIgnored weak var vaults: OfflineVaults?
    /// Told which version of the instance's a change made here became.
    @ObservationIgnored var settled: ((ArtChange, DocArt, UUID) -> Void)?
    /// Told of shared art the instance has now: what it is of, and whether it stands beside someone else's.
    @ObservationIgnored var delivered: ((DocArt, Bool) -> Void)?
    @ObservationIgnored private let api: APIClient
    @ObservationIgnored private let userId: UUID
    @ObservationIgnored let scope: String
    @ObservationIgnored private let folder: URL
    /// Why what is still to send couldn't be read. Until it is, nothing here is known not to be
    /// waiting for it, so no file is let go of and nothing is written over it.
    @ObservationIgnored private var unread: (any Error)?
    /// It was read once and made no sense. It is set aside, and the files that only this device
    /// has stay for good, since one of them may be somebody's work.
    @ObservationIgnored private var damaged = false
    @ObservationIgnored private var saving = false
    /// The files that are here. What the folder says, read once and kept up with.
    private var here: Set<UUID>
    /// What an id this device gave has become, for what is on screen that still knows it by that.
    @ObservationIgnored private var became: [UUID: UUID] = [:]
    /// The versions replaced from here, and with which. Nobody else's came between.
    @ObservationIgnored private var replaced: [UUID: UUID] = [:]
    @ObservationIgnored private var running: Task<Void, Never>?
    @ObservationIgnored private var again = false
    @ObservationIgnored private(set) var stopped = false
    /// Not asked for again before then: refused, or gone, or there was no room.
    @ObservationIgnored private var waits: [UUID: Date] = [:]
    /// The bytes of the upload under way that have arrived, a piece at a time.
    @ObservationIgnored private var arrived: [ArtErrand: Int64] = [:]
    @ObservationIgnored private var courier: ArtCourier?

    init(api: APIClient, userId: UUID, scope: String, root: URL) {
        self.api = api
        self.userId = userId
        self.scope = scope
        folder = root.appending(path: "art", directoryHint: .isDirectory)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        here = []
        read()
    }

    private var record: URL { folder.appending(path: "changes.json") }
    private static let aside = "changes-damaged"

    /// Reads which files are here and what is still to send, the one being no use without the other:
    /// a file nobody saw is taken for one that is gone. The app can be started for an upload while the device is still
    /// locked and nothing on it can be read, so that is asked again.
    private func read() {
        do {
            let names = try FileManager.default.contentsOfDirectory(atPath: folder.path)
            here = Set(names.compactMap(UUID.init))
            damaged = names.contains { $0.hasPrefix(Self.aside) }
            changes = try JSONDecoder().decode([ArtChange].self, from: Data(contentsOf: record))
            unread = nil
        } catch CocoaError.fileReadNoSuchFile {
            unread = nil
        } catch is DecodingError where (try? FileManager.default.moveItem(at: record, to: folder.appending(path: "\(Self.aside)-\(UUID().api).json"))) != nil {
            // Under a name of its own: there may be one from before.
            damaged = true
            unread = nil
        } catch {
            unread = error
        }
    }

    private func write(_ changes: [ArtChange]) throws {
        try JSONEncoder().encode(changes).write(to: record, options: .atomic)
    }

    /// Takes on `changes` once they are on the device, or throws and leaves everything as it was.
    private func keep(_ changes: [ArtChange]) throws {
        try write(changes)
        saving = true
        defer { saving = false }
        self.changes = changes
    }

    private func place(_ id: UUID) -> URL { folder.appending(path: id.api) }

    /// A file the instance has too. It can be downloaded again, and is too large to be in a
    /// backup of the device — which one that is still to send belongs in.
    private func took(_ id: UUID) {
        here.insert(id)
        var values = URLResourceValues(), url = place(id)
        values.isExcludedFromBackup = true
        try? url.setResourceValues(values)
    }

    // MARK: Reading

    /// A stored file that is on this device.
    func file(_ id: UUID) -> URL? {
        let id = became[id] ?? id
        return here.contains(id) ? place(id) : nil
    }

    func changes(in vaultId: UUID) -> [ArtChange] { changes.filter { $0.vaultId == vaultId }.sorted(by: ArtChange.order) }

    func projected(_ list: DocArtList, in vaultId: UUID, notes: [DocNote]) -> DocArtList {
        var list = list
        let there = Set(notes.map(\.id))
        list.art = ArtChanges.projected(list.art, changes(in: vaultId), user: userId).filter { there.contains($0.noteId) }
        return list
    }

    /// The originals still to come, and how much that is.
    func left(in vault: OfflineVault) -> (count: Int, bytes: Int64) {
        let left = originals(vault).filter { !here.contains($0.id) }
        return (left.count, left.reduce(0) { $0 + $1.size })
    }

    private func originals(_ vault: OfflineVault) -> [(id: UUID, title: String, size: Int64)] {
        guard vault.originals == true, vault.ready else { return [] }
        return (vault.base?.art?.art ?? []).map { ($0.current.fileId, $0.title, $0.current.size) }
    }

    private static func previews(_ list: DocArtList?) -> [UUID] {
        (list?.art ?? []).flatMap { [$0.current] + $0.conflicts }.compactMap(\.previewFileId)
    }

    /// How much more this device has room for.
    static var room: Int64? {
        try? URL.applicationSupportDirectory.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey]).volumeAvailableCapacityForImportantUsage
    }

    // MARK: With the rest of a download

    /// The pictures notes show, which a design doc isn't ready without.
    func fetchPreviews(_ list: DocArtList?) async throws {
        for id in Self.previews(list) where !here.contains(id) {
            do {
                try await api.bytes("api/files/\(id.api)").0.write(to: place(id), options: .atomic)
                took(id)
            } catch let error as APIError where error.isNotFound {
                // Replaced since; the next look has another.
            }
        }
    }

    /// Lets go of the files nothing here shows or sends any more.
    func tidy() {
        guard let vaults, unread == nil else { return }
        let kept = Set(vaults.vaults.flatMap { originals($0).map(\.id) + Self.previews($0.base?.art) }
            + changes.flatMap { [$0.fileId, $0.previewId, $0.storedFile, $0.storedPreview].compactMap(\.self) })
        for id in here.subtracting(kept) {
            if damaged, (try? place(id).resourceValues(forKeys: [.isExcludedFromBackupKey]).isExcludedFromBackup) != true { continue }
            try? FileManager.default.removeItem(at: place(id))
            here.remove(id)
        }
    }

    /// The design doc's download was removed.
    func forget(_ vaultId: UUID) {
        changes.removeAll { $0.vaultId == vaultId }
        tidy()
        wake()
    }

    // MARK: Changing

    /// Takes files in under ids of this device's own, for `work` to note what they are. They are the
    /// app's own copies, and are moved; where that note can't be kept they are put back, and it is as
    /// if nothing had been asked.
    private func keeping<T>(_ file: URL, _ preview: URL?, _ work: (UUID, UUID?) throws -> T) throws -> T {
        if unread != nil { read() }
        if let unread { throw unread }
        var moved: [(id: UUID, from: URL)] = []
        func take(_ file: URL) throws -> UUID {
            let id = UUID()
            try FileManager.default.moveItem(at: file, to: place(id))
            here.insert(id)
            moved.append((id, file))
            return id
        }
        do {
            return try work(try take(file), try preview.map(take))
        } catch {
            for (id, from) in moved where (try? FileManager.default.moveItem(at: place(id), to: from)) != nil { here.remove(id) }
            throw error
        }
    }

    private func enqueue(_ change: ArtChange) throws -> DocArt? {
        try keep(changes + [change])
        wake()
        vaults?.artChanged(change.vaultId)
        return vaults?.view(change.vaultId)?.art?.art.first { $0.path == change.path }
    }

    func add(_ file: URL, name: String, size: Int64, preview: URL?, to noteId: UUID, in vault: OfflineVault) throws -> DocArt? {
        let id = UUID(), title = ArtChanges.title(of: name)
        // The note embeds this before the instance has seen it, so it can't be a path that someone else takes meanwhile.
        let path = DocMarkdown.attachmentPath(noteId: noteId, name: "\(title.prefix(180))-\(id.compact.suffix(6)).art")
        return try keeping(file, preview) { fileId, previewId in
            try enqueue(ArtChange(id: id, vaultId: vault.id, projectId: vault.projectId, basis: nil, artId: UUID(), noteId: noteId, title: title,
                                  path: path, name: name, size: size, fileId: fileId, previewId: previewId, previewName: preview?.lastPathComponent))
        }
    }

    /// `kept` is the preview of the version before, where that stays.
    func replace(_ art: DocArt, with file: URL, name: String, size: Int64, preview: URL?, kept: UUID?, again: Bool = false,
                 shared: Bool = false, in vaultId: UUID, of projectId: UUID) throws -> DocArt? {
        let artId = became[art.id] ?? art.id, basis = became[art.current.id] ?? art.current.id
        return try keeping(file, preview) { fileId, previewId in
            let previewId = previewId ?? kept.map { became[$0] ?? $0 }
            // Saved again before the last save was sent: that one never has to be.
            if again, var last = changes(in: vaultId).last(where: { $0.artId == artId }), last.id == basis, last.basis != nil,
               last.upload == nil, last.storedFile == nil {
                last.fileId = fileId
                last.previewId = previewId
                last.previewName = preview?.lastPathComponent
                last.name = name
                last.size = size
                last.error = nil
                try keep(changes.map { $0.id == last.id ? last : $0 })
                tidy()
                wake()
                vaults?.artChanged(vaultId)
                return vaults?.view(vaultId)?.art?.art.first { $0.path == last.path }
            }
            var change = ArtChange(vaultId: vaultId, projectId: projectId, basis: basis, again: again ? true : nil, shared: shared ? true : nil,
                                   artId: artId, noteId: art.noteId, title: art.title, path: art.path, name: name, size: size, fileId: fileId,
                                   previewId: previewId, previewName: preview?.lastPathComponent)
            change.taken = TakenArts.all(scope).first { $0.art.id == artId }?.basis
            let made = try enqueue(change)
            TakenArts.wentOn(artId, to: change.id, scope)
            return made
        }
    }

    /// What the instance calls something this device had an id of its own for.
    func known(_ id: UUID) -> UUID { became[id] ?? id }

    /// What a replacement of `art`, as that was shown, names as what it was made from: that very
    /// version, or this person's own that is still to be sent. Not where the file was `taken` from
    /// another. That one isn't named itself: somebody may go back to it unseen, and what it says
    /// then is that nothing came between.
    func basis(of art: DocArt, taken: UUID?) -> UUID {
        let artId = known(art.id), shown = known(art.current.id)
        if let waiting = changes.filter({ $0.artId == artId }).max(by: { ArtChange.order($0, $1) }) { return waiting.id }
        return ArtChanges.basis(shown: shown, taken: taken.map(known), replaced)
    }

    /// Whether something about this art is still to send, without which the instance can't be asked about it.
    func isWaiting(_ artId: UUID) -> Bool { changes.contains { $0.artId == artId && $0.basis == nil } }

    func retry(_ id: UUID) {
        edit(id) {
            $0.error = nil
            $0.upload = nil
            $0.storedFile = nil
            $0.storedPreview = nil
        }
        wake()
    }

    func discard(_ id: UUID) {
        guard var change = changes.first(where: { $0.id == id }) else { return }
        // Something was taken out while this was the current one. What counts is what the person saw then,
        // whichever version they took (`TakenArt.basis`): without this, that is what it was made from.
        if TakenArts.all(scope).contains(where: { $0.art.current.id == id }) { change.taken = change.basis }
        if let upload = change.upload, change.storedFile == nil {
            let courier = theCourier()
            if transfer?.upload == upload { transfer = nil }
            Task { [api] in
                await courier.drop { if case .piece(upload, _) = $0 { true } else { false } }
                await api.abandonUpload(upload)
            }
        }
        changes = ArtChanges.discarding(change, from: changes)
        // The file taken out is what it was before this again.
        if let taken = change.taken { TakenArts.settled(change.id, as: change.storedFile == nil ? taken : DocArt.elsewhere, scope) }
        tidy()
        vaults?.artChanged(change.vaultId)
        wake()
    }

    private func edit(_ id: UUID, _ change: (inout ArtChange) -> Void) {
        if let index = changes.firstIndex(where: { $0.id == id }) { change(&changes[index]) }
    }

    // MARK: Carrying

    private func theCourier() -> ArtCourier {
        if let courier { return courier }
        let made = ArtCourier.of(scope, folder: folder)
        made.listen { [weak self] in self?.heard($0) }
        courier = made
        return made
    }

    func stop() {
        stopped = true
        running?.cancel()
        courier?.listen(nil)
        // Whoever takes over is told of the rest, and nobody has to wait for it here.
        courier?.stopWaiting()
    }

    /// The system started the app for what the courier brought: sees to all that is left to do
    /// about it. `arriving` where the courier has yet to say all of what that is.
    func catchUp(arriving: Bool) async {
        let courier = theCourier()
        if arriving {
            // It may have been said before this was asked, and there is half a minute for all of it.
            let limit = Task { try await Task.sleep(for: .seconds(8)); courier.stopWaiting() }
            await courier.caughtUp()
            limit.cancel()
        }
        wake()
        while let running { await running.value }
    }

    func stopCatchingUp() {
        courier?.stopWaiting()
        running?.cancel()
    }

    /// Looks for something to carry. Asked while it is looking, it looks once more.
    func wake() {
        guard !stopped, !(changes.isEmpty && unread == nil && courier == nil && (vaults?.vaults.allSatisfy { left(in: $0).count == 0 } ?? true)) else { return }
        again = true
        guard running == nil else { return }
        running = Task { [weak self] in
            let awake = Awake()
            defer { awake.end() }
            while let self, self.again, !self.stopped, !Task.isCancelled {
                self.again = false
                await self.look()
            }
            self?.running = nil
        }
    }

    /// Stops what is on its way of anything that stays here for now.
    func holdBack() {
        guard changes.contains(where: { $0.upload != nil && isKept($0) }) else { return }
        Task { await dropKept() }
    }

    private func dropKept() async {
        let kept = Set(changes.filter(isKept).compactMap(\.upload))
        guard !kept.isEmpty else { return }
        // Nothing more is heard of those. Another on its way says so itself.
        if let upload = transfer?.upload, kept.contains(upload) { transfer = nil }
        await theCourier().drop { if case .piece(let upload, _) = $0 { kept.contains(upload) } else { false } }
    }

    private func look() async {
        let courier = theCourier()
        await dropKept()
        let underway = await courier.underway()
        guard !stopped, let vaults else { return }
        // An upload with no piece left on its way isn't moving, whatever is being fetched meanwhile.
        let moving = underway.contains { if case .piece(let upload, _) = $0 { upload == transfer?.upload } else { transfer?.sending != true } }
        if !moving { transfer = nil }
        if unread != nil { read() }

        for change in ArtChanges.sendable(changes) {
            let vault = vaults.vault(change.vaultId)
            // A download that never got through has nothing to say about what may be sent.
            guard vault.flatMap({ $0.ready ? !$0.unavailable && $0.canWrite : nil }) ?? (change.shared == true),
                  !isKept(change),
                  // The note has to be there before its art can be, and so does the design doc.
                  !vaults.awaitsCreation(change.noteId), !vaults.awaitsCreation(change.vaultId),
                  (waits[change.id] ?? .distantPast) < .now else { continue }
            do {
                // On its way piece by piece, or done and on to the next.
                if try await send(change, courier, underway) { again = true }
            } catch is ConnectionError {
                return
            } catch let error as APIError where OfflineVaults.refusals.contains(error.status) {
                guard !stopped else { return }
                edit(change.id) { $0.error = error.errorDescription ?? "The instance refused this file." }
                vaults.artChanged(change.vaultId)
            } catch {
                guard !stopped, !Task.isCancelled else { return }
                waits[change.id] = .now + 30
                problem = error.localizedDescription
            }
            break
        }

        guard !stopped else { return }
        let wanted = vaults.vaults.filter { !$0.unavailable }.flatMap { originals($0) }.filter { !here.contains($0.id) }
        let ids = Set(wanted.map(\.id))
        await courier.drop { if case .fetch(let id) = $0 { !ids.contains(id) } else { false } }
        var room = Self.room ?? .max, short = false
        for file in wanted where !underway.contains(.fetch(file.id)) && (waits[file.id] ?? .distantPast) < .now {
            // Some is left for everything else on the device.
            guard file.size + 200_000_000 < room else {
                short = true
                continue
            }
            room -= file.size
            guard var request = try? api.request("GET", "api/files/\(file.id.api)") else { continue }
            request.setValue("*/*", forHTTPHeaderField: "Accept")
            courier.fetch(file.id, request)
        }
        if short {
            problem = "This device has no room for all of the original art files."
        } else if !changes.contains(where: { (waits[$0.id] ?? .distantPast) > .now }) {
            problem = nil
        }
    }

    /// Whether it stays on this device for now, for a design doc that is closed to this person.
    /// `SharedArtList` says so of it, and lets them discard it, so none of it is sent meanwhile.
    private func isKept(_ change: ArtChange) -> Bool { change.shared == true && vaults?.refuses(change.vaultId) == true }

    /// Takes a change as far as it goes now. True once it is done with.
    private func send(_ change: ArtChange, _ courier: ArtCourier, _ underway: Set<ArtErrand>) async throws -> Bool {
        var change = change
        if change.storedFile == nil {
            guard let file = file(change.fileId) else {
                edit(change.id) { $0.error = "The file is no longer on this device." }
                vaults?.artChanged(change.vaultId)
                return true
            }
            var found: FileUpload?
            if let id = change.upload {
                do {
                    found = try await api.send("GET", "api/files/uploads/\(id.api)")
                } catch let error as APIError where error.isNotFound {}
            }
            let upload: FileUpload
            if let found {
                upload = found
            } else {
                upload = try await api.send("POST", "api/files/uploads", body: NewUpload(projectId: change.projectId, name: change.name, size: change.size))
                guard changes.contains(where: { $0.id == change.id && $0.fileId == change.fileId }) else {
                    // Saved over, or discarded, while that was asked.
                    await api.abandonUpload(upload.id)
                    return true
                }
                edit(change.id) { $0.upload = upload.id }
            }
            guard !stopped else { return false }
            // Closed while that was asked. The next look leaves it be, and goes on to another.
            guard !isKept(change) else { return true }
            if !upload.missing.isEmpty {
                arrived = Dictionary(uniqueKeysWithValues: upload.held.map {
                    (.piece(upload: upload.id, number: $0.number), Int64(upload.range($0.number).count))
                })
                // Each piece is a file of its own while it is on its way. Without room for the
                // whole file twice they go a few at a time, which only goes on while the app runs.
                let waiting = upload.missing.sorted().filter { !underway.contains(.piece(upload: upload.id, number: $0)) }
                let roomy = (Self.room ?? .max) > upload.size + 500_000_000
                for number in roomy ? waiting[...] : waiting.prefix(3) {
                    let part = try await FilePieces.read(file, upload.range(number))
                    guard !stopped, !isKept(change) else { return !stopped }
                    var request = try api.request("PUT", "api/files/uploads/\(upload.id.api)/pieces/\(number)")
                    request.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
                    try courier.send(part, of: upload.id, number, request)
                }
                if transfer?.sending != true { transfer = Transfer(title: change.title, upload: upload.id, share: share(of: change)) }
                return false
            }
            // The instance's own account of what arrived, which has to be this very file.
            guard try await FilePieces.match(file, upload) else {
                edit(change.id) { $0.upload = nil }
                throw FileTransferError(errorDescription: "The file was damaged on its way.")
            }
            guard !isKept(change) else { return true }
            let hashes = upload.held.sorted { $0.number < $1.number }.map(\.sha256)
            let stored: StoredFile = try await api.send("POST", "api/files/uploads/\(upload.id.api)/complete", body: ["pieces": hashes])
            guard !stopped else { return false }
            change.storedFile = stored.id
            edit(change.id) { $0.storedFile = stored.id }
        }
        if let preview = change.previewId, change.storedPreview == nil, let name = change.previewName, let file = file(preview) {
            guard !isKept(change) else { return true }
            let stored = try await api.store(file, name: name, projectId: change.projectId, extensionId: "design-docs")
            guard !stopped else { return false }
            change.storedPreview = stored.id
            edit(change.id) { $0.storedPreview = stored.id }
        }
        guard let stored = change.storedFile, changes.contains(where: { $0.id == change.id }), !isKept(change) else { return true }
        let preview = change.storedPreview ?? change.previewId
        let art = if let basis = change.basis {
            try await api.replaceDocArt(change.projectId, change.vaultId, change.artId, file: stored, preview: preview, basis: basis,
                                       again: change.again == true)
        } else {
            try await api.addDocArt(change.projectId, change.vaultId, noteId: change.noteId, file: stored, preview: preview, path: change.path)
        }
        guard !stopped else { return false }
        settle(change, as: art)
        return true
    }

    private func settle(_ change: ArtChange, as art: DocArt) {
        // The files go on under the ids the instance gave them, without being fetched.
        for (local, stored) in [(change.fileId, change.storedFile), (change.previewId, change.storedPreview)] {
            guard let local, let stored, local != stored, here.contains(local) else { continue }
            try? FileManager.default.removeItem(at: place(stored))
            guard (try? FileManager.default.moveItem(at: place(local), to: place(stored))) != nil else { continue }
            here.remove(local)
            took(stored)
            became[local] = stored
        }
        let mine = art.version(of: change.storedFile), version = mine?.id ?? DocArt.elsewhere
        became[change.artId] = art.id
        became[change.id] = version
        if let basis = change.basis, mine?.id == art.current.id { replaced[basis] = version }
        TakenArts.settled(change.id, as: version, scope)
        settled?(change, art, version)
        if change.shared == true { delivered?(art, art.conflicts.contains { $0.id == mine?.id }) }
        vaults?.learned(art, in: change.vaultId)
        changes = ArtChanges.settled(change, as: art, in: changes)
        transfer = nil
        tidy()
        vaults?.artChanged(change.vaultId)
    }

    /// How much of it has arrived, once it is on its way.
    func sent(of change: ArtChange) -> Double? {
        _ = transfer
        return change.storedFile != nil ? 1 : change.upload == nil ? nil : share(of: change)
    }

    private func share(of change: ArtChange) -> Double {
        guard let upload = change.upload else { return 0 }
        let bytes = arrived.reduce(Int64(0)) { if case .piece(upload, _) = $1.key { $0 + $1.value } else { $0 } }
        return min(1, Double(bytes) / Double(max(1, change.size)))
    }

    func heard(_ news: ArtCourier.News) {
        guard !stopped else { return }
        switch news {
        case .moved(.fetch(let id), let bytes):
            // What is being sent is the more pressing to hear about.
            guard transfer?.sending != true, let vaults else { return }
            guard let file = vaults.vaults.lazy.flatMap({ self.originals($0) }).first(where: { $0.id == id }) else { return }
            transfer = Transfer(title: file.title, share: min(1, Double(bytes) / Double(max(1, file.size))))
        case .moved(let errand, let bytes):
            arrived[errand] = bytes
            showSending(errand)
        case .arrived(.fetch(let id)):
            took(id)
            transfer = nil
            wake()
        case .arrived(let errand):
            showSending(errand)
            wakeWhenLanded()
        case .refused(.fetch(let id), let status):
            // Gone: the next look at the design doc says what to fetch instead.
            waits[id] = .now + (status == 404 ? 300 : 30)
        case .refused, .failed(.piece):
            wakeWhenLanded(after: .seconds(10))
        case .failed(.fetch(let id)):
            waits[id] = .now + 5
        }
    }

    private func showSending(_ errand: ArtErrand) {
        guard case .piece(let upload, _) = errand, let change = changes.first(where: { $0.upload == upload }),
              // Said before it was held back, and heard after.
              !isKept(change) else { return }
        transfer = Transfer(title: change.title, upload: upload, share: share(of: change))
    }

    /// The next step with an upload is only worth asking about once no piece of it is on its way.
    private func wakeWhenLanded(after pause: Duration = .zero) {
        Task {
            try? await Task.sleep(for: pause)
            let flying = await theCourier().underway().contains { if case .piece = $0 { true } else { false } }
            if !flying { wake() }
        }
    }
}
