#if os(macOS)
import AppKit
import SwiftUI

// The sketch's page on a Mac. The arithmetic of where the page sits is the iPhone's and the
// web's (`SketchView`); what moves it is a Mac's own hands. A click and drag on the page
// draws, as a mouse does on the web. Two fingers on the trackpad carry the page, a pinch
// zooms it about the pointer and a twist turns it; a wheel scrolls it, and zooms with Command
// or Control held and turns with Option. A drag that starts off the page, or with the
// secondary button anywhere, carries the page too.
//
// It is drawn in layers and not in views: AppKit's views cannot be turned and zoomed about a
// corner, and a layer can.
//
// How hard the page is pressed comes two ways. A tablet's pen — an Apple Pencil on an iPad
// used as the Mac's display (Sidecar), or a drawing tablet — says it in every event it sends.
// A Force Touch trackpad says it apart, in pressure events, from the click to a force click.

/// How hard a press is, from what AppKit says of it.
enum SketchPressure {
    /// Whether an event is a tablet's pen's. Sidecar's Pencil is one: its presses and drags
    /// come as the mouse's, marked as a tablet's, with how hard it is pressing.
    static func isPen(_ event: NSEvent) -> Bool {
        switch event.type {
        case .tabletPoint: true
        case .leftMouseDown, .leftMouseDragged, .leftMouseUp, .mouseMoved: event.subtype == .tabletPoint
        default: false
        }
    }

    /// A pen's pressure, nothing to fully pressed.
    static func pen(_ event: NSEvent) -> Double { min(max(Double(event.pressure), 0), 1) }

    /// A Force Touch trackpad's press, nothing at the click and all of it at a force click,
    /// as the web editor reads one (`js/sketch/pressure.js`). Nil for any other event.
    static func trackpad(_ event: NSEvent) -> Double? {
        guard event.type == .pressure, event.stage >= 1 else { return nil }
        return event.stage >= 2 ? 1 : min(max(Double(event.pressure), 0), 1)
    }
}

/// The page under the hand.
struct SketchCanvas: NSViewRepresentable {
    var model: SketchModel
    var image: CGImage?
    var page: SketchPage
    var canDraw: Bool
    var tool: String
    var ink: SketchInk
    var level: Int
    var peak = SketchRaster.defaultPeak
    var blast: SketchBlast?
    var pointers: [SketchPointer] = []
    var dark = false
    /// An iPhone's question; a Mac's pointer always draws.
    var fingerDraws = true
    /// The bars over the canvas: the page is fitted clear of them, and goes under them when moved.
    var bars = EdgeInsets()
    /// Counts up each time the page is asked back to where it fits.
    var fitRequest = 0
    /// The Pencil's, which a Mac has none of.
    var onPencilTap: () -> Void = {}
    /// Told when the page leaves the place it was fitted to, and when it is put back.
    var onMoved: (Bool) -> Void = { _ in }

    final class Coordinator {
        var fitRequest = 0
    }

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> SketchViewport {
        let view = SketchViewport(page: CGSize(width: page.width, height: page.height))
        view.page.model = model
        context.coordinator.fitRequest = fitRequest
        return view
    }

    func updateNSView(_ view: SketchViewport, context: Context) {
        view.setPage(CGSize(width: self.page.width, height: self.page.height))
        view.bars = NSEdgeInsets(top: bars.top, left: bars.leading, bottom: bars.bottom, right: bars.trailing)
        view.onMoved = onMoved
        let page = view.page
        page.show(image)
        let hidden = page.hidesPointer
        page.canDraw = canDraw
        page.tool = tool
        if page.hidesPointer != hidden { view.window?.invalidateCursorRects(for: view) }
        page.ink = ink
        page.level = level
        page.peak = peak
        page.play(blast)
        page.show(pointers, dark: dark)
        if context.coordinator.fitRequest != fitRequest {
            context.coordinator.fitRequest = fitRequest
            view.fit(animated: true)
        }
    }
}

final class SketchViewport: NSView, NSUserInterfaceValidations {
    let page: SketchPageLayer
    private(set) var view = SketchView()
    /// The bars over the view, as SwiftUI knows them.
    var bars = NSEdgeInsets() {
        didSet { if !NSEdgeInsetsEqual(bars, oldValue) { needsLayout = true } }
    }
    var onMoved: (Bool) -> Void = { _ in }

    /// The page is where fitting put it, and is fitted again whenever the room for it changes.
    private var fitted = true
    private var fittedIn: CGRect = .null
    private var size: CGSize = .zero
    /// A drag that is carrying the page: where it began, and where the page was then.
    private var drag: (from: CGPoint, pan: CGPoint)?
    /// Where the pointer is in the view, while it is over it. Kept as that, since the page can
    /// be moved under it without its moving.
    private var hoverSpot: CGPoint? {
        didSet { placeHover() }
    }

    /// How far in this page may go on this screen.
    private var mostZoom: CGFloat {
        SketchView.most(for: page.size, screenScale: window?.backingScaleFactor ?? 2)
    }

    init(page size: CGSize) {
        page = SketchPageLayer(size: size)
        super.init(frame: .zero)
        // The view's own layer, made here so that it counts down from the top as the page's
        // arithmetic does: AppKit's count up from the bottom.
        let root = CALayer()
        root.isGeometryFlipped = true
        root.masksToBounds = true
        layer = root
        wantsLayer = true
        root.addSublayer(page.layer)
        setAccessibilityElement(true)
        setAccessibilityRole(.image)
        setAccessibilityLabel("Sketch page")
        // The trackpad's pressure from the click on, in one stage: no force click to set off
        // Look Up mid-stroke, and nothing to feel but the click.
        pressureConfiguration = NSPressureConfiguration(pressureBehavior: .primaryGeneric)
        #if DEBUG || PERF
        // A pointer held over the page, for a window that isn't under the real one: "x,y" in the page's pixels.
        if let held = ProcessInfo.processInfo.environment["SOLO_SKETCH_HOVER"]?.split(separator: ",").compactMap({ Double($0) }),
           held.count == 2 {
            page.hover = CGPoint(x: held[0], y: held[1])
        }
        #endif
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    override var isFlipped: Bool { true }
    override var acceptsFirstResponder: Bool { true }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        // Undo and Redo in the Edit menu, and their keys, come to whoever has the keyboard.
        window?.makeFirstResponder(self)
        page.scale = window?.backingScaleFactor ?? 2
    }

    /// Over the page the pen's own cursor is the pointer, and the system's is put away: a
    /// circle the size of the mark, as a paint program has it. The rectangle is the one the
    /// page fits in as it is turned, which is a little more than the page when it is.
    override func resetCursorRects() {
        guard page.hidesPointer else { return }
        let corners = [CGPoint.zero, CGPoint(x: page.size.width, y: 0), CGPoint(x: 0, y: page.size.height),
                       CGPoint(x: page.size.width, y: page.size.height)].map(view.viewPoint)
        let xs = corners.map(\.x), ys = corners.map(\.y)
        let over = CGRect(x: xs.min() ?? 0, y: ys.min() ?? 0, width: (xs.max() ?? 0) - (xs.min() ?? 0),
                          height: (ys.max() ?? 0) - (ys.min() ?? 0)).intersection(bounds)
        if !over.isEmpty { addCursorRect(over, cursor: Self.noPointer) }
    }

    /// A pointer with nothing in it.
    private static let noPointer = NSCursor(image: NSImage(size: NSSize(width: 16, height: 16)), hotSpot: NSPoint(x: 8, y: 8))

    /// The pointer is followed wherever it goes over the view, for the pen's cursor, whether or
    /// not the window is the one being typed in.
    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        trackingAreas.forEach(removeTrackingArea)
        addTrackingArea(NSTrackingArea(rect: .zero, options: [.mouseMoved, .mouseEnteredAndExited, .activeAlways, .inVisibleRect],
                                       owner: self))
    }

    override func mouseEntered(with event: NSEvent) { hoverSpot = spot(event) }
    override func mouseMoved(with event: NSEvent) { hoverSpot = spot(event) }
    override func mouseExited(with event: NSEvent) { hoverSpot = nil }

    private func placeHover() {
        page.hover = hoverSpot.map(view.pagePoint)
    }

    // MARK: Where the page is

    /// The paper changed size or turned: lay the new page out and fit it afresh.
    func setPage(_ size: CGSize) {
        guard page.size != size else { return }
        page.size = size
        fitted = true
        fittedIn = .null
        onMoved(false)
        needsLayout = true
    }

    /// The room the page is fitted into: clear of the bars, with a little air around it.
    private var room: CGRect {
        let clear = CGRect(x: bounds.minX + bars.left, y: bounds.minY + bars.top,
                           width: bounds.width - bars.left - bars.right, height: bounds.height - bars.top - bars.bottom)
        let air = min(16, clear.width / 4, clear.height / 4)
        return clear.insetBy(dx: air, dy: air)
    }

    override func layout() {
        super.layout()
        guard bounds.width > 0, bounds.height > 0 else { return }
        if fitted {
            refit()
        } else if size != bounds.size, size != .zero {
            // The view changed shape under a page that had been moved: what was in its middle stays there.
            let before = CGPoint(x: size.width / 2, y: size.height / 2)
            view = view.anchored(at: before, movedTo: CGPoint(x: bounds.midX, y: bounds.midY))
            place()
        }
        size = bounds.size
    }

    private func refit() {
        let room = room
        guard room.width > 0, room.height > 0, room != fittedIn else { return }
        fittedIn = room
        view = .fitting(page: page.size, in: room)
        place()
    }

    /// Puts the page back where it fits, upright.
    func fit(animated: Bool) {
        let room = room
        guard room.width > 0, room.height > 0 else { return }
        fitted = true
        fittedIn = room
        view = .fitting(page: page.size, in: room)
        place(animated: animated && !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion)
        onMoved(false)
    }

    /// A hand moved the page.
    private func move(to next: SketchView) {
        view = next
        place()
        if fitted {
            fitted = false
            onMoved(true)
        }
    }

    private func place(animated: Bool = false) {
        CATransaction.begin()
        if animated {
            CATransaction.setAnimationDuration(0.35)
            CATransaction.setAnimationTimingFunction(CAMediaTimingFunction(name: .easeOut))
        } else {
            CATransaction.setDisableActions(true)
        }
        page.layer.position = view.pan
        page.layer.setAffineTransform(CGAffineTransform(rotationAngle: view.angle).scaledBy(x: view.zoom, y: view.zoom))
        page.viewChanged(zoom: view.zoom, angle: view.angle)
        CATransaction.commit()
        if hoverSpot != nil { placeHover() }
        // Where the pointer is put away moves with the page.
        window?.invalidateCursorRects(for: self)
    }

    // MARK: The pointer

    private func spot(_ event: NSEvent) -> CGPoint { convert(event.locationInWindow, from: nil) }

    override func mouseDown(with event: NSEvent) {
        if SketchPressure.isPen(event) { PressurePresence.seen() }
        window?.makeFirstResponder(self)
        let at = spot(event), onPage = view.pagePoint(at)
        hoverSpot = at
        if page.canDraw, page.contains(onPage) {
            page.begin(at: onPage, event: event)
        } else {
            drag = (at, view.pan)
        }
    }

    override func mouseDragged(with event: NSEvent) {
        let at = spot(event)
        // No movement is reported while a button is down: this is where the pointer is.
        hoverSpot = at
        if page.isDrawing {
            page.extend(to: view.pagePoint(at), event: event)
        } else {
            carry(to: at)
        }
    }

    /// A Force Touch trackpad pressed harder or softer while a stroke is being drawn.
    override func pressureChange(with event: NSEvent) {
        guard let pressure = SketchPressure.trackpad(event) else { return }
        page.press(pressure)
    }

    /// A tablet's own events, which some send between the drags they also send.
    // A pen coming near the page is the Mac's only word that there is one (`PressurePresence`).
    override func tabletProximity(with event: NSEvent) {
        if event.isEnteringProximity { PressurePresence.seen() }
    }

    override func tabletPoint(with event: NSEvent) {
        guard page.isDrawing else { return }
        page.extend(to: view.pagePoint(spot(event)), event: event)
    }

    override func mouseUp(with event: NSEvent) {
        if page.isDrawing { page.finish() }
        drag = nil
    }

    // The secondary button, or a wheel pressed: the page is carried from anywhere, on it or off.
    override func rightMouseDown(with event: NSEvent) { drag = (spot(event), view.pan) }
    override func rightMouseDragged(with event: NSEvent) { carry(to: spot(event)) }
    override func rightMouseUp(with event: NSEvent) { drag = nil }
    override func otherMouseDown(with event: NSEvent) { drag = (spot(event), view.pan) }
    override func otherMouseDragged(with event: NSEvent) { carry(to: spot(event)) }
    override func otherMouseUp(with event: NSEvent) { drag = nil }

    private func carry(to at: CGPoint) {
        guard let drag else { return }
        var next = view
        next.pan = CGPoint(x: drag.pan.x + at.x - drag.from.x, y: drag.pan.y + at.y - drag.from.y)
        move(to: next)
    }

    /// Two fingers on the trackpad, or a wheel: the page moves; with Command or Control held
    /// it zooms about the pointer, and with Option it turns about it.
    override func scrollWheel(with event: NSEvent) {
        // A wheel counts in lines, a trackpad in points.
        let unit: CGFloat = event.hasPreciseScrollingDeltas ? 1 : 10
        let by = CGPoint(x: event.scrollingDeltaX * unit, y: event.scrollingDeltaY * unit), at = spot(event)
        let keys = event.modifierFlags
        if keys.contains(.command) || keys.contains(.control) {
            move(to: view.anchored(at: at, zoom: view.zoom * exp(by.y * 0.005), most: mostZoom))
        } else if keys.contains(.option) {
            move(to: view.anchored(at: at, angle: view.angle - by.y * 0.15 * .pi / 180))
        } else {
            var next = view
            next.pan = CGPoint(x: view.pan.x + by.x, y: view.pan.y + by.y)
            move(to: next)
        }
    }

    override func magnify(with event: NSEvent) {
        move(to: view.anchored(at: spot(event), zoom: view.zoom * (1 + event.magnification), most: mostZoom))
    }

    override func rotate(with event: NSEvent) {
        // AppKit counts a turn anticlockwise, in degrees; the page's angle runs clockwise.
        move(to: view.anchored(at: spot(event), angle: view.angle - CGFloat(event.rotation) * .pi / 180))
    }

    /// A double tap with two fingers, which in other apps zooms to fit.
    override func smartMagnify(with event: NSEvent) {
        fit(animated: true)
    }

    // MARK: Undo and Redo

    @objc func undo(_ sender: Any?) { page.model?.undo() }
    @objc func redo(_ sender: Any?) { page.model?.redo() }

    func validateUserInterfaceItem(_ item: NSValidatedUserInterfaceItem) -> Bool {
        switch item.action {
        case #selector(undo(_:)): page.model?.canUndo ?? false
        case #selector(redo(_:)): page.model?.canRedo ?? false
        default: true
        }
    }
}

/// The page itself: the picture of it, everyone else's pens over it, and the stroke being drawn.
final class SketchPageLayer {
    let layer = CALayer()
    weak var model: SketchModel? {
        didSet { selectionTool.model = model }
    }
    let selectionTool = SketchSelectionTool()
    /// The box or the lasso: a press selects and carries what is selected, and draws nothing.
    var selecting: Bool { tool == "select" || tool == "lasso" }
    /// Whether the pen's cursor stands in for the system's pointer over the page. The select
    /// tools have no cursor of their own, so they keep the pointer.
    var hidesPointer: Bool { canDraw && !selecting }
    /// A press of the select tools is under way, and where it last was.
    private var choosing = false
    private var chosenAt = CGPoint.zero
    var canDraw = false {
        didSet { if canDraw != oldValue { showCursor() } }
    }
    var tool = "pen" {
        didSet {
            guard tool != oldValue else { return }
            selectionTool.kind = tool
            selectionTool.isActive = selecting
            showCursor()
        }
    }
    var ink: SketchInk = .theme
    var level = 1 {
        didSet { if level != oldValue { showCursor() } }
    }
    /// How wide a full press goes (`SketchOp.peak`).
    var peak = SketchRaster.defaultPeak
    /// Where the pointer is on the page, while it is over the view.
    var hover: CGPoint? {
        didSet { showCursor() }
    }
    /// The screen's pixels to a point, for the pens' initials to be drawn sharp at.
    var scale: CGFloat = 2

    private let cursor = SketchBrushCursor()
    private var active: SketchOp?
    var isDrawing: Bool { active != nil || choosing }
    private var blastLayer: CALayer?
    private var playing: UUID?
    private var markers: [UInt64: SketchPointerLayer] = [:]
    private var zoom: CGFloat = 1
    private var angle: CGFloat = 0

    init(size: CGSize) {
        // The page is placed by its corner, and turned and zoomed about it.
        layer.anchorPoint = .zero
        layer.bounds = CGRect(origin: .zero, size: size)
        // Pixels stay pixels however far in the page is zoomed.
        layer.magnificationFilter = .nearest
        layer.minificationFilter = .trilinear
        layer.shadowColor = NSColor.black.cgColor
        layer.shadowOpacity = 0.18
        layer.shadowRadius = 10
        layer.shadowOffset = CGSize(width: 0, height: 2)
        // Said outright, so that the shadow is not worked out from the page itself (`ZoomLimit`).
        layer.shadowPath = CGPath(rect: layer.bounds, transform: nil)
        layer.addSublayer(selectionTool.layer)
        layer.addSublayer(cursor.layer)
    }

    var size: CGSize {
        get { layer.bounds.size }
        set {
            CATransaction.begin()
            CATransaction.setDisableActions(true)
            layer.bounds = CGRect(origin: .zero, size: newValue)
            layer.shadowPath = CGPath(rect: layer.bounds, transform: nil)
            blastLayer?.frame = layer.bounds
            CATransaction.commit()
        }
    }

    func contains(_ point: CGPoint) -> Bool { layer.bounds.contains(point) }

    func show(_ image: CGImage?) {
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        layer.contents = image
        CATransaction.commit()
    }

    /// Draws everyone else's pens where they are on the page.
    func show(_ pointers: [SketchPointer], dark: Bool) {
        var shown = Set<UInt64>()
        for entry in pointers {
            let spot = CGPoint(x: entry.pointer.x, y: entry.pointer.y)
            let color = PresenceColor.color(entry.user.color, dark: dark)
            let marker = markers[entry.client] ?? SketchPointerLayer(scale: scale)
            marker.show(entry, color: color, zoom: zoom, angle: angle)
            if marker.layer.superlayer == nil {
                CATransaction.begin()
                CATransaction.setDisableActions(true)
                marker.layer.position = spot
                layer.addSublayer(marker.layer)
                CATransaction.commit()
                markers[entry.client] = marker
            } else if marker.layer.position != spot {
                // A short glide between the places it is heard from, as the web draws it.
                CATransaction.begin()
                CATransaction.setAnimationDuration(0.08)
                marker.layer.position = spot
                CATransaction.commit()
            }
            shown.insert(entry.client)
        }
        for (client, marker) in markers where !shown.contains(client) {
            marker.layer.removeFromSuperlayer()
            markers[client] = nil
        }
    }

    /// Cursors keep their size on screen, and stay upright, however the page is zoomed and turned.
    func viewChanged(zoom: CGFloat, angle: CGFloat) {
        guard zoom != self.zoom || angle != self.angle else { return }
        self.zoom = zoom
        self.angle = angle
        markers.values.forEach { $0.viewChanged(zoom: zoom, angle: angle) }
        cursor.viewChanged(zoom: zoom)
        selectionTool.viewChanged(zoom: zoom)
    }

    /// Puts this pen's own cursor where it is: on the stroke in hand, as wide as a tablet's pen
    /// is being pressed; else where the pointer is over the page, as wide as the mouse draws.
    private func showCursor() {
        guard canDraw, !selecting else { return cursor.hide() }
        if let active, let last = active.points?.last, last.count >= 2 {
            cursor.show(at: CGPoint(x: last[0], y: last[1]),
                        size: SketchRaster.pressureWidth(level: active.level ?? level, pressure: last.count > 2 ? last[2] : 0,
                                                         pointerType: active.pointerType, peak: active.peak))
        } else if let hover, contains(hover) {
            cursor.show(at: hover, size: SketchRaster.pressureWidth(level: level, pressure: 0, pointerType: "mouse"))
        } else {
            cursor.hide()
        }
    }

    /// Plays the explosion over the page — stretched to it, as on the web, and so zoomed and
    /// moved with it — or takes it away once it is over.
    func play(_ blast: SketchBlast?) {
        guard blast?.token != playing else { return }
        playing = blast?.token
        blastLayer?.removeFromSuperlayer()
        blastLayer = nil
        guard let blast else { return }
        abandon()
        let frames = blast.frames.compactMap(\.bitmap)
        guard !frames.isEmpty else { return }
        let over = CALayer()
        over.frame = layer.bounds
        over.contentsGravity = .resize
        over.magnificationFilter = .nearest
        // One frame after another, each held for its share of the time, and nothing left behind.
        let animation = CAKeyframeAnimation(keyPath: "contents")
        animation.values = frames
        animation.calculationMode = .discrete
        animation.duration = blast.duration
        layer.addSublayer(over)
        over.add(animation, forKey: "blast")
        blastLayer = over
    }

    /// How hard the trackpad is pressed, as it last said. It says so only when that changes.
    private var trackpadPressure: Double = 0

    /// Where the pointer is as a point of a stroke: page pixels, and how hard it is pressed —
    /// a tablet's pen in the event itself, a Force Touch trackpad as it last said. A mouse
    /// has no pressure, so it draws the chosen width.
    private func point(_ at: CGPoint, _ event: NSEvent) -> [Double] {
        let pressure = SketchPressure.isPen(event) ? SketchPressure.pen(event)
            : active?.pointerType == "trackpad" ? trackpadPressure : 0
        return [Double(at.x), Double(at.y), pressure]
    }

    /// A press starts a stroke.
    func begin(at point: CGPoint, event: NSEvent) {
        if selecting {
            guard canDraw, !choosing else { return }
            choosing = true
            chosenAt = point
            selectionTool.began(at: point)
            return
        }
        guard canDraw, active == nil, let model else { return }
        trackpadPressure = 0
        active = SketchOp(id: UUID().uuidString.lowercased(), tool: tool, ink: ink.rawValue, level: level,
                          seed: Int.random(in: 0..<2_147_483_647), pointerType: SketchPressure.isPen(event) ? "pen" : "mouse",
                          peak: peak, points: [self.point(point, event)])
        model.sync.report(editing: true)
        if let active { model.preview(active) }
        showCursor()
    }

    /// The stroke follows the pointer.
    func extend(to point: CGPoint, event: NSEvent) {
        if choosing {
            chosenAt = point
            selectionTool.moved(to: point)
            return
        }
        guard active != nil, let model else { return }
        // A pen whose first press didn't say it was one has said so now.
        if SketchPressure.isPen(event), active?.pointerType != "pen" { active?.pointerType = "pen" }
        // Worked out before the append: it reads the stroke, which the append is writing.
        let sample = self.point(point, event)
        active?.points?.append(sample)
        if let active { model.preview(active) }
        showCursor()
    }

    /// The trackpad pressed harder or softer: the stroke is a trackpad's from here, and widens
    /// where it is. Nothing to a pen's, which says its own, nor to a mouse's that says no more
    /// than the click — as the web editor has it, which is how it tells a trackpad from a mouse.
    func press(_ pressure: Double) {
        guard let stroke = active, let last = stroke.points?.last, last.count >= 2, let model,
              stroke.pointerType == "mouse" || stroke.pointerType == "trackpad" else { return }
        if stroke.pointerType == "mouse", pressure == 0 { return }
        trackpadPressure = pressure
        active?.pointerType = "trackpad"
        active?.points?.append([last[0], last[1], pressure])
        if let active { model.preview(active) }
        showCursor()
    }

    /// The button came up: the stroke is on the page.
    func finish() {
        if choosing {
            choosing = false
            selectionTool.ended(at: chosenAt)
            return
        }
        guard let stroke = active, let model else { return }
        active = nil
        model.commit(stroke)
        model.sync.report(editing: false)
        showCursor()
    }

    /// The stroke was not one after all.
    func abandon() {
        if choosing {
            choosing = false
            selectionTool.ended(at: nil)
            return
        }
        guard active != nil else { return }
        active = nil
        model?.discardPreview()
        model?.sync.report(editing: false)
        showCursor()
    }
}

/// Someone else's pen: an arrow with their initials in its tail, in their colour, and a ring
/// the size of the mark their pen or eraser would leave.
final class SketchPointerLayer {
    let layer = CALayer()
    private let ring = CAShapeLayer()
    private let arrow = CAShapeLayer()
    private let label = CATextLayer()
    private let cursor = CALayer()
    private var width: CGFloat = 1

    // The web's cursor: a 36 by 40 shape whose tip is at (2, 2) and whose tail is a circle about (23, 27).
    private static let tip = CGPoint(x: 2, y: 2)
    private static let middle = CGPoint(x: 23, y: 27)
    private static let radius: CGFloat = 11

    init(scale: CGFloat) {
        ring.fillColor = NSColor.clear.cgColor
        layer.addSublayer(ring)

        cursor.bounds = CGRect(x: 0, y: 0, width: 36, height: 40)
        arrow.path = Self.outline()
        arrow.strokeColor = NSColor.white.withAlphaComponent(0.9).cgColor
        arrow.lineWidth = 1
        arrow.lineJoin = .round
        cursor.addSublayer(arrow)
        label.frame = CGRect(x: Self.middle.x - Self.radius, y: Self.middle.y - 6, width: Self.radius * 2, height: 12)
        label.font = NSFont.systemFont(ofSize: 9, weight: .bold)
        label.fontSize = 9
        label.foregroundColor = NSColor.white.cgColor
        label.alignmentMode = .center
        // The arrow is drawn larger than it is as the page is zoomed out: sharp at twice over.
        label.contentsScale = scale * 2
        cursor.addSublayer(label)
        // Scaled about its tip, which is the point it marks.
        cursor.anchorPoint = CGPoint(x: Self.tip.x / 36, y: Self.tip.y / 40)
        cursor.position = .zero
        layer.addSublayer(cursor)
    }

    /// The arrow's two edges leave its tip and meet the circle where they touch it.
    private static func outline() -> CGPath {
        let vx = tip.x - middle.x, vy = tip.y - middle.y
        let distance = vx * vx + vy * vy
        let along = radius * radius / distance, across = radius * sqrt(distance - radius * radius) / distance
        let first = CGPoint(x: middle.x + along * vx - across * vy, y: middle.y + along * vy + across * vx)
        let second = CGPoint(x: middle.x + along * vx + across * vy, y: middle.y + along * vy - across * vx)
        let path = CGMutablePath()
        path.move(to: tip)
        path.addLine(to: first)
        let start = atan2(first.y - middle.y, first.x - middle.x), end = atan2(second.y - middle.y, second.x - middle.x)
        // The long way round, away from the tip.
        path.addArc(center: middle, radius: radius, startAngle: start, endAngle: end, clockwise: true)
        path.closeSubpath()
        return path
    }

    func show(_ entry: SketchPointer, color: PlatformColor, zoom: CGFloat, angle: CGFloat) {
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        arrow.fillColor = color.cgColor
        ring.strokeColor = color.cgColor
        label.string = entry.user.initials
        ring.isHidden = !["pen", "eraser"].contains(entry.pointer.tool)
        CATransaction.commit()
        width = max(CGFloat(entry.pointer.width), 1)
        viewChanged(zoom: zoom, angle: angle)
    }

    /// Undoes the page's zoom and turn for the arrow, about its tip, so that it reads the same
    /// wherever the page has been taken; the ring is on the page, and goes with it.
    func viewChanged(zoom: CGFloat, angle: CGFloat) {
        let scale = 1 / max(zoom, 0.01)
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        cursor.setAffineTransform(CGAffineTransform(rotationAngle: -angle).scaledBy(x: scale, y: scale))
        ring.lineWidth = scale
        ring.path = CGPath(ellipseIn: CGRect(x: -width / 2, y: -width / 2, width: width, height: width), transform: nil)
        CATransaction.commit()
    }
}
#endif
