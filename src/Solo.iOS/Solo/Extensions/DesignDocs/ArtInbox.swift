import SwiftUI
#if os(iOS)
import UIKit
#endif

// Art handed to Solo by the app it was drawn in: Procreate's Share, the Files app, or a Mac's
// Open With. The formats are declared in Info.plist, so the system offers Solo for them and
// gives it the file as it gives it a link. All that is left to ask is where it goes, and what
// is confirmed is sent by the courier (ArtCourier.swift), which goes on with it once the
// artist is back in their app.

/// A file another app handed over: Solo's own copy of it.
nonisolated struct ReceivedArt: Identifiable, Equatable, Sendable {
    let id = UUID()
    var file: URL
    var size: Int64

    var name: String { file.lastPathComponent }

    /// Takes what another app handed over. That may be a copy too, which the system put in the
    /// app's own folder for it and never clears from there.
    @concurrent static func receive(_ url: URL, documents: URL = .documentsDirectory) async throws -> ReceivedArt {
        let received = try await take(url)
        // By where it is and not by what the folder is called: anyone may have an Inbox of their own.
        func place(_ url: URL) -> String { url.resolvingSymlinksInPath().standardizedFileURL.path(percentEncoded: false) }
        if place(url.deletingLastPathComponent()) == place(documents.appending(path: "Inbox")) { try? FileManager.default.removeItem(at: url) }
        return received
    }

    /// Makes a copy, and leaves the file itself alone.
    @concurrent static func take(_ url: URL) async throws -> ReceivedArt {
        let copy = try await ArtFiles.copy(url)
        return ReceivedArt(file: copy, size: Int64(try copy.resourceValues(forKeys: [.fileSizeKey]).fileSize ?? 0))
    }
}

/// Received art on its way to be new art of a note, which takes it once it is open.
struct ArrivingArt: Identifiable, Equatable {
    let id = UUID()
    var noteId: UUID
    var file: URL
    /// The preview it was given, or nil where it has none: that was asked already.
    var preview: Data?
}

// MARK: - What was taken out

/// An artwork this person downloaded here, to work on somewhere Solo can't see.
nonisolated struct TakenArt: Codable, Equatable, Sendable {
    var projectId: UUID
    var projectName: String
    var vaultId: UUID
    var vaultName: String
    var art: DocArt
    /// The version that was the current one then, or that their own last replacement became.
    /// What comes back was made from it, so anyone else's since is not to be written over.
    var basis: UUID
}

/// What was taken out of one instance by one person, latest first.
nonisolated enum TakenArts {
    private static let most = 50

    static func all(_ scope: String) -> [TakenArt] {
        UserDefaults.standard.data(forKey: key(scope)).flatMap { try? JSONDecoder().decode([TakenArt].self, from: $0) } ?? []
    }

    static func took(_ taken: TakenArt, _ scope: String) {
        save([taken] + all(scope).filter { $0.art.id != taken.art.id }, scope)
    }

    /// This person replaced it, from here: what they work on next goes on from that.
    static func wentOn(_ artId: UUID, to version: UUID, _ scope: String) {
        var all = all(scope)
        guard let index = all.firstIndex(where: { $0.art.id == artId }) else { return }
        all[index].basis = version
        save(all, scope)
    }

    /// A version this device had an id of its own for has the instance's.
    static func settled(_ local: UUID, as version: UUID, _ scope: String) {
        var all = all(scope)
        guard let index = all.firstIndex(where: { $0.basis == local }) else { return }
        all[index].basis = version
        save(all, scope)
    }

    /// The one a file most likely is: of the same name, or else the last one taken.
    static func likely(_ taken: [TakenArt], for name: String) -> TakenArt? {
        taken.first { fits($0.art.title, name) } ?? taken.first
    }

    /// Whether a file is called what the art is.
    static func fits(_ title: String, _ name: String) -> Bool {
        title.localizedCaseInsensitiveCompare(ArtChanges.title(of: name)) == .orderedSame
    }

    private static func key(_ scope: String) -> String { "solo.art.taken.\(scope)" }

    private static func save(_ all: [TakenArt], _ scope: String) {
        UserDefaults.standard.set(try? JSONEncoder().encode(Array(all.prefix(most))), forKey: key(scope))
    }
}

// MARK: - Asking where it goes

/// Asks about each file that was handed over, once there is someone signed in to ask.
struct AsksAboutArt: ViewModifier {
    @Environment(AppModel.self) private var model

    private var first: ReceivedArt? { model.session == nil ? nil : model.received.first }

    func body(content: Content) -> some View {
        #if os(macOS)
        content.sheet(item: Binding { first } set: { if $0 == nil, let first { model.finished(first) } }) { art in
            if let session = model.session {
                ReceivedArtSheet(received: art) { model.finished(art, keeping: $0) }
                    // One after another they are the one sheet, and each is asked about afresh.
                    .id(art.id)
                    .environment(session)
                    .environment(session.toasts)
                    .frame(width: 520, height: 560)
            }
        }
        #else
        content.task(id: first?.id) {
            // An iPad's windows have one model between them, and one of them asks.
            guard let first, model.asking != first.id, let session = model.session else { return }
            model.asking = first.id
            guard let front = await Front.controller() else {
                model.asking = nil
                return
            }
            // Over whatever is up. A page's own sheet or viewer would keep one of the root's from
            // showing, and the viewer is where the art was downloaded from in the first place.
            weak var shown: UIViewController?
            let sheet = ReceivedArtSheet(received: first) { keeping in
                shown?.dismiss(animated: true)
                model.finished(first, keeping: keeping)
            }
            let host = UIHostingController(rootView: ThemedRoot { sheet }
                .environment(session).environment(session.toasts).environment(session.navigator)
                .environment(model).environment(model.themes).preferredColorScheme(model.themes.preference.colorScheme))
            host.modalPresentationStyle = .formSheet
            // It is closed by its own Cancel, which is how it is known to be done with.
            host.isModalInPresentation = true
            shown = host
            front.present(host, animated: true)
        }
        #endif
    }
}

#if os(iOS)
@MainActor
private enum Front {
    private static var root: UIViewController? {
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        return (scenes.first { $0.activationState == .foregroundActive } ?? scenes.first)?.keyWindow?.rootViewController
    }

    /// The controller in front, once nothing is on its way in or out: the share sheet the art
    /// went out by may still be leaving as it comes back.
    static func controller() async -> UIViewController? {
        for _ in 0..<50 {
            if var front = root {
                while let next = front.presentedViewController { front = next }
                if front is UIActivityViewController {
                    front.dismiss(animated: true)
                } else if !front.isBeingPresented, !front.isBeingDismissed {
                    return front
                }
            }
            try? await Task.sleep(for: .milliseconds(100))
            if Task.isCancelled { return nil }
        }
        return nil
    }

    /// Takes away everything over the pages, for one of them to be gone to.
    static func clear() { root?.dismiss(animated: true) }
}
#endif

/// Where a file goes: in the place of an artwork, or into a note as a new one.
struct ReceivedArtSheet: View {
    @Environment(Session.self) private var session
    @Environment(\.theme) private var theme
    var received: ReceivedArt
    /// Told whether something still needs the file.
    var close: (_ keeping: Bool) -> Void

    private enum Way: Hashable { case replace, add }

    private struct Place: Identifiable, Hashable {
        var projectId: UUID
        var projectName: String
        var id: UUID
        var name: String
    }

    @State private var picture: Data?
    @State private var looked = false
    @State private var places: [Place]?
    @State private var placeId: UUID?
    @State private var store: DocVaultStore?
    @State private var way = Way.replace
    /// Whether a first design doc was looked at. What to do is only guessed from that one.
    @State private var opened = false
    @State private var artId: UUID?
    @State private var noteId: UUID?
    @State private var query = ""
    @State private var taken: [TakenArt] = []
    @State private var choosingPicture = false
    @State private var busy = false

    private var place: Place? { places?.first { $0.id == placeId } }
    private var scope: String { session.docsOffline.art.scope }

    /// The design doc's art. Out of reach and not on this device, what was taken from it is still known.
    private var art: [DocArt] {
        guard let store, store.projectId == place?.projectId, store.vaultId == placeId else { return [] }
        if store.tree != nil { return store.art }
        return taken.filter { $0.vaultId == placeId }.map(\.art)
    }

    private var chosen: DocArt? { way == .replace ? art.first { $0.id == artId } : nil }

    private var wanted: String { query.trimmingCharacters(in: .whitespaces) }

    var body: some View {
        NavigationStack {
            GroupedList {
                Section { header }.themedRow()
                if let places {
                    if places.isEmpty {
                        Text(session.offlineMode ? "\(session.siteName) can\u{2019}t be reached, and no design doc is on this device."
                            : "There is no design doc here that you can change.").foregroundStyle(theme.textSecondary).themedRow()
                    } else {
                        destination(places)
                    }
                } else {
                    ProgressView().themedRow()
                }
            }
            .themedList()
            .searchable(text: $query, prompt: way == .replace ? "Find concept art" : "Find a note")
            .navigationTitle("Concept Art")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button("Cancel") { close(false) } }
                ToolbarItem(placement: .confirmationAction) {
                    Button(way == .replace ? "Replace" : "Add") { Task { await confirm() } }
                        .disabled(busy || !looked || refusal != nil || (way == .replace ? chosen == nil : noteId == nil))
                }
            }
        }
        .picturePicker(isPresented: $choosingPicture) { data in
            if let made = await ArtPreview.make(from: data) {
                picture = made
            } else {
                session.toasts.show("That picture couldn\u{2019}t be read.", .warning)
            }
        }
        .task {
            picture = await ArtPreview.make(from: received.file)
            looked = true
        }
        .task { await findPlaces() }
        .task(id: placeId) { await openPlace() }
    }

    // MARK: Its parts

    private var header: some View {
        HStack(spacing: 14) {
            Group {
                if let picture, let image = PlatformImage(data: picture) {
                    Image(platform: image).resizable().scaledToFit()
                } else if looked {
                    Image(systemName: "paintpalette").font(.title).foregroundStyle(theme.textSecondary)
                } else {
                    ProgressView()
                }
            }
            .frame(width: 96, height: 96)
            .background(theme.surface, in: .rect(cornerRadius: 12))
            .clipShape(.rect(cornerRadius: 12))
            VStack(alignment: .leading, spacing: 4) {
                Text(received.name).font(.headline).foregroundStyle(theme.textPrimary).lineLimit(2).truncationMode(.middle)
                Text(received.size.formatted(.byteCount(style: .file))).font(.caption).foregroundStyle(theme.textSecondary)
                if let refusal {
                    Text(refusal).font(.caption).foregroundStyle(theme.error)
                } else if looked, picture == nil {
                    Text(chosen?.current.previewFileId != nil ? "No picture in this file can be read, so the preview stays as it is."
                        : "No picture in this file can be read.").font(.caption).foregroundStyle(theme.textSecondary)
                    Button("Choose a Picture\u{2026}") { choosingPicture = true }.buttonStyle(.borderless).font(.caption.weight(.medium))
                }
            }
            Spacer(minLength: 0)
        }
    }

    /// Why the instance wouldn't take it.
    private var refusal: String? {
        if received.size == 0 { return "This file is empty." }
        guard let store, store.tree != nil else { return nil }
        if !store.takesArt { return "\(session.siteName) has no file storage, which concept art needs." }
        if store.artLimit > 0, received.size > store.artLimit {
            return "This file is larger than the \(store.artLimit.formatted(.byteCount(style: .file))) this instance takes."
        }
        return nil
    }

    @ViewBuilder private func destination(_ places: [Place]) -> some View {
        Section {
            if places.count > 1 {
                Picker("Design doc", selection: $placeId) {
                    ForEach(places) { Text("\($0.projectName) \u{203A} \($0.name)").tag(UUID?.some($0.id)) }
                }
            } else if let place {
                LabeledContent("Design doc", value: "\(place.projectName) \u{203A} \(place.name)")
            }
            Picker("What to do with it", selection: $way) {
                Text("Replace").tag(Way.replace)
                Text("Add to a Note").tag(Way.add)
            }
            .pickerStyle(.segmented)
            .labelsHidden()
        }
        .themedRow()
        if store == nil {
            ProgressView().themedRow()
        } else if way == .replace {
            artwork
        } else {
            notes
        }
    }

    @ViewBuilder private var artwork: some View {
        let mine = taken.filter { $0.vaultId == placeId }
        let shown = art.filter { wanted.isEmpty || $0.title.localizedCaseInsensitiveContains(wanted) }
        // What was taken out comes first: it is what comes back.
        let order = Dictionary(mine.enumerated().map { ($1.art.id, $0) }) { first, _ in first }
        let sorted = shown.sorted {
            let ranks = (order[$0.id] ?? .max, order[$1.id] ?? .max)
            return ranks.0 != ranks.1 ? ranks.0 < ranks.1 : $0.title.localizedStandardCompare($1.title) == .orderedAscending
        }
        Section {
            ForEach(sorted) { item in
                pick(item.id == artId) { artId = item.id } label: {
                    ArtThumb(store: store, version: item.current)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(item.title).foregroundStyle(theme.textPrimary).lineLimit(1)
                        Text([order[item.id] != nil ? "You downloaded this" : nil, store?.note(item.noteId)?.name].compactMap(\.self)
                            .joined(separator: " \u{00B7} ")).font(.caption).foregroundStyle(theme.textSecondary).lineLimit(1)
                    }
                }
            }
            if sorted.isEmpty {
                Text(art.isEmpty ? "This design doc has no concept art yet." : "No concept art matches.").foregroundStyle(theme.textSecondary)
            }
        } footer: {
            if let chosen {
                if basis(of: chosen) != session.docsOffline.art.basis(of: chosen, taken: nil) {
                    Text("Someone replaced \u{201C}\(chosen.title)\u{201D} after you downloaded it. Both versions are kept, for you to choose between.")
                } else {
                    Text("The version it replaces stays in the version history."
                        + (session.isOffline ? " It is sent once \(session.siteName) can be reached." : ""))
                }
            }
        }
        .themedRow()
    }

    @ViewBuilder private var notes: some View {
        let all = store?.tree?.notes ?? []
        let shown = all.filter { wanted.isEmpty || $0.name.localizedCaseInsensitiveContains(wanted) }
            .sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
        Section {
            ForEach(shown) { note in
                pick(note.id == noteId) { noteId = note.id } label: {
                    Image(systemName: "doc.text").foregroundStyle(theme.primary).frame(width: 30)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(note.name).foregroundStyle(theme.textPrimary).lineLimit(1)
                        if let folder = note.folderId, let path = store?.folderPath(folder), !path.isEmpty {
                            Text(path).font(.caption).foregroundStyle(theme.textSecondary).lineLimit(1)
                        }
                    }
                }
            }
            if shown.isEmpty {
                Text(all.isEmpty ? (store?.loadError ?? "No notes here yet.") : "No notes match.").foregroundStyle(theme.textSecondary)
            }
        } footer: {
            Text("The note opens, and the concept art is put at its end.")
        }
        .themedRow()
    }

    private func pick(_ on: Bool, _ choose: @escaping () -> Void, @ViewBuilder label: () -> some View) -> some View {
        Button(action: choose) {
            HStack(spacing: 12) {
                label()
                Spacer(minLength: 0)
                if on { Image(systemName: "checkmark").fontWeight(.semibold).foregroundStyle(theme.primary) }
            }
            .contentShape(.rect)
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(on ? .isSelected : [])
    }

    // MARK: Looking

    private func findPlaces() async {
        taken = TakenArts.all(scope)
        let offline = session.docsOffline
        var found: [Place] = [], heard: Set<UUID> = []
        if !session.offlineMode {
            if !session.projects.hasLoaded { await session.projects.refreshProjects() }
            let projects = session.projects.ordered.filter(\.canWrite), api = session.api
            let lists = await withTaskGroup(of: (UUID, DocVaultList?).self) { group in
                for project in projects { group.addTask { (project.id, try? await api.docVaults(project.id)) } }
                var lists: [UUID: DocVaultList] = [:]
                for await (id, list) in group { lists[id] = list }
                return lists
            }
            heard = Set(lists.compactMap { $0.value == nil ? nil : $0.key })
            for project in projects {
                let list = offline.listed(lists[project.id] ?? DocVaultList(canManage: false, vaults: []), projectId: project.id)
                found += list.vaults.filter { !$0.isClosed }.map { Place(projectId: project.id, projectName: project.name, id: $0.id, name: $0.name) }
            }
        }
        if found.isEmpty {
            found = offline.vaults.filter { $0.ready && !offline.refuses($0.id) }.map {
                Place(projectId: $0.projectId, projectName: session.projects.project($0.projectId)?.name ?? $0.projectAlias, id: $0.id, name: $0.name)
            }
        }
        // The rest of a design doc that isn't here can't be seen, but what was taken from it can go back.
        // By whether anybody answered: that a request failed is known well before the instance is taken for gone.
        for item in taken where session.isOffline && !heard.contains(item.projectId) && !found.contains(where: { $0.id == item.vaultId }) {
            found.append(Place(projectId: item.projectId, projectName: item.projectName, id: item.vaultId, name: item.vaultName))
        }
        // A download that is closed to this person is in its project's list like any other.
        found.removeAll { offline.refuses($0.id) }
        let there = Set(found.map(\.id))
        taken.removeAll { !there.contains($0.vaultId) }
        placeId = TakenArts.likely(taken, for: received.name)?.vaultId ?? showing.flatMap { there.contains($0) ? $0 : nil } ?? found.first?.id
        if taken.isEmpty { way = .add }
        places = found
    }

    /// The design doc that is open, which someone who has taken nothing out is most likely at work on.
    private var showing: UUID? {
        let navigator = session.navigator
        return ([navigator.paths[navigator.tab] ?? []] + navigator.paths.values).lazy.flatMap { $0.reversed() }
            .compactMap { if case .designDocs(_, let id, _) = $0 { id } else { nil } }.first
    }

    private func openPlace() async {
        guard let place else { return }
        store = nil
        artId = nil
        noteId = nil
        let made = DocVaultStore(session: session, projectId: place.projectId, vaultId: place.id)
        await made.load()
        guard !Task.isCancelled, placeId == place.id else { return }
        store = made
        noteId = made.rememberedNote.flatMap { made.note($0)?.id }
        let here = taken.filter { $0.vaultId == place.id }, named = art.filter { TakenArts.fits($0.title, received.name) }
        // Two may have the one title: then the one that was taken out, as it is where no title fits.
        artId = (named.first { art in here.contains { $0.art.id == art.id } } ?? named.first
            ?? art.first { $0.id == TakenArts.likely(here, for: received.name)?.art.id })?.id
        if !opened {
            opened = true
            if !named.isEmpty { way = .replace }
        }
    }

    private func basis(of art: DocArt) -> UUID {
        session.docsOffline.art.basis(of: art, taken: taken.first { $0.art.id == art.id }?.basis)
    }

    // MARK: Sending

    private func confirm() async {
        guard let place else { return }
        // It may have been closed to them since it was chosen.
        if session.docsOffline.refuses(place.id) {
            session.toasts.show("You can\u{2019}t change \u{201C}\(place.name)\u{201D} any more. Choose another design doc.", .warning)
            (store, artId, noteId) = (nil, nil, nil)
            await findPlaces()
            // The same one, opened to them again meanwhile, is no change to `task(id:)`. Any other it opens itself.
            if placeId == place.id { await openPlace() }
            return
        }
        busy = true
        defer { busy = false }
        if way == .add {
            guard let noteId, let alias = session.projects.project(place.projectId)?.alias ?? session.docsOffline.vault(place.id)?.projectAlias else { return }
            session.arrivingArt = ArrivingArt(noteId: noteId, file: received.file, preview: picture)
            close(true)
            #if os(iOS)
            Front.clear()
            #endif
            session.navigator.open(.designDocs(project: alias, vaultId: place.id, noteId: noteId))
            return
        }
        guard var art = chosen else { return }
        let kept = picture == nil ? art.current.previewFileId : nil
        art.current.id = basis(of: art)
        do {
            var preview: URL?
            if let picture { preview = try await ArtFiles.write(picture, as: picture.first == 0xFF ? "preview.jpg" : "preview.png") }
            _ = try session.docsOffline.art.replace(art, with: received.file, name: received.name, size: received.size, preview: preview, kept: kept,
                                                    shared: true, in: place.id, of: place.projectId)
            close(false)
        } catch {
            session.toasts.error(error, fallback: "The file couldn\u{2019}t be kept on this device.")
        }
    }
}

/// An artwork's preview, small.
private struct ArtThumb: View {
    @Environment(\.theme) private var theme
    var store: DocVaultStore?
    var version: DocArtVersion
    @State private var picture: PlatformImage?

    var body: some View {
        Group {
            if let picture {
                Image(platform: picture).resizable().scaledToFill()
            } else {
                Image(systemName: "paintpalette").foregroundStyle(theme.textSecondary)
            }
        }
        .frame(width: 44, height: 44)
        .background(theme.surface)
        .clipShape(.rect(cornerRadius: 8))
        .task(id: version.id) { picture = await store?.picture(version) }
    }
}

// MARK: - On its way

/// Shared art that is being sent, wherever in the app the person is by now.
struct SharedArtList: View {
    @Environment(\.theme) private var theme
    @Environment(\.horizontalSizeClass) private var sizeClass
    @Environment(Session.self) private var session
    /// Laid over the whole app, where nothing says that a phone's tab bar is at its foot.
    var overTabs = false

    private var tabs: CGFloat { overTabs && sizeClass == .compact && !session.offlineMode ? 50 : 0 }

    var body: some View {
        let art = session.docsOffline.art, changes = art.changes.filter { $0.shared == true }
        VStack(spacing: 8) {
            ForEach(changes) { row($0, art) }
        }
        .frame(maxWidth: 380)
        .padding(.horizontal, 16)
        .padding(.bottom, changes.isEmpty ? 0 : 12 + tabs)
        .frame(maxWidth: .infinity, alignment: .trailing)
        .animation(.snappy(duration: 0.25), value: changes.map(\.id))
    }

    private func row(_ change: ArtChange, _ art: OfflineArt) -> some View {
        let share = art.sent(of: change)
        // Closed to this person after it was handed over. It goes on by itself if that changes, from where it was.
        let closed = session.docsOffline.refuses(change.vaultId)
        let problem = change.error ?? (closed ? "You can\u{2019}t change this design doc any more. The file is kept on this device." : nil)
        return VStack(alignment: .leading, spacing: 8) {
            Text(change.title).font(.subheadline.weight(.semibold)).foregroundStyle(theme.textPrimary).lineLimit(1).truncationMode(.middle)
            Text(problem ?? (session.isOffline ? "Kept on this device until \(session.siteName) can be reached."
                : share.map { "Uploading \u{00B7} \($0.formatted(.percent.precision(.fractionLength(0))))" } ?? "Waiting to upload\u{2026}"))
                .font(.caption).foregroundStyle(problem != nil ? theme.error : theme.textSecondary).monospacedDigit()
                .fixedSize(horizontal: false, vertical: true)
            if problem != nil {
                HStack {
                    Button("Discard") { art.discard(change.id) }
                    Spacer()
                    if !closed { Button("Try Again") { art.retry(change.id) } }
                }
                .buttonStyle(.borderless)
                .font(.subheadline.weight(.medium))
            } else if !session.isOffline {
                ProgressView(value: share ?? 0)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(14)
        .glassEffect(.regular, in: .rect(cornerRadius: 20))
        .transition(.move(edge: .bottom).combined(with: .opacity))
    }
}
