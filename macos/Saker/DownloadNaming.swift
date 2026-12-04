import Foundation

/// Download file names: safe, and never overwriting an existing file.
enum DownloadNaming {
    /// A safe file name in `folder` that does not overwrite anything: "name.ext", then "name (1).ext" and so on.
    static func uniqueDestination(in folder: URL, for suggested: String) -> URL {
        let name = safeFilename(suggested)
        let base = (name as NSString).deletingPathExtension
        let ext = (name as NSString).pathExtension
        var candidate = folder.appendingPathComponent(name)
        var number = 1
        while FileManager.default.fileExists(atPath: candidate.path) {
            let numbered = "\(base) (\(number))" + (ext.isEmpty ? "" : ".\(ext)")
            candidate = folder.appendingPathComponent(numbered)
            number += 1
        }
        return candidate
    }

    /// Removes path separators, control characters and leading dots, so a website cannot pick a hidden file or
    /// a location outside the Downloads folder.
    static func safeFilename(_ suggested: String) -> String {
        var name = String(suggested.unicodeScalars.filter { !CharacterSet.controlCharacters.contains($0) })
        name = name.replacingOccurrences(of: "/", with: "-").replacingOccurrences(of: ":", with: "-")
        while name.hasPrefix(".") { name.removeFirst() }
        name = name.trimmingCharacters(in: .whitespaces)
        if name.count > 200 { name = String(name.prefix(200)) }
        return name.isEmpty ? "download" : name
    }
}
