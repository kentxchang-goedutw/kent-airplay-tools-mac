using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using AirPlay;
using AirPlay.Utils;
using NAudio.Wave;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using TouShangLaiAirPlay.AirPlay;

namespace TouShangLaiAirPlay.Audio
{
    /// <summary>
    /// Per-device AirPlay Audio receiver with RTP sequence jitter buffer for smooth,
    /// crackle-free playback (UDP RTP -> Reorder/Jitter Buffer -> AES-128-CBC -> FDK-AAC -> NAudio WaveOut).
    /// </summary>
    public sealed class AirPlayAudioSession : IDisposable
    {
        private const int JitterRingSize = 256;
        private const int PrebufferFrames = 7;   // ~76ms prebuffer (7 * 10.88ms) to absorb Wi-Fi jitter
        private const int MaxGapSkipFrames = 8;  // Skip missing packet if newer packets are >= 8 ahead

        private readonly AirPlaySession _session;
        private readonly AirPlayAudioCodec _codec;
        private readonly Action<string> _log;
        private readonly UdpClient _dataUdp;
        private readonly UdpClient _controlUdp;
        private readonly CancellationTokenSource _cts = new();

        private readonly byte[]?[] _ring = new byte[]?[JitterRingSize];
        private readonly ushort[] _ringSeq = new ushort[JitterRingSize];
        private readonly bool[] _ringValid = new bool[JitterRingSize];
        private bool _hasStartSeq;
        private ushort _nextSeq;
        private ushort _highestSeq;
        private int _queuedFrames;
        private bool _playbackStarted;

        private FdkAacDecoder? _decoder;
        private BufferedWaveProvider? _waveProvider;
        private WaveOutEvent? _waveOut;
        private byte[]? _eaesKey16;
        private byte[]? _aesIv16;
        private float _volume = 1.0f;
        private bool _muted;
        private int _disposed;

        public int DataPort { get; }
        public int ControlPort { get; }

        public bool IsMuted
        {
            get => _muted;
            set
            {
                _muted = value;
                ApplyVolume();
            }
        }

        public AirPlayAudioSession(
            AirPlaySession session,
            AirPlayAudioCodec codec,
            int preferredDataPort,
            int preferredControlPort,
            Action<string> log)
        {
            _session = session;
            _codec = codec;
            _log = log;

            _dataUdp = BindDualModeUdp(preferredDataPort) ?? BindDualModeUdp(0)!;
            _dataUdp.Client.ReceiveBufferSize = 512 * 1024;
            _controlUdp = BindDualModeUdp(preferredControlPort) ?? BindDualModeUdp(0)!;
            DataPort = ((IPEndPoint)_dataUdp.Client.LocalEndPoint!).Port;
            ControlPort = ((IPEndPoint)_controlUdp.Client.LocalEndPoint!).Port;
        }

        public void Start()
        {
            try
            {
                if (_session.KeyMsg != null && _session.AesKey != null && _session.EcdhShared != null)
                {
                    if (_session.DecryptedAesKey == null)
                    {
                        var omgHax = new OmgHax();
                        var decrypted = new byte[16];
                        omgHax.DecryptAesKey(_session.KeyMsg, _session.AesKey, decrypted);
                        _session.DecryptedAesKey = decrypted;
                    }

                    byte[] hash = Utilities.Sha512(_session.DecryptedAesKey, _session.EcdhShared);
                    _eaesKey16 = Utilities.CopyOfRange(hash, 0, 16);
                    _aesIv16 = _session.AesIv != null && _session.AesIv.Length >= 16
                        ? Utilities.CopyOfRange(_session.AesIv, 0, 16)
                        : new byte[16];
                }

                _decoder = new FdkAacDecoder(_codec);

                var waveFormat = new WaveFormat(44100, 16, 2);
                _waveProvider = new BufferedWaveProvider(waveFormat)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(900),
                    DiscardOnBufferOverflow = true
                };

                _waveOut = new WaveOutEvent
                {
                    DesiredLatency = 120,
                    NumberOfBuffers = 3
                };
                _waveOut.Init(_waveProvider);
                ApplyVolume();

                _log($"[槽位 {_session.SlotIndex + 1}] 音訊接收已啟動 ({_codec}, Data={DataPort}, Ctrl={ControlPort})");
            }
            catch (Exception ex)
            {
                _log($"[槽位 {_session.SlotIndex + 1}] 音訊初始化失敗: {ex.Message}");
            }

            var ct = _cts.Token;
            _ = Task.Run(() => DataLoopAsync(ct));
            _ = Task.Run(() => ControlLoopAsync(ct));
        }

        public void SetVolumeDb(double volumeDb)
        {
            if (volumeDb <= -140.0)
            {
                _volume = 0f;
            }
            else
            {
                double clamped = Math.Clamp(volumeDb, -30.0, 0.0);
                _volume = (float)Math.Pow(10.0, clamped / 20.0);
            }
            ApplyVolume();
        }

        public void Flush()
        {
            Array.Clear(_ringValid);
            Array.Clear(_ring);
            _hasStartSeq = false;
            _queuedFrames = 0;
            try { _waveProvider?.ClearBuffer(); } catch { }
        }

        private void ApplyVolume()
        {
            try
            {
                if (_waveOut != null)
                {
                    _waveOut.Volume = _muted ? 0f : Math.Clamp(_volume, 0f, 1f);
                }
            }
            catch { }
        }

        private static short SeqDiff(ushort a, ushort b) => unchecked((short)(a - b));

        private async Task DataLoopAsync(CancellationToken ct)
        {
            var cbc = new CbcBlockCipher(new AesEngine());
            bool loggedFirstPacket = false;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var res = await _dataUdp.ReceiveAsync(ct).ConfigureAwait(false);
                    var data = res.Buffer;
                    if (data.Length < 12) continue;

                    // Only process RTP audio payload type 96 (0x60)
                    int rtpType = data[1] & 0x7F;
                    if (rtpType != 0x60) continue;

                    // Skip 16-byte AirPlay silence keepalive packet
                    if (data.Length == 16 && data[12] == 0x00 && data[13] == 0x68 && data[14] == 0x34 && data[15] == 0x00)
                        continue;

                    int payloadLen = data.Length - 12;
                    if (payloadLen <= 0) continue;

                    ushort seq = (ushort)((data[2] << 8) | data[3]);

                    // Decrypt RTP audio payload (AES-128-CBC with per-packet IV reset)
                    byte[] rawAudio = new byte[payloadLen];
                    if (_eaesKey16 != null && _aesIv16 != null)
                    {
                        int encLen = (payloadLen / 16) * 16;
                        if (encLen > 0)
                        {
                            cbc.Init(false, new ParametersWithIV(new KeyParameter(_eaesKey16, 0, 16), _aesIv16, 0, 16));
                            for (int off = 0; off < encLen; off += 16)
                            {
                                cbc.ProcessBlock(data, 12 + off, rawAudio, off);
                            }
                        }
                        int rem = payloadLen - encLen;
                        if (rem > 0)
                        {
                            Buffer.BlockCopy(data, 12 + encLen, rawAudio, encLen, rem);
                        }
                    }
                    else
                    {
                        Buffer.BlockCopy(data, 12, rawAudio, 0, payloadLen);
                    }

                    // Insert into sequence-ordered jitter ring buffer
                    if (!_hasStartSeq)
                    {
                        _hasStartSeq = true;
                        _nextSeq = seq;
                        _highestSeq = seq;
                    }
                    else
                    {
                        short diffFromNext = SeqDiff(seq, _nextSeq);
                        // If large jump (> 100 packets) or stream restarted, resync cleanly
                        if (diffFromNext < -100 || diffFromNext > 200)
                        {
                            Flush();
                            _hasStartSeq = true;
                            _nextSeq = seq;
                            _highestSeq = seq;
                        }
                        else if (diffFromNext < 0)
                        {
                            // Late/duplicate packet already played -> drop cleanly
                            continue;
                        }
                        if (SeqDiff(seq, _highestSeq) > 0)
                        {
                            _highestSeq = seq;
                        }
                    }

                    int slot = seq % JitterRingSize;
                    if (!_ringValid[slot] || _ringSeq[slot] != seq)
                    {
                        _ring[slot] = rawAudio;
                        _ringSeq[slot] = seq;
                        _ringValid[slot] = true;
                        _queuedFrames++;
                    }

                    // Pre-buffer a few frames before starting playback so Wi-Fi jitter never causes clicks
                    if (!_playbackStarted && _queuedFrames < PrebufferFrames)
                    {
                        continue;
                    }

                    // Drain contiguous frames in exact RTP sequence order
                    while (true)
                    {
                        int curSlot = _nextSeq % JitterRingSize;
                        if (_ringValid[curSlot] && _ringSeq[curSlot] == _nextSeq)
                        {
                            byte[] frame = _ring[curSlot]!;
                            _ringValid[curSlot] = false;
                            _ring[curSlot] = null;
                            _queuedFrames = Math.Max(0, _queuedFrames - 1);
                            _nextSeq++;

                            var pcm = _decoder?.DecodeFrame(frame);
                            if (pcm != null && pcm.Length > 0 && _waveProvider != null)
                            {
                                _waveProvider.AddSamples(pcm, 0, pcm.Length);
                                if (!_playbackStarted && _waveProvider.BufferedDuration.TotalMilliseconds >= 70)
                                {
                                    _playbackStarted = true;
                                    _waveOut?.Play();
                                }
                                if (!loggedFirstPacket)
                                {
                                    loggedFirstPacket = true;
                                    _log($"[槽位 {_session.SlotIndex + 1}] 音訊解碼播放中 ({_codec}, {pcm.Length}B/frame)");
                                }
                            }
                        }
                        else if (SeqDiff(_highestSeq, _nextSeq) >= MaxGapSkipFrames)
                        {
                            // Lost packet over Wi-Fi: skip gap cleanly instead of stalling
                            _nextSeq++;
                        }
                        else
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private async Task ControlLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await _controlUdp.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private static UdpClient? BindDualModeUdp(int port)
        {
            try
            {
                var udp = new UdpClient(AddressFamily.InterNetworkV6);
                udp.Client.DualMode = true;
                udp.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                return udp;
            }
            catch
            {
                try { return new UdpClient(port); } catch { return null; }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _cts.Cancel(); } catch { }
            try { _dataUdp.Close(); _dataUdp.Dispose(); } catch { }
            try { _controlUdp.Close(); _controlUdp.Dispose(); } catch { }
            try { _waveOut?.Stop(); _waveOut?.Dispose(); } catch { }
            try { _decoder?.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }
}
