import Foundation
import Markdown

// What a note's Markdown looks like while it is being edited: which runs are
// bold, which lines are headings, and which pieces of syntax step out of the
// way until the caret comes near — the editor's "live preview".
//
// The structure comes from swift-markdown's syntax tree, the same CommonMark
// and GFM grammar the web editor parses with, so the two agree on what is a
// heading or a list. The three things a note adds to Markdown — `[[links]]`,
// `![[embeds]]` and `==highlights==` — are found on top of it.

/// One styled run of a note's source.
nonisolated struct LiveSpan: Equatable, Sendable {
    enum Kind: Equatable, Sendable {
        case heading(Int)
        case strong, emphasis, strike, highlight
        /// Inline code, its backticks included.
        case code
        /// The lines of a fenced or indented block, fences included.
        case codeBlock
        case table
        case link
        /// Where a link leads, over the same run as its `.link`: an address, or `wiki:` and a note's name.
        case destination(String)
        /// The lines of a block quote, with how deeply it is nested.
        case quote(Int)
        /// A list item's first line; `prefix` is how far in its text starts, for wrapped lines to hang from.
        case listItem(prefix: Int)
        case bullet
        /// An unordered item's `-`, `*` or `+`, drawn as a bullet while the caret is elsewhere.
        case dot
        /// A task item's `[ ]` or `[x]`, drawn as a checkbox while the caret is elsewhere.
        case checkbox(Bool)
        /// The first line of a task item whose box is drawn; `shown` is how much of the line
        /// still shows before the box, for wrapped lines to hang from the text after it.
        case taskLine(shown: Int)
        /// Syntax left on show, dimmed.
        case syntax
        /// Syntax not shown while the caret is elsewhere.
        case hidden
        /// A code block's fence while the caret is outside the block: not shown, but its line stays as the block's edge.
        case foldedFence
        /// An embed's own text.
        case embed
        /// A line that is nothing but embeds, which can be drawn in its place: the line's own text.
        case media(String)
    }

    var range: NSRange
    var kind: Kind
}

/// Turns the tree's line-and-column positions, which count UTF-8 bytes, into
/// the UTF-16 offsets a text view counts in.
nonisolated struct SourceMap {
    let text: NSString
    /// Each line's start and the end of its contents, before the line break.
    private(set) var lines: [(start: Int, end: Int, ascii: Bool)] = []
    /// For a long line that isn't all ASCII, where each of its bytes is, by the line's start: counted
    /// from there for everything on it, one with thousands of links stopped the editor.
    private var bytes: [Int: [Int]] = [:]

    init(_ text: NSString) {
        self.text = text
        var start = 0, index = 0, ascii = true
        let length = text.length
        // Split as cmark splits: on \n, \r\n and \r, and on nothing else.
        while index < length {
            let unit = text.character(at: index)
            if unit == 10 || unit == 13 {
                lines.append((start, index, ascii))
                index += unit == 13 && index + 1 < length && text.character(at: index + 1) == 10 ? 2 : 1
                start = index
                ascii = true
            } else {
                if unit >= 0x80 { ascii = false }
                index += 1
            }
        }
        lines.append((start, length, ascii))
        for line in lines where !line.ascii && line.end - line.start > 200 {
            var places = [line.start], at = line.start
            while at < line.end {
                let next = step(at, before: line.end)
                at = next.index
                places.append(contentsOf: repeatElement(at, count: next.bytes))
            }
            bytes[line.start] = places
        }
    }

    /// The character after the one at a place on a line, and how many bytes that one is.
    private func step(_ index: Int, before end: Int) -> (index: Int, bytes: Int) {
        let unit = text.character(at: index)
        if UTF16.isLeadSurrogate(unit), index + 1 < end { return (index + 2, 4) }
        return (index + 1, unit < 0x80 ? 1 : unit < 0x800 ? 2 : 3)
    }

    func offset(_ location: SourceLocation) -> Int {
        guard location.line >= 1 else { return 0 }
        guard location.line <= lines.count else { return text.length }
        let line = lines[location.line - 1]
        let wanted = max(location.column - 1, 0)
        if line.ascii { return min(line.start + wanted, line.end) }
        if let places = bytes[line.start] { return wanted < places.count ? places[wanted] : line.end }
        var passed = 0, index = line.start
        while index < line.end, passed < wanted {
            let next = step(index, before: line.end)
            index = next.index
            passed += next.bytes
        }
        return index
    }

    func range(_ node: Markup) -> NSRange? {
        guard let range = node.range else { return nil }
        let start = offset(range.lowerBound), end = offset(range.upperBound)
        return end >= start ? NSRange(location: start, length: end - start) : nil
    }

    /// The correction for where the parser says a paragraph's inline nodes are.
    ///
    /// On every line after a paragraph's first the parser counts columns from
    /// where that line's own text begins — past any quote marks and indent —
    /// and then adds how far in the *first* line's text began. The two agree
    /// when every line is indented alike, and not otherwise: most often on a
    /// line that continues a list item or a quote without its indent or its
    /// `>`, where everything is reported that much to the right of where it is.
    final class InlineFix {
        let firstLine: Int
        /// How far in the paragraph's first line its text begins.
        let columnOffset: Int
        /// How many block quotes the paragraph is inside.
        let quotes: Int
        fileprivate var prefixes: [Int: Int] = [:]

        init?(_ block: Markup, quotes: Int) {
            guard let start = block.range?.lowerBound else { return nil }
            firstLine = start.line
            columnOffset = start.column - 1
            self.quotes = quotes
        }
    }

    /// How many characters of a line come before the paragraph's own text on
    /// it: the marks of the quotes it is in, and the white space it is indented by.
    private func prefix(ofLine number: Int, fix: InlineFix) -> Int {
        if let known = fix.prefixes[number] { return known }
        let line = lines[number - 1]
        var cursor = line.start
        func skipSpace() {
            while cursor < line.end, [32, 9].contains(text.character(at: cursor)) { cursor += 1 }
        }
        // A line may leave off the marks of the quotes it continues, but only from the inside out.
        for _ in 0..<fix.quotes {
            skipSpace()
            guard cursor < line.end, text.character(at: cursor) == 62 else { break }
            cursor += 1
        }
        skipSpace()
        fix.prefixes[number] = cursor - line.start
        return cursor - line.start
    }

    private func corrected(_ location: SourceLocation, fix: InlineFix) -> SourceLocation {
        guard location.line > fix.firstLine, location.line <= lines.count else { return location }
        var moved = location
        moved.column = max(location.column - fix.columnOffset + prefix(ofLine: location.line, fix: fix), 1)
        return moved
    }

    /// An inline node's range, corrected for the block it is in.
    func range(_ node: Markup, fix: InlineFix?) -> NSRange? {
        guard let fix else { return range(node) }
        guard let range = node.range else { return nil }
        let start = offset(corrected(range.lowerBound, fix: fix)), end = offset(corrected(range.upperBound, fix: fix))
        return end >= start ? NSRange(location: start, length: end - start) : nil
    }

    private func index(at offset: Int) -> Int {
        var low = 0, high = lines.count - 1
        while low < high {
            let middle = (low + high + 1) / 2
            if lines[middle].start <= offset { low = middle } else { high = middle - 1 }
        }
        return low
    }

    /// The contents of the line an offset is on.
    func line(at offset: Int) -> NSRange {
        let line = lines[index(at: offset)]
        return NSRange(location: line.start, length: line.end - line.start)
    }

    /// The contents of every line a range touches.
    func lines(in range: NSRange) -> [NSRange] {
        let first = index(at: range.location), last = index(at: max(range.location, NSMaxRange(range) - 1))
        return lines[first...last].map { NSRange(location: $0.start, length: $0.end - $0.start) }
    }
}

/// A note's source, parsed once, from which the spans for any caret position are read.
nonisolated struct LiveMarkdown {
    let source: NSString
    private let string: String
    private let map: SourceMap
    private let document: Document

    init(_ source: String) {
        string = source
        self.source = source as NSString
        map = SourceMap(source as NSString)
        document = Document(parsing: source, options: [])
    }

    /// Whether it is this text it was read from, to the letter: two strings are equal in Swift where
    /// an accent is written differently in each, and what follows it is in another place.
    func isOf(_ text: String) -> Bool { source.isEqual(to: text) }

    private static func regex(_ pattern: String) -> NSRegularExpression {
        // The patterns are literals below; one that didn't compile would be a mistake in this file.
        (try? NSRegularExpression(pattern: pattern)) ?? NSRegularExpression()
    }

    nonisolated(unsafe) private static let atx = regex(#"^ {0,3}#{1,6}(?:[ \t]+|$)"#)
    /// One dash and nothing else, under a line of text. CommonMark reads it as the underline of a
    /// setext heading, since an empty list item can't interrupt a paragraph — but while a note is
    /// written it is a bullet just begun, and the text above it flashed as a heading until the
    /// bullet had something in it. It is styled as the bullet it is about to be; `---` and longer
    /// still underline a heading. As the web editor has it (`startedBullet` in `markdown.js`).
    nonisolated(unsafe) private static let startedBullet = regex(#"^ {0,3}-[ \t]*$"#)
    nonisolated(unsafe) private static let quoteMark = regex(#"^ {0,3}(?:>[ \t]?)+"#)
    nonisolated(unsafe) private static let highlightStart = regex(#"(?<!=)==(?=[^\s=])"#)
    nonisolated(unsafe) private static let highlightEnd = regex(#"(?<=[^\s=])==(?!=)"#)
    /// A task item's marker: the list's own, then the box.
    nonisolated(unsafe) private static let task = regex(#"^(?:[-*+]|\d{1,9}[.)])[ \t]+(\[[ xX]\])(?=[ \t])"#)

    /// How deep things are looked for in one another. Nobody writes that deep, but a line of nothing
    /// but quote marks is, and ran the app out of stack. (Some thousands of them do so in the parser.)
    private static let depth = 100

    /// An address written out, with nothing around it to make it a link. What closes a bracket it
    /// didn't open isn't part of it, as in `(www.a.com),so`.
    nonisolated(unsafe) private static let address = regex(
        #"(?i)\b(?:[a-z][a-z0-9+.-]{0,30}://|www\.|mailto:)(?:[^\s<>|()\[\]]++|\([^\s<>|()\[\]]*+\)|\[[^\s<>|()\[\]]*+\])++|(?<![^\s<>()\[\]|,;:])[^\s<>()\[\]|,;:@]+@[^\s<>()\[\]|,;:@]+"#)
    /// A `[reference]: ` and where it leads, with nothing after it but a title: a line of words can
    /// begin with brackets and a colon too, as a footnote's does.
    nonisolated(unsafe) private static let reference = regex(
        #"(?m)^[ \t>]*(?:(?:[-*+]|\d{1,9}[.)])[ \t]+)?(\[(?!\^)[^\]\n]+\]:)[ \t]*(?:\n[ \t>]*)?(<[^<>\n]*>|[^\s<]\S*)(?:[ \t]+(?:"[^"\n]*"|'[^'\n]*'|\([^()\n]*\)))?[ \t]*$"#)
    /// What can hold something in a table's cell that isn't words.
    private static let cellSyntax = CharacterSet(charactersIn: "`<]")

    /// Whether a place in the note is in a block of code, where what is typed is not Markdown.
    func isCode(at offset: Int) -> Bool {
        var found = false
        func walk(_ node: Markup, level: Int) {
            guard !found, level < Self.depth else { return }
            if node is CodeBlock || node is HTMLBlock {
                if let range = map.range(node), range.location <= offset, offset <= NSMaxRange(range) { found = true }
                return
            }
            for child in node.children { walk(child, level: level + 1) }
        }
        walk(document, level: 0)
        return found
    }

    private static let linkEnd = CharacterSet(charactersIn: "]\n")

    /// Every `[[link]]` on one line, or every `![[embed]]`, with what is between its brackets.
    ///
    /// Looked for by hand: a pattern reads on to the end of the line again from each `[[` that
    /// nothing closes, and a line of those, which anybody in the project can write, stopped the editor.
    /// One in `code` opens nothing.
    private func bracketed(embeds: Bool, code: IndexSet) -> [(range: NSRange, inner: NSRange)] {
        let opening = embeds ? "![[" : "[["
        let length = (opening as NSString).length
        var out: [(range: NSRange, inner: NSRange)] = []
        var from = 0
        while from < source.length {
            let open = source.range(of: opening, options: .literal, range: NSRange(location: from, length: source.length - from))
            guard open.location != NSNotFound else { break }
            if code.contains(open.location) || (!embeds && open.location > 0 && source.character(at: open.location - 1) == 33) {
                from = open.location + 1
                continue
            }
            let start = open.location + length
            let end = source.rangeOfCharacter(from: Self.linkEnd, options: .literal, range: NSRange(location: start, length: source.length - start))
            guard end.location != NSNotFound else { break }
            // Any other opening before this end has the same one, and fares no better.
            from = NSMaxRange(end)
            guard end.location > start, from < source.length, source.character(at: end.location) == 93, source.character(at: from) == 93 else { continue }
            from += 1
            out.append((NSRange(location: open.location, length: from - open.location), NSRange(location: start, length: end.location - start)))
        }
        return out
    }

    /// Every `==highlight==`, each on one line. By its two ends and not as one pattern, which would
    /// read on from each one nothing closes, as with `bracketed`.
    private func highlights() -> [NSRange] {
        let full = NSRange(location: 0, length: source.length)
        let ends = Self.highlightEnd.matches(in: string, range: full).map(\.range.location)
        var out: [NSRange] = []
        var next = 0, from = 0, line = -1
        for start in Self.highlightStart.matches(in: string, range: full).map(\.range.location) where start >= from {
            while next < ends.count, ends[next] <= start { next += 1 }
            guard next < ends.count else { break }
            if line < start {
                let feed = source.range(of: "\n", options: .literal, range: NSRange(location: start, length: source.length - start))
                line = feed.location == NSNotFound ? source.length : feed.location
            }
            guard ends[next] < line else { continue }
            from = ends[next] + 2
            out.append(NSRange(location: start, length: from - start))
        }
        return out
    }

    /// What in the note isn't words, and has no spelling to be wrong: code, addresses, the names
    /// of embeds and of the notes linked to, and what else is only there as Markdown.
    func unspelled() -> IndexSet {
        // With all of it selected all its syntax is on show, and an embed is its text and not a row.
        let full = NSRange(location: 0, length: source.length)
        let (spans, code) = read(selection: full)
        let references = Self.reference.matches(in: string, range: full)
        let tables = spans.compactMap { span in
            if case .table = span.kind { span.range } else { nil }
        }
        var out = code.union(cells(in: tables, references: references))
        let inTables = tables.reduce(into: IndexSet()) { $0.insert($1) }
        // What is found across a table's cells, or in code that is in one, was read by them already.
        for span in spans where !inTables.touches(span.range) {
            switch span.kind {
            case .syntax, .embed: out.insert(span.range)
            case .destination(let address):
                let text = source.substring(with: span.range)
                if text.hasPrefix("[["), address.hasPrefix("wiki:") {
                    // The note a link leads to goes by its name as it is, right or wrong: corrected,
                    // it would lead nowhere. What the link is shown as instead is words.
                    let pipe = source.range(of: "|", options: [], range: span.range)
                    let end = pipe.location == NSNotFound ? NSMaxRange(span.range) : NSMaxRange(pipe)
                    out.insert(NSRange(location: span.range.location, length: end - span.range.location))
                } else if text.hasPrefix("[](") {
                    out.insert(span.range)
                }
            default: break
            }
        }
        for match in Self.address.matches(in: string, range: full) { out.insert(match.range) }
        for match in references { out.insert(match.range(at: 2)) }
        return out
    }

    /// What isn't words in the note's tables. The tree says too little of where things are in a cell,
    /// so the cells are read by themselves, each as a paragraph of one note: read one by one, the
    /// thousands of them there can be would be waited for.
    private func cells(in tables: [NSRange], references: [NSTextCheckingResult]) -> IndexSet {
        var out = IndexSet()
        let text = NSMutableString()
        var cells: [(at: Int, range: NSRange)] = []
        func add(_ range: NSRange) {
            guard source.rangeOfCharacter(from: Self.cellSyntax, options: .literal, range: range).location != NSNotFound else { return }
            // A letter first, so that nothing in the cell begins a list, a heading or a table.
            text.append("x ")
            cells.append((text.length, range))
            text.append(source.substring(with: range))
            text.append("\n\n")
        }
        for line in tables.flatMap(map.lines(in:)) {
            var start = line.location
            for at in line.location..<NSMaxRange(line) where source.character(at: at) == 124 {
                // One with a backslash is the cell's own, in code as well.
                if at > line.location, source.character(at: at - 1) == 92 { continue }
                add(NSRange(location: start, length: at - start))
                start = at + 1
            }
            add(NSRange(location: start, length: NSMaxRange(line) - start))
        }
        guard !cells.isEmpty else { return out }
        // After them what the note's references lead to, without which `[one][of them]` is only text.
        for match in references {
            text.append("\(source.substring(with: match.range(at: 1))) \(source.substring(with: match.range(at: 2)))\n\n")
        }
        // Both in the order they are written in, and nothing found goes past the end of its paragraph.
        var next = 0
        for found in LiveMarkdown(text as String).unspelled().rangeView {
            while next < cells.count, cells[next].at + cells[next].range.length <= found.lowerBound { next += 1 }
            guard next < cells.count else { break }
            let cell = cells[next], from = max(found.lowerBound, cell.at), to = min(found.upperBound, cell.at + cell.range.length)
            if from < to { out.insert(integersIn: from - cell.at + cell.range.location..<to - cell.at + cell.range.location) }
        }
        return out
    }

    /// The spans for the whole note. `selection` is the caret or the selected
    /// range; nil — a note that isn't being typed in — leaves all syntax hidden.
    func spans(selection: NSRange?) -> [LiveSpan] { read(selection: selection).spans }

    private func read(selection: NSRange?) -> (spans: [LiveSpan], code: IndexSet) {
        var out: [LiveSpan] = []
        var code = IndexSet()
        var embeds: [(range: NSRange, target: String)] = []

        func touches(_ range: NSRange) -> Bool {
            guard let selection else { return false }
            return selection.location <= NSMaxRange(range) && NSMaxRange(selection) >= range.location
        }
        /// A block's range without the line break that ends it.
        func trimmed(_ range: NSRange) -> NSRange {
            var end = NSMaxRange(range)
            while end > range.location, [10, 13].contains(source.character(at: end - 1)) { end -= 1 }
            return NSRange(location: range.location, length: end - range.location)
        }
        func marker(_ range: NSRange, shown: Bool) {
            guard range.length > 0 else { return }
            out.append(LiveSpan(range: range, kind: shown ? .syntax : .hidden))
        }
        // The correction for the paragraph the walk is in.
        var fix: SourceMap.InlineFix?
        /// An inline node's place in the source.
        func inline(_ node: Markup) -> NSRange? { map.range(node, fix: fix) }

        /// The markers either side of an inline span, measured from where its contents begin and end.
        func delimiters(of node: Markup, _ range: NSRange, fallback: Int) {
            let children = node.children.compactMap { inline($0) }
            let open = (children.first?.location ?? range.location + fallback) - range.location
            let close = NSMaxRange(range) - (children.last.map(NSMaxRange) ?? NSMaxRange(range) - fallback)
            guard open > 0, close > 0, open + close <= range.length else { return }
            let shown = touches(range)
            marker(NSRange(location: range.location, length: open), shown: shown)
            marker(NSRange(location: NSMaxRange(range) - close, length: close), shown: shown)
        }

        func walk(_ node: Markup, quoteDepth: Int, level: Int) {
            guard level < Self.depth else { return }
            var depth = quoteDepth
            switch node {
            case let heading as Heading:
                guard let whole = map.range(heading).map(trimmed), whole.length > 0 else { break }
                let lines = map.lines(in: whole)
                let shown = touches(whole)
                if let first = lines.first, let match = Self.atx.firstMatch(in: string, range: first) {
                    out.append(LiveSpan(range: whole, kind: .heading(heading.level)))
                    marker(match.range, shown: shown)
                } else if lines.count > 1, let underline = lines.last,
                          !(heading.level == 2 && Self.startedBullet.firstMatch(in: string, range: underline) != nil) {
                    // A setext heading: the text, then a line of = or - under it.
                    let above = lines[lines.count - 2]
                    let title = NSRange(location: whole.location, length: NSMaxRange(above) - whole.location)
                    out.append(LiveSpan(range: title, kind: .heading(heading.level)))
                    marker(underline, shown: shown)
                }

            case is Strong:
                guard let range = inline(node) else { break }
                out.append(LiveSpan(range: range, kind: .strong))
                delimiters(of: node, range, fallback: 2)

            case is Emphasis:
                guard let range = inline(node) else { break }
                out.append(LiveSpan(range: range, kind: .emphasis))
                delimiters(of: node, range, fallback: 1)

            case is Strikethrough:
                guard let range = inline(node) else { break }
                out.append(LiveSpan(range: range, kind: .strike))
                delimiters(of: node, range, fallback: 2)

            case is InlineCode:
                guard let range = inline(node), range.length > 1 else { break }
                out.append(LiveSpan(range: range, kind: .code))
                code.insert(range)
                var ticks = 0
                while ticks < range.length / 2, source.character(at: range.location + ticks) == 96 { ticks += 1 }
                if ticks > 0, ticks * 2 < range.length {
                    let shown = touches(range)
                    marker(NSRange(location: range.location, length: ticks), shown: shown)
                    marker(NSRange(location: NSMaxRange(range) - ticks, length: ticks), shown: shown)
                }
                return

            case let link as Link:
                guard let range = inline(node), range.length > 0 else { break }
                let children = node.children.compactMap { inline($0) }
                let address = link.destination ?? ""
                // `[label](address)` shows as its label. A bare address has nothing to fold away.
                if source.character(at: range.location) == 91, let first = children.first, let last = children.last {
                    let label = NSRange(location: first.location, length: NSMaxRange(last) - first.location)
                    out.append(LiveSpan(range: label, kind: .link))
                    out.append(LiveSpan(range: label, kind: .destination(address)))
                    let shown = touches(range)
                    marker(NSRange(location: range.location, length: label.location - range.location), shown: shown)
                    marker(NSRange(location: NSMaxRange(label), length: NSMaxRange(range) - NSMaxRange(label)), shown: shown)
                } else {
                    out.append(LiveSpan(range: range, kind: .link))
                    out.append(LiveSpan(range: range, kind: .destination(address)))
                }

            case let image as Image:
                if let range = inline(image) {
                    embeds.append((range, image.source ?? ""))
                }
                return

            case is ListItem:
                guard let range = map.range(node) else { break }
                let line = map.line(at: range.location)
                // The marker runs up to the item's text: "- ", "12. ", "- [ ] ".
                var text = node.child(at: 0).flatMap { map.range($0) }?.location ?? NSMaxRange(line)
                if text > NSMaxRange(line) || text <= range.location { text = NSMaxRange(line) }
                out.append(LiveSpan(range: line, kind: .listItem(prefix: text - line.location)))
                let lead = NSRange(location: range.location, length: text - range.location)
                let unordered = [45, 42, 43].contains(source.character(at: range.location))
                // A task: `- [ ] ` is a box, and the box is all of it that shows. With the caret
                // anywhere in it — up to the box's own end, not the space after — it is the
                // text it is written as, to be changed or taken out by hand.
                let rest = NSRange(location: range.location, length: NSMaxRange(line) - range.location)
                if (node as? ListItem)?.checkbox != nil,
                   let match = Self.task.firstMatch(in: string, options: .anchored, range: rest) {
                    let box = match.range(at: 1)
                    let written = NSRange(location: range.location, length: NSMaxRange(box) - range.location)
                    if !touches(written) {
                        let before = NSRange(location: range.location, length: box.location - range.location)
                        // A numbered task keeps its number; a bulleted one has the box for a bullet.
                        if unordered {
                            marker(before, shown: false)
                        } else {
                            out.append(LiveSpan(range: before, kind: .bullet))
                        }
                        out.append(LiveSpan(range: line, kind: .taskLine(shown: (unordered ? range.location : box.location) - line.location)))
                        out.append(LiveSpan(range: box, kind: .checkbox(source.character(at: box.location + 1) != 32)))
                        break
                    }
                }
                out.append(LiveSpan(range: lead, kind: .bullet))
                let mark = NSRange(location: range.location, length: 1)
                if unordered, !touches(mark) {
                    out.append(LiveSpan(range: mark, kind: .dot))
                }

            case is BlockQuote:
                guard let whole = map.range(node).map(trimmed), whole.length > 0 else { break }
                depth += 1
                out.append(LiveSpan(range: whole, kind: .quote(depth)))
                if depth == 1 {
                    for line in map.lines(in: whole) {
                        if let match = Self.quoteMark.firstMatch(in: string, range: line) {
                            marker(match.range, shown: touches(line))
                        }
                    }
                }

            case is CodeBlock:
                guard let whole = map.range(node).map(trimmed), whole.length > 0 else { return }
                out.append(LiveSpan(range: whole, kind: .codeBlock))
                code.insert(whole)
                let lines = map.lines(in: whole)
                if let first = lines.first, lines.count > 1 {
                    let opener = source.substring(with: first).trimmingCharacters(in: .whitespaces)
                    // Both fences show while the caret is anywhere in the block — the code
                    // being worked on is seen whole — and fold to a sliver of its background otherwise.
                    if opener.hasPrefix("```") || opener.hasPrefix("~~~") {
                        let kind: LiveSpan.Kind = touches(whole) ? .syntax : .foldedFence
                        out.append(LiveSpan(range: first, kind: kind))
                        if let last = lines.last, last.location != first.location {
                            let closer = source.substring(with: last).trimmingCharacters(in: .whitespaces)
                            if closer.hasPrefix("```") || closer.hasPrefix("~~~") {
                                out.append(LiveSpan(range: last, kind: kind))
                            }
                        }
                    }
                }
                return

            case is ThematicBreak:
                if let range = map.range(node).map(trimmed), range.length > 0 {
                    out.append(LiveSpan(range: range, kind: .syntax))
                }
                return

            case is Table:
                if let range = map.range(node).map(trimmed), range.length > 0 {
                    out.append(LiveSpan(range: range, kind: .table))
                }
                return

            case is HTMLBlock, is InlineHTML:
                if let range = inline(node) { code.insert(range) }
                return

            default:
                break
            }

            let outer = fix
            if node is Paragraph || node is Heading {
                fix = SourceMap.InlineFix(node, quotes: depth)
            }
            for child in node.children { walk(child, quoteDepth: depth, level: level + 1) }
            fix = outer
        }
        walk(document, quoteDepth: 0, level: 0)

        // What a note adds to Markdown, outside code.
        for match in bracketed(embeds: true, code: code) where !code.touches(match.range) {
            embeds.append((match.range, source.substring(with: match.inner)))
        }
        // A line holding only embeds is a row of pictures; anywhere else an embed is text.
        var rows: [Int: Bool] = [:]
        for embed in embeds {
            let line = map.line(at: embed.range.location)
            // Asked of a line once, and only of one it matters for: it reads the whole of it.
            let first = rows[line.location] == nil
            let text = first ? source.substring(with: line) : ""
            let isRow = rows[line.location] ?? (!touches(line) && DocMarkdown.mediaRow(text) != nil)
            rows[line.location] = isRow
            if !isRow {
                out.append(LiveSpan(range: embed.range, kind: .embed))
            } else if first {
                out.append(LiveSpan(range: line, kind: .media(text.trimmingCharacters(in: .whitespaces))))
            }
        }
        var taken = code
        for embed in embeds { taken.insert(embed.range) }

        for match in bracketed(embeds: false, code: taken) where !taken.touches(match.range) {
            let inner = match.inner
            // `[[Note|shown as]]` reads as "shown as"; `[[Note]]` as "Note".
            let pipe = source.range(of: "|", options: [], range: inner)
            let named = pipe.location == NSNotFound ? inner : NSRange(location: inner.location, length: pipe.location - inner.location)
            let leads = LiveSpan.Kind.destination("wiki:" + source.substring(with: named))
            guard !touches(match.range) else {
                out.append(LiveSpan(range: match.range, kind: .link))
                out.append(LiveSpan(range: match.range, kind: leads))
                continue
            }
            let label = pipe.location == NSNotFound
                ? inner : NSRange(location: NSMaxRange(pipe), length: NSMaxRange(inner) - NSMaxRange(pipe))
            guard label.length > 0 else {
                out.append(LiveSpan(range: match.range, kind: .link))
                out.append(LiveSpan(range: match.range, kind: leads))
                continue
            }
            out.append(LiveSpan(range: label, kind: .link))
            out.append(LiveSpan(range: label, kind: leads))
            marker(NSRange(location: match.range.location, length: label.location - match.range.location), shown: false)
            marker(NSRange(location: NSMaxRange(label), length: NSMaxRange(match.range) - NSMaxRange(label)), shown: false)
        }

        for range in highlights() where !taken.touches(range) {
            out.append(LiveSpan(range: range, kind: .highlight))
            let shown = touches(range)
            marker(NSRange(location: range.location, length: 2), shown: shown)
            marker(NSRange(location: NSMaxRange(range) - 2, length: 2), shown: shown)
        }

        return (out.filter { $0.range.length > 0 && NSMaxRange($0.range) <= source.length }, code)
    }
}

nonisolated extension IndexSet {
    mutating func insert(_ range: NSRange) { insert(integersIn: range.location..<NSMaxRange(range)) }
    func touches(_ range: NSRange) -> Bool { intersects(integersIn: range.location..<NSMaxRange(range)) }
}
