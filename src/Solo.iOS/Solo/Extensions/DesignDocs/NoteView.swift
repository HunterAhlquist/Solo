import SwiftUI

/// One note, live: it reads as what its Markdown means, and a tap in the text
/// starts typing there — there is no separate mode for editing. Everyone
/// else's changes arrive as they are made.
struct NoteView: View {
    @Environment(Session.self) private var session
    @Environment(\.theme) private var theme
    @Environment(\.openURL) private var openURL
    @Environment(\.horizontalSizeClass) private var sizeClass
    var store: DocVaultStore
    var note: DocNote
    var mayWrite: Bool
    var author: String?
    var onOpenNote: (UUID) -> Void
    /// How far in from the page's trailing edge the design doc's tree would come if it were
    /// out, where it is not out beside the note already: where the note's ground fades to.
    var trailingPane: CGFloat = 0
    /// How far in from the page's trailing edge the tree's button comes, where it stands over
    /// the note's corner by itself: the head of a note that reaches that far is kept short of it.
    var trailingButton: CGFloat = 0
    /// How wide the app's sidebar is when it is out, as last seen; a usual width until then.
    @State private var sidebarWidth: CGFloat = 300

    @State private var sync: DocSync?
    @State private var proxy = NoteEditorProxy()
    /// True while the note is being typed in: from the tap that puts the caret down until the keyboard goes away.
    @State private var typing = false
    @State private var prompt: TextPrompt?
    @State private var confirmation: Confirmation?
    /// The note's name as it is being written at the head of the note. It is kept here and
    /// not with the field: the head is a view the editor sizes when this view is drawn, and
    /// a name that grows onto a second line has to be given the room.
    @State private var title = ""
    @State private var pickingNote = false
    @State private var pickingTask = false
    /// The page's to say, since on a phone what asks for them is in the page's menu.
    @Binding var showingAttachments: Bool
    #if os(iOS)
    @State private var pickingPhoto = false
    #endif
    @State private var pickingFiles = false
    /// Files dropped, pasted or picked, being asked about.
    @State private var adding: NoteFiles?
    /// All of those there have been since the sheet came up, to clear up after.
    @State private var asked: [NoteFile] = []
    @State private var uploading = false
    @State private var newSketch: SketchModel?

    /// The note's text as it stands: the shared document once it has arrived,
    /// the last saved copy until then.
    private var text: String {
        guard let sync else { return note.markdown }
        _ = sync.remoteRevision
        if let imported = sync.unseededMarkdown { return imported }
        let live = sync.shared.string()
        return live.isEmpty && !sync.synced ? note.markdown : live
    }

    private var canWrite: Bool { sync?.canWrite ?? false }

    var body: some View {
        let text = text
        // Read here, so that this is drawn again as the name is written: handing the field a
        // binding reads nothing, and it is this view's drawing that has the editor size the head.
        let _ = title
        GeometryReader { geometry in
            if let sync {
                // Edge to edge, under the bars: the note is one sheet that passes behind their glass.
                SyncedTextEditor(sync: sync, proxy: proxy, revision: sync.remoteRevision, editable: sync.canWrite, fallback: note.markdown,
                                 accent: PlatformColor(theme.primary), media: editorMedia, mediaRevision: mediaRevision,
                                 presence: sync.awareness.revision,
                                 header: AnyView(header(clear: headClearance(geometry)).environment(\.theme, theme).environment(session)),
                                 insets: geometry.safeAreaInsets,
                                 layout: store.noteLayout, onLink: follow, onFiles: ask) {
                    typing = $0
                }
                .ignoresSafeArea()
                .background {
                    NoteGround(leading: geometry.safeAreaInsets.leading, trailing: geometry.safeAreaInsets.trailing,
                               sidebar: sidebarWidth, pane: trailingPane, fades: sizeClass == .regular, layout: store.noteLayout)
                        .ignoresSafeArea()
                }
                .onChange(of: geometry.safeAreaInsets.leading, initial: true) { _, inset in
                    if inset > 0 { sidebarWidth = inset }
                }
            } else {
                ProgressView().frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
        .safeAreaInset(edge: .bottom, spacing: 0) { ArtUploadList(uploads: store.uploads) }
        .safeAreaInset(edge: .bottom, spacing: 0) {
            // The tools for writing are there while writing, and out of the way of reading.
            if typing, canWrite {
                formatBar
                    .transition(.move(edge: .bottom).combined(with: .opacity))
            }
        }
        .animation(.snappy(duration: 0.25), value: typing)
        #if os(macOS)
        .focusedSceneValue(\.noteLayout, Binding(get: { store.noteLayout }, set: { store.noteLayout = $0 }))
        #endif
        .toolbar {
            // A phone's bar has room for little, and a menu of everything else at its end: there
            // the note's attachments are in that menu (`DesignDocsView.toolbar`), and this one
            // is the outline and nothing more — and is not there for a note with no headings
            // to go to.
            let narrow = sizeClass == .compact
            ToolbarItemGroup(placement: .primaryAction) {
                let outline = DocMarkdown.outline(text)
                if !narrow || !outline.isEmpty {
                    Menu(narrow ? "Outline" : "Note", systemImage: "list.bullet.indent") {
                        if !outline.isEmpty {
                            Section("Outline") {
                                ForEach(Array(outline.enumerated()), id: \.offset) { _, entry in
                                    Button(String(repeating: "   ", count: max(0, entry.heading.level - 1)) + entry.heading.text) {
                                        proxy.scroll(toLine: entry.line)
                                    }
                                }
                            }
                        }
                        if !narrow {
                            Button("Attachments", systemImage: "paperclip") { showingAttachments = true }
                            Section { NoteLayoutMenu(store: store) }
                        }
                    }
                }
                if typing {
                    // Also the way out with a hardware keyboard, which has nothing to dismiss.
                    Button("Done") { proxy.dismissKeyboard() }
                        .fontWeight(.semibold)
                }
            }
        }
        .task {
            let fresh = DocSync(session: session, projectId: store.projectId, documentId: note.id, mayWrite: mayWrite,
                                vaultId: store.vaultId)
            let api = session.api, projectId = store.projectId, vaultId = store.vaultId, noteId = note.id
            fresh.onSavedCopy = { [store] markdown, seq in
                try? await api.saveDocCopy(projectId, vaultId, noteId, markdown: markdown, seq: seq)
                // The instance tells everyone else the tree changed, not the one who changed it.
                await store.load()
            }
            sync = fresh
            await fresh.start()
        }
        .onDisappear {
            let leaving = sync
            Task { await leaving?.stop() }
        }
        .onChange(of: sync?.canWrite) { _, writable in
            if writable == false, typing { proxy.dismissKeyboard() }
        }
        .textPrompt($prompt)
        .confirmation($confirmation)
        .onChange(of: note.name, initial: true) { _, name in title = name }
        .sheet(isPresented: $pickingNote) {
            DocLinkPicker(projectId: store.projectId, preferredVault: store.vaultId) { proxy.insert($0) }
        }
        .sheet(isPresented: $pickingTask) {
            TaskPickerSheet(title: "Link a task", projectId: store.projectId, onPickTask: { task, board in
                let serial = TaskReference(projectAlias: board.projectAlias, boardAlias: board.alias, number: task.number).serial
                proxy.insert("[\(serial)](/docs/task/\(task.id.compact))")
            })
        }
        .sheet(isPresented: $showingAttachments) {
            DocAttachmentsSheet(store: store, note: note, canWrite: canWrite, liveText: text, context: mediaContext,
                                onInsert: canWrite ? { proxy.insert("![[\($0)]]", ownLine: true) } : nil,
                                onDeleted: { targets in removeEmbeds(targets.map { "![[\($0)]]" }) })
        }
        #if os(iOS)
        .picturePicker(isPresented: $pickingPhoto) { await upload($0) }
        #endif
        .filesPicker(isPresented: $pickingFiles) { urls in ask(about: urls.map { NoteFile($0) }, at: proxy.place()) }
        .sheet(item: $adding, onDismiss: {
            // Those that were sent have handed their copies over by now.
            asked.forEach { $0.discard() }
            asked = []
        }) { files in
            NoteFilesSheet(store: store, adding: files, noteId: note.id) { send($0, from: files) }.asSheet(least: 0)
        }
        .task(id: Arrival(id: session.arrivingArt?.noteId == note.id ? session.arrivingArt?.id : nil, ready: canWrite && store.takesArt)) {
            guard canWrite, store.takesArt, let art = session.arrivingArt, art.noteId == note.id else { return }
            session.arrivingArt = nil
            store.addArt(art.file, to: note.id, preview: .some(art.preview), owned: true) { proxy.insert("![[\($0)]]", ownLine: true, atEnd: true) }
        }
        .fullScreenCover(item: $newSketch, onDismiss: { store.sketchChanged() }) { SketchEditor(model: $0).withoutBackdropPicture() }
    }

    // MARK: Pictures

    /// What a row of this note's pictures needs: the vault, and the ways it changes the note.
    private var mediaContext: NoteMediaContext {
        NoteMediaContext(store: store, note: note, canWrite: canWrite, removeEmbeds: removeEmbeds, openNote: onOpenNote)
    }

    /// Everything that changes what the editor's rows show. Which pictures and sketches there
    /// are, and not the order they are listed in: drawing in a sketch moves it up the list.
    private var mediaRevision: Int {
        var hasher = Hasher()
        hasher.combine(Set(store.images.map(\.id)))
        hasher.combine(Set(store.sketches.map(\.id)))
        hasher.combine(Set(store.art.map(\.id)))
        hasher.combine(canWrite)
        hasher.combine(theme.primary)
        // Pictures are drawn to the text's size, as the web's are.
        hasher.combine(store.noteLayout.scale)
        return hasher.finalize()
    }

    /// The editor is UIKit, so its rows are handed to it ready-made, with the
    /// environment a view of this app expects.
    private var editorMedia: NoteEditorMedia {
        let context = mediaContext, session = session, theme = theme, scale = store.noteLayout.factor
        return NoteEditorMedia(
            size: { row in
                guard let refs = DocMarkdown.mediaRow(row), let entries = context.entries(refs) else { return nil }
                return NoteMediaStack.size(count: entries.count, scale: scale)
            },
            row: { row in
                guard let refs = DocMarkdown.mediaRow(row), let entries = context.entries(refs) else { return nil }
                return AnyView(NoteMediaStack(entries: entries, context: context, scale: scale)
                    .environment(session)
                    .environment(session.navigator)
                    .environment(session.toasts)
                    .environment(\.theme, theme)
                    .tint(theme.primary))
            })
    }

    // MARK: Header

    /// When the note was last edited, and by whom, where it has been.
    private var edited: String? {
        note.lastEditedAt.map { "Edited \($0.relative)\(author.map { " by \($0)" } ?? "")" }
    }

    /// How much of the head's trailing end the tree's button stands over. The head is as wide
    /// as the column of text, which is short of the button on a wide page and under it where
    /// the column runs to the page's edge: a phone opened out, or margins set to none.
    private func headClearance(_ geometry: GeometryProxy) -> CGFloat {
        guard trailingButton > 0 else { return 0 }
        let insets = geometry.safeAreaInsets
        let width = geometry.size.width + insets.leading + insets.trailing
        let column = NoteColumn.span(width: width, leading: insets.leading, trailing: insets.trailing, layout: store.noteLayout)
        return max(0, column.upperBound - (width - insets.trailing - trailingButton))
    }

    private func header(clear: CGFloat) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            NoteTitle(name: note.name, draft: $title, editable: mayWrite, rename: rename)
            // How the note stands changes as it is typed in — saved, sending, saved — and a
            // status that wrapped on a narrow screen moved the whole note down a line and
            // back under the hand writing it. So each thing said here is a line of its own
            // and there are always two of them, each behind an icon: how it stands, then who
            // last edited it and when, with room for a name.
            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 8) {
                    if let sync {
                        Label(sync.statusText, systemImage: statusSymbol(sync))
                            .lineLimit(1)
                    }
                    if uploading {
                        ProgressView().controlSize(.mini)
                    }
                    Spacer(minLength: 0)
                    if let sync { NotePresence(entries: sync.present, slots: sync.colorSlots) }
                }
                // There before anyone has edited the note, unseen: the line it will be said
                // on is already taken.
                Label(edited ?? " ", systemImage: "clock")
                    .lineLimit(1)
                    .opacity(edited == nil ? 0 : 1)
                    .accessibilityHidden(edited == nil)
            }
            .labelStyle(NoteStatusLabelStyle())
            .font(.caption)
            .foregroundStyle(theme.textSecondary)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        // In line with the text below, which sits this far in.
        .padding(.leading, 19)
        .padding(.trailing, max(19, clear))
        .padding(.top, 8)
    }

    /// Gives the note the name written at its head. Wiki links name a note by its path, so a
    /// new name orphans them: where there are any, that is said first, as it is when the
    /// note is renamed from the tree.
    private func rename(to name: String) {
        guard let node = store.node(note.id), name != node.name else { return }
        Task {
            let references = await store.renameImpact(node.id)
            guard references > 0 else {
                await store.rename(node, to: name)
                // Refused, the head goes back to the name the note still has.
                title = store.note(note.id)?.name ?? note.name
                return
            }
            confirmation = Confirmation(
                title: "Links keep their old path",
                message: "\(references) \(references == 1 ? "note" : "notes") may link to this name. "
                    + "Renaming leaves those wiki links unresolved.",
                action: "Rename",
                onCancel: { title = note.name }) {
                await store.rename(node, to: name)
                title = store.note(note.id)?.name ?? note.name
            }
        }
    }

    /// An icon in a column of its own width, so the two lines of a note's status start in
    /// line with one another whatever their icons are.
    private struct NoteStatusLabelStyle: LabelStyle {
        func makeBody(configuration: Configuration) -> some View {
            HStack(spacing: 6) {
                configuration.icon.frame(width: 16)
                configuration.title
            }
        }
    }

    private func statusSymbol(_ sync: DocSync) -> String {
        if sync.deleted { return "trash" }
        if !sync.synced { return "arrow.triangle.2.circlepath" }
        if sync.hasPending { return "arrow.up.circle" }
        return sync.canWrite ? "checkmark.circle" : "eye"
    }

    // MARK: Links

    /// Follows a link tapped in the note: to another note, a heading of this
    /// one, a task, somewhere else in the app, or out to the web.
    private func follow(_ destination: String) {
        // `[[Note]]`, and a plain link to a note's file, name a note in this design doc.
        if destination.hasPrefix("wiki:") || destination.wholeMatch(of: /[^:#?]+\.md(?:#.*)?/.ignoresCase()) != nil {
            var target = destination.hasPrefix("wiki:") ? String(destination.dropFirst(5)) : destination
            var heading: String?
            if let hash = target.firstIndex(of: "#") {
                heading = String(target[target.index(after: hash)...])
                target = String(target[..<hash])
            }
            guard let found = store.resolveNote(target, from: note) else {
                session.toasts.show("That note doesn't exist in this design doc.", .info)
                return
            }
            if found.id == note.id {
                scroll(toHeading: heading)
            } else {
                onOpenNote(found.id)
            }
            return
        }
        guard let url = URL(string: destination, relativeTo: session.api.baseURL)?.absoluteURL else { return }
        // A note's own address: stay in this design doc when it is one of its notes.
        if url.host() == session.api.baseURL.host(), let address = NoteAddress.read(url.path()), store.note(address.id) != nil {
            if address.id == note.id {
                scroll(toHeading: url.fragment(percentEncoded: false))
            } else {
                onOpenNote(address.id)
            }
            return
        }
        if ExtensionLinks.open(url, session: session) { return }
        if let route = SoloLinks.route(for: url, instance: session.api.baseURL) {
            session.navigator.open(route)
        } else if let scheme = url.scheme?.lowercased(), ["http", "https", "mailto"].contains(scheme) {
            openURL(url)
        }
    }

    /// Art another app handed over for this note, and whether the note can take it yet.
    private struct Arrival: Equatable {
        var id: UUID?
        var ready: Bool
    }

    private func scroll(toHeading wanted: String?) {
        guard let wanted, let entry = DocMarkdown.outline(text).first(where: {
            $0.heading.slug == wanted || $0.heading.text.caseInsensitiveCompare(wanted) == .orderedSame
        }) else { return }
        proxy.scroll(toLine: entry.line)
    }

    // MARK: Writing

    private var formatBar: some View {
        #if os(iOS)
        NoteFormatBar(proxy: proxy, onLinkNote: { pickingNote = true }, onLinkTask: { pickingTask = true }, onSketch: newSketchPrompt,
                      onFiles: { pickingFiles = true }, onPhoto: { pickingPhoto = true }, onAttachments: { showingAttachments = true })
        #else
        NoteFormatBar(proxy: proxy, onLinkNote: { pickingNote = true }, onLinkTask: { pickingTask = true }, onSketch: newSketchPrompt,
                      onFiles: { pickingFiles = true }, onAttachments: { showingAttachments = true })
        #endif
    }

    /// Asks what files are to become in the note, along with any still being asked about.
    private func ask(about files: [NoteFile], at place: NotePlace?) {
        guard canWrite else { return files.forEach { $0.discard() } }
        asked += files
        if let adding { adding.files += files } else { adding = NoteFiles(files, at: place) }
    }

    /// Sends files as what each was confirmed to be. Their embeds go one under another where
    /// they were dropped, each when it has arrived.
    private func send(_ files: [(file: NoteFile, use: NoteFileUse)], from adding: NoteFiles) {
        let place = adding.place
        let insert: (String) -> Bool = { path in place.map { proxy.insert("![[\(path)]]", at: $0) } ?? proxy.insert("![[\(path)]]", ownLine: true) }
        var images: [(name: String, data: Data)] = []
        for (file, use) in files {
            // Read already, where it could be; where not, the upload asks for a picture.
            let preview: Data?? = file.picture.map { .some($0) }
            switch use {
            case .image:
                if let picture = file.picture { images.append((file.name, picture)) }
            case .art:
                if let received = file.handOver() { store.addArt(received.file, to: note.id, preview: preview, owned: true, insert: insert) }
            case .replace(let id):
                guard var art = store.art.first(where: { $0.id == id }).map({ adding.asSeen($0, after: store.uploads.steps) }), let received = file.handOver() else { continue }
                // Made from the version that was taken out, where it was: anyone else's since is not to be written over.
                let offline = session.docsOffline.art
                let taken = TakenArts.all(offline.scope).first { $0.art.id == id }?.basis
                art.current.id = offline.basis(of: art, taken: taken)
                store.replaceArt(art, with: received.file, preview: preview, owned: true)
            }
        }
        guard !images.isEmpty else { return }
        uploading = true
        Task {
            for image in images {
                let png = image.data.first != 0xFF
                guard let stored = await store.uploadImage(to: note.id, name: NoteFileUses.imageName(image.name, png: png), data: image.data,
                                                           contentType: png ? "image/png" : "image/jpeg") else { continue }
                if !insert(stored.path) { session.toasts.show("\u{201C}\(image.name)\u{201D} was added. Insert it from Attachments.", .info) }
            }
            uploading = false
        }
    }

    private func newSketchPrompt() {
        prompt = TextPrompt(title: "New sketch", placeholder: "Name") { name in
            guard let sketch = await store.createSketch(in: note.id, name: name) else { return }
            proxy.insert("![[\(sketch.path)]]", ownLine: true)
            newSketch = SketchModel(session: session, projectId: store.projectId, vaultId: store.vaultId, sketch: sketch,
                                    mayWrite: mayWrite)
        }
    }

    #if os(iOS)
    /// The instance takes PNG, JPEG and WebP up to 2,560 pixels a side; a photo
    /// from the library is usually larger and often HEIC, so it is redrawn.
    private func upload(_ data: Data) async {
        uploading = true
        defer { uploading = false }
        guard let encoded = DocImageEncoder.jpeg(from: data) else {
            session.toasts.show("That image couldn't be read.", .warning)
            return
        }
        guard let stored = await store.uploadImage(to: note.id, name: "Photo.jpg", data: encoded, contentType: "image/jpeg")
        else { return }
        proxy.insert("![[\(stored.path)]]", ownLine: true)
    }
    #endif

    /// Takes embeds out of the note, each given as the exact text the note wrote for it.
    private func removeEmbeds(_ sources: [String]) {
        guard let sync, sync.canWrite, !sources.isEmpty else { return }
        var changed = false
        for source in Set(sources) where !source.isEmpty {
            while true {
                let current = sync.shared.string()
                guard let range = current.range(of: source) else { break }
                let start = current.utf16.distance(from: current.utf16.startIndex, to: range.lowerBound)
                sync.shared.replaceText(start: start, length: source.utf16.count, with: "")
                changed = true
            }
        }
        if changed { sync.changedOutsideEditor() }
    }
}

/// A note's name at the head of it, which is where it is changed: a click or a tap in it
/// starts writing, and Return or leaving it gives the note the new name. Escape, on a
/// keyboard that has one, leaves it as it was. To someone who may not write in the design
/// doc it is only the name.
private struct NoteTitle: View {
    @Environment(\.theme) private var theme
    var name: String
    @Binding var draft: String
    var editable: Bool
    var rename: (String) -> Void

    @FocusState private var focused: Bool

    // A size over the page's own titles: it is the note's, and the biggest thing in it. A
    // Mac's largest text style is smaller than an iPhone's second largest.
    private var font: Font {
        #if os(macOS)
        .system(size: 30, weight: .bold)
        #else
        .largeTitle.weight(.bold)
        #endif
    }

    var body: some View {
        if editable {
            // Down the page, so a long name wraps as it did when it was only shown.
            TextField("Untitled", text: $draft, axis: .vertical)
                .textFieldStyle(.plain)
                .lineLimit(1...3)
                .font(font)
                .foregroundStyle(theme.textPrimary)
                .focused($focused)
                .submitLabel(.done)
                .onSubmit { focused = false }
                .onChange(of: draft) { _, written in
                    // A field that grows down the page takes Return as a new line: here it
                    // is the end of the name.
                    guard written.contains(where: \.isNewline) else { return }
                    draft = written.filter { !$0.isNewline }
                    focused = false
                }
                .onChange(of: focused) { _, focused in
                    if !focused { commit() }
                }
                #if os(macOS)
                .onExitCommand {
                    draft = name
                    focused = false
                }
                #endif
                .accessibilityLabel("Note name")
        } else {
            Text(name)
                .font(font)
                .foregroundStyle(theme.textPrimary)
                .lineLimit(3)
        }
    }

    private func commit() {
        let wanted = String(draft.trimmingCharacters(in: .whitespacesAndNewlines).prefix(FieldLimits.itemName))
        // Emptied, or left as it was: the note keeps its name.
        guard !wanted.isEmpty, wanted != name else {
            draft = name
            return
        }
        draft = wanted
        rename(wanted)
    }
}

/// Who else has the note open; a ring marks someone typing in it.
struct NotePresence: View {
    @Environment(\.theme) private var theme
    @Environment(\.colorScheme) private var colorScheme
    var entries: [TopicPresenceEntry]
    /// Each person's colour slot, where it is known.
    var slots: [UUID: Int] = [:]

    var body: some View {
        if !entries.isEmpty {
            HStack(spacing: 4) {
                ForEach(entries.prefix(4), id: \.userId) { entry in
                    // Ringed in the colour their caret and their pen are drawn in, as on the web:
                    // the ring is what says whose a cursor is.
                    UserAvatar(userId: entry.userId, name: entry.displayName, hasPicture: true, size: 22)
                        .padding(2.5)
                        .overlay(Circle().strokeBorder(ring(entry.userId), lineWidth: 2.5))
                }
            }
            .accessibilityElement()
            .accessibilityLabel("\(entries.count) other \(entries.count == 1 ? "person" : "people") here: "
                + entries.map { ($0.displayName ?? "Someone") + ($0.mode == .editing ? ", editing" : "") }.joined(separator: "; "))
        }
    }

    private func ring(_ userId: UUID) -> Color {
        guard let slot = slots[userId] else { return theme.textSecondary }
        return Color(platform: PresenceColor.color(PresenceColor.css(slot: slot), dark: colorScheme == .dark))
    }
}

// MARK: - Linking a note

/// Picks a note — and optionally one of its headings — and hands back a link
/// to it by address, which keeps working after the note is renamed or moved.
struct DocLinkPicker: View {
    @Environment(Session.self) private var session
    @Environment(\.dismiss) private var dismiss
    @Environment(\.theme) private var theme
    var projectId: UUID
    var preferredVault: UUID?
    var onPick: (String) -> Void

    @State private var vaults: [DocVault]?
    @State private var vaultId: UUID?
    @State private var notes: [DocNote] = []
    @State private var query = ""

    private var shown: [DocNote] {
        let wanted = query.trimmingCharacters(in: .whitespaces)
        return notes.filter { wanted.isEmpty || $0.name.localizedCaseInsensitiveContains(wanted) }
            .sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    var body: some View {
        NavigationStack {
            GroupedList {
                if let vaults {
                    if vaults.isEmpty {
                        Text("This project has no open design docs.").foregroundStyle(theme.textSecondary)
                    } else {
                        if vaults.count > 1 {
                            Picker("Design doc", selection: $vaultId) {
                                ForEach(vaults) { Text($0.name).tag(UUID?.some($0.id)) }
                            }
                        }
                        Section {
                            ForEach(shown) { note in
                                HStack {
                                    Button {
                                        choose(note, nil)
                                    } label: {
                                        Label(note.name, systemImage: "doc.text")
                                            .foregroundStyle(theme.textPrimary)
                                            .frame(maxWidth: .infinity, alignment: .leading)
                                            .contentShape(.rect)
                                    }
                                    .buttonStyle(.plain)
                                    if !note.headings.isEmpty {
                                        Menu("Link to a heading in \(note.name)", systemImage: "number") {
                                            ForEach(note.headings, id: \.slug) { heading in
                                                Button(heading.text) { choose(note, heading) }
                                            }
                                        }
                                        .labelStyle(.iconOnly)
                                    }
                                }
                            }
                            if shown.isEmpty {
                                Text(notes.isEmpty ? "No notes here yet." : "No notes match.")
                                    .foregroundStyle(theme.textSecondary)
                            }
                        } footer: {
                            Text("Tap a note to link to it, or # to link to one of its headings.")
                        }
                        .themedRow()
                    }
                } else {
                    ProgressView()
                }
            }
            .themedList()
            .searchable(text: $query, prompt: "Find a note")
            .navigationTitle("Link a doc")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) {
                    Button("Cancel") { dismiss() }
                }
            }
        }
        .task {
            let open = ((try? await session.api.docVaults(projectId))?.vaults ?? []).filter { !$0.isClosed }
            vaults = open
            vaultId = open.first { $0.id == preferredVault }?.id ?? open.first?.id
        }
        .task(id: vaultId) {
            guard let vaultId else { return }
            notes = (try? await session.api.docTree(projectId, vaultId))?.notes ?? []
        }
    }

    private func choose(_ note: DocNote, _ heading: DocHeading?) {
        let label = (heading.map { "\(note.name) › \($0.text)" } ?? note.name)
            .replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "[", with: "\\[")
            .replacingOccurrences(of: "]", with: "\\]")
        onPick("[\(label)](\(NoteAddress.url(note.id, heading: heading?.slug)))")
        dismiss()
    }
}

// MARK: - Attachments

/// One image, sketch or artwork in the vault, with where it is used.
private struct AttachmentItem: Identifiable {
    var id: UUID
    var image: DocImage?
    var sketch: DocSketch?
    var art: DocArt?
    var path: String
    var ownerId: UUID?
    var ownerName: String?
    var embeddedIn: Set<UUID> = []
    /// The raw embed targets in the open note that mean this attachment.
    var targets: [String] = []

    var kind: String { art != nil ? "concept art" : sketch != nil ? "sketch" : "image" }
    var symbol: String { art != nil ? "paintpalette" : sketch != nil ? "scribble.variable" : "photo" }
    var name: String { art?.title ?? path.split(separator: "/").last.map(String.init) ?? path }
}

/// Every image, sketch and artwork in the design doc: what this note uses, what the
/// rest of the vault holds, and what nothing embeds any more.
struct DocAttachmentsSheet: View {
    @Environment(Session.self) private var session
    @Environment(\.dismiss) private var dismiss
    @Environment(\.theme) private var theme
    var store: DocVaultStore
    var note: DocNote
    var canWrite: Bool
    /// The open note's text, which is ahead of its saved copy.
    var liveText: String
    var context: NoteMediaContext
    var onInsert: ((String) -> Void)?
    var onDeleted: ([String]) -> Void

    @State private var items: [AttachmentItem]?
    @State private var confirmation: Confirmation?
    @State private var viewing: DocImage?
    @State private var drawing: SketchModel?
    @State private var opened: DocArt?
    @State private var prompt: TextPrompt?
    @Namespace private var zoom

    var body: some View {
        NavigationStack {
            GroupedList {
                if let items {
                    let here = items.filter { $0.ownerId == note.id || $0.embeddedIn.contains(note.id) }
                    let elsewhere = items.filter { !($0.ownerId == note.id || $0.embeddedIn.contains(note.id)) }
                    if items.isEmpty {
                        Text("This design doc has no images, sketches or concept art yet.").foregroundStyle(theme.textSecondary)
                    }
                    if !here.isEmpty {
                        Section("In this note") { ForEach(here) { row($0) } }.themedRow()
                    }
                    if !elsewhere.isEmpty {
                        Section("Elsewhere in this design doc") { ForEach(elsewhere) { row($0) } }.themedRow()
                    }
                } else {
                    ProgressView()
                }
            }
            .themedList()
            .navigationTitle("Attachments")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("Done") { dismiss() }
                }
            }
            .confirmation($confirmation)
            .textPrompt($prompt)
            .fullScreenCover(item: $viewing) { image in
                DocPictureLoader(image: image, store: store).withoutBackdropPicture()
            }
            .fullScreenCover(item: $drawing) { SketchEditor(model: $0).withoutBackdropPicture() }
            .fullScreenCover(item: $opened, onDismiss: { Task { await load() } }) { art in
                // No text of the note's goes with it, so there is no embed to take out.
                NoteMediaViewer(entries: [NoteMediaEntry(id: art.id.compact, ref: DocEmbedRef(source: "", target: art.path), embed: .art(art))],
                                context: context, current: art.id.compact, zoom: zoom) { _ in }
                    .withoutBackdropPicture()
            }
        }
        .task { await load() }
    }

    private func row(_ item: AttachmentItem) -> some View {
        Button {
            if let art = item.art {
                opened = art
            } else if let image = item.image {
                viewing = image
            } else if let sketch = item.sketch {
                drawing = SketchModel(session: session, projectId: store.projectId, vaultId: store.vaultId, sketch: sketch,
                                      mayWrite: canWrite)
            }
        } label: {
            HStack(spacing: 12) {
                Image(systemName: item.symbol)
                    .font(.title3)
                    .foregroundStyle(theme.primary)
                    .frame(width: 30)
                VStack(alignment: .leading, spacing: 2) {
                    Text(item.name).foregroundStyle(theme.textPrimary).lineLimit(1)
                    Text(detail(item)).font(.caption).foregroundStyle(theme.textSecondary).lineLimit(1)
                }
                Spacer(minLength: 0)
                if item.embeddedIn.isEmpty {
                    Text("Not embedded")
                        .font(.caption2.weight(.medium))
                        .padding(.horizontal, 8).padding(.vertical, 3)
                        .background(theme.surface, in: .capsule)
                        .foregroundStyle(theme.textSecondary)
                }
                // Into the note where its caret was, on a line of its own. A swipe and a context
                // menu had it too, which a Mac's list has no swipe for and nobody thinks to open.
                if let onInsert {
                    Button {
                        onInsert(item.path)
                        dismiss()
                    } label: {
                        Label("Insert", systemImage: "text.insert")
                            .font(.subheadline.weight(.medium))
                            .foregroundStyle(theme.primary)
                    }
                    .buttonStyle(.borderless)
                    .accessibilityLabel("Insert \(item.name) into the note")
                }
            }
            .contentShape(.rect)
        }
        .buttonStyle(.plain)
        .swipeActions(edge: .trailing) {
            if canWrite {
                // Red said outright: left to the app's tint it is the accent, with white on it.
                Button("Delete", systemImage: "trash", role: .destructive) { confirmDelete(item) }
                    .tint(theme.error)
            }
        }
        .swipeActions(edge: .leading) {
            if let onInsert {
                Button("Insert", systemImage: "text.insert") {
                    onInsert(item.path)
                    dismiss()
                }
                .tint(theme.fill)
            }
        }
        .contextMenu {
            if let onInsert {
                Button("Insert into note", systemImage: "text.insert") {
                    onInsert(item.path)
                    dismiss()
                }
            }
            if canWrite, let art = item.art {
                Button("Rename", systemImage: "pencil") { rename(art) }
            }
            if canWrite {
                Button("Delete", systemImage: "trash", role: .destructive) { confirmDelete(item) }
            }
        }
    }

    private func rename(_ art: DocArt) {
        prompt = TextPrompt(title: "Rename concept art", placeholder: "Title", initial: art.title, action: "Rename") { title in
            await store.renameArt(art, to: title)
            await load()
        }
    }

    private func detail(_ item: AttachmentItem) -> String {
        var parts: [String] = []
        if let image = item.image, image.width > 0 { parts.append("\(image.width) × \(image.height)") }
        if item.sketch != nil { parts.append("Sketch") }
        if let art = item.art {
            parts.append("\(art.current.type.uppercased()) \(art.current.size.formatted(.byteCount(style: .file)))".trimmingCharacters(in: .whitespaces))
            if !art.conflicts.isEmpty { parts.append("Two versions to choose from") }
        }
        if let owner = item.ownerName, item.ownerId != note.id { parts.append("from \(owner)") }
        return parts.joined(separator: " · ")
    }

    private func load() async {
        await store.load()
        var embeds = await store.embeds()
        embeds[note.id] = DocMarkdown.embedTargets(liveText)

        var found: [UUID: AttachmentItem] = [:]
        for image in store.images {
            let owner = DocMarkdown.owner(ofPath: image.path).flatMap { store.note($0) }
            found[image.id] = AttachmentItem(id: image.id, image: image, path: image.path, ownerId: owner?.id, ownerName: owner?.name)
        }
        for sketch in store.sketches {
            found[sketch.id] = AttachmentItem(id: sketch.id, sketch: sketch, path: sketch.path, ownerId: sketch.noteId,
                                              ownerName: store.note(sketch.noteId)?.name)
        }
        for art in store.art {
            found[art.id] = AttachmentItem(id: art.id, art: art, path: art.path, ownerId: art.noteId, ownerName: store.note(art.noteId)?.name)
        }
        for (noteId, raws) in embeds {
            for raw in raws {
                let target = DocMarkdown.target(raw)
                let hit = target.lowercased().hasSuffix(".sketch")
                    ? store.resolveSketch(target, from: noteId)?.id
                    : target.lowercased().hasSuffix(".art") ? store.resolveArt(target, from: store.note(noteId))?.id
                    : store.resolveImage(target, from: store.note(noteId))?.id
                guard let hit else { continue }
                found[hit]?.embeddedIn.insert(noteId)
                if noteId == note.id { found[hit]?.targets.append(raw) }
            }
        }
        items = found.values.sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    private func confirmDelete(_ item: AttachmentItem) {
        let others = item.embeddedIn.filter { $0 != note.id }.count
        var consequence = "It isn't embedded in any note."
        if !item.embeddedIn.isEmpty {
            consequence = (item.embeddedIn.contains(note.id) ? "Its embeds in this note are removed. " : "")
                + (others > 0 ? "\(others) other \(others == 1 ? "note shows" : "notes show") it as unavailable." : "")
        }
        confirmation = Confirmation(
            title: "Delete \(item.kind)",
            message: "Delete \"\(item.name)\" permanently? It is deleted from the design doc\(item.art == nil ? "" : " with all its versions") and cannot be recovered. \(consequence)",
            action: "Delete permanently") {
            var done = false
            if let image = item.image {
                done = await store.deleteImage(image.id)
            } else if let sketch = item.sketch {
                done = await store.deleteSketch(sketch.id)
            } else if let art = item.art {
                done = await store.deleteArt(art)
            }
            if done { onDeleted(item.targets) }
            await load()
        }
    }
}

/// Loads an image from the vault for the full-screen viewer.
private struct DocPictureLoader: View {
    @Environment(\.dismiss) private var dismiss
    var image: DocImage
    var store: DocVaultStore

    @State private var picture: PlatformImage?
    @State private var failed = false

    var body: some View {
        Group {
            if let picture {
                DocPictureViewer(picture: picture, name: image.path.split(separator: "/").last.map(String.init) ?? "Image")
            } else {
                ZStack {
                    Color.black.ignoresSafeArea()
                    if failed {
                        VStack(spacing: 12) {
                            Text("That image couldn't load.").foregroundStyle(.white)
                            Button("Close") { dismiss() }.buttonStyle(.clearGlass)
                        }
                    } else {
                        ProgressView().tint(.white)
                    }
                }
            }
        }
        .task {
            picture = await store.picture(image)
            failed = picture == nil
        }
    }
}

/// Where a note's column of text is in the view that holds it: as wide as reads well and no
/// wider, centred in what can be seen of the view. The editors lay the text out by this and
/// the note's ground is drawn by it, so that the two agree.
nonisolated enum NoteColumn {
    static let measure: CGFloat = 820

    /// What is left empty on each side of the column in this much room: by itself, whatever
    /// keeps the column to its measure, and otherwise the share of the room that was asked for.
    static func margin(room: CGFloat, _ layout: NoteLayout) -> CGFloat {
        guard let share = layout.marginShare else { return max((room - measure) / 2, 0) }
        return room * share
    }

    /// The column's two edges in a view of this width with this much of its sides stood over.
    static func span(width: CGFloat, leading: CGFloat, trailing: CGFloat, layout: NoteLayout = NoteLayout()) -> ClosedRange<CGFloat> {
        let room = max(width - leading - trailing, 0)
        let margin = margin(room: room, layout)
        let start = leading + margin
        return start...max(width - trailing - margin, start)
    }
}

/// How a design doc's notes are set on this device: how big the text is and how much is left
/// empty beside it. The web's two menus over its editor (`DesignDocsPage.razor`), with the
/// same choices, kept as it keeps them — for each design doc, on the device and not the
/// instance (`js/preferences.js`).
nonisolated struct NoteLayout: Equatable, Sendable {
    /// Per cent of the size text is otherwise written at.
    static let scales = [75, 90, 100, 110, 125, 150, 175, 200]
    /// Per cent of the note's width left empty on each side; `automatic` keeps the column
    /// to its measure and centres it.
    static let margins = [automatic, 0, 5, 10, 15, 20]
    static let automatic = -1

    var scale = 100
    var margin = NoteLayout.automatic

    /// Anything but one of the choices is the usual, as the web reads what it kept.
    init(scale: Int = 100, margin: Int = NoteLayout.automatic) {
        self.scale = Self.scales.contains(scale) ? scale : 100
        self.margin = Self.margins.contains(margin) ? margin : Self.automatic
    }

    var factor: CGFloat { CGFloat(scale) / 100 }
    /// Nil where the margins are left to the column's measure.
    var marginShare: CGFloat? { margin < 0 ? nil : CGFloat(margin) / 100 }

    static func marginName(_ margin: Int) -> String { margin < 0 ? "Auto" : "\(margin)%" }

    /// The next size up or down, for a key; nil at either end.
    func stepped(_ by: Int) -> NoteLayout? {
        guard let index = Self.scales.firstIndex(of: scale), Self.scales.indices.contains(index + by) else { return nil }
        return NoteLayout(scale: Self.scales[index + by], margin: margin)
    }
}

/// The two choices as rows of a menu, each saying what it is set to and opening onto its
/// own list: in the note's menu where the bar has one, and in the page's on a phone.
struct NoteLayoutMenu: View {
    @Bindable var store: DocVaultStore

    var body: some View {
        Menu {
            Picker("Text Size", selection: $store.noteLayout.scale) {
                ForEach(NoteLayout.scales, id: \.self) { Text("\($0)%").tag($0) }
            }
            .pickerStyle(.inline)
            .labelsHidden()
        } label: {
            Label("Text Size", systemImage: "textformat.size")
            Text("\(store.noteLayout.scale)%")
        }
        Menu {
            Picker("Margins", selection: $store.noteLayout.margin) {
                ForEach(NoteLayout.margins, id: \.self) { Text(NoteLayout.marginName($0)).tag($0) }
            }
            .pickerStyle(.inline)
            .labelsHidden()
        } label: {
            Label("Margins", systemImage: "arrow.left.and.right.text.vertical")
            Text(NoteLayout.marginName(store.noteLayout.margin))
        }
    }
}

/// What a note is read on: the page's own white or black at three quarters, so the theme's
/// picture is quiet behind the words. It is whole across the column of text and fades away
/// on each side, gone by where the app's sidebar and the design doc's tree come to when they
/// are out — whether they are or not, so that putting one away does not move it. Where the
/// column already reaches that far, it fades over a short way past the column instead of
/// stopping at an edge. A phone has neither beside a note, and is covered from side to side.
private struct NoteGround: View {
    @Environment(\.theme) private var theme
    /// How much of the view's sides is stood over now.
    var leading: CGFloat
    var trailing: CGFloat
    /// How far in the sidebar and the tree come when they are out.
    var sidebar: CGFloat
    var pane: CGFloat
    var fades: Bool
    var layout: NoteLayout

    private static let strength = 0.75
    /// The least it fades over.
    private static let least: CGFloat = 40

    var body: some View {
        let ground = theme.isDark ? Color.black : Color.white
        GeometryReader { proxy in
            let width = proxy.size.width
            if fades, width > 0 {
                let column = NoteColumn.span(width: width, leading: leading, trailing: trailing, layout: layout)
                let from = min(max(leading, sidebar), column.lowerBound - Self.least)
                let to = max(width - max(trailing, pane), column.upperBound + Self.least)
                LinearGradient(stops: Self.stops(ground, from: from, column: column, to: to),
                               startPoint: .leading, endPoint: .trailing)
                    .frame(width: to - from)
                    .offset(x: from)
            } else {
                ground.opacity(Self.strength)
            }
        }
        // Not cut to the note's own room: with the tree out beside the note that room ends
        // where the column does, and the fade is finished under the tree's glass. Cut there,
        // it stopped at a line.
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }

    /// Nothing at either end, whole across the column, eased between: a straight fade shows
    /// as a line where it starts.
    private static func stops(_ ground: Color, from: CGFloat, column: ClosedRange<CGFloat>, to: CGFloat) -> [Gradient.Stop] {
        let span = to - from
        let steps = 8
        var stops: [Gradient.Stop] = []
        for step in 0...steps {
            let t = Double(step) / Double(steps)
            let eased = t * t * (3 - 2 * t)
            stops.append(.init(color: ground.opacity(strength * eased), location: (column.lowerBound - from) * t / span))
        }
        for step in 0...steps {
            let t = Double(step) / Double(steps)
            let eased = 1 - t * t * (3 - 2 * t)
            stops.append(.init(color: ground.opacity(strength * eased),
                               location: ((column.upperBound - from) + (to - column.upperBound) * t) / span))
        }
        return stops
    }
}
