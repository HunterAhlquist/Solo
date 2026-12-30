import SwiftUI

// The Assistant: a face, and the chat it opens — the face beside a bubble with what is said in
// it, and somewhere to answer. On a phone it is one of the app's sections, with a tab of its
// own. Anywhere wider the face is a button in the bar, and the chat hangs over the page, which
// can still be read and used beside it.

// MARK: In the bar

extension View {
    /// On every page of the main window's stack, on an instance that has an assistant: its
    /// button, or on a phone, where it has a tab instead, the inbox it took that tab from.
    func offersAssistant(on route: Route? = nil) -> some View { modifier(OffersAssistant(route: route)) }
}

private struct OffersAssistant: ViewModifier {
    @Environment(Session.self) private var session
    @Environment(Navigator.self) private var navigator
    @Environment(\.horizontalSizeClass) private var sizeClass
    var route: Route?

    func body(content: Content) -> some View {
        content.overlay {
            // In the page and not over the window, so that it is behind the bar's buttons and
            // an open task, which it would otherwise put in the dark as well.
            if sizeClass == .regular { AssistantGround(chat: session.assistant) }
        }
        .toolbar {
            if sizeClass == .regular {
                if session.assistant.available, !session.offlineMode {
                    ToolbarItem(placement: .topBarTrailing) { AssistantButton(chat: session.assistant) }
                }
            } else if navigator.inboxIsPage, !session.offlineMode, route != .inbox {
                ToolbarItem(placement: .topBarTrailing) {
                    Button("Inbox", systemImage: AppTab.inbox.symbol) { navigator.popToRoot(.inbox) }
                        .badge(session.notifications.unreadCount)
                }
            }
        }
    }
}

struct AssistantButton: View {
    @Environment(\.theme) private var theme
    @Environment(\.appearsActive) private var appearsActive
    var chat: AssistantChat

    /// That of a bar's other buttons: a Mac's have the colour of its text, and not the accent.
    static func colour(_ theme: Theme) -> Color { Platform.isMac ? .primary : theme.primary }

    var body: some View {
        Button { chat.toggle() } label: {
            GuyMark(colour: Self.colour(theme))
                // A point and a half to each of the drawing's own, which is sharp on any of the
                // screens it is on and leaves a circle some room round it.
                .frame(width: 18, height: 16.5)
                // Out in the chat, it isn't here.
                .opacity(chat.face.isOut ? 0 : 1)
                #if os(macOS)
                // Both are there for a moment, the one exactly over the other: see `handover`.
                .animation(chat.face.isOut ? .linear(duration: 0.01).delay(AssistantFace.handover * 0.7) : nil, value: chat.face.isOut)
                // As a bar's other pictures go when another window is in front.
                .opacity(appearsActive ? 1 : 0.4)
                #endif
                .background { FaceMark(face: chat.face, spot: .button) }
        }
        .accessibilityLabel("Assistant")
        .help("Assistant")
    }
}

#if os(iOS)
// MARK: A section of its own

/// The face as a tab's picture: the drawing itself, two points to each of its own.
enum AssistantTabIcon {
    /// What the tab wears: nothing while the face is off it, which is the one face there is. An
    /// empty picture as large, so that the tab's name stays where it is.
    static func image(out: Bool) -> Image { out ? empty : drawn }

    private static let empty: Image = {
        guard let bounds = Guy.sheet?.bounds else { return Image(systemName: AppTab.assistant.symbol) }
        return Image(uiImage: UIGraphicsImageRenderer(size: CGSize(width: bounds.width * 2, height: bounds.height * 2)).image { _ in }.withRenderingMode(.alwaysTemplate))
    }()

    private static let drawn: Image = {
        guard let sheet = Guy.sheet else { return Image(systemName: AppTab.assistant.symbol) }
        let bounds = sheet.bounds, frame = sheet.frames[Guy.frame(for: .smile, in: sheet)]
        let picture = UIGraphicsImageRenderer(size: CGSize(width: bounds.width * 2, height: bounds.height * 2)).image { context in
            for y in 0..<bounds.height {
                for x in 0..<bounds.width where frame.filled[(bounds.y + y) * sheet.width + bounds.x + x] {
                    context.fill(CGRect(x: x * 2, y: y * 2, width: 2, height: 2))
                }
            }
        }
        return Image(uiImage: picture.withRenderingMode(.alwaysTemplate))
    }()

    /// Where that picture is in the window: the item says where it is itself, and has its picture
    /// over its name or beside it.
    static func rect(in window: UIWindow, bar kept: inout UITabBar?) -> CGRect? {
        func bar(in view: UIView) -> UITabBar? {
            if let bar = view as? UITabBar { return bar }
            return view.subviews.lazy.compactMap(bar).first
        }
        let found = kept?.window === window ? kept : bar(in: window)
        kept = found
        guard let item = found?.items?.first(where: { $0.title == AppTab.assistant.title }) else { return nil }
        guard let room = item.frame(in: window), room.width > 0, room.height > 0, let bounds = Guy.sheet?.bounds else { return nil }
        let width = CGFloat(bounds.width * 2), height = CGFloat(bounds.height * 2)
        var middle = CGPoint(x: room.midX, y: room.minY + (room.height - 13) / 2)
        if window.traitCollection.verticalSizeClass == .compact {
            // A phone on its side has the names beside the pictures, and the two in the middle.
            let name = (AppTab.assistant.title as NSString).size(withAttributes: [.font: UIFont.systemFont(ofSize: 12, weight: .medium)]).width
            middle = CGPoint(x: room.midX - (name + 11) / 2, y: room.midY)
        }
        return CGRect(x: middle.x - width / 2, y: middle.y - height / 2, width: width, height: height)
    }
}

/// The chat as a page: a phone's, where it is come to by its tab.
struct AssistantPage: View {
    @Environment(Navigator.self) private var navigator
    var chat: AssistantChat

    var body: some View {
        AssistantPanel(chat: chat, isPage: true)
            .padding(.horizontal, 6)
            .padding(.top, 4)
            .padding(.bottom, 10)
            .themedBackground()
            .onChange(of: navigator.tab == .assistant, initial: true) { _, here in
                if here { chat.open() } else { chat.close() }
            }
    }
}
#endif

// MARK: Over the page

/// The face, over the whole of the window: the bars, the page and the chat alike.
struct AssistantFaceLayer: View {
    @Environment(Session.self) private var session
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.theme) private var theme
    /// Whether its place is a tab, which has the accent only while it is the one showing.
    var inTabs: Bool
    @State private var id = UUID()

    var body: some View {
        let chat = session.assistant
        AssistantFaceStage(face: chat.face, dark: theme.isDark, barColour: inTabs ? (chat.isOpen ? theme.primary : theme.textPrimary) : AssistantButton.colour(theme),
                           inTabs: inTabs, ready: chat.available)
            .ignoresSafeArea()
            .allowsHitTesting(false)
            .accessibilityHidden(true)
            .onChange(of: reduceMotion, initial: true) { _, still in chat.face.calm = still }
            .onAppear { chat.face.come(on: id) }
            .onDisappear { chat.face.leave(id) }
    }
}

extension View {
    /// On the shell that has no tabs: the chat, over whatever page is showing. `beside` is the room
    /// the task panel takes at the trailing edge, which the chat makes way for.
    func hostsAssistant(beside: CGFloat) -> some View {
        overlay { AssistantOverPage(beside: beside) }
    }
}

/// What the chat stands on over a page: dark from the bubble to the edges of the window, and
/// fading off into the page beside it.
private struct AssistantGround: View {
    @Environment(\.theme) private var theme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    var chat: AssistantChat

    private static let fade: CGFloat = 200

    var body: some View {
        let colour = ReadingGround.colour(theme), width = chat.reach + Self.fade
        LinearGradient(stops: ReadingGround.fade(colour, from: 0, to: Self.fade / width), startPoint: .leading, endPoint: .trailing)
            .frame(width: width)
            .frame(maxWidth: .infinity, alignment: .trailing)
            .animation(reduceMotion ? nil : AssistantLayout.motion, value: chat.reach)
            .ignoresSafeArea()
            .opacity(chat.isOpen ? 1 : 0)
            .animation(.smooth(duration: chat.isOpen ? 0.38 : 0.26), value: chat.isOpen)
            // The page beside it is still there to be used.
            .allowsHitTesting(false)
            .accessibilityHidden(true)
    }
}

private struct AssistantOverPage: View {
    @Environment(Session.self) private var session
    var beside: CGFloat

    private static let widest: CGFloat = 520

    var body: some View {
        let chat = session.assistant
        // Until the face is home, though it has been put away by then.
        if chat.isOpen || chat.face.isOut {
            GeometryReader { room in
                AssistantPanel(chat: chat, isPage: false)
                    .padding(.top, top(in: room))
                    .padding(.bottom, Platform.isMac ? 10 : 4)
                    .padding(.horizontal, 6)
                    .frame(maxWidth: Self.widest)
                    .padding(.trailing, beside)
                    .onAppear { chat.reach = min(room.size.width, Self.widest + beside) }
                    .onChange(of: min(room.size.width, Self.widest + beside)) { _, reach in chat.reach = reach }
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topTrailing)
            }
        }
    }

    /// Under the page's bar, which the face came out of. A Mac's bar is the window's, and has
    /// been left out of the room already.
    private func top(in room: GeometryProxy) -> CGFloat {
        guard !Platform.isMac, let foot = session.assistant.face.barFoot else { return 8 }
        return max(foot + 12 - room.safeAreaInsets.top, 8)
    }
}

/// The measures of the chat.
private enum AssistantLayout {
    /// The column beside the bubble, which the face and the buttons stand in.
    static let side: CGFloat = 80
    static let button: CGFloat = 44
    static let faceHeight = (AssistantFace.width * Guy.size.height / Guy.size.width).rounded(.up)
    /// How far up from the bubble's foot the middle of the face is.
    static let faceUp: CGFloat = 46
    static let motion = Animation.smooth(duration: 0.42)
}

private struct AssistantPanel: View {
    @Environment(Session.self) private var session
    @Environment(\.theme) private var theme
    /// Then things fade where they are: nothing grows, slides or changes its shape on the way.
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    var chat: AssistantChat
    /// A page by itself, which is left by going to another and not by being closed.
    var isPage: Bool

    @State private var shown = false
    @State private var confirmation: Confirmation?
    @FocusState private var writing: Bool

    var body: some View {
        VStack(spacing: 10) {
            HStack(alignment: .top, spacing: 0) {
                bubble
                side
            }
            .overlay(alignment: .topTrailing) { thoughts }
            if !chat.remembering, !chat.isDue {
                AssistantEntry(chat: chat, writing: $writing)
                    .padding(.leading, AssistantBubble.bump.high)
                    .opacity(shown ? 1 : 0)
                    .transition(reduceMotion ? .opacity : AnyTransition.opacity.combined(with: .offset(y: 24)))
            }
        }
        .animation(reduceMotion ? nil : AssistantLayout.motion, value: chat.remembering)
        .animation(reduceMotion ? nil : AssistantLayout.motion, value: chat.isDue)
        .allowsHitTesting(chat.isOpen)
        .accessibilityHidden(!chat.isOpen)
        .confirmation($confirmation)
        .onChange(of: chat.isDue) { _, due in if due { putAwayKeyboard() } }
        .onChange(of: chat.isOpen, initial: true) { _, open in
            withAnimation(open ? .smooth(duration: 0.38) : .smooth(duration: 0.26)) { shown = open }
            // A Mac's box takes the keyboard by itself. Here that would bring up one nobody asked for.
            if !open { writing = false }
        }
    }

    // MARK: The bubble

    private var bubble: some View {
        let shape = AssistantBubble(thought: chat.remembering ? 1 : 0, tailUp: AssistantLayout.faceUp)
        return ZStack {
            Group {
                // By itself while there is nothing else. An earlier chat can be read without accepting
                // anything, so there it comes after it.
                if let notice = chat.notice, chat.isDue, chat.turns.isEmpty {
                    AssistantNoticePage(chat: chat, notice: notice)
                        .transition(.opacity)
                } else {
                    VStack(spacing: 0) {
                        AssistantTranscript(chat: chat)
                        if let notice = chat.notice, notice.accepted { AssistantReminder(text: notice.reminder) }
                    }
                    .transition(.opacity)
                }
            }
            .opacity(chat.remembering ? 0 : 1)
            .allowsHitTesting(!chat.remembering)
            .accessibilityHidden(chat.remembering)
            if chat.remembering {
                AssistantHistory(chat: chat, forget: ask)
                    .transition(.opacity)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .clipShape(RoundedRectangle(cornerRadius: AssistantBubble.corner, style: .continuous))
        .padding(AssistantBubble.room)
        .glassEffect(.regular, in: shape)
        .contentShape(shape)
        .plainPointer(over: shape)
        .scaleEffect(shown || reduceMotion ? 1 : 0.92, anchor: UnitPoint(x: 1, y: 0.92))
        .opacity(shown ? 1 : 0)
    }

    private func ask(_ one: AssistantConversation) {
        confirmation = Confirmation(title: "Delete chat", message: "Delete “\(one.title)”? It can't be brought back.") {
            await chat.forget(one)
        }
    }

    /// Before what is being written in goes: a field that has gone keeps the keyboard it had up,
    /// and hears nothing of no longer being the one written in.
    private func putAwayKeyboard() {
        #if os(iOS)
        UIApplication.shared.sendAction(#selector(UIResponder.resignFirstResponder), to: nil, from: nil, for: nil)
        #endif
        writing = false
    }

    // MARK: Beside it

    private var side: some View {
        GeometryReader { room in
            // A phone on its side with its keyboard up has room for the face and little else.
            let short = room.size.height < 3 * AssistantLayout.button + AssistantLayout.faceHeight + 50
            VStack(spacing: 10) {
                if chat.remembering {
                    slot(.history)
                        .padding(.top, 12)
                    Spacer(minLength: 0)
                    button("Back", "arrow.left", hint: "Back to the chat") { chat.back() }
                        .keyboardShortcut(.cancelAction)
                } else {
                    Group {
                        if !short {
                            if !chat.turns.isEmpty {
                                button("New Chat", "plus") { chat.begin() }
                            }
                            button("History", "clock.arrow.circlepath") {
                                putAwayKeyboard()
                                chat.remember()
                            }
                        }
                        if !isPage {
                            button("Close", "xmark") { chat.close() }
                                .keyboardShortcut(.cancelAction)
                        }
                    }
                    .disabled(chat.busy)
                    Spacer(minLength: 0)
                    slot(.chat)
                        .padding(.bottom, AssistantLayout.faceUp - AssistantLayout.faceHeight / 2)
                }
            }
            .padding(.vertical, AssistantBubble.bump.high)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .animation(reduceMotion ? nil : .smooth(duration: 0.3), value: chat.turns.isEmpty)
        }
        .frame(width: AssistantLayout.side)
    }

    private func button(_ title: String, _ symbol: String, hint: String? = nil, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: symbol)
                .font(.system(size: 17, weight: .semibold))
                .frame(width: AssistantLayout.button, height: AssistantLayout.button)
                .contentShape(.circle)
        }
        .buttonStyle(.plain)
        .foregroundStyle(theme.primary)
        .glassEffect(.regular.interactive(), in: .circle)
        .accessibilityLabel(hint ?? title)
        .help(hint ?? title)
        .opacity(shown ? 1 : 0)
        .scaleEffect(shown || reduceMotion ? 1 : 0.6)
        .transition(reduceMotion ? .opacity : AnyTransition.opacity.combined(with: .scale(scale: 0.6)))
    }

    /// Room for the face, which isn't in this view but over it, and where it is taken hold of.
    private func slot(_ spot: AssistantFace.Spot) -> some View {
        AssistantSlot(face: chat.face, spot: spot)
            .frame(width: AssistantFace.width, height: AssistantLayout.faceHeight)
            .transition(.identity)
    }

    /// The thought on its way from the face to the bubble.
    private var thoughts: some View {
        ZStack(alignment: .topTrailing) {
            ForEach(Array([(17, 74, 112), (12, 58, 101), (8, 46, 92)].enumerated()), id: \.offset) { index, dot in
                Circle()
                    .fill(.clear)
                    .glassEffect(.regular, in: .circle)
                    .frame(width: CGFloat(dot.0), height: CGFloat(dot.0))
                    .scaleEffect(chat.remembering && shown || reduceMotion ? 1 : 0.01)
                    .opacity(chat.remembering && shown ? 1 : 0)
                    .animation(reduceMotion ? nil : .bouncy(duration: 0.4).delay(chat.remembering ? 0.12 + Double(index) * 0.09 : 0), value: chat.remembering)
                    .padding(.trailing, CGFloat(dot.1))
                    .padding(.top, CGFloat(dot.2))
            }
        }
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }
}

/// A place of the face's in the chat. It can be pulled about there, and springs back.
private struct AssistantSlot: View {
    var face: AssistantFace
    var spot: AssistantFace.Spot
    @State private var began = false

    var body: some View {
        // The mark is a view of the system's that takes no touches, and none given to it here
        // would arrive.
        Color.clear
            .contentShape(.rect)
            .background { FaceMark(face: face, spot: spot) }
            .gesture(
                DragGesture(minimumDistance: 0)
                    .onChanged { value in
                        if !began {
                            began = true
                            _ = face.grab()
                        }
                        face.drag(by: value.translation)
                    }
                    .onEnded { _ in
                        began = false
                        face.release()
                    })
            .accessibilityHidden(true)
    }
}

// MARK: What is accepted first

private struct AssistantNoticePage: View {
    var chat: AssistantChat
    var notice: AssistantNotice

    var body: some View {
        ScrollView {
            AssistantToAccept(chat: chat, notice: notice).padding(18)
        }
        .scrollBounceBehavior(.basedOnSize)
    }
}

private struct AssistantToAccept: View {
    @Environment(\.theme) private var theme
    var chat: AssistantChat
    var notice: AssistantNotice
    /// The box that was written in has gone. This is where to go on, and has to be heard of.
    @AccessibilityFocusState private var spoken: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(notice.title)
                .font(.title3.weight(theme.headingWeight))
                .accessibilityAddTraits(.isHeader)
                .accessibilityFocused($spoken)
            ForEach(notice.points, id: \.self) { point in
                Text(verbatim: point)
                    .fixedSize(horizontal: false, vertical: true)
            }
            if let problem = chat.noticeProblem { AssistantNote(text: problem, bad: true) }
            Button { Task { await chat.accept(notice) } } label: {
                Text("Accept").onAccent()
            }
            .buttonStyle(.glassProminent)
            .controlSize(.large)
            .disabled(chat.accepting)
        }
        .foregroundStyle(theme.textPrimary)
        .frame(maxWidth: .infinity, alignment: .leading)
        // It may have come while the chat was away, or behind the history.
        .onChange(of: chat.isOpen && !chat.remembering, initial: true) { _, inView in
            if inView { spoken = true }
        }
    }
}

/// What stays in view at the foot of the chat.
private struct AssistantReminder: View {
    @Environment(\.theme) private var theme
    var text: String

    var body: some View {
        VStack(spacing: 0) {
            Divider().overlay(theme.divider)
            Text(verbatim: text)
                .font(.caption2)
                .foregroundStyle(theme.textSecondary)
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)
                .padding(.top, 7)
                .padding(.bottom, 9)
        }
        .padding(.horizontal, 16)
    }
}

// MARK: What was said

private struct AssistantTranscript: View {
    @Environment(\.theme) private var theme
    var chat: AssistantChat

    /// Whether the newest words are kept in view: until someone goes back to read, and again
    /// once they have come down to the end.
    @State private var follows = true
    @State private var position = ScrollPosition(edge: .bottom)
    @State private var reading = false

    private struct Extent: Equatable {
        var content: CGFloat
        var room: CGFloat
        var left: CGFloat
    }

    var body: some View {
        ZStack {
            if let greeting = chat.greeting, chat.turns.isEmpty {
                Text(greeting)
                    .font(.title2.weight(.semibold))
                    .foregroundStyle(theme.textPrimary)
                    .multilineTextAlignment(.center)
                    .padding(20)
                    .accessibilityAddTraits(.updatesFrequently)
            }
            ScrollView {
                VStack(alignment: .leading, spacing: 0) {
                    ForEach(chat.turns) { turn in
                        if turn.id != chat.turns.first?.id { Divider().overlay(theme.divider) }
                        AssistantTurnView(turn: turn)
                    }
                    ForEach(chat.waiting) { one in
                        Divider().overlay(theme.divider)
                        AssistantAsked(text: one.text).opacity(0.5)
                    }
                    if let refusal = chat.refusal {
                        if !chat.turns.isEmpty { Divider().overlay(theme.divider) }
                        AssistantNote(text: refusal, bad: true).padding(.vertical, 12)
                    }
                    if let notice = chat.notice, chat.isDue {
                        if !chat.turns.isEmpty { Divider().overlay(theme.divider) }
                        AssistantToAccept(chat: chat, notice: notice).padding(.vertical, 14)
                    }
                }
                .padding(.horizontal, 16)
                .padding(.vertical, 6)
                // With nothing in it too: it would otherwise grow from nothing to its width while a
                // chat comes into view, with every line of it broken anew at each step.
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .scrollBounceBehavior(.basedOnSize)
            .scrollPosition($position)
            .scrollDismissesKeyboard(.interactively)
            .onScrollPhaseChange { _, phase in reading = phase == .tracking || phase == .interacting || phase == .decelerating }
            .onScrollGeometryChange(for: Extent.self) { shape in
                Extent(content: shape.contentSize.height, room: shape.containerSize.height,
                       left: shape.contentSize.height - shape.visibleRect.maxY)
            } action: { old, new in
                if reading {
                    follows = new.left < 48
                } else if follows, old.content != new.content || old.room != new.room {
                    position.scrollTo(edge: .bottom)
                }
            }
            .onChange(of: chat.toNewest) {
                follows = true
                position.scrollTo(edge: .bottom)
            }
            .accessibilityLabel("Conversation")
        }
    }
}

private struct AssistantTurnView: View {
    var turn: AssistantTurn

    var body: some View {
        if turn.mine {
            AssistantAsked(text: turn.words)
        } else {
            VStack(alignment: .leading, spacing: 8) {
                ForEach(turn.bits) { bit in
                    if bit.tool == nil {
                        AssistantSaid(bit: bit)
                    } else {
                        AssistantStep(bit: bit)
                    }
                }
                if let note = turn.note { AssistantNote(text: note, bad: turn.failed) }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.vertical, 12)
        }
    }
}

private struct AssistantAsked: View {
    @Environment(\.theme) private var theme
    var text: String

    var body: some View {
        Text(text)
            .foregroundStyle(theme.textPrimary)
            .textSelection(.enabled)
            .multilineTextAlignment(.trailing)
            .frame(maxWidth: .infinity, alignment: .trailing)
            .padding(.leading, 36)
            .padding(.vertical, 12)
    }
}

/// Words of an answer: a view of its own, so that the ones above aren't drawn again with every
/// letter of the one being said.
private struct AssistantSaid: View {
    var bit: AssistantBit

    var body: some View {
        // What a model wrote may have been put to it by a task or a note it read. A picture would
        // be fetched without anyone asking for it, and its address can carry away what was read.
        SoloMarkdown(text: bit.speech.said, pictures: false)
            .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// One thing that was looked up, with a picture of what it was.
private struct AssistantStep: View {
    @Environment(\.theme) private var theme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    var bit: AssistantBit

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Image(systemName: AssistantTools.symbol(for: bit.tool ?? ""))
                .foregroundStyle(bit.now ? theme.primary : theme.textSecondary)
                .symbolEffect(.pulse, isActive: bit.now && !reduceMotion)
                .frame(width: 20)
            Text(bit.speech.text)
                .foregroundStyle(bit.now ? theme.textPrimary : theme.textSecondary)
        }
        .font(.footnote)
        .accessibilityElement(children: .combine)
    }
}

private struct AssistantNote: View {
    @Environment(\.theme) private var theme
    var text: String
    var bad: Bool

    var body: some View {
        Text(text)
            .font(.footnote)
            .foregroundStyle(bad ? theme.error : theme.textSecondary)
            .frame(maxWidth: .infinity, alignment: .leading)
    }
}

// MARK: The answer

private struct AssistantEntry: View {
    @Environment(\.theme) private var theme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Bindable var chat: AssistantChat
    @FocusState.Binding var writing: Bool

    /// What the button does now. While an answer is being given it stops it, or adds to the question.
    private var send: (name: String, symbol: String) {
        if !chat.busy { ("Send", "arrow.up") } else if chat.draftIsBlank { ("Stop", "stop.fill") } else { ("Add to What You Asked", "arrow.turn.up.right") }
    }

    var body: some View {
        HStack(alignment: .bottom, spacing: 0) {
            box
                .frame(minHeight: AssistantLayout.button)
                .glassEffect(.regular.interactive(), in: .rect(cornerRadius: AssistantLayout.button / 2))
            let send = send
            Button { chat.send() } label: {
                Image(systemName: send.symbol)
                    .font(.system(size: 18, weight: .semibold))
                    .contentTransition(reduceMotion ? .opacity : .symbolEffect(.replace))
                    .foregroundStyle(blocked ? theme.textDisabled : theme.onPrimary)
                    .frame(width: AssistantLayout.button, height: AssistantLayout.button)
                    .contentShape(.circle)
            }
            .buttonStyle(.plain)
            .glassEffect(blocked ? .regular : .regular.tint(theme.primary).interactive(), in: .circle)
            .disabled(blocked)
            .accessibilityLabel(send.name)
            .help(send.name)
            .animation(.smooth(duration: 0.2), value: send.symbol)
            .frame(width: AssistantLayout.side)
        }
    }

    private var blocked: Bool { !chat.busy && chat.draftIsBlank }

    #if os(macOS)
    private var box: some View {
        // One line of it is as tall as the buttons beside it.
        WritingBox(prompt: "Type a response", text: $chat.draft, inset: CGSize(width: 16, height: 14), writes: chat.isOpen) { held, _ in
            guard held.isEmpty else { return false }
            if !chat.draftIsBlank { chat.send() }
            return true
        }
        .clipShape(.rect(cornerRadius: AssistantLayout.button / 2))
    }
    #else
    private var box: some View {
        TextField("Type a response", text: $chat.draft, axis: .vertical)
            .lineLimit(1...6)
            .focused($writing)
            .textFieldStyle(.plain)
            // A keyboard with keys sends on Return, and starts a line with Shift. The one on
            // the screen starts a line, as it does in Messages, and has the button to send.
            .onKeyPress(.return, phases: .down) { press in
                guard press.modifiers.isEmpty, !chat.draftIsBlank else { return .ignored }
                chat.send()
                return .handled
            }
            .padding(.horizontal, 16)
            .padding(.vertical, 11)
            .frame(minHeight: AssistantLayout.button)
            .contentShape(.rect)
            .onTapGesture { writing = true }
    }
    #endif
}

// MARK: What was said before

private struct AssistantHistory: View {
    @Environment(\.theme) private var theme
    var chat: AssistantChat
    var forget: (AssistantConversation) -> Void

    var body: some View {
        ScrollView {
            LazyVStack(alignment: .leading, spacing: 0) {
                Text("History")
                    .font(.title3.weight(theme.headingWeight))
                    .padding(.horizontal, 8)
                    .padding(.bottom, 8)
                    .accessibilityAddTraits(.isHeader)
                if let past = chat.past {
                    if past.isEmpty {
                        quiet("Nothing yet. Chats are kept for 90 days after their last message.")
                    }
                    ForEach(past) { one in
                        Divider().overlay(theme.divider)
                        row(one)
                    }
                } else {
                    quiet(chat.pastProblem ?? "Remembering…")
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 14)
        }
        .scrollBounceBehavior(.basedOnSize)
    }

    private func quiet(_ text: String) -> some View {
        Text(text)
            .font(.subheadline)
            .foregroundStyle(theme.textSecondary)
            .padding(8)
    }

    private func row(_ one: AssistantConversation) -> some View {
        HStack(spacing: 0) {
            Button {
                Task { await chat.recall(one) }
            } label: {
                VStack(alignment: .leading, spacing: 2) {
                    Text(one.title)
                        .foregroundStyle(one.id == chat.conversation ? theme.primary : theme.textPrimary)
                        .lineLimit(1)
                    Text(one.lastMessageAt.formatted(.dateTime.month(.abbreviated).day().year().hour().minute()))
                        .font(.caption)
                        .foregroundStyle(theme.textSecondary)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(8)
                .contentShape(.rect)
            }
            .buttonStyle(.plain)
            .hoverWash(RoundedRectangle(cornerRadius: 10, style: .continuous))
            Button("Delete \(one.title)", systemImage: "trash") { forget(one) }
                .labelStyle(.iconOnly)
                .font(.footnote)
                .foregroundStyle(theme.textSecondary)
                .frame(width: 40, height: 40)
                .contentShape(.rect)
                .buttonStyle(.plain)
        }
        .padding(.vertical, 2)
    }
}
