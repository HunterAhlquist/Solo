import Foundation

/// One event of a `text/event-stream`: its name, and what it carries.
nonisolated struct ServerSentEvent: Sendable, Equatable {
    var type: String
    var data: String
}

/// Puts events together from the bytes they come in. By the byte and not by the line: the line
/// is what ends an event, an empty one, and Foundation's sequence of lines leaves those out.
nonisolated struct ServerSentEventReader {
    static let defaultMaxEventBytes = 4 * 1024 * 1024

    let maxEventBytes: Int
    private(set) var overflowed = false
    private var line: [UInt8] = []
    private var type = ""
    private var data: [String] = []
    private var dataBytes = 0
    private var afterReturn = false

    init(maxEventBytes: Int = Self.defaultMaxEventBytes) {
        self.maxEventBytes = maxEventBytes
    }

    /// Takes the next byte. An event, when that byte was the end of one.
    mutating func take(_ byte: UInt8) -> ServerSentEvent? {
        // A line ends in a return, a line feed, or the one and then the other.
        defer { afterReturn = byte == 0x0D }
        if byte == 0x0A, afterReturn { return nil }
        guard byte == 0x0A || byte == 0x0D else {
            if !overflowed {
                if dataBytes + line.count + 1 > maxEventBytes {
                    overflowed = true
                    line.removeAll(keepingCapacity: false)
                    data.removeAll(keepingCapacity: false)
                } else {
                    line.append(byte)
                }
            }
            return nil
        }
        defer { line.removeAll(keepingCapacity: true) }
        guard !line.isEmpty else {
            defer { (type, data, dataBytes) = ("", [], 0) }
            if overflowed {
                return nil
            }
            return data.isEmpty ? nil : ServerSentEvent(type: type.isEmpty ? "message" : type, data: data.joined(separator: "\n"))
        }
        if overflowed {
            return nil
        }
        let text = String(decoding: line, as: UTF8.self)
        let colon = text.firstIndex(of: ":") ?? text.endIndex
        var value = text[colon...].dropFirst()
        if value.first == " " { value = value.dropFirst() }
        switch text[..<colon] {
        case "event":
            type = String(value)
        case "data":
            let part = String(value)
            dataBytes += part.utf8.count
            if dataBytes > maxEventBytes {
                overflowed = true
                data.removeAll(keepingCapacity: false)
            } else {
                data.append(part)
            }
        // An id, a time to wait before trying again, or a comment.
        default:
            break
        }
        return nil
    }
}
