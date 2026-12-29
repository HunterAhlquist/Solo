import SwiftUI

/// Stands in for art whose file holds no picture anything else can read: the kind of file it is.
struct ArtPlaceholder: View {
    var type: String

    var body: some View {
        VStack(spacing: 24) {
            Image(systemName: "paintpalette").font(.system(size: 110, weight: .light))
            Text(type.isEmpty ? "Concept art" : type.uppercased()).font(.system(size: 44, weight: .semibold))
            Text("No preview").font(.system(size: 26))
        }
        // Solid, as a picture is: the viewer's shadow is behind it. One picture does for light and dark.
        .foregroundStyle(Color(white: 0.65))
        .frame(width: 480, height: 480)
        .background(Color(white: 0.22))
    }
}

/// Takes the original of an artwork off the instance and hands it on: to the share sheet on an
/// iPhone or iPad, where it can be opened in the app it was drawn in or saved to Files, and to
/// a place in the Finder on a Mac.
struct ArtDownload: ViewModifier {
    struct Request: Equatable, Identifiable {
        var id: UUID
        var name: String
        /// The artwork it is of, for what comes back to be known as that (ArtInbox.swift).
        var taken: TakenArt?

        init(_ version: DocArtVersion, of art: DocArt, in store: DocVaultStore, session: Session) {
            id = version.fileId
            name = art.fileName(of: version)
            taken = TakenArt(projectId: store.projectId, projectName: session.projects.project(store.projectId)?.name ?? "", vaultId: store.vaultId,
                             vaultName: store.vault?.name ?? "", art: art, basis: art.current.id)
        }
    }

    @Environment(Session.self) private var session
    @Binding var request: Request?
    /// How much of it has come, while it is coming.
    @Binding var progress: Double?
    @State private var file: DownloadedArt?
    @State private var saving = false

    private struct DownloadedArt: Identifiable {
        var url: URL
        var id: URL { url }
    }

    func body(content: Content) -> some View {
        content
            .task(id: request) {
                guard let wanted = request else { return }
                progress = 0
                defer { progress = nil }
                do {
                    // From this device where it is kept, which costs neither time nor room.
                    if let here = session.docsOffline.art.file(wanted.id) {
                        file = DownloadedArt(url: try await ArtFiles.copy(here, as: wanted.name))
                    } else {
                        let came = try await session.api.storedFile(wanted.id) { if progress != nil { progress = $0 } }
                        file = DownloadedArt(url: try await ArtFiles.name(came, wanted.name))
                    }
                    saving = true
                    if let taken = wanted.taken { TakenArts.took(taken, session.docsOffline.art.scope) }
                } catch is CancellationError {
                } catch let error as URLError where error.code == .cancelled {
                } catch {
                    session.toasts.error(error, fallback: "The file couldn't be downloaded.")
                }
                request = nil
            }
            #if os(macOS)
            .fileMover(isPresented: $saving, file: file?.url) { result in
                if case .failure(let error) = result { session.toasts.error(error, fallback: "The file couldn't be saved.") }
                discard()
            } onCancellation: {
                discard()
            }
            #else
            .sheet(item: $file, onDismiss: discard) { ShareSheet(url: $0.url).ignoresSafeArea().presentationDetents([.medium, .large]) }
            #endif
    }

    private func discard() {
        if let url = file?.url { try? FileManager.default.removeItem(at: url.deletingLastPathComponent()) }
        file = nil
    }
}

#if os(iOS)
private struct ShareSheet: UIViewControllerRepresentable {
    var url: URL

    func makeUIViewController(context: Context) -> UIActivityViewController {
        UIActivityViewController(activityItems: [url], applicationActivities: nil)
    }

    func updateUIViewController(_ controller: UIActivityViewController, context: Context) {}
}
#endif

extension View {
    func downloadsArt(_ request: Binding<ArtDownload.Request?>, progress: Binding<Double?>) -> some View {
        modifier(ArtDownload(request: request, progress: progress))
    }
}

/// Every version of an artwork that is kept, newest first. Any of them can be downloaded, or made the current one.
struct ArtHistorySheet: View {
    @Environment(\.dismiss) private var dismiss
    @Environment(\.theme) private var theme
    @Environment(Session.self) private var session
    var store: DocVaultStore
    var artId: UUID
    var canWrite: Bool

    @State private var versions: [DocArtVersion]?
    @State private var names: [UUID: String] = [:]
    @State private var request: ArtDownload.Request?
    @State private var progress: Double?
    @State private var busy = false

    private var art: DocArt? { store.art.first { $0.id == artId } }

    var body: some View {
        NavigationStack {
            GroupedList {
                if let versions, let art {
                    Section {
                        ForEach(versions) { row($0, of: art) }
                    } footer: {
                        Text("The 10 versions before the current one are kept.")
                    }
                    .themedRow()
                } else {
                    ProgressView()
                }
            }
            .themedList()
            .navigationTitle("Version History")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) { Button("Done") { dismiss() } }
            }
            .downloadsArt($request, progress: $progress)
        }
        // Again when the art changes, which is when there is a version more.
        .task(id: art?.version) {
            if let fresh = await store.artVersions(artId) { versions = fresh } else if versions == nil { dismiss() }
        }
        .task { names = await store.authors() }
    }

    private func row(_ version: DocArtVersion, of art: DocArt) -> some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text(version.createdAt.stamp).foregroundStyle(theme.textPrimary)
                Text("\(author(version)) \u{00B7} \(version.name) \u{00B7} \(version.size.formatted(.byteCount(style: .file)))")
                    .font(.caption).foregroundStyle(theme.textSecondary).lineLimit(2)
            }
            Spacer(minLength: 0)
            if version.id == art.current.id {
                badge("Current")
            } else if art.conflicts.contains(where: { $0.id == version.id }) {
                badge("Not chosen yet")
            }
            if request?.id == version.fileId {
                ProgressView(value: progress ?? 0).progressViewStyle(.circular).controlSize(.small)
            } else {
                Button("Download", systemImage: "arrow.down.circle") {
                    request = ArtDownload.Request(version, of: art, in: store, session: session)
                }
                .labelStyle(.iconOnly)
                .buttonStyle(.borderless)
                .disabled(request != nil)
                .help("Download")
            }
            if canWrite, version.id != art.current.id {
                Button("Make Current", systemImage: "clock.arrow.circlepath") {
                    Task {
                        busy = true
                        _ = await store.useArt(art, version)
                        busy = false
                    }
                }
                .labelStyle(.iconOnly)
                .buttonStyle(.borderless)
                .disabled(busy)
                .help("Make Current")
            }
        }
    }

    private func author(_ version: DocArtVersion) -> String {
        version.createdBy == session.user.id ? "You" : names[version.createdBy] ?? "Someone else"
    }

    private func badge(_ text: String) -> some View {
        Text(text)
            .font(.caption2.weight(.medium))
            .padding(.horizontal, 8).padding(.vertical, 3)
            .background(theme.surface, in: .capsule)
            .foregroundStyle(theme.textSecondary)
    }
}

/// Two people replaced the art from the same version. Neither file is lost: this says so, lets
/// the person look at the other one, and asks which it should be.
struct ArtConflictBar: View {
    @Environment(\.theme) private var theme
    @Environment(Session.self) private var session
    var store: DocVaultStore
    var art: DocArt
    var other: DocArtVersion
    @Binding var showingOther: Bool

    @State private var names: [UUID: String] = [:]
    @State private var busy = false

    private var mine: Bool { other.createdBy == session.user.id }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(mine ? "\(name(art.current)) replaced this before your version arrived. Yours is kept beside it."
                : "\(name(other)) replaced an older version of this. It is kept beside this one.")
                .font(.subheadline)
                .foregroundStyle(theme.textPrimary)
                .fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 16) {
                Button(showingOther ? (mine ? "Show Theirs" : "Show Current") : (mine ? "Show Mine" : "Show Other")) { showingOther.toggle() }
                Spacer()
                Button(mine ? "Use Mine" : "Use Other") { settle { await store.useArt(art, other) } }
                Button(mine ? "Keep Theirs" : "Keep Current") { settle { await store.keepArt(art, over: other) } }
            }
            .buttonStyle(.borderless)
            .font(.subheadline.weight(.medium))
            .disabled(busy)
        }
        .padding(14)
        .frame(maxWidth: 520)
        .glassEffect(.regular, in: .rect(cornerRadius: 20))
        .padding(.horizontal, 16)
        .task { names = await store.authors() }
    }

    private func name(_ version: DocArtVersion) -> String { names[version.createdBy] ?? "Someone else" }

    private func settle(_ action: @escaping () async -> Bool) {
        Task {
            busy = true
            if await action() { showingOther = false }
            busy = false
        }
    }
}
