import SwiftUI

// How wide the pen and the eraser draw, as one control. Where something can press — an Apple
// Pencil, a drawing tablet, a Force Touch trackpad — it is two ends of one range: the width at
// the lightest press and the width a full press reaches, shown in the bar as the range in
// pixels beside a stroke drawn thin to thick, and opening on the range to drag and the stroke
// at its size. Where nothing can, a range is a setting with nothing to set it for, and the
// control is the menu of widths it always was.

/// Whether this device has something that presses, as far as the app can tell: there is no
/// asking whether a Pencil is paired or what the trackpad is. An iPad offers "Only Draw with
/// Apple Pencil" once one has been, and the first stroke or hover a pen ever makes is noted —
/// on a Mac, Sidecar's Pencil or a drawing tablet. So is the first press of a Force Touch
/// trackpad, anywhere in the app: no other trackpad or mouse sends a pressure event.
enum PressurePresence {
    // Named for the Pencil it began with; kept, so that a device that has said so already
    // isn't asked again.
    static let key = "sketch.pencilSeen"

    static func seen() {
        guard !UserDefaults.standard.bool(forKey: key) else { return }
        UserDefaults.standard.set(true, forKey: key)
    }

    #if os(macOS)
    nonisolated(unsafe) private static var monitor: Any?

    /// From launch, so that a trackpad pressed anywhere — a click in the sidebar — has said so
    /// before a sketch is opened, and the width control is already the range when it is.
    static func watchTrackpad() {
        guard monitor == nil, !UserDefaults.standard.bool(forKey: key) else { return }
        monitor = NSEvent.addLocalMonitorForEvents(matching: .pressure) { event in
            if event.stage >= 1 {
                seen()
                if let monitor { NSEvent.removeMonitor(monitor) }
                monitor = nil
            }
            return event
        }
    }
    #endif
}

/// The bar's button, and the range it opens on.
struct BrushWidthControl: View {
    @Environment(\.theme) private var theme
    /// The light end, as a level of `SketchRaster.widths`.
    @Binding var level: Int
    /// The firm end, in pixels: one of `SketchRaster.peaks`, never under the light end.
    @Binding var peak: Int
    var ink: Color
    @State private var open = false
    @AppStorage(PressurePresence.key) private var pressureSeen = false

    private var pressing: Bool {
        #if os(iOS)
        pressureSeen || UIPencilInteraction.prefersPencilOnlyDrawing
        #else
        pressureSeen
        #endif
    }

    private var light: Int { SketchRaster.widths[min(max(level, 0), 4)] }
    private var firm: Int { max(light, SketchRaster.peak(peak)) }

    static func label(light: Int, firm: Int) -> String { light == firm ? "\(light) px" : "\(light)–\(firm) px" }

    var body: some View {
        if pressing { range } else { widths }
    }

    private var widths: some View {
        RowMenu {
            Picker("Width", selection: $level) {
                ForEach(0..<5, id: \.self) { Text("\(SketchRaster.widths[$0]) px").tag($0) }
            }
            .listedInMenu()
        } label: {
            Label("\(light) px", systemImage: "lineweight")
                .font(.subheadline.weight(.medium))
        }
        .menuToggles()
    }

    private var range: some View {
        Button { open.toggle() } label: {
            HStack(spacing: 6) {
                // Drawn to fit: at three quarters a 24-pixel end would be a blob, not a stroke.
                BrushTaper(light: light, firm: firm, ink: theme.textPrimary, scale: min(0.75, 12 / CGFloat(firm)))
                    .frame(width: 22, height: 18)
                // As wide as the widest label, so the bar doesn't change size under the finger.
                ZStack(alignment: .leading) {
                    Text(Self.label(light: 8, firm: 24)).hidden()
                    Text(Self.label(light: light, firm: firm))
                }
                .font(.subheadline.weight(.medium))
                .monospacedDigit()
            }
            .foregroundStyle(theme.primary)
            .contentShape(.rect)
        }
        .buttonStyle(.plain)
        .accessibilityLabel("Width")
        .accessibilityValue(light == firm ? "\(light) pixels" : "\(light) to \(firm) pixels with pressure")
        .popover(isPresented: $open, arrowEdge: .bottom) {
            BrushWidthRange(level: $level, peak: $peak, ink: ink)
                .padding(20)
                .frame(width: 340)
                .presentationCompactAdaptation(.popover)
        }
    }
}

/// The range: a stroke drawn thin to thick at its size, and a track with an end for each.
struct BrushWidthRange: View {
    @Environment(\.theme) private var theme
    @Binding var level: Int
    @Binding var peak: Int
    var ink: Color

    private var light: Int { SketchRaster.widths[min(max(level, 0), 4)] }
    private var firm: Int { max(light, SketchRaster.peak(peak)) }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .firstTextBaseline) {
                Text("Width").font(.headline)
                Spacer()
                Text(BrushWidthControl.label(light: light, firm: firm))
                    .font(.subheadline.weight(.medium)).monospacedDigit()
                    .foregroundStyle(theme.textSecondary)
            }
            BrushTaper(light: light, firm: firm, ink: ink, scale: 2)
                .frame(height: 52)
                .frame(maxWidth: .infinity)
                .animation(.snappy(duration: 0.2), value: light)
                .animation(.snappy(duration: 0.2), value: firm)
                .accessibilityHidden(true)
            BrushRangeTrack(low: Binding(get: { min(max(level, 0), 4) }, set: { level = $0 }),
                            high: Binding(get: { SketchRaster.peaks.firstIndex(of: firm) ?? 4 },
                                          set: { peak = SketchRaster.peaks[$0] }))
            HStack {
                Label("Light press", systemImage: "applepencil.tip")
                Spacer()
                HStack(spacing: 4) {
                    Text("Firm press")
                    Image(systemName: "applepencil.tip").fontWeight(.heavy)
                }
            }
            .labelStyle(.titleAndIcon)
            .font(.caption)
            .foregroundStyle(theme.textSecondary)
        }
    }
}

/// A track of the widths there are, with an end to drag for the light press and one for the
/// firm. The light end goes no further than the widest level, and pushes the firm end ahead of
/// it; the firm end stops at the light one.
struct BrushRangeTrack: View {
    @Environment(\.theme) private var theme
    /// Places on `SketchRaster.peaks`.
    @Binding var low: Int
    @Binding var high: Int

    private enum End { case low, high }
    @State private var dragging: End?

    private let stops = SketchRaster.peaks
    private static let lowest = SketchRaster.widths.count - 1
    private static let knob: CGFloat = 24

    var body: some View {
        VStack(spacing: 6) {
            GeometryReader { proxy in
                let inset = Self.knob / 2
                let span = proxy.size.width - inset * 2
                let x = { (index: Int) -> CGFloat in inset + span * CGFloat(index) / CGFloat(stops.count - 1) }
                ZStack(alignment: .leading) {
                    Capsule().fill(theme.textSecondary.opacity(0.25)).frame(height: 4).padding(.horizontal, inset)
                    Capsule().fill(theme.primary)
                        .frame(width: max(x(high) - x(low), 0), height: 4)
                        .offset(x: x(low))
                    ForEach(stops.indices, id: \.self) { index in
                        Circle().fill(index >= low && index <= high ? theme.primary : theme.textSecondary.opacity(0.5))
                            .frame(width: 5, height: 5)
                            .position(x: x(index), y: proxy.size.height / 2)
                    }
                    knob(at: x(low), height: proxy.size.height, raised: dragging == .low)
                        .accessibilityElement()
                        .accessibilityLabel("Light press width")
                        .accessibilityValue("\(stops[low]) pixels")
                        .accessibilityAdjustableAction { direction in
                            move(.low, to: low + (direction == .increment ? 1 : -1))
                        }
                    knob(at: x(high), height: proxy.size.height, raised: dragging == .high)
                        .accessibilityElement()
                        .accessibilityLabel("Firm press width")
                        .accessibilityValue("\(stops[high]) pixels")
                        .accessibilityAdjustableAction { direction in
                            move(.high, to: high + (direction == .increment ? 1 : -1))
                        }
                }
                .contentShape(.rect)
                .gesture(
                    DragGesture(minimumDistance: 0)
                        .onChanged { value in
                            guard let end = dragging ?? pick(start: value.startLocation.x, now: value.location.x, x: x) else { return }
                            dragging = end
                            move(end, to: nearest(value.location.x, inset: inset, span: span))
                        }
                        .onEnded { _ in dragging = nil }
                )
            }
            .frame(height: Self.knob + 4)
            GeometryReader { proxy in
                let inset = Self.knob / 2
                let span = proxy.size.width - inset * 2
                ForEach(stops.indices, id: \.self) { index in
                    Text("\(stops[index])")
                        .font(.caption2.weight(index == low || index == high ? .semibold : .regular))
                        .monospacedDigit()
                        .foregroundStyle(index == low || index == high ? theme.textPrimary : theme.textSecondary)
                        .fixedSize()
                        .position(x: inset + span * CGFloat(index) / CGFloat(stops.count - 1), y: proxy.size.height / 2)
                }
            }
            .frame(height: 14)
            .accessibilityHidden(true)
        }
        #if os(iOS)
        .sensoryFeedback(.selection, trigger: low)
        .sensoryFeedback(.selection, trigger: high)
        #endif
        .animation(.snappy(duration: 0.18), value: low)
        .animation(.snappy(duration: 0.18), value: high)
    }

    private func knob(at x: CGFloat, height: CGFloat, raised: Bool) -> some View {
        Circle()
            .fill(.white)
            .overlay(Circle().strokeBorder(theme.primary, lineWidth: 2))
            .shadow(color: .black.opacity(0.25), radius: raised ? 4 : 2, y: 1)
            .frame(width: Self.knob, height: Self.knob)
            .scaleEffect(raised ? 1.12 : 1)
            .position(x: x, y: height / 2)
    }

    private func nearest(_ x: CGFloat, inset: CGFloat, span: CGFloat) -> Int {
        let fraction = span > 0 ? (x - inset) / span : 0
        return min(max(Int((fraction * CGFloat(stops.count - 1)).rounded()), 0), stops.count - 1)
    }

    /// Which end a drag takes: the nearer, and where both ends are at one place, the one the
    /// drag heads toward — which is the only way the two can part again, and is not known until
    /// the finger has moved, so until then neither.
    private func pick(start: CGFloat, now: CGFloat, x: (Int) -> CGFloat) -> End? {
        let toLow = abs(start - x(low)), toHigh = abs(start - x(high))
        if abs(toLow - toHigh) < 1 {
            guard abs(now - start) >= 3 else { return nil }
            return now > start ? .high : .low
        }
        return toLow < toHigh ? .low : .high
    }

    private func move(_ end: End, to index: Int) {
        switch end {
        case .low:
            let next = min(max(index, 0), Self.lowest)
            guard next != low else { return }
            low = next
            if high < next { high = next }
        case .high:
            let next = min(max(index, low), stops.count - 1)
            guard next != high else { return }
            high = next
        }
    }
}

/// A stroke drawn from the light width to the firm one, as pressing harder along it would.
struct BrushTaper: View {
    var light: Int
    var firm: Int
    var ink: Color
    /// Points to a pixel of the page.
    var scale: CGFloat

    var body: some View {
        Canvas { context, size in
            let from = max(CGFloat(light) * scale, 1), to = max(CGFloat(firm) * scale, 1)
            let start = from / 2 + 1, end = size.width - to / 2 - 1, middle = size.height / 2
            guard end > start else { return }
            var path = Path()
            path.move(to: CGPoint(x: start, y: middle - from / 2))
            path.addCurve(to: CGPoint(x: end, y: middle - to / 2),
                          control1: CGPoint(x: start + (end - start) * 0.5, y: middle - from / 2),
                          control2: CGPoint(x: start + (end - start) * 0.5, y: middle - to / 2))
            path.addArc(center: CGPoint(x: end, y: middle), radius: to / 2, startAngle: .degrees(-90), endAngle: .degrees(90), clockwise: false)
            path.addCurve(to: CGPoint(x: start, y: middle + from / 2),
                          control1: CGPoint(x: start + (end - start) * 0.5, y: middle + to / 2),
                          control2: CGPoint(x: start + (end - start) * 0.5, y: middle + from / 2))
            path.addArc(center: CGPoint(x: start, y: middle), radius: from / 2, startAngle: .degrees(90), endAngle: .degrees(270), clockwise: false)
            path.closeSubpath()
            context.fill(path, with: .color(ink))
        }
    }
}
