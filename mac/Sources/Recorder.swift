import AppKit
import AVFoundation
import ScreenCaptureKit

/// Records a fixed screen region (and optionally system audio) to an H.264/AAC MP4.
final class ScreenRecorder: NSObject, SCStreamOutput, SCStreamDelegate {
    let url: URL
    private let startedAt = Date()
    private let fps: Int32 = 25
    private let queue = DispatchQueue(label: "recorder")
    private var stream: SCStream?
    private var writer: AVAssetWriter!
    private var video: AVAssetWriterInput!
    private var audio: AVAssetWriterInput?
    private var sessionStarted = false
    private var finished = false
    private var lastFrame: CMSampleBuffer?
    private(set) var frames = 0
    /// Called when macOS ends the capture on its own (display removed, user pressed the system stop button…).
    var onInterrupted: (String) -> Void = { _ in }

    var elapsed: TimeInterval { Date().timeIntervalSince(startedAt) }

    init(url: URL) { self.url = url }

    /// `rect` is in global display coordinates (points, top-left origin).
    func start(rect: CGRect, includeAudio: Bool, excluding excluded: Set<CGWindowID>) async throws {
        let content = try await SCShareableContent.excludingDesktopWindows(false, onScreenWindowsOnly: true)
        func overlap(_ d: SCDisplay) -> CGFloat { let r = d.frame.intersection(rect); return r.isNull ? 0 : r.width * r.height }
        guard let display = content.displays.max(by: { overlap($0) < overlap($1) }), overlap(display) > 0 else {
            throw RecorderError("找不到要錄影的螢幕。")
        }
        let visible = display.frame.intersection(rect)
        let mode = CGDisplayCopyDisplayMode(display.displayID)
        let scale = mode.map { CGFloat($0.pixelWidth) / CGFloat(max(1, $0.width)) } ?? 1
        var size = CGSize(width: visible.width * scale, height: visible.height * scale)
        let shrink = min(1, 1920 / size.width, 1080 / size.height)
        size = CGSize(width: size.width * shrink, height: size.height * shrink)
        let w = max(64, Int(size.width) & ~1), h = max(64, Int(size.height) & ~1)

        let cfg = SCStreamConfiguration()
        cfg.sourceRect = visible.offsetBy(dx: -display.frame.minX, dy: -display.frame.minY)
        cfg.width = w
        cfg.height = h
        cfg.minimumFrameInterval = CMTime(value: 1, timescale: fps)
        cfg.pixelFormat = kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange
        cfg.showsCursor = true
        cfg.capturesAudio = includeAudio
        cfg.sampleRate = 48000
        cfg.channelCount = 2
        let filter = SCContentFilter(display: display, excludingWindows: content.windows.filter { excluded.contains($0.windowID) })

        try prepareWriter(width: w, height: h, includeAudio: includeAudio)

        let s = SCStream(filter: filter, configuration: cfg, delegate: self)
        try s.addStreamOutput(self, type: .screen, sampleHandlerQueue: queue)
        if includeAudio { try s.addStreamOutput(self, type: .audio, sampleHandlerQueue: queue) }
        do {
            try await s.startCapture()
        } catch {
            writer.cancelWriting()
            throw error
        }
        stream = s
        Log.write("[錄影] 開始錄製 \(Int(visible.width))x\(Int(visible.height)) -> \(w)x\(h)@\(fps)fps, 聲音=\(includeAudio)")
    }

    func prepareWriter(width w: Int, height h: Int, includeAudio: Bool) throws {
        writer = try AVAssetWriter(outputURL: url, fileType: .mp4)
        video = AVAssetWriterInput(mediaType: .video, outputSettings: [
            AVVideoCodecKey: AVVideoCodecType.h264, AVVideoWidthKey: w, AVVideoHeightKey: h,
            AVVideoCompressionPropertiesKey: [AVVideoAverageBitRateKey: min(max(w * h * 4, 1_500_000), 8_000_000)]
        ])
        video.expectsMediaDataInRealTime = true
        writer.add(video)
        if includeAudio {
            let a = AVAssetWriterInput(mediaType: .audio, outputSettings: [
                AVFormatIDKey: kAudioFormatMPEG4AAC, AVSampleRateKey: 48000, AVNumberOfChannelsKey: 2, AVEncoderBitRateKey: 192_000
            ])
            a.expectsMediaDataInRealTime = true
            writer.add(a)
            audio = a
        }
        guard writer.startWriting() else { throw writer.error ?? RecorderError("無法建立錄影檔。") }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sb: CMSampleBuffer, of type: SCStreamOutputType) {
        handle(sb, type)
    }

    func handle(_ sb: CMSampleBuffer, _ type: SCStreamOutputType) {
        guard !finished, sb.isValid, writer.status == .writing else { return }
        switch type {
        case .screen:
            guard let info = (CMSampleBufferGetSampleAttachmentsArray(sb, createIfNecessary: false) as? [[SCStreamFrameInfo: Any]])?.first,
                  (info[.status] as? Int) == SCFrameStatus.complete.rawValue else { return }
            if !sessionStarted {
                writer.startSession(atSourceTime: sb.presentationTimeStamp)
                sessionStarted = true
            }
            if video.isReadyForMoreMediaData, video.append(sb) { frames += 1; lastFrame = sb }
        case .audio:
            if sessionStarted, let audio, audio.isReadyForMoreMediaData { audio.append(sb) }
        default:
            break
        }
    }

    func stream(_ stream: SCStream, didStopWithError error: Error) {
        Log.write("[錄影] 系統停止擷取: \(error.localizedDescription)")
        DispatchQueue.main.async { self.onInterrupted(error.localizedDescription) }
    }

    /// Finalises the file. Throws when nothing usable was written.
    func stop() async throws {
        try? await stream?.stopCapture()
        let ok = queue.sync { () -> Bool in
            finished = true
            guard sessionStarted, writer.status == .writing else { return false }
            // Only changed frames are delivered, so repeat the last one to cover a static ending.
            let now = CMClockGetTime(CMClockGetHostTimeClock())
            if let last = lastFrame, now > last.presentationTimeStamp, video.isReadyForMoreMediaData {
                let timing = CMSampleTimingInfo(duration: .invalid, presentationTimeStamp: now, decodeTimeStamp: .invalid)
                if let copy = try? CMSampleBuffer(copying: last, withNewTiming: [timing]) { video.append(copy) }
            }
            lastFrame = nil
            video.markAsFinished()
            audio?.markAsFinished()
            return true
        }
        guard ok else {
            let err = writer.error
            if writer.status == .writing { writer.cancelWriting() }
            throw err ?? RecorderError("沒有擷取到任何畫面。")
        }
        await writer.finishWriting()
        Log.write("[錄影] 完成 \(frames) 幀 -> \(url.lastPathComponent)")
        if writer.status != .completed { throw writer.error ?? RecorderError("寫入錄影檔失敗。") }
    }
}

struct RecorderError: LocalizedError {
    let errorDescription: String?
    init(_ m: String) { errorDescription = m }
}

extension NSScreen {
    /// Converts between Cocoa (bottom-left) and Core Graphics (top-left) global coordinates.
    static func flip(_ r: CGRect) -> CGRect {
        CGRect(x: r.minX, y: (screens.first?.frame.maxY ?? 0) - r.maxY, width: r.width, height: r.height)
    }
}

// MARK: - Region selection

private final class KeyPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    convenience init(overlay frame: CGRect) {
        self.init(contentRect: frame, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        isOpaque = false
        backgroundColor = .clear
        hasShadow = false
        level = .screenSaver
        hidesOnDeactivate = false
        isReleasedWhenClosed = false
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        setFrame(frame, display: false)
    }
}

/// Dims every screen and lets the user drag out a rectangle.
final class RegionSelector {
    private var panels: [KeyPanel] = []
    private let done: (CGRect?) -> Void

    init(done: @escaping (CGRect?) -> Void) {
        self.done = done
        for s in NSScreen.screens {
            let p = KeyPanel(overlay: s.frame)
            let v = RegionView(frame: CGRect(origin: .zero, size: s.frame.size))
            v.finish = { [weak self, weak p] r in self?.finish(r.flatMap { p?.convertToScreen($0) }) }
            p.contentView = v
            p.orderFrontRegardless()
            p.makeFirstResponder(v)
            panels.append(p)
        }
        (panels.first { $0.frame.contains(NSEvent.mouseLocation) } ?? panels.first)?.makeKey()
    }

    private func finish(_ r: CGRect?) {
        panels.forEach { $0.close() }
        panels = []
        // Let the dimming overlay leave the screen before the first frame is captured.
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) { [done] in done(r.map(NSScreen.flip)) }
    }
}

private final class RegionView: NSView {
    var finish: (CGRect?) -> Void = { _ in }
    private var origin: CGPoint?
    private var selection = CGRect.zero

    override var acceptsFirstResponder: Bool { true }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func resetCursorRects() { addCursorRect(bounds, cursor: .crosshair) }
    override func keyDown(with e: NSEvent) { if e.keyCode == 53 { finish(nil) } }
    override func rightMouseDown(with e: NSEvent) { finish(nil) }
    override func mouseDown(with e: NSEvent) { origin = convert(e.locationInWindow, from: nil) }
    override func mouseDragged(with e: NSEvent) {
        guard let o = origin else { return }
        let p = convert(e.locationInWindow, from: nil)
        selection = CGRect(x: min(o.x, p.x), y: min(o.y, p.y), width: abs(p.x - o.x), height: abs(p.y - o.y)).intersection(bounds)
        needsDisplay = true
    }
    override func mouseUp(with e: NSEvent) {
        guard origin != nil else { return }
        finish(selection.width >= 64 && selection.height >= 64 ? selection : nil)
    }

    override func draw(_ dirty: NSRect) {
        NSColor(hex: 0x1A1522, 0.33).setFill()
        bounds.fill()
        pill("請按住滑鼠左鍵拖曳框選錄影區域（放開即開始錄影 · 右鍵或 Esc 取消）", at: CGPoint(x: 24, y: bounds.maxY - 70),
             size: 13.5, fg: NSColor(hex: 0x43384D), bg: NSColor(hex: 0xFFFFFF, 0.91), border: NSColor(hex: 0xFF8FAB))
        guard !selection.isEmpty else { return }
        NSColor(hex: 0x38BDF8, 0.16).setFill()
        selection.fill()
        let p = NSBezierPath(roundedRect: selection, xRadius: 3, yRadius: 3)
        p.lineWidth = 2.5
        NSColor(hex: 0xFF2E55).setStroke()
        p.stroke()
        let k = window?.backingScaleFactor ?? 1
        pill("\(Int(selection.width * k)) × \(Int(selection.height * k))", at: CGPoint(x: selection.minX, y: min(selection.maxY + 6, bounds.maxY - 30)),
             size: 12, fg: .white, bg: NSColor(hex: 0x43384D, 0.9), border: nil)
    }

    private func pill(_ text: String, at p: CGPoint, size: CGFloat, fg: NSColor, bg: NSColor, border: NSColor?) {
        let s = NSAttributedString(string: text, attributes: [.font: NSFont.boldSystemFont(ofSize: size), .foregroundColor: fg])
        let r = CGRect(origin: p, size: CGSize(width: s.size().width + 24, height: s.size().height + 12))
        let path = NSBezierPath(roundedRect: r, xRadius: 10, yRadius: 10)
        bg.setFill()
        path.fill()
        if let border { border.setStroke(); path.lineWidth = 1.5; path.stroke() }
        s.draw(at: CGPoint(x: r.minX + 12, y: r.minY + 6))
    }
}

/// Click-through dashed frame around the recorded area; excluded from the recording itself.
final class RecordingBorder {
    private let panel: KeyPanel
    private let view: BorderView
    var windowID: CGWindowID { CGWindowID(panel.windowNumber) }

    private final class BorderView: NSView {
        var text = "● REC" { didSet { needsDisplay = true } }
        override func draw(_ dirty: NSRect) {
            let p = NSBezierPath(roundedRect: bounds.insetBy(dx: 2, dy: 2), xRadius: 4, yRadius: 4)
            p.lineWidth = 3.5
            p.setLineDash([17, 10], count: 2, phase: 0)
            NSColor(hex: 0xFF2E55).setStroke()
            p.stroke()
            let s = NSAttributedString(string: text, attributes: [.font: NSFont.monospacedDigitSystemFont(ofSize: 11, weight: .bold), .foregroundColor: NSColor.white])
            let r = CGRect(x: 6, y: bounds.maxY - 6 - 18, width: s.size().width + 14, height: 18)
            NSColor(hex: 0xFF2E55, 0.87).setFill()
            NSBezierPath(roundedRect: r, xRadius: 6, yRadius: 6).fill()
            s.draw(at: CGPoint(x: r.minX + 7, y: r.midY - s.size().height / 2))
        }
    }

    /// `rect` in global top-left coordinates.
    init(rect: CGRect) {
        let frame = NSScreen.flip(rect).insetBy(dx: -4, dy: -4)
        panel = KeyPanel(overlay: frame)
        panel.ignoresMouseEvents = true
        view = BorderView(frame: CGRect(origin: .zero, size: frame.size))
        panel.contentView = view
        panel.orderFrontRegardless()
    }

    func update(_ time: String) { view.text = "● REC \(time)" }
    func close() { panel.close() }
}
