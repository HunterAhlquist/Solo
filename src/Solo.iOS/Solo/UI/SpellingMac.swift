#if os(macOS)
import AppKit

/// Checks spelling as it is typed in every field of the app, as an iPhone does by itself.
///
/// AppKit leaves it off, and SwiftUI has nothing to turn it on with. What is written in is an
/// `NSTextView` all the same, a window's shared one for its plain fields, and each reports the
/// caret being put in it. So this waits for that, whichever window, sheet or alert it is in, and
/// a new field needs nothing said about it. One with `autocorrectionDisabled()`, which holds an
/// address or a code, SwiftUI turns off again itself.
enum FieldSpelling {
    /// Whether spelling is checked, as last chosen in the Edit menu or a field's own, for the whole
    /// app and from then on. By WebKit's name for it, so that it is the same choice for the fields
    /// in the pages an extension shows from the web, which WebKit checks itself.
    private static let choice = "WebContinuousSpellCheckingEnabled"
    static var isOn: Bool { UserDefaults.standard.bool(forKey: choice) }

    /// What each text view was last seen written in for: itself, or the field that has borrowed
    /// the window's.
    private static let seen = NSMapTable<NSTextView, AnyObject>.weakToWeakObjects()
    private static let kept = NSMapTable<NSTextView, Kept>.weakToStrongObjects()

    private final class Kept {
        let checking, correcting: NSKeyValueObservation
        init(checking: NSKeyValueObservation, correcting: NSKeyValueObservation) {
            (self.checking, self.correcting) = (checking, correcting)
        }
    }

    static func watch() {
        UserDefaults.standard.register(defaults: [choice: true])
        NotificationCenter.default.addObserver(forName: NSTextView.didChangeSelectionNotification, object: nil, queue: nil) { note in
            guard let view = note.object as? NSTextView else { return }
            MainActor.assumeIsolated { begin(view) }
        }
        // Before the menu does it and not after: from here on it is what every view is held to.
        NotificationCenter.default.addObserver(forName: NSMenu.willSendActionNotification, object: nil, queue: nil) { note in
            nonisolated(unsafe) let item = note.userInfo?["MenuItem"] as? NSMenuItem
            MainActor.assumeIsolated {
                guard let action = item?.action, action == #selector(NSTextView.toggleContinuousSpellChecking(_:)),
                      let view = NSApp.target(forAction: action, to: item?.target, from: item) as? NSTextView else { return }
                choose(!view.isContinuousSpellCheckingEnabled, in: view)
            }
        }
    }

    /// For a text view of the app's own, which nothing changes behind its back.
    static func check(_ view: NSTextView) {
        seen.setObject(view, forKey: view)
        view.isContinuousSpellCheckingEnabled = isOn
    }

    private static func choose(_ on: Bool, in chosen: NSTextView) {
        UserDefaults.standard.set(on, forKey: choice)
        for case let view as NSTextView in seen.keyEnumerator() where view !== chosen {
            // A window's shared one may be in a field that isn't checked. It is asked about at the next.
            if !on || !view.isFieldEditor { view.isContinuousSpellCheckingEnabled = on }
        }
    }

    private static func begin(_ view: NSTextView) {
        let field: AnyObject? = view.isFieldEditor ? view.delegate : view
        guard view.isEditable, let field, !(field is NSSecureTextField), seen.object(forKey: view) !== field else { return }
        seen.setObject(field, forKey: view)
        view.isContinuousSpellCheckingEnabled = isOn
        guard kept.object(forKey: view) == nil else { return }
        // To SwiftUI checking and correcting are one setting. What is told to check is told again with
        // every key, whatever was chosen in the menu, and what is typed is changed as well, for people
        // who have that turned off in the system's settings too.
        kept.setObject(Kept(checking: view.observe(\.isContinuousSpellCheckingEnabled) { view, _ in
            MainActor.assumeIsolated {
                if view.isContinuousSpellCheckingEnabled, !isOn { view.isContinuousSpellCheckingEnabled = false }
            }
        }, correcting: view.observe(\.isAutomaticSpellingCorrectionEnabled, options: .initial) { view, _ in
            MainActor.assumeIsolated {
                guard view.isAutomaticSpellingCorrectionEnabled, !NSSpellChecker.isAutomaticSpellingCorrectionEnabled else { return }
                view.isAutomaticSpellingCorrectionEnabled = false
            }
        }), forKey: view)
    }
}
#endif
