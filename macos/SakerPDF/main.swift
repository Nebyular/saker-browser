import CoreGraphics
import Foundation

/// One open PDF for each connection.
final class PDFReader: NSObject, PDFService, @unchecked Sendable {
    // XPC delivers one connection's calls one at a time.
    private var document: CGPDFDocument?

    func open(_ file: FileHandle, reply: @escaping @Sendable (Int, String?) -> Void) {
        guard let data = try? file.read(upToCount: PDFHelper.sizeLimit), data.starts(with: Data("%PDF".utf8)) || data.prefix(1024).range(of: Data("%PDF".utf8)) != nil,
              let provider = CGDataProvider(data: data as CFData), let read = CGPDFDocument(provider) else {
            reply(0, "This PDF's pages can't be read.")
            return
        }
        guard read.isUnlocked || read.unlockWithPassword("") else { reply(0, "This PDF is protected with a password."); return }
        document = read
        reply(read.numberOfPages, nil)
    }

    func picture(page number: Int, side: Int, reply: @escaping @Sendable (Data?, Int, Int) -> Void) {
        guard let page = document?.page(at: number), (16...PDFHelper.sideLimit).contains(side) else { reply(nil, 0, 0); return }
        let box = page.getBoxRect(.cropBox), turned = page.rotationAngle % 180 != 0
        let size = turned ? CGSize(width: box.height, height: box.width) : box.size
        guard size.width >= 1, size.height >= 1, size.width.isFinite, size.height.isFinite else { reply(nil, 0, 0); return }
        let scale = CGFloat(side) / max(size.width, size.height)
        let width = max(1, Int(size.width * scale)), height = max(1, Int(size.height * scale))
        guard let context = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: width * 4,
                                      space: CGColorSpace(name: CGColorSpace.sRGB)!, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { reply(nil, 0, 0); return }
        context.setFillColor(CGColor(red: 1, green: 1, blue: 1, alpha: 1))
        context.fill(CGRect(x: 0, y: 0, width: width, height: height))
        // Scaled by hand: getDrawingTransform never enlarges.
        context.scaleBy(x: CGFloat(width) / size.width, y: CGFloat(height) / size.height)
        context.concatenate(page.getDrawingTransform(.cropBox, rect: CGRect(origin: .zero, size: size), rotate: 0, preserveAspectRatio: true))
        context.clip(to: box)
        context.drawPDFPage(page)
        guard let pixels = context.data else { reply(nil, 0, 0); return }
        reply(Data(bytes: pixels, count: width * height * 4), width, height)
    }
}

final class Delegate: NSObject, NSXPCListenerDelegate {
    func listener(_ listener: NSXPCListener, shouldAcceptNewConnection connection: NSXPCConnection) -> Bool {
        connection.exportedInterface = NSXPCInterface(with: PDFService.self)
        connection.exportedObject = PDFReader()
        connection.resume()
        return true
    }
}

// An XPC service in an app's bundle can be reached only by that app.
let delegate = Delegate()
let listener = NSXPCListener.service()
listener.delegate = delegate
listener.resume()
