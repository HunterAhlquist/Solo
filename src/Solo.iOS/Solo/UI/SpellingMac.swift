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
    /// What each text view was last seen written in for: itself, or the field that has borrowed
    /// the window's. Once for each, so that somebody who turns it off in the menu has it off.
    private static let seen = NSMapTable<NSTextView, AnyObject>.weakToWeakObjects()
    private static let correcting = NSMapTable<NSTextView, NSKeyValueObservation>.weakToStrongObjects()

    static func watch() {
        // The same for the pages an extension shows from the web, whose fields are WebKit's own to check.
        UserDefaults.standard.register(defaults: ["WebContinuousSpellCheckingEnabled": true])
        NotificationCenter.default.addObserver(forName: NSTextView.didChangeSelectionNotification, object: nil, queue: nil) { note in
            guard let view = note.object as? NSTextView else { return }
            MainActor.assumeIsolated { begin(view) }
        }
    }

    /// For a text view of the app's own, which nothing changes behind its back.
    static func check(_ view: NSTextView) {
        seen.setObject(view, forKey: view)
        view.isContinuousSpellCheckingEnabled = true
    }

    private static func begin(_ view: NSTextView) {
        let field: AnyObject? = view.isFieldEditor ? view.delegate : view
        guard view.isEditable, let field, !(field is NSSecureTextField), seen.object(forKey: view) !== field else { return }
        seen.setObject(field, forKey: view)
        view.isContinuousSpellCheckingEnabled = true
        // To SwiftUI checking and correcting are one setting, so what is told to check also changes
        // what is typed, for people who have that turned off in the system's settings too.
        correcting.setObject(view.observe(\.isAutomaticSpellingCorrectionEnabled, options: .initial) { view, _ in
            MainActor.assumeIsolated {
                guard view.isAutomaticSpellingCorrectionEnabled, !NSSpellChecker.isAutomaticSpellingCorrectionEnabled else { return }
                view.isAutomaticSpellingCorrectionEnabled = false
            }
        }, forKey: view)
    }
}
#endif
