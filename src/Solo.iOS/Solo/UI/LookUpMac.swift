#if os(macOS)
import AppKit

/// Keeps the panel that looks a word up (a force click, or Control-Command-D) open over what is
/// being written.
///
/// The panel is drawn by another process, and has the window it stands over give its view the
/// keyboard as it comes up. A plain field is no longer written in then: its word loses the
/// selection, and the panel closes with the text it was pointing at. A name being changed is saved
/// there and then, too. There is nothing to type in the panel, so the text keeps the keyboard.
enum LookUpPanel {
    /// The window is asked by AppKit, about a window SwiftUI made, so it is answered for all of them.
    static func leaveKeyboard() {
        let selector = #selector(NSWindow.makeFirstResponder(_:))
        guard let method = class_getInstanceMethod(NSWindow.self, selector) else { return }
        typealias Make = @convention(c) (NSWindow, Selector, NSResponder?) -> ObjCBool
        let make = unsafeBitCast(method_getImplementation(method), to: Make.self)
        let answer: @convention(block) (NSWindow, NSResponder?) -> ObjCBool = { window, responder in
            let refused = MainActor.assumeIsolated {
                (window.firstResponder as? NSTextView)?.isEditable == true && isIn(responder, over: window)
            }
            return refused ? false : make(window, selector, responder)
        }
        method_setImplementation(method, imp_implementationWithBlock(answer))
    }

    /// Closes the panel, where one is open over the window the key was pressed in. The window does that for Escape itself,
    /// but only once nothing being written in has taken the key: a field with an answer of its
    /// own to it asks here first.
    static func close() -> Bool {
        guard let window = NSApp.currentEvent?.window ?? NSApp.keyWindow,
              window.childWindows?.contains(where: { $0.isVisible && isPanel($0) }) == true else { return false }
        window.doCommand(by: #selector(NSResponder.cancelOperation(_:)))
        return true
    }

    private static func isIn(_ responder: NSResponder?, over window: NSWindow) -> Bool {
        guard let panel = (responder as? NSView)?.window, panel !== window else { return false }
        return isPanel(panel)
    }

    /// Only this panel: others that stand over text, Writing Tools among them, are written in. By
    /// the name of its controller, there being nothing public to know it by. Under another name
    /// it would take the keyboard as it always has.
    private static func isPanel(_ window: NSWindow) -> Bool {
        window.contentViewController.map { NSStringFromClass(type(of: $0)).hasPrefix("LULookup") } ?? false
    }
}
#endif
