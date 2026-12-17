import AppKit
import Network
import SwiftUI

extension NSColor {
    convenience init(hex: UInt32, _ alpha: CGFloat = 1) {
        self.init(srgbRed: CGFloat(hex >> 16 & 255) / 255, green: CGFloat(hex >> 8 & 255) / 255, blue: CGFloat(hex & 255) / 255, alpha: alpha)
    }
}
extension Color {
    init(_ hex: UInt32, _ alpha: CGFloat = 1) { self.init(nsColor: NSColor(hex: hex, alpha)) }
}

/// Shows the newest decoded frame; handles rotation and stretch in the layer.
final class VideoView: NSView {
    private let video = CALayer()
    private let lock = NSLock()
    private var pending: CVPixelBuffer?
    private var current: CVPixelBuffer?
    var rotation = 0 { didSet { layoutVideo() } }
    var stretch = false { didSet { video.contentsGravity = stretch ? .resize : .resizeAspect } }

    override init(frame: NSRect) {
        super.init(frame: frame)
        wantsLayer = true
        layer?.masksToBounds = true
        video.contentsGravity = .resizeAspect
        video.minificationFilter = .trilinear
        layer?.addSublayer(video)
    }
    required init?(coder: NSCoder) { fatalError() }

    override func hitTest(_ point: NSPoint) -> NSView? { nil }  // SwiftUI handles clicks and the context menu
    override func layout() { super.layout(); layoutVideo() }

    private func layoutVideo() {
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        let sideways = rotation % 180 != 0
        video.setAffineTransform(.identity)
        video.bounds = CGRect(x: 0, y: 0, width: sideways ? bounds.height : bounds.width, height: sideways ? bounds.width : bounds.height)
        video.position = CGPoint(x: bounds.midX, y: bounds.midY)
        video.setAffineTransform(CGAffineTransform(rotationAngle: -CGFloat(rotation) * .pi / 180))  // y-up: negative is clockwise
        CATransaction.commit()
    }

    /// Thread-safe. Frames arriving faster than the main thread can show them are dropped.
    func show(_ frame: CVPixelBuffer) {
        let schedule = lock.withLock { () -> Bool in
            defer { pending = frame }
            return pending == nil
        }
        if schedule { DispatchQueue.main.async { self.flush() } }
    }

    private func flush() {
        guard let f = lock.withLock({ () -> CVPixelBuffer? in defer { pending = nil }; return pending }) else { return }
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        video.contents = CVPixelBufferGetIOSurface(f)?.takeUnretainedValue()
        CATransaction.commit()
        current = f
    }

    func clear() {
        lock.withLock { pending = nil }
        video.contents = nil
        current = nil
    }
}

final class SlotModel: ObservableObject, Identifiable {
    let id: Int
    let view = VideoView()
    @Published var connected = false
    @Published var name = ""
    @Published var status = ""
    @Published var hasVideo = false
    @Published var muted = false
    @Published var rotation = 0 { didSet { view.rotation = rotation } }

    private let lock = NSLock()
    private var live = false
    private var count = 0
    private var since = Date()
    private var lastSize = CGSize.zero

    init(id: Int) { self.id = id }

    func connect(name: String) {
        lock.withLock { live = true; count = 0; since = Date(); lastSize = .zero }
        connected = true
        self.name = name
        status = "連線中…"
    }

    func disconnect() {
        lock.withLock { live = false }
        connected = false
        hasVideo = false
        name = ""
        status = ""
        rotation = 0
        view.clear()
    }

    /// Called on the decoder thread.
    func push(_ f: CVPixelBuffer) {
        let size = CGSize(width: CVPixelBufferGetWidth(f), height: CVPixelBufferGetHeight(f))
        var text: String?
        let ok = lock.withLock { () -> Bool in
            guard live else { return false }
            count += 1
            let dt = Date().timeIntervalSince(since)
            if size != lastSize {
                lastSize = size
                text = "\(Int(size.width))×\(Int(size.height))"
            }
            if dt >= 1 {
                text = "\(Int(size.width))×\(Int(size.height)) · \(Int((Double(count) / dt).rounded())) FPS"
                count = 0
                since = Date()
            }
            return true
        }
        guard ok else { return }
        view.show(f)
        if let text {
            DispatchQueue.main.async {
                guard self.connected else { return }
                self.status = text
                if !self.hasVideo { self.hasVideo = true }
            }
        }
    }
}

enum LayoutMode: Equatable { case auto, quad, single(Int) }
enum DrawTool { case pointer, pen, highlighter, eraser }
enum RecordTarget { case app, slot, region }

final class AppModel: ObservableObject, AirPlayServerDelegate {
    let slots = (0..<AirPlayServer.maxSlots).map(SlotModel.init)
    let canvas = AnnotationView()
    weak var window: NSWindow?

    @Published var layout = LayoutMode.auto
    @Published var stretch = false
    @Published var fullscreen = false
    @Published var networkText = "啟動中…"
    @Published var serviceOK = false
    @Published var nameField = ""
    @Published var connectedCount = 0

    @Published var drawOpen = false
    @Published var tool = DrawTool.pointer { didSet { canvas.tool = tool } }
    @Published var color: UInt32 = 0xFF4D6D { didSet { canvas.color = NSColor(hex: color) } }
    @Published var thickness: CGFloat = 6 { didSet { canvas.thickness = thickness } }

    @Published var recOpen = false
    @Published var recTarget = RecordTarget.app
    @Published var recSlot = 0
    @Published var recAudio = true
    @Published var recording = false
    @Published var recTime = "00:00"

    private var settings = AppSettings.load()
    private let server: AirPlayServer
    private var recorder: ScreenRecorder?
    private var recBusy = false
    private var border: RecordingBorder?
    private var selector: RegionSelector?
    private var timer: Timer?
    private let monitor = NWPathMonitor()
    private var bonjourError: Int32 = 0
    private var displayActivity: NSObjectProtocol?

    init() {
        let host = Host.current().localizedName ?? "Mac"
        let fallback = "投上來-\(host)"
        let name = settings.serverName ?? (fallback.count > 24 ? "投上來 AirPlay" : fallback)
        server = AirPlayServer(name: Self.bonjourSafe(name))
        nameField = server.name
        stretch = settings.stretchFill
        slots.forEach { $0.view.stretch = stretch }
        canvas.color = NSColor(hex: color)
        canvas.thickness = thickness
        server.delegate = self
    }

    /// Bonjour names are limited to 63 UTF-8 bytes, 13 of which AirTunes uses for the device ID.
    static func bonjourSafe(_ s: String) -> String {
        var out = s.trimmingCharacters(in: .whitespacesAndNewlines)
        while out.utf8.count > 50 { out.removeLast() }
        return out.isEmpty ? "投上來 AirPlay" : out
    }

    func start() {
        do {
            try server.start()
            serviceOK = true
        } catch {
            networkText = "啟動失敗：\(error.localizedDescription)"
            alert("無法啟動 AirPlay 接收服務", error.localizedDescription, style: .warning)
            return
        }
        monitor.pathUpdateHandler = { [weak self] _ in self?.refreshNetwork() }
        monitor.start(queue: .main)
    }

    func shutdown() { server.shutdownServer() }

    private func refreshNetwork() {
        guard bonjourError == 0 else { return }
        let ips = Net.interfaces().ipv4
        networkText = ips.isEmpty ? "未偵測到區網 IP，請連接 Wi-Fi" : "運作中 · 區網 IP：\(ips.prefix(2).joined(separator: " / "))"
        serviceOK = !ips.isEmpty
    }

    // MARK: AirPlayServerDelegate (background threads)

    func slotConnected(_ i: Int, name: String, ip: String) {
        DispatchQueue.main.async { [self] in
            slots[i].connect(name: name.isEmpty ? ip : name)
            slots[i].rotation = settings.deviceRotations[slots[i].name] ?? 0
            connectionsChanged()
        }
    }

    func slotDisconnected(_ i: Int) {
        DispatchQueue.main.async { [self] in
            slots[i].disconnect()
            if layout == .single(i) { layout = .auto }
            connectionsChanged()
        }
    }

    func slotStatus(_ i: Int, _ status: String) {
        DispatchQueue.main.async { [self] in
            if slots[i].connected && !slots[i].hasVideo { slots[i].status = status }
        }
    }

    func slotFrame(_ i: Int, _ frame: CVPixelBuffer) { slots[i].push(frame) }

    func bonjourFailed(_ code: Int32) {
        DispatchQueue.main.async { [self] in
            bonjourError = code
            serviceOK = false
            networkText = code == -65570
                ? "未取得「區域網路」權限，請至 系統設定 › 隱私權與安全性 › 區域網路 開啟"
                : "Bonjour 廣播失敗（\(code)）"
        }
    }

    private func connectionsChanged() {
        connectedCount = slots.filter(\.connected).count
        // Keep the projector awake while something is being shown.
        if connectedCount > 0, displayActivity == nil {
            displayActivity = ProcessInfo.processInfo.beginActivity(options: [.idleDisplaySleepDisabled, .userInitiated], reason: "AirPlay 投影中")
        } else if connectedCount == 0, let a = displayActivity {
            ProcessInfo.processInfo.endActivity(a)
            displayActivity = nil
        }
    }

    // MARK: Layout

    /// Unit rectangles of the visible slots. Auto: 0-1 device = full, 2 = side by side, 3-4 = quad.
    var slotRects: [Int: CGRect] {
        let full = CGRect(x: 0, y: 0, width: 1, height: 1)
        let quad = Dictionary(uniqueKeysWithValues: (0..<4).map { ($0, CGRect(x: CGFloat($0 % 2) / 2, y: CGFloat($0 / 2) / 2, width: 0.5, height: 0.5)) })
        switch layout {
        case .single(let i): return [i: full]
        case .quad: return quad
        case .auto:
            let active = slots.filter(\.connected).map(\.id)
            switch active.count {
            case 0: return [0: full]
            case 1: return [active[0]: full]
            case 2: return [active[0]: CGRect(x: 0, y: 0, width: 0.5, height: 1), active[1]: CGRect(x: 0.5, y: 0, width: 0.5, height: 1)]
            default: return quad
            }
        }
    }

    func toggleMaximize(_ i: Int) { layout = layout == .single(i) ? .auto : .single(i) }

    // MARK: Actions

    func applyName() {
        guard !nameField.trimmingCharacters(in: .whitespaces).isEmpty else {
            alert("請輸入有效的接收名稱。", "")
            return
        }
        let n = Self.bonjourSafe(nameField)
        nameField = n
        window?.makeFirstResponder(nil)
        settings.serverName = n
        settings.save()
        bonjourError = 0
        server.rename(n)
        refreshNetwork()
    }

    func toggleStretch() {
        stretch.toggle()
        slots.forEach { $0.view.stretch = stretch }
        settings.stretchFill = stretch
        settings.save()
    }

    func rotate(_ s: SlotModel, to degrees: Int) {
        s.rotation = degrees % 360
        guard s.connected else { return }
        settings.deviceRotations[s.name] = s.rotation == 0 ? nil : s.rotation
        settings.save()
    }

    func toggleMute(_ s: SlotModel) {
        s.muted.toggle()
        server.setMuted(slot: s.id, s.muted)
    }

    func disconnect(_ s: SlotModel) {
        DispatchQueue.global().async { [server] in server.disconnect(slot: s.id) }
    }

    func toggleFullscreen() { window?.toggleFullScreen(nil) }

    func openFirewall() {
        alert("防火牆與區域網路權限",
              "如果 iPhone / iPad 找不到或連不上這台 Mac：\n\n1. 確認兩者連到同一個 Wi-Fi。\n2. 系統設定 › 網路 › 防火牆：若已開啟，請在「選項」中允許「投上來AirPlay」接受傳入連線，並關閉「阻擋所有傳入連線」。\n3. 系統設定 › 隱私權與安全性 › 區域網路：開啟「投上來AirPlay」。",
              buttons: ["開啟防火牆設定", "關閉"]) { if $0 == 0 { self.open("x-apple.systempreferences:com.apple.Network-Settings.extension?Firewall") } }
    }

    func openLog() { NSWorkspace.shared.open(AppFiles.log) }
    func open(_ url: String) { if let u = URL(string: url) { NSWorkspace.shared.open(u) } }

    func alert(_ title: String, _ text: String, style: NSAlert.Style = .informational, buttons: [String] = ["好"], done: @escaping (Int) -> Void = { _ in }) {
        let a = NSAlert()
        a.messageText = title
        a.informativeText = text
        a.alertStyle = style
        buttons.forEach { a.addButton(withTitle: $0) }
        let finish = { (r: NSApplication.ModalResponse) in done(r.rawValue - NSApplication.ModalResponse.alertFirstButtonReturn.rawValue) }
        if let window, window.isVisible { a.beginSheetModal(for: window, completionHandler: finish) } else { finish(a.runModal()) }
    }

    // MARK: Drawing

    func openDrawing() { drawOpen = true; if tool == .pointer { tool = .pen } }
    func closeDrawing() { drawOpen = false; tool = .pointer }
    func pick(color c: UInt32) { color = c; if tool == .pointer || tool == .eraser { tool = .pen } }
    func pick(thickness t: CGFloat) { thickness = t; if tool == .pointer || tool == .eraser { tool = .pen } }

    // MARK: Recording

    func pickTarget(_ t: RecordTarget) {
        recTarget = t
        if t == .region { toggleRecording() }
    }

    func toggleRecording() {
        if recording { Task { @MainActor in await stopRecording(notify: true) }; return }
        guard !recBusy, selector == nil else { return }
        guard CGPreflightScreenCaptureAccess() || CGRequestScreenCaptureAccess() else {
            alert("需要「螢幕與系統錄音」權限",
                  "請在 系統設定 › 隱私權與安全性 › 螢幕與系統錄音 中開啟「投上來AirPlay」，然後重新啟動本程式。",
                  buttons: ["開啟設定", "稍後"]) { if $0 == 0 { self.open("x-apple.systempreferences:com.apple.preference.security?Privacy_ScreenCapture") } }
            return
        }
        switch recTarget {
        case .app:
            if let v = window?.contentView { begin(screenRect(of: v), "全程式") }
        case .slot:
            guard slotRects[recSlot] != nil else {
                alert("裝置 \(recSlot + 1) 目前未顯示在畫面上", "請先切換到該裝置，或改選「全程式 / 框選區域」。")
                return
            }
            begin(screenRect(of: slots[recSlot].view), "裝置\(recSlot + 1)")
        case .region:
            recOpen = false
            selector = RegionSelector { [weak self] r in
                guard let self else { return }
                self.selector = nil
                self.window?.makeKeyAndOrderFront(nil)
                if let r { self.begin(r, "框選區域") } else { self.recOpen = true }
            }
        }
    }

    private func screenRect(of v: NSView) -> CGRect {
        guard let w = v.window else { return .zero }
        return NSScreen.flip(w.convertToScreen(v.convert(v.bounds, to: nil)))
    }

    private func begin(_ rect: CGRect, _ label: String) {
        recBusy = true
        recOpen = false
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyyMMdd_HHmmss"
        let url = AppFiles.recordings.appendingPathComponent("AirPlay錄影_\(label)_\(f.string(from: Date())).mp4")
        let b = RecordingBorder(rect: rect)
        border = b
        Task { @MainActor [self] in
            defer { recBusy = false }
            do {
                try FileManager.default.createDirectory(at: AppFiles.recordings, withIntermediateDirectories: true)
                let r = ScreenRecorder(url: url)
                r.onInterrupted = { [weak self] _ in Task { @MainActor in await self?.stopRecording(notify: true) } }
                try await r.start(rect: rect, includeAudio: recAudio, excluding: [b.windowID])
                recorder = r
                recording = true
                recTime = "00:00"
                timer = Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in MainActor.assumeIsolated { self?.tick() } }
            } catch {
                border?.close()
                border = nil
                recOpen = true
                Log.write("[錄影] 無法啟動: \(error)")
                alert("無法啟動錄影", error.localizedDescription, style: .warning)
            }
        }
    }

    @MainActor private func tick() {
        guard let recorder else { return }
        let t = Int(recorder.elapsed)
        recTime = t >= 3600 ? String(format: "%02d:%02d:%02d", t / 3600, t / 60 % 60, t % 60) : String(format: "%02d:%02d", t / 60, t % 60)
        border?.update(recTime)
    }

    @MainActor func stopRecording(notify: Bool) async {
        guard let r = recorder else { return }
        recorder = nil
        timer?.invalidate()
        border?.close()
        border = nil
        var failure: String?
        do { try await r.stop() } catch { failure = error.localizedDescription; Log.write("[錄影] 失敗: \(error)") }
        recording = false
        guard notify else { return }
        if let failure {
            alert("錄影失敗", "\(failure)\n\n可點選上方「📄 記錄」查看詳細資訊。", style: .warning)
        } else {
            let size = ((try? FileManager.default.attributesOfItem(atPath: r.url.path)[.size]) as? Int) ?? 0
            alert("錄影完成", "共 \(r.frames) 幀，\(ByteCountFormatter.string(fromByteCount: Int64(size), countStyle: .file))\n\n\(r.url.path)",
                  buttons: ["在 Finder 中顯示", "關閉"]) { if $0 == 0 { NSWorkspace.shared.activateFileViewerSelecting([r.url]) } }
        }
    }

    func openRecordings() {
        try? FileManager.default.createDirectory(at: AppFiles.recordings, withIntermediateDirectories: true)
        NSWorkspace.shared.open(AppFiles.recordings)
    }
}
