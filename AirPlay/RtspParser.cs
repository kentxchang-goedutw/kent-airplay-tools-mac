using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TouShangLaiAirPlay.AirPlay
{
    public sealed class RtspRequest
    {
        public string Method { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public string Protocol { get; init; } = "RTSP/1.0";
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; init; } = Array.Empty<byte>();
    }

    public sealed class RtspResponse
    {
        public string Protocol { get; set; } = "RTSP/1.0";
        public int StatusCode { get; set; } = 200;
        public string ReasonPhrase { get; set; } = "OK";
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; set; } = Array.Empty<byte>();

        public async Task WriteToAsync(Stream stream, CancellationToken ct)
        {
            var sb = new StringBuilder();
            sb.Append($"{Protocol} {StatusCode} {ReasonPhrase}\r\n");
            if (!Headers.ContainsKey("Server"))
            {
                Headers["Server"] = "AirTunes/220.68";
            }
            if (Body.Length > 0 || Headers.ContainsKey("Content-Type"))
            {
                Headers["Content-Length"] = Body.Length.ToString();
            }
            foreach (var kv in Headers)
            {
                sb.Append($"{kv.Key}: {kv.Value}\r\n");
            }
            sb.Append("\r\n");

            var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
            if (Body.Length > 0)
            {
                await stream.WriteAsync(Body, ct).ConfigureAwait(false);
            }
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    public static class RtspParser
    {
        private static readonly byte[] HeaderTerminator = { (byte)'\r', (byte)'\n', (byte)'\r', (byte)'\n' };

        public static async Task<RtspRequest?> ReadRequestAsync(Stream stream, CancellationToken ct)
        {
            var headerBuf = new MemoryStream();
            var singleByte = new byte[1];
            int matchIdx = 0;

            while (true)
            {
                int read = await stream.ReadAsync(singleByte.AsMemory(0, 1), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                byte b = singleByte[0];
                headerBuf.WriteByte(b);

                if (headerBuf.Length > 65536)
                {
                    throw new InvalidDataException("RTSP header exceeded 64KB limit.");
                }

                if (b == HeaderTerminator[matchIdx])
                {
                    matchIdx++;
                    if (matchIdx == HeaderTerminator.Length)
                    {
                        break;
                    }
                }
                else
                {
                    matchIdx = (b == HeaderTerminator[0]) ? 1 : 0;
                }
            }

            var headerText = Encoding.ASCII.GetString(headerBuf.GetBuffer(), 0, (int)headerBuf.Length - 4);
            var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
            {
                return null;
            }

            var reqParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (reqParts.Length < 2)
            {
                return null;
            }

            var req = new RtspRequest
            {
                Method = reqParts[0].Trim().ToUpperInvariant(),
                Path = reqParts[1].Trim(),
                Protocol = reqParts.Length >= 3 ? reqParts[2].Trim() : "RTSP/1.0"
            };

            for (int i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    var key = line.Substring(0, colon).Trim();
                    var val = line.Substring(colon + 1).Trim();
                    req.Headers[key] = val;
                }
            }

            int contentLength = 0;
            if (req.Headers.TryGetValue("Content-Length", out var clStr))
            {
                int.TryParse(clStr, out contentLength);
            }

            byte[] body = Array.Empty<byte>();
            if (contentLength > 0)
            {
                if (contentLength > 16 * 1024 * 1024)
                {
                    throw new InvalidDataException("RTSP body too large.");
                }
                body = new byte[contentLength];
                await ReadExactlyAsync(stream, body, 0, contentLength, ct).ConfigureAwait(false);
            }

            return new RtspRequest
            {
                Method = req.Method,
                Path = req.Path,
                Protocol = req.Protocol,
                Body = body
            }.WithHeaders(req.Headers);
        }

        private static RtspRequest WithHeaders(this RtspRequest req, Dictionary<string, string> headers)
        {
            foreach (var kv in headers)
            {
                req.Headers[kv.Key] = kv.Value;
            }
            return req;
        }

        public static async Task ReadExactlyAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
        {
            int total = 0;
            while (total < count)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(offset + total, count - total), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    throw new EndOfStreamException("Remote peer closed connection unexpectedly.");
                }
                total += n;
            }
        }
    }
}
