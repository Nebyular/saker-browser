import AppKit
import SwiftUI
import UniformTypeIdentifiers

/// The Downloads button's arrow while something downloads: a ring that fills with the progress, and a light that
/// falls through the arrow. Core Animation runs both, so Saker does no work between progress updates.
struct DownloadArrow: NSViewRepresentable {
    /// Nil while no server has said how big its file is: a part of the ring goes round instead.
    let fraction: Double?

    func makeNSView(context: Context) -> DownloadArrowView { DownloadArrowView() }
    func updateNSView(_ view: DownloadArrowView, context: Context) { view.fraction = fraction }
}

final class DownloadArrowView: NSView {
    static let size: CGFloat = 20

    var fraction: Double? { didSet { if fraction != oldValue { showProgress() } } }

    private let track = CAShapeLayer(), ring = CAShapeLayer(), arrow = CAShapeLayer()
    private let light = CAGradientLayer(), lightMask = CAShapeLayer()
    /// Holds the light, and glows around it.
    private let glow = CALayer()

    init() {
        super.init(frame: NSRect(x: 0, y: 0, width: Self.size, height: Self.size))
        wantsLayer = true
        let bounds = CGRect(x: 0, y: 0, width: Self.size, height: Self.size)
        // Clockwise from the top.
        let circle = CGMutablePath()
        circle.addArc(center: CGPoint(x: bounds.midX, y: bounds.midY), radius: Self.size / 2 - 1.25, startAngle: .pi / 2,
                      endAngle: .pi / 2 - 2 * .pi, clockwise: true)
        let shape = CGMutablePath()
        shape.move(to: CGPoint(x: 10, y: 14.5))
        shape.addLine(to: CGPoint(x: 10, y: 5.5))
        shape.move(to: CGPoint(x: 6.5, y: 9))
        shape.addLine(to: CGPoint(x: 10, y: 5.5))
        shape.addLine(to: CGPoint(x: 13.5, y: 9))
        for (layer, path) in [(track, circle), (ring, circle), (arrow, shape), (lightMask, shape)] {
            layer.frame = bounds
            layer.path = path
            layer.fillColor = nil
            layer.lineWidth = 2
            layer.lineCap = .round
            layer.lineJoin = .round
        }
        lightMask.strokeColor = .black
        light.frame = bounds
        light.mask = lightMask
        light.startPoint = CGPoint(x: 0.5, y: 1)
        light.endPoint = CGPoint(x: 0.5, y: 0)
        lightMask.lineWidth = 2.5
        glow.frame = bounds
        glow.addSublayer(light)
        glow.shadowOffset = .zero
        glow.shadowRadius = 2.5
        glow.shadowOpacity = 1
        for part in [track, ring, arrow, glow] { layer?.addSublayer(part) }
        ring.strokeEnd = 0
        fallLight()
        showProgress()
        NotificationCenter.default.addObserver(self, selector: #selector(coloursChanged), name: NSColor.systemColorsDidChangeNotification, object: nil)
        setAccessibilityElement(false)
    }

    @available(*, unavailable) required init?(coder: NSCoder) { fatalError("Not used") }

    override var intrinsicContentSize: NSSize { NSSize(width: Self.size, height: Self.size) }
    /// The button around it takes the clicks.
    override func hitTest(_ point: NSPoint) -> NSView? { nil }
    override var wantsUpdateLayer: Bool { true }

    /// Colours follow the light or dark appearance.
    override func updateLayer() {
        effectiveAppearance.performAsCurrentDrawingAppearance {
            // The accent colour chosen in System Settings; blue unless the user changed it.
            let accent = NSColor.controlAccentColor
            track.strokeColor = NSColor.quaternaryLabelColor.cgColor
            ring.strokeColor = accent.cgColor
            arrow.strokeColor = (Self.isStill ? accent : .tertiaryLabelColor).cgColor
            let dark = effectiveAppearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua
            let head = dark ? accent.blended(withFraction: 0.45, of: .white) ?? accent : accent
            light.colors = [accent.withAlphaComponent(0), accent.withAlphaComponent(0.55), head, head.withAlphaComponent(0)].map(\.cgColor)
            glow.shadowColor = accent.cgColor
        }
    }

    @objc private func coloursChanged() { needsDisplay = true }

    override func viewDidChangeBackingProperties() {
        super.viewDidChangeBackingProperties()
        for part in [track, ring, arrow, glow, light, lightMask] { part.contentsScale = window?.backingScaleFactor ?? 2 }
    }

    static var isStill: Bool { NSWorkspace.shared.accessibilityDisplayShouldReduceMotion }

    /// Bright at its lower edge, with a long tail fading out above it. It only ever falls: once the tail has left the
    /// tip, the next one starts at the top. With Reduce Motion the arrow is
    /// just coloured.
    private func fallLight() {
        glow.isHidden = Self.isStill
        guard !Self.isStill else { return }
        // The arrow takes up 0.25 to 0.75 of the height.
        let start: [NSNumber] = [-0.45, -0.05, 0.12, 0.22], end: [NSNumber] = [0.78, 1.18, 1.35, 1.45]
        let fall = CABasicAnimation(keyPath: "locations")
        fall.fromValue = start
        fall.toValue = end
        fall.duration = 2.6
        fall.repeatCount = .infinity
        fall.isRemovedOnCompletion = false
        light.locations = start
        light.add(fall, forKey: "fall")
    }

    private func showProgress() {
        if let fraction {
            ring.removeAnimation(forKey: "turn")
            CATransaction.begin()
            CATransaction.setAnimationDuration(0.5)
            // A sliver shows from the start.
            ring.strokeEnd = max(0.03, fraction)
            CATransaction.commit()
        } else {
            ring.strokeEnd = 0.25
            guard !Self.isStill, ring.animation(forKey: "turn") == nil else { return }
            let turn = CABasicAnimation(keyPath: "transform.rotation.z")
            turn.fromValue = 0
            turn.toValue = -2 * Double.pi
            turn.duration = 1.2
            turn.repeatCount = .infinity
            turn.isRemovedOnCompletion = false
            ring.add(turn, forKey: "turn")
        }
    }
}

/// A new download's file flies from the pointer to the Downloads button, as in Safari.
@MainActor
enum DownloadFlight {
    private static let targets = NSMapTable<NSWindow, NSView>.weakToWeakObjects()
    private static var flying = 0

    /// An invisible view behind the Downloads button: where files fly to.
    struct Target: NSViewRepresentable {
        func makeNSView(context: Context) -> TargetView { TargetView() }
        func updateNSView(_ view: TargetView, context: Context) {}
    }

    final class TargetView: NSView {
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if let window { targets.setObject(self, forKey: window) }
        }
    }

    static func start(filename: String, in model: BrowserWindowModel) {
        Task {
            // With its button turned off, the button is only now appearing.
            try? await Task.sleep(for: .milliseconds(100))
            guard let window = model.window, window.isVisible, !window.isMiniaturized, let target = targets.object(forKey: window),
                  target.window === window, !target.isHiddenOrHasHiddenAncestor,
                  !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion, flying < 5 else { return }
            fly(icon: icon(for: filename), in: window, to: window.convertToScreen(target.convert(target.bounds, to: nil))) { [weak model] in
                model?.downloadLandings += 1
            }
        }
    }

    /// The icon macOS gives this kind of file. The name decides, since the file is only being made.
    static func icon(for filename: String) -> NSImage {
        NSWorkspace.shared.icon(for: UTType(filenameExtension: (filename as NSString).pathExtension) ?? .data)
    }

    /// Where a file takes off: the pointer, if it is over the window's page, or else the middle of the page.
    nonisolated static func takeoff(pointer: CGPoint, page: CGRect) -> CGPoint {
        page.contains(pointer) ? pointer : CGPoint(x: page.midX, y: page.midY)
    }

    private static func fly(icon: NSImage, in window: NSWindow, to button: CGRect, landed: @escaping () -> Void) {
        // The page and the toolbar are drawn separately, so the file flies in a clear window over both.
        let sky = NSWindow(contentRect: window.frame, styleMask: .borderless, backing: .buffered, defer: false)
        sky.isReleasedWhenClosed = false
        sky.isOpaque = false
        sky.backgroundColor = .clear
        sky.hasShadow = false
        sky.ignoresMouseEvents = true
        sky.isExcludedFromWindowsMenu = true
        sky.animationBehavior = .none
        let view = NSView(frame: CGRect(origin: .zero, size: window.frame.size))
        view.wantsLayer = true
        view.setAccessibilityElement(false)
        sky.contentView = view

        let page = window.convertToScreen(window.contentLayoutRect)
        func local(_ point: CGPoint) -> CGPoint { CGPoint(x: point.x - window.frame.minX, y: point.y - window.frame.minY) }
        let from = local(takeoff(pointer: NSEvent.mouseLocation, page: page)), to = local(CGPoint(x: button.midX, y: button.midY))

        let file = CALayer()
        file.bounds = CGRect(x: 0, y: 0, width: 64, height: 64)
        file.contentsScale = window.backingScaleFactor
        file.contents = icon.layerContents(forContentsScale: window.backingScaleFactor)
        file.position = to
        file.opacity = 0
        view.layer?.addSublayer(file)

        // Up and over, not straight.
        let path = CGMutablePath()
        path.move(to: from)
        path.addQuadCurve(to: to, control: CGPoint(x: from.x + (to.x - from.x) * 0.35, y: max(from.y, to.y)))
        let move = CAKeyframeAnimation(keyPath: "position")
        move.path = path
        let shrink = CAKeyframeAnimation(keyPath: "transform.scale")
        shrink.values = [0.5, 1, 0.3]
        shrink.keyTimes = [0, 0.2, 1]
        let fade = CAKeyframeAnimation(keyPath: "opacity")
        fade.values = [0, 1, 1, 0.3]
        fade.keyTimes = [0, 0.1, 0.85, 1]
        let flight = CAAnimationGroup()
        flight.animations = [move, shrink, fade]
        flight.duration = 0.7
        flight.timingFunction = CAMediaTimingFunction(name: .easeInEaseOut)

        window.addChildWindow(sky, ordered: .above)
        flying += 1
        file.add(flight, forKey: "flight")
        Task {
            try? await Task.sleep(for: .milliseconds(700))
            window.removeChildWindow(sky)
            sky.orderOut(nil)
            flying -= 1
            landed()
        }
    }
}
