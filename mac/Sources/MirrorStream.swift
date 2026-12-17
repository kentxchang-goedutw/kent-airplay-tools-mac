import CoreMedia
import CoreVideo
import Foundation
import VideoToolbox

/// Low-latency hardware H.264 decoder for length-prefixed (AVCC) access units.
final class H264Decoder {
    private var format: CMVideoFormatDescription?
    private var session: VTDecompressionSession?
    private(set) var lastStatus: OSStatus = noErr

    deinit { invalidate() }

    func invalidate() {
        if let session { VTDecompressionSessionInvalidate(session) }
        session = nil
    }

    /// Accepts an avcC record. The device sends a new one whenever it rotates.
    func configure(avcC d: Data) -> Bool {
        guard let sets = Self.parameterSets(d), sets.count >= 2 else { return false }
        let ptrs = sets.map { s -> UnsafeMutablePointer<UInt8> in
            let p = UnsafeMutablePointer<UInt8>.allocate(capacity: s.count)
            s.copyBytes(to: p, count: s.count)
            return p
        }
        defer { ptrs.forEach { $0.deallocate() } }
        var f: CMFormatDescription?
        let st = CMVideoFormatDescriptionCreateFromH264ParameterSets(
            allocator: nil, parameterSetCount: sets.count, parameterSetPointers: ptrs.map { UnsafePointer($0) },
            parameterSetSizes: sets.map(\.count), nalUnitHeaderLength: 4, formatDescriptionOut: &f)
        guard st == noErr, let f else { lastStatus = st; return false }
        if let session, !VTDecompressionSessionCanAcceptFormatDescription(session, formatDescription: f) { invalidate() }
        format = f
        return true
    }

    static func parameterSets(_ d: Data) -> [Data]? {
        let b = [UInt8](d)
        guard b.count >= 8 else { return nil }
        var out: [Data] = [], i = 5
        for mask in [UInt8(0x1F), 0xFF] {  // SPS count, then PPS count
            guard i < b.count else { break }
            let n = Int(b[i] & mask)
            i += 1
            for _ in 0..<n {
                guard i + 2 <= b.count else { return nil }
                let len = Int(b[i]) << 8 | Int(b[i + 1])
                i += 2
                guard len > 0, i + len <= b.count else { return nil }
                out.append(Data(b[i..<i + len]))
                i += len
            }
        }
        return out
    }

    private func makeSession() -> Bool {
        guard let format else { return false }
        let attrs: [CFString: Any] = [
            kCVPixelBufferPixelFormatTypeKey: kCVPixelFormatType_32BGRA,
            kCVPixelBufferIOSurfacePropertiesKey: [:] as [String: Any],
            kCVPixelBufferMetalCompatibilityKey: true
        ]
        lastStatus = VTDecompressionSessionCreate(allocator: nil, formatDescription: format, decoderSpecification: nil,
                                                  imageBufferAttributes: attrs as CFDictionary, outputCallback: nil,
                                                  decompressionSessionOut: &session)
        if let session { VTSessionSetProperty(session, key: kVTDecompressionPropertyKey_RealTime, value: kCFBooleanTrue) }
        return session != nil
    }

    func decode(_ avcc: Data) -> CVPixelBuffer? {
        guard let sample = makeSample(avcc) else { return nil }
        for _ in 0..<2 {
            guard session != nil || makeSession(), let session else { return nil }
            var result: CVPixelBuffer?
            var cbStatus: OSStatus = noErr
            let st = VTDecompressionSessionDecodeFrame(session, sampleBuffer: sample, flags: [], infoFlagsOut: nil) { s, _, img, _, _ in
                cbStatus = s
                result = img
            }
            VTDecompressionSessionWaitForAsynchronousFrames(session)
            lastStatus = st != noErr ? st : cbStatus
            if let result { return result }
            // The session can be lost across sleep/GPU changes; rebuild once, otherwise keep it and wait for good data.
            guard lastStatus == kVTInvalidSessionErr || lastStatus == kVTVideoDecoderMalfunctionErr else { return nil }
            invalidate()
        }
        return nil
    }

    private func makeSample(_ d: Data) -> CMSampleBuffer? {
        guard let format else { return nil }
        var block: CMBlockBuffer?
        guard CMBlockBufferCreateWithMemoryBlock(allocator: nil, memoryBlock: nil, blockLength: d.count, blockAllocator: nil,
                                                 customBlockSource: nil, offsetToData: 0, dataLength: d.count,
                                                 flags: kCMBlockBufferAssureMemoryNowFlag, blockBufferOut: &block) == noErr,
              let block else { return nil }
        _ = d.withUnsafeBytes { CMBlockBufferReplaceDataBytes(with: $0.baseAddress!, blockBuffer: block, offsetIntoDestination: 0, dataLength: d.count) }
        var size = d.count
        var sample: CMSampleBuffer?
        CMSampleBufferCreateReady(allocator: nil, dataBuffer: block, formatDescription: format, sampleCount: 1,
                                  sampleTimingEntryCount: 0, sampleTimingArray: nil, sampleSizeEntryCount: 1,
                                  sampleSizeArray: &size, sampleBufferOut: &sample)
        return sample
    }
}

/// Accepts one mirroring connection, decrypts and decodes it.
final class MirrorStream {
    let port: UInt16
    private let listenFd: Int32
    private let slot: Int
    private let cipher: AESCTR?
    private let stop = StopFlag()
    private let lock = NSLock()
    private var clientFd: Int32 = -1
    private var connected = false

    var onFrame: (CVPixelBuffer) -> Void = { _ in }
    var onStatus: (String) -> Void = { _ in }
    var onClosed: () -> Void = {}

    /// True once the device has opened its video connection.
    var hasConnected: Bool { lock.withLock { connected } }

    init?(slot: Int, port: UInt16, cipher: AESCTR?) {
        guard let l = Net.bind(type: SOCK_STREAM, port: port) else { return nil }
        (listenFd, self.port) = l
        self.slot = slot
        self.cipher = cipher
    }

    func start() {
        spawn("mirror-\(slot)", qos: .userInteractive) { [self] in
            run()
            onClosed()
        }
    }

    func dispose() {
        stop.set()
        lock.withLock { if clientFd >= 0 { shutdown(clientFd, SHUT_RDWR) } }
    }

    private func run() {
        onStatus("等待影像串流 (Port \(port))…")
        let accepted = Net.accept(listenFd) { stop.isSet }
        close(listenFd)
        guard let (fd, _) = accepted else { return }
        lock.withLock { clientFd = fd; connected = true }
        defer { lock.withLock { clientFd = -1; close(fd) } }
        var size: Int32 = 1024 * 1024
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &size, 4)
        onStatus("影像串流已連線，接收畫面中…")
        Log.write("[槽位 \(slot + 1)] 鏡像串流已連線 (Port \(port), 加密=\(cipher != nil))")

        let decoder = H264Decoder()
        var failures = 0
        while !stop.isSet {
            guard let h = Net.readExactly(fd, 128) else { break }
            let size = Int(h.withUnsafeBytes { UInt32(littleEndian: $0.loadUnaligned(as: UInt32.self)) })
            guard size <= 16 << 20 else {
                Log.write("[槽位 \(slot + 1)] 無效封包大小: \(size)，中斷串流")
                break
            }
            guard var payload = Net.readExactly(fd, size) else { break }
            switch h[4] {
            case 1:  // codec configuration, not encrypted
                let dim = { (o: Int) -> Int in
                    let v = Float(bitPattern: h.withUnsafeBytes { UInt32(littleEndian: $0.loadUnaligned(fromByteOffset: o, as: UInt32.self)) })
                    return v > 0 && v < 100_000 ? Int(v.rounded()) : 0  // also rejects NaN
                }
                if decoder.configure(avcC: payload) {
                    onStatus("收到視訊設定 (\(dim(40))×\(dim(44)))，解碼中…")
                    Log.write("[槽位 \(slot + 1)] 視訊設定 \(dim(40))×\(dim(44))")
                } else {
                    Log.write("[槽位 \(slot + 1)] 無法解析視訊設定 (\(payload.count)B, \(decoder.lastStatus))")
                }
            case 0 where size > 0:
                if let cipher { payload = cipher.process(payload) }
                autoreleasepool {
                    if let frame = decoder.decode(payload) {
                        failures = 0
                        onFrame(frame)
                    } else {
                        failures += 1
                        if failures == 1 || failures % 300 == 0 {
                            Log.write("[槽位 \(slot + 1)] 影格解碼失敗 ×\(failures) (狀態 \(decoder.lastStatus), \(size)B)")
                        }
                    }
                }
            default:
                break  // heartbeat / stream reports
            }
        }
        Log.write("[槽位 \(slot + 1)] 鏡像串流已結束")
    }
}
