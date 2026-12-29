import SwiftUI

/// What there is to read stands on this where the theme's picture, or a page, is behind it: the
/// page's own white or black at three quarters, so that what is there is quiet behind the words.
enum ReadingGround {
    static func colour(_ theme: Theme) -> Color { theme.isDark ? .black : .white }
    static let strength = 0.75

    /// From nothing at one place to whole at another, or the other way about, eased between: a
    /// straight fade shows as a line where it starts. The places are shares of the gradient.
    static func fade(_ colour: Color, from nothing: CGFloat, to whole: CGFloat) -> [Gradient.Stop] {
        let steps = 8
        let stops = (0...steps).map { step in
            let t = Double(step) / Double(steps)
            return Gradient.Stop(color: colour.opacity(strength * t * t * (3 - 2 * t)), location: nothing + (whole - nothing) * t)
        }
        return whole < nothing ? stops.reversed() : stops
    }
}
