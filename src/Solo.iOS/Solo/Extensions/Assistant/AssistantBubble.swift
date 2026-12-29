import SwiftUI

/// The bubble's outline: a speech bubble at 0 and a thought at 1. Both are the same rounded
/// rectangle with something added outward along its edge — a point, or a row of bumps — so one
/// becomes the other by adding less of the first and more of the second.
nonisolated struct AssistantBubble: Shape {
    var thought: Double
    /// How far up from the foot of the trailing side the point is, toward whoever is speaking.
    var tailUp: CGFloat

    static let corner: CGFloat = 22
    static let tail = (long: CGFloat(12), wide: CGFloat(26))
    static let bump = (high: CGFloat(8), wide: CGFloat(46))
    /// What the page inside keeps clear of, so that nothing in it is drawn over the edge.
    static let room = EdgeInsets(top: bump.high, leading: bump.high, bottom: bump.high, trailing: bump.high + tail.long)

    var animatableData: Double {
        get { thought }
        set { thought = newValue }
    }

    func path(in rect: CGRect) -> Path {
        guard rect.width > 60, rect.height > 60 else { return Path(roundedRect: rect, cornerRadius: min(rect.width, rect.height) / 3) }
        let box = CGRect(x: rect.minX + Self.bump.high, y: rect.minY + Self.bump.high,
                         width: rect.width - 2 * Self.bump.high - Self.tail.long, height: rect.height - 2 * Self.bump.high)
        let points = Self.edge(of: box, corner: min(Self.corner, box.height / 3))
        let around = points.reduce(0) { $0 + $1.length }
        let bumps = max(8, (around / Self.bump.wide).rounded())
        let tip = max(box.maxY - tailUp, box.minY + Self.corner + Self.tail.wide / 2)
        let share = min(max(thought, 0), 1)

        var path = Path(), along: CGFloat = 0
        for point in points {
            let across = (along / around * bumps).truncatingRemainder(dividingBy: 1) * 2 - 1
            along += point.length
            var out = CGFloat(share) * Self.bump.high * (1 - across * across).squareRoot()
            if point.out.dx == 1 {
                let off = abs(point.at.y - tip) / (Self.tail.wide / 2)
                if off < 1 { out += CGFloat(1 - share) * Self.tail.long * pow(1 - off, 1.35) }
            }
            let at = CGPoint(x: point.at.x + point.out.dx * out, y: point.at.y + point.out.dy * out)
            if path.isEmpty { path.move(to: at) } else { path.addLine(to: at) }
        }
        path.closeSubpath()
        return path
    }

    /// Points along a rounded rectangle, clockwise from its top left, each with the way out from
    /// it and how far on the next one is.
    private static func edge(of box: CGRect, corner: CGFloat) -> [(at: CGPoint, out: CGVector, length: CGFloat)] {
        let step: CGFloat = 2.5
        var points: [(at: CGPoint, out: CGVector, length: CGFloat)] = []
        func along(_ a: CGPoint, _ b: CGPoint, _ out: CGVector) {
            let length = hypot(b.x - a.x, b.y - a.y), count = max(1, (length / step).rounded())
            for index in 0..<Int(count) {
                let share = CGFloat(index) / count
                points.append((CGPoint(x: a.x + (b.x - a.x) * share, y: a.y + (b.y - a.y) * share), out, length / count))
            }
        }
        func round(_ x: CGFloat, _ y: CGFloat, from start: CGFloat) {
            let length = corner * .pi / 2, count = max(6, (length / step).rounded())
            for index in 0..<Int(count) {
                let angle = start + .pi / 2 * CGFloat(index) / count, out = CGVector(dx: cos(angle), dy: sin(angle))
                points.append((CGPoint(x: x + out.dx * corner, y: y + out.dy * corner), out, length / count))
            }
        }
        let (left, top, right, bottom) = (box.minX, box.minY, box.maxX, box.maxY)
        along(CGPoint(x: left + corner, y: top), CGPoint(x: right - corner, y: top), CGVector(dx: 0, dy: -1))
        round(right - corner, top + corner, from: -.pi / 2)
        along(CGPoint(x: right, y: top + corner), CGPoint(x: right, y: bottom - corner), CGVector(dx: 1, dy: 0))
        round(right - corner, bottom - corner, from: 0)
        along(CGPoint(x: right - corner, y: bottom), CGPoint(x: left + corner, y: bottom), CGVector(dx: 0, dy: 1))
        round(left + corner, bottom - corner, from: .pi / 2)
        along(CGPoint(x: left, y: bottom - corner), CGPoint(x: left, y: top + corner), CGVector(dx: -1, dy: 0))
        round(left + corner, top + corner, from: .pi)
        return points
    }
}
