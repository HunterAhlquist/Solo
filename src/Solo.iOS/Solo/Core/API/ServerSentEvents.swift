import Foundation

/// One event of a `text/event-stream`: its name, and what it carries.
nonisolated struct ServerSentEvent: Sendable, Equatable {
    var type: String
    var data: String
}

/// Puts events together from the bytes they come in. By the byte and not by the line: the line
/// is what ends an event, an empty one, and Foundation's sequence of lines leaves those out.
nonisolated struct ServerSentEventReader {
    private var line: [UInt8] = []
    private var type = ""
    private var data: [String] = []
    private var afterReturn = false

    /// Takes the next byte. An event, when that byte was the end of one.
    mutating func take(_ byte: UInt8) -> ServerSentEvent? {
        // A line ends in a return, a line feed, or the one and then the other.
        defer { afterReturn = byte == 0x0D }
        if byte == 0x0A, afterReturn { return nil }
        guard byte == 0x0A || byte == 0x0D else {
            line.append(byte)
            return nil
        }
        defer { line.removeAll(keepingCapacity: true) }
        guard !line.isEmpty else {
            defer { (type, data) = ("", []) }
            return data.isEmpty ? nil : ServerSentEvent(type: type.isEmpty ? "message" : type, data: data.joined(separator: "\n"))
        }
        let text = String(decoding: line, as: UTF8.self)
        let colon = text.firstIndex(of: ":") ?? text.endIndex
        var value = text[colon...].dropFirst()
        if value.first == " " { value = value.dropFirst() }
        switch text[..<colon] {
        case "event": type = String(value)
        case "data": data.append(String(value))
        // An id, a time to wait before trying again, or a comment.
        default: break
        }
        return nil
    }
}
