import Foundation
import Markdown

/// Markdown with each of its pictures made a link to itself, as the web client has it where a
/// picture isn't to be fetched.
///
/// What is a picture is the parser's to say: the same marks in code are code. It says it in the
/// order they come in and not reliably where, so each is looked for from the last one on.
nonisolated enum PicturesAsLinks {
    static func rewrite(_ text: String) -> String {
        guard text.contains("![") else { return text }
        var finder = Finder(text: text)
        finder.visit(Document(parsing: text))
        return finder.done + finder.rest
    }

    private struct Finder: MarkupWalker {
        var done = ""
        var rest: Substring

        init(text: String) { rest = text[...] }

        mutating func visitCodeBlock(_ block: CodeBlock) {
            for line in block.code.split(separator: "\n") where line.contains("![") { pass(line.trimmingCharacters(in: .whitespaces)) }
        }

        mutating func visitInlineCode(_ code: InlineCode) {
            if code.code.contains("![") { pass(code.code) }
        }

        mutating func visitHTMLBlock(_ html: HTMLBlock) {
            for line in html.rawHTML.split(separator: "\n") where line.contains("![") { pass(line.trimmingCharacters(in: .whitespaces)) }
        }

        mutating func visitImage(_ image: Markdown.Image) {
            // One that was only written about, with a backslash before it, comes first now and then.
            while let mark = rest.range(of: "![") {
                let escaped = rest[..<mark.lowerBound].reversed().prefix { $0 == "\\" }.count % 2 == 1
                done += rest[..<mark.lowerBound]
                rest = rest[mark.upperBound...]
                if !escaped { break }
                done += "!["
            }
            let label = image.plainText.trimmingCharacters(in: .whitespacesAndNewlines)
            let source = image.source ?? ""
            if isInLink(image), let end = end(of: image) {
                // A link can't hold another. Where the outer one goes is what counts.
                done += Self.plain(label.isEmpty ? source : label)
                rest = rest[end...]
            } else {
                done += "[" + (label.isEmpty ? Self.plain(source) : "")
            }
        }

        /// Where the picture that has just begun is over: after the address, and what may be said of it.
        private func end(of image: Markdown.Image) -> Substring.Index? {
            guard let source = image.source, let address = rest.range(of: source),
                  let close = rest[address.upperBound...].prefixMatch(of: /[^)"']*(?:"[^"]*"|'[^']*')?\s*\)/) else { return nil }
            return close.range.upperBound
        }

        private func isInLink(_ markup: any Markup) -> Bool {
            var parent = markup.parent
            while let one = parent {
                if one is Markdown.Link { return true }
                parent = one.parent
            }
            return false
        }

        private mutating func pass(_ code: String) {
            guard let found = rest.range(of: code) else { return }
            done += rest[..<found.upperBound]
            rest = rest[found.upperBound...]
        }

        private static func plain(_ label: String) -> String {
            label.replacing(/[\\\[\]*_`<>|]/) { "\\" + $0.output }
        }
    }
}
