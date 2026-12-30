import Foundation

// The Assistant's wire types and endpoints (api/ext/mcp/assistant/…). It is part of the MCP
// extension, which is called Solo AI since it has this.

/// Whether there is an assistant to talk to: someone has to have given the instance a model.
nonisolated struct AssistantStatus: Codable, Sendable {
    var available: Bool
    /// None from an instance whose extension is from before there was one.
    var notice: AssistantNotice?
}

/// What someone has to be told, and accept, before they ask anything. The words are the
/// instance's, so that what was accepted is the same in every app.
nonisolated struct AssistantNotice: Codable, Sendable, Equatable {
    var id: String
    var title: String
    var points: [String]
    /// What stays in view in the chat from then on.
    var reminder: String
    var accepted: Bool
}

nonisolated struct AssistantConversation: Codable, Hashable, Sendable, Identifiable {
    var id: UUID
    var title: String
    var lastMessageAt: Date
}

nonisolated struct AssistantConversationDetail: Codable, Sendable {
    var id: UUID
    var title: String
    var messages: [AssistantMessage]
}

nonisolated struct AssistantMessage: Codable, Sendable, Identifiable {
    struct Part: Codable, Sendable {
        var text: String
        /// The tool that was used, where the part is one being used and not something said.
        var tool: String?
        var failed: Bool?
    }

    var id: UUID
    var fromUser: Bool
    var parts: [Part]
    /// Complete, Stopped or Failed.
    var state: String
    var note: String?
}

/// Any one of the things told while a question is answered. Which of these it carries goes with its type.
nonisolated struct AssistantEvent: Decodable, Sendable, Equatable {
    var type = ""
    var conversationId: UUID?
    var messageId: UUID?
    var id: String?
    var tool: String?
    var text: String?
    var apart: Bool?
    var done: Bool?
    var failed: Bool?
    var note: String?
    var message: String?
    /// What to keep in view of the model that answers, which may be another by now.
    var reminder: String?

    private enum CodingKeys: String, CodingKey { case conversationId, messageId, id, tool, text, apart, done, failed, note, message, reminder }

    init(type: String, text: String? = nil) { (self.type, self.text) = (type, text) }

    init(_ event: ServerSentEvent) throws {
        self = try SoloJSON.decoder.decode(AssistantEvent.self, from: Data(event.data.utf8))
        type = event.type
    }
}

nonisolated private struct AssistantQuestion: Encodable, Sendable {
    var conversationId: UUID?
    var text: String
    /// The page it was asked from, as its address on the web: the server knows pages by that.
    var page: String?
    /// The answer that something is added to, as `started` named it. Too late for that one, it is
    /// refused, and not added to the next.
    var messageId: UUID?
    /// The notice in view when it was asked. It isn't answered by anybody else than that names.
    var notice: String?
}

extension APIClient {
    private static let assistant = "api/ext/mcp/assistant"

    /// An instance whose extension is from before there was an assistant has none, like one that was never given a model.
    func assistantStatus() async throws -> AssistantStatus {
        do {
            return try await send("GET", Self.assistant)
        } catch let error as APIError where error.isNotFound || error.status == 503 {
            return AssistantStatus(available: false)
        }
    }

    func assistantAccept(_ notice: String) async throws { try await send("POST", "\(Self.assistant)/consent", body: ["notice": notice]) }

    // None of these is kept on the device, as `get` would keep it: it is a private conversation.
    func assistantConversations() async throws -> [AssistantConversation] { try await send("GET", "\(Self.assistant)/conversations") }

    func assistantConversation(_ id: UUID) async throws -> AssistantConversationDetail {
        try await send("GET", "\(Self.assistant)/conversations/\(id.api)")
    }

    func assistantForget(_ id: UUID) async throws { try await send("DELETE", "\(Self.assistant)/conversations/\(id.api)") }

    func assistantSteer(_ conversation: UUID, answer: UUID?, _ text: String) async throws {
        try await send("POST", "\(Self.assistant)/steer", body: AssistantQuestion(conversationId: conversation, text: text, messageId: answer))
    }

    /// Asks, and gives what the server tells of the answer as it is made. Cancelling the task it is read in stops the answer.
    func assistantAsk(_ conversation: UUID?, _ text: String, page: String?, notice: String?) -> AsyncThrowingStream<AssistantEvent, any Error> {
        let told = events("POST", "\(Self.assistant)/ask", body: AssistantQuestion(conversationId: conversation, text: text, page: page, notice: notice))
        return AsyncThrowingStream { continuation in
            let reading = Task {
                do {
                    for try await event in told where event.type != "ping" {
                        continuation.yield(try AssistantEvent(event))
                    }
                    continuation.finish()
                } catch {
                    continuation.finish(throwing: error)
                }
            }
            continuation.onTermination = { _ in reading.cancel() }
        }
    }
}

extension Route {
    /// The page's address on the web, where it is one a question can be about.
    nonisolated var assistantPage: String? {
        switch self {
        case .project(let alias): "/projects/\(alias)"
        case .board(let project, let board, _): "/projects/\(project)/boards/\(board)"
        case .roadmap(let project, let id): "/projects/\(project)/roadmaps/\(id.api)"
        case .designDocs(_, _, let note?): "/docs/note/\(note.api)"
        case .designDocs(let project, let vault, nil): "/docs/\(project)/\(vault.api)"
        case .pluginPage(let path, _, _): path.hasPrefix("/") ? path : "/\(path)"
        default: nil
        }
    }
}

/// A picture for each thing the Assistant looks up, so that a list of them can be read at a glance.
nonisolated enum AssistantTools {
    static func symbol(for tool: String) -> String {
        switch tool {
        case "get_me": "person"
        case "list_projects": "square.grid.2x2"
        case "get_project_overview": "checklist"
        case "list_members": "person.2"
        case "list_boards": "rectangle.split.3x1"
        case "list_epics": "flag"
        case "list_epic_groups": "square.stack.3d.up"
        case "list_labels": "tag"
        case "list_tasks": "list.bullet"
        case "get_task": "doc.text"
        case "list_task_comments": "text.bubble"
        case "list_design_docs": "books.vertical"
        case "search_design_docs": "text.magnifyingglass"
        case "read_design_doc": "book"
        case "view_design_doc_picture": "photo"
        // One that a newer instance has and this app hasn't heard of.
        default: "magnifyingglass"
        }
    }
}
