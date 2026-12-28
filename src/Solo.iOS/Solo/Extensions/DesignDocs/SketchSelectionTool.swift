import QuartzCore

// The select tools on the page: the box and the lasso, what they leave selected, and dragging
// it — inside the selection to move it, at a corner to scale it. A layer of the page, so it is
// zoomed and turned with it, and the same on an iPhone, an iPad and a Mac: each page view only
// says where its pointer went (`SketchPageView`, `SketchPageLayer`).
//
// Nothing is written until a drag ends. While it is under way the selected pixels are lifted
// off the page (`SketchModel.lifted`) and carried over it as a picture, as the web editor
// carries them, and the document is cut and placed once, when the pointer lets go.

final class SketchSelectionTool {
    let layer = CALayer()
    weak var model: SketchModel? {
        didSet { model?.onSelectionChange = { [weak self] in self?.refresh() } }
    }
    /// "select" for a box, "lasso" for a drawn outline.
    var kind = "select"
    var isActive = false {
        didSet {
            if isActive != oldValue { refresh() }
        }
    }

    private let floating = CALayer()
    private let outline = CAShapeLayer()
    private let outlineHalo = CAShapeLayer()
    private let marquee = CAShapeLayer()
    private let marqueeHalo = CAShapeLayer()
    private var handles: [CAShapeLayer] = []
    private var zoom: CGFloat = 1

    private enum Drag {
        case marquee([CGPoint])
        case move(from: CGPoint, dx: Int, dy: Int)
        case scale(anchor: CGPoint, from: CGPoint, factor: Double)
    }
    private var drag: Drag?

    /// How near a corner a press has to be to take it, on screen.
    private static let reach: CGFloat = 14
    private static let handleSize: CGFloat = 9
    /// The smallest a scale can make the selection: a stroke can't be squeezed to nothing.
    private static let leastFactor = 0.05

    init() {
        layer.anchorPoint = .zero
        floating.magnificationFilter = .nearest
        floating.minificationFilter = .nearest
        floating.anchorPoint = .zero
        for (halo, line) in [(outlineHalo, outline), (marqueeHalo, marquee)] {
            // Marching ants: dark dashes over a light line, to show on any paper and any ink.
            halo.fillColor = nil
            halo.strokeColor = CGColor(gray: 1, alpha: 0.9)
            line.fillColor = nil
            line.strokeColor = CGColor(gray: 0.1, alpha: 1)
            layer.addSublayer(halo)
            layer.addSublayer(line)
        }
        layer.insertSublayer(floating, at: 0)
        for _ in 0..<4 {
            let handle = CAShapeLayer()
            handle.fillColor = CGColor(gray: 1, alpha: 1)
            handle.strokeColor = CGColor(gray: 0.1, alpha: 1)
            layer.addSublayer(handle)
            handles.append(handle)
        }
        disableAnimations(layer)
        refresh()
    }

    private func disableAnimations(_ layer: CALayer) {
        layer.actions = ["position": NSNull(), "bounds": NSNull(), "transform": NSNull(), "contents": NSNull(),
                         "path": NSNull(), "hidden": NSNull(), "frame": NSNull(), "lineWidth": NSNull(),
                         "lineDashPattern": NSNull()]
        layer.sublayers?.forEach(disableAnimations)
    }

    func viewChanged(zoom: CGFloat) {
        guard zoom != self.zoom else { return }
        self.zoom = zoom
        refresh()
    }

    // MARK: The pointer

    func began(at point: CGPoint) {
        guard let model else { return }
        if let selection = model.selection {
            let rect = selection.bounds
            let corners = Self.corners(of: rect)
            if let index = corners.firstIndex(where: { hypot($0.x - point.x, $0.y - point.y) <= Self.reach / zoom }) {
                drag = .scale(anchor: corners[(index + 2) % 4], from: corners[index], factor: 1)
                lift()
                return
            }
            if rect.insetBy(dx: -3, dy: -3).contains(point) {
                drag = .move(from: point, dx: 0, dy: 0)
                lift()
                return
            }
            model.clearSelection()
        }
        drag = .marquee([point])
        refresh()
    }

    func moved(to point: CGPoint) {
        switch drag {
        case .marquee(var points):
            if kind == "lasso" { points.append(point) } else { points = [points[0], point] }
            drag = .marquee(points)
        case .move(let from, _, _):
            drag = .move(from: from, dx: Int((point.x - from.x).rounded()), dy: Int((point.y - from.y).rounded()))
        case .scale(let anchor, let from, _):
            // Kept in proportion, by whichever way the corner has gone further.
            let sx = (point.x - anchor.x) / (from.x - anchor.x), sy = (point.y - anchor.y) / (from.y - anchor.y)
            let factor = max(Self.leastFactor, Double(abs(sx) > abs(sy) ? sx : sy))
            drag = .scale(anchor: anchor, from: from, factor: factor.isFinite ? factor : 1)
        case nil:
            return
        }
        refresh()
    }

    /// The pointer let go at `point`, or was taken away (`nil`): a drag that was taken away does nothing.
    func ended(at point: CGPoint?) {
        guard let model, drag != nil else { return }
        if let point { moved(to: point) }
        let finished = drag
        drag = nil
        defer { refresh() }
        guard point != nil else {
            model.lifted = nil
            return
        }
        switch finished {
        case .marquee(let points)?:
            let first = points[0], last = points[points.count - 1]
            if points.count <= 2, hypot(last.x - first.x, last.y - first.y) < 3 {
                model.select(at: first)
            } else {
                model.select(polygon: kind == "lasso" ? points : Self.box(first, last))
            }
        case .move(_, let dx, let dy)?:
            model.moveSelection(dx: dx, dy: dy)
            model.lifted = nil
        case .scale(let anchor, _, let factor)?:
            model.scaleSelection(about: anchor, by: factor)
            model.lifted = nil
        case nil:
            break
        }
    }

    private func lift() {
        guard let model, let selection = model.selection else { return }
        floating.contents = model.floatingImage()
        model.lifted = selection.mask
    }

    // MARK: Drawing

    func refresh() {
        let selection = isActive ? model?.selection : nil
        let line = 1.2 / zoom
        let dash = [NSNumber(value: Double(5 / zoom)), NSNumber(value: Double(4 / zoom))]
        for shape in [outline, marquee] {
            shape.lineWidth = line
            shape.lineDashPattern = dash
        }
        outlineHalo.lineWidth = line * 2.5
        marqueeHalo.lineWidth = line * 2.5

        // The marquee while it is being drawn.
        if isActive, case .marquee(let points)? = drag, points.count >= 2 {
            let path = CGMutablePath()
            let shape = kind == "lasso" ? points : Self.box(points[0], points[points.count - 1])
            path.addLines(between: shape)
            path.closeSubpath()
            marquee.path = path
            marqueeHalo.path = path
        } else {
            marquee.path = nil
            marqueeHalo.path = nil
        }

        guard let selection else {
            outline.path = nil
            outlineHalo.path = nil
            floating.isHidden = true
            handles.forEach { $0.isHidden = true }
            return
        }
        // Where the selection is now, the drag under way included.
        var rect = selection.bounds
        switch drag {
        case .move(_, let dx, let dy)?:
            rect = rect.offsetBy(dx: CGFloat(dx), dy: CGFloat(dy))
        case .scale(let anchor, _, let factor)?:
            let f = CGFloat(factor)
            rect = CGRect(x: anchor.x + (rect.minX - anchor.x) * f, y: anchor.y + (rect.minY - anchor.y) * f,
                          width: rect.width * f, height: rect.height * f).standardized
        default:
            break
        }
        floating.isHidden = !(drag.map { if case .marquee = $0 { false } else { true } } ?? false)
        floating.frame = rect
        let framed = CGPath(rect: rect.insetBy(dx: -3 / zoom, dy: -3 / zoom), transform: nil)
        outline.path = framed
        outlineHalo.path = framed
        let size = Self.handleSize / zoom
        for (handle, corner) in zip(handles, Self.corners(of: rect.insetBy(dx: -3 / zoom, dy: -3 / zoom))) {
            handle.isHidden = false
            handle.lineWidth = 1 / zoom
            handle.path = CGPath(rect: CGRect(x: corner.x - size / 2, y: corner.y - size / 2, width: size, height: size), transform: nil)
        }
    }

    /// Top left, top right, bottom right, bottom left: each corner's opposite is two along.
    private static func corners(of rect: CGRect) -> [CGPoint] {
        [CGPoint(x: rect.minX, y: rect.minY), CGPoint(x: rect.maxX, y: rect.minY),
         CGPoint(x: rect.maxX, y: rect.maxY), CGPoint(x: rect.minX, y: rect.maxY)]
    }

    private static func box(_ a: CGPoint, _ b: CGPoint) -> [CGPoint] {
        [a, CGPoint(x: b.x, y: a.y), b, CGPoint(x: a.x, y: b.y)]
    }
}
