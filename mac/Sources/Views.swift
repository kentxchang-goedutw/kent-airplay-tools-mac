import SwiftUI

// @State is avoided on purpose: in recent SDKs it is a macro that needs full Xcode, and this
// project builds with the Command Line Tools alone.
private final class Hover: ObservableObject { @Published var on = false }

// MARK: - Macaron pill buttons

enum Pill {
    case normal, accent, mint, lemon, sky, peach, overlay
    var bg: Color {
        switch self {
        case .normal: return Color(0xF7F1FA)
        case .accent: return Color(0xFF8FAB)
        case .mint: return Color(0xDEF7EE)
        case .lemon: return Color(0xFFF5CC)
        case .sky: return Color(0xE2F2FF)
        case .peach: return Color(0xFFE8DC)
        case .overlay: return Color(0xFFFFFF, 0.95)
        }
    }
    var border: Color {
        switch self {
        case .normal, .overlay: return Color(0xE4D7EE)
        case .accent: return Color(0xF57396)
        case .mint: return Color(0xA7E8D2)
        case .lemon: return Color(0xF5DC84)
        case .sky: return Color(0xAED9FA)
        case .peach: return Color(0xFBC4A8)
        }
    }
    var fg: Color {
        switch self {
        case .normal, .overlay: return Color(0x4A3F55)
        case .accent: return .white
        case .mint: return Color(0x1E6B58)
        case .lemon: return Color(0x7A5A00)
        case .sky: return Color(0x1F5E8C)
        case .peach: return Color(0x96421E)
        }
    }
}

private struct PillBody: View {
    let label: ButtonStyleConfiguration.Label
    let pressed: Bool
    let pill: Pill, h: CGFloat, v: CGFloat, fill: Bool
    @StateObject private var hover = Hover()
    @Environment(\.isEnabled) private var enabled

    var body: some View {
        let accent = pill == .accent
        let bg = pressed ? Color(accent ? 0xE86588 : 0xFFD6E5) : hover.on ? Color(accent ? 0xF77B9B : 0xFFEAF2) : pill.bg
        label
            .lineLimit(1)
            .fixedSize()
            .padding(.horizontal, h).padding(.vertical, v)
            .frame(maxWidth: fill ? .infinity : nil)
            .background(RoundedRectangle(cornerRadius: 12).fill(bg))
            .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(hover.on && !accent ? Color(0xF4ABC4) : pill.border, lineWidth: 1.2))
            .contentShape(RoundedRectangle(cornerRadius: 12))
            .opacity(enabled ? 1 : 0.5)
            .onHover { hover.on = $0 && enabled }
    }
}

private struct PillStyle: ButtonStyle {
    var pill: Pill, h: CGFloat, v: CGFloat, fill: Bool
    func makeBody(configuration c: Configuration) -> some View {
        PillBody(label: c.label, pressed: c.isPressed, pill: pill, h: h, v: v, fill: fill)
    }
}

private struct PillButton: View {
    var title: String
    var pill = Pill.normal
    var size: CGFloat = 12
    var h: CGFloat = 10
    var v: CGFloat = 4.5
    var fill = false
    var fg: Color?
    var help = ""
    var action: () -> Void

    var body: some View {
        Button(action: action) {
            Text(title).font(.system(size: size, weight: .semibold)).foregroundColor(fg ?? pill.fg)
        }
        .buttonStyle(PillStyle(pill: pill, h: h, v: v, fill: fill))
        .help(help)
    }
}

/// Right-aligned wrapping row.
private struct Flow: Layout {
    var spacing: CGFloat = 5

    private func rows(_ subs: Subviews, _ width: CGFloat) -> [(items: [(Int, CGSize)], width: CGFloat, height: CGFloat)] {
        var out: [(items: [(Int, CGSize)], width: CGFloat, height: CGFloat)] = []
        for i in subs.indices {
            let s = subs[i].sizeThatFits(.unspecified)
            if var r = out.last, r.width + spacing + s.width <= width {
                r.items.append((i, s))
                r.width += spacing + s.width
                r.height = max(r.height, s.height)
                out[out.count - 1] = r
            } else {
                out.append(([(i, s)], s.width, s.height))
            }
        }
        return out
    }

    func sizeThatFits(proposal p: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let r = rows(subviews, p.width ?? .infinity)
        return CGSize(width: p.width ?? r.map(\.width).max() ?? 0, height: r.map(\.height).reduce(0, +) + spacing * CGFloat(max(0, r.count - 1)))
    }

    func placeSubviews(in b: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        var y = b.minY
        for r in rows(subviews, b.width) {
            var x = b.maxX - r.width
            for (i, s) in r.items {
                subviews[i].place(at: CGPoint(x: x, y: y + (r.height - s.height) / 2), proposal: .unspecified)
                x += s.width + spacing
            }
            y += r.height + spacing
        }
    }
}

// MARK: - Root

struct RootView: View {
    @ObservedObject var m: AppModel

    var body: some View {
        VStack(spacing: 0) {
            if !m.fullscreen { TopBar(m: m) }
            ZStack {
                Stage(m: m).padding(m.fullscreen ? 0 : 12)
                Canvas(view: m.canvas).allowsHitTesting(m.tool != .pointer)
                HStack(spacing: 0) {
                    RecordPanel(m: m)
                    Spacer(minLength: 0)
                    DrawPanel(m: m)
                }
                if m.fullscreen { ExitFullscreenButton { m.toggleFullscreen() } }
            }
            if !m.fullscreen { Footer(m: m) }
        }
        .background(m.fullscreen ? Color.black : Color(0xFFF9F5))
        .ignoresSafeArea()
    }

    private struct Canvas: NSViewRepresentable {
        let view: AnnotationView
        func makeNSView(context: Context) -> AnnotationView { view }
        func updateNSView(_ v: AnnotationView, context: Context) {}
    }
}

private struct ExitFullscreenButton: View {
    let action: () -> Void
    @StateObject private var hover = Hover()
    var body: some View {
        Button(action: action) {
            Text("❐ 退出全螢幕").font(.system(size: 12.5, weight: .semibold)).foregroundColor(.white)
                .padding(.horizontal, 12).padding(.vertical, 6)
                .background(RoundedRectangle(cornerRadius: 14).fill(Color(0x241E2B, 0.69)))
                .overlay(RoundedRectangle(cornerRadius: 14).strokeBorder(Color(0xFFFFFF, 0.44)))
        }
        .buttonStyle(.plain)
        .opacity(hover.on ? 0.95 : 0.45)
        .onHover { hover.on = $0 }
        .help("退出全螢幕 (Esc)")
        .padding(14)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topTrailing)
    }
}

// MARK: - Top bar and footer

private struct TopBar: View {
    @ObservedObject var m: AppModel

    var body: some View {
        HStack(spacing: 14) {
            HStack(spacing: 9) {
                Image(nsImage: NSApp.applicationIconImage).resizable().interpolation(.high).frame(width: 38, height: 38)
                VStack(alignment: .leading, spacing: 1) {
                    Text("投上來 AirPlay").font(.system(size: 15.5, weight: .bold)).foregroundColor(Color(0x43384D))
                    HStack(spacing: 5) {
                        Circle().fill(m.serviceOK ? Color(0x22C55E) : Color(0xEF4444)).frame(width: 8, height: 8)
                        Text(m.networkText).font(.system(size: 11)).foregroundColor(Color(0x887B94))
                    }
                }
                .fixedSize()
            }
            Flow {
                HStack(spacing: 0) {
                    Text("名稱：").font(.system(size: 11.5)).foregroundColor(Color(0x887B94))
                    TextField("", text: $m.nameField)
                        .textFieldStyle(.plain)
                        .font(.system(size: 12, weight: .bold))
                        .foregroundColor(Color(0x43384D))
                        .frame(width: 130)
                        .onSubmit { m.applyName() }
                }
                .padding(.horizontal, 9).padding(.vertical, 4.5)
                .background(RoundedRectangle(cornerRadius: 12).fill(Color(0xFFF6FA)))
                .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(Color(0xF2D7E4), lineWidth: 1.2))

                PillButton(title: "套用", pill: .mint, help: "套用新的 AirPlay 顯示名稱") { m.applyName() }
                PillButton(title: "🛡 防火牆", pill: .lemon, help: "找不到裝置或無法連線時的防火牆與權限設定") { m.openFirewall() }
                PillButton(title: "📄 記錄", pill: .sky, help: "開啟連線記錄檔（疑難排解用）") { m.openLog() }
                PillButton(title: "✨ 自動", pill: m.layout == .auto ? .accent : .normal,
                           help: "依連線台數自動排版：1台全畫面、2台左右分割、3~4台四分割") { m.layout = .auto }
                PillButton(title: "⊞ 四格", pill: m.layout == .quad ? .accent : .normal) { m.layout = .quad }
                HStack(spacing: 3) {
                    ForEach(m.slots) { SlotPick(m: m, s: $0) }
                }
                PillButton(title: m.stretch ? "↔ 已拉伸" : "↔ 拉伸", pill: m.stretch ? .accent : .normal,
                           help: "切換「維持原比例」或「拉伸填滿整個畫面」") { m.toggleStretch() }
                PillButton(title: "⛶ 全螢幕", pill: .peach, help: "切換純投影全螢幕模式（隱藏所有工具列，按 Esc 退出）") { m.toggleFullscreen() }
            }
        }
        .padding(.horizontal, 14).padding(.vertical, 9)
        .background(Color.white)
        .overlay(Rectangle().fill(Color(0xF0E2EC)).frame(height: 1.5), alignment: .bottom)
    }

    private struct SlotPick: View {
        @ObservedObject var m: AppModel
        @ObservedObject var s: SlotModel
        var body: some View {
            let on = m.layout == .single(s.id)
            PillButton(title: "\(s.connected ? "●" : "○") \(s.id + 1)", pill: on ? .accent : .normal, h: 8,
                       fg: on ? .white : Color(s.connected ? 0x1E8066 : 0x7D708A), help: "最大化裝置 \(s.id + 1)") { m.layout = .single(s.id) }
        }
    }
}

private struct Footer: View {
    @ObservedObject var m: AppModel
    var body: some View {
        HStack(spacing: 18) {
            HStack(spacing: 0) {
                Text("Made by ").foregroundColor(Color(0x5A4E66))
                Text("阿剛老師").bold().underline().foregroundColor(Color(0xE05780))
                    .onTapGesture { m.open("https://kentxchang.blogspot.tw") }
                    .help("開啟阿剛老師部落格 (https://kentxchang.blogspot.tw)")
            }
            .font(.system(size: 12.5))
            .fixedSize()
            HStack(spacing: 0) {
                Text("創用CC授權：本軟體採 ").fixedSize()
                Text("CC BY-NC-SA 4.0 (姓名標示-非商業性-相同方式分享)").underline().foregroundColor(Color(0x4389C6)).fixedSize()
                    .onTapGesture { m.open("https://creativecommons.org/licenses/by-nc-sa/4.0/deed.zh-hant") }
                Text("，歡迎免費使用與分享，請保留署名且勿作商業用途。").truncationMode(.tail)
            }
            .font(.system(size: 11.5)).foregroundColor(Color(0x887B94)).lineLimit(1)
            Spacer(minLength: 0)
            Text("已連線：\(m.connectedCount) / 4")
                .font(.system(size: 11.5, weight: .bold)).foregroundColor(Color(0x1E6B58))
                .fixedSize()
                .padding(.horizontal, 10).padding(.vertical, 3)
                .background(RoundedRectangle(cornerRadius: 10).fill(Color(0xDEF7EE)))
                .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(Color(0xA7E8D2)))
        }
        .padding(.horizontal, 16).padding(.vertical, 8)
        .background(Color.white)
        .overlay(Rectangle().fill(Color(0xF0E2EC)).frame(height: 1.5), alignment: .top)
    }
}

// MARK: - Projection stage

private struct Stage: View {
    @ObservedObject var m: AppModel
    var body: some View {
        GeometryReader { g in
            // All four slots stay in the tree so switching layouts never interrupts a picture.
            ForEach(m.slots) { s in
                let r = m.slotRects[s.id]
                let u = r ?? CGRect(x: 0, y: 0, width: 1, height: 1)
                SlotView(m: m, s: s)
                    .padding(m.fullscreen ? 0 : 6)
                    .frame(width: u.width * g.size.width, height: u.height * g.size.height)
                    .offset(x: u.minX * g.size.width, y: u.minY * g.size.height)
                    .opacity(r == nil ? 0 : 1)
                    .allowsHitTesting(r != nil)
            }
        }
    }
}

private struct SlotView: View {
    @ObservedObject var m: AppModel
    @ObservedObject var s: SlotModel

    private static let borders: [UInt32] = [0x89CFF0, 0xC3A6FF, 0x80DEC4, 0xFFB695]
    private static let badges: [UInt32] = [0xEAF6FD, 0xF3EEFF, 0xE9FAF4, 0xFFF1EA]
    private static let texts: [UInt32] = [0x2A6F97, 0x5E4396, 0x1E755E, 0x9E4B24]

    private struct Video: NSViewRepresentable {
        let view: VideoView
        func makeNSView(context: Context) -> VideoView { view }
        func updateNSView(_ v: VideoView, context: Context) {}
    }

    var body: some View {
        let radius: CGFloat = m.fullscreen ? 0 : 16
        ZStack(alignment: .top) {
            (m.fullscreen ? Color.black : s.hasVideo ? Color(0x18161E) : Color(0xFFFDFB))
            if !s.hasVideo { idle }
            Video(view: s.view)
            if !m.fullscreen { bar }
        }
        .clipShape(RoundedRectangle(cornerRadius: radius))
        .overlay(RoundedRectangle(cornerRadius: radius)
            .strokeBorder(s.connected ? Color(Self.borders[s.id]) : Color(0xEADCE8), lineWidth: m.fullscreen ? 0 : 2))
        .contentShape(Rectangle())
        .onTapGesture(count: 2) { m.toggleMaximize(s.id) }
        .contextMenu { menu }
    }

    private var idle: some View {
        VStack(spacing: 6) {
            Text("\(s.id + 1)").font(.system(size: 24, weight: .bold)).foregroundColor(Color(Self.texts[s.id]))
                .frame(width: 60, height: 60)
                .background(Circle().fill(Color(Self.badges[s.id])))
                .overlay(Circle().strokeBorder(Color(Self.borders[s.id]), lineWidth: 2))
                .padding(.bottom, 6)
            Text(s.connected ? "\(s.name)：\(s.status)" : "等待裝置 \(s.id + 1) 連線")
                .font(.system(size: 16, weight: .bold)).foregroundColor(m.fullscreen ? Color(0xD8CEE0) : Color(0x4A3F55))
            if !s.connected {
                Text("在 iPhone / iPad 控制中心開啟「螢幕鏡像輸出」，選擇「\(m.nameField)」")
                    .font(.system(size: 12.5)).foregroundColor(Color(0x8B7E98))
            }
        }
        .multilineTextAlignment(.center)
        .padding(18)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private var bar: some View {
        HStack(spacing: 8) {
            Circle().fill(Color(s.connected ? 0x4DC9A2 : 0xD0C4D8)).frame(width: 9, height: 9)
            Text("裝置 \(s.id + 1)").font(.system(size: 11, weight: .bold)).foregroundColor(Color(Self.texts[s.id])).fixedSize()
                .padding(.horizontal, 8).padding(.vertical, 2)
                .background(RoundedRectangle(cornerRadius: 8).fill(Color(Self.badges[s.id])))
            Text(s.connected ? s.name : "尚未連線").font(.system(size: 13, weight: .bold)).foregroundColor(Color(0x43384D))
            if s.hasVideo { Text(s.status).font(.system(size: 11).monospacedDigit()).foregroundColor(Color(0x887B94)) }
            Spacer(minLength: 4)
            HStack(spacing: 5) {
                button(s.muted ? "🔇" : "🔊", s.muted ? "已靜音（點此恢復聲音）" : "開啟或靜音此裝置的聲音") { m.toggleMute(s) }
                button(s.rotation == 0 ? "⟳ 旋轉" : "⟳ \(s.rotation)°", "畫面方向不對時，點此順時針旋轉 90°（會記住此裝置的設定）") { m.rotate(s, to: s.rotation + 90) }
                button(m.layout == .single(s.id) ? "⊞ 返回" : "⛶ 最大化", "最大化此裝置畫面（或雙擊畫面）") { m.toggleMaximize(s.id) }
                if s.connected { button("✕", "中斷此裝置連線") { m.disconnect(s) } }
            }
        }
        .lineLimit(1)
        .padding(.horizontal, 12).padding(.vertical, 7)
        .background(Color(0xFFFFFF, 0.86))
        .overlay(Rectangle().fill(Color(0xEAE0EC)).frame(height: 1), alignment: .bottom)
    }

    private func button(_ t: String, _ help: String, _ a: @escaping () -> Void) -> some View {
        PillButton(title: t, pill: .overlay, size: 11, h: 8, v: 3, help: help, action: a)
    }

    @ViewBuilder private var menu: some View {
        Button(m.layout == .single(s.id) ? "返回自動排版" : "最大化此畫面") { m.toggleMaximize(s.id) }
        Button(s.rotation == 0 ? "順時針旋轉 90°" : "順時針旋轉 90°（目前 \(s.rotation)°）") { m.rotate(s, to: s.rotation + 90) }
        Button("重設旋轉") { m.rotate(s, to: 0) }.disabled(s.rotation == 0)
        Toggle("拉伸填滿畫面", isOn: Binding(get: { m.stretch }, set: { _ in m.toggleStretch() }))
        Toggle("靜音此裝置", isOn: Binding(get: { s.muted }, set: { _ in m.toggleMute(s) }))
        Divider()
        Button(m.fullscreen ? "退出全螢幕 (Esc)" : "全螢幕") { m.toggleFullscreen() }
        Button("中斷此裝置") { m.disconnect(s) }.disabled(!s.connected)
    }
}

// MARK: - Side panels

/// Rectangle rounded only on the side facing the stage.
private struct SideShape: Shape {
    var r: CGFloat, left: Bool
    func path(in b: CGRect) -> Path {
        let ext = left ? CGRect(x: b.minX - r, y: b.minY, width: b.width + r, height: b.height) : CGRect(x: b.minX, y: b.minY, width: b.width + r, height: b.height)
        return Path(roundedRect: ext, cornerRadius: r)
    }
}

private struct Handle: View {
    let left: Bool, arrow: String, icon: String, label: String, border: Color, tint: Color, help: String
    let action: () -> Void
    @StateObject private var hover = Hover()
    var body: some View {
        Button(action: action) {
            VStack(spacing: 4) {
                Text(arrow).font(.system(size: 10)).foregroundColor(tint)
                Text(icon).font(.system(size: 16)).foregroundColor(Color(0xE05780))
                Text(label).font(.system(size: 10.5, weight: .bold)).foregroundColor(Color(0x5A4E66))
            }
            .padding(.horizontal, 7.5).padding(.vertical, 14)
            .background(SideShape(r: 16, left: left).fill(Color(0xFFFFFF, 0.94)))
            .overlay(SideShape(r: 16, left: left).stroke(border, lineWidth: 1.5))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .opacity(hover.on ? 1 : 0.8)
        .onHover { hover.on = $0 }
        .help(help)
        .clipped()
    }
}

private extension View {
    func sidePanel(left: Bool, border: Color) -> some View {
        padding(10)
            .background(SideShape(r: 18, left: left).fill(Color(0xFFFFFF, 0.96)).shadow(color: Color(0x4A3F55, 0.25), radius: 7, y: 2))
            .overlay(SideShape(r: 18, left: left).stroke(border, lineWidth: 1.5))
    }
}

private struct RecordPanel: View {
    @ObservedObject var m: AppModel
    var body: some View {
        if !m.recOpen {
            Handle(left: true, arrow: "▶", icon: m.recording ? "🔴" : "⏺", label: m.recording ? m.recTime : "錄影", border: Color(0xA7E8D2), tint: Color(0x1E755E),
                   help: m.recording ? "錄影中 — 點此展開停止錄影" : "展開畫面錄影工具（指定畫面、全程式、框選區域與聲音）") { m.recOpen = true }
        } else {
            VStack(spacing: 5) {
                PillButton(title: "◀ 收合", size: 11, h: 4, v: 3, fill: true, help: "收合錄影工具列") { m.recOpen = false }
                Text("錄影範圍").font(.system(size: 10.5, weight: .bold)).foregroundColor(Color(0x887B94)).frame(maxWidth: .infinity, alignment: .leading)
                Group {
                    target("🖥 全程式", .app, "錄製整個程式畫面（含所有投影與手寫標註）")
                    target("📱 指定畫面", .slot, "只錄製指定的裝置投影畫面")
                    target("✂️ 框選區域", .region, "拖曳滑鼠框選任意區域進行錄影")
                    if m.recTarget == .slot {
                        ForEach([0, 2], id: \.self) { r in
                            HStack(spacing: 3) {
                                ForEach(r..<r + 2, id: \.self) { i in
                                    PillButton(title: "裝置\(i + 1)", pill: m.recSlot == i ? .accent : .normal, size: 10.5, h: 2, v: 3, fill: true) { m.recSlot = i }
                                }
                            }
                        }
                    }
                    PillButton(title: m.recAudio ? "🔊 含聲音" : "🔇 無聲音", pill: m.recAudio ? .mint : .normal, size: 11, h: 5, fill: true,
                               help: "切換是否一併錄製電腦與 AirPlay 聲音") { m.recAudio.toggle() }
                }
                .disabled(m.recording)
                Divider().padding(.vertical, 2)
                if m.recording { Text("🔴 \(m.recTime)").font(.system(size: 13, weight: .bold).monospacedDigit()).foregroundColor(Color(0xE05780)) }
                PillButton(title: m.recording ? "⏹ 停止錄影" : "⏺ 開始錄影", pill: .accent, size: 11.5, h: 5, v: 7, fill: true, help: "開始或停止 MP4 錄影") { m.toggleRecording() }
                PillButton(title: "📂 錄影檔", pill: .sky, size: 11, h: 5, fill: true, help: "開啟錄影檔案存放資料夾") { m.openRecordings() }
            }
            .frame(width: 100)
            .sidePanel(left: true, border: Color(0xA7E8D2))
        }
    }

    private func target(_ t: String, _ v: RecordTarget, _ help: String) -> some View {
        PillButton(title: t, pill: m.recTarget == v ? .accent : .normal, size: 11, h: 5, v: 5, fill: true, help: help) { m.pickTarget(v) }
    }
}

private struct DrawPanel: View {
    @ObservedObject var m: AppModel
    private static let colors: [(UInt32, String)] = [(0xFF4D6D, "草莓紅"), (0xFF9F1C, "蜜桃橘"), (0xFFD166, "檸檬黃"), (0x2EC4B6, "薄荷綠"), (0x3A86FF, "晴空藍"), (0xFFFFFF, "純白色")]

    var body: some View {
        if !m.drawOpen {
            Handle(left: false, arrow: "◀", icon: "✏️", label: "畫筆", border: Color(0xF2B8CD), tint: Color(0xE05780), help: "展開畫筆標註工具") { m.openDrawing() }
        } else {
            VStack(spacing: 5) {
                PillButton(title: "收合 ▶", size: 11, h: 4, v: 3, fill: true, help: "收合畫筆工具列") { m.closeDrawing() }
                tool("👆 游標", .pointer, "切換回滑鼠游標（可操作投影視窗）")
                tool("✏️ 畫筆", .pen, "自由手寫畫筆")
                tool("🖍 螢光", .highlighter, "半透明螢光標記筆")
                tool("🧹 橡皮", .eraser, "點選筆畫即可擦除")
                Divider().padding(.vertical, 2)
                ForEach([0, 2, 4], id: \.self) { r in
                    HStack(spacing: 4) {
                        ForEach(r..<r + 2, id: \.self) { i in swatch(Self.colors[i].0, Self.colors[i].1) }
                    }
                }
                HStack(spacing: 2) {
                    ForEach([CGFloat(3), 6, 12], id: \.self) { t in
                        let on = m.thickness == t
                        Button { m.pick(thickness: t) } label: {
                            Circle().fill(on ? Color.white : Color(0x4A3F55)).frame(width: 4 + t * 0.75, height: 4 + t * 0.75).frame(width: 15, height: 15)
                        }
                        .buttonStyle(PillStyle(pill: on ? .accent : .normal, h: 0, v: 4, fill: true))
                        .help(t == 3 ? "細筆畫" : t == 6 ? "中筆畫" : "粗筆畫")
                    }
                }
                Divider().padding(.vertical, 2)
                PillButton(title: "↩ 復原", pill: .sky, size: 11, h: 4, fill: true, help: "復原上一筆 (⌘Z)") { m.canvas.undo() }
                PillButton(title: "🗑 清除", pill: .peach, size: 11, h: 4, fill: true, help: "清除所有手寫筆跡") { m.canvas.clear() }
            }
            .frame(width: 70)
            .sidePanel(left: false, border: Color(0xF2B8CD))
        }
    }

    private func tool(_ t: String, _ v: DrawTool, _ help: String) -> some View {
        PillButton(title: t, pill: m.tool == v ? .accent : .normal, size: 11, h: 4, v: 5, fill: true, help: help) { m.tool = v }
    }

    private func swatch(_ c: UInt32, _ name: String) -> some View {
        Button { m.pick(color: c) } label: {
            Circle().fill(Color(c)).overlay(Circle().strokeBorder(Color(0xC8BCD4), lineWidth: c == 0xFFFFFF ? 1 : 0)).padding(2)
                .overlay(Circle().strokeBorder(Color(0x43384D), lineWidth: m.color == c ? 2 : 0))
                .frame(width: 24, height: 24)
                .contentShape(Circle())
        }
        .buttonStyle(.plain)
        .help(name)
    }
}
