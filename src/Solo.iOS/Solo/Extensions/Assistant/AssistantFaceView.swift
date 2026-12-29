import Metal
import QuartzCore
import RealityKit
import SwiftUI
#if canImport(UIKit)
import UIKit
#else
import AppKit
#endif

// How the Assistant's face is drawn: by RealityKit into a small clear picture that is carried
// about the window, with a flat picture of it over that for where it lies down on its button.
//
// RealityKit's renderer by itself, and not one of its views: those are for one stage that
// stays (Stage.swift says what goes wrong otherwise), and this is taken away and put back
// each time the chat is closed and opened. The renderer has none of that to go wrong. It is
// handed a picture to draw into whenever there is one to draw.

/// Draws the face in 3D into a layer.
@MainActor private final class FaceRenderer {
    let layer = CAMetalLayer()
    private let renderer: RealityRenderer
    private let camera = PerspectiveCamera()
    /// The face's place on the stage and its size there; in it, what moves on its spring.
    private let anchor = Entity()
    /// The inner turn of the slant it is seen at: see `Slant`.
    private let slanted = Entity()
    private let guy = Entity()
    private let solid = ModelEntity()
    private let lamp = Entity()
    private var painted: Bool?
    private var shown: Int?
    /// The sharpness of the screen it is on.
    var scale: CGFloat = 2

    /// The side of the picture for a face this wide: room for it pulled aside, turned, and near the eye.
    static let side = (AssistantFace.width * 3).rounded()

    init?() {
        guard let device = MTLCreateSystemDefaultDevice(), let renderer = try? RealityRenderer() else { return nil }
        self.renderer = renderer
        layer.device = device
        layer.pixelFormat = .bgra8Unorm_srgb
        layer.colorspace = CGColorSpace(name: CGColorSpace.sRGB)
        layer.framebufferOnly = false
        layer.isOpaque = false
        layer.maximumDrawableCount = 3
        renderer.cameraSettings.colorBackground = .color(CGColor(red: 0, green: 0, blue: 0, alpha: 0))
        // Seen from where the first run's stage is seen from, so that it is as deep.
        camera.position = [0, 0, StageRig.distance]
        camera.camera.fieldOfViewInDegrees = 2 * atan(Float(Self.side / StageRig.pointsPerUnit) / (2 * StageRig.distance)) * 180 / .pi
        lamp.position = [0, 0, Guy.lampForward]
        lamp.components.set(PointLightComponent(color: .white, intensity: 0, attenuationRadius: Guy.lampReach))
        guy.addChild(solid)
        guy.addChild(lamp)
        slanted.addChild(guy)
        anchor.addChild(slanted)
        renderer.entities.append(anchor)
        renderer.entities.append(camera)
        renderer.activeCamera = camera
        renderer.lighting.intensityExponent = Stage.studioExposure
    }

    /// Has everything made that would otherwise be waited for the first time the face is out: the
    /// room it is lit by, each expression, and what the system makes of the materials when they
    /// are first drawn. A piece at a time, with the app going on in between.
    func prepare() async {
        if let studio = await Stage.studio() { renderer.lighting.resource = studio }
        for frame in Guy.sheet?.frames.indices ?? 0..<0 {
            _ = Guy.mesh(frame: frame)
            try? await Task.sleep(for: .milliseconds(30))
        }
        guard shown == nil, let sheet = Guy.sheet, let mesh = Guy.mesh(frame: Guy.frame(for: .smile, in: sheet)), let device = layer.device else { return }
        solid.model = ModelComponent(mesh: mesh, materials: [Self.material(dark: true)])
        let picture = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: layer.pixelFormat, width: 64, height: 64, mipmapped: false)
        picture.usage = [.renderTarget, .shaderRead]
        picture.storageMode = .private
        guard let texture = device.makeTexture(descriptor: picture),
              let output = try? RealityRenderer.CameraOutput(.singleProjection(colorTexture: texture)) else { return }
        try? renderer.updateAndRender(deltaTime: 0, cameraOutput: output)
    }

    /// `aside` is how far the face is from the middle of the window, in points: off to one side
    /// it is seen from its inner side a little, as it would be on a stage the size of the window.
    func draw(_ frame: AssistantFace.Frame, aside: CGPoint, dark: Bool, elapsed: Double) {
        guard let sheet = Guy.sheet else { return }
        let up = Float(1 - frame.place.flat)
        if painted != dark {
            painted = dark
            solid.model?.materials = [Self.material(dark: dark)]
            lamp.components[PointLightComponent.self]?.color = Guy.colour(dark: dark).platform
        }
        let number = Guy.frame(for: frame.pose, in: sheet)
        if shown != number, let mesh = Guy.mesh(frame: number) {
            shown = number
            if solid.model == nil {
                solid.model = ModelComponent(mesh: mesh, materials: [Self.material(dark: dark)])
            } else {
                solid.model?.mesh = mesh
            }
        }
        // As it is on the first run's stage: flat, it has no depth to speak of, its face is
        // exactly where a picture of it would be, and it lights nothing.
        let depth = max(0.02, up)
        solid.scale = [1, 1, depth]
        solid.position.z = -(solid.model?.mesh.bounds.max.z ?? 0) * depth
        lamp.components[PointLightComponent.self]?.intensity = Guy.lampIntensity * Guy.lampShare(dark: dark) * up
        let slant = Slant(SIMD2(Float(aside.x), -Float(aside.y)) / Float(StageRig.pointsPerUnit) / StageRig.distance)
        anchor.scale = slant.scale * Float(frame.place.rect.width / StageRig.pointsPerUnit) / Guy.width
        anchor.orientation = slant.outer
        slanted.orientation = slant.inner
        guy.position = frame.body.position
        guy.orientation = frame.body.facing

        let size = CGSize(width: Self.side * scale, height: Self.side * scale)
        if layer.drawableSize != size { layer.drawableSize = size }
        guard let drawable = layer.nextDrawable(),
              let output = try? RealityRenderer.CameraOutput(.singleProjection(colorTexture: drawable.texture)) else { return }
        nonisolated(unsafe) let picture = drawable
        try? renderer.updateAndRender(deltaTime: elapsed, cameraOutput: output, whenScheduled: { _ in picture.present() })
    }

    /// Lit from inside, as on the first run's stage (`Guy.stage`).
    private static func material(dark: Bool) -> PhysicallyBasedMaterial {
        Stage.material(Guy.colour(dark: dark), roughness: 0.3, glow: 0.85)
    }
}

/// What a thing off to one side of the eye looks like, for a camera that looks straight at it: each
/// point goes aside by its depth times `by`. It is exactly the picture a camera in the middle of the
/// window has of it there, which is how the web draws the face. Turning it instead would also make
/// it narrower. An entity has no slant of its own, but a turn, a stretch and a turn make one.
nonisolated struct Slant {
    var outer: simd_quatf
    var scale: SIMD3<Float>
    var inner: simd_quatf

    init(_ by: SIMD2<Float>) {
        let much = simd_length(by), long = (sqrt(much * much + 4) + much) / 2
        let toward = simd_quatf(angle: atan2(by.y, by.x), axis: [0, 0, 1])
        func lean(_ angle: Float) -> simd_quatf { simd_quatf(angle: angle, axis: [0, -1, 0]) }
        outer = toward * lean(atan2(2, much) / 2)
        scale = [long, 1, 1 / long]
        inner = lean(-atan2(2, -much) / 2) * toward.inverse
    }
}

/// The view it is all in: as large as the window, seen through, and touched by nothing.
final class AssistantFaceView: PlatformView {
    private let face: AssistantFace
    private var renderer: FaceRenderer?
    private let glow = CALayer()
    private let picture = CAShapeLayer()
    private var shownAt = CGRect.zero
    /// This frame does without a new drawing of it, the last having had one.
    private var idle = false
    private var link: CADisplayLink?
    private var last = 0.0
    private var outlines: [Int: CGPath] = [:]

    var dark = false
    /// The colour its button draws it in, which is what its picture lands as.
    var barColour = PlatformColor.white

    init(face: AssistantFace) {
        self.face = face
        super.init(frame: .zero)
        #if os(macOS)
        wantsLayer = true
        layer?.masksToBounds = false
        let root = layer
        #else
        isUserInteractionEnabled = false
        backgroundColor = .clear
        let root: CALayer? = layer
        #endif
        glow.shadowOffset = .zero
        for layer in [glow, picture] {
            layer.isHidden = true
            root?.addSublayer(layer)
        }
    }

    required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

    #if os(macOS)
    override var isFlipped: Bool { true }
    override func hitTest(_ point: NSPoint) -> NSView? { nil }
    #endif

    private var sharpness: CGFloat {
        #if os(macOS)
        window?.backingScaleFactor ?? 2
        #else
        traitCollection.displayScale
        #endif
    }

    // MARK: Frames

    /// Made ready ahead of being wanted, once: see `FaceRenderer.prepare`.
    func prepare() async {
        guard renderer == nil, let made = FaceRenderer() else { return }
        renderer = made
        made.layer.isHidden = true
        #if os(macOS)
        layer?.insertSublayer(made.layer, above: glow)
        #else
        layer.insertSublayer(made.layer, above: glow)
        #endif
        await made.prepare()
    }

    func start() {
        guard link == nil, face.isOut, window != nil else { return }
        if renderer == nil { Task { await prepare() } }
        last = CACurrentMediaTime()
        #if os(macOS)
        let link = displayLink(target: self, selector: #selector(tick))
        #else
        let link = CADisplayLink(target: self, selector: #selector(tick))
        #endif
        link.add(to: .main, forMode: .common)
        self.link = link
        tick()
    }

    func stop() {
        link?.invalidate()
        link = nil
        // At once: a layer fades out if it is let, and the picture going would show the solid face
        // still under it, as a flash of its colour on the button it has just landed on.
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        for layer in [glow, picture, renderer?.layer] { layer?.isHidden = true }
        CATransaction.commit()
    }

    @objc private func tick() {
        let now = CACurrentMediaTime()
        guard let frame = face.frame(at: now), let sheet = Guy.sheet else {
            // Out before the page it is out on has been laid out: it has a place in a moment.
            if face.isOut, Guy.sheet != nil { return }
            // Its picture is left where it landed until the button has its own back, which is
            // when this view is next told of it: put away now, there would be a frame of neither.
            link?.invalidate()
            link = nil
            return
        }
        // Hanging about it goes up and down slowly enough to be drawn for half the frames. It is
        // still put where it goes on every one: the keyboard takes that along without a warning,
        // and a face that looked for it half as often would be seen to trail behind its bubble.
        let moved = frame.place.rect != shownAt
        shownAt = frame.place.rect
        idle = frame.restful && !moved && !idle

        CATransaction.begin()
        CATransaction.setDisableActions(true)
        defer { CATransaction.commit() }
        let place = frame.place, middle = CGPoint(x: place.rect.midX, y: place.rect.midY)
        let flat = place.flat
        // Without the 3D it is the picture all the way.
        let pictured = renderer == nil ? 1 : min(max((flat - 0.86) / 0.14, 0), 1)

        if let renderer {
            let side = FaceRenderer.side
            renderer.scale = sharpness
            renderer.layer.contentsScale = sharpness
            renderer.layer.frame = CGRect(x: middle.x - side / 2, y: middle.y - side / 2, width: side, height: side)
            renderer.layer.isHidden = false
            renderer.layer.opacity = pictured >= 1 ? 0 : 1
            if !idle {
                renderer.draw(frame, aside: CGPoint(x: middle.x - bounds.midX, y: middle.y - bounds.midY), dark: dark, elapsed: now - last)
                last = now
            }
        }

        // Where its spring has it, for the two that are only drawn flat.
        let unit = place.rect.width / CGFloat(Guy.width)
        let at = CGPoint(x: middle.x + CGFloat(frame.body.position.x) * unit, y: middle.y - CGFloat(frame.body.position.y) * unit)
        // The drawing's own up is the other way. The shape is made the size and not the layer: a
        // layer's shadow is blurred by as much again as the layer is made larger.
        var size = CGAffineTransform(scaleX: unit, y: -unit)
        let outline = outline(Guy.frame(for: frame.pose, in: sheet), of: sheet).copy(using: &size)

        let light = Guy.colour(dark: dark).platform
        picture.position = at
        picture.path = outline
        picture.fillColor = Self.mix(light, barColour, by: flat).cgColor
        picture.opacity = Float(pictured)
        picture.isHidden = pictured <= 0

        // Its glow: a soft edge of its own colour, out of sight where it is a picture.
        glow.position = at
        glow.shadowPath = outline
        glow.shadowColor = light.cgColor
        glow.shadowRadius = CGFloat(Guy.width) * 0.17 * unit
        glow.shadowOpacity = Float((dark ? 0.6 : 0.5) * (1 - flat))
        glow.isHidden = false
    }

    private func outline(_ frame: Int, of sheet: AsepriteSheet) -> CGPath {
        if let kept = outlines[frame] { return kept }
        let made = Guy.outline(frame: frame, of: sheet).cgPath
        outlines[frame] = made
        return made
    }

    private static func mix(_ a: PlatformColor, _ b: PlatformColor, by share: Double) -> PlatformColor {
        func parts(_ colour: PlatformColor) -> [CGFloat] {
            let space = CGColorSpace(name: CGColorSpace.sRGB)!
            return colour.cgColor.converted(to: space, intent: .defaultIntent, options: nil)?.components ?? [1, 1, 1, 1]
        }
        let from = parts(a), to = parts(b)
        guard from.count == 4, to.count == 4 else { return b }
        let mixed = zip(from, to).map { $0 + ($1 - $0) * share }
        return PlatformColor(red: mixed[0], green: mixed[1], blue: mixed[2], alpha: mixed[3])
    }
}

/// Puts the face over the window it is in: over the bars, the page and the chat alike.
struct AssistantFaceStage: PlatformViewRepresentable {
    var face: AssistantFace
    var dark: Bool
    var barColour: Color
    /// Whether its place is a tab, and not a button in a page's bar.
    var inTabs: Bool
    /// There is an assistant, whose face may be wanted at any time.
    var ready: Bool
    @Environment(\.self) private var environment

    func makeView(context: Context) -> Host { Host(face: face) }

    func updateView(_ host: Host, context: Context) {
        host.drawing.dark = dark
        let colour = barColour.resolve(in: environment)
        host.drawing.barColour = PlatformColor(red: CGFloat(colour.red), green: CGFloat(colour.green), blue: CGFloat(colour.blue),
                                               alpha: CGFloat(colour.opacity))
        #if os(iOS)
        host.inTabs = inTabs
        #endif
        host.follow(face.isOut)
        guard ready, !host.asked else { return }
        host.asked = true
        // After whatever the app is busy with as it comes up.
        Task { [drawing = host.drawing] in
            try? await Task.sleep(for: .seconds(1))
            await drawing.prepare()
        }
    }

    #if os(macOS)
    /// A Mac's bar belongs to its window and stands above everything in it, and the face comes
    /// out of the bar. So while it is out it is in a window of its own, a clear one over this
    /// one that goes where this one goes and lets every click through.
    final class Host: NSView {
        let drawing: AssistantFaceView
        var asked = false
        private let face: AssistantFace
        private var over: NSPanel?
        private var watching: [NSObjectProtocol] = []
        /// How far over the top of the window the clear one reaches: the face rises out of the
        /// bar before it comes down, and would have its eyes cut off at the edge.
        private static let above: CGFloat = 80

        private static func room(over window: NSWindow) -> NSRect {
            var room = window.frame
            room.size.height += above
            return room
        }

        init(face: AssistantFace) {
            self.face = face
            drawing = AssistantFaceView(face: face)
            super.init(frame: .zero)
            face.wake = { [weak self] in self?.follow(true) }
        }

        required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }
        override func hitTest(_ point: NSPoint) -> NSView? { nil }

        func follow(_ isOut: Bool) {
            guard isOut, let window else { return putAway() }
            if over == nil {
                let panel = NSPanel(contentRect: Self.room(over: window), styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
                panel.isOpaque = false
                panel.backgroundColor = .clear
                panel.hasShadow = false
                panel.ignoresMouseEvents = true
                panel.isReleasedWhenClosed = false
                panel.hidesOnDeactivate = false
                panel.animationBehavior = .none
                panel.collectionBehavior = [.fullScreenAuxiliary, .ignoresCycle]
                panel.setAccessibilityElement(false)
                // At the foot of it, where it covers the window exactly and its measure is the window's.
                let room = NSView()
                panel.contentView = room
                drawing.frame = NSRect(origin: .zero, size: window.frame.size)
                drawing.autoresizingMask = .width
                room.addSubview(drawing)
                window.addChildWindow(panel, ordered: .above)
                over = panel
                let centre = NotificationCenter.default
                watching = [NSWindow.didResizeNotification, NSWindow.didMoveNotification].map {
                    centre.addObserver(forName: $0, object: window, queue: .main) { [weak panel, weak window] _ in
                        MainActor.assumeIsolated {
                            guard let window, let panel else { return }
                            panel.setFrame(Self.room(over: window), display: true)
                            panel.contentView?.subviews.first?.frame = NSRect(origin: .zero, size: window.frame.size)
                        }
                    }
                }
                // A sheet puts its window in the shade, and this one with it.
                watching += [(NSWindow.willBeginSheetNotification, 0.4), (NSWindow.didEndSheetNotification, 1)].map { name, light in
                    centre.addObserver(forName: name, object: window, queue: .main) { [weak panel] _ in
                        MainActor.assumeIsolated { panel?.animator().alphaValue = light }
                    }
                }
            }
            drawing.start()
        }

        private func putAway() {
            drawing.stop()
            watching.forEach(NotificationCenter.default.removeObserver)
            watching = []
            guard let over else { return }
            over.parent?.removeChildWindow(over)
            over.orderOut(nil)
            self.over = nil
        }

        override func viewWillMove(toWindow newWindow: NSWindow?) {
            super.viewWillMove(toWindow: newWindow)
            if newWindow !== window { putAway() }
        }
    }
    #else
    final class Host: UIView {
        let drawing: AssistantFaceView
        var asked = false
        var inTabs = false
        private weak var bar: UITabBar?

        init(face: AssistantFace) {
            drawing = AssistantFaceView(face: face)
            super.init(frame: .zero)
            face.tab = { [weak self] in
                guard let self, inTabs, let window else { return nil }
                var kept = bar
                defer { bar = kept }
                return AssistantTabIcon.rect(in: window, bar: &kept)
            }
            isUserInteractionEnabled = false
            addSubview(drawing)
            face.wake = { [weak self] in self?.drawing.start() }
        }

        required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

        func follow(_ isOut: Bool) {
            if isOut { drawing.start() } else { drawing.stop() }
        }

        override func layoutSubviews() {
            super.layoutSubviews()
            // The window's own measure, which is what the face's places are given in.
            if let window { drawing.frame = convert(window.bounds, from: window) }
        }

        override func didMoveToWindow() {
            super.didMoveToWindow()
            if window != nil { drawing.start() } else { drawing.stop() }
        }
    }
    #endif
}
