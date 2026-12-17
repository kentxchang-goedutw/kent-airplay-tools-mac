import CFairPlay
import CoreVideo
import CryptoKit
import dnssd
import Foundation

protocol AirPlayServerDelegate: AnyObject {
    // Called on arbitrary threads.
    func slotConnected(_ slot: Int, name: String, ip: String)
    func slotDisconnected(_ slot: Int)
    func slotStatus(_ slot: Int, _ status: String)
    func slotFrame(_ slot: Int, _ frame: CVPixelBuffer)
    func bonjourFailed(_ code: Int32)
}

private struct Request {
    var method = "", path = "", proto = "RTSP/1.0"
    var headers: [String: String] = [:]  // lower-cased keys
    var body = Data()

    static func read(_ fd: Int32) -> Request? {
        var raw = Data()
        let end = Data("\r\n\r\n".utf8)
        while raw.suffix(4) != end {
            guard raw.count < 65536, let b = Net.readExactly(fd, 1) else { return nil }
            raw.append(b)
        }
        let lines = String(decoding: raw.dropLast(4), as: UTF8.self).components(separatedBy: "\r\n")
        let parts = lines[0].split(separator: " ", maxSplits: 2).map(String.init)
        guard parts.count >= 2 else { return nil }
        var r = Request()
        r.method = parts[0].uppercased()
        r.path = parts[1]
        if parts.count > 2 { r.proto = parts[2] }
        for l in lines.dropFirst() {
            guard let c = l.firstIndex(of: ":") else { continue }
            r.headers[l[..<c].trimmingCharacters(in: .whitespaces).lowercased()] = l[l.index(after: c)...].trimmingCharacters(in: .whitespaces)
        }
        if let n = r.headers["content-length"].flatMap({ Int($0) }), n > 0 {
            guard n <= 16 << 20, let body = Net.readExactly(fd, n) else { return nil }
            r.body = body
        }
        return r
    }
}

private struct Response {
    var status = 200, reason = "OK"
    var headers: [(String, String)] = []
    var body = Data()

    static func fail(_ code: Int, _ reason: String) -> Response { Response(status: code, reason: reason) }
    static func plist(_ obj: [String: Any]) -> Response {
        let d = (try? PropertyListSerialization.data(fromPropertyList: obj, format: .binary, options: 0)) ?? Data()
        return Response(headers: [("Content-Type", "application/x-apple-binary-plist")], body: d)
    }
    static func octets(_ d: Data) -> Response { Response(headers: [("Content-Type", "application/octet-stream")], body: d) }

    func serialized(proto: String, cseq: String?) -> Data {
        var s = "\(proto) \(status) \(reason)\r\n"
        if let cseq { s += "CSeq: \(cseq)\r\n" }
        for (k, v) in headers { s += "\(k): \(v)\r\n" }
        s += "Server: AirTunes/220.68\r\n"
        if !body.isEmpty || headers.contains(where: { $0.0 == "Content-Type" }) { s += "Content-Length: \(body.count)\r\n" }
        return Data((s + "\r\n").utf8) + body
    }
}

private final class Session {
    let peer: sockaddr_in6
    let ip: String
    var slot = -1
    var name = "iOS 裝置"
    var ecdhOurs: Data?, ecdhTheirs: Data?, edTheirs: Data?, shared: Data?
    var keyMsg: Data?, aesKey: Data?, aesIv: Data?
    var mirror: MirrorStream?
    var audio: AudioSession?
    var ntpStarted = false
    let stop = StopFlag()
    private let fdLock = NSLock()
    private var fds: Set<Int32> = []

    init(peer: sockaddr_in6) {
        self.peer = peer
        ip = Net.describe(peer)
    }

    func attach(_ fd: Int32) { _ = fdLock.withLock { fds.insert(fd) } }
    func detach(_ fd: Int32) { _ = fdLock.withLock { fds.remove(fd) } }

    /// Session key for both streams, derived from the FairPlay-wrapped key and the pair-verify secret.
    var streamKey: Data? {
        if let cachedStreamKey { return cachedStreamKey }
        guard let keyMsg, let aesKey, keyMsg.count == 164, aesKey.count >= 72, let shared else { return nil }
        var out = [UInt8](repeating: 0, count: 16)
        tsl_fairplay_decrypt([UInt8](keyMsg), [UInt8](aesKey), &out)
        cachedStreamKey = Data(sha512(Data(out), shared).prefix(16))
        return cachedStreamKey
    }
    private var cachedStreamKey: Data?

    func mirrorCipher(connectionID: UInt64) -> AESCTR? {
        guard let streamKey else { return nil }
        return AESCTR(key: sha512(Data("AirPlayStreamKey\(connectionID)".utf8), streamKey).prefix(16),
                      iv: sha512(Data("AirPlayStreamIV\(connectionID)".utf8), streamKey).prefix(16))
    }

    func dispose() {
        guard stop.set() else { return }
        audio?.dispose()
        mirror?.dispose()
        fdLock.withLock { fds.forEach { shutdown($0, SHUT_RDWR) } }
    }
}

final class AirPlayServer {
    static let maxSlots = 4
    // macOS's own AirPlay Receiver owns 5000 and 7000, so this app uses its own range.
    // Devices learn the port from Bonjour, so any free port works.
    private static let airPlayPort: UInt16 = 7300, airTunesPort: UInt16 = 7301, timingPort: UInt16 = 7302
    private static let mirrorPort: UInt16 = 7310, audioDataPort: UInt16 = 7320, audioControlPort: UInt16 = 7330

    weak var delegate: AirPlayServerDelegate?
    private(set) var name: String
    private let deviceID: String
    private let pairingID: String
    private let signingKey: Curve25519.Signing.PrivateKey
    private var pkHex: String { signingKey.publicKey.rawRepresentation.map { String(format: "%02x", $0) }.joined() }

    private let stop = StopFlag()
    private let lock = NSRecursiveLock()
    private var slots = [Session?](repeating: nil, count: maxSlots)
    private var muted = [Bool](repeating: false, count: maxSlots)
    private var sessions: [String: Session] = [:]
    private var timingFd: Int32 = -1
    private(set) var ports: (airPlay: UInt16, airTunes: UInt16, timing: UInt16) = (0, 0, 0)
    private let dnsQueue = DispatchQueue(label: "bonjour")
    private var services: [DNSServiceRef] = []

    init(name: String) {
        self.name = name
        // Derived from the hardware address but marked locally administered: advertising the real one
        // would collide with the Mac's built-in AirPlay Receiver on the sender's device list.
        let hw = Net.interfaces().mac ?? [0x78, 0x7B, 0x8A, 0xBD, 0xC9, 0x4D]
        let seed = Data(SHA256.hash(data: Data("TouShangLaiAirPlay-\(hw)".utf8)))
        var id = [UInt8](seed.suffix(6))
        id[0] = id[0] & 0xFC | 0x02
        deviceID = id.map { String(format: "%02X", $0) }.joined(separator: ":")
        pairingID = seed.withUnsafeBytes { UUID(uuid: $0.loadUnaligned(as: uuid_t.self)) }.uuidString.lowercased()
        signingKey = try! Curve25519.Signing.PrivateKey(rawRepresentation: seed)  // any 32 bytes are valid
    }

    func start() throws {
        guard let a = Net.bind(type: SOCK_STREAM, port: Self.airPlayPort),
              let b = Net.bind(type: SOCK_STREAM, port: Self.airTunesPort),
              let t = Net.bind(type: SOCK_DGRAM, port: Self.timingPort) else {
            throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno))
        }
        ports = (a.port, b.port, t.port)
        timingFd = t.fd
        for fd in [a.fd, b.fd] {
            spawn("accept") { [self] in
                while let (c, peer) = Net.accept(fd, stopped: { stop.isSet }) {
                    spawn("rtsp") { [self] in serve(c, peer) }
                }
                close(fd)
            }
        }
        spawn("timing") { [self] in timingLoop(t.fd) }
        advertise()
        Log.write("AirPlay 服務已啟動：\(name) (AirPlay \(a.port), AirTunes \(b.port), ID \(deviceID))")
    }

    func shutdownServer() {
        stop.set()
        unadvertise()
        for i in 0..<Self.maxSlots { disconnect(slot: i) }
    }

    /// Renames the receiver without interrupting connected devices.
    func rename(_ newName: String) {
        name = newName
        unadvertise()
        advertise()
        Log.write("接收名稱已變更：\(newName)")
    }

    func setMuted(slot: Int, _ m: Bool) {
        lock.withLock {
            muted[slot] = m
            slots[slot]?.audio?.setMuted(m)
        }
    }

    func disconnect(slot: Int) {
        if let s = lock.withLock({ slots[slot] }) { release(s) }
    }

    // MARK: Bonjour

    private func advertise() {
        let common = ["pk=\(pkHex)", "vv=2"]
        register(name: "\(deviceID.replacingOccurrences(of: ":", with: ""))@\(name)", type: "_raop._tcp", port: ports.airTunes, txt: [
            "ch=2", "cn=0,1,2,3", "et=0,3,5", "md=0,1,2", "sr=44100", "ss=16", "da=true", "sv=false",
            "ft=0x5A7FFFE6,0x0", "am=AppleTV5,3", "sf=0x4", "tp=UDP", "vn=65537", "vs=220.68"] + common)
        register(name: name, type: "_airplay._tcp", port: ports.airPlay, txt: [
            "deviceid=\(deviceID)", "features=0x5A7FFFE6,0x0", "flags=0x4", "model=AppleTV5,3",
            "pi=\(pairingID)", "srcvers=220.68"] + common)
    }

    private func register(name: String, type: String, port: UInt16, txt: [String]) {
        let record = txt.reduce(into: Data()) { $0.append(UInt8($1.utf8.count)); $0.append(contentsOf: $1.utf8) }
        var ref: DNSServiceRef?
        let err = record.withUnsafeBytes { p in
            DNSServiceRegister(&ref, 0, 0, name, type, nil, nil, port.bigEndian, UInt16(p.count), p.baseAddress, { _, _, err, name, type, _, ctx in
                let me = Unmanaged<AirPlayServer>.fromOpaque(ctx!).takeUnretainedValue()
                let label = "\(String(cString: type!)) \(String(cString: name!))"
                if err == 0 {
                    Log.write("Bonjour 已註冊 \(label)")
                } else {
                    Log.write("Bonjour 註冊失敗 \(err) \(label)")
                    me.delegate?.bonjourFailed(err)
                }
            }, Unmanaged.passUnretained(self).toOpaque())
        }
        guard err == 0, let ref else {
            Log.write("Bonjour 註冊失敗 \(err) \(type)")
            delegate?.bonjourFailed(err)
            return
        }
        DNSServiceSetDispatchQueue(ref, dnsQueue)
        dnsQueue.sync { services.append(ref) }
    }

    private func unadvertise() {
        dnsQueue.sync {
            services.forEach { DNSServiceRefDeallocate($0) }
            services = []
        }
    }

    // MARK: Timing (the receiver polls the sender's clock; iOS waits for this before sending video)

    private func timingLoop(_ fd: Int32) {
        var seen: Set<String> = []
        while !stop.isSet {
            guard let (d, from) = Net.receive(fd), d.count >= 2 else { continue }
            if d[1] & 0x7F == 0x53 {
                if seen.insert(Net.describe(from)).inserted { Log.write("NTP 時間同步回應已收到 (\(Net.describe(from)))") }
            } else if d[1] == 0xD2, d.count >= 32 {
                var r = Data([0x80, 0xD3, d[2], d[3], 0, 0, 0, 0]) + d[24..<32]
                let now = Self.ntpNow()
                r += now + now
                Net.send(fd, r, to: from)
            }
        }
        close(fd)
    }

    private static func ntpNow() -> Data {
        let t = Date().timeIntervalSince1970 + 2_208_988_800
        let v = UInt64(t) << 32 | UInt64((t - t.rounded(.down)) * 4_294_967_295)
        return withUnsafeBytes(of: v.bigEndian) { Data($0) }
    }

    private func startNTP(_ s: Session, port: Int) {
        guard !s.ntpStarted, (1...65535).contains(port) else { return }
        s.ntpStarted = true
        var peer = s.peer
        peer.sin6_port = UInt16(port).bigEndian
        Log.write("啟動 NTP 時間同步 -> \(s.ip):\(port)")
        spawn("ntp") { [self] in
            var tick = 0
            while !s.stop.isSet && !stop.isSet {
                if tick % 12 == 0 {
                    Net.send(timingFd, Data([0x80, 0xD2, 0x00, 0x07]) + Data(count: 20) + Self.ntpNow(), to: peer)
                }
                tick += 1
                usleep(250_000)
            }
        }
    }

    // MARK: RTSP

    private func serve(_ fd: Int32, _ peer: sockaddr_in6) {
        var session: Session?
        while !stop.isSet, let req = Request.read(fd) {
            let key = ["active-remote", "dacp-id", "x-apple-session-id"].lazy.compactMap { req.headers[$0] }.first { !$0.isEmpty }
            let s: Session = lock.withLock {
                // One TCP connection always keeps its session; a second connection can join by key.
                let s = session ?? key.flatMap { sessions[$0] } ?? Session(peer: peer)
                if let key { sessions[key] = s }
                return s
            }
            if session == nil {
                s.attach(fd)
                session = s
            }
            let resp = handle(req, s)
            if !req.path.hasPrefix("/feedback") {
                Log.write("\(s.ip) \(req.method) \(req.path) (\(req.body.count)B) -> \(resp.status) (\(resp.body.count)B)")
            }
            let proto = req.proto.uppercased().hasPrefix("HTTP") ? "HTTP/1.1" : "RTSP/1.0"
            if !Net.writeAll(fd, resp.serialized(proto: proto, cseq: req.headers["cseq"])) { break }
        }
        if let s = session {
            s.detach(fd)
            // With live video the mirroring connection decides when the session ends.
            if s.mirror?.hasConnected != true { release(s) }
        }
        close(fd)
    }

    private func handle(_ req: Request, _ s: Session) -> Response {
        switch (req.method, req.path.lowercased()) {
        case ("GET", "/info"):
            return .plist(infoPlist())
        case ("POST", "/pair-setup"):
            return .octets(signingKey.publicKey.rawRepresentation)
        case ("POST", "/pair-verify"):
            return pairVerify(req.body, s)
        case ("POST", "/fp-setup"):
            return fairPlaySetup(req.body, s)
        case ("SETUP", _):
            return setup(req.body, s)
        case ("RECORD", _):
            return Response(headers: [("Audio-Latency", "0")])
        case ("GET_PARAMETER", _):
            guard String(decoding: req.body, as: UTF8.self).lowercased().contains("volume") else { return Response() }
            return Response(headers: [("Content-Type", "text/parameters")], body: Data("volume: 0.000000\r\n".utf8))
        case ("SET_PARAMETER", _):
            if req.headers["content-type"]?.lowercased().contains("text/parameters") == true {
                for line in String(decoding: req.body, as: UTF8.self).split(whereSeparator: \.isNewline) where line.lowercased().hasPrefix("volume:") {
                    if let db = Double(line.dropFirst(7).trimmingCharacters(in: .whitespaces)), db.isFinite { s.audio?.setVolume(db: db) }
                }
            }
            return Response()
        case ("FLUSH", _):
            s.audio?.flush()
            return Response()
        case ("OPTIONS", _):
            return Response(headers: [("Public", "SETUP, RECORD, PAUSE, FLUSH, TEARDOWN, OPTIONS, GET_PARAMETER, SET_PARAMETER, ANNOUNCE")])
        case ("TEARDOWN", _):
            teardown(req.body, s)
            return Response()
        default:
            return Response()  // POST /feedback etc.
        }
    }

    private func pairVerify(_ body: Data, _ s: Session) -> Response {
        let b = [UInt8](body)
        guard b.count >= 68 else { return .fail(400, "Bad Request") }
        if b[0] > 0 {
            let theirs = Data(b[4..<36])
            let mine = Curve25519.KeyAgreement.PrivateKey()
            guard let pub = try? Curve25519.KeyAgreement.PublicKey(rawRepresentation: theirs),
                  let secret = try? mine.sharedSecretFromKeyAgreement(with: pub) else { return .fail(400, "Bad Request") }
            let shared = secret.withUnsafeBytes { Data($0) }
            let ours = mine.publicKey.rawRepresentation
            s.ecdhTheirs = theirs
            s.edTheirs = Data(b[36..<68])
            s.ecdhOurs = ours
            s.shared = shared
            guard let sig = try? signingKey.signature(for: ours + theirs) else { return .fail(500, "Internal Server Error") }
            return .octets(ours + AESCTR.pairVerify(shared: shared).process(sig))
        }
        guard let shared = s.shared, let ours = s.ecdhOurs, let theirs = s.ecdhTheirs, let ed = s.edTheirs else {
            return .fail(401, "Unauthorized")
        }
        let aes = AESCTR.pairVerify(shared: shared)
        _ = aes.process(Data(count: 64))  // keystream already used by our signature
        let sig = aes.process(Data(b[4..<68]))
        let ok = (try? Curve25519.Signing.PublicKey(rawRepresentation: ed))?.isValidSignature(sig, for: theirs + ours) ?? false
        Log.write("pair-verify 結果: \(ok ? "成功" : "失敗")")
        return Response()
    }

    private func fairPlaySetup(_ body: Data, _ s: Session) -> Response {
        let b = [UInt8](body)
        if b.count == 16, b[4] == 3, Int(b[14]) < fairPlayReplies.count { return .octets(fairPlayReplies[Int(b[14])]) }
        if b.count == 164, b[4] == 3 {
            s.keyMsg = body
            return .octets(Data([0x46, 0x50, 0x4c, 0x59, 0x03, 0x01, 0x04, 0x00, 0x00, 0x00, 0x00, 0x14] + b[144..<164]))
        }
        return .fail(400, "Bad Request")
    }

    private func setup(_ body: Data, _ s: Session) -> Response {
        guard let p = (try? PropertyListSerialization.propertyList(from: body, format: nil)) as? [String: Any] else {
            return .fail(400, "Bad Request")
        }
        if let n = p["name"] as? String, !n.trimmingCharacters(in: .whitespaces).isEmpty { s.name = n }
        guard let streams = p["streams"] as? [[String: Any]] else {
            if let k = p["ekey"] as? Data { s.aesKey = k }
            if let v = p["eiv"] as? Data { s.aesIv = v }
            let timing = (p["timingPort"] as? NSNumber)?.intValue ?? 0
            Log.write("SETUP keys=\(p.keys.sorted().joined(separator: ",")) timingPort=\(timing) fp=\(s.keyMsg != nil) ecdh=\(s.shared != nil)")
            guard allocate(s) else { return .fail(453, "Not Enough Bandwidth") }
            startNTP(s, port: timing & 0xFFFF)
            return .plist(["timingPort": Int(ports.timing), "eventPort": Int(ports.airTunes)])
        }
        var reply: [[String: Any]] = []
        for st in streams {
            guard allocate(s) else { return .fail(453, "Not Enough Bandwidth") }
            let slot = s.slot
            switch (st["type"] as? NSNumber)?.intValue {
            case 110:
                let cid = (st["streamConnectionID"] as? NSNumber)?.uint64Value ?? 0
                let cipher = s.mirrorCipher(connectionID: cid)
                if cipher == nil { Log.write("[槽位 \(slot + 1)] 警告：缺少解密金鑰") }
                let previous = s.mirror
                guard let m = MirrorStream(slot: slot, port: Self.mirrorPort + UInt16(slot), cipher: cipher) else { return .fail(500, "Internal Server Error") }
                m.onFrame = { [weak self, weak s] f in if s?.stop.isSet == false { self?.delegate?.slotFrame(slot, f) } }
                m.onStatus = { [weak self] t in self?.delegate?.slotStatus(slot, t) }
                m.onClosed = { [weak self, weak s, weak m] in if let s, s.mirror === m { self?.release(s) } }
                s.mirror = m
                previous?.dispose()
                m.start()
                reply.append(["type": 110, "dataPort": Int(m.port)])
            case 96:
                let fmt = (st["audioFormat"] as? NSNumber)?.intValue ?? AudioCodec.aacELD.rawValue
                s.audio?.dispose()
                guard let a = AudioSession(slot: slot, codec: AudioCodec(rawValue: fmt) ?? .aacELD, key: s.streamKey, iv: s.aesIv,
                                           dataPort: Self.audioDataPort + UInt16(slot), controlPort: Self.audioControlPort + UInt16(slot),
                                           muted: lock.withLock { muted[slot] }) else { return .fail(500, "Internal Server Error") }
                lock.withLock { s.audio = a }
                a.start()
                reply.append(["type": 96, "dataPort": Int(a.dataPort), "controlPort": Int(a.controlPort)])
            default:
                Log.write("略過不支援的串流類型 \(String(describing: st["type"]))")
            }
        }
        return .plist(["streams": reply])
    }

    private func teardown(_ body: Data, _ s: Session) {
        if let p = (try? PropertyListSerialization.propertyList(from: body, format: nil)) as? [String: Any],
           let last = (p["streams"] as? [[String: Any]])?.last, let type = (last["type"] as? NSNumber)?.intValue, type != 110 {
            s.audio?.dispose()  // audio only; keep the picture
            lock.withLock { s.audio = nil }
            return
        }
        // The reply still has to go out on this connection, so release once it has been written.
        DispatchQueue.global().asyncAfter(deadline: .now() + 0.2) { [self] in release(s) }
    }

    // MARK: Slots

    private func allocate(_ s: Session) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        if s.slot >= 0 { return true }
        guard !s.stop.isSet, let i = slots.firstIndex(where: { $0 == nil }) else {
            Log.write("拒絕連線 (\(s.name))：已達最大 \(Self.maxSlots) 台裝置上限。")
            return false
        }
        slots[i] = s
        s.slot = i
        delegate?.slotConnected(i, name: s.name, ip: s.ip)
        Log.write("[槽位 \(i + 1)] 裝置已分配：\(s.name) (\(s.ip))")
        return true
    }

    private func release(_ s: Session) {
        lock.lock()
        defer { lock.unlock() }
        sessions = sessions.filter { $0.value !== s }
        s.dispose()
        guard s.slot >= 0, slots[s.slot] === s else { return }
        slots[s.slot] = nil
        delegate?.slotDisconnected(s.slot)
        Log.write("[槽位 \(s.slot + 1)] 已釋放 (\(s.name))")
    }

    private func infoPlist() -> [String: Any] {
        func audio(_ extra: [String: Any]) -> [[String: Any]] { [100, 101].map { t in extra.merging(["type": t]) { a, _ in a } } }
        return [
            "features": 0x5A7FFFE6, "name": name, "vv": 2, "statusFlags": 4,
            "keepAliveLowPower": true, "keepAliveSendStatsAsBody": true, "sourceVersion": "220.68",
            "pk": pkHex, "pi": pairingID, "deviceID": deviceID, "macAddress": deviceID, "model": "AppleTV5,3",
            "displays": [[
                "primaryInputDevice": 1, "rotation": true, "widthPhysical": 0, "heightPhysical": 0,
                "widthPixels": 1920.0, "heightPixels": 1080.0, "uuid": "061013ae-7b0f-4305-984b-974f677a150b",
                "features": 30, "overscanned": false
            ] as [String: Any]],
            "audioFormats": audio(["audioInputFormats": 67108860, "audioOutputFormats": 67108860]),
            "audioLatencies": audio(["audioType": "default", "inputLatencyMicros": 0, "outputLatencyMicros": 0])
        ]
    }
}
