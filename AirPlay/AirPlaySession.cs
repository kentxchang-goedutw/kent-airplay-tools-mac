using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AirPlay;
using AirPlay.Utils;
using Org.BouncyCastle.Crypto;

namespace TouShangLaiAirPlay.AirPlay
{
    public sealed class H264FrameEventArgs : EventArgs
    {
        public int SlotIndex { get; init; }
        public byte[] AnnexBData { get; init; } = Array.Empty<byte>();
        public int Width { get; init; }
        public int Height { get; init; }
        public bool IsKeyFrame { get; init; }
        public bool IsSpsPpsChanged { get; init; }
    }

    public sealed class AirPlaySession : IDisposable
    {
        public string SessionId { get; }
        public string ClientIp { get; }
        public int SlotIndex { get; set; } = -1;
        public string DeviceName { get; set; } = "iOS 裝置";
        public string DeviceModel { get; set; } = string.Empty;

        // Pair-Verify state
        public byte[]? EcdhOurs { get; set; }
        public byte[]? EcdhTheirs { get; set; }
        public byte[]? EdTheirs { get; set; }
        public byte[]? EcdhShared { get; set; }
        public bool PairVerified { get; set; }

        // FairPlay state
        public byte[]? KeyMsg { get; set; }
        public byte[]? AesKey { get; set; }
        public byte[]? AesIv { get; set; }
        public byte[]? DecryptedAesKey { get; set; }
        public string? StreamConnectionId { get; set; }
        public bool IsMirroringSession { get; set; }
        public bool IsEncrypted { get; set; } = true;

        // Per-session listeners
        public MirroringSessionListener? MirroringListener { get; set; }
        public TouShangLaiAirPlay.Audio.AirPlayAudioSession? AudioSession { get; set; }
        public bool IsAudioMuted { get; set; }
        public TcpClient? RtspClient { get; set; }

        // NTP timing (receiver acts as NTP client, iOS sender is the time server)
        public IPAddress? ClientAddress { get; set; }
        public int TimingRemotePort { get; set; }
        public bool NtpStarted { get; set; }
        public CancellationTokenSource NtpCts { get; } = new();

        private int _disposed;

        public AirPlaySession(string sessionId, string clientIp)
        {
            SessionId = sessionId;
            ClientIp = clientIp;
        }

        public bool FairPlayReady => KeyMsg != null && AesKey != null && EcdhShared != null;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            try { NtpCts.Cancel(); } catch { }
            try { AudioSession?.Dispose(); } catch { }
            try { MirroringListener?.Dispose(); } catch { }
            try { RtspClient?.Close(); } catch { }
        }
    }

    public sealed class MirroringSessionListener : IDisposable
    {
        private readonly AirPlaySession _session;
        private readonly Action<H264FrameEventArgs> _onFrame;
        private readonly Action<int> _onClosed;
        private readonly Action<int, string> _onStatus;
        private readonly Action<string> _log;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private Task? _acceptTask;
        private int _disposed;

        public int Port { get; }

        public MirroringSessionListener(
            AirPlaySession session,
            int preferredPort,
            Action<H264FrameEventArgs> onFrame,
            Action<int> onClosed,
            Action<int, string> onStatus,
            Action<string> log)
        {
            _session = session;
            _onFrame = onFrame;
            _onClosed = onClosed;
            _onStatus = onStatus;
            _log = log;

            TcpListener? bound = null;
            if (preferredPort > 0)
            {
                try
                {
                    bound = TcpListener.Create(preferredPort);
                    bound.Start();
                }
                catch
                {
                    try { bound?.Stop(); } catch { }
                    bound = null;
                }
            }
            if (bound == null)
            {
                bound = TcpListener.Create(0);
                bound.Start();
            }
            _listener = bound;
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public void Start()
        {
            _acceptTask = Task.Run(() => RunAsync(_cts.Token));
        }

        private async Task RunAsync(CancellationToken ct)
        {
            try
            {
                _onStatus(_session.SlotIndex, $"等待影像串流 (Port {Port})…");
                using var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                client.ReceiveBufferSize = 1024 * 1024;
                using var stream = client.GetStream();

                _onStatus(_session.SlotIndex, "影像串流已連線，接收畫面中…");
                _log($"[槽位 {_session.SlotIndex + 1}] 鏡像串流已連線 ({_session.DeviceName}, Port {Port})");

                IStreamCipher? aesCtr = null;
                if (_session.IsEncrypted && _session.KeyMsg != null && _session.AesKey != null && _session.EcdhShared != null)
                {
                    if (_session.DecryptedAesKey == null)
                    {
                        var omgHax = new OmgHax();
                        var decrypted = new byte[16];
                        omgHax.DecryptAesKey(_session.KeyMsg, _session.AesKey, decrypted);
                        _session.DecryptedAesKey = decrypted;
                    }
                    aesCtr = InitStreamCipher(_session.DecryptedAesKey, _session.EcdhShared, _session.StreamConnectionId ?? "0");
                }
                else if (_session.IsEncrypted)
                {
                    _onStatus(_session.SlotIndex, "等待金鑰交握資訊…");
                    _log($"[槽位 {_session.SlotIndex + 1}] 警告：缺少解密金鑰 (KeyMsg={_session.KeyMsg != null}, AesKey={_session.AesKey != null}, Ecdh={_session.EcdhShared != null})");
                }

                byte[] headerBuf = new byte[128];
                byte[]? spsPps = null;
                int width = 0;
                int height = 0;
                bool spsPpsDirty = false;

                while (!ct.IsCancellationRequested)
                {
                    await RtspParser.ReadExactlyAsync(stream, headerBuf, 0, 128, ct).ConfigureAwait(false);

                    int payloadSize = BitConverter.ToInt32(headerBuf, 0);
                    int payloadType = BitConverter.ToUInt16(headerBuf, 4) & 0xFF;

                    if (payloadSize < 0 || payloadSize > 16 * 1024 * 1024)
                    {
                        _log($"[槽位 {_session.SlotIndex + 1}] 無效封包大小: {payloadSize}，中斷串流");
                        break;
                    }

                    byte[] payload = payloadSize > 0 ? new byte[payloadSize] : Array.Empty<byte>();
                    if (payloadSize > 0)
                    {
                        await RtspParser.ReadExactlyAsync(stream, payload, 0, payloadSize, ct).ConfigureAwait(false);
                    }

                    if (payloadType == 1)
                    {
                        // Codec config (avcC SPS/PPS) + source dimensions
                        float wSrc = BitConverter.ToSingle(headerBuf, 40);
                        float hSrc = BitConverter.ToSingle(headerBuf, 44);
                        if (wSrc > 0 && hSrc > 0)
                        {
                            width = (int)Math.Round(wSrc);
                            height = (int)Math.Round(hSrc);
                        }

                        var parsed = ParseAvccToAnnexB(payload);
                        if (parsed != null && parsed.Length > 0)
                        {
                            spsPps = parsed;
                            spsPpsDirty = true;
                            _onStatus(_session.SlotIndex, $"收到視訊設定 ({width}×{height})，解碼中…");
                        }
                    }
                    else if (payloadType == 0 && payloadSize > 0)
                    {
                        byte[] decrypted = payload;
                        if (aesCtr != null)
                        {
                            decrypted = new byte[payloadSize];
                            aesCtr.ProcessBytes(payload, 0, payloadSize, decrypted, 0);
                        }

                        var (annexB, isKeyFrame) = ConvertAvccNalusToAnnexB(decrypted, spsPps, spsPpsDirty);
                        if (annexB != null && annexB.Length > 0)
                        {
                            bool changed = spsPpsDirty;
                            spsPpsDirty = false;
                            _onFrame(new H264FrameEventArgs
                            {
                                SlotIndex = _session.SlotIndex,
                                AnnexBData = annexB,
                                Width = width,
                                Height = height,
                                IsKeyFrame = isKeyFrame,
                                IsSpsPpsChanged = changed
                            });
                        }
                    }
                    // payloadType 2 or 5 = heartbeat / info packets -> safely ignored
                }
            }
            catch (OperationCanceledException) { }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (Exception ex)
            {
                _log($"[槽位 {_session.SlotIndex + 1}] 鏡像串流結束: {ex.Message}");
            }
            finally
            {
                _onClosed(_session.SlotIndex);
            }
        }

        private static IStreamCipher InitStreamCipher(byte[] aesKey, byte[] ecdhShared, string streamConnectionId)
        {
            byte[] eaesKey = Utilities.Sha512(aesKey, ecdhShared);
            byte[] eaesKey16 = Utilities.CopyOfRange(eaesKey, 0, 16);

            byte[] hashKey = Utilities.Sha512(Encoding.UTF8.GetBytes($"AirPlayStreamKey{streamConnectionId}"), eaesKey16);
            byte[] hashIv = Utilities.Sha512(Encoding.UTF8.GetBytes($"AirPlayStreamIV{streamConnectionId}"), eaesKey16);

            byte[] key16 = Utilities.CopyOfRange(hashKey, 0, 16);
            byte[] iv16 = Utilities.CopyOfRange(hashIv, 0, 16);

            return Utilities.CreateAesCtrStreamCipher(key16, iv16);
        }

        private static byte[]? ParseAvccToAnnexB(byte[] avcc)
        {
            if (avcc.Length < 8) return null;

            using var ms = new MemoryStream();
            int offset = 5;
            int numSps = avcc[offset++] & 0x1F;
            for (int i = 0; i < numSps; i++)
            {
                if (offset + 2 > avcc.Length) return null;
                int spsLen = (avcc[offset] << 8) | avcc[offset + 1];
                offset += 2;
                if (spsLen <= 0 || offset + spsLen > avcc.Length) return null;

                ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4);
                ms.Write(avcc, offset, spsLen);
                offset += spsLen;
            }

            if (offset >= avcc.Length) return ms.ToArray();
            int numPps = avcc[offset++];
            for (int i = 0; i < numPps; i++)
            {
                if (offset + 2 > avcc.Length) break;
                int ppsLen = (avcc[offset] << 8) | avcc[offset + 1];
                offset += 2;
                if (ppsLen <= 0 || offset + ppsLen > avcc.Length) break;

                ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4);
                ms.Write(avcc, offset, ppsLen);
                offset += ppsLen;
            }

            return ms.ToArray();
        }

        private static (byte[]? data, bool isKeyFrame) ConvertAvccNalusToAnnexB(byte[] payload, byte[]? spsPps, bool forcePrependSpsPps)
        {
            int offset = 0;
            bool hasIdr = false;
            int validBytes = 0;

            while (offset + 4 <= payload.Length)
            {
                int nalLen = (payload[offset] << 24) |
                             (payload[offset + 1] << 16) |
                             (payload[offset + 2] << 8) |
                             payload[offset + 3];

                if (nalLen <= 0 || offset + 4 + nalLen > payload.Length)
                {
                    break;
                }

                // Replace 4-byte length prefix in-place with Annex-B start code 00 00 00 01
                payload[offset] = 0;
                payload[offset + 1] = 0;
                payload[offset + 2] = 0;
                payload[offset + 3] = 1;

                int nalType = payload[offset + 4] & 0x1F;
                if (nalType == 5)
                {
                    hasIdr = true;
                }

                offset += 4 + nalLen;
                validBytes = offset;
            }

            if (validBytes == 0)
            {
                return (null, false);
            }

            bool prependSps = (hasIdr || forcePrependSpsPps) && spsPps != null && spsPps.Length > 0;
            if (prependSps)
            {
                var combined = new byte[spsPps!.Length + validBytes];
                Buffer.BlockCopy(spsPps, 0, combined, 0, spsPps.Length);
                Buffer.BlockCopy(payload, 0, combined, spsPps.Length, validBytes);
                return (combined, hasIdr);
            }

            if (validBytes == payload.Length)
            {
                return (payload, hasIdr);
            }

            var trimmed = new byte[validBytes];
            Buffer.BlockCopy(payload, 0, trimmed, 0, validBytes);
            return (trimmed, hasIdr);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }
}
