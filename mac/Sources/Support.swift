import CommonCrypto
import CryptoKit
import Darwin
import Foundation

// MARK: - Files, settings and log

enum AppFiles {
    static let supportDir: URL = {
        let dir = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("TouShangLaiAirPlay", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }()
    static let log = supportDir.appendingPathComponent("airplay.log")
    static let settings = supportDir.appendingPathComponent("settings.json")
    static let recordings = FileManager.default.urls(for: .moviesDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("投上來AirPlay錄影", isDirectory: true)
}

/// Persisted user preferences (per-device rotation, stretch mode, receiver name).
struct AppSettings: Codable {
    var deviceRotations: [String: Int] = [:]
    var stretchFill = false
    var serverName: String?

    static func load() -> AppSettings {
        guard let data = try? Data(contentsOf: AppFiles.settings),
              let s = try? JSONDecoder().decode(AppSettings.self, from: data) else { return AppSettings() }
        return s
    }

    func save() {
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .sortedKeys]
        try? enc.encode(self).write(to: AppFiles.settings, options: .atomic)
    }
}

enum Log {
    private static let queue = DispatchQueue(label: "log")
    private static var handle: FileHandle?
    private static let stamp: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "HH:mm:ss.SSS"
        return f
    }()

    static func start() {
        queue.sync {
            try? Data("=== 投上來 AirPlay 記錄 \(Date().formatted()) ===\n".utf8).write(to: AppFiles.log)
            handle = try? FileHandle(forWritingTo: AppFiles.log)
            _ = try? handle?.seekToEnd()
        }
    }

    static func write(_ msg: String) {
        let now = Date()
        queue.async { try? handle?.write(contentsOf: Data("\(stamp.string(from: now)) \(msg)\n".utf8)) }
    }
}

// MARK: - Crypto helpers

func sha512(_ parts: Data...) -> Data {
    var h = SHA512()
    parts.forEach { h.update(data: $0) }
    return Data(h.finalize())
}

/// Streaming AES-128-CTR with a big-endian 128-bit counter; handles packets of any length.
final class AESCTR {
    private var cryptor: CCCryptorRef?

    init(key: Data, iv: Data) {
        _ = key.withUnsafeBytes { k in
            iv.withUnsafeBytes { v in
                CCCryptorCreateWithMode(CCOperation(kCCEncrypt), CCMode(kCCModeCTR), CCAlgorithm(kCCAlgorithmAES),
                                        CCPadding(ccNoPadding), v.baseAddress, k.baseAddress, 16, nil, 0, 0,
                                        CCModeOptions(kCCModeOptionCTR_BE), &cryptor)
            }
        }
    }

    deinit { if let cryptor { CCCryptorRelease(cryptor) } }

    func process(_ input: Data) -> Data {
        var out = Data(count: input.count)
        var moved = 0
        _ = out.withUnsafeMutableBytes { o in
            input.withUnsafeBytes { i in
                CCCryptorUpdate(cryptor, i.baseAddress, i.count, o.baseAddress, o.count, &moved)
            }
        }
        return out
    }

    static func pairVerify(shared: Data) -> AESCTR {
        AESCTR(key: sha512(Data("Pair-Verify-AES-Key".utf8), shared).prefix(16),
               iv: sha512(Data("Pair-Verify-AES-IV".utf8), shared).prefix(16))
    }
}

/// AES-128-CBC decryption of the whole blocks only; a trailing partial block is passed through as is.
func aesCBCDecrypt(_ payload: Data, key: Data, iv: Data) -> Data {
    var out = payload
    let whole = payload.count / 16 * 16
    guard whole > 0 else { return out }
    var moved = 0
    _ = out.withUnsafeMutableBytes { o in
        payload.withUnsafeBytes { i in
            key.withUnsafeBytes { k in
                iv.withUnsafeBytes { v in
                    CCCrypt(CCOperation(kCCDecrypt), CCAlgorithm(kCCAlgorithmAES), 0, k.baseAddress, 16,
                            v.baseAddress, i.baseAddress, whole, o.baseAddress, whole, &moved)
                }
            }
        }
    }
    return out
}

// MARK: - Sockets

enum Net {
    /// Binds a dual-stack socket, preferring `port` and falling back to any free one.
    static func bind(type: Int32, port: UInt16) -> (fd: Int32, port: UInt16)? {
        for candidate in port == 0 ? [0] : [port, 0] {
            let fd = socket(AF_INET6, type, 0)
            guard fd >= 0 else { return nil }
            var off: Int32 = 0, on: Int32 = 1
            setsockopt(fd, IPPROTO_IPV6, IPV6_V6ONLY, &off, 4)
            if type == SOCK_STREAM { setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &on, 4) }
            var a = sockaddr_in6()
            a.sin6_len = UInt8(MemoryLayout<sockaddr_in6>.size)
            a.sin6_family = sa_family_t(AF_INET6)
            a.sin6_port = candidate.bigEndian
            a.sin6_addr = in6addr_any
            var len = socklen_t(MemoryLayout<sockaddr_in6>.size)
            let ok = withUnsafeMutablePointer(to: &a) { p in
                p.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                    Darwin.bind(fd, sa, len) == 0 && (type != SOCK_STREAM || listen(fd, 8) == 0) && getsockname(fd, sa, &len) == 0
                }
            }
            if ok { return (fd, UInt16(bigEndian: a.sin6_port)) }
            close(fd)
        }
        return nil
    }

    /// Waits for a connection until `stopped()` becomes true.
    static func accept(_ fd: Int32, stopped: () -> Bool) -> (fd: Int32, peer: sockaddr_in6)? {
        while !stopped() {
            var p = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
            let r = poll(&p, 1, 100)
            if r == 0 || (r < 0 && errno == EINTR) { continue }
            if r < 0 { return nil }
            var a = sockaddr_in6()
            var len = socklen_t(MemoryLayout<sockaddr_in6>.size)
            let c = withUnsafeMutablePointer(to: &a) {
                $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { Darwin.accept(fd, $0, &len) }
            }
            if c < 0 {
                if errno == EBADF || errno == EINVAL { return nil }
                usleep(50_000)
                continue
            }
            var on: Int32 = 1, idle: Int32 = 10, intvl: Int32 = 3, cnt: Int32 = 4
            setsockopt(c, IPPROTO_TCP, TCP_NODELAY, &on, 4)
            setsockopt(c, SOL_SOCKET, SO_NOSIGPIPE, &on, 4)
            // A device that drops off Wi-Fi must not occupy its slot forever.
            setsockopt(c, SOL_SOCKET, SO_KEEPALIVE, &on, 4)
            setsockopt(c, IPPROTO_TCP, TCP_KEEPALIVE, &idle, 4)
            setsockopt(c, IPPROTO_TCP, TCP_KEEPINTVL, &intvl, 4)
            setsockopt(c, IPPROTO_TCP, TCP_KEEPCNT, &cnt, 4)
            return (c, a)
        }
        return nil
    }

    static func readExactly(_ fd: Int32, _ count: Int) -> Data? {
        guard count > 0 else { return Data() }
        var d = Data(count: count)
        let ok = d.withUnsafeMutableBytes { b -> Bool in
            var got = 0
            while got < count {
                let n = read(fd, b.baseAddress! + got, count - got)
                if n < 0 && errno == EINTR { continue }
                if n <= 0 { return false }
                got += n
            }
            return true
        }
        return ok ? d : nil
    }

    static func writeAll(_ fd: Int32, _ data: Data) -> Bool {
        data.withUnsafeBytes { b in
            var sent = 0
            while sent < b.count {
                let n = Darwin.write(fd, b.baseAddress! + sent, b.count - sent)
                if n < 0 && errno == EINTR { continue }
                if n <= 0 { return false }
                sent += n
            }
            return true
        }
    }

    /// Receives one datagram, or nil after `timeoutMs` without data.
    static func receive(_ fd: Int32, timeoutMs: Int32 = 200) -> (data: Data, from: sockaddr_in6)? {
        var p = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
        guard poll(&p, 1, timeoutMs) > 0 else { return nil }
        var buf = [UInt8](repeating: 0, count: 4096)
        var a = sockaddr_in6()
        var len = socklen_t(MemoryLayout<sockaddr_in6>.size)
        let n = withUnsafeMutablePointer(to: &a) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { recvfrom(fd, &buf, buf.count, 0, $0, &len) }
        }
        return n > 0 ? (Data(buf[0..<n]), a) : nil
    }

    @discardableResult
    static func send(_ fd: Int32, _ data: Data, to peer: sockaddr_in6) -> Bool {
        var a = peer
        return withUnsafePointer(to: &a) { p in
            p.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
                data.withUnsafeBytes { sendto(fd, $0.baseAddress, $0.count, 0, sa, socklen_t(MemoryLayout<sockaddr_in6>.size)) }
            }
        } == data.count
    }

    static func describe(_ a: sockaddr_in6) -> String {
        var addr = a.sin6_addr
        var s = [CChar](repeating: 0, count: Int(INET6_ADDRSTRLEN))
        inet_ntop(AF_INET6, &addr, &s, socklen_t(INET6_ADDRSTRLEN))
        let str = String(cString: s)
        return str.hasPrefix("::ffff:") ? String(str.dropFirst(7)) : str
    }

    /// LAN IPv4 addresses and the first Ethernet/Wi-Fi hardware address.
    static func interfaces() -> (ipv4: [String], mac: [UInt8]?) {
        var ips: [String] = [], mac: [UInt8]?
        var head: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&head) == 0 else { return ([], nil) }
        defer { freeifaddrs(head) }
        for p in sequence(first: head!, next: { $0.pointee.ifa_next }) {
            let name = String(cString: p.pointee.ifa_name)
            guard name.hasPrefix("en"), let sa = p.pointee.ifa_addr else { continue }
            if sa.pointee.sa_family == UInt8(AF_INET), Int32(p.pointee.ifa_flags) & IFF_UP != 0 {
                var a = sa.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr }
                var s = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
                inet_ntop(AF_INET, &a, &s, socklen_t(INET_ADDRSTRLEN))
                let ip = String(cString: s)
                if !ip.hasPrefix("169.254.") { ips.append(ip) }
            } else if sa.pointee.sa_family == UInt8(AF_LINK), name == "en0" {
                sa.withMemoryRebound(to: sockaddr_dl.self, capacity: 1) { dl in
                    let off = MemoryLayout<sockaddr_dl>.offset(of: \.sdl_data)! + Int(dl.pointee.sdl_nlen)
                    let raw = UnsafeRawPointer(dl) + off
                    if dl.pointee.sdl_alen == 6 { mac = (0..<6).map { raw.load(fromByteOffset: $0, as: UInt8.self) } }
                }
            }
        }
        return (ips, mac)
    }
}

/// A flag that can be set on one thread and polled on another.
final class StopFlag {
    private let lock = NSLock()
    private var value = false
    var isSet: Bool { lock.withLock { value } }
    /// Returns true only for the first caller.
    @discardableResult func set() -> Bool { lock.withLock { defer { value = true }; return !value } }
}

func spawn(_ name: String, qos: QualityOfService = .userInitiated, _ body: @escaping () -> Void) {
    let t = Thread(block: body)
    t.name = name
    t.qualityOfService = qos
    t.start()
}
