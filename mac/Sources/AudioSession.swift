import AudioToolbox
import AVFoundation
import Foundation

enum AudioCodec: Int {
    case aacELD = 0x1000000
    case aacLC = 0x400000
    var framesPerPacket: UInt32 { self == .aacLC ? 1024 : 480 }
}

/// AAC-ELD / AAC-LC decoding with the system codec.
private final class AACDecoder {
    static let pcmFormat = AVAudioFormat(standardFormatWithSampleRate: 44100, channels: 2)!
    private var converter: AudioConverterRef?
    private let frames: UInt32

    private final class Input {
        var packet = Data()
        var desc = AudioStreamPacketDescription()
        var consumed = false
        let storage = UnsafeMutableRawPointer.allocate(byteCount: 8192, alignment: 16)
        deinit { storage.deallocate() }
    }
    private let input = Input()

    init?(codec: AudioCodec) {
        frames = codec.framesPerPacket
        var src = AudioStreamBasicDescription(
            mSampleRate: 44100, mFormatID: codec == .aacLC ? kAudioFormatMPEG4AAC : kAudioFormatMPEG4AAC_ELD,
            mFormatFlags: 0, mBytesPerPacket: 0, mFramesPerPacket: frames, mBytesPerFrame: 0,
            mChannelsPerFrame: 2, mBitsPerChannel: 0, mReserved: 0)
        var dst = Self.pcmFormat.streamDescription.pointee
        guard AudioConverterNew(&src, &dst, &converter) == noErr else { return nil }
    }

    deinit { if let converter { AudioConverterDispose(converter) } }

    func decode(_ packet: Data) -> AVAudioPCMBuffer? {
        guard let converter, !packet.isEmpty, packet.count <= 8192,
              let out = AVAudioPCMBuffer(pcmFormat: Self.pcmFormat, frameCapacity: frames) else { return nil }
        packet.withUnsafeBytes { input.storage.copyMemory(from: $0.baseAddress!, byteCount: $0.count) }
        input.desc = AudioStreamPacketDescription(mStartOffset: 0, mVariableFramesInPacket: 0, mDataByteSize: UInt32(packet.count))
        input.consumed = false
        var n = frames
        out.frameLength = frames
        _ = AudioConverterFillComplexBuffer(converter, { _, count, abl, desc, ctx in
            let i = Unmanaged<Input>.fromOpaque(ctx!).takeUnretainedValue()
            guard !i.consumed else { count.pointee = 0; return 1 }  // "no more input right now"
            i.consumed = true
            count.pointee = 1
            abl.pointee.mBuffers.mData = i.storage
            abl.pointee.mBuffers.mDataByteSize = i.desc.mDataByteSize
            abl.pointee.mBuffers.mNumberChannels = 2
            if let desc { withUnsafeMutablePointer(to: &i.desc) { desc.pointee = $0 } }
            return noErr
        }, Unmanaged.passUnretained(input).toOpaque(), &n, out.mutableAudioBufferList, nil)
        out.frameLength = n
        return n > 0 ? out : nil
    }
}

/// Per-device audio receiver: RTP -> jitter buffer -> AES-128-CBC -> AAC -> speakers.
final class AudioSession {
    private static let ringSize = 256
    private static let prebufferFrames = 7   // ~76 ms, absorbs Wi-Fi jitter
    private static let maxGapSkip: Int16 = 8 // give up on a lost packet once newer ones are this far ahead
    private static let maxQueuedSeconds = 0.9

    let dataPort: UInt16
    let controlPort: UInt16
    private let dataFd: Int32
    private let controlFd: Int32
    private let slot: Int
    private let codec: AudioCodec
    private let key: Data?
    private let iv: Data
    private let stop = StopFlag()

    private let engine = AVAudioEngine()
    private let player = AVAudioPlayerNode()
    private var decoder: AACDecoder?
    private var observer: NSObjectProtocol?

    private let lock = NSLock()           // guards everything below
    private var ring = [(seq: UInt16, data: Data)?](repeating: nil, count: ringSize)
    private var nextSeq: UInt16 = 0
    private var highestSeq: UInt16 = 0
    private var hasStart = false
    private var ringCount = 0
    private var started = false
    private var volume: Float = 1
    private var muted: Bool

    private let queuedLock = NSLock()
    private var queuedFrames = 0
    private(set) var packetsDecoded = 0

    init?(slot: Int, codec: AudioCodec, key: Data?, iv: Data?, dataPort: UInt16, controlPort: UInt16, muted: Bool) {
        guard let d = Net.bind(type: SOCK_DGRAM, port: dataPort) else { return nil }
        guard let c = Net.bind(type: SOCK_DGRAM, port: controlPort) else { close(d.fd); return nil }
        (dataFd, self.dataPort) = d
        (controlFd, self.controlPort) = c
        self.slot = slot
        self.codec = codec
        self.key = key
        self.iv = iv.flatMap { $0.count >= 16 ? Data($0.prefix(16)) : nil } ?? Data(count: 16)
        self.muted = muted
        var size: Int32 = 512 * 1024
        setsockopt(dataFd, SOL_SOCKET, SO_RCVBUF, &size, 4)
    }

    func start() {
        decoder = AACDecoder(codec: codec)
        if decoder == nil { Log.write("[槽位 \(slot + 1)] 音訊解碼器初始化失敗") }
        engine.attach(player)
        engine.connect(player, to: engine.mainMixerNode, format: AACDecoder.pcmFormat)
        applyVolume()
        do { try engine.start() } catch { Log.write("[槽位 \(slot + 1)] 音訊輸出啟動失敗: \(error.localizedDescription)") }
        // Switching speakers/headphones stops the engine; bring it back on the new device.
        observer = NotificationCenter.default.addObserver(forName: .AVAudioEngineConfigurationChange, object: engine, queue: nil) { [weak self] _ in
            DispatchQueue.global().async { self?.restartEngine() }
        }
        Log.write("[槽位 \(slot + 1)] 音訊接收已啟動 (\(codec), Data=\(dataPort), Ctrl=\(controlPort))")
        spawn("audio-data-\(slot)", qos: .userInteractive) { [self] in
            while !stop.isSet { if let p = Net.receive(dataFd) { handle(p.data) } }
            close(dataFd)
        }
        spawn("audio-control-\(slot)") { [self] in
            while !stop.isSet { _ = Net.receive(controlFd) }
            close(controlFd)
        }
    }

    func dispose() {
        guard stop.set() else { return }
        if let observer { NotificationCenter.default.removeObserver(observer) }
        lock.withLock {
            player.stop()
            engine.stop()
        }
    }

    func setVolume(db: Double) {
        lock.withLock { volume = db <= -140 ? 0 : Float(pow(10, min(max(db, -30), 0) / 20)) }
        applyVolume()
    }

    func setMuted(_ m: Bool) {
        lock.withLock { muted = m }
        applyVolume()
    }

    func flush() { lock.withLock { resetRing() } }

    private func applyVolume() { player.volume = lock.withLock { muted ? 0 : volume } }

    private func restartEngine() {
        lock.withLock {
            guard !stop.isSet else { return }
            engine.connect(player, to: engine.mainMixerNode, format: AACDecoder.pcmFormat)
            try? engine.start()
            resetRing()
        }
    }

    private func resetRing() {
        ring = .init(repeating: nil, count: Self.ringSize)
        ringCount = 0
        hasStart = false
        started = false
        player.stop()
    }

    private func handle(_ d: Data) {
        guard d.count > 12, d[1] & 0x7F == 0x60 else { return }
        if d.count == 16, d[12...].elementsEqual([0x00, 0x68, 0x34, 0x00]) { return }  // silence keep-alive
        let seq = UInt16(d[2]) << 8 | UInt16(d[3])
        var payload = Data(d[12...])
        if let key { payload = aesCBCDecrypt(payload, key: key, iv: iv) }

        lock.lock()
        defer { lock.unlock() }
        guard !stop.isSet else { return }
        if hasStart {
            let diff = Int16(bitPattern: seq &- nextSeq)
            if diff < -100 || diff > 200 {
                resetRing()
            } else if diff < 0 {
                return  // late or duplicate
            }
        }
        if !hasStart {
            hasStart = true
            nextSeq = seq
            highestSeq = seq
        }
        if Int16(bitPattern: seq &- highestSeq) > 0 { highestSeq = seq }
        let idx = Int(seq) % Self.ringSize
        if ring[idx]?.seq != seq {
            ring[idx] = (seq, payload)
            ringCount += 1
        }
        if !started && ringCount < Self.prebufferFrames { return }

        while true {
            let i = Int(nextSeq) % Self.ringSize
            if let e = ring[i], e.seq == nextSeq {
                ring[i] = nil
                ringCount -= 1
                nextSeq &+= 1
                if let pcm = decoder?.decode(e.data) { play(pcm) }
            } else if Int16(bitPattern: highestSeq &- nextSeq) >= Self.maxGapSkip {
                nextSeq &+= 1
            } else {
                break
            }
        }
    }

    private func play(_ pcm: AVAudioPCMBuffer) {
        packetsDecoded += 1
        if packetsDecoded == 1 { Log.write("[槽位 \(slot + 1)] 音訊解碼播放中 (\(codec), \(pcm.frameLength) samples/frame)") }
        guard engine.isRunning else { return }
        let n = Int(pcm.frameLength)
        let queued = queuedLock.withLock { queuedFrames }
        if Double(queued) / 44100 > Self.maxQueuedSeconds { return }
        queuedLock.withLock { queuedFrames += n }
        player.scheduleBuffer(pcm, completionCallbackType: .dataConsumed) { [weak self] _ in
            guard let self else { return }
            self.queuedLock.withLock { self.queuedFrames -= n }
        }
        if !started {
            started = true
            player.play()
        }
    }
}
