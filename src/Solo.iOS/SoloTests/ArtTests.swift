import Foundation
import ImageIO
import Testing
import UniformTypeIdentifiers
import ZIPFoundation
@testable import Solo

// Concept art: the picture found inside each app's file, and the pieces a file is sent in.
@Suite struct ArtTests {
    private func file(_ data: Data, _ name: String = "Boss.art") async throws -> URL { try await ArtFiles.write(data, as: name) }

    /// A picture of one colour, `clear` where it can be seen through.
    private func png(_ width: Int, _ height: Int, clear: Bool = false) throws -> Data {
        let picture = PlatformImage.render(size: CGSize(width: width, height: height), opaque: !clear) { context in
            context.setFillColor(CGColor(red: 1, green: 0, blue: 0, alpha: 1))
            context.fill(CGRect(x: 0, y: 0, width: clear ? width / 2 : width, height: height))
        }
        return try #require(picture?.pngRepresentation)
    }

    private func size(_ data: Data?) throws -> (width: Int, height: Int, type: String) {
        let data = try #require(data)
        let source = try #require(CGImageSourceCreateWithData(data as CFData, nil))
        let image = try #require(CGImageSourceCreateImageAtIndex(source, 0, nil))
        let type = try #require(CGImageSourceGetType(source))
        return (image.width, image.height, type as String)
    }

    @Test func aPreviewIsNoLargerThanTheInstanceTakes() async throws {
        let made = try size(await ArtPreview.make(from: try await file(png(4000, 1000))))
        #expect(made.width == 2560 && made.height == 640 && made.type == UTType.jpeg.identifier)
    }

    @Test func artThatCanBeSeenThroughStaysSo() async throws {
        #expect(try size(await ArtPreview.make(from: try await file(png(20, 10, clear: true)))).type == UTType.png.identifier)
    }

    /// Whichever picture is the larger one: Krita's whole canvas comes before anybody's thumbnail.
    @Test func anArchiveGivesItsLargestPicture() async throws {
        let archive = try Archive(accessMode: .create)
        for (name, data) in [("Thumbnails/thumbnail.png", try png(10, 10)), ("mergedimage.png", try png(30, 20)), ("maindoc.xml", Data("x".utf8))] {
            try archive.addEntry(with: name, type: .file, uncompressedSize: Int64(data.count), compressionMethod: .deflate) { position, count in
                data[Int(position)..<Int(position) + count]
            }
        }
        let bytes = try #require(archive.data)
        let made = try size(await ArtPreview.make(from: try await file(bytes, "Boss.kra")))
        #expect(made.width == 30 && made.height == 20)
    }

    /// An archive says how large each entry is, and it may say anything.
    @Test func anArchiveThatHoldsMoreThanItSaysIsLeftAlone() async throws {
        let archive = try Archive(accessMode: .create), data = try png(400, 300)
        try archive.addEntry(with: "mergedimage.png", type: .file, uncompressedSize: Int64(data.count), compressionMethod: .deflate) { position, count in
            data[Int(position)..<Int(position) + count]
        }
        var bytes = try #require(archive.data)
        // The size in the central directory, 24 bytes into the entry: what the check beforehand goes by.
        let directory = try #require(bytes.range(of: Data([0x50, 0x4B, 1, 2]), options: .backwards)?.lowerBound)
        bytes.replaceSubrange(directory + 24..<directory + 28, with: Data([1, 0, 0, 0]))
        let small = try await file(bytes, "Boss.kra")
        #expect(ArtPreview.archived(small, limit: data.count - 1) == nil)
        #expect(ArtPreview.archived(small, limit: data.count) != nil)
    }

    @Test func anAffinityFileGivesTheLastPictureInIt() async throws {
        let data = Data([0, 0xFF, 0x4B, 0x41, 9, 9, 9, 9]) + (try png(5, 5)) + Data(repeating: 7, count: 50) + (try png(12, 6)) + Data(repeating: 3, count: 40)
        let made = try size(await ArtPreview.make(from: try await file(data, "Boss.af")))
        #expect(made.width == 12 && made.height == 6)
    }

    /// A Photoshop file of one red pixel, whose resources say whether its flattened picture is real.
    private func psd(real: Bool) -> Data {
        var data = Data("8BPS".utf8) + Data([0, 1, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 1, 0, 0, 0, 1, 0, 8, 0, 3])
        data += Data([0, 0, 0, 0])
        // One resource with a name of an odd length ahead of the one that is looked for.
        let named = Data("8BIM".utf8) + Data([0x03, 0xED, 2, 65, 66, 0, 0, 0, 0, 1, 5, 0])
        let version = Data("8BIM".utf8) + Data([0x04, 0x21, 0, 0, 0, 0, 0, 6, 0, 0, 0, 1, real ? 1 : 0, 0])
        data += Data([0, 0, 0, UInt8(named.count + version.count)]) + named + version
        data += Data([0, 0, 0, 0]) + Data([0, 0, 255, 0, 0])
        return data
    }

    @Test func aPhotoshopFileWithoutItsWholePictureHasNone() async throws {
        #expect(await ArtPreview.make(from: try await file(psd(real: true), "Boss.psd")) != nil)
        #expect(await ArtPreview.make(from: try await file(psd(real: false), "Boss.psd")) == nil)
    }

    @Test func aFileNobodyElseCanReadHasNoPreview() async throws {
        #expect(await ArtPreview.make(from: try await file(Data("CSFCHUNK and the rest of it".utf8), "Boss.clip")) == nil)
    }

    @Test func aFileIsSentInPiecesThatMakeItUp() async throws {
        let data = Data((0..<250).map(UInt8.init)), url = try await file(data)
        let upload = FileUpload(id: UUID(), size: 250, pieceSize: 100, missing: [1, 2],
                                held: [FilePiece(number: 0, sha256: FilePieces.sha256(data[0..<100]))])
        var whole = Data()
        for piece in 0..<3 { whole += try await FilePieces.read(url, upload.range(piece)) }
        #expect(whole == data && upload.range(2).count == 50)
        #expect(try await FilePieces.match(url, upload))
    }

    /// The same size, and not the same file: it starts over rather than end as half of each.
    @Test func anUploadIsNotCarriedOnWithAnotherFile() async throws {
        let url = try await file(Data(repeating: 1, count: 250))
        let upload = FileUpload(id: UUID(), size: 250, pieceSize: 100, missing: [1, 2],
                                held: [FilePiece(number: 0, sha256: FilePieces.sha256(Data(repeating: 2, count: 100)))])
        #expect(try await FilePieces.match(url, upload) == false)
    }

    @Test func artIsReadAsTheInstanceWritesIt() async throws {
        let list = try await SoloJSON.decode(DocArtList.self, from: Data("""
        {"available":true,"maxFileBytes":500,"art":[{"id":"01a1d76f-1d97-759a-86f7-ae4c9798256b","noteId":"01a1d76f-1d97-759a-86f7-ae4c9798256b",
        "title":"Boss v2.1","path":"attachments/x/boss.art","current":{"id":"01a1d76f-1d97-759a-86f7-ae4c9798256b","fileId":"01a1d76f-1d97-759a-86f7-ae4c9798256b",
        "previewFileId":null,"name":"boss_FINAL.PSD","size":7,"width":null,"height":null,"createdBy":"01a1d76f-1d97-759a-86f7-ae4c9798256b",
        "createdAt":"2026-12-28T13:00:00.1234567+00:00"},"conflicts":[],"version":4,"fileName":"Boss v2.1.psd"}]}
        """.utf8))
        let art = try #require(list.art.first)
        #expect(art.current.type == "psd" && art.fileName(of: art.current) == art.fileName)
        // What a note shows it as is its title, not the name in its path.
        #expect(NoteEmbed.art(art).name == "Boss v2.1" && NoteEmbed.art(art).label == "Concept art Boss v2.1")
    }

    @Test func aDownloadCarriesTheTitle() async throws {
        let url = try await ArtFiles.name(try await file(Data([1])), "Act 1/2: Boss.psd")
        #expect(url.lastPathComponent == "Act 1-2- Boss.psd")
    }
}

/// Art of a downloaded design doc: what is shown before the instance has it, and what becomes of that when it does.
@Suite struct ArtChangeTests {
    private let vault = UUID(), project = UUID(), note = UUID(), me = UUID()

    private func change(_ art: UUID, basis: UUID? = nil, at time: TimeInterval, preview: UUID? = nil) -> ArtChange {
        ArtChange(vaultId: vault, projectId: project, created: Date(timeIntervalSince1970: time), basis: basis, artId: art, noteId: note, title: "Ogre",
                  path: "attachments/x/Ogre.art", name: "ogre.PSD", size: 9, fileId: UUID(), previewId: preview, previewName: "preview.png")
    }

    private func version(_ file: UUID = UUID()) -> DocArtVersion {
        DocArtVersion(id: UUID(), fileId: file, previewFileId: UUID(), name: "ogre.kra", size: 5, createdBy: UUID(), createdAt: .now)
    }

    private func art(_ current: DocArtVersion, conflicts: [DocArtVersion] = [], id: UUID = UUID()) -> DocArt {
        DocArt(id: id, noteId: note, title: "Ogre", path: "attachments/x/Ogre.art", current: current, conflicts: conflicts, version: 3, fileName: "Ogre.kra")
    }

    @Test func artAddedAndReplacedHereIsShownAsItStands() {
        let id = UUID(), first = change(id, at: 1), second = change(id, basis: first.id, at: 2)
        let shown = ArtChanges.projected([], [second, first], user: me)
        #expect(shown.count == 1 && shown[0].current.id == second.id && shown[0].fileName == "Ogre.psd" && shown[0].current.createdBy == me)
        // Once the instance lists it, before this device has heard so, it isn't there twice.
        #expect(ArtChanges.projected([art(version())], [first], user: me).count == 1)
    }

    @Test func whatWasMadeFromAnUploadFollowsWhatItBecame() {
        let id = UUID(), preview = UUID(), stored = UUID(), storedPreview = UUID()
        var first = change(id, at: 1, preview: preview)
        let second = change(id, basis: first.id, at: 2, preview: preview)
        first.storedFile = stored
        first.storedPreview = storedPreview
        let made = art(version(stored)), left = ArtChanges.settled(first, as: made, in: [first, second])
        #expect(left.count == 1 && left[0].artId == made.id && left[0].basis == made.current.id && left[0].previewId == storedPreview)
    }

    /// Someone else's came first, so the first replacement is beside it. The second was made
    /// from that, not from theirs, and may not take the place of theirs unseen.
    @Test func afterAConflictTheNextReplacementIsAConflictToo() {
        let theirs = version(), stored = UUID()
        let made = art(theirs, conflicts: [version(stored)])
        var first = change(made.id, basis: UUID(), at: 1)
        let second = change(made.id, basis: first.id, at: 2)
        first.storedFile = stored
        #expect(ArtChanges.settled(first, as: made, in: [first, second]).first?.basis == DocArt.elsewhere)
    }

    /// Someone put another in its place before the instance answered: that one is still to be seen.
    @Test func whatIsCurrentByTheAnswerIsNotTakenForOnesOwn() {
        let base = UUID(), stored = UUID(), made = art(version())
        var first = change(made.id, basis: base, at: 1)
        first.storedFile = stored
        #expect(made.version(of: stored) == nil && made.version(of: made.current.fileId) == made.current)
        #expect(ArtChanges.settled(first, as: made, in: [first, change(made.id, basis: first.id, at: 2)]).first?.basis == DocArt.elsewhere)
        // They may have gone back to the very version it was made from, which the instance would then let the next one replace.
        let back = art(DocArtVersion(id: base, fileId: UUID(), previewFileId: nil, name: "ogre.kra", size: 5, createdBy: UUID(), createdAt: .now), id: made.id)
        #expect(ArtChanges.settled(first, as: back, in: [first, change(made.id, basis: first.id, at: 2)]).first?.basis == DocArt.elsewhere)
    }

    /// The same of art that was new: there is no version before it to name, and theirs is not it.
    @Test func newArtThatIsReplacedAtOnceIsNotGoneOnFromUnseen() {
        let id = UUID(), made = art(version(), id: id)
        var first = change(id, at: 1)
        first.storedFile = UUID()
        #expect(ArtChanges.settled(first, as: made, in: [first, change(id, basis: first.id, at: 2)]).first?.basis == DocArt.elsewhere)
    }

    /// A file that was taken from another version than the one shown is beside it, whatever is
    /// gone back to before it arrives.
    @Test func whatWasTakenEarlierDoesNotStandInForWhatWasShown() {
        let taken = UUID(), mine = UUID(), theirs = UUID()
        #expect(ArtChanges.basis(shown: theirs, taken: nil, [:]) == theirs)
        #expect(ArtChanges.basis(shown: taken, taken: taken, [taken: mine]) == taken, "Gone back to, and shown")
        #expect(ArtChanges.basis(shown: mine, taken: taken, [taken: mine]) == mine)
        #expect(ArtChanges.basis(shown: theirs, taken: taken, [:]) == DocArt.elsewhere)
        #expect(ArtChanges.basis(shown: theirs, taken: taken, [taken: mine]) == DocArt.elsewhere)
    }

    /// Saved on in an art app, though, it goes on from this person's own, so that there is one
    /// version of theirs to choose and not one for every save.
    @Test func savedOnBesideSomeoneElsesItGoesOnFromItsOwn() {
        let mine = version(UUID()), made = art(version(), conflicts: [mine])
        var first = change(made.id, basis: UUID(), at: 1), second = change(made.id, basis: first.id, at: 2)
        first.storedFile = mine.fileId
        second.again = true
        #expect(ArtChanges.settled(first, as: made, in: [first, second]).first?.basis == mine.id)
    }

    @Test func aRefusedChangeHoldsBackOnlyItsOwnArt() {
        let id = UUID()
        var first = change(id, at: 1)
        let second = change(id, basis: first.id, at: 2), other = change(UUID(), basis: UUID(), at: 3)
        first.error = "No."
        #expect(ArtChanges.sendable([second, other, first]).map(\.id) == [other.id])
        #expect(ArtChanges.discarding(first, from: [first, second, other]).map(\.id) == [other.id])
        // A replacement given up leaves the next one made from what it was itself made from.
        let base = UUID()
        var replaced = change(id, basis: base, at: 1)
        let later = change(id, basis: replaced.id, at: 2)
        #expect(ArtChanges.discarding(replaced, from: [replaced, later]).map(\.basis) == [base])
        replaced.storedFile = UUID()
        #expect(ArtChanges.discarding(replaced, from: [replaced, later]).map(\.basis) == [DocArt.elsewhere], "It may have arrived unheard of")
    }

    @Test func aPictureThatWasKeptIsStillSentWithoutTheOneItCameWith() {
        let id = UUID(), picture = UUID()
        var first = change(id, basis: UUID(), at: 1), second = change(id, basis: first.id, at: 2), third = change(id, basis: second.id, at: 3)
        (first.previewId, first.previewName, first.storedPreview) = (picture, "preview.png", UUID())
        (second.previewId, second.previewName, third.previewId, third.previewName) = (picture, nil, picture, nil)
        let left = ArtChanges.discarding(first, from: [third, first, second]).sorted(by: ArtChange.order)
        #expect(left.map(\.previewName) == ["preview.png", nil])
        #expect(left.map(\.storedPreview) == [first.storedPreview, nil])
        #expect(left.allSatisfy { $0.previewId == picture })
        // The answer about the first came after all: it has the picture there, and nothing of it to send.
        var late = first
        late.storedFile = UUID()
        let made = DocArt(id: id, noteId: UUID(), title: "Boss", path: "Boss.art",
                          current: DocArtVersion(id: UUID(), fileId: late.storedFile!, name: "Boss.psd", size: 1, createdBy: UUID(), createdAt: .now),
                          conflicts: [], version: 1, fileName: "Boss.psd")
        let after = ArtChanges.settled(late, as: made, in: left)
        #expect(after.allSatisfy { $0.previewId == first.storedPreview && $0.previewName == nil && $0.storedPreview == nil })
        // One with a picture of its own has no use for it.
        (second.previewId, second.previewName) = (UUID(), "other.png")
        #expect(ArtChanges.discarding(first, from: [first, second]).map(\.previewName) == ["other.png"])
    }

    @Test func titlesAreWhatTheInstanceWouldCallThem() {
        #expect(["Boss.psd", "a/b:c.kra", ".psd", "..", "  x .af"].map(ArtChanges.title) == ["Boss", "a-b-c", ".psd", "Concept art", "x"])
    }

    @Test func anErrandIsReadBackFromItsTask() {
        for errand in [ArtErrand.fetch(UUID()), .piece(upload: UUID(), number: 12)] { #expect(ArtErrand(errand.text) == errand) }
        #expect(ArtErrand("fetch|x") == nil && ArtErrand(nil) == nil)
    }

    @Test func theArchiveHasTheOriginalsUnderTheirTitles() async throws {
        let one = try await ArtFiles.write(Data(repeating: 1, count: 3_000_000), as: "one"), two = try await ArtFiles.write(Data([2]), as: "two")
        let paths = OfflineRecovery.artPaths([("Ogre", "psd", one), ("Ogre", "psd", two), ("Imp", "", two)])
        #expect(paths.map(\.path) == ["Concept art/Ogre.psd", "Concept art/Ogre 2.psd", "Concept art/Imp"])
        let archive = try Archive(url: try await OfflineRecovery.zip(["Note.md": Data("n".utf8)], art: paths, as: "a.zip"), accessMode: .read)
        var read = Data()
        _ = try archive.extract(try #require(archive["Concept art/Ogre.psd"])) { read.append($0) }
        #expect(try read == Data(contentsOf: one) && archive["Note.md"] != nil)
    }
}

/// The files of art that is still to be sent, and the list that says what they are.
@Suite(.serialized) @MainActor struct KeptArtTests {
    private let api = APIClient(baseURL: URL(string: "https://kept-\(UUID().api).invalid")!), person = UUID()
    private let art = DocArt(id: UUID(), noteId: UUID(), title: "Boss", path: "attachments/n/Boss.art",
                             current: DocArtVersion(id: UUID(), fileId: UUID(), name: "Boss.psd", size: 4, createdBy: UUID(), createdAt: .now),
                             conflicts: [], version: 1, fileName: "Boss.psd")

    private func made() throws -> (vaults: OfflineVaults, folder: URL) {
        let vaults = OfflineVaults(api: api, userId: person)
        return (vaults, URL.applicationSupportDirectory.appending(path: "OfflineDocs/\(vaults.art.scope)/art"))
    }

    private func replace(_ vaults: OfflineVaults, with file: URL) throws {
        _ = try vaults.art.replace(art, with: file, name: "Boss.psd", size: 4, preview: nil, kept: nil, shared: true, in: UUID(), of: UUID())
    }

    private func files(_ folder: URL) throws -> [String] {
        try FileManager.default.contentsOfDirectory(atPath: folder.path).filter { UUID(uuidString: $0) != nil }
    }

    @Test func aFileThatCannotBeKeptIsGivenBack() async throws {
        let (vaults, folder) = try made(), record = folder.appending(path: "changes.json")
        defer { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }
        // Nothing can be written where a folder with something in it stands.
        try FileManager.default.createDirectory(at: record.appending(path: "x"), withIntermediateDirectories: true)
        let file = try await ArtFiles.write(Data("work".utf8), as: "Boss.psd")
        #expect(throws: (any Error).self) { try replace(vaults, with: file) }
        #expect(try Data(contentsOf: file) == Data("work".utf8))
        #expect(vaults.art.changes.isEmpty)
        #expect(try files(folder).isEmpty)

        try FileManager.default.removeItem(at: record)
        try replace(vaults, with: file)
        #expect(OfflineVaults(api: api, userId: person).art.changes.count == 1)
    }

    enum Trouble: CaseIterable { case damaged, lockedList, lockedFolder }

    @Test(arguments: Trouble.allCases) func aListThatCannotBeReadCostsNoFiles(_ trouble: Trouble) async throws {
        let (first, folder) = try made(), record = folder.appending(path: "changes.json")
        defer { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }
        try replace(first, with: try await ArtFiles.write(Data("work".utf8), as: "Boss.psd"))
        first.art.stop()
        let kept = try #require(first.art.changes.first)
        let locked = trouble == .lockedFolder ? folder : record
        if trouble == .damaged {
            try Data("[{".utf8).write(to: record)
        } else {
            try FileManager.default.setAttributes([.posixPermissions: 0], ofItemAtPath: locked.path)
        }

        let second = OfflineVaults(api: api, userId: person)
        #expect(second.art.changes.isEmpty)
        second.art.tidy()
        if trouble != .damaged {
            // Readable again, as after the device was unlocked, it goes on from what was there.
            try FileManager.default.setAttributes([.posixPermissions: trouble == .lockedFolder ? 0o700 : 0o600], ofItemAtPath: locked.path)
        }
        #expect(try files(folder).count == 1)
        try replace(second, with: try await ArtFiles.write(Data("more".utf8), as: "Boss.psd"))
        #expect(second.art.changes.count == (trouble == .damaged ? 1 : 2))
        #expect(second.art.file(kept.fileId) != nil)
        second.art.tidy()
        #expect(try files(folder).count == 2)
        second.art.stop()
    }

    private func vaults(_ vault: OfflineVault, _ commands: [OfflineCommand] = []) throws -> (OfflineVaults, URL) {
        let (first, folder) = try made(), root = folder.deletingLastPathComponent()
        first.art.stop()
        try JSONEncoder().encode([vault]).write(to: root.appending(path: "vaults.json"))
        try JSONEncoder().encode(commands).write(to: root.appending(path: "commands.json"))
        return (OfflineVaults(api: api, userId: person), root)
    }

    @Test(arguments: [(true, true, false), (true, false, false), (true, true, true), (false, false, false)])
    func aDesignDocKnownToTakeNothingRefuses(_ ready: Bool, _ canWrite: Bool, _ unavailable: Bool) throws {
        let vault = OfflineVault(id: UUID(), projectId: UUID(), projectAlias: "game", name: "Bible", ready: ready, canWrite: canWrite, unavailable: unavailable)
        let (vaults, root) = try vaults(vault)
        defer { vaults.art.stop(); try? FileManager.default.removeItem(at: root) }
        #expect(vaults.refuses(vault.id) == (ready && (unavailable || !canWrite)))
        #expect(!vaults.refuses(UUID()))
    }

    @Test(arguments: [true, false], [true, false]) func aDesignDocRefusesByHowItStandsHere(_ closed: Bool, _ rejected: Bool) throws {
        let id = UUID(), project = UUID()
        // As the instance last had it: the other way round.
        let tree = DocTree(vault: DocVault(id: id, name: "Bible", isClosed: !closed, closedAt: nil, version: 1), folders: [], notes: [])
        let base = OfflineBase(tree: tree, canWrite: closed, canManage: true, projectWrite: true)
        let vault = OfflineVault(id: id, projectId: project, projectAlias: "game", name: "Bible", ready: true, canWrite: closed, base: base)
        var command = OfflineCommand(vaultId: id, entity: .vault, action: .update, targetId: id, version: 1, name: "Bible")
        command.isClosed = closed
        command.error = rejected ? "Changed elsewhere." : nil
        let (vaults, root) = try vaults(vault, [command])
        defer { vaults.art.stop(); try? FileManager.default.removeItem(at: root) }
        #expect(vaults.refuses(id) == (rejected ? !closed : closed))
    }

    @Test func closingADesignDocStopsWhatIsOnItsWayToIt() async throws {
        // An instance that takes every connection and never says a word.
        let ear = socket(AF_INET, SOCK_STREAM, 0)
        defer { close(ear) }
        var address = sockaddr_in(), size = socklen_t(MemoryLayout<sockaddr_in>.size)
        address.sin_family = sa_family_t(AF_INET)
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let heard = withUnsafeMutablePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(ear, $0, size) == 0 && listen(ear, 64) == 0 && getsockname(ear, $0, &size) == 0 }
        }
        try #require(heard)
        let silent = APIClient(baseURL: URL(string: "http://127.0.0.1:\(UInt16(bigEndian: address.sin_port))")!)
        let first = OfflineVaults(api: silent, userId: person), root = URL.applicationSupportDirectory.appending(path: "OfflineDocs/\(first.art.scope)")
        first.art.stop()
        defer { try? FileManager.default.removeItem(at: root) }

        let id = UUID(), open = UUID(), upload = UUID(), other = UUID()
        func vault(_ id: UUID) -> OfflineVault {
            let tree = DocTree(vault: DocVault(id: id, name: "Bible", isClosed: false, closedAt: nil, version: 1), folders: [], notes: [])
            return OfflineVault(id: id, projectId: UUID(), projectAlias: "game", name: "Bible", ready: true, canWrite: true,
                                base: OfflineBase(tree: tree, canWrite: true, canManage: true, projectWrite: true))
        }
        func change(_ vault: UUID, _ upload: UUID) -> ArtChange {
            ArtChange(vaultId: vault, projectId: UUID(), basis: UUID(), shared: true, artId: UUID(), noteId: UUID(), title: "Boss", path: "Boss.art",
                      name: "Boss.psd", size: 4, fileId: UUID(), upload: upload)
        }
        try JSONEncoder().encode([vault(id), vault(open)]).write(to: root.appending(path: "vaults.json"))
        try JSONEncoder().encode([change(id, upload), change(open, other)]).write(to: root.appending(path: "art/changes.json"))
        let vaults = OfflineVaults(api: silent, userId: person)
        defer { vaults.art.stop() }

        let courier = ArtCourier.of(vaults.art.scope, folder: root.appending(path: "art", directoryHint: .isDirectory))
        for upload in [upload, other] { try courier.send(Data("work".utf8), of: upload, 0, silent.request("PUT", "piece")) }
        await #expect(courier.underway().count == 2)
        vaults.art.heard(.moved(.piece(upload: upload, number: 0), 2))
        #expect(vaults.art.transfer?.upload == upload)
        try vaults.changeVault(id, name: "Bible", isClosed: true)
        for _ in 0..<60 where await courier.underway().count > 1 { try await Task.sleep(for: .milliseconds(50)) }
        await #expect(courier.underway() == [.piece(upload: other, number: 0)])
        vaults.art.heard(.moved(.piece(upload: upload, number: 0), 4))
        #expect(vaults.art.transfer?.upload != upload, "It isn't on its way any more, though the other is")
        #expect(vaults.syncing, "The instance has not answered yet")
        await courier.drop { _ in true }
    }

    /// Replaced from the viewer it was made from what that showed, which the file taken out before may not be.
    @Test(arguments: [true, false]) func whatWasTakenGoesOnFromBeforeADiscardedReplacement(_ seen: Bool) async throws {
        let old = seen ? art.current.id : UUID()
        let (vaults, folder) = try made(), scope = vaults.art.scope
        defer {
            vaults.art.stop()
            try? FileManager.default.removeItem(at: folder.deletingLastPathComponent())
            UserDefaults.standard.removeObject(forKey: "solo.art.taken.\(scope)")
        }
        TakenArts.took(TakenArt(projectId: UUID(), projectName: "Game", vaultId: UUID(), vaultName: "Bible", art: art, basis: old), scope)
        try replace(vaults, with: try await ArtFiles.write(Data("work".utf8), as: "Boss.psd"))
        let change = try #require(vaults.art.changes.first)
        #expect(TakenArts.all(scope).first?.basis == change.id)
        try replace(vaults, with: try await ArtFiles.write(Data("more".utf8), as: "Boss.psd"))
        let next = try #require(vaults.art.changes.first { $0.id != change.id })
        vaults.art.discard(change.id)
        #expect(TakenArts.all(scope).first?.basis == next.id)
        vaults.art.discard(next.id)
        #expect(TakenArts.all(scope).first?.basis == old)
        #expect(vaults.art.basis(of: art, taken: TakenArts.all(scope).first?.basis) == (seen ? art.current.id : DocArt.elsewhere))
    }

    @Test func aReplacementTakenOutItselfGoesOnFromWhatItReplaced() async throws {
        let (vaults, folder) = try made(), scope = vaults.art.scope
        defer {
            vaults.art.stop()
            try? FileManager.default.removeItem(at: folder.deletingLastPathComponent())
            UserDefaults.standard.removeObject(forKey: "solo.art.taken.\(scope)")
        }
        func take(_ version: UUID) {
            var art = art
            art.current.id = version
            TakenArts.took(TakenArt(projectId: UUID(), projectName: "Game", vaultId: UUID(), vaultName: "Bible", art: art, basis: version), scope)
        }
        take(UUID())
        try replace(vaults, with: try await ArtFiles.write(Data("work".utf8), as: "Boss.psd"))
        let change = try #require(vaults.art.changes.first)
        take(change.id)
        vaults.art.discard(change.id)
        #expect(TakenArts.all(scope).map(\.basis) == [art.current.id])
    }

    @Test func aListDamagedTwiceIsSetAsideTwice() async throws {
        let (first, folder) = try made(), record = folder.appending(path: "changes.json")
        defer { try? FileManager.default.removeItem(at: folder.deletingLastPathComponent()) }
        first.art.stop()
        for round in 1...2 {
            try Data("[{\(round)".utf8).write(to: record)
            let next = OfflineVaults(api: api, userId: person)
            try replace(next, with: try await ArtFiles.write(Data("work".utf8), as: "Boss.psd"))
            #expect(next.art.changes.count == 1)
            next.art.tidy()
            #expect(try files(folder).count == round)
            next.art.stop()
        }
        let aside = try FileManager.default.contentsOfDirectory(atPath: folder.path).filter { $0.hasPrefix("changes-damaged") }
        #expect(aside.count == 2)
    }
}

@Suite struct SharedArtTests {
    private func taken(_ title: String, _ basis: UUID = UUID()) -> TakenArt {
        let version = DocArtVersion(id: basis, fileId: UUID(), name: "\(title).psd", size: 1, createdBy: UUID(), createdAt: .now)
        return TakenArt(projectId: UUID(), projectName: "Game", vaultId: UUID(), vaultName: "Bible",
                        art: DocArt(id: UUID(), noteId: UUID(), title: title, path: "\(title).art", current: version, conflicts: [], version: 1,
                                    fileName: "\(title).psd"), basis: basis)
    }

    @Test func whatComesBackIsTheArtOfItsNameOrElseTheLastTaken() {
        let boss = taken("Boss"), tree = taken("Tree")
        #expect(TakenArts.likely([tree, boss], for: "boss.procreate") == boss)
        #expect(TakenArts.likely([tree, boss], for: "Untitled Artwork.psd") == tree)
        #expect(TakenArts.likely([], for: "boss.psd") == nil)
    }

    @Test func takenArtIsKnownByTheVersionItWasMadeFrom() {
        let scope = "test-\(UUID().uuidString)", boss = taken("Boss"), tree = taken("Tree"), here = UUID(), there = UUID()
        defer { UserDefaults.standard.removeObject(forKey: "solo.art.taken.\(scope)") }
        TakenArts.took(boss, scope)
        TakenArts.took(tree, scope)
        TakenArts.wentOn(boss.art.id, to: here, scope)
        #expect(TakenArts.all(scope).map(\.basis) == [tree.basis, here])
        TakenArts.settled(here, as: there, scope)
        #expect(TakenArts.all(scope).map(\.basis) == [tree.basis, there])
        TakenArts.took(boss, scope)
        #expect(TakenArts.all(scope) == [boss, tree], "Taken again, it is last, once, and from what it is now")
        TakenArts.wentOn(UUID(), to: here, scope)
        #expect(TakenArts.all(scope) == [boss, tree], "Art that was never taken isn't noted for being replaced")
        for number in 0..<60 { TakenArts.took(taken("\(number)"), scope) }
        #expect(TakenArts.all(scope).count == 50)
    }

    @Test func whatIsMadeFromAReplacedVersionGoesOnFromTheLatestOfOnesOwn() {
        let first = UUID(), second = UUID(), third = UUID(), other = UUID()
        #expect(ArtChanges.latest(from: first, [first: second, second: third]) == third)
        #expect(ArtChanges.latest(from: other, [first: second]) == other)
        #expect(ArtChanges.latest(from: first, [first: second, second: first]) == first, "Put back, it is the current one again")
    }

    @Test func anUploadGoesOnForNobodyTheInstanceHasNotNamed() async {
        let owner = OfflineErrands.Owner(instance: URL(string: "https://nobody.invalid/")!, userId: UUID())
        #expect(await !owner.isSignedIn(with: APIClient(baseURL: owner.instance, token: "someone's")))
    }

    @Test func onlyOldLeftoversAreSweptAway() async throws {
        let old = try ArtFiles.folder(), new = try ArtFiles.folder()
        try FileManager.default.setAttributes([.creationDate: Date.now - 90_000], ofItemAtPath: old.path)
        await ArtFiles.sweep()
        #expect(!FileManager.default.fileExists(atPath: old.path))
        #expect(FileManager.default.fileExists(atPath: new.path))
        try FileManager.default.removeItem(at: new)
    }

    /// iOS starts the app for an upload before anyone is signed in, and it has to find the token for itself.
    @Test(arguments: ["https://solo.example.com/", "http://10.0.0.4:5000", "https://example.com/solo/"])
    func anUploadsOwnerIsKnownByTheAddressTheTokenIsKeptUnder(_ typed: String) throws {
        let address = try #require(AppModel.normalize(typed))
        let owner = OfflineErrands.Owner(instance: APIClient(baseURL: address).baseURL, userId: UUID())
        #expect(owner.account == address.absoluteString)
    }

    /// Solo is offered for a file only where the type its name gives is one it declares.
    @Test(arguments: ["psd", "psb", "tif", "png", "jpg", "webp", "procreate", "kra", "ora", "clip", "af", "afphoto", "afdesign"])
    func theSystemOffersSoloForArt(_ type: String) throws {
        let documents = try #require(Bundle.main.object(forInfoDictionaryKey: "CFBundleDocumentTypes") as? [[String: Any]])
        #expect(documents.allSatisfy { $0["LSHandlerRank"] as? String == "Alternate" }, "Never in the place of the app that made it")
        let declared = documents.flatMap { $0["LSItemContentTypes"] as? [String] ?? [] }
        let found = UTType.types(tag: type, tagClass: .filenameExtension, conformingTo: nil).map(\.identifier)
        #expect(!Set(found).isDisjoint(with: declared), "\(type) is \(found)")
    }
}

#if os(macOS)
@Suite struct ArtEditTests {
    private func edit() -> ArtEdit {
        ArtEdit(projectId: UUID(), vaultId: UUID(), artId: UUID(), noteId: UUID(), title: "Boss", basis: UUID(), folder: "Boss", name: "Boss.psd", sent: "a")
    }

    @Test func savesInOneSittingGoOnAsOneVersion() {
        var edit = edit()
        let start = Date(timeIntervalSince1970: 1_000_000)
        #expect(!edit.goesOn(start), "The version it was opened from is never written over")
        edit.saved("b", as: UUID(), beside: false, now: start)
        #expect(edit.goesOn(start + 9 * 60))
        edit.saved("c", as: UUID(), beside: false, now: start + 9 * 60)
        #expect(!edit.goesOn(start + 11 * 60), "The sitting is counted from its first save, not its last")
        edit.saved("d", as: UUID(), beside: false, now: start + 11 * 60)
        #expect(edit.goesOn(start + 20 * 60))
    }

    /// The answer to one save is lost, and somebody goes back to the version it was made from
    /// before the next: asked about once more, the instance shows neither as this person's.
    @Test func anUnheardUploadIsSettledBeforeTheNextSave() async throws {
        func version(_ id: UUID = UUID(), _ file: UUID = UUID()) -> DocArtVersion {
            DocArtVersion(id: id, fileId: file, previewFileId: nil, name: "Boss.psd", size: 1, createdBy: UUID(), createdAt: .now)
        }
        func art(_ current: DocArtVersion, _ conflicts: [DocArtVersion] = []) -> DocArt {
            DocArt(id: UUID(), noteId: UUID(), title: "Boss", path: "Boss.art", current: current, conflicts: conflicts, version: 1, fileName: "Boss.psd")
        }
        var start = edit()
        let trying = ArtAttempt(file: UUID(), preview: nil, basis: start.basis, again: false), mine = version(UUID(), trying.file)
        start.trying = trying
        start = try JSONDecoder().decode(ArtEdit.self, from: JSONEncoder().encode(start))
        #expect(start.trying == trying, "It outlives the app")
        for (answer, basis, beside) in [(art(version(start.basis)), DocArt.elsewhere, false), (art(mine), mine.id, false), (art(version(), [mine]), mine.id, true)] {
            var edit = start
            edit.heard(try await ArtEdit.ask(trying) { #expect($0 == trying); return answer })
            #expect(edit.basis == basis && edit.beside == beside && edit.trying == nil && edit.sent == "a" && edit.goesOn())
        }
        var edit = start
        edit.heard(nil)
        #expect(edit.basis == DocArt.elsewhere && edit.trying == nil)
    }

    @Test func onlyTheInstancesOwnNoSettlesAnUpload() {
        for status in [400, 403, 404, 409, 413] { #expect(ArtAttempt.isRejected(APIError(status: status))) }
        for status in [408, 429, 500, 502, 504] { #expect(!ArtAttempt.isRejected(APIError(status: status))) }
        // It took the file, and what it said of that couldn't be read.
        #expect(!ArtAttempt.isRejected(DecodingError.dataCorrupted(.init(codingPath: [], debugDescription: "cut short"))))
        #expect(!ArtAttempt.isRejected(CancellationError()))
    }

    @Test func besideSomeoneElsesItGoesOnForAsLongAsThatIsOpen() {
        var edit = edit()
        let start = Date(timeIntervalSince1970: 1_000_000)
        edit.saved("b", as: UUID(), beside: true, now: start)
        #expect(edit.goesOn(start + 86_400))
        edit.saved("c", as: UUID(), beside: false, now: start + 86_400)
        #expect(edit.goesOn(start + 86_400 + 60) && !edit.goesOn(start + 86_400 + 11 * 60))
    }

    @Test(arguments: [("Boss/sketch: 2", "Boss-sketch- 2"), ("..hidden", "hidden"), ("  ", "Concept art"), ("a\u{0}b", "a-b"), ("Bösse „1“", "Bösse „1“")])
    func aTitleMakesANameTheSystemTakes(_ title: String, _ name: String) {
        #expect(ArtApps.safe(title) == name)
    }

    @Test func artAppsComeBeforeTheSystemsOwn() {
        let apps = [("Preview", "com.apple.Preview"), ("Affinity", "com.canva.affinity"), ("Solo", "solo"), ("Krita", "org.krita"), ("Affinity 2", "com.canva.affinity")]
        #expect(ArtApps.offered(apps.map { (URL(filePath: $0.0), $0.1) }, besides: "solo").map(\.lastPathComponent) == ["Affinity", "Krita", "Preview"])
    }

    @Test func onlyArtIsEverHandedToAnotherApp() {
        #expect(ArtApps.types.isDisjoint(with: ["app", "command", "sh", "pkg", "html", "svg", "pdf", "zip", "scpt", "terminal", ""]))
        #expect(NoteFileUses.layered.isSubset(of: ArtApps.types))
    }
}
#endif
