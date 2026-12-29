#if os(macOS)
import AppKit
import CryptoKit
import SwiftUI
import UniformTypeIdentifiers

// Concept art open in an app of the person's own. The file goes into a folder they chose, is
// opened in the app they chose for its type, and is watched: every save there becomes the art's
// version here, whatever page Solo is on by then. The Windows and Linux app does the same through
// its shell (js/media/edit.js and Solo.Desktop's main/edit-files.js).

/// An upload as it was sent, for as long as the instance hasn't said what became of it.
nonisolated struct ArtAttempt: Codable, Equatable, Sendable {
    var file: UUID
    var preview: UUID?
    var basis: UUID
    var again: Bool

    /// Whether the instance itself said no. Anything else, an answer nobody can read among them,
    /// leaves open what it did with the file.
    static func isRejected(_ error: any Error) -> Bool {
        guard let error = error as? APIError else { return false }
        return (400..<500).contains(error.status) && ![408, 429].contains(error.status)
    }
}

/// A working copy of one artwork, and what is known of it.
nonisolated struct ArtEdit: Codable, Identifiable, Sendable {
    var id = UUID()
    var projectId: UUID
    var vaultId: UUID
    var artId: UUID
    var noteId: UUID
    var title: String
    /// The version it was opened from, or that its last save became.
    var basis: UUID
    /// Its folder in the one that was chosen, and the file in that.
    var folder: String
    var name: String
    /// The SHA-256 of what the instance has.
    var sent: String
    /// When the version its saves go on being was first made. Nil until something was saved.
    var since: Date?
    /// Whether that stands beside someone else's, still to be chosen between.
    var beside = false
    var touched = Date()
    /// The last upload, until its answer comes. What the next save is made from isn't known before that.
    var trying: ArtAttempt?
    /// Files the app saved beside it that aren't it.
    var ignored: [String] = []

    /// How long saves go on being one version. The instance has a say in this too (`ArtController.SameSitting`).
    static let sitting: TimeInterval = 10 * 60
    /// A copy nobody has changed since it was last sent is only taking up room.
    static let keep: TimeInterval = 7 * 24 * 60 * 60

    /// Whether another save takes the place of the last one.
    func goesOn(_ now: Date = .now) -> Bool { since.map { beside || now.timeIntervalSince($0) < Self.sitting } ?? false }

    /// The instance has what had this hash, as `version`.
    mutating func saved(_ hash: String, as version: UUID, beside other: Bool, now: Date = .now) {
        sent = hash
        wentOn(to: version, beside: other, now: now)
    }

    private mutating func wentOn(to version: UUID, beside other: Bool, now: Date) {
        if !goesOn(now) || beside { since = now }
        basis = version
        beside = other
        touched = now
        trying = nil
    }

    /// What became of the upload nobody heard the answer to: `answer` is the art after it was
    /// asked about once more, or nil where that can't be told.
    mutating func heard(_ answer: DocArt?, now: Date = .now) {
        guard let trying else { return }
        // Out of sight already, someone else's is there, which may be the one this was made from.
        let mine = answer?.version(of: trying.file)
        wentOn(to: mine?.id ?? DocArt.elsewhere, beside: answer?.conflicts.contains { $0.id == mine?.id } ?? false, now: now)
        if let answer { (artId, title) = (answer.id, answer.title) }
    }

    /// Asks about it by sending it again: the instance knows a file it has, and takes one it
    /// hasn't as what it was. Nil when the file is gone from there, which says nothing.
    static func ask(_ trying: ArtAttempt, _ send: (ArtAttempt) async throws -> DocArt) async throws -> DocArt? {
        do {
            return try await send(trying)
        } catch let error as APIError where error.status == 400 {
            return nil
        }
    }
}

nonisolated enum ArtApps {
    /// Opening a file runs whatever is set to open it, and these names come from other people:
    /// art, and what most art apps can also save as, and nothing else.
    static let types = NoteFileUses.layered.union(["png", "jpg", "jpeg", "webp", "heic"])

    private static let key = "solo.art.apps"

    /// The app chosen for a type before, if it is still there.
    static func chosen(for type: String) -> URL? {
        guard let path = UserDefaults.standard.dictionary(forKey: key)?[type] as? String, FileManager.default.fileExists(atPath: path) else { return nil }
        return URL(filePath: path, directoryHint: .isDirectory)
    }

    static func choose(_ app: URL, for type: String) {
        var chosen = UserDefaults.standard.dictionary(forKey: key) ?? [:]
        chosen[type] = app.path
        UserDefaults.standard.set(chosen, forKey: key)
    }

    /// The apps that say they open a type, in the system's order but for its own: Preview and
    /// the like open a layered file without being anything to go on with it in.
    static func all(for type: String) -> [URL] {
        guard let type = UTType(filenameExtension: type) else { return [] }
        return offered(NSWorkspace.shared.urlsForApplications(toOpen: type).map { ($0, Bundle(url: $0)?.bundleIdentifier ?? $0.path) },
                       besides: Bundle.main.bundleIdentifier)
    }

    static func offered(_ apps: [(url: URL, id: String)], besides own: String?) -> [URL] {
        var seen = Set<String>()
        let others = apps.filter { $0.id != own && seen.insert($0.id).inserted }
        let system = { (id: String) in id.hasPrefix("com.apple.") }
        return (others.filter { !system($0.id) } + others.filter { system($0.id) }).map(\.url)
    }

    static func name(_ app: URL) -> String { app.deletingPathExtension().lastPathComponent }

    /// A title someone gave, as a name for a file or a folder.
    static func safe(_ name: String) -> String {
        let made = String(name.map { "/:\\".contains($0) || $0.unicodeScalars.contains(where: CharacterSet.controlCharacters.contains) ? "-" : $0 }
            .drop { $0 == "." || $0.isWhitespace }).trimmingCharacters(in: .whitespaces)
        return made.isEmpty ? "Concept art" : made
    }
}

/// The folder working copies are kept in. The app lives in a sandbox: another app can't be
/// counted on to save into that, so the folder is one the person chose, and access to it is kept
/// from one launch to the next. One for the app, whatever instances it shows.
enum ArtWorkplace {
    private static let key = "solo.art.folder"
    private static var opened: URL?

    /// Nil when none was chosen, or it can't be reached: its disk is away, or it is gone. That
    /// says nothing of what is in it.
    static var folder: URL? {
        if let opened, (try? opened.checkResourceIsReachable()) == true { return opened }
        guard let bookmark = UserDefaults.standard.data(forKey: key) else { return nil }
        var stale = false
        guard let url = try? URL(resolvingBookmarkData: bookmark, options: .withSecurityScope, relativeTo: nil, bookmarkDataIsStale: &stale),
              url.startAccessingSecurityScopedResource() || FileManager.default.isWritableFile(atPath: url.path),
              (try? url.checkResourceIsReachable()) == true else { return nil }
        if stale { try? remember(url) }
        opened = url
        return url
    }

    static func choose(_ picked: URL) throws {
        _ = picked.startAccessingSecurityScopedResource()
        try remember(picked)
        opened = picked
    }

    private static func remember(_ url: URL) throws {
        UserDefaults.standard.set(try url.bookmarkData(options: .withSecurityScope, includingResourceValuesForKeys: nil, relativeTo: nil), forKey: key)
    }
}

/// Every working copy of one person's on one instance.
@Observable
final class ArtEditing {
    /// Something to say or ask about one of them, in the corner of the window.
    struct Row: Identifiable, Equatable {
        enum State: Equatable {
            case changed
            case beside(String)
            case reading
            case sending(Double)
            case finishing
            case failed(String)
        }

        var id: UUID
        var title: String
        var state: State
    }

    private(set) var rows: [Row] = []
    private(set) var edits: [ArtEdit] = [] {
        didSet { try? JSONEncoder().encode(edits).write(to: record, options: .atomic) }
    }

    @ObservationIgnored private weak var session: Session?
    @ObservationIgnored private let record: URL
    @ObservationIgnored private let settle: Duration
    @ObservationIgnored private var watch: FolderWatch?
    /// How each file was when it was last looked at.
    @ObservationIgnored private var looked: [UUID: Stamp] = [:]
    @ObservationIgnored private var stirred: [UUID: Task<Void, Never>] = [:]
    @ObservationIgnored private var saves: [UUID: Task<Void, Never>] = [:]
    /// Put back to what the instance had while a save was on its way: no change then, and one once that arrives.
    @ObservationIgnored private var undone: Set<UUID> = []
    @ObservationIgnored private var again: [UUID: CheckedContinuation<Bool, Never>] = [:]
    /// Those whose picture staying as it was has been explained.
    @ObservationIgnored private var told: Set<UUID> = []

    private struct Stamp: Equatable {
        var size: Int
        var changed: Date
        var file: UInt64
    }

    init(session: Session, scope: String, settle: Duration = .milliseconds(1200)) {
        self.session = session
        self.settle = settle
        let folder = URL.applicationSupportDirectory.appending(path: "ArtEdits", directoryHint: .isDirectory)
        try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        record = folder.appending(path: "\(scope).json")
        edits = (try? Data(contentsOf: record)).flatMap { try? JSONDecoder().decode([ArtEdit].self, from: $0) } ?? []
        session.docsOffline.art.settled = { [weak self] change, art, version in self?.settled(change, art, version) }
    }

    /// Finds what was changed while Solo was closed, and goes on watching.
    func start() async {
        await sweep()
        watchFolder()
        for edit in edits { await look(edit.id, asking: true) }
    }

    func stop() {
        watch = nil
        for task in stirred.values { task.cancel() }
        for id in saves.keys { cancelSave(id) }
        rows = []
    }

    private func edit(_ id: UUID) -> ArtEdit? { edits.first { $0.id == id } }

    private func change(_ id: UUID, _ change: (inout ArtEdit) -> Void) {
        if let index = edits.firstIndex(where: { $0.id == id }) { change(&edits[index]) }
    }

    private func place(_ edit: ArtEdit) -> URL? {
        ArtWorkplace.folder?.appending(path: edit.folder, directoryHint: .isDirectory).appending(path: edit.name)
    }

    // MARK: Opening

    /// Whether there is a copy of this art with changes the instance hasn't got.
    func holdsChanges(_ art: DocArt) async -> Bool {
        guard let edit = edits.first(where: { known($0.artId) == art.id }), let file = place(edit), let hash = try? await Self.hash(file) else { return false }
        return hash != edit.sent
    }

    /// Opens the art's file in `app`. A copy that is there already is gone on with, unless the
    /// note has moved on and the copy holds nothing that would be lost; `fresh` gives it up anyway.
    func open(_ art: DocArt, projectId: UUID, vaultId: UUID, in app: URL, fresh: Bool, progress: @escaping @MainActor (Double) -> Void) async throws {
        guard let session, ArtApps.types.contains(art.current.type) else {
            throw FileTransferError(errorDescription: "Solo can\u{2019}t open this type of file in another app.")
        }
        guard let root = ArtWorkplace.folder else { throw FileTransferError(errorDescription: "The folder for artwork can\u{2019}t be reached.") }
        if let edit = edits.first(where: { known($0.artId) == art.id }) {
            if let file = place(edit), let hash = try? await Self.hash(file) {
                if !fresh, hash != edit.sent || known(edit.basis) == art.current.id {
                    return try await open(file, in: app)
                }
                cancelSave(edit.id)
                removeFile(of: edit)
            }
            rows.removeAll { $0.id == edit.id }
            edits.removeAll { $0.id == edit.id }
        }

        let name = ArtApps.safe(art.fileName), folder = try Self.newFolder(ArtApps.safe(art.title), in: root)
        let file = folder.appending(path: name)
        do {
            if let here = session.docsOffline.art.file(art.current.fileId) {
                try await Self.copy(here, to: file)
            } else {
                let came = try await session.api.storedFile(art.current.fileId, progress: progress)
                defer { try? FileManager.default.removeItem(at: came) }
                try await Self.copy(came, to: file)
            }
            try Task.checkCancellation()
            let edit = ArtEdit(projectId: projectId, vaultId: vaultId, artId: art.id, noteId: art.noteId, title: art.title, basis: art.current.id,
                               folder: folder.lastPathComponent, name: name, sent: try await Self.hash(file))
            looked[edit.id] = Self.stamp(file)
            edits.append(edit)
        } catch {
            try? FileManager.default.removeItem(at: folder)
            throw error
        }
        watchFolder()
        try await open(file, in: app)
    }

    private func open(_ file: URL, in app: URL) async throws {
        _ = try await NSWorkspace.shared.open([file], withApplicationAt: app, configuration: NSWorkspace.OpenConfiguration())
    }

    /// What this device called something the instance has a name for by now.
    private func known(_ id: UUID) -> UUID { session?.docsOffline.art.known(id) ?? id }

    // MARK: Watching

    private func watchFolder() {
        guard let folder = ArtWorkplace.folder, !edits.isEmpty else {
            watch = nil
            return
        }
        guard watch?.folder != folder else { return }
        // The folder and not the files: many apps save by writing a new file and putting it in the old one's place.
        watch = FolderWatch(folder) { [weak self] paths in
            guard let self else { return }
            for edit in edits where paths.contains(where: { $0.contains("/\(edit.folder)/") || $0.hasSuffix("/\(edit.folder)") }) { stir(edit.id) }
        }
    }

    /// Looks once it has been quiet for a moment. A large file is written over many seconds, with pauses.
    private func stir(_ id: UUID) {
        stirred[id]?.cancel()
        stirred[id] = Task { [weak self, settle] in
            try? await Task.sleep(for: settle)
            if !Task.isCancelled { await self?.look(id) }
        }
    }

    /// Compares every file with what was sent: for what a watch missed, when the app comes forward.
    func lookAgain() {
        watchFolder()
        for edit in edits { stir(edit.id) }
    }

    /// `asking` for what was changed while nobody was looking. It may be days old, so it isn't sent by itself.
    private func look(_ id: UUID, asking: Bool = false) async {
        guard let before = edit(id), let file = place(before) else { return }
        lookBeside(before, file.deletingLastPathComponent())
        // In the middle of being put in the old one's place, or deleted: the folder says when it is back.
        guard let now = Self.stamp(file), now.size > 0, now != looked[id] else { return }
        guard let copy = try? await ArtFiles.copy(file), let hash = try? await Self.hash(copy), Self.stamp(file) == now else {
            // Still being written.
            return stir(id)
        }
        let folder = copy.deletingLastPathComponent()
        // As it is by now: an upload may have finished while this was read, and what is a change goes by that.
        guard let edit = edit(id), edit.name == before.name else {
            try? FileManager.default.removeItem(at: folder)
            return
        }
        looked[id] = now
        if hash == edit.sent {
            try? FileManager.default.removeItem(at: folder)
            if saves[id] != nil { undone.insert(id) }
            if row(id)?.state == .changed { rows.removeAll { $0.id == id } }
        } else if asking {
            try? FileManager.default.removeItem(at: folder)
            show(id, .changed)
        } else {
            save(id, copy, hash)
        }
    }

    /// Some apps open a format and can only save their own, next to it.
    private func lookBeside(_ edit: ArtEdit, _ folder: URL) {
        let names = (try? FileManager.default.contentsOfDirectory(atPath: folder.path)) ?? []
        guard row(edit.id) == nil, let other = names.sorted().first(where: { name in
            name != edit.name && !name.hasPrefix(".") && !edit.ignored.contains(name) && NoteFileUses.layered.contains((name as NSString).pathExtension.lowercased())
                && (Self.stamp(folder.appending(path: name))?.size ?? 0) > 0
        }) else { return }
        show(edit.id, .beside(other))
    }

    // MARK: What a person answers

    func answer(_ row: Row, _ yes: Bool) {
        switch row.state {
        case .changed:
            rows.removeAll { $0.id == row.id }
            if yes {
                looked[row.id] = nil
                Task { await look(row.id) }
            }
        case .beside(let other):
            rows.removeAll { $0.id == row.id }
            change(row.id) {
                $0.ignored.append(yes ? $0.name : other)
                if yes { $0.name = other }
            }
            if yes { looked[row.id] = nil }
            Task { await look(row.id) }
        case .failed:
            again.removeValue(forKey: row.id)?.resume(returning: yes)
        default:
            break
        }
    }

    private func row(_ id: UUID) -> Row? { rows.first { $0.id == id } }

    private func show(_ id: UUID, _ state: Row.State) {
        guard let edit = edit(id) else { return }
        if let index = rows.firstIndex(where: { $0.id == id }) {
            rows[index].state = state
        } else {
            rows.append(Row(id: id, title: edit.title, state: state))
        }
    }

    // MARK: Sending

    private func cancelSave(_ id: UUID) {
        saves[id]?.cancel()
        again.removeValue(forKey: id)?.resume(returning: false)
    }

    /// One upload at a time for each file. A save during one makes that one pointless, and takes its place.
    private func save(_ id: UUID, _ copy: URL, _ hash: String) {
        let before = saves[id]
        cancelSave(id)
        saves[id] = Task { [weak self] in
            await before?.value
            if let self, !Task.isCancelled {
                let awake = Awake()
                await send(id, copy, hash)
                awake.end()
                if !Task.isCancelled {
                    rows.removeAll { $0.id == id }
                    saves[id] = nil
                    if undone.remove(id) != nil {
                        looked[id] = nil
                        stir(id)
                    }
                    // Something else may have been waiting for the place.
                    if let edit = edit(id), let file = place(edit) { lookBeside(edit, file.deletingLastPathComponent()) }
                }
            }
            try? FileManager.default.removeItem(at: copy.deletingLastPathComponent())
        }
    }

    private func send(_ id: UUID, _ copy: URL, _ hash: String) async {
        show(id, .reading)
        var begun: [URL: UUID] = [:], stored: [URL: UUID] = [:], posting = false, unheard = false
        let preview: URL? = if let made = await ArtPreview.make(from: copy) {
            try? await ArtFiles.write(made, as: made.first == 0xFF ? "preview.jpg" : "preview.png")
        } else { nil }
        defer {
            if let preview { try? FileManager.default.removeItem(at: preview.deletingLastPathComponent()) }
            if let session { for upload in begun.values { Task { await session.api.abandonUpload(upload) } } }
        }

        while let session, var edit = edit(id), !Task.isCancelled {
            let (projectId, vaultId) = (edit.projectId, edit.vaultId)
            func post(_ attempt: ArtAttempt, to art: UUID) async throws -> DocArt {
                try await session.api.replaceDocArt(projectId, vaultId, art, file: attempt.file, preview: attempt.preview, basis: attempt.basis, again: attempt.again)
            }
            func store(_ url: URL, _ name: String, _ progress: @escaping @MainActor (Double) -> Void) async throws -> UUID {
                if let id = stored[url] { return id }
                let made = try await session.api.store(url, name: name, projectId: projectId, extensionId: "design-docs", resuming: begun[url],
                                                       started: { begun[url] = $0 }, progress: progress)
                begun[url] = nil
                stored[url] = made.id
                return made.id
            }
            do {
                let artId = known(edit.artId)
                let kept = session.docsOffline.vault(edit.vaultId)?.ready == true
                let list = if kept { session.docsOffline.view(edit.vaultId)?.art?.art ?? [] } else {
                    try await session.api.docArt(edit.projectId, edit.vaultId).art
                }
                guard var art = list.first(where: { $0.id == artId }) else {
                    throw FileTransferError(errorDescription: "This concept art was deleted. Your file is still in \u{201C}\(edit.folder)\u{201D} in your artwork folder.")
                }
                if let trying = edit.trying, trying.file != stored[copy] {
                    // What this device keeps for itself first can't ask.
                    let answer = kept ? nil : try await ArtEdit.ask(trying) { try await post($0, to: artId) }, before = edit.beside
                    change(id) { $0.heard(answer) }
                    edit.heard(answer)
                    if let answer { art = answer }
                    if edit.beside, !before { warnOfTwo(edit.title) }
                    try Task.checkCancellation()
                }
                let basis = known(edit.basis), goesOn = edit.goesOn()
                // Asking for a picture at every save would be unbearable, so the one there is stays.
                let old = (([art.current] + art.conflicts).first { $0.id == basis } ?? art.current).previewFileId
                let made: DocArt, version: UUID, beside: Bool
                if kept {
                    art.current.id = basis
                    let size = try Int64(copy.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0)
                    // Both are taken from where they are.
                    let file = try await ArtFiles.copy(copy, as: edit.name), picture = try await preview.asyncCopy()
                    defer { for url in [file, picture] { url.map { try? FileManager.default.removeItem(at: $0.deletingLastPathComponent()) } } }
                    guard let taken = try session.docsOffline.keepArt(file, name: edit.name, size: size, preview: picture, kept: old, to: edit.noteId,
                                                                      replacing: art, again: goesOn, in: edit.vaultId) else { return }
                    (made, version, beside) = (taken, taken.current.id, edit.beside)
                } else {
                    show(id, .sending(0))
                    let source = try await store(copy, edit.name) { [weak self] share in
                        if case .sending(let before) = self?.row(id)?.state, share > before { self?.show(id, .sending(share)) }
                    }
                    show(id, .finishing)
                    let picture = if let preview { try await store(preview, preview.lastPathComponent) { _ in } } else { old }
                    try Task.checkCancellation()
                    let attempt = edit.trying ?? ArtAttempt(file: source, preview: picture, basis: basis, again: goesOn)
                    change(id) { $0.trying = attempt }
                    posting = true
                    made = try await post(attempt, to: artId)
                    posting = false
                    let mine = made.version(of: source)
                    // Out of sight already, someone else's is there, which may be the one this was made from.
                    (version, beside) = (mine?.id ?? DocArt.elsewhere, made.conflicts.contains { $0.id == mine?.id })
                }
                change(id) {
                    $0.saved(hash, as: version, beside: beside)
                    $0.artId = made.id
                    $0.title = made.title
                }
                if beside, !edit.beside {
                    warnOfTwo(made.title)
                } else if preview == nil, old != nil, told.insert(id).inserted {
                    session.toasts.show("\u{201C}\(made.title)\u{201D} is saved. Its picture in the note stays as it was, because Solo can\u{2019}t read one "
                        + "from this type of file.", .info)
                }
                return
            } catch {
                let rejected = ArtAttempt.isRejected(error)
                // Rejected the first time it was sent, nothing came of it. Rejected only after an answer was lost, something may have.
                if posting, rejected, !unheard { change(id) { $0.trying = nil } }
                guard !Task.isCancelled else { return }
                // The art app is in front, not Solo: what may pass by itself is tried again without being told to.
                let refused = switch error {
                case is APIError: rejected
                case is ConnectionError: false
                default: true
                }
                unheard = !rejected && (posting || unheard)
                posting = false
                if refused { stored = [:] }
                show(id, .failed(error.localizedDescription))
                let retry = refused ? nil : Task { [weak self] in
                    try? await Task.sleep(for: .seconds(30))
                    if !Task.isCancelled { self?.again.removeValue(forKey: id)?.resume(returning: true) }
                }
                let goOn = await withCheckedContinuation { again[id] = $0 }
                retry?.cancel()
                guard goOn else { return }
                show(id, .reading)
            }
        }
    }

    private func warnOfTwo(_ title: String) {
        session?.toasts.show("Someone else replaced \u{201C}\(title)\u{201D} while you were working on it. Both versions are kept. Open it to choose one.", .warning)
    }

    /// A save kept on this device was sent, and has an id of the instance's from here on.
    private func settled(_ change: ArtChange, _ art: DocArt, _ version: UUID) {
        for edit in edits where edit.basis == change.id || edit.artId == change.artId {
            self.change(edit.id) {
                $0.artId = art.id
                guard $0.basis == change.id else { return }
                $0.basis = version
                $0.beside = art.conflicts.contains { $0.id == version }
            }
        }
    }

    // MARK: Tidying

    /// Takes away copies nobody has touched for a while. Only the file that was put there, and
    /// only when it is what the instance has: whatever else is in the folder is the artist's.
    private func sweep() async {
        guard ArtWorkplace.folder != nil else { return }
        for edit in edits where Date.now.timeIntervalSince(edit.touched) > ArtEdit.keep {
            guard let file = place(edit) else { return }
            if FileManager.default.fileExists(atPath: file.path) {
                guard (try? await Self.hash(file)) == edit.sent else { continue }
                removeFile(of: edit)
            }
            edits.removeAll { $0.id == edit.id }
        }
    }

    private func removeFile(of edit: ArtEdit) {
        guard let file = place(edit) else { return }
        try? FileManager.default.removeItem(at: file)
        let folder = file.deletingLastPathComponent()
        let left = (try? FileManager.default.contentsOfDirectory(atPath: folder.path)) ?? ["?"]
        if left.allSatisfy({ $0 == ".DS_Store" || $0 == edit.name + "~" }) { try? FileManager.default.removeItem(at: folder) }
    }

    /// One with this name, or with a number after it where there is one already.
    private static func newFolder(_ name: String, in root: URL) throws -> URL {
        for number in 1... {
            let url = root.appending(path: number == 1 ? name : "\(name) \(number)", directoryHint: .isDirectory)
            do {
                try FileManager.default.createDirectory(at: url, withIntermediateDirectories: false)
                return url
            } catch let error as CocoaError where error.code == .fileWriteFileExists {}
        }
        throw CocoaError(.fileWriteUnknown)
    }

    private static func stamp(_ file: URL) -> Stamp? {
        guard let found = try? FileManager.default.attributesOfItem(atPath: file.path), found[.type] as? FileAttributeType == .typeRegular,
              let size = found[.size] as? Int, let changed = found[.modificationDate] as? Date else { return nil }
        return Stamp(size: size, changed: changed, file: found[.systemFileNumber] as? UInt64 ?? 0)
    }

    @concurrent nonisolated private static func copy(_ file: URL, to place: URL) async throws {
        try FileManager.default.copyItem(at: file, to: place)
    }

    @concurrent nonisolated static func hash(_ url: URL) async throws -> String {
        let file = try FileHandle(forReadingFrom: url)
        defer { try? file.close() }
        var sum = SHA256()
        while let part = try autoreleasepool(invoking: { try file.read(upToCount: 4 << 20) }), !part.isEmpty {
            try Task.checkCancellation()
            sum.update(data: part)
        }
        return sum.finalize().map { String(format: "%02x", $0) }.joined()
    }
}

private extension URL? {
    /// A copy to give away, of the same name.
    func asyncCopy() async throws -> URL? {
        guard let self else { return nil }
        return try await ArtFiles.copy(self, as: self.lastPathComponent)
    }
}

/// Says which paths under a folder have changed.
private final class FolderWatch {
    let folder: URL
    private let changed: @MainActor ([String]) -> Void
    private var stream: FSEventStreamRef?

    init?(_ folder: URL, changed: @escaping @MainActor ([String]) -> Void) {
        self.folder = folder
        self.changed = changed
        var context = FSEventStreamContext(version: 0, info: Unmanaged.passUnretained(self).toOpaque(), retain: nil, release: nil, copyDescription: nil)
        // Delivered on the main queue, where the watch lives and is let go of.
        let heard: FSEventStreamCallback = { _, info, _, paths, _, _ in
            guard let info else { return }
            let paths = Unmanaged<CFArray>.fromOpaque(paths).takeUnretainedValue() as? [String] ?? []
            let watch = Unmanaged<FolderWatch>.fromOpaque(info).takeUnretainedValue()
            MainActor.assumeIsolated { watch.changed(paths) }
        }
        let flags = kFSEventStreamCreateFlagFileEvents | kFSEventStreamCreateFlagUseCFTypes | kFSEventStreamCreateFlagWatchRoot
        guard let stream = FSEventStreamCreate(nil, heard, &context, [folder.path] as CFArray, FSEventStreamEventId(kFSEventStreamEventIdSinceNow),
                                               0.3, FSEventStreamCreateFlags(flags)) else { return nil }
        self.stream = stream
        FSEventStreamSetDispatchQueue(stream, .main)
        FSEventStreamStart(stream)
    }

    isolated deinit {
        guard let stream else { return }
        FSEventStreamStop(stream)
        FSEventStreamInvalidate(stream)
        FSEventStreamRelease(stream)
    }
}

// MARK: - The button

/// Opens the art in an app: the one chosen for its type before at a press, any other from the menu.
struct EditInAppMenu: View {
    var type: String
    var open: (URL) -> Void
    var other: () -> Void

    @State private var apps: [URL] = []
    @State private var chosen: URL?

    var body: some View {
        Group {
            if let chosen {
                Menu { choices } label: { label(chosen) } primaryAction: { open(chosen) }
            } else {
                Menu { choices } label: { label(nil) }
            }
        }
        .help(chosen.map { "Edit in \(ArtApps.name($0))" } ?? "Edit in an app")
        .task(id: type) {
            chosen = ArtApps.chosen(for: type)
            apps = ArtApps.all(for: type)
        }
        .onReceive(NotificationCenter.default.publisher(for: UserDefaults.didChangeNotification).receive(on: RunLoop.main)) { _ in
            if ArtApps.chosen(for: type) != chosen { chosen = ArtApps.chosen(for: type) }
        }
    }

    private func label(_ app: URL?) -> some View {
        Label(app.map { "Edit in \(ArtApps.name($0))" } ?? "Edit In", systemImage: "paintbrush.pointed")
    }

    /// The chosen one first. It may be one that never said it opens this type.
    private var listed: [URL] {
        guard let chosen else { return apps }
        return [chosen] + apps.filter { $0 != chosen }
    }

    @ViewBuilder private var choices: some View {
        Section("Edit In") {
            ForEach(listed, id: \.self) { app in
                Button(action: { open(app) }) { row(app) }
            }
        }
        Button("Other App\u{2026}", action: other)
    }

    private func row(_ app: URL) -> some View {
        Label(title: { Text(ArtApps.name(app)) }, icon: { Image(nsImage: icon(app)) })
            // Said outright: left to itself a Mac's menu shows a label's title alone.
            .labelStyle(.titleAndIcon)
    }

    private func icon(_ app: URL) -> NSImage {
        let icon = NSWorkspace.shared.icon(forFile: app.path)
        icon.size = NSSize(width: 16, height: 16)
        return icon
    }
}

/// Everything between pressing that and the app opening: where the file is to be kept, the first
/// time, and what is to become of a copy with changes that were never sent.
struct EditsArt: ViewModifier {
    struct Request: Equatable {
        var art: DocArt
        var app: URL?
    }

    @Environment(Session.self) private var session
    var projectId: UUID
    var vaultId: UUID
    @Binding var request: Request?
    /// How much of the file has come, while it is coming.
    @Binding var progress: Double?

    @State private var choosingApp = false
    @State private var choosingFolder = false
    @State private var asking = false
    @State private var fresh: Bool?
    @State private var step = 0

    private struct Step: Equatable {
        var request: Request?
        var number: Int
    }

    func body(content: Content) -> some View {
        content
            .task(id: Step(request: request, number: step)) { await go() }
            .background {
                Color.clear
                    .fileImporter(isPresented: $choosingApp, allowedContentTypes: [.application], allowsMultipleSelection: false) { result in
                        guard let app = try? result.get().first else { return end() }
                        request?.app = app
                    } onCancellation: {
                        end()
                    }
                    .fileDialogDefaultDirectory(.applicationDirectory)
                    .fileDialogConfirmationLabel("Choose")
                    .fileDialogMessage("Choose the app to edit \(request?.art.current.type.uppercased() ?? "these") files in.")
            }
            .background {
                Color.clear
                    .fileImporter(isPresented: $choosingFolder, allowedContentTypes: [.folder], allowsMultipleSelection: false) { result in
                        do {
                            guard let folder = try result.get().first else { return end() }
                            try ArtWorkplace.choose(folder)
                            step += 1
                        } catch {
                            session.toasts.error(error, fallback: "Solo can\u{2019}t use that folder.")
                            end()
                        }
                    } onCancellation: {
                        end()
                    }
                    .fileDialogConfirmationLabel("Use This Folder")
                    .fileDialogMessage("Choose a folder for artwork you edit in other apps. Solo keeps the files there while you work, and uploads each save.")
            }
            .confirmationDialog("Your copy of \u{201C}\(request?.art.title ?? "")\u{201D} has changes that were never uploaded.", isPresented: $asking, titleVisibility: .visible) {
                Button("Open My Copy") { answer(fresh: false) }
                Button("Start from the Current Version", role: .destructive) { answer(fresh: true) }
                Button("Cancel", role: .cancel) { end() }
            } message: {
                Text("Starting from the current version deletes those changes.")
            }
    }

    private func answer(fresh: Bool) {
        self.fresh = fresh
        step += 1
    }

    private func end() {
        request = nil
        fresh = nil
    }

    private func go() async {
        guard let request else { return }
        guard let app = request.app else {
            choosingApp = true
            return
        }
        guard ArtWorkplace.folder != nil else {
            choosingFolder = true
            return
        }
        if fresh == nil, await session.artEditing.holdsChanges(request.art) {
            asking = true
            return
        }
        guard !Task.isCancelled else { return }
        progress = 0
        defer { progress = nil }
        do {
            try await session.artEditing.open(request.art, projectId: projectId, vaultId: vaultId, in: app, fresh: fresh == true) { if progress != nil { progress = $0 } }
            ArtApps.choose(app, for: request.art.current.type)
        } catch is CancellationError {
        } catch let error as URLError where error.code == .cancelled {
        } catch {
            session.toasts.error(error, fallback: "\(ArtApps.name(app)) couldn\u{2019}t open the file.")
        }
        if !Task.isCancelled { end() }
    }
}

/// What there is to say about art open in other apps, in the corner of the window.
struct ArtEditList: View {
    @Environment(\.theme) private var theme
    var editing: ArtEditing

    var body: some View {
        VStack(spacing: 8) {
            ForEach(editing.rows) { row($0) }
        }
        .frame(maxWidth: 380)
        .padding(.horizontal, 16)
        .padding(.bottom, editing.rows.isEmpty ? 0 : 12)
        .frame(maxWidth: .infinity, alignment: .trailing)
        .animation(.snappy(duration: 0.25), value: editing.rows.map(\.id))
    }

    private func row(_ row: ArtEditing.Row) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(row.title).font(.subheadline.weight(.semibold)).foregroundStyle(theme.textPrimary).lineLimit(1).truncationMode(.middle)
            Text(status(row.state)).font(.caption).foregroundStyle(failed(row) ? theme.error : theme.textSecondary).monospacedDigit()
                .fixedSize(horizontal: false, vertical: true)
            switch row.state {
            case .reading, .finishing: ProgressView().progressViewStyle(.linear)
            case .sending(let share): ProgressView(value: share)
            case .changed: answers(row, "Upload", "Not Now")
            case .beside: answers(row, "Use It", "Ignore")
            case .failed: answers(row, "Try Again", "Not Now")
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(14)
        .glassEffect(.regular, in: .rect(cornerRadius: 20))
        .transition(.move(edge: .bottom).combined(with: .opacity))
    }

    private func answers(_ row: ArtEditing.Row, _ yes: String, _ no: String) -> some View {
        HStack {
            Button(no) { editing.answer(row, false) }
            Spacer()
            Button(yes) { editing.answer(row, true) }
        }
        .buttonStyle(.borderless)
        .font(.subheadline.weight(.medium))
    }

    private func failed(_ row: ArtEditing.Row) -> Bool { if case .failed = row.state { true } else { false } }

    private func status(_ state: ArtEditing.Row.State) -> String {
        switch state {
        case .changed: "Changed in another app, and not uploaded yet."
        case .beside(let name): "\u{201C}\(name)\u{201D} was saved beside it. Use it as the concept art?"
        case .reading: "Reading the file\u{2026}"
        case .sending(let share): "Uploading \u{00B7} \(share.formatted(.percent.precision(.fractionLength(0))))"
        case .finishing: "Finishing\u{2026}"
        case .failed(let problem): problem
        }
    }
}
#endif
