import SwiftUI
import UniformTypeIdentifiers

/// A design doc: its tree of notes beside the note being read. Where there is
/// room for both they share the page; on a phone the tree is the page and a
/// note is pushed over it.
struct DesignDocsView: View {
    @Environment(Session.self) private var session
    @Environment(Navigator.self) private var navigator
    @Environment(\.horizontalSizeClass) private var sizeClass
    @Environment(\.theme) private var theme
    var projectAlias: String
    var vaultId: UUID
    var noteId: UUID?

    @State private var store: DocVaultStore?
    @State private var project: ProjectSummary?
    @State private var authors: [UUID: String] = [:]
    @State private var selected: UUID?
    @State private var treeShown = true
    @State private var problem: String?
    @State private var prompt: TextPrompt?
    @State private var confirmation: Confirmation?
    /// The changes to a downloaded design doc that the instance refused, being gone through.
    @State private var reviewing = false
    /// Its recovery archive, asked for from the bar.
    @State private var exporting = false
    @State private var choosing: ArtDownloadChoice?
    /// The open note's attachments, which the note shows (`NoteView`) and, on a phone, this
    /// page's menu asks for.
    @State private var showingAttachments = false

    private var wide: Bool { sizeClass == .regular }
    /// Whether the tree goes over the note and not beside it (`panesFloat`).
    @Environment(\.panesFloat) private var floats

    private func canEdit(_ project: ProjectSummary, _ store: DocVaultStore) -> Bool {
        (project.isOwner || project.role == .readWrite) && store.vault?.isClosed == false
    }

    /// Creating, renaming, closing and deleting a design doc is the project's owners' and a super admin's.
    private var canManage: Bool { session.manages(project) }

    /// The note on show: the one asked for, else the one last read here, else the first.
    private func currentNote(_ store: DocVaultStore) -> DocNote? {
        if wide {
            return store.note(selected) ?? store.note(noteId) ?? store.note(store.rememberedNote) ?? firstNote(store, in: nil)
        }
        return store.note(noteId)
    }

    private func firstNote(_ store: DocVaultStore, in folder: UUID?) -> DocNote? {
        for node in store.children(of: folder) {
            if !node.isFolder { return store.note(node.id) }
            if let inside = firstNote(store, in: node.id) { return inside }
        }
        return nil
    }

    var body: some View {
        Group {
            if let store, let project, store.tree != nil {
                content(store, project)
            } else if let problem = problem ?? store?.loadError {
                ContentUnavailableView(problem, systemImage: "doc.questionmark")
            } else {
                ProgressView().frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
        .themedBackground()
        .navigationTitle(store?.vault?.name ?? "Design Docs")
        .navigationBarTitleDisplayMode(.inline)
        .toolbar { toolbar }
        .task(id: vaultId) { await load() }
        .onChange(of: wide, initial: true) { settleWhatIsUnder() }
        .onDisappear {
            let leaving = store
            Task { await leaving?.stop() }
        }
        .onChange(of: store?.deleted) { _, deleted in
            guard deleted == true else { return }
            session.toasts.show("That design doc was deleted.", .info)
            navigator.open(.project(alias: projectAlias))
        }
        .textPrompt($prompt)
        .confirmation($confirmation)
        .sheet(isPresented: $reviewing) {
            if let vault = store?.vault { OfflineProblemsSheet(vault: vault) }
        }
        .exportsRecovery(of: store?.vault?.id, when: $exporting)
        .choosesArtDownload($choosing)
    }

    @ViewBuilder
    private func content(_ store: DocVaultStore, _ project: ProjectSummary) -> some View {
        let editable = canEdit(project, store)
        let note = currentNote(store)
        Group {
            if wide {
                // The tree is on the trailing side, under the button in the bar's trailing
                // corner that puts it away. The leading side is the app's own sidebar's, and
                // its button's: with the tree there too the two stood side by side, each with
                // a button of the same shape, and the tree's button was at the far end of the
                // bar from the tree.
                Group {
                    if floats {
                        // Where there is not room for the note and the tree (`panesFloat`), the
                        // tree goes over the note, which keeps its width and passes behind it.
                        page(store, note, editable: editable)
                            .overlay(alignment: .trailing) {
                                if treeShown { treePanel(store, editable: editable, selected: note?.id) }
                            }
                    } else {
                        // Beside the note, the tree stands in the page's trailing margin as the
                        // app's sidebar stands in its leading one: the page still runs from edge
                        // to edge behind it and keeps its text clear. Side by side, the page
                        // ended where the tree began, and so did what the bar draws over a
                        // note scrolled under it.
                        page(store, note, editable: editable)
                            // The note takes its new width at once while the tree slides. Animated, its
                            // text is laid out again at every width on the way, and the page jitters
                            // for as long as that takes.
                            .animation(nil, value: treeShown)
                            .safeAreaInset(edge: .trailing, spacing: 0) {
                                if treeShown { treePanel(store, editable: editable, selected: note?.id) }
                            }
                    }
                }
                // The tree's button is in one place, the trailing corner of where its panel
                // stands: at the head of the panel while the tree is out, and by itself there
                // while it is away, as the app's sidebar's button keeps to its corner. In the
                // bar it was one of a row of the page's buttons, and moved when it was pressed.
                .overlay(alignment: .topTrailing) {
                    PaneButton(title: treeShown ? "Hide notes" : "Show notes", symbol: DocTreeView.symbol, tint: theme.textPrimary) {
                        withAnimation(.snappy) { treeShown.toggle() }
                    }
                    .padding(.trailing, Self.treeMargin + DocTreeView.headingEnd)
                    .padding(.top, 10 + (DocTreeView.headingHeight - PaneButton.size) / 2)
                }
            } else if noteId != nil {
                page(store, note, editable: editable)
            } else {
                tree(store, editable: editable, selected: nil)
            }
        }
        .onChange(of: note?.id, initial: true) { _, id in
            guard let id, let shown = store.note(id) else { return }
            store.rememberedNote = id
            store.reveal(shown)
        }
        // Over the note, the tree is put away to begin with, and again once a note has been
        // picked from it (`open`): left out, it would stand over what was asked for.
        .onChange(of: floats, initial: true) { _, floats in
            if floats { treeShown = false }
        }
    }

    @ViewBuilder
    private func page(_ store: DocVaultStore, _ note: DocNote?, editable: Bool) -> some View {
        if let note {
            NoteView(store: store, note: note, mayWrite: editable, author: note.lastEditedBy.map { authors[$0] ?? "a former member" },
                     onOpenNote: open,
                     // Out beside the note, the tree is where the note's page ends already.
                     trailingPane: wide && (floats || !treeShown) ? Self.treeReach : 0,
                     trailingButton: wide && (floats || !treeShown) ? Self.toggleReach : 0,
                     showingAttachments: $showingAttachments)
                .id(note.id)
        } else if store.tree?.notes.isEmpty == true {
            ContentUnavailableView {
                Label("No notes yet", systemImage: "doc.text")
            } description: {
                Text(editable ? "Add the first note to start this design doc." : "Nothing has been written here yet.")
            } actions: {
                if editable {
                    Button("New Note", systemImage: "plus") { addNote(store) }.buttonStyle(.clearGlass)
                }
            }
            // All the room a note would have. Left at the message's own size, the page was a
            // band down the middle of the window, and the tree's panel stood at its edge
            // rather than the window's.
            .frame(maxWidth: .infinity, maxHeight: .infinity)
        } else {
            ContentUnavailableView("That note isn't in this design doc", systemImage: "doc.questionmark",
                                   description: Text("It may have been deleted or moved to another one."))
                .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    /// The room between the tree's panel and the page's trailing edge.
    private static let treeMargin: CGFloat = 14
    /// How far in from the page's trailing edge the tree's panel comes: its width and its margin.
    private static let treeReach: CGFloat = 300 + treeMargin
    /// How far in from the page's trailing edge the tree's button comes where it stands by
    /// itself over the note, with a little to spare: what a note's name keeps clear of.
    private static var toggleReach: CGFloat { treeMargin + DocTreeView.headingEnd + PaneButton.size + 8 }

    /// The tree as a panel of glass down the trailing side, beside the note or over it.
    private func treePanel(_ store: DocVaultStore, editable: Bool, selected: UUID?) -> some View {
        tree(store, editable: editable, selected: selected, besideToggle: true)
            .frame(width: 300)
            // The panel's shape cuts what scrolls inside it too: without this a row's
            // highlight shows past the rounded corners as it scrolls out.
            .clipShape(RoundedRectangle(cornerRadius: 24, style: .continuous))
            .glassEffect(.regular, in: RoundedRectangle(cornerRadius: 24, style: .continuous))
            // The note runs on under the panel, and its text's I-beam with it: the panel says
            // its own pointer, and all of it is the panel's to say (`NoteTextView`).
            .plainPointer(over: RoundedRectangle(cornerRadius: 24, style: .continuous))
            .padding(.trailing, Self.treeMargin)
            .padding(.vertical, 10)
            .transition(.move(edge: .trailing).combined(with: .opacity))
    }

    private func tree(_ store: DocVaultStore, editable: Bool, selected: UUID?, onOpen: ((UUID) -> Void)? = nil,
                      besideToggle: Bool = false) -> some View {
        DocTreeView(store: store, canEdit: editable, selected: selected, onOpen: onOpen ?? open, besideToggle: besideToggle)
    }

    @ToolbarContentBuilder
    private var toolbar: some ToolbarContent {
        ToolbarItemGroup(placement: .secondaryAction) {
            if let store, let project {
                // What is the note's comes first, where a phone has it in this menu: on anything
                // wider it is in the note's own (`NoteView`).
                if !wide, noteId != nil, currentNote(store) != nil {
                    Button("Attachments", systemImage: "paperclip") { showingAttachments = true }
                    NoteLayoutMenu(store: store)
                }
                if canEdit(project, store) {
                    Button("New Note", systemImage: "doc.badge.plus") { addNote(store) }
                }
                // Renaming the design doc is on the project's page, in its row's menu
                // (`DocsHomeSection`): a pencil here, over a note, read as renaming the note,
                // which is done at the note's own head.
                if canManage, let vault = store.vault, vault.isClosed {
                    Button("Reopen Design Doc", systemImage: "arrow.uturn.backward") {
                        Task { await store.changeVault(name: vault.name, isClosed: false) }
                    }
                }
            }
        }
        // The one button that takes a design doc away stands apart from the ones that add to
        // it, in the colour of something that takes away. It closes the design
        // doc, and on one that is closed it is what deletes it: the two steps the instance
        // asks for, in the one place. A gap, or a bar draws the two groups as one.
        ToolbarSpacer(.fixed, placement: .secondaryAction)
        ToolbarItem(placement: .secondaryAction) {
            if let store, canManage, let vault = store.vault {
                if vault.isClosed {
                    Button(role: .destructive) {
                        confirmDelete(store)
                    } label: {
                        // The colour is said on the label: a bar's button takes no tint.
                        Label("Delete Design Doc", systemImage: "trash").foregroundStyle(theme.error)
                    }
                } else {
                    // The role is for where the bar folds its buttons into a menu, as an
                    // iPad's does: a menu's row takes no colour from its label, only from this.
                    Button(role: .destructive) {
                        Task { await store.changeVault(name: vault.name, isClosed: true) }
                    } label: {
                        Label("Close Design Doc", systemImage: "archivebox").foregroundStyle(theme.error)
                    }
                }
            }
        }
        ToolbarItem(placement: .topBarTrailing) {
            // On a phone it is on the page that lists the notes, and not again on each of them.
            if let store, let project, let vault = store.vault, wide || noteId == nil {
                DocDownloadControl(projectId: project.id, projectAlias: project.alias, vault: vault,
                                   review: { reviewing = true }, export: { exporting = true }, confirm: { confirmation = $0 },
                                   choose: { choosing = $0 })
            }
        }
    }

    // MARK: Loading and moving about

    private func load() async {
        if session.projects.project(alias: projectAlias) == nil {
            await session.projects.refreshProjects()
        }
        guard let found = session.projects.project(alias: projectAlias) else {
            problem = "Project not found."
            return
        }
        project = found
        session.projects.recordVisit(found.id)
        let active = store ?? DocVaultStore(session: session, projectId: found.id, vaultId: vaultId)
        store = active
        await active.start()
        if authors.isEmpty, let details = try? await session.api.project(found.id) {
            authors = Dictionary(details.members.compactMap { member in member.userId.map { ($0, member.name) } },
                                 uniquingKeysWith: { first, _ in first })
        }
    }

    /// Following a link or picking from the tree: in place where the tree is beside the note, pushed where it isn't.
    private func open(_ id: UUID) {
        if wide {
            selected = id
            if floats { withAnimation(.snappy) { treeShown = false } }
        } else {
            navigator.push(.designDocs(project: projectAlias, vaultId: vaultId, noteId: id))
        }
    }

    /// Sees to what is under a note's page, which is where Back leads.
    ///
    /// On a phone a note is a page of its own, and the way to the design doc's other notes is
    /// Back: so a note come to from anywhere else — a link in a task, a notification, the
    /// page it was left on — is given the design doc's list of notes to go back to, between
    /// it and wherever it was come from. A note under it already, one of this design doc's
    /// that a link was followed from, is left: Back returns to it.
    ///
    /// Beside a note the list is on the same page, and one under it is that page again:
    /// Back would seem to do nothing. So where the page is wide — a phone opened out, a
    /// window made wider — a list put under a note is taken away again.
    private func settleWhatIsUnder() {
        guard let noteId else { return }
        var path = navigator[navigator.tab]
        let notes = Route.designDocs(project: projectAlias, vaultId: vaultId, noteId: nil)
        guard path.last == .designDocs(project: projectAlias, vaultId: vaultId, noteId: noteId) else { return }
        let under = path.count >= 2 ? path[path.count - 2] : nil
        if wide {
            guard under == notes else { return }
            path.remove(at: path.count - 2)
        } else {
            if case .designDocs(_, let other, _)? = under, other == vaultId { return }
            path.insert(notes, at: path.count - 1)
        }
        navigator[navigator.tab] = path
    }

    private func addNote(_ store: DocVaultStore) {
        prompt = TextPrompt(title: "New note", placeholder: "Name") { name in
            if let created = await store.addNote(name: name, parent: nil) { open(created.id) }
        }
    }

    private func confirmDelete(_ store: DocVaultStore) {
        guard let vault = store.vault else { return }
        confirmation = Confirmation(
            title: "Delete \(vault.name)?",
            message: "Every note, image and sketch in this closed design doc is deleted permanently, for everyone. This cannot be undone.",
            action: "Delete Design Doc") {
            if await store.deleteVault() {
                navigator.open(.project(alias: projectAlias))
            }
        }
    }
}

// MARK: - Downloading

/// A design doc's place on this device: a button that downloads it, and once it is here what
/// says how it stands with the instance — in step, owing, out of reach, or refused — with
/// the things to do about that.
private struct DocDownloadControl: View {
    @Environment(Session.self) private var session
    @Environment(\.theme) private var theme
    var projectId: UUID
    var projectAlias: String
    var vault: DocVault
    // What these open is the page's to present, with the rest of what it presents: a bar's
    // item comes and goes with the bar, and takes what it is presenting with it.
    var review: () -> Void
    var export: () -> Void
    var confirm: (Confirmation) -> Void
    var choose: (ArtDownloadChoice) -> Void

    var body: some View {
        let offline = session.docsOffline
        Group {
            if offline.downloading.contains(vault.id) {
                ProgressView()
                    .controlSize(.small)
                    .accessibilityLabel("Downloading this design doc")
            } else if offline.isDownloaded(vault.id) {
                let pending = offline.pending(in: vault.id)
                let problems = offline.problems(in: vault.id).count
                Menu {
                    Section(summary(pending: pending, problems: problems, reachable: offline.reachable)) {
                        Button("Sync Now", systemImage: "arrow.triangle.2.circlepath") { offline.sync() }
                        if problems > 0 {
                            Button("Review Changes…", systemImage: "exclamationmark.triangle", action: review)
                        }
                    }
                    if let kept = offline.vault(vault.id) { artFiles(kept) }
                    Button("Export Recovery Zip…", systemImage: "archivebox", action: export)
                    Button("Remove Download", systemImage: "trash", role: .destructive) {
                        confirm(Confirmation(
                            title: "Remove download?",
                            message: "\(vault.name) is taken off this device. The instance keeps its copy.",
                            action: "Remove") {
                            if let refusal = offline.remove(vault.id) { session.toasts.show(refusal, .warning) }
                        })
                    }
                } label: {
                    Label("Downloaded", systemImage: symbol(pending: pending, problems: problems, reachable: offline.reachable))
                        .foregroundStyle(problems > 0 ? theme.warning : theme.primary)
                }
                .menuToggles()
                .help("Downloaded to this device")
            } else {
                Button("Download for Offline", systemImage: "icloud.and.arrow.down") {
                    Task {
                        // Originals come along unless someone says otherwise, and with none yet there is nothing to ask.
                        let art = (try? await session.api.docArt(projectId, vault.id))?.art ?? []
                        guard !art.isEmpty else { return download(originals: true) }
                        choose(ArtDownloadChoice(count: art.count, bytes: art.reduce(0) { $0 + $1.current.size }, room: OfflineArt.room) {
                            download(originals: $0)
                        })
                    }
                }
                .help("Download this design doc to read and write it offline")
            }
        }
    }

    private func download(originals: Bool) {
        Task {
            if let problem = await session.docsOffline.download(projectId: projectId, projectAlias: projectAlias, vault: vault, originals: originals) {
                session.toasts.show(problem, .error)
            } else {
                session.toasts.show("\(vault.name) is on this device. Changes made offline are sent when the instance is back in reach.", .success)
            }
        }
    }

    /// What there is to say about the original files of its concept art, and whether to keep them.
    @ViewBuilder private func artFiles(_ kept: OfflineVault) -> some View {
        let art = session.docsOffline.art, files = kept.base?.art?.art ?? [], left = art.left(in: kept)
        if !files.isEmpty {
            Section(artStatus(left: left, reachable: session.docsOffline.reachable)) {
                Toggle("Keep Original Art Files", systemImage: "paintpalette", isOn: Binding(
                    get: { kept.originals == true },
                    set: { session.docsOffline.keepOriginals(vault.id, $0) }))
            }
        }
    }

    private func artStatus(left: (count: Int, bytes: Int64), reachable: Bool) -> String {
        let art = session.docsOffline.art
        if let problem = art.problem { return problem }
        if reachable, let transfer = art.transfer, transfer.sending || left.count > 0 {
            let share = transfer.share.formatted(.percent.precision(.fractionLength(0)))
            let one = "\(transfer.sending ? "Uploading" : "Downloading") “\(transfer.title)” · \(share)"
            return left.count > 1 ? "\(one) · \(left.count) files left" : one
        }
        guard left.count > 0 else { return "Concept art" }
        return "\(left.count) art \(left.count == 1 ? "file" : "files") still to download · \(left.bytes.formatted(.byteCount(style: .file)))"
    }

    private func summary(pending: Int, problems: Int, reachable: Bool) -> String {
        if problems > 0 { return "\(problems) \(problems == 1 ? "change needs" : "changes need") attention. What was written is kept." }
        if pending > 0 { return "\(reachable ? "Sending" : "Offline") · \(pending) \(pending == 1 ? "change" : "changes") made on this device" }
        return reachable ? "On this device · in step with the instance" : "Offline · on this device"
    }

    /// Out of reach it does not say so again: the bar's own indicator is beside it. It says
    /// what is true of the design doc — here, and with or without something to send.
    private func symbol(pending: Int, problems: Int, reachable: Bool) -> String {
        if problems > 0 { return "exclamationmark.icloud" }
        if pending > 0 { return reachable ? "arrow.triangle.2.circlepath.icloud" : "icloud.and.arrow.up" }
        return "checkmark.icloud"
    }
}

/// The changes the instance refused, each to be sent again or given up.
private struct OfflineProblemsSheet: View {
    @Environment(Session.self) private var session
    @Environment(\.dismiss) private var dismiss
    @Environment(\.theme) private var theme
    var vault: DocVault
    @State private var confirmation: Confirmation?
    @State private var exporting = false

    var body: some View {
        let offline = session.docsOffline
        let problems = offline.problems(in: vault.id)
        NavigationStack {
            GroupedList {
                if problems.isEmpty {
                    Text("Nothing needs attention.").foregroundStyle(theme.textSecondary).themedRow()
                }
                ForEach(problems) { problem in
                    Section {
                        Text(problem.message)
                            .font(.footnote)
                            .foregroundStyle(theme.textSecondary)
                        Button("Send Again", systemImage: "arrow.up.circle") {
                            Task {
                                do { try await offline.retry(problem) } catch { session.toasts.error(error, fallback: "That couldn't be sent again.") }
                            }
                        }
                        Button(problem.isCommand ? "Discard This Change" : "Discard What I Wrote", systemImage: "trash",
                               role: .destructive) {
                            confirmation = Confirmation(
                                title: problem.isCommand ? "Discard “\(problem.name)”?" : "Discard changes to \(problem.name)?",
                                message: problem.isCommand
                                    ? "This change is given up, with anything made on this device that depended on it, and the design doc is shown as the instance has it."
                                    : "What was written on this device and never sent is lost, and the document is shown as the instance has it.",
                                action: "Discard") {
                                await offline.discard(problem)
                            }
                        }
                    } header: {
                        Text(problem.name)
                    }
                    .themedRow()
                }
                // Last, as the web has it: everything on the device, to take before giving any of it up.
                Section {
                    Button("Export Recovery Zip…", systemImage: "archivebox") { exporting = true }
                } footer: {
                    Text("These changes are still on this device. Export them before discarding work you need.")
                }
                .themedRow()
            }
            .themedList()
            .navigationTitle("Changes Not Sent")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("Done") { dismiss() }
                }
            }
            .confirmation($confirmation)
            .exportsRecovery(of: vault.id, when: $exporting)
        }
    }
}

/// Whether a download takes the original files of the design doc's concept art along, which can
/// be larger than everything else in it together.
struct ArtDownloadChoice: Identifiable {
    let id = UUID()
    var count: Int
    var bytes: Int64
    /// What the device has room for, where it says.
    var room: Int64?
    var download: (_ originals: Bool) -> Void

    var message: String {
        let size = "This design doc has \(count) original art \(count == 1 ? "file" : "files"), \(bytes.formatted(.byteCount(style: .file))) in all."
        if let room, room < bytes {
            return "\(size) This device has room for about \(max(0, room).formatted(.byteCount(style: .file))) more, so they won\u{2019}t all fit."
        }
        return "\(size) They download in the background, and the notes can be read before they are here."
    }
}

private extension View {
    func choosesArtDownload(_ choice: Binding<ArtDownloadChoice?>) -> some View {
        alert("Download the original art files too?", isPresented: Binding(get: { choice.wrappedValue != nil }, set: { if !$0 { choice.wrappedValue = nil } }),
              presenting: choice.wrappedValue) { asked in
            Button("Download Everything") { asked.download(true) }.keyboardShortcut(.defaultAction)
            Button("Previews Only") { asked.download(false) }
            Button("Cancel", role: .cancel) {}
        } message: { Text($0.message) }
    }
}

/// A recovery archive, as something the system can be asked to save.
struct RecoveryArchive: FileDocument {
    static let readableContentTypes: [UTType] = [.zip]
    /// The archive itself, which can be larger than memory.
    var file: URL

    init(file: URL) { self.file = file }

    // Only ever saved.
    init(configuration: ReadConfiguration) throws { throw CocoaError(.featureUnsupported) }

    func fileWrapper(configuration: WriteConfiguration) throws -> FileWrapper {
        let wrapper = try FileWrapper(url: file)
        wrapper.preferredFilename = file.lastPathComponent
        return wrapper
    }
}

/// Makes the archive of a downloaded design doc when asked, then asks where to put it. It is
/// on the page or the sheet that was asked: a sheet can't have the page under it present
/// anything.
private struct RecoveryExport: ViewModifier {
    @Environment(Session.self) private var session
    @Environment(\.theme) private var theme
    var vaultId: UUID?
    @Binding var requested: Bool
    @State private var archive: RecoveryArchive?
    @State private var saving = false

    func body(content: Content) -> some View {
        content
            .onChange(of: requested) { _, asked in
                guard asked else { return }
                requested = false
                guard let vaultId else { return }
                Task {
                    do {
                        archive = RecoveryArchive(file: try await session.docsOffline.recoveryArchive(vaultId, dark: theme.isDark))
                        saving = true
                    } catch {
                        session.toasts.error(error, fallback: "The archive couldn't be made.")
                    }
                }
            }
            .fileExporter(isPresented: $saving, document: archive, contentTypes: [.zip]) { result in
                discard()
                if case .failure(let error) = result {
                    session.toasts.error(error, fallback: "The archive couldn't be saved.")
                }
            } onCancellation: {
                discard()
            }
    }

    private func discard() {
        if let file = archive?.file { try? FileManager.default.removeItem(at: file.deletingLastPathComponent()) }
        archive = nil
    }
}

private extension View {
    func exportsRecovery(of vault: UUID?, when requested: Binding<Bool>) -> some View {
        modifier(RecoveryExport(vaultId: vault, requested: requested))
    }
}

// MARK: - The tree

extension UTType {
    /// A note or folder being dragged about its design doc. Declared in Info.plist.
    static let soloDocNode = UTType(exportedAs: "com.hunterahlquist.solo.doc-node")
}

/// What a dragged note or folder carries: which one it is, for the tree to move it by — and,
/// for a note, a link to it as text, which is what a note being written (or any other app)
/// takes when it is dropped there.
enum DocDrag {
    static func provider(_ node: DocNode) -> NSItemProvider {
        let provider = NSItemProvider()
        provider.suggestedName = node.name
        provider.registerDataRepresentation(forTypeIdentifier: UTType.soloDocNode.identifier, visibility: .ownProcess) { done in
            done(Data(node.id.uuidString.utf8), nil)
            return nil
        }
        if !node.isFolder {
            provider.registerObject(link(to: node) as NSString, visibility: .all)
        }
        return provider
    }

    /// A link by address, as the picker writes one: it goes on working when the note is renamed or moved.
    static func link(to node: DocNode) -> String {
        let label = node.name.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "[", with: "\\[")
            .replacingOccurrences(of: "]", with: "\\]")
        return "[\(label)](\(NoteAddress.url(node.id)))"
    }

    /// Reads which node was dropped and hands it over on the main actor.
    static func dropped(_ providers: [NSItemProvider], then act: @escaping @MainActor (UUID) -> Void) -> Bool {
        guard let provider = providers.first(where: { $0.hasItemConformingToTypeIdentifier(UTType.soloDocNode.identifier) })
        else { return false }
        _ = provider.loadDataRepresentation(forTypeIdentifier: UTType.soloDocNode.identifier) { data, _ in
            guard let id = data.flatMap({ String(data: $0, encoding: .utf8) }).flatMap(UUID.init) else { return }
            Task { @MainActor in act(id) }
        }
        return true
    }
}

/// A design doc's folders and notes. Folders remember whether they were left
/// open. Anything can be picked up and carried: onto a folder to put it there,
/// onto the heading to bring it to the top, or — a note — into a note being
/// written, to link it. A long press also renames and deletes.
struct DocTreeView: View {
    @Environment(Session.self) private var session
    @Environment(\.theme) private var theme
    var store: DocVaultStore
    var canEdit: Bool
    var selected: UUID?
    var onOpen: (UUID) -> Void
    /// True where the tree is a panel with the button that puts it away over its trailing
    /// corner: the heading leaves that corner to it.
    var besideToggle = false

    /// Its buttons' height and a margin above and below them.
    static var headingHeight: CGFloat { PaneButton.size + 12 }
    /// The room after the heading's last button.
    static let headingEnd: CGFloat = 10

    /// A sidebar's symbol, as the tree is one, but the trailing one: the leading one is the
    /// app's own sidebar's.
    static let symbol = "sidebar.trailing"

    @State private var prompt: TextPrompt?
    @State private var confirmation: Confirmation?
    /// True while something dragged is over the heading, which stands for the top of the design doc.
    @State private var overTop = false

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 6) {
                Text("Notes").font(.headline).foregroundStyle(theme.textPrimary)
                if store.vault?.isClosed == true {
                    Text("Closed · read-only")
                        .font(.caption2.weight(.medium))
                        .padding(.horizontal, 8).padding(.vertical, 3)
                        .background(theme.surface, in: .capsule)
                        .foregroundStyle(theme.textSecondary)
                }
                Spacer(minLength: 0)
                if canEdit {
                    PaneButton(title: "New note", symbol: "doc.badge.plus", tint: theme.primary) { add(folder: false, in: nil) }
                    PaneButton(title: "New folder", symbol: "folder.badge.plus", tint: theme.primary) { add(folder: true, in: nil) }
                }
            }
            .padding(.leading, 18)
            .padding(.trailing, Self.headingEnd + (besideToggle ? PaneButton.size + 6 : 0))
            .frame(height: Self.headingHeight)
            .background {
                if overTop {
                    RoundedRectangle(cornerRadius: 14, style: .continuous).fill(theme.accentWash).padding(.horizontal, 8).padding(.vertical, 4)
                }
            }
            .contentShape(.rect)
            .onDrop(of: canEdit ? [.soloDocNode] : [], isTargeted: $overTop) { providers in
                DocDrag.dropped(providers) { id in
                    guard let node = store.node(id), store.canMove(node, to: nil) else { return }
                    Task { await store.move(node, to: nil) }
                }
            }
            .animation(.easeOut(duration: 0.15), value: overTop)

            if store.tree?.notes.isEmpty == true, store.tree?.folders.isEmpty == true {
                Text("No notes yet.")
                    .foregroundStyle(theme.textSecondary)
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
                    .padding(.top, 24)
            } else {
                // Rows in a stack, not a list: a list keeps drops to itself, and its rows never hear of one.
                ScrollView {
                    LazyVStack(spacing: 2) {
                        DocBranch(store: store, parent: nil, canEdit: canEdit, selected: selected, onOpen: onOpen,
                                  prompt: $prompt, confirmation: $confirmation)
                    }
                    .padding(.horizontal, 8)
                    .padding(.bottom, 16)
                }
            }
        }
        .textPrompt($prompt)
        .confirmation($confirmation)
    }

    private func add(folder: Bool, in parent: UUID?) {
        prompt = DocBranch.addPrompt(store: store, folder: folder, parent: parent, onOpen: onOpen)
    }
}

/// Lets a row be picked up. A note can be carried by anyone who can read it — to link it
/// elsewhere; moving it is the drop's business, and checked there.
private struct DocNodeDrag: ViewModifier {
    var node: DocNode
    var enabled: Bool

    func body(content: Content) -> some View {
        if enabled || !node.isFolder {
            content.onDrag { DocDrag.provider(node) }
        } else {
            content
        }
    }
}

/// A folder's row: a tap opens or closes it, something carried can be dropped on it, and it
/// can be carried itself.
private struct DocFolderRow<Menu: View>: View {
    @Environment(\.theme) private var theme
    var store: DocVaultStore
    var node: DocNode
    var canEdit: Bool
    @ViewBuilder var menu: Menu
    @State private var targeted = false

    private var isOpen: Bool { store.openFolders.contains(node.id) }

    var body: some View {
        Button {
            withAnimation(.snappy(duration: 0.2)) {
                if isOpen { store.openFolders.remove(node.id) } else { store.openFolders.insert(node.id) }
            }
        } label: {
            HStack(spacing: 8) {
                Label(node.name, systemImage: targeted || isOpen ? "folder.fill" : "folder")
                    .lineLimit(1)
                Spacer(minLength: 0)
                Image(systemName: "chevron.right")
                    .font(.footnote.weight(.semibold))
                    .foregroundStyle(theme.textSecondary)
                    .rotationEffect(.degrees(isOpen ? 90 : 0))
            }
            .padding(.horizontal, 10)
            .frame(minHeight: 40)
            .background(targeted ? theme.accentWash : .clear, in: RoundedRectangle(cornerRadius: 12, style: .continuous))
            .hoverWash(RoundedRectangle(cornerRadius: 12, style: .continuous))
            .contentShape(.rect)
        }
        .buttonStyle(.plain)
        .contextMenu { menu }
        .modifier(DocNodeDrag(node: node, enabled: canEdit))
        .onDrop(of: canEdit ? [.soloDocNode] : [], isTargeted: $targeted) { providers in
            DocDrag.dropped(providers) { id in
                guard let dragged = store.node(id), store.canMove(dragged, to: node.id) else { return }
                Task { await store.move(dragged, to: node.id) }
            }
        }
        .animation(.easeOut(duration: 0.15), value: targeted)
        .accessibilityValue(isOpen ? "Open" : "Closed")
    }
}

private struct DocBranch: View {
    @Environment(\.theme) private var theme
    var store: DocVaultStore
    var parent: UUID?
    /// How many folders deep this branch is, which is how far its rows are set in.
    var depth = 0
    var canEdit: Bool
    var selected: UUID?
    var onOpen: (UUID) -> Void
    @Binding var prompt: TextPrompt?
    @Binding var confirmation: Confirmation?

    var body: some View {
        ForEach(store.children(of: parent)) { node in
            if node.isFolder {
                // A row of its own rather than a disclosure group's label: the group's label
                // doesn't take a drop, and a folder is where things are dropped.
                DocFolderRow(store: store, node: node, canEdit: canEdit) { menu(node) }
                    .padding(.leading, CGFloat(depth) * 18)
                if store.openFolders.contains(node.id) {
                    DocBranch(store: store, parent: node.id, depth: depth + 1, canEdit: canEdit, selected: selected,
                              onOpen: onOpen, prompt: $prompt, confirmation: $confirmation)
                }
            } else {
                Button { onOpen(node.id) } label: {
                    Label {
                        Text(node.name).foregroundStyle(theme.textPrimary)
                    } icon: {
                        Image(systemName: "doc.text").foregroundStyle(theme.primary)
                    }
                        .lineLimit(1)
                        .fontWeight(node.id == selected ? .semibold : .regular)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .padding(.horizontal, 10)
                        .frame(minHeight: 40)
                        .background(node.id == selected ? theme.accentWash : .clear,
                                    in: RoundedRectangle(cornerRadius: 12, style: .continuous))
                        .hoverWash(RoundedRectangle(cornerRadius: 12, style: .continuous))
                        .contentShape(.rect)
                }
                .buttonStyle(.plain)
                .padding(.leading, CGFloat(depth) * 18)
                .contextMenu { menu(node) }
                .modifier(DocNodeDrag(node: node, enabled: canEdit))
            }
        }
    }

    @ViewBuilder
    private func menu(_ node: DocNode) -> some View {
        if canEdit {
            if node.isFolder {
                Button("New Note", systemImage: "doc.badge.plus") {
                    prompt = Self.addPrompt(store: store, folder: false, parent: node.id, onOpen: onOpen)
                }
                Button("New Folder", systemImage: "folder.badge.plus") {
                    prompt = Self.addPrompt(store: store, folder: true, parent: node.id, onOpen: onOpen)
                }
            }
            Button("Rename", systemImage: "pencil") { rename(node) }
            Button("Delete", systemImage: "trash", role: .destructive) { confirmDelete(node) }
        }
    }

    static func addPrompt(store: DocVaultStore, folder: Bool, parent: UUID?, onOpen: @escaping (UUID) -> Void) -> TextPrompt {
        TextPrompt(title: folder ? "New folder" : "New note", placeholder: "Name") { name in
            if folder {
                await store.addFolder(name: name, parent: parent)
            } else if let created = await store.addNote(name: name, parent: parent) {
                onOpen(created.id)
            }
        }
    }

    private func rename(_ node: DocNode) {
        prompt = TextPrompt(title: "Rename", placeholder: "Name", initial: node.name, action: "Rename") { name in
            guard name != node.name else { return }
            // Wiki links name a note by its path, so a rename orphans them; say so before it happens.
            let references = node.isFolder ? 0 : await store.renameImpact(node.id)
            guard references > 0 else {
                await store.rename(node, to: name)
                return
            }
            confirmation = Confirmation(
                title: "Links keep their old path",
                message: "\(references) \(references == 1 ? "note" : "notes") may link to this name. "
                    + "Renaming leaves those wiki links unresolved.",
                action: "Rename") {
                await store.rename(node, to: name)
            }
        }
    }

    private func confirmDelete(_ node: DocNode) {
        confirmation = Confirmation(
            title: "Delete \(node.name)",
            message: node.isFolder ? "Delete this folder and all of its notes and sketches?" : "Delete this note and its sketches?") {
            await store.delete(node)
        }
    }
}

/// A button at the head of a pane: a circle of glass with its symbol in it, as a bar's
/// buttons are, and their size. As bare symbols at the size of the heading's text they were
/// small marks in a row, and on a Mac hard to hit.
private struct PaneButton: View {
    @Environment(\.theme) private var theme
    var title: String
    var symbol: String
    var tint: Color
    var action: () -> Void
    @State private var hovering = false

    /// The size of the bar's own button for the app's sidebar, which is the button these are
    /// seen beside: 44 points on an iPad, 48 on a phone — a folding one opened out too, which
    /// is why it goes by the kind of device and not the room — and 36 in a Mac's window.
    static var size: CGFloat {
        #if os(macOS)
        36
        #else
        UITraitCollection.current.userInterfaceIdiom == .phone ? 48 : 44
        #endif
    }

    var body: some View {
        Button(action: action) {
            Image(systemName: symbol)
                .font(.system(size: Self.size * 0.42, weight: .medium))
                .foregroundStyle(tint)
                .frame(width: Self.size, height: Self.size)
                .contentShape(.circle)
        }
        .buttonStyle(.plain)
        .glassEffect(.regular.interactive(), in: .circle)
        // Interactive glass answers a press but not a pointer passing over it, and hears of
        // the pointer before what is drawn in it: the wash is laid over the glass, from outside.
        .overlay {
            Circle().fill(theme.textPrimary.opacity(hovering ? 0.12 : 0)).allowsHitTesting(false)
        }
        .onHover { hovering = $0 }
        .animation(.easeOut(duration: 0.12), value: hovering)
        .accessibilityLabel(title)
        .help(title)
    }
}
