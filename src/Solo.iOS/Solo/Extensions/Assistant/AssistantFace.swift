import QuartzCore
import SwiftUI
import simd

// The Assistant's face: what expression it has, where it is, and how it gets from one place to
// another. It is the first run's (Guy.swift), and goes the way that one does: the flight is
// `OnboardingGuide.flying`, and what holds it where it is, is `PieceSpring`.
//
// It is drawn by a view of its own (AssistantFaceView.swift) and not on the first run's stage,
// which can be shown once in a run of the app and no more. This comes and goes all day.

// MARK: Expressions

/// What the face is doing, and which frame of its drawing that is just now.
nonisolated struct FaceMood {
    enum Mood { case smile, idle, thinking, talking, remembering }

    private(set) var now = Mood.smile
    /// Whether its mouth is open, while it is talking.
    var mouth = false

    private var next = 0.0
    private var shut = false, again = false
    private var thought = 0
    private var held = false
    private var prodded = 0.0
    /// How many thinking faces there are.
    var thoughts = Guy.thoughts
    /// A number from 0 up to 1, picked afresh.
    var random: () -> Double = { .random(in: 0..<1) }

    mutating func set(_ mood: Mood, at time: Double = CACurrentMediaTime()) {
        guard mood != now else { return }
        now = mood
        (mouth, shut, again) = (false, false, false)
        prodded = 0
        if mood == .idle { next = time + between(2.2, 5.6) }
        if mood == .thinking { ponder(at: time) }
    }

    mutating func grab() { held = true }
    /// It goes on looking as it did in hand for a little while.
    mutating func release(at time: Double = CACurrentMediaTime()) {
        held = false
        prodded = time + 2
    }

    /// What it looks like at a moment. Thinking, talking and remembering it does not break off
    /// for being handled.
    mutating func look(at time: Double) -> GuyPose {
        switch now {
        case .remembering: return .remembering
        case .talking: return .talk(open: mouth)
        case .thinking:
            if time >= next { ponder(at: time) }
            return .thinking(thought)
        case .smile: return held || time < prodded ? .tap : .smile
        case .idle:
            if held || time < prodded { return .tap }
            guard time >= next else { return .idle(blinking: shut) }
            if shut {
                shut = false
                // Now and then twice in a row.
                next = time + (again ? 0.17 : between(2.2, 5.6))
            } else {
                again = !again && random() < 0.2
                shut = true
                next = time + 0.13
            }
            return .idle(blinking: shut)
        }
    }

    /// Another thinking face, never the one it has: a change that shows nothing reads as a
    /// stall. For a second, and up to one more, so that it doesn't keep time.
    private mutating func ponder(at time: Double) {
        if thoughts > 1 { thought = (thought + 1 + Int(random() * Double(thoughts - 1))) % thoughts }
        next = time + 1 + random()
    }

    private func between(_ low: Double, _ high: Double) -> Double { low + random() * (high - low) }
}

extension Guy {
    nonisolated static let thoughts = 6
}

// MARK: The spring

/// The face on the spring that holds it to its place: where it is off to, which way it faces,
/// and how both are changing. In the units of the face's own drawing (`Guy.width`).
nonisolated struct FaceBody {
    private(set) var position = SIMD3<Float>.zero
    private(set) var facing = simd_quatf(ix: 0, iy: 0, iz: 0, r: 1)
    /// How far from its place a finger wants it, and nil once it is let go.
    var held: SIMD3<Float>?
    private var velocity = SIMD3<Float>.zero
    private var spin = SIMD3<Float>.zero
    private var spring = SpringBack(home: .zero, facing: simd_quatf(ix: 0, iy: 0, iz: 0, r: 1), phase: 1.3)

    /// One frame on, turned toward `tilt` and `flat` on the page. `still` leaves out the slow
    /// rise and fall it has while it is left alone.
    mutating func step(_ seconds: Double, tilt: simd_quatf, flat: Float, still: Bool) {
        // A frame after a stall is not a second of motion.
        let step = Float(min(seconds, 1.0 / 30))
        spring.clock += step
        spring.facing = tilt
        spring.held = held
        spring.drift = still ? 0 : 0.008 * (1 - flat)
        spring.rock = still ? 0 : 0.1 * (1 - flat)
        let aim = spring.aim(at: position)
        velocity += PieceSpring.push(toward: aim.position, from: position, velocity: velocity, held: held != nil) * step
        position += velocity * step
        spin += PieceSpring.twist(toward: aim.facing, from: facing, spin: spin) * step
        let speed = simd_length(spin)
        if speed > 0 { facing = (simd_quatf(angle: speed * step, axis: spin / speed) * facing).normalized }
    }

    /// Exactly at rest, as a picture has to be.
    mutating func settle(_ tilt: simd_quatf) {
        (position, velocity, spin, held, facing) = (.zero, .zero, .zero, nil, tilt)
    }
}

// MARK: Where it is

@Observable final class AssistantFace {
    /// Where it can be: a picture on its button in the bar, by the bubble, or up beside its thoughts.
    enum Spot { case button, chat, history }

    /// Whether it has left its button, which then has no face on it.
    private(set) var isOut = false
    /// The foot of the bar its button is in, in the window: what the chat hangs under.
    private(set) var barFoot: CGFloat?

    @ObservationIgnored var mood = FaceMood()
    @ObservationIgnored private(set) var body = FaceBody()
    @ObservationIgnored private(set) var spot = Spot.button
    @ObservationIgnored var calm = false

    typealias Place = OnboardingGuide.Place
    @ObservationIgnored private var flight: (from: Place, start: Double)?
    @ObservationIgnored private var landing: [CheckedContinuation<Void, Never>] = []
    @ObservationIgnored private var last = 0.0
    @ObservationIgnored private var lastPlace: Place?
    /// The views that mark its places. There is a button on every page of a stack, and only
    /// the page on top is in the window to be seen.
    @ObservationIgnored private var marks: [Spot: [WeakMark]] = [:]
    /// Where its picture on a tab is, where its place is a tab. A tab is the system's, and no view of ours is in it.
    @ObservationIgnored var tab: () -> CGRect? = { nil }
    /// The layer it is drawn on. Shells give way to one another with both there for a while, and what
    /// the one going has to say of it is no longer so.
    @ObservationIgnored private var layer: UUID?
    /// Has the view that draws it start drawing.
    @ObservationIgnored var wake: () -> Void = {}

    /// How long it takes from one place to another: as long as it does in the first run.
    static var flightSeconds: Double { 0.5 * OnboardingGuide.Flight.linger * Onboarding.pace }

    /// How long it stays on its button before it sets off, while the button's picture of it gives
    /// way to it. On a Mac it leaves in a window of its own, which isn't on screen at once.
    static let handover = Platform.isMac ? 0.07 : 0

    /// Turned toward its words, which are to its left. Remembering, it looks up from them.
    private static func tilt(at spot: Spot) -> simd_quatf {
        switch spot {
        case .button: simd_quatf(ix: 0, iy: 0, iz: 0, r: 1)
        case .chat: Stage.turn(5, -13, 5)
        case .history: Stage.turn(-6, -10, 6)
        }
    }

    // MARK: Places

    struct WeakMark { weak var view: FaceMark.Mark? }

    func add(_ mark: FaceMark.Mark, at spot: Spot) {
        marks[spot, default: []].removeAll { $0.view == nil || $0.view === mark }
        marks[spot, default: []].append(WeakMark(view: mark))
    }

    /// Where one of its places is in the window now, however it is being moved. The latest there is.
    private func rect(of spot: Spot) -> CGRect? {
        if spot == .button, let tab = tab() { return tab }
        return marks[spot]?.reversed().lazy.compactMap { $0.view?.shownRect }.first { $0.width > 0 }
    }

    private func rest(at spot: Spot) -> Place? {
        rect(of: spot).map { room in
            // The face at its own shape, in the middle of the room it is given.
            let shape = Guy.size, width = min(room.width, room.height * shape.width / shape.height)
            let height = width * shape.height / shape.width
            return Place(rect: CGRect(x: room.midX - width / 2, y: room.midY - height / 2, width: width, height: height),
                         flat: spot == .button ? 1 : 0, tilt: Self.tilt(at: spot))
        }
    }

    /// How wide it is by the bubble, which is what its picture is made to be drawn at.
    static let width: CGFloat = 68

    // MARK: Going

    /// Sends it somewhere, from wherever it is. Back when it is there, or has been sent somewhere else.
    func go(to next: Spot) async {
        let now = CACurrentMediaTime()
        let from = place(at: now)
        landed()
        spot = next
        body.held = nil
        let leaving = !isOut
        if leaving {
            guard next != .button else { return }
            body.settle(Self.tilt(at: .button))
            barFoot = rect(of: .button)?.maxY
            isOut = true
        }
        guard let from, !calm else {
            flight = nil
            if next == .button { goHome() }
            wake()
            return
        }
        flight = (from, now + (leaving ? Self.handover : 0))
        last = now
        wake()
        await withCheckedContinuation { landing.append($0) }
    }

    private func landed() {
        flight = nil
        let waiting = landing
        landing = []
        waiting.forEach { $0.resume() }
    }

    private func goHome() {
        body.settle(Self.tilt(at: .button))
        lastPlace = nil
        isOut = false
    }

    func come(on layer: UUID) { self.layer = layer }

    /// Put away with its layer, unless it has another by now.
    func leave(_ layer: UUID) {
        guard self.layer == layer else { return }
        self.layer = nil
        vanish()
    }

    /// Put away at once, with whatever window it was in.
    func vanish() {
        spot = .button
        goHome()
        landed()
    }

    private func place(at time: Double) -> Place? {
        // A place that has gone, or isn't there yet, is where it was last seen to be.
        let end = rest(at: spot)
        guard let flight else { return end ?? lastPlace }
        guard let end else { return flight.from }
        return OnboardingGuide.flying(from: flight.from, to: end, share: max(0, time - flight.start) / Self.flightSeconds)
    }

    /// What is to be drawn of it at a moment. Asked once a frame.
    struct Frame {
        var place: Place
        var pose: GuyPose
        var body: FaceBody
        /// Nothing is going on that needs every frame the screen has.
        var restful: Bool
    }

    func frame(at time: Double) -> Frame? {
        guard isOut else { return nil }
        if let flight, time - flight.start >= Self.flightSeconds {
            // Home: the picture of it on the button takes over.
            if spot == .button { goHome() }
            landed()
            if !isOut { return nil }
        }
        guard let place = place(at: time) else { return nil }
        lastPlace = place
        body.step(time - last, tilt: place.tilt, flat: Float(place.flat), still: calm)
        last = time
        // Down on the page it is exactly square to it, whatever the spring still had to say.
        if place.flat > 0.985, body.held == nil { body.settle(place.tilt) }
        return Frame(place: place, pose: mood.look(at: time), body: body, restful: flight == nil && body.held == nil)
    }

    // MARK: In hand

    /// Takes hold of it. Not on its way somewhere, when it is not to be caught.
    func grab() -> Bool {
        guard flight == nil, isOut, spot != .button else { return false }
        body.held = .zero
        mood.grab()
        Haptics.shared.play(.pickUp)
        return true
    }

    func drag(by translation: CGSize) {
        guard body.held != nil, let width = lastPlace?.rect.width, width > 0 else { return }
        let unit = width / CGFloat(Guy.width)
        body.held = PieceSpring.pull(for: SIMD2(Float(translation.width / unit), Float(-translation.height / unit)))
    }

    func release() {
        guard body.held != nil else { return }
        body.held = nil
        mood.release()
    }
}

/// Marks a place of the face's with a view that can be asked where it is: one in a bar is laid
/// out by the system, and one by the bubble moves with the keyboard and the task panel.
struct FaceMark: PlatformViewRepresentable {
    var face: AssistantFace
    var spot: AssistantFace.Spot

    func makeView(context: Context) -> Mark {
        let mark = Mark()
        face.add(mark, at: spot)
        return mark
    }

    func updateView(_ mark: Mark, context: Context) {}

    final class Mark: PlatformView {
        #if os(macOS)
        override func hitTest(_ point: NSPoint) -> NSView? { nil }

        /// In the window's own measure, from its top left corner, its bar included. Nil when it isn't to be seen.
        var shownRect: CGRect? {
            guard let window, !isHiddenOrHasHiddenAncestor else { return nil }
            let rect = convert(bounds, to: nil)
            return CGRect(x: rect.minX, y: window.frame.height - rect.maxY, width: rect.width, height: rect.height)
        }
        #else
        override init(frame: CGRect) {
            super.init(frame: frame)
            isUserInteractionEnabled = false
        }
        required init?(coder: NSCoder) { fatalError("init(coder:) has not been implemented") }

        var shownRect: CGRect? {
            guard let window, let root = window.layer.presentation(), let layer = layer.presentation() else { return nil }
            var view: UIView? = self
            while let current = view {
                if current.isHidden { return nil }
                view = current.superview
            }
            // As it is on screen now, part of the way through whatever is moving it.
            return layer.convert(layer.bounds, to: root)
        }
        #endif
    }
}
