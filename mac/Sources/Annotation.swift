import AppKit

/// Freehand drawing on top of the projected screens.
final class AnnotationView: NSView {
    private final class Stroke {
        let color: NSColor, width: CGFloat, highlighter: Bool
        var points: [CGPoint]
        init(_ c: NSColor, _ w: CGFloat, _ h: Bool, _ p: CGPoint) { color = c; width = w; highlighter = h; points = [p] }

        var path: NSBezierPath {
            let p = NSBezierPath()
            p.lineWidth = width
            p.lineCapStyle = highlighter ? .square : .round
            p.lineJoinStyle = .round
            p.move(to: points[0])
            if points.count < 3 {
                p.line(to: points.count == 1 ? CGPoint(x: points[0].x + 0.1, y: points[0].y) : points[1])
                return p
            }
            for i in 1..<points.count - 1 {  // smooth through midpoints
                let c = points[i], n = points[i + 1]
                let a = p.currentPoint, b = CGPoint(x: (c.x + n.x) / 2, y: (c.y + n.y) / 2)
                p.curve(to: b, controlPoint1: CGPoint(x: a.x + (c.x - a.x) * 2 / 3, y: a.y + (c.y - a.y) * 2 / 3),
                        controlPoint2: CGPoint(x: b.x + (c.x - b.x) * 2 / 3, y: b.y + (c.y - b.y) * 2 / 3))
            }
            p.line(to: points.last!)
            return p
        }

        func hit(_ q: CGPoint) -> Bool {
            let r = max(width / 2, 4) + 5
            guard points.count > 1 else { return hypot(points[0].x - q.x, points[0].y - q.y) <= r }
            return zip(points, points.dropFirst()).contains { a, b in
                let d = CGPoint(x: b.x - a.x, y: b.y - a.y), l = d.x * d.x + d.y * d.y
                let t = l == 0 ? 0 : min(max(((q.x - a.x) * d.x + (q.y - a.y) * d.y) / l, 0), 1)
                return hypot(a.x + t * d.x - q.x, a.y + t * d.y - q.y) <= r
            }
        }
    }

    var tool = DrawTool.pointer { didSet { window?.invalidateCursorRects(for: self) } }
    var color = NSColor.red
    var thickness: CGFloat = 6
    private var strokes: [Stroke] = []
    private var active: Stroke?

    override var isFlipped: Bool { true }  // strokes stay anchored to the top-left when the window resizes
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func hitTest(_ p: NSPoint) -> NSView? { tool == .pointer ? nil : super.hitTest(p) }
    override func resetCursorRects() {
        if tool != .pointer { addCursorRect(bounds, cursor: tool == .eraser ? .pointingHand : .crosshair) }
    }

    override func mouseDown(with e: NSEvent) {
        let p = convert(e.locationInWindow, from: nil)
        if tool == .eraser { erase(p); return }
        let h = tool == .highlighter
        let s = Stroke(color, h ? thickness * 2.6 : thickness, h, p)
        strokes.append(s)
        active = s
        needsDisplay = true
    }
    override func mouseDragged(with e: NSEvent) {
        let p = convert(e.locationInWindow, from: nil)
        if tool == .eraser { erase(p) } else { active?.points.append(p); needsDisplay = true }
    }
    override func mouseUp(with e: NSEvent) { active = nil }

    private func erase(_ p: CGPoint) {
        strokes.removeAll { $0.hit(p) }
        needsDisplay = true
    }

    func undo() { _ = strokes.popLast(); needsDisplay = true }
    func clear() { strokes = []; needsDisplay = true }

    override func draw(_ dirty: NSRect) {
        for s in strokes {
            s.color.withAlphaComponent(s.highlighter ? 0.45 : 1).setStroke()
            s.path.stroke()
        }
    }
}
