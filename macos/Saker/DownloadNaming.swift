import Foundation

/// Download file names: safe, and never overwriting an existing file.
enum DownloadNaming {
    /// A safe file name in `folder` that does not overwrite anything: "name.ext", then "name (1).ext" and so on. `taken` are
    /// names (`key`) promised to downloads whose files don't exist yet.
    static func uniqueDestination(in folder: URL, for suggested: String, taken: Set<String> = []) -> URL {
        let name = safeFilename(suggested)
        let (base, ext) = parts(of: name)
        var candidate = folder.appendingPathComponent(name)
        var number = 1
        var info = stat()
        // lstat also sees a link whose target is gone.
        while taken.contains(key(candidate)) || lstat(candidate.path, &info) == 0 {
            let numbered = "\(base) (\(number))" + (ext.isEmpty ? "" : ".\(ext)")
            candidate = folder.appendingPathComponent(numbered)
            number += 1
        }
        return candidate
    }

    /// The same for names the disk treats as one.
    static func key(_ url: URL) -> String { url.path.precomposedStringWithCanonicalMapping.lowercased() }

    static let characterLimit = 200
    /// File systems allow 255; the rest is for a number.
    static let byteLimit = 240
    private static let extensionLimit = 40

    /// Removes path separators, control characters, line breaks and leading dots, so a website cannot pick a hidden file or
    /// a location outside the Downloads folder. A long name keeps its extension: cutting it off would leave another one.
    static func safeFilename(_ suggested: String) -> String {
        var name = String(String.UnicodeScalarView(suggested.unicodeScalars.filter {
            !CharacterSet.controlCharacters.contains($0) && !CharacterSet.newlines.contains($0)
        }))
        name = name.replacingOccurrences(of: "/", with: "-").replacingOccurrences(of: ":", with: "-")
        name = trimmed(name)
        if name.count > characterLimit || name.utf8.count > byteLimit {
            var (base, ext) = parts(of: name)
            if ext.utf8.count > extensionLimit {
                // Not a file type; no earlier one may take its place.
                base = name.replacingOccurrences(of: ".", with: "-")
                ext = ""
            }
            let end = ext.isEmpty ? "" : ".\(ext)"
            name = trimmed(base.limited(characters: characterLimit - end.count, bytes: byteLimit - end.utf8.count) + end)
        }
        return name.isEmpty ? "download" : name
    }

    private static func trimmed(_ name: String) -> String {
        String(name.trimmingCharacters(in: .whitespaces).drop { $0 == "." || $0.isWhitespace })
    }

    private static func parts(of name: String) -> (base: String, ext: String) {
        guard let dot = name.lastIndex(of: "."), dot != name.startIndex, name.index(after: dot) != name.endIndex else { return (name, "") }
        return (String(name[..<dot]), String(name[name.index(after: dot)...]))
    }
}

extension String {
    /// The start of the text within both limits. One character can hold any number of accents, so a limit in characters alone
    /// limits nothing.
    func limited(characters: Int, bytes: Int) -> String {
        let start = prefix(characters)
        guard start.utf8.count > bytes else { return String(start) }
        var kept = String.UnicodeScalarView(), used = 0
        for scalar in start.unicodeScalars {
            used += UTF8.width(scalar)
            if used > bytes { break }
            kept.append(scalar)
        }
        return String(kept)
    }
}
