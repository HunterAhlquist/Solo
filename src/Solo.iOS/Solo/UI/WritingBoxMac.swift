#if os(macOS)
import AppKit
import SwiftUI

/// Where a message or a comment is written on a Mac: a text view of its own, as tall as what is in
/// it up to a few lines, and scrolling from there.
///
/// A `TextField` is written in with an editor the whole window shares, which is taken out of it as
/// soon as something else has the keyboard. The panel that looks a word up does, so the word lost
/// its selection as the panel came, and the panel went with the view it was pointing at. That
/// editor doesn't check spelling either, and turning it on there would do so in every field of the
/// window, addresses and names of projects among them.
struct WritingBox: View {
    @Environment(\.theme) private var theme

    var prompt: String
    @Binding var text: String
    var style: NSFont.TextStyle = .body
    /// Around the text, inside what can be clicked to write in it.
    var inset: CGSize
    /// Whether it is to have the keyboard, which it takes as this becomes so and gives up after.
    /// Not `focused`: SwiftUI gives the keyboard back to what has that at the end of every click,
    /// and the panel that looks a word up closes when it does.
    var writes = false
    /// Return, with the keys held and what was selected. False has it start a line.
    var onReturn: (NSEvent.ModifierFlags, Range<String.Index>) -> Bool

    var body: some View {
        let font = NSFont.preferredFont(forTextStyle: style)
        WritingView(prompt: prompt, text: $text, font: font, inset: inset, colour: NSColor(theme.textPrimary),
                    accent: NSColor(theme.primary), writes: writes, onReturn: onReturn)
            .overlay(alignment: .topLeading) {
                if text.isEmpty {
                    Text(prompt)
                        .font(Font(font))
                        .foregroundStyle(Color(nsColor: .placeholderTextColor))
                        .padding(.horizontal, inset.width)
                        .padding(.vertical, inset.height)
                        .allowsHitTesting(false)
                        .accessibilityHidden(true)
                }
            }
    }
}

private struct WritingView: NSViewRepresentable {
    var prompt: String
    @Binding var text: String
    var font: NSFont
    var inset: CGSize
    var colour: NSColor
    var accent: NSColor
    var writes: Bool
    var onReturn: (NSEvent.ModifierFlags, Range<String.Index>) -> Bool

    private static let mostLines: CGFloat = 6

    func makeCoordinator() -> Coordinator { Coordinator(self) }

    func makeNSView(context: Context) -> NSScrollView {
        let view = NSTextView(usingTextLayoutManager: true)
        view.delegate = context.coordinator
        view.drawsBackground = false
        view.isRichText = false
        view.importsGraphics = false
        view.allowsUndo = true
        view.isContinuousSpellCheckingEnabled = true
        // As the system's settings have it, which a text view made in code doesn't ask.
        view.isAutomaticSpellingCorrectionEnabled = NSSpellChecker.isAutomaticSpellingCorrectionEnabled
        view.font = font
        view.textContainerInset = inset
        view.textContainer?.lineFragmentPadding = 0
        view.textContainer?.widthTracksTextView = true
        view.isVerticallyResizable = true
        view.isHorizontallyResizable = false
        view.autoresizingMask = [.width]
        view.minSize = .zero
        view.maxSize = CGSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
        view.setAccessibilityLabel(prompt)
        view.string = text

        let scroll = WritingScroll()
        scroll.writes = writes
        scroll.drawsBackground = false
        scroll.hasVerticalScroller = true
        scroll.autohidesScrollers = true
        scroll.automaticallyAdjustsContentInsets = false
        scroll.verticalScrollElasticity = .none
        scroll.documentView = view
        return scroll
    }

    func updateNSView(_ scroll: NSScrollView, context: Context) {
        context.coordinator.parent = self
        (scroll as? WritingScroll)?.writes = writes
        guard let view = scroll.documentView as? NSTextView else { return }
        view.textColor = colour
        view.insertionPointColor = accent
        guard view.string != text else { return }
        // Sent, or put back after it couldn't be.
        context.coordinator.replacing = true
        defer { context.coordinator.replacing = false }
        // A word half picked in an input method stays as it stands, which `text` has it as. Left open,
        // the method would go on writing where it was, over other text.
        if view.hasMarkedText() {
            view.inputContext?.discardMarkedText()
            view.unmarkText()
        }
        view.string = text
        // What could be undone was done to other text, the end of the method's word included.
        context.coordinator.undo.removeAllActions()
        view.setSelectedRange(NSRange(location: view.string.utf16.count, length: 0))
        view.scrollRangeToVisible(view.selectedRange())
    }

    func sizeThatFits(_ proposal: ProposedViewSize, nsView: NSScrollView, context: Context) -> CGSize? {
        guard let width = proposal.width, width.isFinite, width > 2 * inset.width else { return nil }
        let line = NSLayoutManager().defaultLineHeight(for: font)
        // A line just started has nothing in it to be measured.
        let measured = text.isEmpty || text.last?.isNewline == true ? text + " " : text
        let height = (measured as NSString).boundingRect(with: CGSize(width: width - 2 * inset.width, height: .greatestFiniteMagnitude),
                                                         options: [.usesLineFragmentOrigin, .usesFontLeading], attributes: [.font: font]).height
        return CGSize(width: width, height: min(max(height.rounded(.up), line), line * Self.mostLines) + 2 * inset.height)
    }

    final class Coordinator: NSObject, NSTextViewDelegate {
        var parent: WritingView
        let undo = UndoManager()
        /// While the text is being changed from outside, and what is in the view is the old one.
        var replacing = false

        init(_ parent: WritingView) { self.parent = parent }

        func textDidChange(_ notification: Notification) { read(notification) }

        // What an input method has written and not settled on is no change to a text view, but it moves
        // the caret. Unread, it had the prompt over it and was gone when anything redrew the box.
        func textViewDidChangeSelection(_ notification: Notification) { read(notification) }

        private func read(_ notification: Notification) {
            guard !replacing, let view = notification.object as? NSTextView, view.string != parent.text else { return }
            parent.text = view.string
        }

        func undoManager(for view: NSTextView) -> UndoManager? { undo }

        // Asked only for a Return that isn't picking a word in an input method.
        func textView(_ textView: NSTextView, doCommandBy selector: Selector) -> Bool {
            switch selector {
            case #selector(NSResponder.insertNewline):
                let held = NSApp.currentEvent?.modifierFlags.intersection([.shift, .option, .control, .command]) ?? []
                let text = parent.text
                let selected = Range(textView.selectedRange(), in: text) ?? text.endIndex..<text.endIndex
                if !parent.onReturn(held, selected) { textView.insertNewlineIgnoringFieldEditor(nil) }
            // Tab goes on to what is next, as it does from a field.
            case #selector(NSResponder.insertTab):
                textView.window?.selectNextKeyView(nil)
            case #selector(NSResponder.insertBacktab):
                textView.window?.selectPreviousKeyView(nil)
            default:
                return false
            }
            return true
        }
    }
}

private final class WritingScroll: NSScrollView {
    var writes = false {
        didSet { if writes != oldValue { settle() } }
    }

    // There is nothing to ask for the keyboard until it is in a window.
    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        if writes { settle() }
    }

    // A line started at the foot of a page would be under its edge: a text view brings the caret
    // into its own scroll view, and no further. After the page has been laid out around it.
    override func setFrameSize(_ size: NSSize) {
        let grew = size.height > frame.height
        super.setFrameSize(size)
        guard grew, window?.firstResponder === documentView else { return }
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            scrollToVisible(bounds)
        }
    }

    // With nothing of its own to scroll, it is part of the page it is on, which scrolls under it.
    override func scrollWheel(with event: NSEvent) {
        if let documentView, documentView.frame.height > contentSize.height + 0.5 {
            super.scrollWheel(with: event)
        } else {
            nextResponder?.scrollWheel(with: event)
        }
    }

    private func settle() {
        guard let window, let documentView else { return }
        if writes {
            window.makeFirstResponder(documentView)
        } else if window.firstResponder === documentView {
            window.makeFirstResponder(nil)
        }
    }
}
#endif
