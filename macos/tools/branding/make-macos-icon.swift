import AppKit
import CoreGraphics
import ImageIO
import UniformTypeIdentifiers
// Usage: make <icon-2048.png> <out.png>
let src = CGImageSourceCreateWithURL(URL(fileURLWithPath: CommandLine.arguments[1]) as CFURL, nil)!
let icon = CGImageSourceCreateImageAtIndex(src, 0, nil)!
let w = icon.width, h = icon.height
let space = CGColorSpace(name: CGColorSpace.sRGB)!
let ctx0 = CGContext(data: nil, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w * 4, space: space,
                     bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
ctx0.draw(icon, in: CGRect(x: 0, y: 0, width: w, height: h))
let px = ctx0.data!.assumingMemoryBound(to: UInt8.self)
func sample(_ fx: Double, _ fy: Double) -> CGColor { // fy from top
    let x = Int(fx * Double(w)), y = Int(fy * Double(h))
    let i = (y * w + x) * 4
    return CGColor(colorSpace: space, components: [Double(px[i]) / 255, Double(px[i+1]) / 255, Double(px[i+2]) / 255, 1])!
}
func rgb(_ fx: Double, _ fy: Double) -> [Double] {
    let x = Int(fx * Double(w)), y = Int(fy * Double(h)); let i = (y * w + x) * 4
    return [Double(px[i]), Double(px[i+1]), Double(px[i+2])]
}
// Colours just inside the tile's four rounded corners, and the tile's edge midpoints.
let inset = 0.09
let tl = rgb(inset, inset), tr = rgb(1 - inset, inset), bl = rgb(inset, 1 - inset), br = rgb(1 - inset, 1 - inset)
print(tl, tr, bl, br)
let size = 1024
let s = Double(size)
let scale = 1.12
let drawn = s * scale
let origin = (s - drawn) / 2
var fill = [UInt8](repeating: 255, count: size * size * 4)
for y in 0..<size { for x in 0..<size {
    // Position in tile coordinates (0...1 from the tile's top-left), clamped to the sampled square.
    let u = min(max(((Double(x) - origin) / drawn - inset) / (1 - 2 * inset), 0), 1)
    let v = min(max(((Double(y) - origin) / drawn - inset) / (1 - 2 * inset), 0), 1)
    let i = (y * size + x) * 4
    for c in 0..<3 {
        let top = tl[c] * (1 - u) + tr[c] * u, bottom = bl[c] * (1 - u) + br[c] * u
        fill[i + c] = UInt8(min(max(top * (1 - v) + bottom * v, 0), 255))
    }
}}
let ctx = CGContext(data: &fill, width: size, height: size, bitsPerComponent: 8, bytesPerRow: size * 4, space: space,
                    bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
ctx.interpolationQuality = .high
ctx.draw(icon, in: CGRect(x: origin, y: origin, width: drawn, height: drawn))
let out = ctx.makeImage()!
let dest = CGImageDestinationCreateWithURL(URL(fileURLWithPath: CommandLine.arguments[2]) as CFURL, UTType.png.identifier as CFString, 1, nil)!
CGImageDestinationAddImage(dest, out, nil)
CGImageDestinationFinalize(dest)
