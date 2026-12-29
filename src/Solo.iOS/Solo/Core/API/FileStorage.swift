import CryptoKit
import Foundation

// The instance's file storage (api/files, contract 1.18): large files an extension keeps
// outside the database. A file goes up in pieces, each small enough to send again when the
// connection drops, and carries on from what has arrived.

nonisolated struct StoredFile: Decodable, Sendable {
    var id: UUID
    var name: String
    var size: Int64
}

nonisolated struct FilePiece: Decodable, Sendable {
    var number: Int
    /// Hex, lower case.
    var sha256: String
}

nonisolated struct FileUpload: Decodable, Sendable {
    var id: UUID
    var size: Int64
    var pieceSize: Int64
    var missing: [Int]
    var held: [FilePiece]

    /// The bytes of the file that a piece is.
    func range(_ piece: Int) -> Range<Int64> {
        let from = Int64(piece) * pieceSize
        return from..<min(size, from + pieceSize)
    }
}

nonisolated private struct NewUpload: Encodable, Sendable {
    var projectId: UUID
    var extensionId: String
    var name: String
    var size: Int64
}

nonisolated struct FileTransferError: LocalizedError {
    var errorDescription: String?
}

/// Reads parts of a file off the main thread.
nonisolated enum FilePieces {
    @concurrent static func read(_ url: URL, _ range: Range<Int64>) async throws -> Data {
        let file = try FileHandle(forReadingFrom: url)
        defer { try? file.close() }
        try file.seek(toOffset: UInt64(range.lowerBound))
        let data = try file.read(upToCount: range.count) ?? Data()
        guard data.count == range.count else { throw FileTransferError(errorDescription: "The file changed while it was being sent.") }
        return data
    }

    static func sha256(_ data: Data) -> String {
        SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
    }

    /// Whether every piece the instance holds is of this very file. One edited since can be the same size.
    @concurrent static func match(_ url: URL, _ upload: FileUpload) async throws -> Bool {
        let size = try FileManager.default.attributesOfItem(atPath: url.path)[.size] as? Int64
        guard size == upload.size else { return false }
        for piece in upload.held {
            guard sha256(try await read(url, upload.range(piece.number))) == piece.sha256 else { return false }
        }
        return true
    }
}

extension APIClient {
    /// Puts a file into storage on an extension's behalf. `resuming` is an upload that stopped
    /// partway; `started` is told which one to resume should this one stop as well.
    func store(_ url: URL, name: String, projectId: UUID, extensionId: String, resuming: UUID? = nil,
               started: (UUID) -> Void = { _ in }, progress: @escaping @MainActor (Double) -> Void = { _ in }) async throws -> StoredFile {
        let size = try FileManager.default.attributesOfItem(atPath: url.path)[.size] as? Int64 ?? 0
        var found: FileUpload?
        if let resuming {
            do {
                let earlier: FileUpload = try await patiently { try await self.send("GET", "api/files/uploads/\(resuming.api)") }
                if try await FilePieces.match(url, earlier) { found = earlier }
            } catch let error as APIError where error.isNotFound {}
        }
        let upload: FileUpload
        if let found {
            upload = found
        } else {
            upload = try await patiently {
                try await self.send("POST", "api/files/uploads",
                                    body: NewUpload(projectId: projectId, extensionId: extensionId, name: name, size: size))
            }
        }
        started(upload.id)

        var pieces = Dictionary(uniqueKeysWithValues: upload.held.map { ($0.number, $0.sha256) })
        var sent = upload.held.reduce(Int64(0)) { $0 + Int64(upload.range($1.number).count) }
        progress(Double(sent) / Double(max(size, 1)))
        for number in upload.missing.sorted() {
            let range = upload.range(number)
            let data = try await FilePieces.read(url, range)
            let before = sent
            let answer = try await patiently {
                try await self.send(piece: data, "api/files/uploads/\(upload.id.api)/pieces/\(number)") { share in
                    Task { @MainActor in progress((Double(before) + share * Double(range.count)) / Double(size)) }
                }
            }
            // The instance's own account of what arrived, which has to be what was sent.
            let arrived = try await SoloJSON.decode(FilePiece.self, from: answer)
            guard arrived.sha256 == FilePieces.sha256(data) else { throw FileTransferError(errorDescription: "The file was damaged on its way. Try again.") }
            pieces[number] = arrived.sha256
            sent += Int64(range.count)
        }
        let hashes = pieces.sorted { $0.key < $1.key }.map(\.value)
        return try await patiently {
            try await self.send("POST", "api/files/uploads/\(upload.id.api)/complete", body: ["pieces": hashes])
        }
    }

    /// Gives back what an upload that will never finish takes up.
    func abandonUpload(_ id: UUID) async {
        try? await send("DELETE", "api/files/uploads/\(id.api)")
    }

    func storedFile(_ id: UUID, progress: @escaping @MainActor (Double) -> Void) async throws -> URL {
        try await download("api/files/\(id.api)") { share in Task { @MainActor in progress(share) } }
    }

    /// Tries again when the connection drops or a proxy in between is short of breath.
    private func patiently<T: Sendable>(_ operation: () async throws -> T) async throws -> T {
        for wait in [1.0, 2, 4] {
            do {
                return try await operation()
            } catch is ConnectionError {
                try await Task.sleep(for: .seconds(wait))
            } catch let error as APIError where [408, 429, 502, 504].contains(error.status) || (error.status == 503 && error.detail == nil) {
                try await Task.sleep(for: .seconds(min(error.retryAfter ?? wait, 60)))
            }
        }
        return try await operation()
    }
}
