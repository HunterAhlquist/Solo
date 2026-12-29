import SwiftUI
import UniformTypeIdentifiers

/// One piece of concept art on its way from this device to a note.
@Observable
final class ArtUpload: Identifiable {
    enum Stage: Equatable {
        case reading
        /// Its file holds no picture that can be read. `keeps` is whether the art has one already.
        case needsPicture(keeps: Bool)
        case sending(Double)
        case finishing
        case failed(String)
    }

    enum Picture {
        case chosen(Data)
        /// The preview the replaced version has.
        case keep
        case none
    }

    let id = UUID()
    let name: String
    /// The art it takes the place of, as that stood when the person asked to replace it.
    let replacing: DocArt?
    fileprivate(set) var stage = Stage.reading
    fileprivate var task: Task<Void, Never>?
    fileprivate var picture: CheckedContinuation<Picture?, Never>?
    fileprivate var again: CheckedContinuation<Bool, Never>?

    init(name: String, replacing: DocArt?) {
        self.name = name
        self.replacing = replacing
    }

    func answer(_ picture: Picture) {
        self.picture?.resume(returning: picture)
        self.picture = nil
    }

    func retry() {
        again?.resume(returning: true)
        again = nil
    }

    func cancel() {
        task?.cancel()
        picture?.resume(returning: nil)
        picture = nil
        again?.resume(returning: false)
        again = nil
    }
}

nonisolated struct ArtStep: Sendable {
    var from: UUID
    var to: DocArtVersion
}

/// The art being sent from one design doc. It belongs to the design doc and not to the note or
/// the viewer that asked, so closing either leaves an upload running. Nothing in the note
/// changes until everything has arrived.
@Observable
final class ArtUploads {
    private(set) var items: [ArtUpload] = []
    /// What was put in the place of which version from here, in the order it was. Nobody else's came between.
    @ObservationIgnored private(set) var steps: [ArtStep] = []

    @ObservationIgnored private let session: Session
    @ObservationIgnored private let projectId: UUID
    @ObservationIgnored private let vaultId: UUID

    init(session: Session, projectId: UUID, vaultId: UUID) {
        self.session = session
        self.projectId = projectId
        self.vaultId = vaultId
    }

    /// Sends `file`, new to a note or in the place of `replacing`. `done` is given the art once
    /// the instance has it. A file that is `owned` is a copy already, and goes when it has been sent.
    func add(_ file: URL, to noteId: UUID, replacing: DocArt? = nil, limit: Int64, preview: Data?? = nil, owned: Bool = false, done: @escaping (DocArt) async -> Void) {
        let upload = ArtUpload(name: file.lastPathComponent, replacing: replacing)
        items.append(upload)
        upload.task = Task {
            let awake = Awake()
            await send(file, upload, to: noteId, limit: limit, given: preview, owned: owned, done: done)
            items.removeAll { $0 === upload }
            awake.end()
        }
    }

    /// The design doc was closed: what is on its way still arrives, but nobody is left to answer a question.
    func closed() {
        for item in items {
            switch item.stage {
            case .needsPicture, .failed: item.cancel()
            default: break
            }
        }
    }

    private func send(_ file: URL, _ upload: ArtUpload, to noteId: UUID, limit: Int64, given: Data??, owned: Bool, done: (DocArt) async -> Void) async {
        var copy = owned ? file : nil
        var picture: URL?
        var measured = false
        // Uploads begun and not finished, given back if this comes to nothing. What was
        // finished and then not used the instance clears away by itself.
        var begun: [URL: UUID] = [:]
        var stored: [URL: UUID] = [:]
        defer {
            for url in [copy, picture] { url.map { try? FileManager.default.removeItem(at: $0.deletingLastPathComponent()) } }
            for id in begun.values { Task { await session.api.abandonUpload(id) } }
        }
        func store(_ url: URL, _ name: String, _ progress: @escaping @MainActor (Double) -> Void) async throws -> UUID {
            if let id = stored[url] { return id }
            let made = try await session.api.store(url, name: name, projectId: projectId, extensionId: "design-docs", resuming: begun[url],
                                                   started: { begun[url] = $0 }, progress: progress)
            begun[url] = nil
            stored[url] = made.id
            return made.id
        }

        var asked = false
        var keep: UUID?
        while true {
            do {
                // Its own copy: the app it came from may save over the file, or the system
                // take back the right to read it, before the last of it is sent.
                if copy == nil { copy = try await ArtFiles.copy(file) }
                if !measured {
                    let size = try copy?.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0
                    if Int64(size) > limit {
                        throw FileTransferError(errorDescription: "This file is larger than the \(limit.formatted(.byteCount(style: .file))) this instance takes.")
                    }
                    if size == 0 { throw FileTransferError(errorDescription: "This file is empty.") }
                    measured = true
                }
                guard let copy else { return }
                let size = try Int64(copy.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0)
                if !asked {
                    var made = if let given { given } else { await ArtPreview.make(from: copy) }
                    while made == nil, given == nil {
                        try Task.checkCancellation()
                        let keeps = upload.replacing?.current.previewFileId != nil
                        upload.stage = .needsPicture(keeps: keeps)
                        guard let answer = await withCheckedContinuation({ upload.picture = $0 }) else { return }
                        upload.stage = .reading
                        if case .chosen(let data) = answer {
                            made = await ArtPreview.make(from: data)
                            if made == nil { session.toasts.show("That picture couldn't be read.", .warning) }
                            continue
                        }
                        if case .keep = answer { keep = upload.replacing?.current.previewFileId }
                        break
                    }
                    if let made {
                        picture = try await ArtFiles.write(made, as: made.first == 0xFF ? "preview.jpg" : "preview.png")
                    }
                    asked = true
                }
                // A downloaded design doc keeps the file here, and sends it when it can.
                if let vault = session.docsOffline.vault(vaultId), vault.ready {
                    let art = try session.docsOffline.keepArt(copy, name: upload.name, size: size, preview: picture, kept: keep,
                                                              to: noteId, replacing: upload.replacing, in: vaultId)
                    if let art {
                        if let from = upload.replacing?.current.id { steps.append(ArtStep(from: from, to: art.current)) }
                        await done(art)
                    }
                    return
                }
                upload.stage = .sending(0)
                let source = try await store(copy, upload.name) { share in
                    if case .sending(let before) = upload.stage, share > before { upload.stage = .sending(share) }
                }
                upload.stage = .finishing
                var preview = keep
                if let picture { preview = try await store(picture, picture.lastPathComponent) { _ in } }
                try Task.checkCancellation()
                let art = if let replacing = upload.replacing {
                    try await session.api.replaceDocArt(projectId, vaultId, replacing.id, file: source, preview: preview, basis: replacing.current.id)
                } else {
                    try await session.api.addDocArt(projectId, vaultId, noteId: noteId, file: source, preview: preview)
                }
                if art.conflicts.contains(where: { $0.fileId == source }) {
                    session.toasts.show("Someone else replaced \u{201C}\(art.title)\u{201D} while you were working on it. "
                        + "Both versions are kept. Open it to choose one.", .warning)
                }
                if let from = upload.replacing?.current.id, let mine = art.version(of: source) {
                    TakenArts.wentOn(art.id, to: mine.id, session.docsOffline.art.scope)
                    if mine.id == art.current.id { steps.append(ArtStep(from: from, to: mine)) }
                }
                await done(art)
                return
            } catch {
                if Task.isCancelled { return }
                upload.stage = .failed(error.localizedDescription)
                guard await withCheckedContinuation({ upload.again = $0 }) else { return }
                upload.stage = .reading
            }
        }
    }
}

/// Keeps the app running for the while iOS allows after it is left, so a file that is nearly there gets there.
final class Awake {
    #if os(iOS)
    private var id = UIBackgroundTaskIdentifier.invalid

    init() {
        id = UIApplication.shared.beginBackgroundTask(withName: "Concept art") { [weak self] in self?.end() }
    }

    func end() {
        guard id != .invalid else { return }
        UIApplication.shared.endBackgroundTask(id)
        id = .invalid
    }
    #else
    // A Mac naps what is out of sight; an upload is something the person is waiting for.
    private var activity: (any NSObjectProtocol)? = ProcessInfo.processInfo.beginActivity(options: .userInitiated, reason: "Sending concept art")

    func end() {
        if let activity { ProcessInfo.processInfo.endActivity(activity) }
        activity = nil
    }
    #endif
}

/// Files of the app's own to work from, each in a folder to itself so that it can keep its name.
nonisolated enum ArtFiles {
    static func folder() throws -> URL {
        let url = FileManager.default.temporaryDirectory.appending(path: "art/\(UUID().uuidString)", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        return url
    }

    /// Lets go of what an app that was closed in the middle of something left behind. Not of
    /// anything recent: a file may be on its way in already, which is what the app was opened for.
    @concurrent static func sweep(before: Date = .now - 86_400) async {
        let root = FileManager.default.temporaryDirectory.appending(path: "art", directoryHint: .isDirectory)
        for folder in (try? FileManager.default.contentsOfDirectory(at: root, includingPropertiesForKeys: [.creationDateKey])) ?? [] {
            guard let made = try? folder.resourceValues(forKeys: [.creationDateKey]).creationDate, made < before else { continue }
            try? FileManager.default.removeItem(at: folder)
        }
    }

    /// A copy of a file from the picker or another app. Read through a coordinator, which has
    /// iCloud and other providers fetch what is not on the device yet.
    @concurrent static func copy(_ file: URL) async throws -> URL {
        let granted = file.startAccessingSecurityScopedResource()
        defer { if granted { file.stopAccessingSecurityScopedResource() } }
        let copy = try folder().appending(path: file.lastPathComponent)
        var refused: NSError?
        var failed: (any Error)?
        NSFileCoordinator().coordinate(readingItemAt: file, options: .withoutChanges, error: &refused) { url in
            do { try FileManager.default.copyItem(at: url, to: copy) } catch { failed = error }
        }
        if let error = refused ?? failed {
            try? FileManager.default.removeItem(at: copy.deletingLastPathComponent())
            throw error
        }
        return copy
    }

    @concurrent static func write(_ data: Data, as name: String) async throws -> URL {
        let url = try folder().appending(path: name)
        try data.write(to: url)
        return url
    }

    /// Gives a downloaded file the name people know the art by, so any app it is opened in shows that.
    @concurrent static func name(_ file: URL, _ name: String) async throws -> URL {
        let url = try place(name)
        try FileManager.default.moveItem(at: file, to: url)
        return url
    }

    /// The same of a file that stays where it is. The disk only has it once until either is changed.
    @concurrent static func copy(_ file: URL, as name: String) async throws -> URL {
        let url = try place(name)
        try FileManager.default.copyItem(at: file, to: url)
        return url
    }

    private static func place(_ name: String) throws -> URL {
        try folder().appending(path: name.replacing(/[\/:]/, with: "-"))
    }
}

/// What is being sent, in the corner of the note or of the viewer: how far it has got, and
/// what it needs to know.
struct ArtUploadList: View {
    @Environment(\.theme) private var theme
    var uploads: ArtUploads

    var body: some View {
        VStack(spacing: 8) {
            ForEach(uploads.items) { ArtUploadRow(upload: $0) }
        }
        .frame(maxWidth: 380)
        .padding(.horizontal, 16)
        .padding(.bottom, uploads.items.isEmpty ? 0 : 12)
        .frame(maxWidth: .infinity, alignment: .trailing)
        .animation(.snappy(duration: 0.25), value: uploads.items.map(\.id))
    }
}

private struct ArtUploadRow: View {
    @Environment(\.theme) private var theme
    @Environment(Session.self) private var session
    @Bindable var upload: ArtUpload
    @State private var choosingFile = false
    @State private var choosingPhoto = false

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(spacing: 12) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(upload.name).font(.subheadline.weight(.semibold)).foregroundStyle(theme.textPrimary).lineLimit(1).truncationMode(.middle)
                    Text(status).font(.caption).foregroundStyle(failed ? theme.error : asks ? theme.textPrimary : theme.textSecondary).monospacedDigit()
                        .fixedSize(horizontal: false, vertical: true)
                }
                Spacer(minLength: 0)
                if failed { Button("Try Again") { upload.retry() }.buttonStyle(.borderless) }
                Button("Cancel", systemImage: "xmark") { upload.cancel() }
                    .labelStyle(.iconOnly)
                    .buttonStyle(.borderless)
                    .accessibilityLabel("Cancel sending \(upload.name)")
            }
            switch upload.stage {
            case .reading, .finishing: ProgressView().progressViewStyle(.linear)
            case .sending(let share): ProgressView(value: share)
            case .needsPicture(let keeps): choices(keeps)
            case .failed: EmptyView()
            }
        }
        .padding(14)
        .glassEffect(.regular, in: .rect(cornerRadius: 20))
        .transition(.move(edge: .bottom).combined(with: .opacity))
        .fileImporter(isPresented: $choosingFile, allowedContentTypes: [.image]) { result in
            guard case .success(let url) = result else { return }
            Task {
                guard let copy = try? await ArtFiles.copy(url), let data = try? Data(contentsOf: copy) else {
                    session.toasts.show("That picture couldn't be read.", .error)
                    return
                }
                try? FileManager.default.removeItem(at: copy.deletingLastPathComponent())
                upload.answer(.chosen(data))
            }
        }
    }

    private var failed: Bool { if case .failed = upload.stage { true } else { false } }
    private var asks: Bool { if case .needsPicture = upload.stage { true } else { false } }

    private var status: String {
        switch upload.stage {
        case .reading: "Reading the file\u{2026}"
        case .needsPicture: "Solo can\u{2019}t read a picture from this file. Export a PNG from your art app and add it as the preview. "
            + "The original is kept as it is."
        case .sending(let share): "Uploading \u{00B7} \(share.formatted(.percent.precision(.fractionLength(0))))"
        case .finishing: "Finishing\u{2026}"
        case .failed(let problem): problem
        }
    }

    private func choices(_ keeps: Bool) -> some View {
        HStack {
            #if os(iOS)
            // An art app exports to either.
            Menu("Choose Picture") {
                Button("From Files", systemImage: "folder") { choosingFile = true }
                Button("From Photos", systemImage: "photo.on.rectangle") { choosingPhoto = true }
            }
            .picturePicker(isPresented: $choosingPhoto) { upload.answer(.chosen($0)) }
            #else
            Button("Choose Picture\u{2026}") { choosingFile = true }
            #endif
            Spacer()
            if keeps {
                Button("Keep Current Preview") { upload.answer(.keep) }
            } else {
                Button("Add Without") { upload.answer(.none) }
            }
        }
        .buttonStyle(.borderless)
        .font(.subheadline.weight(.medium))
    }
}

extension View {
    /// Chooses a file of any kind: an iPad greys out every file whose type it doesn't know if
    /// types are named, and that is most art. On a view of its own, because of two importers
    /// on one view only the last is ever shown.
    func artPicker(isPresented: Binding<Bool>, onPick: @escaping (URL) -> Void) -> some View {
        background {
            Color.clear.fileImporter(isPresented: isPresented, allowedContentTypes: [.data]) { result in
                if case .success(let url) = result { onPick(url) }
            }
        }
    }
}
