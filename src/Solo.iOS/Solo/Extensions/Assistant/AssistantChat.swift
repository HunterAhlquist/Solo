import SwiftUI
#if canImport(UIKit)
import UIKit
#endif

// A conversation with the Assistant: what has been said, what is being said, and what is
// still to be. What is said and when is decided here, as it is on the web by AssistantChat.razor,
// whose rules these are; where the face is and how it looks is `AssistantFace`.

/// One side's turn in the conversation.
@Observable final class AssistantTurn: Identifiable {
    let id = UUID()
    let mine: Bool
    var bits: [AssistantBit] = []
    var note: String?
    var failed = false

    init(mine: Bool) { self.mine = mine }

    /// Something asked: said at once and whole.
    static func asked(_ text: String) -> AssistantTurn {
        let turn = AssistantTurn(mine: true)
        turn.bits = [AssistantBit(text: text)]
        return turn
    }

    /// One from before, as the instance kept it.
    init(_ message: AssistantMessage) {
        mine = message.fromUser
        note = message.state == "Stopped" ? "Stopped." : message.note
        failed = message.state == "Failed"
        bits = message.parts.map { AssistantBit(tool: $0.tool, text: $0.text, failed: $0.failed ?? false) }
    }

    /// What was said in it, without what was looked up on the way.
    var words: String { bits.filter { $0.tool == nil }.map(\.speech.text).joined(separator: "\n\n") }
}

/// A stretch of a turn: words, as far as they have been said, or one thing that was looked up.
@Observable final class AssistantBit: Identifiable {
    let id = UUID()
    /// What the instance calls it, for a thing being looked up.
    let key: String?
    let tool: String?
    var speech: AssistantSpeech
    /// Being looked up now.
    var now: Bool
    var failed: Bool

    init(key: String? = nil, tool: String? = nil, text: String = "", now: Bool = false, failed: Bool = false) {
        (self.key, self.tool, self.now, self.failed) = (key, tool, now, failed)
        speech = AssistantSpeech(said: text)
    }
}

/// Words that are being said: all of them that are known, and how many of them are out.
nonisolated struct AssistantSpeech: Sendable, Equatable {
    private(set) var text = ""
    private(set) var letters: [Character] = []
    private(set) var shown = 0
    /// Where the links are, which are said whole: half of one is only punctuation.
    private var links: [Range<Int>] = []

    init() {}
    init(said text: String) {
        add(text)
        shown = letters.count
    }

    var isAllSaid: Bool { shown == letters.count }

    mutating func add(_ more: String) {
        text += more
        letters = Array(text)
        // A task's serial between bars, and Markdown's own.
        let link = /\|\|[^|\n]+\|\||\[[^\]\n]*\]\([^)\n]*\)/
        links = text.ranges(of: link).map {
            let start = text.distance(from: text.startIndex, to: $0.lowerBound)
            return start..<(start + text.distance(from: $0.lowerBound, to: $0.upperBound))
        }
    }

    /// Goes on by about this many letters, and says by how many it was.
    @discardableResult mutating func advance(_ by: Int) -> Int {
        let from = shown
        let to = by >= letters.count - from ? letters.count : from + by
        shown = links.first { $0.lowerBound < to && $0.upperBound > to }?.upperBound ?? to
        return shown - from
    }

    /// The words so far as Markdown that stands on its own: emphasis that is still open is
    /// closed, or its marks would be on show until the end of it was said.
    var said: String {
        guard !isAllSaid else { return text }
        var said = String(letters[..<shown])
        guard Self.count("```", in: said).isMultiple(of: 2) else { return said }
        let line = said[(said.lastIndex(of: "\n").map(said.index(after:)) ?? said.startIndex)...]
        let code = !Self.count("`", in: line).isMultiple(of: 2), strong = !Self.count("**", in: line).isMultiple(of: 2)
        while let last = said.last, "*`_".contains(last) { said.removeLast() }
        return said + (code ? "`" : "") + (strong ? "**" : "")
    }

    private static func count(_ mark: String, in text: some StringProtocol) -> Int { text.ranges(of: mark).count }

    /// How long the next `step` letters are followed by a pause for, in thousandths of a second,
    /// and how many of them come before it: a breath at the end of a sentence, half of one at a comma.
    func breath(within step: Int) -> (letters: Int, pause: Int) {
        for index in shown..<max(shown, min(shown + step, letters.count - 1)) where letters[index + 1].isWhitespace {
            switch letters[index] {
            case ".", "!", "?": return (index + 1 - shown, 320)
            case ",", ";", ":": return (index + 1 - shown, 150)
            default: break
            }
        }
        return (step, 0)
    }
}

/// What the conversation asks of the instance.
protocol AssistantServing {
    func assistantStatus() async throws -> AssistantStatus
    func assistantAccept(_ notice: String) async throws
    func assistantConversations() async throws -> [AssistantConversation]
    func assistantConversation(_ id: UUID) async throws -> AssistantConversationDetail
    func assistantForget(_ id: UUID) async throws
    func assistantSteer(_ conversation: UUID, answer: UUID?, _ text: String) async throws
    func assistantAsk(_ conversation: UUID?, _ text: String, page: String?, notice: String?) -> AsyncThrowingStream<AssistantEvent, any Error>
}

extension APIClient: AssistantServing {}

@Observable final class AssistantChat {
    /// What a new chat opens with. It isn't part of the conversation, and goes when that begins.
    nonisolated static let greetings = [
        "What's up?", "What's next?", "Hey! Need a hand?", "What are we making today?", "Stuck on something?",
        "Where were we?", "Looking for something?", "What's on the board?", "Ready when you are!", "Got a question?",
    ]

    /// Something added to a question while it is being answered, until the answer takes it in.
    struct Waiting: Identifiable, Equatable {
        let id = UUID()
        var text: String
    }

    /// The most a question may be, as the instance has it, and counted as it counts.
    static let longest = 20_000

    /// Whether the instance has an assistant to talk to. Nothing of any of this shows until it has.
    private(set) var available = false
    /// What has to be accepted before anything is asked, and what is kept in view after. While an
    /// answer is being given it is that one's: it goes to who it was asked of, whoever the next goes to.
    private(set) var notice: AssistantNotice?
    /// The one the instance had when it was last asked.
    @ObservationIgnored private var latest: AssistantNotice?
    private(set) var noticeProblem: String?
    private(set) var accepting = false
    private(set) var isOpen = false
    /// Looking back over the earlier ones, and not at this one.
    private(set) var remembering = false
    private(set) var busy = false
    var draft = ""

    private(set) var turns: [AssistantTurn] = []
    private(set) var waiting: [Waiting] = []
    private(set) var greeting: String?
    /// Why the last question wasn't taken.
    private(set) var refusal: String?
    private(set) var conversation: UUID?
    /// Goes up each time the newest words are to be shown, whatever was being read.
    private(set) var toNewest = 0

    private(set) var past: [AssistantConversation]?
    private(set) var pastProblem: String?

    let face = AssistantFace()
    /// How far in from the window's trailing edge it comes, where it stands over a page: what
    /// the page is quietened behind.
    var reach: CGFloat = 0

    /// The page the window is on, by its address on the web: what "this board" is.
    @ObservationIgnored var page: () -> String? = { nil }
    /// The task or epic open beside that page, which is more to the point than the page.
    @ObservationIgnored var looking: (id: UUID, page: String)?

    @ObservationIgnored private let server: any AssistantServing
    /// How long each pause is of what it should be: nothing, in a test.
    @ObservationIgnored private let pace: Double
    @ObservationIgnored private var lastGreeting: String?
    /// Which greeting is being said. One that finds another has begun stops.
    @ObservationIgnored private var greetingNumber = 0
    /// Which earlier chat is being opened. One that comes after something else was done is let go.
    @ObservationIgnored private var recalls = 0
    /// The earlier one that was last chosen to be opened.
    @ObservationIgnored private var recalling: UUID?
    @ObservationIgnored private var asking: Task<Void, Never>?
    /// How often the instance was asked what it has, and which of those the answer in hand is to.
    @ObservationIgnored private var loads = 0
    @ObservationIgnored private var loaded = 0
    /// The notice that the problem is with, if it is with one. That it was changed is true of every later one too.
    @ObservationIgnored private var unsaved: String?

    // Of the answer being given.
    @ObservationIgnored private var hearing: Task<(End, String?), Never>?
    @ObservationIgnored private var stopping = false
    /// The instance has the question, and what is added to it can be sent there.
    @ObservationIgnored private var taken = false
    /// The answer's own name with the instance, which what is added to it is addressed to.
    @ObservationIgnored private var answering: UUID?
    /// The rest is to be said at once.
    @ObservationIgnored private var hurry = false
    /// The instance has told all of it, and it is only still being said.
    @ObservationIgnored private var allHeard = false
    @ObservationIgnored private var unsaid = 0

    init(server: any AssistantServing, pace: Double = 1) {
        self.server = server
        self.pace = pace
    }

    func load(installed: Bool) async {
        loads += 1
        let load = loads
        // One that can't be asked just now is as it was.
        if installed {
            if let status = try? await server.assistantStatus() {
                // Asked before one that has been answered already.
                guard load > loaded else { return }
                loaded = load
                available = status.available
                // Asked just before it was accepted, it can be answered just after.
                let accepted = latest?.accepted == true && latest?.id == status.notice?.id
                latest = status.notice
                if accepted { latest?.accepted = true }
                if !busy { takeNotice() }
            }
        } else {
            loaded = load
            available = false
        }
        if !available { putAway() }
    }

    private func takeNotice() {
        notice = latest
        if !isDue || (unsaved != nil && unsaved != notice?.id) { (noticeProblem, unsaved) = (nil, nil) }
        guard isDue else { return }
        // What is to be done about it is said by the notice. The greeting waits until it may be answered.
        (refusal, greeting) = (nil, nil)
        greetingNumber += 1
        if face.mood.now == .talking { face.mood.set(.idle) }
    }

    /// The notice is still to be accepted, and nothing can be asked until it is.
    var isDue: Bool { notice?.accepted == false }

    /// `shown` is the one that was read. Another may have taken its place since the button was pressed.
    func accept(_ shown: AssistantNotice) async {
        guard isDue, notice?.id == shown.id, !accepting else { return }
        (accepting, noticeProblem, unsaved) = (true, nil, nil)
        defer { accepting = false }
        do {
            try await server.assistantAccept(shown.id)
            // Another may have come while this one was on its way.
            if latest?.id == shown.id { latest?.accepted = true }
            if notice?.id == shown.id { notice?.accepted = true }
        } catch let error as APIError where error.isConflict {
            // It says something else now than what was read.
            noticeProblem = error.localizedDescription
            await load(installed: true)
        } catch {
            (noticeProblem, unsaved) = ("That couldn't be saved. Try again in a moment.", shown.id)
        }
        if let noticeProblem, isDue { AccessibilityNotification.Announcement(noticeProblem).post() }
        if !isDue, isOpen, !busy, !remembering, turns.isEmpty { await greet() }
    }

    /// Puts it away at once, where what it would go home to has gone from under it: with no place
    /// of its own left in the window, the face would stay out over whatever came instead.
    func putAway() {
        guard isOpen || face.isOut else { return }
        (isOpen, remembering, greeting) = (false, false, nil)
        greetingNumber += 1
        recalls += 1
        face.vanish()
    }

    /// Signed out, or the window has gone.
    func end() {
        greetingNumber += 1
        stop()
        asking?.cancel()
        face.vanish()
    }

    var draftIsBlank: Bool { draft.allSatisfy(\.isWhitespace) }

    // MARK: Opening, closing and looking back

    func toggle() {
        if !isOpen { open() } else if !busy { close() }
    }

    func open() {
        guard !isOpen else { return }
        isOpen = true
        if !busy { face.mood.set(.smile) }
        // The model may have been changed since this was loaded, which nobody tells it.
        Task { if available, !busy { await load(installed: true) } }
        Task {
            // Put away again before this had its turn, it stays where it is.
            guard isOpen else { return }
            await face.go(to: .chat)
            guard isOpen, !busy, !remembering else { return }
            if turns.isEmpty, greeting == nil { await greet() } else if face.mood.now == .smile { face.mood.set(.idle) }
        }
    }

    /// Puts it away. An answer that is being given goes on being given.
    func close() {
        guard isOpen else { return }
        isOpen = false
        greetingNumber += 1
        recalls += 1
        if !busy { face.mood.set(.smile) }
        Task {
            await face.go(to: .button)
            guard !isOpen else { return }
            // Another time it says something else.
            greeting = nil
            remembering = false
        }
    }

    func begin() {
        guard !busy else { return }
        conversation = nil
        turns = []
        refusal = nil
        Task { await greet() }
    }

    private func greet() async {
        greetingNumber += 1
        let mine = greetingNumber
        // It says hello when it may be answered.
        guard !isDue else { return face.mood.set(.idle) }
        let words = Self.greetings.filter { $0 != lastGreeting }.randomElement() ?? Self.greetings[0]
        lastGreeting = words
        greeting = ""
        face.mood.set(.talking)
        let letters = Array(words)
        for (index, letter) in letters.enumerated() {
            guard mine == greetingNumber else { return }
            greeting = String(letters[...index])
            face.mood.mouth = index % 6 < 3 && letter.isLetter
            await pause(",!.".contains(letter) && index < letters.count - 1 ? 240 : 24)
        }
        if mine == greetingNumber { face.mood.set(.idle) }
    }

    func remember() {
        guard !busy else { return }
        greetingNumber += 1
        if greeting != nil { greeting = lastGreeting }
        (past, pastProblem) = (nil, nil)
        face.mood.set(.remembering)
        remembering = true
        Task { if isOpen, remembering { await face.go(to: .history) } }
        Task {
            do {
                past = try await server.assistantConversations()
            } catch {
                pastProblem = "It's all gone blank. Go back and try again in a moment."
            }
        }
    }

    func back() {
        guard remembering else { return }
        remembering = false
        recalls += 1
        face.mood.set(.idle)
        Task { if isOpen, !remembering { await face.go(to: .chat) } }
        if turns.isEmpty, greeting == nil { Task { await greet() } }
    }

    func recall(_ one: AssistantConversation) async {
        recalls += 1
        recalling = one.id
        let mine = recalls
        do {
            let found = try await server.assistantConversation(one.id)
            guard mine == recalls, remembering, !busy else { return }
            conversation = found.id
            (greeting, refusal) = (nil, nil)
            turns = found.messages.map(AssistantTurn.init)
            toNewest += 1
            back()
        } catch {
            guard mine == recalls else { return }
            past = nil
            pastProblem = "That one couldn't be opened. Go back and try again in a moment."
        }
    }

    func forget(_ one: AssistantConversation) async {
        // Left before it is gone, and not after: by then something else may have been asked, which
        // is a chat of its own and has nothing to do with this one.
        let kept = one.id == conversation && !busy ? turns : nil
        if kept != nil { (conversation, turns) = (nil, []) }
        do {
            try await server.assistantForget(one.id)
        } catch let error as APIError where error.isNotFound {
            // Gone already, from somewhere else.
        } catch {
            past = nil
            pastProblem = "That one couldn't be deleted. Go back and try again in a moment."
            if let kept, !busy, conversation == nil, greeting == nil { (conversation, turns) = (one.id, kept) }
            return
        }
        past?.removeAll { $0.id == one.id }
        // It may still be on its way here from before it was gone.
        if recalling == one.id { recalls += 1 }
        // Opened again while it was being deleted.
        if one.id == conversation, !busy {
            (conversation, turns) = (nil, [])
            if isOpen, !remembering { await greet() }
        }
    }

    // MARK: Asking

    /// The one button, and the Return key: asks, adds to what was asked, or with nothing written stops the answer.
    func send() {
        guard busy || !isDue else { return }
        let text = draft.trimmingCharacters(in: .whitespacesAndNewlines)
        if text.isEmpty {
            if busy { stop() }
            return
        }
        guard text.utf16.count <= Self.longest else {
            // All of it stays where it is, to be made shorter by whoever wrote it.
            let problem = "That's too long to ask: \(text.utf16.count.formatted()) characters, and \(Self.longest.formatted()) is the most."
            refusal = problem
            toNewest += 1
            AccessibilityNotification.Announcement(problem).post()
            return
        }
        draft = ""
        refusal = nil
        guard busy else {
            // Here and not when it gets to asking: it can be stopped before it has.
            (busy, stopping, hurry) = (true, false, false)
            asking = Task { await ask(text) }
            return
        }
        waiting.append(Waiting(text: text))
        toNewest += 1
        if allHeard {
            // The answer is over and only being said. It says the rest at once, and this is asked next.
            hurry = true
        } else if taken {
            // Until then it waits with the rest, which are sent when the instance has the question.
            // For the answer that is being made now, whichever is by the time this is sent.
            Task { [conversation, answering] in await steer(text, conversation, answering) }
        }
    }

    private func stop() {
        guard busy else { return }
        stopping = true
        hurry = true
        hearing?.cancel()
    }

    private func steer(_ text: String, _ conversation: UUID?, _ answering: UUID?) async {
        guard let conversation else { return }
        // Refused, it is too late for this answer: it stays where it is, and is asked when this one ends.
        try? await server.assistantSteer(conversation, answer: answering, text)
    }

    private enum End { case told, stopped, refused, lost }

    private func ask(_ first: String) async {
        let awake = StaysAwake()
        defer { awake.end() }
        var text = first
        while true {
            greetingNumber += 1
            (greeting, refusal, busy) = (nil, nil, true)
            (taken, answering, allHeard, unsaid) = (false, nil, false, 0)
            let asked = AssistantTurn.asked(text)
            turns += [asked, AssistantTurn(mine: false)]
            toNewest += 1
            face.mood.set(.thinking)

            let (told, telling) = AsyncStream.makeStream(of: AssistantEvent.self)
            let question = text
            let hearing = Task { await hear(question, telling) }
            self.hearing = hearing
            for await event in told { await take(event) }
            let (end, problem) = await hearing.value
            self.hearing = nil

            let answer = turns[turns.count - 1]
            for bit in answer.bits { bit.now = false }
            switch end {
            case .told: break
            case .stopped: answer.note = "Stopped."
            case .lost: (answer.note, answer.failed) = ("The connection was lost before the end of this.", true)
            case .refused:
                // It was never asked, so it goes back to be asked again.
                turns.removeAll { $0 === asked || $0 === answer }
                waiting.insert(Waiting(text: text), at: 0)
                refusal = problem
            }
            // Read out once and whole: word by word as it is written, it couldn't be listened to.
            let heard = end == .refused ? problem : [answer.words, answer.note].compactMap { $0 }.joined(separator: " ")
            if let heard, isOpen, !heard.isEmpty { AccessibilityNotification.Announcement(heard).post() }

            face.mood.set(.idle)
            let more = waiting.map(\.text).joined(separator: "\n\n")
            waiting = []
            if !more.isEmpty, end == .told, !answer.failed {
                text = more
                (stopping, hurry) = (false, false)
                continue
            }
            draft = !more.isEmpty && !draftIsBlank ? "\(more)\n\n\(draft)" : more + draft
            busy = false
            takeNotice()
            return
        }
    }

    /// Takes in what the instance says as fast as it comes. Saying it takes longer, and is done beside this.
    private func hear(_ text: String, _ telling: AsyncStream<AssistantEvent>.Continuation) async -> (End, String?) {
        defer {
            allHeard = true
            telling.finish()
        }
        guard !stopping else { return (.stopped, nil) }
        var begun = false, ended = false
        do {
            let page = looking?.page ?? page()
            for try await event in server.assistantAsk(conversation, text, page: page.flatMap { $0.count <= 500 ? $0 : nil }, notice: notice?.id) {
                begun = true
                ended = ended || event.type == "done" || event.type == "error"
                if event.type == "text" { unsaid += event.text?.count ?? 0 }
                if event.type == "started" {
                    (conversation, answering, taken) = (event.conversationId, event.messageId, true)
                    if let reminder = event.reminder {
                        // Another model of the same provider's may answer now, which nobody had to accept.
                        if latest?.id == notice?.id, latest?.reminder != reminder {
                            // From the answer itself, so it is newer than whatever is still being asked.
                            loads += 1
                            loaded = loads
                            latest?.reminder = reminder
                        }
                        notice?.reminder = reminder
                    }
                    // What was added before there was anything to add it to.
                    for early in waiting { await steer(early.text, conversation, answering) }
                }
                telling.yield(event)
            }
            return (ended ? .told : stopping ? .stopped : .lost, nil)
        } catch {
            if stopping || begun { return (ended ? .told : stopping ? .stopped : .lost, nil) }
            guard let refused = error as? APIError else { return (.refused, "Solo can't be reached just now. Try again in a moment.") }
            if refused.status == 428 {
                // Its questions go to somebody else since this was loaded, and that has to be accepted first.
                await load(installed: true)
                if latest?.accepted == false { return (.refused, nil) }
            }
            return (.refused, refused.isNotFound ? "This chat isn't there any more. Start a new one." : refused.localizedDescription)
        }
    }

    private func take(_ event: AssistantEvent) async {
        let answer = turns[turns.count - 1]
        switch event.type {
        case "thinking":
            face.mood.set(.thinking)
        case "tool":
            if let id = event.id, let known = answer.bits.first(where: { $0.key == id }) {
                if let text = event.text { known.speech = AssistantSpeech(said: text) }
                (known.now, known.failed) = (event.done != true, event.failed == true)
            } else {
                answer.bits.append(AssistantBit(key: event.id, tool: event.tool ?? "", text: event.text ?? "",
                                                now: event.done != true, failed: event.failed == true))
            }
        case "text":
            guard let words = event.text, !words.isEmpty else { return }
            if event.apart == true || answer.bits.last.map({ $0.tool != nil }) ?? true { answer.bits.append(AssistantBit()) }
            await say(words, in: answer.bits[answer.bits.count - 1])
        case "steered":
            if let index = waiting.firstIndex(where: { $0.text == event.text }) { waiting.remove(at: index) }
            // Two things were added at once: one answer comes to both, and none between them.
            if answer.bits.isEmpty { turns.removeLast() }
            turns += [.asked(event.text ?? ""), AssistantTurn(mine: false)]
            face.mood.set(.thinking)
        case "done":
            answer.note = event.note
        case "error":
            (answer.note, answer.failed) = (event.message, true)
        default:
            break
        }
    }

    /// A few letters at a time, the mouth going as they come, with a breath where a sentence
    /// takes one. The further behind it is, the faster it talks and the shorter it breathes.
    private func say(_ words: String, in bit: AssistantBit) async {
        bit.speech.add(words)
        face.mood.set(.talking)
        var open = true
        while !bit.speech.isAllSaid {
            if hurry {
                unsaid -= bit.speech.advance(.max)
                break
            }
            let (step, breath) = bit.speech.breath(within: max(3, unsaid / 40))
            unsaid -= bit.speech.advance(step)
            face.mood.mouth = open && breath == 0
            open.toggle()
            await pause(66 + Int(Double(breath) * max(0, 1 - Double(unsaid) / 400)))
        }
        face.mood.mouth = false
    }

    /// So many thousandths of a second, or until the rest is wanted at once.
    private func pause(_ length: Int) async {
        var left = Double(length) * pace
        guard left > 0 else { return await Task.yield() }
        while left > 0, !hurry || !busy {
            try? await Task.sleep(for: .milliseconds(min(left, 66)))
            if Task.isCancelled { return }
            left -= 66
        }
    }
}

/// Asks the system for a little time after the app is left, while it is held: an answer is
/// told over a connection, and a glance at another app would otherwise be the end of it.
private final class StaysAwake {
    #if os(iOS)
    private var task = UIBackgroundTaskIdentifier.invalid

    init() {
        task = UIApplication.shared.beginBackgroundTask(withName: "Assistant") { [weak self] in
            MainActor.assumeIsolated { self?.end() }
        }
    }

    func end() {
        guard task != .invalid else { return }
        UIApplication.shared.endBackgroundTask(task)
        task = .invalid
    }
    #else
    func end() {}
    #endif
}
