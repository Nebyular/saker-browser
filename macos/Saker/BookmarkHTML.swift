import Foundation

/// The bookmark file format every browser exports and imports ("Netscape bookmark file"), with Windows' rules:
/// http(s) addresses only, nested folders joined with " / ", Safari's Reading List kept apart, and the same limits.
enum BookmarkHTML {
    struct Entry: Equatable, Sendable {
        var title: String
        var url: String
        var folder: String
    }

    struct ImportResult: Equatable, Sendable {
        var entries: [Entry]
        /// Web pages from Safari's Reading List folder, for Saker's Reading List.
        var readingList: [Entry] = []
        /// Links that were not web pages.
        var skipped: Int
    }

    enum ImportError: Error, Equatable {
        case tooManyBookmarks, nestedTooDeeply, tooManyFolders, notABookmarkFile
    }

    static let bookmarkLimit = 50_000
    static let depthLimit = 64
    static let folderLimit = 10_000

    private static let opening = try! NSRegularExpression(pattern: #"<h3|<a\s|<dl|</dl\s*>"#, options: .caseInsensitive)

    private enum Token { case folder(attributes: String, name: String), link(attributes: String, title: String), listStart, listEnd }

    /// Calls `use` for each folder name, link and list tag in order. Every search goes forwards only, so a file full of tags that
    /// never end takes no longer to read than any other.
    private static func eachToken(in text: NSString, _ use: (Token) throws -> Void) rethrows {
        var position = 0
        var hasNoMore = Set<String>()
        func find(_ mark: String, from start: Int) -> NSRange? {
            guard !hasNoMore.contains(mark) else { return nil }
            let found = text.range(of: mark, options: [.caseInsensitive, .literal], range: NSRange(location: start, length: text.length - start))
            if found.location == NSNotFound { hasNoMore.insert(mark); return nil }
            return found
        }
        while let start = opening.firstMatch(in: text as String, range: NSRange(location: position, length: text.length - position))?.range {
            let tag = text.substring(with: start).lowercased()
            position = NSMaxRange(start)
            if tag.hasPrefix("</") { try use(.listEnd); continue }
            // No tag ends any more, so there is nothing left to read but the ends of lists.
            guard let end = find(">", from: position) else { continue }
            if tag == "<dl" { position = NSMaxRange(end); try use(.listStart); continue }
            guard let close = find(tag == "<h3" ? "</h3>" : "</a>", from: NSMaxRange(end)) else { continue }
            let attributes = text.substring(with: NSRange(location: position, length: end.location - position))
            let content = text.substring(with: NSRange(location: NSMaxRange(end), length: close.location - NSMaxRange(end)))
            position = NSMaxRange(close)
            try use(tag == "<h3" ? .folder(attributes: attributes, name: content) : .link(attributes: attributes, title: content))
        }
    }

    static func parse(_ html: String) throws -> ImportResult {
        guard html.range(of: "<dl", options: .caseInsensitive) != nil else { throw ImportError.notABookmarkFile }
        var entries: [Entry] = []
        var readingList: [Entry] = []
        var skipped = 0
        var folders = Set<String>()
        var stack: [(folder: String, readingList: Bool)] = [("", false)]
        var pending: (name: String, readingList: Bool)?
        try eachToken(in: html as NSString) { token in
            switch token {
            case .folder(let attributes, let name):
                let plainName = BrowsingDataRules.folder(plain(name))
                pending = (plainName, attribute("ID", in: attributes) == "com.apple.ReadingList" || plainName == "com.apple.ReadingList")
            case .link(let attributes, let title):
                guard let href = attribute("HREF", in: attributes), let url = URL(string: href),
                      let address = BrowsingDataRules.storable(url) else {
                    skipped += 1
                    return
                }
                guard entries.count + readingList.count < bookmarkLimit else { throw ImportError.tooManyBookmarks }
                let entry = Entry(title: BrowsingDataRules.title(plain(title)), url: address,
                                  folder: stack[stack.count - 1].readingList ? "" : stack[stack.count - 1].folder)
                if stack[stack.count - 1].readingList { readingList.append(entry) } else { entries.append(entry) }
            case .listEnd:
                if stack.count > 1 { stack.removeLast() }
            case .listStart:
                guard stack.count < depthLimit else { throw ImportError.nestedTooDeeply }
                let parent = stack[stack.count - 1]
                let readingList = parent.readingList || pending?.readingList == true
                var folder = parent.folder
                if let name = pending?.name, !name.isEmpty, !readingList {
                    folder = BrowsingDataRules.folder(parent.folder.isEmpty ? name : parent.folder + " / " + name)
                    folders.insert(folder)
                    guard folders.count <= folderLimit else { throw ImportError.tooManyFolders }
                }
                stack.append((folder, readingList))
                pending = nil
            }
        }
        return ImportResult(entries: entries, readingList: readingList, skipped: skipped)
    }

    /// A bookmark file with folders nested by their " / " parts, readable by other browsers.
    static func export(_ bookmarks: [BookmarkRecord]) -> String {
        final class Node {
            var children: [(String, Node)] = []
            var links: [BookmarkRecord] = []
            func child(_ name: String) -> Node {
                if let found = children.first(where: { $0.0 == name }) { return found.1 }
                let node = Node()
                children.append((name, node))
                return node
            }
        }
        let root = Node()
        for bookmark in bookmarks {
            var node = root
            for part in bookmark.folder.components(separatedBy: " / ") where !part.isEmpty { node = node.child(part) }
            node.links.append(bookmark)
        }
        var lines = ["<!DOCTYPE NETSCAPE-Bookmark-file-1>",
                     "<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">",
                     "<TITLE>Bookmarks</TITLE>", "<H1>Bookmarks</H1>", "<DL><p>"]
        func write(_ node: Node, indent: String) {
            for (name, child) in node.children {
                lines.append("\(indent)<DT><H3>\(escape(name))</H3>")
                lines.append("\(indent)<DL><p>")
                write(child, indent: indent + "    ")
                lines.append("\(indent)</DL><p>")
            }
            for link in node.links {
                lines.append("\(indent)<DT><A HREF=\"\(escape(link.url))\">\(escape(link.title))</A>")
            }
        }
        write(root, indent: "    ")
        lines.append("</DL><p>")
        return lines.joined(separator: "\n") + "\n"
    }

    // MARK: Text

    private static func attribute(_ name: String, in attributes: String) -> String? {
        let pattern = "\(name)\\s*=\\s*(\"([^\"]*)\"|'([^']*)'|([^\\s>]+))"
        guard let regex = try? NSRegularExpression(pattern: pattern, options: .caseInsensitive),
              let match = regex.firstMatch(in: attributes, range: NSRange(attributes.startIndex..., in: attributes)) else { return nil }
        for index in 2...4 {
            if let range = Range(match.range(at: index), in: attributes) { return decode(String(attributes[range])) }
        }
        return nil
    }

    /// Text without tags and with HTML entities decoded, trimmed.
    private static func plain(_ html: String) -> String {
        var withoutTags = "", rest = html[...]
        while let start = rest.firstIndex(of: "<"), let end = rest[start...].firstIndex(of: ">") {
            withoutTags += rest[..<start]
            rest = rest[rest.index(after: end)...]
        }
        withoutTags += rest
        return decode(withoutTags).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    private static func decode(_ text: String) -> String {
        guard text.contains("&") else { return text }
        var result = text
        let entity = try! NSRegularExpression(pattern: "&(#[0-9]+|#x[0-9a-fA-F]+|amp|lt|gt|quot|apos|#39);")
        for match in entity.matches(in: text, range: NSRange(text.startIndex..., in: text)).reversed() {
            guard let whole = Range(match.range, in: result), let codeRange = Range(match.range(at: 1), in: text) else { continue }
            let code = String(text[codeRange])
            let replacement: String
            switch code {
            case "amp": replacement = "&"
            case "lt": replacement = "<"
            case "gt": replacement = ">"
            case "quot": replacement = "\""
            case "apos", "#39": replacement = "'"
            default:
                let number = code.hasPrefix("#x") ? UInt32(code.dropFirst(2), radix: 16) : UInt32(code.dropFirst())
                guard let number, let scalar = Unicode.Scalar(number), number >= 0x20 else { continue }
                replacement = String(Character(scalar))
            }
            result.replaceSubrange(whole, with: replacement)
        }
        return result
    }

    private static func escape(_ text: String) -> String {
        text.replacingOccurrences(of: "&", with: "&amp;").replacingOccurrences(of: "<", with: "&lt;")
            .replacingOccurrences(of: ">", with: "&gt;").replacingOccurrences(of: "\"", with: "&quot;")
    }
}
