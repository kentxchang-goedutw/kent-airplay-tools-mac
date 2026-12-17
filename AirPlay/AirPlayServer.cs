using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Serialization.Plists;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AirPlay.Utils;
using Makaretu.Dns;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace TouShangLaiAirPlay.AirPlay
{
    public sealed class SlotConnectedEventArgs : EventArgs
    {
        public int SlotIndex { get; init; }
        public string DeviceName { get; init; } = string.Empty;
        public string DeviceModel { get; init; } = string.Empty;
        public string ClientIp { get; init; } = string.Empty;
    }

    public sealed class AirPlayServer : IDisposable
    {
        public const int MaxSlots = 4;
        public const ushort DefaultAirPlayPort = 7000;
        public const ushort DefaultAirTunesPort = 5000;
        public const int BaseMirroringPort = 7101;
        public const int BaseAudioDataPort = 7201;
        public const int BaseAudioControlPort = 7211;
        public const int DefaultTimingPort = 7011;

        public event EventHandler<SlotConnectedEventArgs>? SlotConnected;
        public event EventHandler<int>? SlotDisconnected;
        public event EventHandler<(int SlotIndex, string Status)>? SlotStatusChanged;
        public event EventHandler<H264FrameEventArgs>? H264FrameReceived;
        public event EventHandler<string>? LogMessage;

        public string ServerName { get; private set; }
        public ushort AirPlayPort { get; }
        public ushort AirTunesPort { get; }
        public string DeviceMac { get; }
        public bool IsRunning { get; private set; }

        private readonly Ed25519PrivateKeyParameters _edPrivateKey;
        private readonly byte[] _edPublicKey;
        private readonly string _pkHex;
        private readonly string _piUuid;

        private readonly object _slotLock = new();
        private readonly AirPlaySession?[] _slots = new AirPlaySession?[MaxSlots];
        private readonly ConcurrentDictionary<string, AirPlaySession> _sessions = new();

        private MulticastService? _mdns;
        private ServiceDiscovery? _sd;
        private TcpListener? _airPlayListener;
        private TcpListener? _airTunesListener;
        private UdpClient? _timingUdp;
        private int _timingPort;
        private readonly bool[] _slotMuted = new bool[MaxSlots];
        private CancellationTokenSource? _cts;

        private static readonly byte[] FpHeader = { 0x46, 0x50, 0x4c, 0x59, 0x03, 0x01, 0x04, 0x00, 0x00, 0x00, 0x00, 0x14 };
        private static readonly byte[][] FpReplyMessages =
        {
            new byte[] { 0x46,0x50,0x4c,0x59,0x03,0x01,0x02,0x00,0x00,0x00,0x00,0x82,0x02,0x00,0x0f,0x9f,0x3f,0x9e,0x0a,0x25,0x21,0xdb,0xdf,0x31,0x2a,0xb2,0xbf,0xb2,0x9e,0x8d,0x23,0x2b,0x63,0x76,0xa8,0xc8,0x18,0x70,0x1d,0x22,0xae,0x93,0xd8,0x27,0x37,0xfe,0xaf,0x9d,0xb4,0xfd,0xf4,0x1c,0x2d,0xba,0x9d,0x1f,0x49,0xca,0xaa,0xbf,0x65,0x91,0xac,0x1f,0x7b,0xc6,0xf7,0xe0,0x66,0x3d,0x21,0xaf,0xe0,0x15,0x65,0x95,0x3e,0xab,0x81,0xf4,0x18,0xce,0xed,0x09,0x5a,0xdb,0x7c,0x3d,0x0e,0x25,0x49,0x09,0xa7,0x98,0x31,0xd4,0x9c,0x39,0x82,0x97,0x34,0x34,0xfa,0xcb,0x42,0xc6,0x3a,0x1c,0xd9,0x11,0xa6,0xfe,0x94,0x1a,0x8a,0x6d,0x4a,0x74,0x3b,0x46,0xc3,0xa7,0x64,0x9e,0x44,0xc7,0x89,0x55,0xe4,0x9d,0x81,0x55,0x00,0x95,0x49,0xc4,0xe2,0xf7,0xa3,0xf6,0xd5,0xba },
            new byte[] { 0x46,0x50,0x4c,0x59,0x03,0x01,0x02,0x00,0x00,0x00,0x00,0x82,0x02,0x01,0xcf,0x32,0xa2,0x57,0x14,0xb2,0x52,0x4f,0x8a,0xa0,0xad,0x7a,0xf1,0x64,0xe3,0x7b,0xcf,0x44,0x24,0xe2,0x00,0x04,0x7e,0xfc,0x0a,0xd6,0x7a,0xfc,0xd9,0x5d,0xed,0x1c,0x27,0x30,0xbb,0x59,0x1b,0x96,0x2e,0xd6,0x3a,0x9c,0x4d,0xed,0x88,0xba,0x8f,0xc7,0x8d,0xe6,0x4d,0x91,0xcc,0xfd,0x5c,0x7b,0x56,0xda,0x88,0xe3,0x1f,0x5c,0xce,0xaf,0xc7,0x43,0x19,0x95,0xa0,0x16,0x65,0xa5,0x4e,0x19,0x39,0xd2,0x5b,0x94,0xdb,0x64,0xb9,0xe4,0x5d,0x8d,0x06,0x3e,0x1e,0x6a,0xf0,0x7e,0x96,0x56,0x16,0x2b,0x0e,0xfa,0x40,0x42,0x75,0xea,0x5a,0x44,0xd9,0x59,0x1c,0x72,0x56,0xb9,0xfb,0xe6,0x51,0x38,0x98,0xb8,0x02,0x27,0x72,0x19,0x88,0x57,0x16,0x50,0x94,0x2a,0xd9,0x46,0x68,0x8a },
            new byte[] { 0x46,0x50,0x4c,0x59,0x03,0x01,0x02,0x00,0x00,0x00,0x00,0x82,0x02,0x02,0xc1,0x69,0xa3,0x52,0xee,0xed,0x35,0xb1,0x8c,0xdd,0x9c,0x58,0xd6,0x4f,0x16,0xc1,0x51,0x9a,0x89,0xeb,0x53,0x17,0xbd,0x0d,0x43,0x36,0xcd,0x68,0xf6,0x38,0xff,0x9d,0x01,0x6a,0x5b,0x52,0xb7,0xfa,0x92,0x16,0xb2,0xb6,0x54,0x82,0xc7,0x84,0x44,0x11,0x81,0x21,0xa2,0xc7,0xfe,0xd8,0x3d,0xb7,0x11,0x9e,0x91,0x82,0xaa,0xd7,0xd1,0x8c,0x70,0x63,0xe2,0xa4,0x57,0x55,0x59,0x10,0xaf,0x9e,0x0e,0xfc,0x76,0x34,0x7d,0x16,0x40,0x43,0x80,0x7f,0x58,0x1e,0xe4,0xfb,0xe4,0x2c,0xa9,0xde,0xdc,0x1b,0x5e,0xb2,0xa3,0xaa,0x3d,0x2e,0xcd,0x59,0xe7,0xee,0xe7,0x0b,0x36,0x29,0xf2,0x2a,0xfd,0x16,0x1d,0x87,0x73,0x53,0xdd,0xb9,0x9a,0xdc,0x8e,0x07,0x00,0x6e,0x56,0xf8,0x50,0xce },
            new byte[] { 0x46,0x50,0x4c,0x59,0x03,0x01,0x02,0x00,0x00,0x00,0x00,0x82,0x02,0x03,0x90,0x01,0xe1,0x72,0x7e,0x0f,0x57,0xf9,0xf5,0x88,0x0d,0xb1,0x04,0xa6,0x25,0x7a,0x23,0xf5,0xcf,0xff,0x1a,0xbb,0xe1,0xe9,0x30,0x45,0x25,0x1a,0xfb,0x97,0xeb,0x9f,0xc0,0x01,0x1e,0xbe,0x0f,0x3a,0x81,0xdf,0x5b,0x69,0x1d,0x76,0xac,0xb2,0xf7,0xa5,0xc7,0x08,0xe3,0xd3,0x28,0xf5,0x6b,0xb3,0x9d,0xbd,0xe5,0xf2,0x9c,0x8a,0x17,0xf4,0x81,0x48,0x7e,0x3a,0xe8,0x63,0xc6,0x78,0x32,0x54,0x22,0xe6,0xf7,0x8e,0x16,0x6d,0x18,0xaa,0x7f,0xd6,0x36,0x25,0x8b,0xce,0x28,0x72,0x6f,0x66,0x1f,0x73,0x88,0x93,0xce,0x44,0x31,0x1e,0x4b,0xe6,0xc0,0x53,0x51,0x93,0xe5,0xef,0x72,0xe8,0x68,0x62,0x33,0x72,0x9c,0x22,0x7d,0x82,0x0c,0x99,0x94,0x45,0xd8,0x92,0x46,0xc8,0xc3,0x59 }
        };

        public AirPlayServer(string serverName = "投上來 AirPlay", ushort airPlayPort = DefaultAirPlayPort, ushort airTunesPort = DefaultAirTunesPort)
        {
            ServerName = string.IsNullOrWhiteSpace(serverName) ? "投上來 AirPlay" : serverName.Trim();
            AirPlayPort = airPlayPort;
            AirTunesPort = airTunesPort;
            DeviceMac = GetPrimaryMacAddress();
            _piUuid = "aa072a95-0318-4ec3-b042-4992495877d3";

            // Deterministic Ed25519 keypair derived from machine + MAC
            using var sha = SHA256.Create();
            byte[] seed = sha.ComputeHash(Encoding.UTF8.GetBytes($"TouShangLaiAirPlay-{DeviceMac}"));
            _edPrivateKey = new Ed25519PrivateKeyParameters(seed, 0);
            _edPublicKey = _edPrivateKey.GeneratePublicKey().GetEncoded();
            _pkHex = Convert.ToHexString(_edPublicKey).ToLowerInvariant();
        }

        public void Start()
        {
            if (IsRunning) return;

            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            _airPlayListener = TcpListener.Create(AirPlayPort);
            _airPlayListener.Start();

            _airTunesListener = TcpListener.Create(AirTunesPort);
            _airTunesListener.Start();

            _timingUdp = CreateDualModeUdp(DefaultTimingPort) ?? CreateDualModeUdp(0)!;
            _timingPort = ((IPEndPoint)_timingUdp.Client.LocalEndPoint!).Port;

            _ = Task.Run(() => AcceptLoopAsync(_airPlayListener, ct));
            _ = Task.Run(() => AcceptLoopAsync(_airTunesListener, ct));
            _ = Task.Run(() => TimingLoopAsync(_timingUdp, ct));

            StartMdns();

            IsRunning = true;
            Log($"AirPlay 服務已啟動：{ServerName} (RTSP: {AirTunesPort}/{AirPlayPort}, MAC: {DeviceMac})");
        }

        public void Stop()
        {
            if (!IsRunning) return;
            IsRunning = false;

            try { _cts?.Cancel(); } catch { }
            try { _sd?.Dispose(); } catch { }
            try { _mdns?.Stop(); _mdns?.Dispose(); } catch { }
            try { _airPlayListener?.Stop(); } catch { }
            try { _airTunesListener?.Stop(); } catch { }
            try { _timingUdp?.Close(); _timingUdp?.Dispose(); } catch { }

            for (int i = 0; i < MaxSlots; i++)
            {
                DisconnectSlot(i);
            }
            _sessions.Clear();

            Log("AirPlay 服務已停止。");
        }

        public void RestartWithName(string newName)
        {
            Stop();
            ServerName = string.IsNullOrWhiteSpace(newName) ? "投上來 AirPlay" : newName.Trim();
            Start();
        }

        public void SetSlotMuted(int slotIndex, bool muted)
        {
            if (slotIndex < 0 || slotIndex >= MaxSlots) return;
            _slotMuted[slotIndex] = muted;
            lock (_slotLock)
            {
                var s = _slots[slotIndex];
                if (s != null)
                {
                    s.IsAudioMuted = muted;
                    if (s.AudioSession != null)
                        s.AudioSession.IsMuted = muted;
                }
            }
        }

        public void DisconnectSlot(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= MaxSlots) return;
            AirPlaySession? session;
            lock (_slotLock)
            {
                session = _slots[slotIndex];
                _slots[slotIndex] = null;
            }
            if (session != null)
            {
                _sessions.TryRemove(session.SessionId, out _);
                session.Dispose();
                SlotDisconnected?.Invoke(this, slotIndex);
                Log($"[槽位 {slotIndex + 1}] 裝置已中斷連線 ({session.DeviceName})");
            }
        }

        private void StartMdns()
        {
            try
            {
                _mdns = new MulticastService();
                _sd = new ServiceDiscovery(_mdns);

                string macNoColons = DeviceMac.Replace(":", string.Empty).ToUpperInvariant();

                var airTunes = new ServiceProfile($"{macNoColons}@{ServerName}", "_raop._tcp", AirTunesPort);
                airTunes.AddProperty("ch", "2");
                airTunes.AddProperty("cn", "0,1,2,3");
                airTunes.AddProperty("et", "0,3,5");
                airTunes.AddProperty("md", "0,1,2");
                airTunes.AddProperty("sr", "44100");
                airTunes.AddProperty("ss", "16");
                airTunes.AddProperty("da", "true");
                airTunes.AddProperty("sv", "false");
                airTunes.AddProperty("ft", "0x5A7FFFE6,0x0");
                airTunes.AddProperty("am", "AppleTV5,3");
                airTunes.AddProperty("pk", _pkHex);
                airTunes.AddProperty("sf", "0x4");
                airTunes.AddProperty("tp", "UDP");
                airTunes.AddProperty("vn", "65537");
                airTunes.AddProperty("vs", "220.68");
                airTunes.AddProperty("vv", "2");

                var airPlay = new ServiceProfile(ServerName, "_airplay._tcp", AirPlayPort);
                airPlay.AddProperty("deviceid", DeviceMac);
                airPlay.AddProperty("features", "0x5A7FFFE6,0x0");
                airPlay.AddProperty("flags", "0x4");
                airPlay.AddProperty("model", "AppleTV5,3");
                airPlay.AddProperty("pk", _pkHex);
                airPlay.AddProperty("pi", _piUuid);
                airPlay.AddProperty("srcvers", "220.68");
                airPlay.AddProperty("vv", "2");

                _sd.Advertise(airTunes);
                _sd.Advertise(airPlay);
                _mdns.Start();
            }
            catch (Exception ex)
            {
                Log($"mDNS 廣播啟動失敗: {ex.Message}");
            }
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    client.NoDelay = true;
                    _ = Task.Run(() => HandleClientAsync(client, ct), ct);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        Log($"Accept 錯誤: {ex.Message}");
                }
            }
        }

        private async Task TimingLoopAsync(UdpClient udp, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var res = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                    if (res.Buffer.Length >= 2 && (res.Buffer[1] & 0x7F) == 0x53)
                    {
                        if (_ntpReplyLogged.TryAdd(res.RemoteEndPoint.Address.ToString(), true))
                            Log($"NTP 時間同步回應已收到 ({res.RemoteEndPoint})");
                        continue;
                    }
                    if (res.Buffer.Length >= 32 && res.Buffer[1] == 0xD2)
                    {
                        // NTP timing response (0xD3)
                        byte[] reply = new byte[32];
                        reply[0] = 0x80;
                        reply[1] = 0xD3;
                        reply[2] = res.Buffer[2];
                        reply[3] = res.Buffer[3];
                        Buffer.BlockCopy(res.Buffer, 24, reply, 8, 8);
                        ulong ntp = GetCurrentNtpTimestamp();
                        WriteUInt64BigEndian(reply, 16, ntp);
                        WriteUInt64BigEndian(reply, 24, ntp);
                        await udp.SendAsync(reply, reply.Length, res.RemoteEndPoint).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            string clientIp = ((IPEndPoint?)client.Client.RemoteEndPoint)?.Address.ToString() ?? "unknown";
            string connFallbackId = $"{clientIp}-{Guid.NewGuid():N}";
            AirPlaySession? activeSession = null;

            try
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    while (!ct.IsCancellationRequested && client.Connected)
                    {
                        var req = await RtspParser.ReadRequestAsync(stream, ct).ConfigureAwait(false);
                        if (req == null) break;

                        string? explicitKey = GetExplicitSessionKey(req);
                        AirPlaySession session;
                        if (activeSession != null)
                        {
                            // Keep the same session across the entire TCP connection so pair-verify/fp-setup/SETUP never split!
                            session = activeSession;
                            if (explicitKey != null)
                            {
                                _sessions[explicitKey] = session;
                            }
                        }
                        else if (explicitKey != null && _sessions.TryGetValue(explicitKey, out var existing))
                        {
                            session = existing;
                        }
                        else
                        {
                            string key = explicitKey ?? connFallbackId;
                            session = _sessions.GetOrAdd(key, k => new AirPlaySession(k, clientIp) { RtspClient = client });
                        }
                        session.RtspClient = client;
                        session.ClientAddress ??= ((IPEndPoint?)client.Client.RemoteEndPoint)?.Address;
                        activeSession = session;

                        var resp = new RtspResponse
                        {
                            Protocol = req.Protocol.StartsWith("HTTP", StringComparison.OrdinalIgnoreCase) ? "HTTP/1.1" : "RTSP/1.0"
                        };
                        if (req.Headers.TryGetValue("CSeq", out var cseq))
                        {
                            resp.Headers["CSeq"] = cseq;
                        }

                        try
                        {
                            HandleRtspRequest(req, resp, session);
                        }
                        catch (Exception hex)
                        {
                            resp.StatusCode = 500;
                            resp.ReasonPhrase = "Internal Server Error";
                            Log($"處理 {req.Method} {req.Path} 發生例外: {hex}");
                        }
                        if (!(req.Method == "POST" && req.Path.StartsWith("/feedback", StringComparison.OrdinalIgnoreCase)))
                        {
                            Log($"{clientIp} {req.Method} {req.Path} (body {req.Body.Length}B) -> {resp.StatusCode} (body {resp.Body.Length}B)");
                        }
                        await resp.WriteToAsync(stream, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (EndOfStreamException) { }
            catch (IOException) { }
            catch (Exception ex)
            {
                Log($"RTSP 連線處理異常 ({clientIp}): {ex.Message}");
            }
            finally
            {
                if (activeSession != null && activeSession.SlotIndex >= 0 && activeSession.MirroringListener == null)
                {
                    ReleaseSlot(activeSession.SlotIndex, activeSession);
                }
            }
        }

        private static string? GetExplicitSessionKey(RtspRequest req)
        {
            if (req.Headers.TryGetValue("Active-Remote", out var ar) && !string.IsNullOrWhiteSpace(ar))
                return ar.Trim();
            if (req.Headers.TryGetValue("DACP-ID", out var dacp) && !string.IsNullOrWhiteSpace(dacp))
                return dacp.Trim();
            if (req.Headers.TryGetValue("X-Apple-Session-ID", out var xsid) && !string.IsNullOrWhiteSpace(xsid))
                return xsid.Trim();
            return null;
        }

        private void HandleRtspRequest(RtspRequest req, RtspResponse resp, AirPlaySession session)
        {
            if (req.Method == "GET" && req.Path.Equals("/info", StringComparison.OrdinalIgnoreCase))
            {
                var info = BuildInfoPlist();
                resp.Headers["Content-Type"] = "application/x-apple-binary-plist";
                resp.Body = SerializeBinaryPlist(info);
                return;
            }

            if (req.Method == "POST" && req.Path.Equals("/pair-setup", StringComparison.OrdinalIgnoreCase))
            {
                resp.Headers["Content-Type"] = "application/octet-stream";
                resp.Body = _edPublicKey;
                return;
            }

            if (req.Method == "POST" && req.Path.Equals("/pair-verify", StringComparison.OrdinalIgnoreCase))
            {
                HandlePairVerify(req, resp, session);
                return;
            }

            if (req.Method == "POST" && req.Path.Equals("/fp-setup", StringComparison.OrdinalIgnoreCase))
            {
                HandleFpSetup(req, resp, session);
                return;
            }

            if (req.Method == "SETUP")
            {
                HandleSetup(req, resp, session);
                return;
            }

            if (req.Method == "RECORD")
            {
                resp.Headers["Audio-Latency"] = "0";
                return;
            }

            if (req.Method == "GET_PARAMETER")
            {
                var bodyStr = Encoding.ASCII.GetString(req.Body);
                if (bodyStr.Contains("volume", StringComparison.OrdinalIgnoreCase))
                {
                    resp.Headers["Content-Type"] = "text/parameters";
                    resp.Body = Encoding.ASCII.GetBytes("volume: 0.000000\r\n");
                }
                return;
            }

            if (req.Method == "SET_PARAMETER")
            {
                if (req.Headers.TryGetValue("Content-Type", out var ctHdr) &&
                    ctHdr.Contains("text/parameters", StringComparison.OrdinalIgnoreCase))
                {
                    var bodyStr = Encoding.ASCII.GetString(req.Body);
                    foreach (var line in bodyStr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (line.StartsWith("volume:", StringComparison.OrdinalIgnoreCase))
                        {
                            var valStr = line.Substring(7).Trim();
                            if (double.TryParse(valStr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double db))
                            {
                                session.AudioSession?.SetVolumeDb(db);
                            }
                        }
                    }
                }
                return;
            }

            if (req.Method == "FLUSH")
            {
                session.AudioSession?.Flush();
                return;
            }

            if (req.Method == "OPTIONS")
            {
                resp.Headers["Public"] = "SETUP, RECORD, PAUSE, FLUSH, TEARDOWN, OPTIONS, GET_PARAMETER, SET_PARAMETER, ANNOUNCE";
                return;
            }

            if (req.Method == "TEARDOWN")
            {
                HandleTeardown(req, session);
                return;
            }

            // POST /feedback, SET_PARAMETER, FLUSH, ANNOUNCE -> 200 OK
        }

        private void HandlePairVerify(RtspRequest req, RtspResponse resp, AirPlaySession session)
        {
            if (req.Body.Length < 68)
            {
                resp.StatusCode = 400;
                resp.ReasonPhrase = "Bad Request";
                return;
            }

            byte flag = req.Body[0];
            if (flag > 0)
            {
                session.EcdhTheirs = Utilities.CopyOfRange(req.Body, 4, 36);
                session.EdTheirs = Utilities.CopyOfRange(req.Body, 36, 68);

                var ecdhPriv = new X25519PrivateKeyParameters(new SecureRandom());
                session.EcdhOurs = ecdhPriv.GeneratePublicKey().GetEncoded();

                var agreement = new X25519Agreement();
                agreement.Init(ecdhPriv);
                var shared = new byte[agreement.AgreementSize];
                agreement.CalculateAgreement(new X25519PublicKeyParameters(session.EcdhTheirs, 0), shared, 0);
                session.EcdhShared = shared;

                byte[] dataToSign = new byte[64];
                Buffer.BlockCopy(session.EcdhOurs, 0, dataToSign, 0, 32);
                Buffer.BlockCopy(session.EcdhTheirs, 0, dataToSign, 32, 32);

                var signer = new Ed25519Signer();
                signer.Init(true, _edPrivateKey);
                signer.BlockUpdate(dataToSign, 0, dataToSign.Length);
                byte[] signature = signer.GenerateSignature();

                var aes = Utilities.CreatePairVerifyCipher(session.EcdhShared);
                byte[] encSig = new byte[signature.Length];
                aes.ProcessBytes(signature, 0, signature.Length, encSig, 0);

                byte[] output = new byte[32 + encSig.Length];
                Buffer.BlockCopy(session.EcdhOurs, 0, output, 0, 32);
                Buffer.BlockCopy(encSig, 0, output, 32, encSig.Length);

                resp.Headers["Content-Type"] = "application/octet-stream";
                resp.Body = output;
            }
            else
            {
                if (session.EcdhShared == null || session.EcdhTheirs == null || session.EcdhOurs == null || session.EdTheirs == null)
                {
                    resp.StatusCode = 401;
                    resp.ReasonPhrase = "Unauthorized";
                    return;
                }

                byte[] clientEncSig = Utilities.CopyOfRange(req.Body, 4, 68);
                var aes = Utilities.CreatePairVerifyCipher(session.EcdhShared);
                // Advance keystream by 64 bytes (first 64 bytes were used for server's encrypted signature)
                byte[] dummyOut = new byte[64];
                aes.ProcessBytes(new byte[64], 0, 64, dummyOut, 0);
                byte[] clientSig = new byte[64];
                aes.ProcessBytes(clientEncSig, 0, 64, clientSig, 0);

                byte[] msg = new byte[64];
                Buffer.BlockCopy(session.EcdhTheirs, 0, msg, 0, 32);
                Buffer.BlockCopy(session.EcdhOurs, 0, msg, 32, 32);

                var verifier = new Ed25519Signer();
                verifier.Init(false, new Ed25519PublicKeyParameters(session.EdTheirs, 0));
                verifier.BlockUpdate(msg, 0, msg.Length);
                session.PairVerified = verifier.VerifySignature(clientSig);
                Log($"pair-verify 結果: {(session.PairVerified ? "成功" : "失敗")}");
            }
        }

        private void HandleFpSetup(RtspRequest req, RtspResponse resp, AirPlaySession session)
        {
            var body = req.Body;
            Log($"fp-setup body={body.Length}B ver={(body.Length > 4 ? body[4] : -1)} mode={(body.Length > 14 ? body[14] : -1)}");
            if (body.Length == 16 && body[4] == 0x03)
            {
                int mode = body[14];
                if (mode >= 0 && mode < FpReplyMessages.Length)
                {
                    resp.Headers["Content-Type"] = "application/octet-stream";
                    resp.Body = FpReplyMessages[mode];
                    return;
                }
            }
            else if (body.Length == 164 && body[4] == 0x03)
            {
                session.KeyMsg = (byte[])body.Clone();
                byte[] output = new byte[32];
                Buffer.BlockCopy(FpHeader, 0, output, 0, 12);
                Buffer.BlockCopy(body, 144, output, 12, 20);
                resp.Headers["Content-Type"] = "application/octet-stream";
                resp.Body = output;
                return;
            }

            resp.StatusCode = 400;
            resp.ReasonPhrase = "Bad Request";
        }

        private void HandleSetup(RtspRequest req, RtspResponse resp, AirPlaySession session)
        {
            if (req.Body.Length == 0)
            {
                resp.StatusCode = 400;
                resp.ReasonPhrase = "Bad Request";
                return;
            }

            var plistReader = new BinaryPlistReader();
            using var mem = new MemoryStream(req.Body);
            var plist = plistReader.ReadObject(mem);

            if (plist.Contains("name") && plist["name"] is string devName && !string.IsNullOrWhiteSpace(devName))
            {
                session.DeviceName = devName;
            }
            if (plist.Contains("model") && plist["model"] is string devModel)
            {
                session.DeviceModel = devModel;
            }

            if (plist.Contains("streams"))
            {
                var streamsObj = plist["streams"] as object[];
                if (streamsObj == null || streamsObj.Length == 0)
                {
                    return;
                }
                var streamDict = streamsObj[0] as Dictionary<object, object>;
                if (streamDict == null) return;

                int streamType = Convert.ToInt32(streamDict["type"]);
                if (streamType == 110)
                {
                    // Screen mirroring stream!
                    if (session.SlotIndex < 0)
                    {
                        int slot = TryAllocateSlot(session);
                        if (slot < 0)
                        {
                            Log($"拒絕連線 ({session.DeviceName})：已達最大 4 台裝置上限。");
                            resp.StatusCode = 453;
                            resp.ReasonPhrase = "Not Enough Bandwidth";
                            return;
                        }
                    }

                    if (streamDict.ContainsKey("streamConnectionID"))
                    {
                        var rawId = streamDict["streamConnectionID"];
                        ulong cid = rawId switch
                        {
                            ulong u => u,
                            long l => unchecked((ulong)l),
                            uint ui => ui,
                            int ii => unchecked((ulong)(long)ii),
                            _ => Convert.ToUInt64(rawId)
                        };
                        session.StreamConnectionId = cid.ToString();
                    }

                    // Optional unencrypted simulation flag (for local test harness)
                    if (streamDict.ContainsKey("unencrypted") && Convert.ToBoolean(streamDict["unencrypted"]))
                    {
                        session.IsEncrypted = false;
                    }

                    session.MirroringListener?.Dispose();
                    int preferredPort = AirPlayPort == DefaultAirPlayPort
                        ? BaseMirroringPort + session.SlotIndex
                        : 0;
                    var mirroring = new MirroringSessionListener(
                        session,
                        preferredPort,
                        frame => H264FrameReceived?.Invoke(this, frame),
                        closedSlot => ReleaseSlot(closedSlot, session),
                        (slotIdx, status) => SlotStatusChanged?.Invoke(this, (slotIdx, status)),
                        Log);
                    mirroring.Start();
                    session.MirroringListener = mirroring;

                    var reply = new Dictionary<string, object>
                    {
                        ["streams"] = new List<Dictionary<string, object>>
                        {
                            new()
                            {
                                ["type"] = 110,
                                ["dataPort"] = mirroring.Port
                            }
                        }
                    };

                    resp.Headers["Content-Type"] = "application/x-apple-binary-plist";
                    resp.Body = SerializeBinaryPlist(reply);
                }
                else if (streamType == 96)
                {
                    // Real-time AirPlay Audio (AAC-ELD / AAC-LC -> PC Speaker)
                    int audioFmt = streamDict.ContainsKey("audioFormat")
                        ? Convert.ToInt32(streamDict["audioFormat"])
                        : (int)TouShangLaiAirPlay.Audio.AirPlayAudioCodec.AacEld;
                    var codec = audioFmt == (int)TouShangLaiAirPlay.Audio.AirPlayAudioCodec.AacLc
                        ? TouShangLaiAirPlay.Audio.AirPlayAudioCodec.AacLc
                        : TouShangLaiAirPlay.Audio.AirPlayAudioCodec.AacEld;

                    int slotIdx = Math.Clamp(session.SlotIndex, 0, MaxSlots - 1);
                    int prefData = AirPlayPort == DefaultAirPlayPort ? BaseAudioDataPort + slotIdx : 0;
                    int prefCtrl = AirPlayPort == DefaultAirPlayPort ? BaseAudioControlPort + slotIdx : 0;

                    session.AudioSession?.Dispose();
                    var audio = new TouShangLaiAirPlay.Audio.AirPlayAudioSession(session, codec, prefData, prefCtrl, Log)
                    {
                        IsMuted = session.SlotIndex >= 0 && _slotMuted[session.SlotIndex]
                    };
                    audio.Start();
                    session.AudioSession = audio;

                    var reply = new Dictionary<string, object>
                    {
                        ["streams"] = new List<Dictionary<string, object>>
                        {
                            new()
                            {
                                ["type"] = 96,
                                ["controlPort"] = audio.ControlPort,
                                ["dataPort"] = audio.DataPort
                            }
                        }
                    };
                    resp.Headers["Content-Type"] = "application/x-apple-binary-plist";
                    resp.Body = SerializeBinaryPlist(reply);
                }
            }
            else
            {
                // Phase 1 SETUP: ekey, eiv, device metadata
                if (plist.Contains("ekey") && plist["ekey"] is byte[] ekey)
                    session.AesKey = ekey;
                if (plist.Contains("eiv") && plist["eiv"] is byte[] eiv)
                    session.AesIv = eiv;
                if (plist.Contains("isScreenMirroringSession"))
                    session.IsMirroringSession = Convert.ToBoolean(plist["isScreenMirroringSession"]);
                if (plist.Contains("timingPort"))
                {
                    try
                    {
                        var tp = plist["timingPort"];
                        session.TimingRemotePort = tp is short s ? unchecked((ushort)s) : (Convert.ToInt32(tp) & 0xFFFF);
                    }
                    catch { }
                }
                Log($"SETUP#1 keys=[{string.Join(",", plist.Keys.Cast<object>())}] ekey={(session.AesKey?.Length ?? 0)}B timingPort={session.TimingRemotePort} fp={(session.KeyMsg != null)} ecdh={(session.EcdhShared != null)}");
                StartNtpClient(session);

                if (session.SlotIndex < 0)
                {
                    int slot = TryAllocateSlot(session);
                    if (slot < 0)
                    {
                        Log($"拒絕連線 ({session.DeviceName})：已達最大 4 台裝置上限。");
                        resp.StatusCode = 453;
                        resp.ReasonPhrase = "Not Enough Bandwidth";
                        return;
                    }
                }

                var reply = new Dictionary<string, object>
                {
                    ["timingPort"] = _timingPort,
                    ["eventPort"] = (int)AirTunesPort
                };
                resp.Headers["Content-Type"] = "application/x-apple-binary-plist";
                resp.Body = SerializeBinaryPlist(reply);
            }
        }

        private void HandleTeardown(RtspRequest req, AirPlaySession session)
        {
            bool teardownMirroring = true;
            if (req.Body.Length > 0)
            {
                try
                {
                    var plistReader = new BinaryPlistReader();
                    using var mem = new MemoryStream(req.Body);
                    var plist = plistReader.ReadObject(mem);
                    if (plist.Contains("streams") && plist["streams"] is object[] arr && arr.Length > 0)
                    {
                        var last = arr[^1] as Dictionary<object, object>;
                        if (last != null && last.ContainsKey("type"))
                        {
                            int type = Convert.ToInt32(last["type"]);
                            teardownMirroring = (type == 110);
                        }
                    }
                }
                catch { }
            }

            if (!teardownMirroring)
            {
                // Audio-only teardown (type 96) -> stop audio only, keep screen mirroring alive!
                session.AudioSession?.Dispose();
                session.AudioSession = null;
                return;
            }

            if (teardownMirroring && session.SlotIndex >= 0)
            {
                ReleaseSlot(session.SlotIndex, session);
            }
        }

        private int TryAllocateSlot(AirPlaySession session)
        {
            lock (_slotLock)
            {
                if (session.SlotIndex >= 0) return session.SlotIndex;
                for (int i = 0; i < MaxSlots; i++)
                {
                    if (_slots[i] == null)
                    {
                        _slots[i] = session;
                        session.SlotIndex = i;
                        SlotConnected?.Invoke(this, new SlotConnectedEventArgs
                        {
                            SlotIndex = i,
                            DeviceName = session.DeviceName,
                            DeviceModel = session.DeviceModel,
                            ClientIp = session.ClientIp
                        });
                        Log($"[槽位 {i + 1}] 裝置已分配：{session.DeviceName} ({session.ClientIp})");
                        return i;
                    }
                }
                return -1;
            }
        }

        private void ReleaseSlot(int slotIndex, AirPlaySession expected)
        {
            if (slotIndex < 0 || slotIndex >= MaxSlots) return;
            bool released = false;
            lock (_slotLock)
            {
                if (ReferenceEquals(_slots[slotIndex], expected))
                {
                    _slots[slotIndex] = null;
                    released = true;
                }
            }
            if (released)
            {
                _sessions.TryRemove(expected.SessionId, out _);
                expected.Dispose();
                SlotDisconnected?.Invoke(this, slotIndex);
                Log($"[槽位 {slotIndex + 1}] 已釋放 ({expected.DeviceName})");
            }
        }

        private Dictionary<string, object> BuildInfoPlist()
        {
            return new Dictionary<string, object>
            {
                // 0x5A7FFFE6: bit 8 ScreenRotate ON, bit 0 VideoV1 & bit 4 HLS OFF, upper 32 bits 0x0.
                // Supports iPad auto-rotation while keeping YouTube inside Screen Mirroring.
                ["features"] = 0x5A7FFFE6L,
                ["name"] = ServerName,
                ["displays"] = new List<Dictionary<string, object>>
                {
                    new()
                    {
                        ["primaryInputDevice"] = 1,
                        ["rotation"] = true,
                        ["widthPhysical"] = 0,
                        ["widthPixels"] = 1920.0,
                        ["heightPhysical"] = 0,
                        ["heightPixels"] = 1080.0,
                        ["uuid"] = "061013ae-7b0f-4305-984b-974f677a150b",
                        ["features"] = 30,
                        ["overscanned"] = false
                    }
                },
                ["audioFormats"] = new List<Dictionary<string, object>>
                {
                    new() { ["type"] = 100, ["audioInputFormats"] = 67108860, ["audioOutputFormats"] = 67108860 },
                    new() { ["type"] = 101, ["audioInputFormats"] = 67108860, ["audioOutputFormats"] = 67108860 }
                },
                ["audioLatencies"] = new List<Dictionary<string, object>>
                {
                    new() { ["outputLatencyMicros"] = 0, ["type"] = 100, ["audioType"] = "default", ["inputLatencyMicros"] = 0 },
                    new() { ["outputLatencyMicros"] = 0, ["type"] = 101, ["audioType"] = "default", ["inputLatencyMicros"] = 0 }
                },
                ["vv"] = 2,
                ["statusFlags"] = 4,
                ["keepAliveLowPower"] = true,
                ["keepAliveSendStatsAsBody"] = true,
                ["sourceVersion"] = "220.68",
                ["pk"] = _pkHex,
                ["deviceID"] = DeviceMac,
                ["macAddress"] = DeviceMac,
                ["model"] = "AppleTV5,3"
            };
        }

        private static byte[] SerializeBinaryPlist(System.Collections.IDictionary obj)
        {
            using var ms = new MemoryStream();
            var writer = new BinaryPlistWriter();
            writer.WriteObject(ms, obj, false);
            return ms.ToArray();
        }

        private readonly ConcurrentDictionary<string, bool> _ntpReplyLogged = new();

        private static UdpClient? CreateDualModeUdp(int port)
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

        /// <summary>
        /// AirPlay mirroring timing: the RECEIVER is the NTP client and must periodically send
        /// 0xD2 timing requests to the sender's timingPort. iOS waits for this sync before
        /// opening the H.264 mirroring data connection.
        /// </summary>
        private void StartNtpClient(AirPlaySession session)
        {
            if (session.NtpStarted || session.TimingRemotePort <= 0 || session.ClientAddress == null) return;
            var udp = _timingUdp;
            if (udp == null) return;
            session.NtpStarted = true;

            var addr = session.ClientAddress;
            if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
            var ep = new IPEndPoint(addr, session.TimingRemotePort);
            var token = session.NtpCts.Token;
            Log($"啟動 NTP 時間同步 -> {ep}");

            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested && IsRunning)
                {
                    try
                    {
                        byte[] req = new byte[32];
                        req[0] = 0x80;
                        req[1] = 0xD2;
                        req[2] = 0x00;
                        req[3] = 0x07;
                        WriteUInt64BigEndian(req, 24, GetCurrentNtpTimestamp());
                        await udp.SendAsync(req, req.Length, ep).ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException) { break; }
                    catch (Exception ex)
                    {
                        Log($"NTP 傳送失敗: {ex.Message}");
                    }
                    try { await Task.Delay(3000, token).ConfigureAwait(false); }
                    catch { break; }
                }
            });
        }

        private static async Task DrainUdpLoopAsync(UdpClient udp, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await udp.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { }
            }
        }

        private static ulong GetCurrentNtpTimestamp()
        {
            var epoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            TimeSpan ts = DateTime.UtcNow - epoch;
            ulong secs = (ulong)ts.TotalSeconds;
            ulong frac = (ulong)((ts.TotalSeconds - secs) * uint.MaxValue);
            return (secs << 32) | (frac & 0xFFFFFFFFUL);
        }

        private static void WriteUInt64BigEndian(byte[] buf, int offset, ulong val)
        {
            for (int i = 7; i >= 0; i--)
            {
                buf[offset + i] = (byte)(val & 0xFF);
                val >>= 8;
            }
        }

        public static string GetPrimaryMacAddress()
        {
            try
            {
                var nic = NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n =>
                        n.OperationalStatus == OperationalStatus.Up &&
                        n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                        n.GetPhysicalAddress().GetAddressBytes().Length == 6);
                if (nic != null)
                {
                    var bytes = nic.GetPhysicalAddress().GetAddressBytes();
                    return string.Join(":", bytes.Select(b => b.ToString("X2")));
                }
            }
            catch { }
            return "78:7B:8A:BD:C9:4D";
        }

        public static List<string> GetLocalIPv4Addresses()
        {
            var list = new List<string>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                        continue;

                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(ua.Address))
                        {
                            list.Add(ua.Address.ToString());
                        }
                    }
                }
            }
            catch { }
            return list;
        }

        private void Log(string msg) => LogMessage?.Invoke(this, msg);

        public void Dispose()
        {
            Stop();
        }
    }
}
