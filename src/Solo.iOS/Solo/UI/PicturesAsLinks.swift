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
            guard let mark = mark(of: image) else { return }
            done += rest[..<mark.lowerBound]
            rest = rest[mark.upperBound...]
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

        /// Where a picture begins. The same marks come before it now and then as no more than words, with
        /// a backslash or with nothing after them that makes a picture of them.
        private func mark(of image: Markdown.Image) -> Range<Substring.Index>? {
            let marks = rest.ranges(of: "![").filter { mark in
                rest[..<mark.lowerBound].reversed().prefix { $0 == "\\" }.count.isMultiple(of: 2)
            }
            let plainly = "\(image.plainText)](\(image.source ?? "")"
            return marks.first { mark in
                guard marks.count > 1, !rest[mark.upperBound...].hasPrefix(plainly) else { return true }
                // The parser's to say again, of what is left from there on.
                var first: (any Markup)? = Document(parsing: String(rest[mark.lowerBound...]))
                while let one = first {
                    if let found = one as? Markdown.Image { return found.source == image.source && found.plainText == image.plainText }
                    first = one.child(at: 0)
                }
                return false
            } ?? marks.first
        }

        /// Where the picture that has just begun is over: after its address and what may be said of it, or
        /// after the name of an address that is given somewhere else.
        private func end(of image: Markdown.Image) -> Substring.Index? {
            var depth = 0, escaped = false
            let label = rest.firstIndex { letter in
                if escaped { escaped = false; return false }
                switch letter {
                case "\\": escaped = true
                case "[": depth += 1
                case "]" where depth == 0: return true
                case "]": depth -= 1
                default: break
                }
                return false
            }
            guard let label, let source = image.source else { return nil }
            let after = rest[rest.index(after: label)...]
            guard after.first == "(" else {
                return after.prefixMatch(of: /\[[^\]]*\]/)?.range.upperBound ?? after.startIndex
            }
            guard let opened = after.prefixMatch(of: /\(\s*<?/), after[opened.range.upperBound...].hasPrefix(source) else { return nil }
            let address = after.index(opened.range.upperBound, offsetBy: source.count)
            return after[address...].prefixMatch(of: /\s*>?\s*(?:"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|\((?:\\.|[^)\\])*\))?\s*\)/)?.range.upperBound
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
