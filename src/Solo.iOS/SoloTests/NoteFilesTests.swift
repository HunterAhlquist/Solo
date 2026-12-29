import Foundation
import Testing
@testable import Solo
#if os(macOS)
import AppKit
#endif

// Files dropped on a note, pasted into it or picked for it: what each can become, and where it goes.
@Suite struct NoteFilesTests {
    private let here = UUID()

    private func art(_ title: String, _ type: String, in note: UUID? = nil) -> DocArt {
        let current = DocArtVersion(id: UUID(), fileId: UUID(), previewFileId: nil, name: "\(title).\(type)", size: 5, createdBy: UUID(), createdAt: .now)
        return DocArt(id: UUID(), noteId: note ?? here, title: title, path: "attachments/x/\(title).art", current: current, conflicts: [], version: 1,
                      fileName: "\(title).\(type)")
    }

    private func offered(_ name: String, size: Int64 = 10, pictured: Bool = true, _ readiness: ArtReadiness = .ready, limit: Int64 = 100,
                         art: [DocArt] = []) -> [NoteFileUse] {
        NoteFileUses.offered(name: name, size: size, pictured: pictured, readiness: readiness, limit: limit, art: art, in: here)
    }

    @Test func aFileIsOfferedAsWhatItMostLikelyIs() {
        #expect(offered("Boss.png") == [.image, .art])
        #expect(offered("Boss.PSD") == [.art])
        #expect(offered("Boss.tiff") == [.art, .image], "A TIFF is art's to keep, but can be a plain picture")
        #expect(offered("Boss.procreate", pictured: false) == [.art])
        #expect(offered("Boss.svg", pictured: false) == [.art], "A picture nothing here can read is only a file")
        #expect(offered("Notes.pdf") == [.art])
    }

    @Test func artOfTheSameNameIsReplacedByWhatItIsKeptAs() {
        let drawn = art("Boss", "psd"), painted = art("Boss", "png"), other = art("Ogre", "psd")
        #expect(offered("boss.psd", art: [drawn, other]) == [.replace(drawn.id), .art])
        #expect(offered("Boss.kra", art: [drawn]) == [.replace(drawn.id), .art])
        // An export of the art, more likely than the art itself.
        #expect(offered("Boss.png", art: [drawn]) == [.image, .art, .replace(drawn.id)])
        #expect(offered("Boss.png", art: [painted]) == [.replace(painted.id), .image, .art])
    }

    @Test func twoFilesAreNotBothTheNextVersionOfOneArtwork() {
        let drawn = art("Boss", "psd"), clip = art("Boss", "clip")
        #expect(offered("Boss.clip", art: [drawn, clip]).first == .replace(clip.id), "The one that is kept as the same type")
        let offers: [NoteFileUse] = [.replace(drawn.id), .art]
        #expect(NoteFileUses.settled([(offers, nil), (offers, nil)]) == [.art, .art], "Which of them is for the person to say")
        #expect(NoteFileUses.settled([(offers, nil), (offers, .replace(drawn.id))]) == [.art, .replace(drawn.id)])
        #expect(NoteFileUses.settled([([], nil)]) == [nil])
    }

    @Test func artThatSharesATitleIsNeverReplacedByGuess() {
        let one = art("Boss", "psd"), two = art("Boss", "psd"), clip = art("Boss", "clip", in: UUID())
        #expect(offered("Boss.psd", art: [one, two]) == [.art, .replace(one.id), .replace(two.id)])
        #expect(offered("Boss.kra", art: [one, art("Boss", "clip")]).first == .art)
        // And it can be told which is which.
        let far = art("Boss", "psd", in: UUID()), all = [one, far, clip]
        let labels = all.map { NoteFileUses.label($0, among: all, in: here) { $0 == here ? "Ogres" : "Trolls" } }
        #expect(Set(labels).count == 3 && labels[0].contains("Ogres") && labels[1].contains("Trolls") && labels[2].contains("clip"))
        #expect(NoteFileUses.label(one, among: [one], in: here) { _ in "Ogres" } == "\u{201C}Boss\u{201D}")
    }

    /// The whole design doc's art can be replaced from any note, but not without being asked for.
    @Test func artOfAnotherNoteIsOnlyReplacedWhenThatIsChosen() {
        let own = art("Boss", "kra"), far = art("Boss", "psd", in: UUID()), painted = art("Boss", "png", in: UUID())
        #expect(offered("Boss.psd", art: [far]) == [.art, .replace(far.id)])
        #expect(offered("Boss.png", art: [painted]) == [.image, .art, .replace(painted.id)])
        #expect(offered("Boss.psd", art: [far, own]) == [.replace(own.id), .art, .replace(far.id)], "The note's own comes first")
        #expect(NoteFileUses.label(far, among: [far], in: here) { _ in "Trolls" } == "\u{201C}Boss\u{201D} in Trolls")
    }

    /// Somebody else deletes the chosen one while the sheet is up, which leaves the other as the only match.
    @Test func aChoiceThatIsGoneIsNotExchangedForAnother() {
        let one = art("Boss", "psd"), two = art("Boss", "psd")
        #expect(offered("Boss.psd", art: [two]).first == .replace(two.id))
        #expect(NoteFileUses.settled([(offered("Boss.psd", art: [two]), .replace(one.id))]) == [nil])
        #expect(NoteFileUses.settled([(offered("Boss.psd", art: [two]), .art)]) == [.art], "Nor is one that still stands")
    }

    /// Somebody else replaces the chosen one, or goes back to an older one, while the sheet is up:
    /// that is not what was agreed to replace, whoever made it.
    @Test func whatIsReplacedIsTheVersionThatWasShown() {
        func version() -> DocArtVersion { art("Boss", "psd").current }
        func now(_ version: DocArtVersion) -> DocArt {
            var now = shown
            now.current = version
            return now
        }
        let shown = art("Boss", "psd"), other = version(), mine = version(), next = version()
        let files = NoteFiles([], at: nil), before = [ArtStep(from: shown.current.id, to: other)]
        files.see([shown], after: before)
        files.see([now(other)], after: before)
        #expect(files.asSeen(now(other), after: before).current == shown.current, "What was sent from here earlier says nothing of now")
        // One's own uploads that end meanwhile are gone on from, but not past what someone does then.
        let steps = before + [ArtStep(from: shown.current.id, to: mine), ArtStep(from: mine.id, to: next)]
        #expect(files.asSeen(now(next), after: steps).current == next)
        #expect(files.asSeen(now(mine), after: steps).current == next, "Somebody went back to the one before")
        #expect(files.asSeen(now(next), after: before + [ArtStep(from: other.id, to: next)]).current == shown.current)
        let late = art("Ogre", "psd")
        files.see([late], after: steps)
        #expect(files.asSeen(late, after: steps).current == late.current)
    }

    @Test func onlyTheAppsOwnInboxIsCleared() async throws {
        let root = try ArtFiles.folder(), files = FileManager.default
        defer { try? files.removeItem(at: root) }
        func inbox(_ parent: String) throws -> URL {
            let folder = root.appending(path: "\(parent)/Inbox")
            try files.createDirectory(at: folder, withIntermediateDirectories: true)
            let file = folder.appending(path: "Boss.psd")
            try Data("ink".utf8).write(to: file)
            return file
        }
        let own = try inbox("Documents"), theirs = try inbox("Theirs"), documents = root.appending(path: "Documents")
        let picked = NoteFile(own)
        while !picked.ready { try await Task.sleep(for: .milliseconds(5)) }
        #expect(picked.received != nil && files.fileExists(atPath: own.path), "Picking or dropping a file never takes it away")
        for url in [own, theirs] { #expect(try await ReceivedArt.receive(url, documents: documents).size == 3) }
        #expect(!files.fileExists(atPath: own.path) && files.fileExists(atPath: theirs.path))
    }

    @Test(arguments: [ArtReadiness.unknown, .outdated, .noStorage])
    func withoutConceptArtThereAreStillPictures(_ readiness: ArtReadiness) {
        #expect(offered("Boss.png", readiness) == [.image])
        #expect(offered("Boss.psd", readiness).isEmpty)
        #expect(!NoteFileUses.refusal(size: 10, readiness: readiness, limit: 0, site: "Solo").isEmpty)
    }

    @Test func whatIsTooLargeOrEmptyIsNotOffered() {
        #expect(offered("Boss.psd", size: 101).isEmpty)
        #expect(offered("Boss.png", size: 101) == [.image], "A picture is made smaller before it goes")
        #expect(offered("Boss.psd", size: 101, limit: 0) == [.art], "No limit was given")
        #expect(offered("Boss.png", size: 0).isEmpty)
    }

    @Test(arguments: [("My photo (2).heic", false, "My-photo-2-.jpg"), ("Bösse_1.png", true, "Bösse_1.png"), ("[[x]]|#.jpg", false, "-x-.jpg"), (".png", true, "-png.png")])
    func aPictureKeepsItsFilesName(_ file: String, _ png: Bool, _ name: String) {
        #expect(NoteFileUses.imageName(file, png: png) == name)
    }

    @Test func anEmbedGetsALineToItself() {
        func put(_ text: String, _ at: Int) -> String {
            let whole = text as NSString, range = NSRange(location: at, length: 0)
            return whole.replacingCharacters(in: range, with: NotePlace.snippet("![[x]]", on: range, in: whole))
        }
        #expect(put("", 0) == "![[x]]\n")
        #expect(put("one\ntwo", 3) == "one\n![[x]]\ntwo")
        #expect(put("one\n\ntwo", 4) == "one\n![[x]]\ntwo")
        #expect(put("one", 3) == "one\n![[x]]\n")
    }

    @Test func aDropGoesUnderTheLineItIsOn() {
        let text = "one\ntwo words\n" as NSString
        #expect(NotePlace.lineEnd(6, in: text) == 13)
        #expect(NotePlace.lineEnd(0, in: text) == 3)
        #expect(NotePlace.lineEnd(99, in: text) == text.length)
        #expect(NotePlace.lineEnd(0, in: "") == 0)
    }

    @Test func aFileIsCopiedAtOnceAndAFolderIsNot() async throws {
        let source = try await ArtFiles.write(Data("ink".utf8), as: "Boss.psd")
        let file = NoteFile(source), folder = NoteFile(source.deletingLastPathComponent())
        while !file.ready || !folder.ready { try await Task.sleep(for: .milliseconds(5)) }
        try FileManager.default.removeItem(at: source.deletingLastPathComponent())
        let received = try #require(file.received)
        let kept = try Data(contentsOf: received.file)
        #expect(received.name == "Boss.psd" && received.size == 3 && kept == Data("ink".utf8))
        #expect(folder.received == nil && folder.problem != nil)
        file.discard()
        #expect(!FileManager.default.fileExists(atPath: received.file.path))
    }

    #if os(macOS)
    /// A drag as AppKit describes one, of what is on its pasteboard.
    private final class Drag: NSObject, NSDraggingInfo {
        let draggingPasteboard: NSPasteboard
        var draggingLocation: NSPoint
        init(_ board: NSPasteboard, at point: NSPoint) {
            draggingPasteboard = board
            draggingLocation = point
        }
        var draggingDestinationWindow: NSWindow? { nil }
        var draggingSourceOperationMask: NSDragOperation { [.copy, .generic, .link] }
        var draggedImageLocation: NSPoint { draggingLocation }
        var draggedImage: NSImage? { nil }
        var draggingSource: Any? { nil }
        var draggingSequenceNumber: Int { 1 }
        var draggingFormation = NSDraggingFormation.default
        var animatesToDestination = false
        var numberOfValidItemsForDrop = 1
        var springLoadingHighlight: NSSpringLoadingHighlight { .none }
        func slideDraggedImage(to screenPoint: NSPoint) {}
        func resetSpringLoading() {}
        func enumerateDraggingItems(options: NSDraggingItemEnumerationOptions, for view: NSView?, classes: [AnyClass],
                                    searchOptions: [NSPasteboard.ReadingOptionKey: Any], using block: (NSDraggingItem, Int, UnsafeMutablePointer<ObjCBool>) -> Void) {}
    }

    private func dropped(_ writing: [any NSPasteboardWriting], editable: Bool = true) -> (text: String, files: [URL], at: Int?) {
        let view = NoteTextView(frame: NSRect(x: 0, y: 0, width: 400, height: 300))
        view.isRichText = false
        view.string = "one\ntwo"
        view.isEditable = editable
        var got: (files: [URL], at: Int?) = ([], nil)
        view.onFiles = { got = ($0, $1) }
        let board = NSPasteboard(name: .init("solo.test.\(UUID())"))
        defer { board.releaseGlobally() }
        board.writeObjects(writing)
        let drag = Drag(board, at: NSPoint(x: 390, y: 25))
        if editable, view.draggingEntered(drag) != [], view.draggingUpdated(drag) != [], view.prepareForDragOperation(drag) {
            _ = view.performDragOperation(drag)
            view.concludeDragOperation(drag)
        }
        return (view.string, got.files, got.at)
    }

    @Test func filesDroppedOnANoteAreAskedAboutAndNotWrittenIntoIt() {
        let files = [URL(filePath: "/tmp/Boss.psd"), URL(filePath: "/tmp/Ogre.png")]
        let drop = dropped(files.map { $0 as NSURL })
        #expect(drop.text == "one\ntwo" && drop.files.map(\.lastPathComponent) == ["Boss.psd", "Ogre.png"] && drop.at != nil)
    }

    @Test func wordsAndLinksDroppedAreStillText() {
        let words = dropped(["three" as NSString])
        #expect(words.files.isEmpty && words.text.contains("three"))
        #expect(dropped([URL(string: "https://example.com/a.png")! as NSURL]).files.isEmpty)
    }
    #endif
}
