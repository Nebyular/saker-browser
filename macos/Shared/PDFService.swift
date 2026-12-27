import Foundation

/// Saker's PDF helper (SakerPDF.xpc): counts a PDF's pages and draws small pictures of them. PDFs from websites can be
/// malicious, so they are read there, in a sandbox with no network and no files, never in Saker itself. Pictures come
/// back as plain pixels.
@objc protocol PDFService {
    /// Reads the PDF. Answers its page count, or 0 with a reason.
    func open(_ file: FileHandle, reply: @escaping @Sendable (Int, String?) -> Void)
    /// A page (from 1) drawn to fit `side` × `side` pixels, as RGBA rows of `width` pixels.
    func picture(page: Int, side: Int, reply: @escaping @Sendable (Data?, _ width: Int, _ height: Int) -> Void)
}

enum PDFHelper {
    static let serviceName = "io.github.nebyular.saker.PDF"
    static let sizeLimit = 512 << 20
    static let sideLimit = 512
}
