import Foundation

// Concept art: work made in another app, kept in the instance's file storage as the file it
// is. A note embeds its path, which never changes; what people see is its title, and the
// picture is a preview made by whichever client uploaded it.

nonisolated struct DocArtVersion: Codable, Hashable, Sendable, Identifiable {
    var id: UUID
    var fileId: UUID
    var previewFileId: UUID?
    /// What its file was uploaded as.
    var name: String
    var size: Int64
    var createdBy: UUID
    var createdAt: Date

    /// The file's type, as a name ends in it: "psd". Empty where the name has none.
    var type: String { (name as NSString).pathExtension.lowercased() }
}

nonisolated struct DocArt: Codable, Hashable, Sendable, Identifiable {
    var id: UUID
    var noteId: UUID
    var title: String
    var path: String
    var current: DocArtVersion
    /// Versions sent by someone who hadn't seen the current one yet, until anyone chooses between them.
    var conflicts: [DocArtVersion]
    var version: UInt32
    /// The title with the type of the current version, which is what a download of it is called.
    var fileName: String

    /// Named as what a version was made from, for one made from something other than what it was
    /// agreed to replace. It is never the current one, so the instance keeps the two beside each other.
    static let elsewhere = UUID(uuid: (0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))

    /// The version made of a file that was sent, in what the instance answered. None when someone
    /// has put another in its place already: the current one is then theirs, and still to be seen.
    func version(of file: UUID?) -> DocArtVersion? { ([current] + conflicts).first { $0.fileId == file } }

    func fileName(of version: DocArtVersion) -> String {
        version.type.isEmpty ? title : "\(title).\(version.type)"
    }
}

nonisolated struct DocArtList: Codable, Sendable {
    /// False when the instance has no file storage: what is there can still be listed.
    var available: Bool
    var maxFileBytes: Int64
    var art: [DocArt]
}

nonisolated private struct NewArt: Encodable, Sendable {
    var fileId: UUID
    var previewFileId: UUID?
    var path: String?
}

nonisolated private struct NewArtVersion: Encodable, Sendable {
    var fileId: UUID
    var previewFileId: UUID?
    var baseVersionId: UUID
    var again: Bool
}

nonisolated private struct ArtTitle: Encodable, Sendable {
    var title: String
    var version: UInt32
}

nonisolated private struct ArtChoice: Encodable, Sendable {
    var versionId: UUID
    var baseVersionId: UUID
}

extension APIClient {
    private func art(_ projectId: UUID, _ vaultId: UUID) -> String {
        "api/ext/design-docs/projects/\(projectId.api)/vaults/\(vaultId.api)/art"
    }

    func docArt(_ projectId: UUID, _ vaultId: UUID) async throws -> DocArtList { try await get(art(projectId, vaultId)) }

    /// As the instance has it now, or an error: never what it said before.
    func docArtNow(_ projectId: UUID, _ vaultId: UUID) async throws -> DocArtList { try await send("GET", art(projectId, vaultId)) }

    /// Newest first, the current one and any still to choose between included.
    func docArtVersions(_ projectId: UUID, _ vaultId: UUID, _ id: UUID) async throws -> [DocArtVersion] {
        try await get("\(art(projectId, vaultId))/\(id.api)/versions")
    }

    /// `path` is where a note has embedded it already, made here while the instance was out of reach.
    func addDocArt(_ projectId: UUID, _ vaultId: UUID, noteId: UUID, file: UUID, preview: UUID?, path: String? = nil) async throws -> DocArt {
        try await send("POST", "\(art(projectId, vaultId))/notes/\(noteId.api)", body: NewArt(fileId: file, previewFileId: preview, path: path))
    }

    /// `basis` is the version it was made from. When that is no longer the current one, both are kept.
    /// `again` where that was this person's own last save, from an app they still have it open in:
    /// for a while the instance has this take its place, rather than follow it.
    func replaceDocArt(_ projectId: UUID, _ vaultId: UUID, _ id: UUID, file: UUID, preview: UUID?, basis: UUID,
                       again: Bool = false) async throws -> DocArt {
        try await send("POST", "\(art(projectId, vaultId))/\(id.api)/versions",
                       body: NewArtVersion(fileId: file, previewFileId: preview, baseVersionId: basis, again: again))
    }

    func useDocArtVersion(_ projectId: UUID, _ vaultId: UUID, _ art: DocArt, _ version: UUID) async throws -> DocArt {
        try await send("PUT", "\(self.art(projectId, vaultId))/\(art.id.api)/current",
                       body: ArtChoice(versionId: version, baseVersionId: art.current.id))
    }

    /// Settles a conflict for the current version; the other stays in the history.
    func keepDocArt(_ projectId: UUID, _ vaultId: UUID, _ id: UUID, over version: UUID) async throws -> DocArt {
        try await send("DELETE", "\(art(projectId, vaultId))/\(id.api)/conflicts/\(version.api)")
    }

    func renameDocArt(_ projectId: UUID, _ vaultId: UUID, _ art: DocArt, title: String) async throws -> DocArt {
        try await send("PUT", "\(self.art(projectId, vaultId))/\(art.id.api)", body: ArtTitle(title: title, version: art.version))
    }

    func deleteDocArt(_ projectId: UUID, _ vaultId: UUID, _ art: DocArt) async throws {
        try await send("DELETE", "\(self.art(projectId, vaultId))/\(art.id.api)?version=\(art.version)")
    }
}
