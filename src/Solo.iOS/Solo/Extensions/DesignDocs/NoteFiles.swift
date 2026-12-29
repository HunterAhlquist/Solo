import SwiftUI
import UniformTypeIdentifiers

// Files on their way into a note: dropped on it, pasted, or chosen with the format bar's one
// button for them. Whatever way they came, the same sheet says what each is about to become —
// a picture, concept art, or the next version of art the design doc already has — and nothing
// is sent until the person says so.

/// A place in a note that stays where it is among the words while the note is changed around
/// it. The editor it is of keeps it up to date, for as long as somebody holds it.
final class NotePlace {
    /// In UTF-16 units, as a text view counts.
    var location: Int

    init(_ location: Int) { self.location = location }

    /// What to write there for `text` to have a line to itself.
    static func snippet(_ text: String, on range: NSRange, in whole: NSString) -> String {
        let before = range.location > 0 && whole.character(at: range.location - 1) != 10 ? "\n" : ""
        let after = NSMaxRange(range) >= whole.length || whole.character(at: NSMaxRange(range)) != 10 ? "\n" : ""
        return before + text + after
    }

    /// The end of the line a position is in: a file dropped on a word goes under its line and not through it.
    static func lineEnd(_ position: Int, in whole: NSString) -> Int {
        var end = 0
        whole.getLineStart(nil, end: nil, contentsEnd: &end, for: NSRange(location: min(max(position, 0), whole.length), length: 0))
        return end
    }
}

/// What a file becomes in a note.
nonisolated enum NoteFileUse: Hashable, Sendable {
    case image
    case art
    /// The next version of this art.
    case replace(UUID)
}

/// Whether an instance takes concept art, and if not, why.
nonisolated enum ArtReadiness: Sendable {
    /// Not heard yet, or out of reach.
    case unknown
    case ready
    /// Its Design Docs came before concept art.
    case outdated
    case noStorage
}

nonisolated enum NoteFileUses {
    /// Files only an art app opens again. A picture made of one would leave the file itself behind,
    /// so that isn't offered. A TIFF can be either.
    static let artOnly: Set = ["psd", "psb", "kra", "ora", "procreate", "clip", "af", "afphoto", "afdesign", "xcf"]
    /// All the formats of art apps, which one of them may have saved beside another's.
    static let layered = artOnly.union(["tif", "tiff"])

    /// What a file can be added as, the likeliest first. Only art of the note itself, `here`, is ever the
    /// likeliest: another note's of the same name may be of something else altogether, and is there to be
    /// chosen. `pictured` is whether a picture could be read from it.
    static func offered(name: String, size: Int64, pictured: Bool, readiness: ArtReadiness, limit: Int64, art: [DocArt], in here: UUID) -> [NoteFileUse] {
        guard size > 0 else { return [] }
        let type = (name as NSString).pathExtension.lowercased()
        let picture = pictured && !artOnly.contains(type) && UTType(filenameExtension: type)?.conforms(to: .image) == true
        guard readiness == .ready, limit <= 0 || size <= limit else { return picture ? [.image] : [] }
        let named = art.filter { TakenArts.fits($0.title, name) }
        let own = named.filter { $0.noteId == here }, same = own.filter { $0.current.type.lowercased() == type }
        // A plain picture called what the art is may only be a picture of it, unless pictures are what the art is kept as.
        let fitting = !same.isEmpty ? same : picture ? [] : own
        // Where more than one fits, which of them is for the person to say.
        let likely = fitting.count == 1 ? fitting : []
        let rest = named.filter { one in !likely.contains { $0.id == one.id } }
        return likely.map { .replace($0.id) } + (picture && !layered.contains(type) ? [.image, .art] : picture ? [.art, .image] : [.art]) + rest.map { .replace($0.id) }
    }

    /// What each of several files is to be: what was chosen for it, or else the likeliest. One
    /// artwork that several files could be the next version of is replaced by none of them
    /// unless somebody says by which. A choice that can no longer be had is nil and not the
    /// next best thing: the design doc changes while this is asked, and what was agreed to was
    /// that one.
    static func settled(_ files: [(offered: [NoteFileUse], chosen: NoteFileUse?)]) -> [NoteFileUse?] {
        let wanted = files.map { $0.chosen ?? $0.offered.first }
        return zip(files, wanted).map { file, use in
            if let chosen = file.chosen { return file.offered.contains(chosen) ? chosen : nil }
            guard case .replace? = use, wanted.count(where: { $0 == use }) > 1 else { return use }
            return file.offered.first { if case .replace = $0 { false } else { true } }
        }
    }

    /// What to call an artwork a file could replace. Titles need not differ: where another has
    /// the same one, what else is known of it is said too. So is the note of one that isn't `here`.
    static func label(_ art: DocArt, among all: [DocArt], in here: UUID, note: (UUID) -> String?) -> String {
        let twins = all.filter { $0.id != art.id && $0.title.localizedCaseInsensitiveCompare(art.title) == .orderedSame }
        func place(_ art: DocArt) -> String { note(art.noteId).map { " in \($0)" } ?? "" }
        guard !twins.isEmpty else { return "\u{201C}\(art.title)\u{201D}" + (art.noteId == here ? "" : place(art)) }
        func known(_ art: DocArt) -> String { "\u{201C}\(art.fileName)\u{201D}" + place(art) }
        let label = known(art)
        guard twins.contains(where: { known($0) == label }) else { return label }
        return "\(label), changed \(art.current.createdAt.formatted(date: .abbreviated, time: .standard))"
    }

    /// Why a file can't be added as anything.
    static func refusal(size: Int64, readiness: ArtReadiness, limit: Int64, site: String) -> String {
        if size == 0 { return "This file is empty." }
        return switch readiness {
        case .ready: "This file is larger than the \(limit.formatted(.byteCount(style: .file))) this instance takes."
        case .outdated: "This file can only be added as concept art, which needs Design Docs 1.7 or later. "
            + "A super admin can update it on \(site) in Admin settings."
        case .noStorage: "This file can only be added as concept art, which needs file storage. A super admin can turn it on for \(site)."
        case .unknown: "This file can only be added as concept art, and \(site) hasn\u{2019}t said yet whether it takes any."
        }
    }

    /// The name a picture is kept under: its file's, without what a link in a note can't hold.
    static func imageName(_ file: String, png: Bool) -> String {
        let kept = (file as NSString).deletingPathExtension.replacing(/[^\p{L}\p{N}_\-]+/, with: "-")
        return String((kept.isEmpty ? "image" : kept).prefix(80)) + (png ? ".png" : ".jpg")
    }
}

/// One file waiting to be added. It is copied at once: what was dropped is only lent.
@Observable
final class NoteFile: Identifiable {
    let id = UUID()
    private(set) var name: String
    private(set) var received: ReceivedArt?
    /// The picture read from it, already as the instance takes one.
    private(set) var picture: Data?
    /// Set once it has been looked at, or can't be.
    private(set) var ready = false
    private(set) var problem: String?
    /// What it is to be: the likeliest, from when that is first shown, or what the person chose.
    var chosen: NoteFileUse?
    @ObservationIgnored private var reading: Task<Void, Never>?

    init(name: String, take: @escaping @Sendable () async throws -> ReceivedArt) {
        self.name = name
        reading = Task {
            do {
                let received = try await take()
                guard !Task.isCancelled else { return Self.remove(received) }
                self.received = received
                self.name = received.name
                picture = await ArtPreview.make(from: received.file)
            } catch {
                problem = error.localizedDescription
            }
            ready = true
        }
    }

    convenience init(_ url: URL) {
        self.init(name: url.lastPathComponent) {
            let granted = url.startAccessingSecurityScopedResource()
            defer { if granted { url.stopAccessingSecurityScopedResource() } }
            guard try url.resourceValues(forKeys: [.isDirectoryKey]).isDirectory != true else {
                throw FileTransferError(errorDescription: "A folder can\u{2019}t be added.")
            }
            return try await ReceivedArt.take(url)
        }
    }

    /// Takes the copy to be somebody else's to clear away.
    func handOver() -> ReceivedArt? {
        defer { received = nil }
        return received
    }

    func discard() {
        reading?.cancel()
        handOver().map(Self.remove)
    }

    private static func remove(_ received: ReceivedArt) {
        try? FileManager.default.removeItem(at: received.file.deletingLastPathComponent())
    }
}

/// The files of one drop, and where in the note they go.
@Observable
final class NoteFiles: Identifiable {
    let id = UUID()
    var files: [NoteFile]
    @ObservationIgnored let place: NotePlace?
    /// The version of each artwork that was the current one when this first had it to offer,
    /// and how much had been sent from here by then.
    @ObservationIgnored private var seen: [UUID: (version: DocArtVersion, steps: Int)] = [:]

    init(_ files: [NoteFile], at place: NotePlace?) {
        self.files = files
        self.place = place
    }

    func remove(_ file: NoteFile) {
        file.discard()
        files.removeAll { $0 === file }
    }

    /// Takes note of the art there is to replace. What becomes the current version later doesn't
    /// count as seen, for nothing says that it did: not even one that this person made, which
    /// somebody else may have gone back to.
    func see(_ art: [DocArt], after steps: [ArtStep]) {
        for one in art where seen[one.id] == nil { seen[one.id] = (one.current, steps.count) }
    }

    /// The art as it was when somebody agreed to replace it, or as their own uploads since have
    /// left it. Sent from there, the instance keeps a version that came from anyone else beside
    /// the new one, and not under it.
    func asSeen(_ art: DocArt, after steps: [ArtStep]) -> DocArt {
        guard let seen = seen[art.id] else { return art }
        var art = art
        art.current = steps.dropFirst(seen.steps).reduce(seen.version) { $1.from == $0.id ? $1.to : $0 }
        return art
    }
}

/// Says what each file is about to become in the note, and sends them once that is confirmed.
struct NoteFilesSheet: View {
    @Environment(\.dismiss) private var dismiss
    @Environment(\.theme) private var theme
    @Environment(Session.self) private var session
    var store: DocVaultStore
    var adding: NoteFiles
    /// The note the files are for.
    var noteId: UUID
    /// Given the files that can be added, each with what it is to be.
    var onConfirm: ([(file: NoteFile, use: NoteFileUse)]) -> Void

    /// Whether the design doc has been asked what it has and takes.
    @State private var asked = false

    /// Only what is shown as settled: never a guess made since.
    private var sendable: [(file: NoteFile, use: NoteFileUse)] {
        zip(adding.files, uses).compactMap { file, use in file.chosen == nil ? nil : use.map { (file, $0) } }
    }

    /// Whether a file was to be something that it can't be any more, and has to be asked about again.
    private func lapsed(_ file: NoteFile) -> Bool { file.chosen != nil && use(of: file) == nil && !offers(file).isEmpty }

    /// What the first answer for each file depends on.
    private struct Known: Equatable {
        var asked: Bool
        var files: [UUID]
        var readiness: ArtReadiness
    }

    private var known: Known {
        Known(asked: asked, files: adding.files.allSatisfy(\.ready) ? adding.files.map(\.id) : [], readiness: store.artReadiness)
    }

    /// Holds each file to what it is shown as, whatever comes and goes in the design doc after.
    private func settle() {
        guard asked, adding.files.allSatisfy(\.ready) else { return }
        for (file, use) in zip(adding.files, uses) where file.chosen == nil { file.chosen = use }
    }

    private var uses: [NoteFileUse?] { NoteFileUses.settled(adding.files.map { (offers($0), $0.chosen) }) }

    var body: some View {
        NavigationStack {
            GroupedList {
                ForEach(adding.files) { file in
                    Section { row(file) } footer: { if let said = explanation(file) { Text(said) } }
                        .themedRow()
                }
            }
            .themedList()
            .navigationTitle("Add to Note")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button("Cancel") { dismiss() } }
                ToolbarItem(placement: .confirmationAction) {
                    Button("Upload") {
                        onConfirm(sendable)
                        dismiss()
                    }
                    .disabled(sendable.isEmpty || !adding.files.allSatisfy(\.ready) || adding.files.contains(where: lapsed))
                }
            }
        }
        #if os(macOS)
        .frame(width: 540, height: min(600, 150 + CGFloat(adding.files.count) * 185))
        #endif
        // Asked again: what the design doc last heard may be from before the instance was set up for art.
        .task {
            if store.artReadiness != .ready { await store.load() }
            asked = true
        }
        .onChange(of: known, initial: true) { settle() }
        .onChange(of: store.art, initial: true) { adding.see(store.art, after: store.uploads.steps) }
    }

    private func offers(_ file: NoteFile) -> [NoteFileUse] {
        guard file.ready, let received = file.received else { return [] }
        return NoteFileUses.offered(name: received.name, size: received.size, pictured: file.picture != nil,
                                    readiness: store.artReadiness, limit: store.artLimit, art: store.art, in: noteId)
    }

    private func use(of file: NoteFile) -> NoteFileUse? {
        zip(adding.files, uses).first { $0.0 === file }?.1
    }

    private func problem(_ file: NoteFile) -> String? {
        if let problem = file.problem { return problem }
        if lapsed(file) { return "The concept art this was to replace was changed or deleted. Choose again." }
        guard asked, file.ready, let received = file.received, offers(file).isEmpty else { return nil }
        return NoteFileUses.refusal(size: received.size, readiness: store.artReadiness, limit: store.artLimit, site: session.siteName)
    }

    @ViewBuilder private func row(_ file: NoteFile) -> some View {
        HStack(spacing: 14) {
            Group {
                if let picture = file.picture, let image = PlatformImage(data: picture) {
                    Image(platform: image).resizable().scaledToFit()
                } else if file.ready {
                    Image(systemName: file.problem == nil ? "paintpalette" : "doc.questionmark").font(.title).foregroundStyle(theme.textSecondary)
                } else {
                    ProgressView()
                }
            }
            .frame(width: 72, height: 72)
            .background(theme.surface, in: .rect(cornerRadius: 12))
            .clipShape(.rect(cornerRadius: 12))
            .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 4) {
                Text(file.name).font(.headline).foregroundStyle(theme.textPrimary).lineLimit(2).truncationMode(.middle)
                if let size = file.received?.size {
                    Text(size.formatted(.byteCount(style: .file))).font(.caption).foregroundStyle(theme.textSecondary)
                }
                if let problem = problem(file) {
                    Text(problem).font(.caption).foregroundStyle(theme.error).fixedSize(horizontal: false, vertical: true)
                }
            }
            Spacer(minLength: 0)
            if adding.files.count > 1 {
                Button("Leave Out", systemImage: "xmark") { adding.remove(file) }
                    .labelStyle(.iconOnly)
                    .buttonStyle(.borderless)
                    .accessibilityLabel("Leave out \(file.name)")
            }
        }
        let offers = offers(file)
        if offers.count > 1 || lapsed(file) {
            Picker("Add as", selection: Binding { use(of: file) } set: { if let use = $0 { file.chosen = use } }) {
                if lapsed(file) { Text("Choose\u{2026}").tag(NoteFileUse?.none) }
                ForEach(offers, id: \.self) { Text(title($0)).tag(NoteFileUse?.some($0)) }
            }
        } else if let only = offers.first {
            LabeledContent("Add as", value: title(only))
        }
    }

    private func title(_ use: NoteFileUse) -> String {
        switch use {
        case .image: "Image"
        case .art: "Concept art"
        case .replace(let id):
            "New version of " + (store.art.first { $0.id == id }.map { NoteFileUses.label($0, among: store.art, in: noteId) { store.note($0)?.name } } ?? "concept art")
        }
    }

    private func explanation(_ file: NoteFile) -> String? {
        switch use(of: file) {
        case .image: "The picture is shown in the note, no larger than 2,560 pixels a side."
        case .art where file.picture == nil: "The original file is kept, with its version history. Solo can\u{2019}t read a picture from it, so it asks you for one next."
        case .art: "The original file is kept, with its version history, and its picture is shown in the note."
        case .replace: "The version it replaces stays in the version history."
        case nil: nil
        }
    }
}

extension View {
    /// Chooses any number of files of any kind. On a view of its own, as `artPicker` is.
    func filesPicker(isPresented: Binding<Bool>, onPick: @escaping ([URL]) -> Void) -> some View {
        background {
            Color.clear.fileImporter(isPresented: isPresented, allowedContentTypes: [.data], allowsMultipleSelection: true) { result in
                if case .success(let urls) = result, !urls.isEmpty { onPick(urls) }
            }
        }
    }
}

#if os(iOS)
import UIKit

extension NoteFile {
    /// What a drag holds that is a file or a picture, and not words or a link: those the text
    /// takes for itself — a note dragged from the tree is one, and goes in as a link to it.
    static func isFile(_ provider: NSItemProvider) -> Bool { type(of: provider) != nil }

    private static func type(of provider: NSItemProvider) -> UTType? {
        guard !provider.hasItemConformingToTypeIdentifier(UTType.soloDocNode.identifier) else { return nil }
        let types = provider.registeredTypeIdentifiers.compactMap { UTType($0) }
        if let image = types.first(where: { $0.conforms(to: .image) }) { return image }
        guard !provider.canLoadObject(ofClass: NSString.self), !provider.canLoadObject(ofClass: NSURL.self) else { return nil }
        return types.first { $0.conforms(to: .data) && !$0.conforms(to: .url) } ?? types.first { $0.conforms(to: .item) && !$0.conforms(to: .url) }
    }

    convenience init?(_ provider: NSItemProvider) {
        guard let type = Self.type(of: provider) else { return nil }
        let suggested = provider.suggestedName ?? "Picture"
        // Asked for now: a drag's files can only be had while it is being dropped.
        let (files, feed) = AsyncThrowingStream<ReceivedArt, any Error>.makeStream()
        provider.loadFileRepresentation(forTypeIdentifier: type.identifier) { url, error in
            // The file is gone when this returns.
            feed.finish(throwing: Result { () throws -> Void in
                guard let url else { throw error ?? CocoaError(.fileReadUnknown) }
                guard try url.resourceValues(forKeys: [.isDirectoryKey]).isDirectory != true else {
                    throw FileTransferError(errorDescription: "A folder can\u{2019}t be added.")
                }
                let copy = try ArtFiles.folder().appending(path: url.lastPathComponent)
                try FileManager.default.copyItem(at: url, to: copy)
                feed.yield(ReceivedArt(file: copy, size: Int64(try copy.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0)))
            }.failure)
        }
        self.init(name: suggested) {
            for try await file in files { return file }
            throw CancellationError()
        }
    }
}

nonisolated private extension Result {
    var failure: Failure? { if case .failure(let error) = self { error } else { nil } }
}
#endif
