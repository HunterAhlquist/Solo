import Foundation
import simd
import SwiftUI
import Testing
@testable import Solo

@Suite struct ServerSentEventTests {
    private func read(_ text: String) -> [ServerSentEvent] {
        var reader = ServerSentEventReader()
        return text.utf8.compactMap { reader.take($0) }
    }

    @Test func anEmptyLineEndsAnEvent() {
        #expect(read("event: text\ndata: {\"text\":\"Hé\"}\n\nevent: done\ndata: {}\n\n") ==
            [ServerSentEvent(type: "text", data: "{\"text\":\"Hé\"}"), ServerSentEvent(type: "done", data: "{}")])
    }

    /// A proxy may have made returns of the line feeds, and an event cut off is none.
    @Test func linesEndInAnyOfTheThreeWays() {
        let one = ServerSentEvent(type: "a", data: "1")
        #expect(read("event: a\r\ndata: 1\r\n\r\n") == [one])
        #expect(read("event: a\rdata: 1\r\r") == [one])
        #expect(read("event: a\ndata: 1\n").isEmpty)
    }

    @Test func commentsAndIdsAreNoneOfIt() {
        #expect(read(": hello\nid: 4\nretry: 10\n\ndata: a\ndata:b\n\n") == [ServerSentEvent(type: "message", data: "a\nb")])
    }

    @Test func anAnswersEventsAreRead() throws {
        let event = try AssistantEvent(ServerSentEvent(type: "tool", data: #"{"id":"c1","tool":"list_boards","text":"Read the boards","done":true,"failed":false}"#))
        #expect(event.type == "tool" && event.id == "c1" && event.tool == "list_boards" && event.done == true)
    }
}

@Suite struct AssistantSpeechTests {
    @Test func aLinkIsSaidWhole() {
        var speech = AssistantSpeech()
        speech.add("See ||DMD-PW26-2|| now")
        #expect(speech.advance(6) == 18)
        #expect(speech.said == "See ||DMD-PW26-2||")
    }

    @Test func openEmphasisIsClosed() {
        var speech = AssistantSpeech()
        speech.add("Do **the board** and `this` first")
        speech.advance(8)
        #expect(speech.said == "Do **the**")
        // 23 letters: as far as the "t" of the code.
        speech.advance(15)
        #expect(speech.said == "Do **the board** and `t`")
        speech.advance(100)
        #expect(speech.isAllSaid && speech.said == speech.text)
    }

    @Test func itBreathesAfterASentenceAndNotInANumber() {
        var speech = AssistantSpeech()
        speech.add("Yes. It is 1.5 long, so")
        #expect(speech.breath(within: 6) == (4, 320))
        speech.advance(4)
        #expect(speech.breath(within: 10) == (10, 0))
        speech.advance(10)
        #expect(speech.breath(within: 8) == (6, 150))
    }

    /// An emoji made of several is one letter, and adding to it later doesn't lose the place.
    @Test func lettersAreWholeOnes() {
        var speech = AssistantSpeech()
        speech.add("👩‍👩‍👧 hi")
        speech.advance(1)
        #expect(speech.said == "👩‍👩‍👧")
        speech.add(" there")
        #expect(speech.said == "👩‍👩‍👧")
    }
}

@Suite struct AssistantFaceTests {
    @Test func thinkingFacesNeverRepeatAndLastASecondOrTwo() {
        var mood = FaceMood()
        mood.set(.thinking, at: 0)
        var last = mood.look(at: 0), since = 0.0
        for frame in 1...6000 {
            let now = Double(frame) / 60, pose = mood.look(at: now)
            guard pose != last else { continue }
            #expect(now - since >= 1 - 0.02 && now - since <= 2 + 0.02)
            (last, since) = (pose, now)
        }
        #expect(since > 90)
    }

    @Test func onlyAFaceWithNothingToDoMindsBeingHeld() {
        for (mood, poked) in [(FaceMood.Mood.idle, true), (.smile, true), (.thinking, false), (.talking, false), (.remembering, false)] {
            var face = FaceMood()
            if mood != .smile { face.set(mood, at: 0) }
            face.grab()
            #expect((face.look(at: 0.1) == .tap) == poked)
            face.release(at: 0.1)
            #expect((face.look(at: 1) == .tap) == poked)
            #expect(face.look(at: 2.2) != .tap)
        }
    }

    @Test func thePosesAreInTheDrawing() throws {
        let sheet = try #require(Guy.sheet)
        #expect(sheet.tags["Thinking"]?.count == Guy.thoughts)
        let frames = (0..<Guy.thoughts).map { Guy.frame(for: .thinking($0), in: sheet) } + [Guy.frame(for: .remembering, in: sheet)]
        #expect(Set(frames).count == Guy.thoughts + 1 && !frames.contains(Guy.frame(for: .smile, in: sheet)))
    }

    /// Where a camera in the middle of the window has a point of a face that is off to one side,
    /// worked out from the eye, and where the slant puts it for a camera looking straight at it.
    @Test(arguments: [SIMD2<Float>(0, 0), [2.2, 0], [-1.5, 0], [0.8, -1.9], [3, 1.2]])
    func offToOneSideItIsSeenFromTheMiddle(aside: SIMD2<Float>) {
        let eye = StageRig.distance, slant = Slant(aside / eye)
        for point in [SIMD3<Float>(0.1, 0.05, 0.08), [-0.2, 0.1, -0.06], [0, -0.1, 0]] {
            let seen = (SIMD2(point.x, point.y) + aside) * eye / (eye - point.z) - aside
            let put = slant.outer.act(slant.scale * slant.inner.act(point))
            #expect(simd_distance(SIMD2(put.x, put.y) * eye / (eye - put.z), seen) < 0.0001)
        }
    }

    @Test func letGoItComesBack() {
        var body = FaceBody()
        let level = simd_quatf(ix: 0, iy: 0, iz: 0, r: 1)
        body.held = SIMD3(3, 2, 0)
        for _ in 0..<60 { body.step(1.0 / 60, tilt: level, flat: 0, still: true) }
        #expect(simd_length(body.position) > 1)
        body.held = nil
        for _ in 0..<240 { body.step(1.0 / 60, tilt: level, flat: 0, still: true) }
        #expect(simd_length(body.position) < 0.05)
    }

    /// The bubble keeps to the room it is given, as speech and as a thought and on the way.
    @Test func theBubbleStaysInItsRoom() {
        let room = CGRect(x: 0, y: 0, width: 300, height: 500)
        for thought in [0, 0.4, 1.0] {
            let path = AssistantBubble(thought: thought, tailUp: 60).path(in: room)
            #expect(room.insetBy(dx: -0.5, dy: -0.5).contains(path.boundingRect))
            #expect(path.contains(CGPoint(x: 150, y: 250)))
        }
        // Its point goes most of the way across what is kept for it, beyond what the bumps need.
        let point = AssistantBubble(thought: 0, tailUp: 60).path(in: room).boundingRect.maxX
        #expect(point > room.maxX - AssistantBubble.bump.high - 1 && point <= room.maxX - AssistantBubble.bump.high)
    }
}

/// An instance that answers as it is told to.
@MainActor private final class ScriptedInstance: AssistantServing {
    var available = true
    var unreachable = false
    var past: [AssistantConversation] = []
    var asked: [(UUID?, String, String?)] = []
    var steered: [String] = []
    var forgotten: [UUID] = []
    var steerFails = false
    var forgetsSlowly = false
    private(set) var forgetting: CheckedContinuation<Void, any Error>?
    private var telling: [AsyncThrowingStream<AssistantEvent, any Error>.Continuation] = []
    static let conversation = UUID()

    func assistantStatus() async throws -> AssistantStatus {
        if unreachable { throw URLError(.notConnectedToInternet) }
        return AssistantStatus(available: available)
    }
    func assistantConversations() async throws -> [AssistantConversation] {
        if unreachable { throw URLError(.notConnectedToInternet) }
        return past
    }
    func assistantConversation(_ id: UUID) async throws -> AssistantConversationDetail {
        AssistantConversationDetail(id: id, title: "Before", messages: [
            AssistantMessage(id: UUID(), fromUser: true, parts: [.init(text: "What next?")], state: "Complete"),
            AssistantMessage(id: UUID(), fromUser: false, parts: [.init(text: "Read your projects", tool: "list_projects"), .init(text: "Rest.")], state: "Stopped"),
        ])
    }
    func assistantForget(_ id: UUID) async throws {
        forgotten.append(id)
        guard forgetsSlowly else { return }
        try await withCheckedThrowingContinuation { forgetting = $0 }
    }
    func assistantSteer(_ conversation: UUID, _ text: String) async throws {
        steered.append(text)
        if steerFails { throw URLError(.badServerResponse) }
    }
    func assistantAsk(_ conversation: UUID?, _ text: String, page: String?) -> AsyncThrowingStream<AssistantEvent, any Error> {
        asked.append((conversation, text, page))
        return AsyncThrowingStream { telling.append($0) }
    }

    func tell(_ type: String, _ text: String? = nil) {
        var event = AssistantEvent(type: type, text: text)
        if type == "started" { event.conversationId = Self.conversation }
        telling.last?.yield(event)
    }
    func hangUp(_ error: (any Error)? = nil) { telling.last?.finish(throwing: error) }
}

@Suite @MainActor struct AssistantChatTests {
    private let instance = ScriptedInstance()
    private let chat: AssistantChat

    init() { chat = AssistantChat(server: instance, pace: 0) }

    /// Until it is so, or for as long as it could reasonably take.
    private func until(_ what: () -> Bool, _ location: SourceLocation = #_sourceLocation) async {
        for _ in 0..<2000 where !what() { try? await Task.sleep(for: .milliseconds(1)) }
        #expect(what(), sourceLocation: location)
    }

    private func ask(_ text: String) async {
        let before = instance.asked.count
        chat.draft = text
        chat.send()
        await until { instance.asked.count == before + 1 }
    }

    @Test func itIsThereOnlyWithAModel() async {
        await chat.load(installed: false)
        #expect(!chat.available)
        await chat.load(installed: true)
        #expect(chat.available)
        // Out of reach for a moment, it doesn't come and go.
        instance.unreachable = true
        await chat.load(installed: true)
        #expect(chat.available)
        (instance.unreachable, instance.available) = (false, false)
        await chat.load(installed: true)
        #expect(!chat.available)
    }

    @Test func aGreetingGoesWithTheFirstQuestion() async {
        chat.open()
        await until { chat.greeting.map(AssistantChat.greetings.contains) ?? false && chat.face.mood.now == .idle }
        chat.page = { "/projects/DMD" }
        await ask("What next?")
        #expect(chat.greeting == nil && chat.busy && chat.draft.isEmpty)
        #expect(instance.asked[0].0 == nil && instance.asked[0].1 == "What next?" && instance.asked[0].2 == "/projects/DMD")
        instance.tell("started")
        instance.tell("text", "This, and then **that**.")
        instance.tell("done")
        instance.hangUp()
        await until { !chat.busy }
        #expect(chat.turns.map(\.words) == ["What next?", "This, and then **that**."])
        #expect(chat.conversation == ScriptedInstance.conversation && chat.face.mood.now == .idle)
        // The next goes on with it.
        await ask("And after?")
        #expect(instance.asked[1].0 == ScriptedInstance.conversation)
        instance.hangUp()
    }

    @Test func anOpenTaskIsAskedAboutBeforeThePageBehindIt() async {
        chat.page = { "/projects/DMD/boards/PW26" }
        chat.looking = (UUID(), "/projects/DMD/boards/PW26?task=2")
        await ask("This one?")
        #expect(instance.asked[0].2 == "/projects/DMD/boards/PW26?task=2")
        instance.hangUp()
    }

    @Test func withNothingWrittenItStops() async {
        await ask("Go on")
        instance.tell("started")
        instance.tell("text", "One thing.")
        await until { chat.turns.last?.words == "One thing." }
        chat.send()
        await until { !chat.busy }
        #expect(chat.turns.last?.note == "Stopped." && chat.turns.last?.failed == false)
    }

    @Test func whatIsAddedGoesIntoTheAnswer() async {
        await ask("Go on")
        instance.tell("started")
        await until { chat.conversation != nil }
        chat.draft = "only mine"
        chat.send()
        #expect(chat.waiting.map(\.text) == ["only mine"] && chat.draft.isEmpty)
        await until { instance.steered == ["only mine"] }
        instance.tell("steered", "only mine")
        instance.tell("text", "Yours, then.")
        instance.tell("done")
        instance.hangUp()
        await until { !chat.busy }
        #expect(chat.waiting.isEmpty && chat.turns.map(\.mine) == [true, false, true, false])
        #expect(instance.asked.count == 1)
    }

    /// In a chat that has begun there is somewhere to add it to before the instance says it has the
    /// question. Added then and again when it does, it would be in the answer twice.
    @Test func whatIsAddedEarlyIsAddedOnce() async {
        await ask("Go on")
        instance.tell("started")
        instance.tell("done")
        instance.hangUp()
        await until { !chat.busy }
        await ask("And after?")
        chat.draft = "only mine"
        chat.send()
        // Long enough for it to have been sent, if it were going to be.
        for _ in 0..<20 { await Task.yield() }
        #expect(instance.steered.isEmpty && chat.waiting.map(\.text) == ["only mine"])
        instance.tell("started")
        // Told in order: once this is said, whatever was to be added has been.
        instance.tell("text", "Yours, then.")
        await until { chat.turns.last?.words == "Yours, then." }
        #expect(instance.steered == ["only mine"])
        chat.draft = "and this"
        chat.send()
        await until { instance.steered.count == 2 }
        #expect(instance.steered == ["only mine", "and this"])
        chat.end()
    }

    @Test(arguments: [true, false])
    func whatIsAskedWhileTheChatBeforeItIsDeletedBeginsAnother(deleted: Bool) async {
        let one = AssistantConversation(id: UUID(), title: "Before", lastMessageAt: .now)
        instance.past = [one]
        instance.forgetsSlowly = true
        chat.open()
        chat.remember()
        await chat.recall(one)
        chat.remember()
        let forgetting = Task { await chat.forget(one) }
        await until { instance.forgetting != nil }
        chat.back()
        await ask("What next?")
        if deleted { instance.forgetting?.resume() } else { instance.forgetting?.resume(throwing: URLError(.timedOut)) }
        await forgetting.value
        instance.tell("started")
        instance.tell("text", "The dragon.")
        instance.tell("done")
        instance.hangUp()
        await until { !chat.busy }
        #expect(instance.asked.map(\.0) == [nil])
        #expect(chat.turns.map(\.words) == ["What next?", "The dragon."])
        #expect(chat.conversation == ScriptedInstance.conversation)
    }

    @Test func oneThatCouldNotBeDeletedIsStillThere() async {
        let one = AssistantConversation(id: UUID(), title: "Before", lastMessageAt: .now)
        instance.past = [one]
        instance.forgetsSlowly = true
        chat.open()
        chat.remember()
        await chat.recall(one)
        chat.remember()
        let forgetting = Task { await chat.forget(one) }
        await until { instance.forgetting != nil }
        instance.forgetting?.resume(throwing: URLError(.timedOut))
        await forgetting.value
        #expect(chat.conversation == one.id && chat.turns.count == 2 && chat.pastProblem != nil)
    }

    /// Too late for this answer, it is the next question.
    @Test func whatWasNotTakenInIsAskedNext() async {
        instance.steerFails = true
        await ask("Go on")
        instance.tell("started")
        await until { chat.conversation != nil }
        chat.draft = "and this"
        chat.send()
        await until { !instance.steered.isEmpty }
        instance.tell("text", "Done.")
        instance.tell("done")
        instance.hangUp()
        await until { instance.asked.count == 2 }
        #expect(instance.asked[1].1 == "and this" && chat.busy)
        instance.tell("done")
        instance.hangUp()
        await until { !chat.busy }
    }

    @Test func aQuestionThatWasRefusedIsGivenBack() async {
        await ask("Go on")
        instance.hangUp(URLError(.cannotConnectToHost))
        await until { !chat.busy }
        #expect(chat.turns.isEmpty && chat.draft == "Go on" && chat.refusal != nil)
    }

    @Test func aConnectionThatIsLostSaysSo() async {
        await ask("Go on")
        instance.tell("started")
        instance.tell("text", "One")
        instance.hangUp(URLError(.networkConnectionLost))
        await until { !chat.busy }
        #expect(chat.turns.last?.failed == true && chat.turns.last?.words == "One" && chat.draft.isEmpty)
    }

    @Test func anOldOneIsOpenedAndDeleted() async {
        let one = AssistantConversation(id: UUID(), title: "Before", lastMessageAt: .now)
        instance.past = [one]
        chat.open()
        chat.remember()
        #expect(chat.remembering && chat.face.mood.now == .remembering)
        await until { chat.past == [one] }
        await chat.recall(one)
        #expect(!chat.remembering && chat.conversation == one.id && chat.greeting == nil)
        #expect(chat.turns.count == 2 && chat.turns[1].words == "Rest." && chat.turns[1].note == "Stopped.")
        chat.remember()
        await until { chat.past != nil }
        await chat.forget(one)
        #expect(instance.forgotten == [one.id] && chat.past == [] && chat.turns.isEmpty && chat.conversation == nil)
    }

    @Test func whileItAnswersThereIsNoLeavingForAnother() async {
        await ask("Go on")
        chat.remember()
        chat.begin()
        #expect(!chat.remembering && chat.turns.count == 2)
        instance.hangUp()
    }
}

@Suite @MainActor struct AssistantPlaceTests {
    @Test func theInboxGivesUpItsTab() {
        let navigator = Navigator()
        navigator.tab = .inbox
        navigator.inboxIsPage = true
        #expect(navigator.tab == .work && navigator[.work] == [.inbox])
        navigator.tab = .projects
        navigator.open(.inbox)
        #expect(navigator.tab == .projects && navigator[.projects].last == .inbox)
        // Once is enough.
        navigator.open(.inbox)
        #expect(navigator[.projects].filter { $0 == .inbox }.count == 1)
    }

    @Test func fromTheAssistantItOpensWhereThatWasComeToFrom() {
        let navigator = Navigator()
        navigator.inboxIsPage = true
        navigator.tab = .projects
        navigator.tab = .assistant
        navigator.open(.inbox)
        #expect(navigator.tab == .projects && navigator[.projects].last == .inbox)
    }

    @Test func aQuestionIsAboutThePageBefore() {
        let navigator = Navigator()
        navigator.tab = .projects
        navigator[.projects] = [.project(alias: "DMD")]
        navigator.tab = .assistant
        #expect(navigator.asked == .project(alias: "DMD") && navigator.asked?.assistantPage == "/projects/DMD")
        navigator.leaveAssistant()
        #expect(navigator.tab == .projects)
    }

    @Test func withoutAnAssistantTheInboxIsATab() {
        let navigator = Navigator()
        navigator.open(.inbox)
        #expect(navigator.tab == .inbox && navigator[.inbox].isEmpty)
    }
}
