import SwiftUI
#if canImport(UIKit)
import UIKit
#else
import AppKit
#endif

/// The smallest edit that turns one text into another, in UTF-16 units — the
/// units both Yjs and a text view count in.
nonisolated struct TextChange: Equatable, Sendable {
    var start: Int
    var removed: Int
    var inserted: [UInt16]

    /// Nil when the texts are the same. The edit never splits a surrogate
    /// pair, which would put half a character into the shared document.
    static func between(_ old: [UInt16], _ new: [UInt16]) -> TextChange? {
        let shortest = min(old.count, new.count)
        var prefix = 0
        while prefix < shortest, old[prefix] == new[prefix] { prefix += 1 }
        if prefix > 0, UTF16.isLeadSurrogate(old[prefix - 1]) { prefix -= 1 }
        var suffix = 0
        while suffix < shortest - prefix, old[old.count - 1 - suffix] == new[new.count - 1 - suffix] { suffix += 1 }
        if suffix > 0, UTF16.isTrailSurrogate(old[old.count - suffix]) { suffix -= 1 }
        let removed = old.count - prefix - suffix
        let inserted = Array(new[prefix..<(new.count - suffix)])
        return removed == 0 && inserted.isEmpty ? nil : TextChange(start: prefix, removed: removed, inserted: inserted)
    }

    /// Where a position in the old text ends up in the new one.
    func shift(_ position: Int) -> Int {
        if position <= start { return position }
        if position >= start + removed { return position + inserted.count - removed }
        return start + inserted.count
    }
}

#if os(iOS)
/// What the buttons around the editor ask of it. The text view is UIKit's, so
/// the formatting commands reach it through this rather than through state.
final class NoteEditorProxy {
    fileprivate weak var coordinator: SyncedTextEditor.Coordinator?

    var hasSelection: Bool { (coordinator?.textView?.selectedRange.length ?? 0) > 0 }

    func focus() { coordinator?.textView?.becomeFirstResponder() }
    func dismissKeyboard() { coordinator?.textView?.resignFirstResponder() }

    /// Puts markers around the selection, leaving it selected between them.
    func wrap(_ prefix: String, _ suffix: String) {
        guard let view = coordinator?.textView else { return }
        let range = view.selectedRange
        let selected = (view.text as NSString).substring(with: range)
        replace(range, with: prefix + selected + suffix)
        view.selectedRange = NSRange(location: range.location + prefix.utf16.count, length: range.length)
    }

    /// Starts the caret's line with a marker.
    func prefixLine(_ prefix: String) {
        guard let view = coordinator?.textView else { return }
        let range = view.selectedRange
        let line = (view.text as NSString).lineRange(for: NSRange(location: range.location, length: 0))
        replace(NSRange(location: line.location, length: 0), with: prefix)
        view.selectedRange = NSRange(location: range.location + prefix.utf16.count, length: range.length)
    }

    /// Replaces the selection. `ownLine` gives an embed a line to itself. False when the note
    /// is no longer on the screen, and nothing was inserted.
    @discardableResult
    func insert(_ text: String, ownLine: Bool = false, atEnd: Bool = false) -> Bool {
        guard let view = coordinator?.textView, view.isEditable else { return false }
        let range = atEnd ? NSRange(location: view.text.utf16.count, length: 0) : view.selectedRange
        let snippet = ownLine ? NotePlace.snippet(text, on: range, in: view.text as NSString) : text
        replace(range, with: snippet)
        view.selectedRange = NSRange(location: range.location + snippet.utf16.count, length: 0)
        return true
    }

    /// Where the caret is, or the end of the line at `position`, to insert at later. Nil when
    /// the note isn't on the screen.
    func place(at position: Int? = nil) -> NotePlace? {
        guard let coordinator, let view = coordinator.textView else { return nil }
        let place = NotePlace(position.map { NotePlace.lineEnd($0, in: view.text as NSString) } ?? NSMaxRange(view.selectedRange))
        coordinator.places.add(place)
        return place
    }

    /// Puts an embed on a line of its own at a place kept from before, and the place after it.
    /// Whatever is being written elsewhere in the note goes on undisturbed; a caret that was at
    /// the place goes on after the embed.
    @discardableResult
    func insert(_ text: String, at place: NotePlace) -> Bool {
        guard let coordinator, let view = coordinator.textView, view.isEditable else { return false }
        let whole = view.text as NSString, selection = view.selectedRange
        // A place in an editor that has been made again since is no longer known: the end is never the middle of something.
        let at = coordinator.places.contains(place) ? min(place.location, whole.length) : whole.length
        let snippet = NotePlace.snippet(text, on: NSRange(location: at, length: 0), in: whole)
        replace(NSRange(location: at, length: 0), with: snippet)
        let after = at + snippet.utf16.count
        place.location = after
        let moved = TextChange(start: at, removed: 0, inserted: Array(snippet.utf16))
        view.selectedRange = selection.length == 0 && selection.location == at ? NSRange(location: after, length: 0)
            : NSRange(location: moved.shift(selection.location), length: moved.shift(NSMaxRange(selection)) - moved.shift(selection.location))
        return true
    }

    /// Brings a line of the note — counted from zero — to the top of the view.
    func scroll(toLine line: Int) {
        guard let view = coordinator?.textView else { return }
        let text = view.textStorage.string as NSString
        var offset = 0, remaining = line
        while remaining > 0, offset < text.length {
            offset = NSMaxRange(text.lineRange(for: NSRange(location: offset, length: 0)))
            remaining -= 1
        }
        guard offset < text.length else { return }
        view.layoutManager.ensureLayout(forCharacterRange: NSRange(location: 0, length: offset + 1))
        let row = view.layoutManager.lineFragmentRect(forGlyphAt: view.layoutManager.glyphIndexForCharacter(at: offset), effectiveRange: nil)
        // Offsets count from the view's own top edge, which is under the bar: the bar's height is the inset.
        let lowest = -view.adjustedContentInset.top
        let highest = max(lowest, view.contentSize.height + view.adjustedContentInset.bottom - view.bounds.height)
        let top = min(max(row.minY + view.textContainerInset.top - 12 + lowest, lowest), highest)
        view.setContentOffset(CGPoint(x: 0, y: top), animated: true)
    }

    private func replace(_ range: NSRange, with text: String) {
        guard let view = coordinator?.textView, view.isEditable,
              let start = view.position(from: view.beginningOfDocument, offset: range.location),
              let end = view.position(from: start, offset: range.length),
              let target = view.textRange(from: start, to: end) else { return }
        // Through the input system rather than the storage, so Undo takes it back.
        view.replace(target, withText: text)
        coordinator?.changedLocally()
    }
}

/// A Markdown editor whose text is a shared document. What is typed here is
/// written into the document as it is typed; what others type is patched into
/// the view around the caret, so two people in one paragraph don't fight.
///
/// It formats as it goes: the text is always the note's exact Markdown, drawn
/// as what it means, with each piece of syntax folding away until the caret
/// comes back to it.
struct SyncedTextEditor: UIViewRepresentable {
    var sync: DocSync
    var proxy: NoteEditorProxy
    /// Read so the view updates when either changes.
    var revision: Int
    var editable: Bool
    /// What to show until the shared document arrives: the note's last saved copy.
    var fallback: String
    var accent: PlatformColor
    var media: NoteEditorMedia
    /// Changes when what the rows of pictures show may have: an upload, a deletion, who may write.
    var mediaRevision: Int
    /// Read so the view updates when anyone else's caret moves.
    var presence: Int = 0
    /// What stands above the text and scrolls away with it: the note's name and state.
    var header: AnyView
    /// What the bars, the format strip and the keyboard cover. The view runs under all of them,
    /// so the text passes behind their glass rather than stopping at their edges, and is inset
    /// by this much so that it can still be scrolled clear of them.
    var insets: EdgeInsets
    /// How big the text is set and how much is left empty beside it.
    var layout = NoteLayout()
    /// A link tapped while the note wasn't being typed in.
    var onLink: (String) -> Void = { _ in }
    /// Files dropped on the note, and where in it.
    var onFiles: ([NoteFile], NotePlace?) -> Void = { _, _ in }
    var onFocus: (Bool) -> Void = { _ in }

    func makeCoordinator() -> Coordinator { Coordinator(sync: sync, media: media) }

    func makeUIView(context: Context) -> NoteTextView {
        // TextKit 1, for a layout manager that can draw behind lines.
        let storage = NSTextStorage()
        let manager = NoteLayoutManager()
        let container = NSTextContainer(size: CGSize(width: 0, height: CGFloat.greatestFiniteMagnitude))
        container.widthTracksTextView = true
        manager.addTextContainer(container)
        storage.addLayoutManager(manager)

        let view = NoteTextView(frame: .zero, textContainer: container)
        // Every line's place is worked out from the top, never guessed. A scrolling text view is
        // otherwise allowed to lay out only what is showing and estimate the rest — and a row of
        // pictures is a view placed over its line, which an estimate puts in the wrong place.
        manager.allowsNonContiguousLayout = false
        manager.delegate = context.coordinator
        view.delegate = context.coordinator
        view.backgroundColor = .clear
        view.textContainerInset = UIEdgeInsets(top: 16, left: 14, bottom: 96, right: 14)
        // The insets are handed in; left to itself the view would add its own on top.
        view.contentInsetAdjustmentBehavior = .never
        view.alwaysBounceVertical = true
        view.keyboardDismissMode = .interactive
        // Markdown is punctuation: `--` and straight quotes have to stay what was typed.
        view.smartDashesType = .no
        view.smartQuotesType = .no
        view.accessibilityLabel = "Note text"
        view.isEditable = editable

        view.placeholder.font = .preferredFont(forTextStyle: .body)
        view.placeholder.textColor = .tertiaryLabel
        view.placeholder.isHidden = true
        view.addSubview(view.placeholder)

        let coordinator = context.coordinator
        coordinator.textView = view
        coordinator.onFocus = onFocus
        coordinator.onLink = onLink
        coordinator.onFiles = onFiles
        coordinator.fallback = fallback
        // A note that can't be edited never begins editing, so its links need a tap of their own.
        let tap = UITapGestureRecognizer(target: coordinator, action: #selector(Coordinator.tapped(_:)))
        tap.cancelsTouchesInView = false
        tap.delegate = coordinator
        view.addGestureRecognizer(tap)
        view.ownTap = tap
        view.boxAt = { [weak coordinator] in coordinator?.checkbox(at: $0) }
        coordinator.placeAt = { [proxy] in proxy.place(at: $0) }
        view.textDropDelegate = coordinator
        view.addInteraction(UIDropInteraction(delegate: coordinator))
        coordinator.setAccent(accent)
        coordinator.mediaRevision = mediaRevision
        view.typingAttributes = coordinator.styler.base
        view.onWidthChange = { [weak coordinator] in
            coordinator?.layoutChrome()
            coordinator?.restyle()
        }
        proxy.coordinator = coordinator
        coordinator.setLayout(layout)
        coordinator.setInsets(insets)
        coordinator.setHeader(header)
        coordinator.applyRemote()
        return view
    }

    func updateUIView(_ view: NoteTextView, context: Context) {
        let coordinator = context.coordinator
        coordinator.onFocus = onFocus
        coordinator.onLink = onLink
        coordinator.onFiles = onFiles
        coordinator.fallback = fallback
        coordinator.media = media
        proxy.coordinator = coordinator
        coordinator.setInsets(insets)
        var stale = coordinator.setAccent(accent)
        if coordinator.setLayout(layout) { stale = true }
        if coordinator.setHeader(header) { stale = true }
        if coordinator.mediaRevision != mediaRevision {
            coordinator.mediaRevision = mediaRevision
            coordinator.refreshMedia()
            stale = true
        }
        // The text first, then whether it can be typed in: it only becomes
        // editable once it is the shared document's own text.
        let changed = coordinator.applyRemote()
        if view.isEditable != editable {
            view.isEditable = editable
            stale = true
        }
        if !changed, stale {
            coordinator.restyle()
        } else if !changed {
            // Nothing of the note's own changed: this pass is for somebody's caret.
            coordinator.placeCarets()
        }
    }

    final class Coordinator: NSObject, UITextViewDelegate, UITextDropDelegate, UIDropInteractionDelegate, UIGestureRecognizerDelegate, NSLayoutManagerDelegate {
        let sync: DocSync
        let styler = NoteStyler()
        var media: NoteEditorMedia
        var mediaRevision = 0
        var fallback = ""
        weak var textView: NoteTextView?
        var onFocus: (Bool) -> Void = { _ in }
        var onLink: (String) -> Void = { _ in }
        var onFiles: ([NoteFile], NotePlace?) -> Void = { _, _ in }
        var placeAt: (Int) -> NotePlace? = { _ in nil }
        /// The text as the shared document and the view last agreed on it.
        private var known: [UInt16] = []
        /// Places somebody means to insert at, moved along with the text they are in.
        let places = NSHashTable<NotePlace>.weakObjects()
        /// The last text parsed, so moving the caret doesn't parse it again.
        private var parsed: (text: String, markdown: LiveMarkdown)?
        private var mediaHosts: [String: UIHostingController<AnyView>] = [:]
        private var headerHost: UIHostingController<AnyView>?
        private var caretViews: [UInt64: PeerCaretView] = [:]
        private var selectionViews: [UIView] = []
        private var caretTask: Task<Void, Never>?
        private var restyling = false
        private var restylePending = false
        /// Return's own edit is being made, which is not itself a Return to be answered.
        private var carrying = false
        /// The edit Return is to make once the keyboard's new line is in: the edit, what was
        /// selected when the key was pressed, and how long the text was then.
        private var afterReturn: (edit: NoteReturn.Edit, selection: NSRange, length: Int)?
        private var placing = false
        private var placementPending = false
        private var layout = NoteLayout()
        /// How much of the view's leading and trailing sides something stands over.
        private var sides: (leading: CGFloat, trailing: CGFloat) = (0, 0)

        init(sync: DocSync, media: NoteEditorMedia) {
            self.sync = sync
            self.media = media
            super.init()
            NotificationCenter.default.addObserver(self, selector: #selector(textSizeChanged),
                                                   name: UIContentSizeCategory.didChangeNotification, object: nil)
            NotificationCenter.default.addObserver(self, selector: #selector(cameBack),
                                                   name: UIApplication.didBecomeActiveNotification, object: nil)
        }

        /// Back from the Home Screen: whatever the system did to the view while the app was away,
        /// everything laid over the text is put where the text now is.
        @objc private func cameBack() {
            restyle()
        }

        /// The text has been laid out again — after an edit, a change of width, or because the
        /// system threw the old layout away. Lines may be somewhere else now, so what sits on
        /// them is moved: once, after the pass, however many times it reports in.
        nonisolated func layoutManager(_ layoutManager: NSLayoutManager, didCompleteLayoutFor textContainer: NSTextContainer?,
                                       atEnd layoutFinishedFlag: Bool) {
            MainActor.assumeIsolated {
                guard !placing, !placementPending else { return }
                placementPending = true
                DispatchQueue.main.async { [weak self] in
                    guard let self else { return }
                    self.placementPending = false
                    self.placeMedia()
                    self.placeCarets()
                }
            }
        }

        /// The glyph swap that draws a list's marker as a bullet is the layout manager's own; the
        /// text view makes its coordinator the delegate, so it is passed on. Not passed on, every
        /// bullet was the dash it is written with.
        nonisolated func layoutManager(_ layoutManager: NSLayoutManager, shouldGenerateGlyphs glyphs: UnsafePointer<CGGlyph>,
                                       properties: UnsafePointer<NSLayoutManager.GlyphProperty>,
                                       characterIndexes: UnsafePointer<Int>, font: UIFont, forGlyphRange glyphRange: NSRange) -> Int {
            (layoutManager as? NoteLayoutManager)?.layoutManager(layoutManager, shouldGenerateGlyphs: glyphs, properties: properties,
                                                                 characterIndexes: characterIndexes, font: font,
                                                                 forGlyphRange: glyphRange) ?? 0
        }

        @objc private func textSizeChanged() {
            styler.refreshFonts()
            textView?.placeholder.font = styler.body
            restyle()
        }

        /// True when the colour changed and the text needs styling again.
        @discardableResult
        func setAccent(_ accent: UIColor) -> Bool {
            guard styler.accent != accent else { return false }
            styler.accent = accent
            (textView?.layoutManager as? NoteLayoutManager)?.accent = accent
            textView?.tintColor = accent
            return true
        }

        /// True when the text's size or its margins changed and the text needs styling again.
        @discardableResult
        func setLayout(_ wanted: NoteLayout) -> Bool {
            guard layout != wanted else { return false }
            layout = wanted
            styler.scale = wanted.factor
            textView?.placeholder.font = styler.body
            textView?.typingAttributes = styler.base
            layoutChrome()
            return true
        }

        // MARK: Chrome

        /// Takes the room the bars cover out of what the text can be scrolled to rest in.
        func setInsets(_ insets: EdgeInsets) {
            // What stands over the note's sides — the app's sidebar, on an iPad — is kept for
            // the margins (`layoutChrome`), which are set just after this.
            sides = (insets.leading, insets.trailing)
            guard let view = textView else { return }
            let wanted = UIEdgeInsets(top: insets.top, left: 0, bottom: insets.bottom, right: 0)
            // The scroller stays beside what stands over the trailing side — a design doc's
            // tree — and not under it.
            let scroller = UIEdgeInsets(top: insets.top, left: 0, bottom: insets.bottom, right: insets.trailing)
            if view.verticalScrollIndicatorInsets != scroller { view.verticalScrollIndicatorInsets = scroller }
            guard view.contentInset != wanted else { return }
            // A view resting at its top stays there when the top moves — as it does when it first learns the bar's height.
            let atTop = view.contentOffset.y <= -view.contentInset.top + 1
            view.contentInset = wanted
            if atTop { view.contentOffset.y = -wanted.top }
        }

        /// Puts the header at the head of the text. True when the text moved to make room.
        @discardableResult
        func setHeader(_ header: AnyView) -> Bool {
            guard let view = textView else { return false }
            if let headerHost {
                headerHost.rootView = header
            } else {
                let host = UIHostingController(rootView: header)
                attach(host, to: view)
                headerHost = host
            }
            return layoutChrome()
        }

        /// Sizes the header and the margins for the view's width. True when the text's place changed.
        @discardableResult
        func layoutChrome() -> Bool {
            guard let view = textView, view.bounds.width > 0 else { return false }
            // The column is centred in what can be seen of the view, not in the view: the
            // note passes under the app's sidebar, and centred in the whole of it the text
            // began at the sidebar's edge, or under it.
            let room = max(view.bounds.width - sides.leading - sides.trailing, 0)
            let margin = NoteColumn.margin(room: room, layout)
            var top: CGFloat = 16
            if let headerHost {
                let width = room - margin * 2
                let height = headerHost.sizeThatFits(in: CGSize(width: width, height: .greatestFiniteMagnitude)).height
                let frame = CGRect(x: sides.leading + margin, y: 0, width: width, height: height)
                if headerHost.view.frame != frame { headerHost.view.frame = frame }
                top = height + 12
            }
            let wanted = UIEdgeInsets(top: top, left: sides.leading + margin + 14, bottom: 96, right: sides.trailing + margin + 14)
            guard view.textContainerInset != wanted else { return false }
            view.textContainerInset = wanted
            return true
        }

        /// What the view should hold: the shared document once it has arrived,
        /// and until then what the note last read as — its saved copy, or for
        /// a note nobody able to write has opened yet, the text it was imported with.
        private var shownText: String {
            if let imported = sync.unseededMarkdown { return imported }
            let live = sync.shared.string()
            return live.isEmpty && !sync.synced ? fallback : live
        }

        /// Brings the view up to the document, changing only what differs and
        /// carrying the selection across the change. True when something changed.
        @discardableResult
        func applyRemote() -> Bool {
            guard let view = textView else { return false }
            let latest = Array(shownText.utf16)
            guard let change = TextChange.between(known, latest) else { return false }
            for place in places.allObjects { place.location = change.shift(place.location) }
            let selection = view.selectedRange
            let inserted = NSAttributedString(string: String(decoding: change.inserted, as: UTF16.self), attributes: styler.base)
            view.textStorage.replaceCharacters(in: NSRange(location: change.start, length: change.removed), with: inserted)
            known = latest
            let from = change.shift(selection.location), to = change.shift(NSMaxRange(selection))
            view.selectedRange = NSRange(location: from, length: max(0, to - from))
            restyle()
            return true
        }

        /// Writes whatever the view now holds that the document doesn't.
        func changedLocally() {
            // Only text that is the document's own can be written back into it.
            guard let view = textView, sync.canWrite else { return }
            let latest = Array(view.text.utf16)
            guard let change = TextChange.between(known, latest) else { return }
            for place in places.allObjects { place.location = change.shift(place.location) }
            sync.shared.replaceText(start: change.start, length: change.removed,
                                    with: String(decoding: change.inserted, as: UTF16.self))
            known = latest
            sync.changedLocally()
            restyle()
            publishCaret()
        }

        // MARK: Files

        // Files and pictures are asked about; words and links the text takes as it always has.
        // Its own way of taking a drop turns away one with no words in it before anyone is
        // asked, so those come by an interaction beside it, and what has both by its delegate.

        private func holdsFiles(_ session: any UIDropSession) -> Bool {
            textView?.isEditable == true && session.items.contains { NoteFile.isFile($0.itemProvider) }
        }

        private func takeFiles(_ session: any UIDropSession, at position: UITextPosition?) {
            guard let view = textView, holdsFiles(session) else { return }
            let files = session.items.compactMap { NoteFile($0.itemProvider) }
            onFiles(files, placeAt(view.offset(from: view.beginningOfDocument, to: position ?? view.endOfDocument)))
        }

        func dropInteraction(_ interaction: UIDropInteraction, canHandle session: any UIDropSession) -> Bool { holdsFiles(session) }

        func dropInteraction(_ interaction: UIDropInteraction, sessionDidUpdate session: any UIDropSession) -> UIDropProposal {
            UIDropProposal(operation: holdsFiles(session) ? .copy : .cancel)
        }

        func dropInteraction(_ interaction: UIDropInteraction, performDrop session: any UIDropSession) {
            guard let view = textView else { return }
            takeFiles(session, at: view.closestPosition(to: session.location(in: view)))
        }

        func textDroppableView(_ textDroppableView: any UIView & UITextDroppable, proposalForDrop drop: any UITextDropRequest) -> UITextDropProposal {
            guard holdsFiles(drop.dropSession) else { return drop.suggestedProposal }
            let proposal = UITextDropProposal(operation: .copy)
            proposal.dropPerformer = .delegate
            return proposal
        }

        func textDroppableView(_ textDroppableView: any UIView & UITextDroppable, willPerformDrop drop: any UITextDropRequest) {
            takeFiles(drop.dropSession, at: drop.dropPosition)
        }

        // MARK: Carets

        /// Tells the others where this caret is — a moment after it stops moving, since naming a
        /// place in the text means reading the whole document's structure.
        func publishCaret() {
            caretTask?.cancel()
            caretTask = Task { [weak self] in
                try? await Task.sleep(for: .milliseconds(90))
                guard !Task.isCancelled, let self, let view = self.textView else { return }
                let typing = view.isFirstResponder && view.isEditable
                // An offset in the view names a place in the document only while the two hold the same text.
                let agreed = view.textStorage.length == self.known.count
                self.sync.publishCaret(typing && agreed ? view.selectedRange : nil)
            }
        }

        /// Draws everyone else's carets and selections over the text, in their colours.
        func placeCarets() {
            guard let view = textView else { return }
            selectionViews.forEach { $0.removeFromSuperview() }
            selectionViews = []
            let carets = sync.carets()
            let dark = view.traitCollection.userInterfaceStyle == .dark
            let manager = view.layoutManager, length = view.textStorage.length
            var shown = Set<UInt64>()

            for caret in carets where caret.head <= length && caret.anchor <= length && length > 0 {
                guard let position = view.position(from: view.beginningOfDocument, offset: caret.head) else { continue }
                let spot = view.caretRect(for: position)
                guard spot.minX.isFinite, spot.minY.isFinite else { continue }
                // The height of the line it is on, not of the character it is at: folded syntax is a sliver.
                let glyph = manager.glyphIndexForCharacter(at: min(caret.head, length - 1))
                var line = manager.lineFragmentUsedRect(forGlyphAt: glyph, effectiveRange: nil)
                line.origin.y += view.textContainerInset.top
                // A row of pictures is one tall line; a caret there stands at its foot.
                let height = min(line.height, 30)
                let frame = CGRect(x: spot.midX - 1, y: line.maxY - height, width: 2, height: height)
                let color = PresenceColor.color(caret.user.color, dark: dark)

                let marker = caretViews[caret.client] ?? PeerCaretView()
                marker.show(caret.user, color: color)
                if marker.superview == nil {
                    marker.frame = frame
                    view.addSubview(marker)
                    caretViews[caret.client] = marker
                } else if marker.frame != frame {
                    UIView.animate(withDuration: 0.08, delay: 0, options: [.beginFromCurrentState, .curveEaseOut]) {
                        marker.frame = frame
                    }
                }
                shown.insert(caret.client)

                guard caret.anchor != caret.head,
                      let from = view.position(from: view.beginningOfDocument, offset: min(caret.anchor, caret.head)),
                      let to = view.position(from: view.beginningOfDocument, offset: max(caret.anchor, caret.head)),
                      let range = view.textRange(from: from, to: to) else { continue }
                for selection in view.selectionRects(for: range) where selection.rect.width > 0.5 && selection.rect.height > 0.5 {
                    let wash = UIView(frame: selection.rect)
                    wash.backgroundColor = color.withAlphaComponent(0.22)
                    wash.isUserInteractionEnabled = false
                    // Under the text, as a selection is.
                    view.insertSubview(wash, at: 0)
                    selectionViews.append(wash)
                }
            }
            for (client, marker) in caretViews where !shown.contains(client) {
                marker.removeFromSuperview()
                caretViews[client] = nil
            }
        }

        // MARK: Live formatting

        /// Styles the note once the change being made to its text is over: asked for any number
        /// of times in the meantime, done once.
        private func restyleAfterEdit() {
            guard !restylePending else { return }
            restylePending = true
            DispatchQueue.main.async { [weak self] in
                self?.restylePending = false
                self?.restyle()
            }
        }

        /// Styles the note for where the caret is now. Cheap to call: the text
        /// is parsed again only when it changed, and only runs whose look
        /// changed are touched.
        func restyle() {
            // Restyling under an input method's marked text would end its composition.
            guard let view = textView, view.markedTextRange == nil, !restyling else { return }
            // A caret moved by a change to the text is reported while the change is still being
            // made: the storage has yet to tell the layout what changed. Attributes set now would
            // be in place before it does, the pass that follows the change would find nothing left
            // to set, and the lines they are on would never be laid out again — a code block's
            // fence, folded in name, stayed drawn at full height. So this waits for the change to
            // be done with.
            guard view.textStorage.editedMask.isEmpty else {
                restyleAfterEdit()
                return
            }
            restyling = true
            defer { restyling = false }
            let text = view.textStorage.string
            if parsed?.text != text {
                parsed = (text, LiveMarkdown(text))
            }
            guard let markdown = parsed?.markdown else { return }
            // Away from the keyboard nothing is being edited, so nothing is revealed.
            let selection = view.isFirstResponder && view.isEditable ? view.selectedRange : nil
            let desired = styler.styled(text, spans: markdown.spans(selection: selection), mediaSize: mediaSize)
            styler.apply(desired, to: view.textStorage)
            view.typingAttributes = styler.base
            placeMedia()
            placeCarets()

            let empty = view.textStorage.length == 0
            view.placeholder.isHidden = !empty
            if empty {
                view.placeholder.text = !sync.synced ? "Loading…" : view.isEditable ? "Start writing…" : "This note is empty."
                view.placeholder.sizeToFit()
                view.placeholder.frame.origin = CGPoint(x: view.textContainerInset.left + view.textContainer.lineFragmentPadding,
                                                        y: view.textContainerInset.top)
            }
        }

        // MARK: Links

        /// Where the text under a point leads, if it is a link.
        private func link(at point: CGPoint) -> String? {
            guard let view = textView, view.textStorage.length > 0 else { return nil }
            let manager = view.layoutManager
            let spot = CGPoint(x: point.x - view.textContainerInset.left, y: point.y - view.textContainerInset.top)
            let index = manager.characterIndex(for: spot, in: view.textContainer, fractionOfDistanceBetweenInsertionPoints: nil)
            guard index < view.textStorage.length,
                  let address = view.textStorage.attribute(.noteLink, at: index, effectiveRange: nil) as? String else { return nil }
            // The nearest character to a tap in the margin is still a character; only a tap on the text counts.
            let glyph = manager.boundingRect(forGlyphRange: NSRange(location: manager.glyphIndexForCharacter(at: index), length: 1),
                                             in: view.textContainer)
            return glyph.insetBy(dx: -8, dy: -4).contains(spot) ? address : nil
        }

        /// A tap in a note that is being read opens the link under it, or ticks the box
        /// under it, rather than putting the caret there. Once typing, a tap is a tap —
        /// but for one on a box, which ticks it then too (`tapped`).
        func textViewShouldBeginEditing(_ textView: UITextView) -> Bool {
            guard let view = self.textView, let touch = view.lastTouch, Date().timeIntervalSince(touch.at) < 1 else { return true }
            if let box = view.touchedBox {
                view.forgetTouch()
                toggle(box.range)
                return false
            }
            guard let address = link(at: touch.point) else { return true }
            view.forgetTouch()
            onLink(address)
            return false
        }

        @objc func tapped(_ gesture: UITapGestureRecognizer) {
            guard let view = textView else { return }
            if view.isEditable {
                guard view.isFirstResponder, let box = view.touchedBox else { return }
                view.forgetTouch()
                toggle(box.range)
                // Wherever the tap may have put the caret, it goes back to where it was.
                DispatchQueue.main.async { [weak self] in
                    guard box.selection.upperBound <= view.textStorage.length else { return }
                    view.selectedRange = box.selection
                    self?.restyle()
                }
                return
            }
            if let address = link(at: gesture.location(in: view)) { onLink(address) }
        }

        // MARK: Task boxes

        /// The box under a point, as its `[ ]` in the text — in a note that may be written in:
        /// a box that can't be ticked is only a picture of one.
        func checkbox(at point: CGPoint) -> NSRange? {
            guard let view = textView, view.isEditable, sync.canWrite, let manager = view.layoutManager as? NoteLayoutManager else { return nil }
            return manager.checkbox(at: CGPoint(x: point.x - view.textContainerInset.left, y: point.y - view.textContainerInset.top),
                                    slop: 8)
        }

        /// Ticks a box or clears it, by changing what it is written as.
        private func toggle(_ box: NSRange) {
            guard let view = textView, box.length == 3, NSMaxRange(box) <= view.textStorage.length else { return }
            let text = view.textStorage.string as NSString
            guard text.character(at: box.location) == 91, text.character(at: box.location + 2) == 93,
                  let start = view.position(from: view.beginningOfDocument, offset: box.location + 1),
                  let end = view.position(from: start, offset: 1), let inner = view.textRange(from: start, to: end) else { return }
            let selection = view.selectedRange
            // Through the input system rather than the storage, so Undo takes it back.
            view.replace(inner, withText: text.character(at: box.location + 1) == 32 ? "x" : " ")
            if view.isFirstResponder { view.selectedRange = selection }
            changedLocally()
        }

        func gestureRecognizer(_ gestureRecognizer: UIGestureRecognizer,
                               shouldRecognizeSimultaneouslyWith other: UIGestureRecognizer) -> Bool { true }

        private func mediaSize(_ row: String) -> CGSize? {
            // Nothing is measured until the view has a width to lay rows out in.
            guard let view = textView, view.bounds.width > 120 else { return nil }
            return media.size(row)
        }

        /// Lays each row of pictures over the line that was made room for it.
        private func placeMedia() {
            guard let view = textView, !placing else { return }
            // Asking where a line is can lay text out, which reports in above: not while this is the one asking.
            placing = true
            defer { placing = false }
            let manager = view.layoutManager, storage = view.textStorage
            var occurrences: [String: Int] = [:]
            var placed = Set<String>()
            storage.enumerateAttribute(.noteMedia, in: NSRange(location: 0, length: storage.length)) { value, range, _ in
                guard let row = value as? String, let size = mediaSize(row) else { return }
                let count = occurrences[row, default: 0]
                occurrences[row] = count + 1
                let key = "\(row)#\(count)"
                guard let host = mediaHosts[key] ?? makeHost(key: key, row: row) else { return }
                // From the top down to this row, so its place is the real one and not an estimate.
                manager.ensureLayout(forCharacterRange: NSRange(location: 0, length: NSMaxRange(range)))
                let line = manager.lineFragmentRect(forGlyphAt: manager.glyphIndexForCharacter(at: range.location), effectiveRange: nil)
                let frame = CGRect(x: view.textContainerInset.left + view.textContainer.lineFragmentPadding,
                                   y: view.textContainerInset.top + line.minY + (line.height - size.height) / 2,
                                   width: size.width, height: size.height)
                if host.view.frame != frame { host.view.frame = frame }
                placed.insert(key)
            }
            for (key, host) in mediaHosts where !placed.contains(key) {
                remove(host)
                mediaHosts[key] = nil
            }
        }

        /// A row is SwiftUI, hosted as a child of whatever controller holds
        /// the text view — a child so that it can present its viewer.
        private func makeHost(key: String, row: String) -> UIHostingController<AnyView>? {
            guard let view = textView, let content = media.row(row) else { return nil }
            let host = UIHostingController(rootView: content)
            attach(host, to: view)
            mediaHosts[key] = host
            return host
        }

        private func attach(_ host: UIHostingController<AnyView>, to view: UITextView) {
            host.view.backgroundColor = .clear
            host.safeAreaRegions = []
            var responder: UIResponder? = view
            while let next = responder?.next, !(next is UIViewController) { responder = next }
            let parent = responder?.next as? UIViewController
            parent?.addChild(host)
            view.addSubview(host.view)
            host.didMove(toParent: parent)
        }

        private func remove(_ host: UIHostingController<AnyView>) {
            host.willMove(toParent: nil)
            host.view.removeFromSuperview()
            host.removeFromParent()
        }

        /// What the rows show has changed: each is handed what it shows now. A row that is
        /// already there is kept and not built afresh, since it may have a picture or a sketch
        /// open over the screen, which would close with it.
        func refreshMedia() {
            for (key, host) in mediaHosts {
                // A key is the row's text and which of its occurrences this is.
                let row = String(key[..<(key.lastIndex(of: "#") ?? key.endIndex)])
                if let content = media.row(row) {
                    host.rootView = content
                } else {
                    remove(host)
                    mediaHosts[key] = nil
                }
            }
        }

        // MARK: UITextViewDelegate

        func textViewDidChange(_ textView: UITextView) {
            finishReturn(in: textView)
            changedLocally()
        }

        /// Return carries a list or a quote on, or ends one (`NoteReturn`).
        ///
        /// The keyboard's own new line is let in, and the rest of the edit made straight after it
        /// (`finishReturn`), rather than the key being turned down and the edit made in its place.
        /// The keyboard keeps its own account of what has been typed. Turned down, with no new line
        /// to show for its key — a list ended on the line it was on — that account was left out of
        /// step, and it took the next words typed for a slip of the fingers: two words went in, and
        /// it "corrected" them to the first.
        func textView(_ textView: UITextView, shouldChangeTextIn range: NSRange, replacementText text: String) -> Bool {
            // Not a new line that Undo is putting back, which is to go back as it was.
            guard text == "\n", !carrying, sync.canWrite, textView.markedTextRange == nil,
                  textView.undoManager?.isUndoing != true, textView.undoManager?.isRedoing != true else { return true }
            let source = textView.textStorage.string
            if parsed?.text != source { parsed = (source, LiveMarkdown(source)) }
            afterReturn = NoteReturn.edit(in: source as NSString, selection: range,
                                          inCode: parsed?.markdown.isCode(at: range.location) ?? false)
                .map { ($0, range, (source as NSString).length) }
            return true
        }

        /// What Return's edit does beyond the new line, now that the keyboard has put that in.
        private func finishReturn(in textView: UITextView) {
            guard let (edit, selection, length) = afterReturn else { return }
            afterReturn = nil
            // Only over the change it was worked out for: the selection gone, and a new line there.
            let text = textView.textStorage.string as NSString
            guard text.length == length - selection.length + 1, selection.location < text.length,
                  text.character(at: selection.location) == 10 else { return }
            carrying = true
            defer { carrying = false }
            // The edit is written against the text as it was. In the text as it is now, the selection
            // it covered is one new line. Made as typing is made — the range selected, then typed
            // over or rubbed out — so that Undo takes it back as it does typing.
            textView.selectedRange = NSRange(location: edit.range.location, length: edit.range.length - selection.length + 1)
            if edit.text.isEmpty {
                textView.deleteBackward()
            } else {
                textView.insertText(edit.text)
            }
            textView.selectedRange = NSRange(location: edit.caret, length: 0)
        }

        func textViewDidChangeSelection(_ textView: UITextView) {
            restyle()
            publishCaret()
        }

        func textViewDidBeginEditing(_ textView: UITextView) {
            sync.report(editing: true)
            onFocus(true)
            // Not yet: the tap that began this has still to put the caret down, and it does so
            // against the text as it is laid out now. Unfolding the old caret's line first — a
            // row of pictures becoming a line of syntax, say — would move every line under the
            // finger before the tap is read.
            DispatchQueue.main.async { [weak self] in self?.restyle() }
            publishCaret()
        }

        func textViewDidEndEditing(_ textView: UITextView) {
            sync.report(editing: false)
            onFocus(false)
            restyle()
            publishCaret()
        }
    }
}

/// Somebody else's caret: a bar in their colour, with their initials on a tag at its head.
final class PeerCaretView: UIView {
    private let flag = UILabel()
    private var shown: (AwarenessUser, UIColor)?

    override init(frame: CGRect) {
        super.init(frame: frame)
        isUserInteractionEnabled = false
        layer.cornerRadius = 1
        flag.font = .systemFont(ofSize: 9, weight: .bold)
        flag.textAlignment = .center
        flag.textColor = .white
        flag.layer.cornerRadius = 7
        flag.layer.masksToBounds = true
        addSubview(flag)
        isAccessibilityElement = true
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    func show(_ user: AwarenessUser, color: UIColor) {
        if let shown, shown.0 == user, shown.1 == color { return }
        shown = (user, color)
        backgroundColor = color
        flag.backgroundColor = color
        flag.text = user.initials
        accessibilityLabel = "\(user.name)'s cursor"
        setNeedsLayout()
    }

    override func layoutSubviews() {
        super.layoutSubviews()
        // Above the bar and a little to its right, clear of the text it is in.
        let width = max(14, flag.intrinsicContentSize.width + 8)
        flag.frame = CGRect(x: 0, y: -13, width: width, height: 14)
    }
}

#endif

/// The formatting a touch keyboard makes awkward, one tap away. It rides above
/// the keyboard as its own glass bar rather than as a row of the keyboard.
struct NoteFormatBar: View {
    var proxy: NoteEditorProxy
    var onLinkNote: () -> Void
    var onLinkTask: () -> Void
    var onSketch: () -> Void
    /// Pictures and concept art alike, out of files.
    var onFiles: () -> Void
    #if os(iOS)
    var onPhoto: () -> Void
    #endif
    var onAttachments: () -> Void

    var body: some View {
        FormatBar {
            button("Bold", "bold") { proxy.wrap("**", "**") }
            button("Italic", "italic") { proxy.wrap("*", "*") }
            button("Highlight", "highlighter") { proxy.wrap("==", "==") }
            button("Code", "chevron.left.forwardslash.chevron.right") { proxy.wrap("`", "`") }
            Divider().frame(height: 22)
            button("Heading", "number") { proxy.prefixLine("## ") }
            button("List", "list.bullet") { proxy.prefixLine("- ") }
            button("Checklist", "checklist") { proxy.prefixLine("- [ ] ") }
            button("Quote", "text.quote") { proxy.prefixLine("> ") }
            Divider().frame(height: 22)
            button("Link", "link") { proxy.wrap("[", "](https://)") }
            button("Link a note", "doc.text") { onLinkNote() }
            button("Link a task", "rectangle.stack.badge.plus") { onLinkTask() }
            Divider().frame(height: 22)
            button("New sketch", "scribble.variable") { onSketch() }
            #if os(iOS)
            Menu("Add image or art", systemImage: "photo.badge.plus") {
                Button("From Photos", systemImage: "photo.on.rectangle", action: onPhoto)
                Button("From Files", systemImage: "folder", action: onFiles)
            }
            .menuStyle(.button)
            #else
            button("Add image or art", "photo.badge.plus", action: onFiles)
            #endif
            button("Attachments", "paperclip") { onAttachments() }
            // A Mac's keyboard is not on the screen to be put away.
            #if os(iOS)
            Divider().frame(height: 22)
            button("Done", "keyboard.chevron.compact.down") { proxy.dismissKeyboard() }
            #endif
        }
    }

    private func button(_ title: String, _ symbol: String, action: @escaping () -> Void) -> some View {
        // The bar shows only icons: a pointer resting on one is told its name.
        Button(title, systemImage: symbol, action: action).help(title)
    }
}
