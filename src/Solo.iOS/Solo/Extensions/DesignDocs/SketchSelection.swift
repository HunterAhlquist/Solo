import CoreGraphics
import Foundation
import YSwift

// Selecting part of a sketch, and what is done with what is selected: moved, scaled, cut,
// copied, deleted, pasted. A sketch is pixels made of strokes, so a selection is pixels too —
// those the box or the lasso holds, or the shape tapped — and the strokes those pixels are
// from. Doing something to it cuts each such stroke where the selection's edge crosses it,
// and puts the selected pieces where they go. The rules are the web editor's, kept rule for
// rule (`js/sketch/selection.js`, `splitSelection` in `js/sketch/render.js`, `moveStroke` in
// `js/sketch/objects.js`), and so is what is written to the document: a sketch changed here
// has to be the same sketch in the browser.
//
// What the web keeps and this doesn't: text boxes, which the app doesn't draw, are left where
// they are. A moved or scaled piece keeps its width, as on the web: strokes are brush marks
// of so many pixels, not outlines.

/// What is selected: the page's pixels, one byte each, and the strokes they are from.
nonisolated struct SketchSelection: Equatable, Sendable {
    var mask: [UInt8]
    var ids: Set<String>
    /// The selected pixels' extent, in page pixels.
    var bounds: CGRect
}

/// The selection's rules, on a page `width` by `height`.
nonisolated enum SketchSelect {
    /// A stroke's samples, as the rasterizer walks it: a sample for each pixel along each
    /// segment, the pressure eased between the ends. The web's `samples`.
    static func samples(_ stroke: SketchOp) -> [[Double]] {
        guard let points = stroke.points else { return [] }
        var out: [[Double]] = []
        var budget = 1 << 22
        for i in points.indices where budget > 0 {
            let a = points[max(0, i - 1)], b = points[i]
            guard a.count >= 3, b.count >= 3, (a.prefix(3) + b.prefix(3)).allSatisfy(\.isFinite) else { continue }
            let steps = min(4096, max(1, Int(hypot(b[0] - a[0], b[1] - a[1]).rounded(.up))))
            var n = i == 0 ? 0 : 1
            while n <= steps, budget > 0 {
                budget -= 1
                let t = Double(n) / Double(steps)
                out.append([a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t])
                n += 1
            }
        }
        return out
    }

    /// The page as the selection reads it: each pixel's ink and the stroke it is from.
    static func ownerRaster(_ strokes: [SketchOp], page: SketchPage) -> SketchRaster {
        var raster = SketchRaster(page: page)
        raster.owners = [Int32](repeating: 0, count: raster.pixels.count)
        for (index, stroke) in strokes.enumerated() { raster.paint(stroke, frame: 0, owner: Int32(index + 1)) }
        return raster
    }

    /// Whether a point is inside a polygon, by the even-odd rule.
    static func polygonContains(_ points: [CGPoint], _ x: Double, _ y: Double) -> Bool {
        var inside = false
        var j = points.count - 1
        for i in points.indices {
            let a = points[i], b = points[j]
            if (a.y > y) != (b.y > y), x < (b.x - a.x) * (y - a.y) / (b.y - a.y) + a.x { inside.toggle() }
            j = i
        }
        return inside
    }

    /// The inked pixels inside a box or a lasso. The web's `selectPolygon`, without text boxes.
    static func polygon(_ points: [CGPoint], in raster: SketchRaster, strokes: [SketchOp]) -> SketchSelection? {
        guard points.count >= 3 else { return nil }
        let w = raster.width, h = raster.height
        var mask = [UInt8](repeating: 0, count: w * h)
        var owners = Set<Int32>()
        // Only the pixels the polygon's own extent covers can be in it.
        let xs = points.map(\.x), ys = points.map(\.y)
        let left = max(0, Int(xs.min()!.rounded(.down))), right = min(w - 1, Int(xs.max()!.rounded(.up)))
        let top = max(0, Int(ys.min()!.rounded(.down))), bottom = min(h - 1, Int(ys.max()!.rounded(.up)))
        guard left <= right, top <= bottom else { return nil }
        for y in top...bottom {
            for x in left...right where raster.pixels[y * w + x] != 0 {
                if polygonContains(points, Double(x) + 0.5, Double(y) + 0.5) {
                    mask[y * w + x] = 1
                    owners.insert(raster.owners[y * w + x])
                }
            }
        }
        return selection(mask: mask, owners: owners, width: w, strokes: strokes)
    }

    /// The shape under a tap: the inked pixels joined to the one tapped, corners included —
    /// or to an inked pixel within two of it, for a tap that just misses a fine line. The
    /// web's `connectedRegion`.
    static func connected(at point: CGPoint, in raster: SketchRaster, strokes: [SketchOp]) -> SketchSelection? {
        let w = raster.width, h = raster.height
        let px = Int((point.x + 0.5).rounded(.down)), py = Int((point.y + 0.5).rounded(.down))
        func inked(_ x: Int, _ y: Int) -> Bool { x >= 0 && y >= 0 && x < w && y < h && raster.pixels[y * w + x] != 0 }
        var start: Int?
        if inked(px, py) {
            start = py * w + px
        } else {
            outer: for dy in -2...2 {
                for dx in -2...2 where inked(px + dx, py + dy) {
                    start = (py + dy) * w + px + dx
                    break outer
                }
            }
        }
        guard let start else { return nil }
        var mask = [UInt8](repeating: 0, count: w * h)
        var owners = Set<Int32>()
        var queue = [start]
        mask[start] = 1
        var read = 0
        while read < queue.count {
            let p = queue[read]
            read += 1
            owners.insert(raster.owners[p])
            let x = p % w, y = p / w
            for (dx, dy) in [(-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (1, -1), (-1, 1), (1, 1)] where inked(x + dx, y + dy) {
                let next = (y + dy) * w + x + dx
                if mask[next] == 0 {
                    mask[next] = 1
                    queue.append(next)
                }
            }
        }
        return selection(mask: mask, owners: owners, width: w, strokes: strokes)
    }

    /// Whole strokes, by id: what something just moved, scaled or pasted is.
    static func strokes(_ ids: Set<String>, in raster: SketchRaster, strokes: [SketchOp]) -> SketchSelection? {
        let owned = Set(strokes.enumerated().filter { ids.contains($0.element.id) }.map { Int32($0.offset + 1) })
        guard !owned.isEmpty else { return nil }
        var mask = [UInt8](repeating: 0, count: raster.pixels.count)
        for i in mask.indices where raster.pixels[i] != 0 && owned.contains(raster.owners[i]) { mask[i] = 1 }
        return selection(mask: mask, owners: owned, width: raster.width, strokes: strokes)
    }

    private static func selection(mask: [UInt8], owners: Set<Int32>, width: Int, strokes: [SketchOp]) -> SketchSelection? {
        guard let bounds = bounds(mask, width: width) else { return nil }
        let ids = Set(owners.compactMap { $0 > 0 && Int($0) <= strokes.count ? strokes[Int($0) - 1].id : nil })
        return SketchSelection(mask: mask, ids: ids, bounds: bounds)
    }

    /// The selected pixels' extent, each pixel a whole unit. The web's `selectionBounds`.
    static func bounds(_ mask: [UInt8], width: Int) -> CGRect? {
        var left = Int.max, top = Int.max, right = Int.min, bottom = Int.min
        for i in mask.indices where mask[i] != 0 {
            let x = i % width, y = i / width
            left = min(left, x); right = max(right, x + 1); top = min(top, y); bottom = max(bottom, y + 1)
        }
        return left == Int.max ? nil : CGRect(x: left, y: top, width: right - left, height: bottom - top)
    }

    /// A stroke cut where the selection crosses it: the pieces that stay, and the pieces that
    /// go, put through `place`. A sample is in the selection if any pixel of the mark it leaves
    /// is, its wobble allowed for. The web's `splitSelection`, with the move as a function.
    static func split(_ stroke: SketchOp, mask: [UInt8], width: Int, height: Int,
                      place: ([Double]) -> [Double]) -> (stationary: [SketchOp], moved: [SketchOp]) {
        var stationary: [SketchOp] = [], moved: [SketchOp] = []
        var segment: [[Double]] = []
        var selected: Bool?
        func finish() {
            guard !segment.isEmpty else { return }
            var piece = stroke
            piece.id = "\(stroke.id)-\(stationary.count)-\(moved.count)"
            piece.points = segment
            if selected == true { moved.append(piece) } else { stationary.append(piece) }
            segment = []
        }
        for point in samples(stroke) {
            let size = SketchRaster.pressureWidth(level: stroke.level ?? 0, pressure: point[2], pointerType: stroke.pointerType,
                                                  peak: stroke.peak)
            let radius = Int((Double(size) / 2).rounded(.up)) + 2
            let cx = Int((point[0] + 0.5).rounded(.down)), cy = Int((point[1] + 0.5).rounded(.down))
            var hit = false
            search: for oy in -radius...radius {
                for ox in -radius...radius {
                    let x = cx + ox, y = cy + oy
                    if x >= 0, y >= 0, x < width, y < height, mask[y * width + x] != 0 {
                        hit = true
                        break search
                    }
                }
            }
            if let current = selected, current != hit { finish() }
            selected = hit
            segment.append(hit ? place(point) : point)
        }
        finish()
        return (stationary, moved)
    }
}

/// What was copied, for pasting into this sketch or another.
nonisolated struct SketchClipboard: Sendable {
    var strokes: [SketchOp]
    /// The sketch it was copied from, and how many times it has been pasted since: pasted back
    /// where it came from, each copy lands a little further along, so as not to hide under the last.
    var source: UUID
    var pasted = 0
}

nonisolated extension SharedDoc {
    /// Cuts strokes into the pieces that stay and the pieces that go, as one change: each cut
    /// is kept against the stroke it came from, and the pieces that go are placed by a marker
    /// at the end of the drawing order — on top, where something moved belongs. A cut with no
    /// pieces that go takes the selected part away. The web's `moveStroke`.
    func cutSketchStrokes(_ cuts: [(id: String, stationary: [SketchOp], moved: [SketchOp])]) {
        guard !cuts.isEmpty else { return }
        let ops: YArray<SketchOp> = document.getOrCreateArray(named: "ops")
        let map: YMap<SketchCut> = document.getOrCreateMap(named: "cuts")
        document.transactSync(origin: Self.localOrigin) { transaction in
            for cut in cuts {
                let placement = UUID().uuidString.lowercased()
                map.updateValue(SketchCut(stationary: cut.stationary, moved: cut.moved, placement: placement),
                                forKey: cut.id, transaction: transaction)
                if !cut.moved.isEmpty {
                    ops.append(SketchOp(id: placement, relocates: cut.id), transaction: transaction)
                }
            }
        }
    }

    /// New strokes, as one change.
    func appendSketchOps(_ strokes: [SketchOp]) {
        guard !strokes.isEmpty else { return }
        let ops: YArray<SketchOp> = document.getOrCreateArray(named: "ops")
        document.transactSync(origin: Self.localOrigin) { transaction in
            for stroke in strokes { ops.append(stroke, transaction: transaction) }
        }
    }
}

// MARK: The sketch's side

extension SketchModel {
    private var raster: (SketchRaster, [SketchOp]) {
        let strokes = sync.shared.sketchStrokes()
        return (SketchSelect.ownerRaster(strokes, page: page), strokes)
    }

    /// Selects what a box or a lasso drawn through these points holds.
    func select(polygon points: [CGPoint]) {
        let (raster, strokes) = raster
        selection = SketchSelect.polygon(points, in: raster, strokes: strokes)
    }

    /// Selects the shape under a tap, or nothing if there is none there.
    func select(at point: CGPoint) {
        let (raster, strokes) = raster
        selection = SketchSelect.connected(at: point, in: raster, strokes: strokes)
    }

    func clearSelection() {
        selection = nil
        lifted = nil
    }

    /// Moves what is selected, by whole pixels.
    func moveSelection(dx: Int, dy: Int) {
        guard dx != 0 || dy != 0 else { return }
        transformSelection { [$0[0] + Double(dx), $0[1] + Double(dy), $0[2]] }
    }

    /// Scales what is selected about a point: the corner opposite the one dragged.
    func scaleSelection(about anchor: CGPoint, by factor: Double) {
        guard factor.isFinite, factor > 0, abs(factor - 1) > 0.001 else { return }
        transformSelection { [anchor.x + ($0[0] - anchor.x) * factor, anchor.y + ($0[1] - anchor.y) * factor, $0[2]] }
    }

    /// Cuts each selected stroke and puts the selected pieces through `place`; then what was
    /// placed is the selection, whole.
    private func transformSelection(_ place: @escaping ([Double]) -> [Double]) {
        guard sync.canWrite, let selection else { return }
        let strokes = sync.shared.sketchStrokes()
        let cuts = pieces(of: selection, in: strokes, place: place)
        guard !cuts.isEmpty else { return }
        sync.shared.cutSketchStrokes(cuts)
        recorded()
        reselect(Set(cuts.flatMap { $0.moved.map(\.id) }))
    }

    private func pieces(of selection: SketchSelection, in strokes: [SketchOp],
                        place: @escaping ([Double]) -> [Double]) -> [(id: String, stationary: [SketchOp], moved: [SketchOp])] {
        strokes.compactMap { stroke in
            // An eraser's stroke stays where it was, as on the web: it is what took ink away there.
            guard selection.ids.contains(stroke.id), stroke.tool != "eraser" else { return nil }
            let parts = SketchSelect.split(stroke, mask: selection.mask, width: page.width, height: page.height, place: place)
            return parts.moved.isEmpty ? nil : (stroke.id, parts.stationary, parts.moved)
        }
    }

    /// Selects these strokes whole, as the document now has them.
    private func reselect(_ ids: Set<String>) {
        let strokes = sync.shared.sketchStrokes()
        selection = SketchSelect.strokes(ids, in: SketchSelect.ownerRaster(strokes, page: page), strokes: strokes)
        lifted = nil
        rebuild()
    }

    /// Takes what is selected off the page.
    func deleteSelection() {
        guard sync.canWrite, let selection else { return }
        let cuts = pieces(of: selection, in: sync.shared.sketchStrokes()) { $0 }.map { ($0.id, $0.stationary, [SketchOp]()) }
        clearSelection()
        guard !cuts.isEmpty else { return }
        sync.shared.cutSketchStrokes(cuts)
        recorded()
        rebuild()
    }

    /// Keeps a copy of what is selected, to paste here or into another sketch.
    func copySelection() {
        guard let selection else { return }
        let copied = pieces(of: selection, in: sync.shared.sketchStrokes()) { $0 }.flatMap(\.moved)
        guard !copied.isEmpty else { return }
        Self.clipboard = SketchClipboard(strokes: copied, source: sketch.id)
        copies += 1
    }

    func cutSelection() {
        copySelection()
        deleteSelection()
    }

    var canPaste: Bool { sync.canWrite && Self.clipboard != nil }

    /// Puts down what was copied, as new strokes, and selects it so it can be carried where
    /// it is wanted. Back in the sketch it came from, each paste lands a little further along.
    func paste() {
        guard sync.canWrite, var clipboard = Self.clipboard else { return }
        let step = clipboard.source == sketch.id ? Double(16 * (clipboard.pasted + 1)) : 0
        clipboard.pasted += 1
        Self.clipboard = clipboard
        let strokes = clipboard.strokes.map { stroke -> SketchOp in
            var copy = stroke
            copy.id = UUID().uuidString.lowercased()
            copy.points = stroke.points?.map { $0.count >= 2 ? [$0[0] + step, $0[1] + step] + $0.dropFirst(2) : $0 }
            return copy
        }
        sync.shared.appendSketchOps(strokes)
        recorded()
        reselect(Set(strokes.map(\.id)))
    }

    /// The selected pixels alone, in their inks over nothing, cropped to the selection: what
    /// a drag carries over the page while it is under way.
    func floatingImage() -> CGImage? {
        guard let selection else { return nil }
        let raster = currentRaster
        guard selection.mask.count == raster.pixels.count else { return nil }
        let left = Int(selection.bounds.minX), top = Int(selection.bounds.minY)
        let w = Int(selection.bounds.width), h = Int(selection.bounds.height)
        guard w > 0, h > 0 else { return nil }
        let inks: [CSSColor] = [colors.ink, CSSColor("#b52c32")!, CSSColor("#2164b4")!, CSSColor("#23763e")!, CSSColor("#8043ad")!]
        var bytes = [UInt8](repeating: 0, count: w * h * 4)
        for y in 0..<h {
            for x in 0..<w {
                let i = (top + y) * raster.width + left + x
                let ink = Int(raster.pixels[i])
                guard selection.mask[i] != 0, ink > 0 else { continue }
                let color = inks[min(ink, 5) - 1]
                let at = (y * w + x) * 4
                bytes[at] = UInt8(color.red * 255); bytes[at + 1] = UInt8(color.green * 255)
                bytes[at + 2] = UInt8(color.blue * 255); bytes[at + 3] = 255
            }
        }
        guard let provider = CGDataProvider(data: Data(bytes) as CFData) else { return nil }
        return CGImage(width: w, height: h, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: w * 4,
                       space: CGColorSpace(name: CGColorSpace.sRGB)!,
                       bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue),
                       provider: provider, decode: nil, shouldInterpolate: false, intent: .defaultIntent)
    }
}
