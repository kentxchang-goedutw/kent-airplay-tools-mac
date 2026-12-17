using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;

namespace TouShangLaiAirPlay.Recording
{
    public readonly struct CaptureRect
    {
        public int X { get; init; }
        public int Y { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
    }

    /// <summary>
    /// Rock-solid Windows Media Foundation MP4 recorder (H.264 NV12 Video + AAC Audio).
    /// Runs the ENTIRE IMFSinkWriter lifecycle (create, write video+audio, finalize, release)
    /// on a single dedicated MTA thread so WPF [STAThread] callers never hit COM marshaling errors.
    /// </summary>
    public sealed class Mp4ScreenRecorder : IDisposable
    {
        private static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
        private static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
        private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-FB0D-4D9E-BD0D-CBF6786C102E");
        private static readonly Guid MF_MT_INTERLACE_MODE = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
        private static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
        private static readonly Guid MF_MT_FRAME_RATE = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
        private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("C6376A1E-8D0A-4027-BE45-6D9A0AD39BB6");
        private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
        private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37E48BF5-645E-4C5B-89DE-ADA9E29B696A");
        private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5FAEEAE7-0290-4C31-9E8A-C534F68D9DBA");
        private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("F2DEB57F-40FA-4764-AA33-ED4F2D1FF669");
        private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1AAB75C8-CFEF-451C-AB95-AC034B8E1731");
        private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322DE230-9EEB-43BD-AB7A-FF412251541D");
        private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("A634A91C-822B-41B9-A494-4DE4643612B0");

        private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFAudioFormat_AAC = new("00001610-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");

        private readonly bool _recordAudio;
        private readonly int _fps;
        private readonly int _srcWidth;
        private readonly int _srcHeight;
        private readonly int _width;
        private readonly int _height;
        private readonly string _outputPath;
        private readonly Action<string>? _log;
        private readonly CaptureRect _captureRect;

        private WasapiLoopbackCapture? _loopback;
        private BufferedWaveProvider? _audioRing;
        private int _audioSampleRate = 48000;
        private const int AudioChannels = 2;

        private Thread? _workerThread;
        private readonly ManualResetEventSlim _stopEvent = new(false);
        private readonly ManualResetEventSlim _startedEvent = new(false);
        private Exception? _startException;

        private readonly Stopwatch _clock = new();
        private long _videoFramesWritten;
        private long _audioSamplesWritten;
        private volatile bool _isRecording;
        private int _disposed;

        public string OutputPath => _outputPath;
        public bool IsRecording => _isRecording;
        public TimeSpan Elapsed => _clock.Elapsed;
        public long VideoFramesWritten => _videoFramesWritten;
        public string? LastError { get; private set; }

        public Mp4ScreenRecorder(string outputPath, CaptureRect initialRect, bool recordAudio = true, int fps = 25, Action<string>? log = null)
        {
            _outputPath = outputPath;
            _captureRect = initialRect;
            _recordAudio = recordAudio;
            _fps = Math.Clamp(fps, 10, 30);
            _log = log;

            _srcWidth = Math.Max(64, initialRect.Width);
            _srcHeight = Math.Max(64, initialRect.Height);

            int outW = _srcWidth;
            int outH = _srcHeight;
            if (outW > 1920 || outH > 1080)
            {
                double scale = Math.Min(1920.0 / outW, 1080.0 / outH);
                outW = (int)Math.Floor(outW * scale);
                outH = (int)Math.Floor(outH * scale);
            }
            _width = Math.Max(64, outW & ~1);
            _height = Math.Max(64, outH & ~1);
        }

        public void Start()
        {
            if (_isRecording) return;

            Directory.CreateDirectory(Path.GetDirectoryName(_outputPath)!);
            _stopEvent.Reset();
            _startedEvent.Reset();
            _startException = null;
            LastError = null;
            _videoFramesWritten = 0;
            _audioSamplesWritten = 0;

            _workerThread = new Thread(WorkerMain)
            {
                IsBackground = true,
                Name = "Mp4ScreenRecorder-MTA"
            };
            _workerThread.SetApartmentState(ApartmentState.MTA);
            _workerThread.Start();

            _startedEvent.Wait(5000);
            if (_startException != null)
            {
                throw _startException;
            }
        }

        private void WorkerMain()
        {
            IMFSinkWriter? writer = null;
            int videoStreamIndex = -1;
            int audioStreamIndex = -1;

            try
            {
                Marshal.ThrowExceptionForHR(MFStartup(0x00020070, 0));

                if (_recordAudio)
                {
                    try
                    {
                        _loopback = new WasapiLoopbackCapture();
                        int srcRate = _loopback.WaveFormat.SampleRate;
                        _audioSampleRate = (srcRate == 44100 || srcRate == 48000) ? srcRate : 48000;
                        _audioRing = new BufferedWaveProvider(new WaveFormat(_audioSampleRate, 16, AudioChannels))
                        {
                            BufferDuration = TimeSpan.FromSeconds(2),
                            DiscardOnBufferOverflow = true,
                            ReadFully = true
                        };
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[錄影] WASAPI 音訊初始化略過: {ex.Message}");
                        _loopback?.Dispose();
                        _loopback = null;
                        _audioRing = null;
                    }
                }

                Marshal.ThrowExceptionForHR(MFCreateAttributes(out var attrs, 1));
                try
                {
                    attrs.SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 0);
                    Marshal.ThrowExceptionForHR(MFCreateSinkWriterFromURL(_outputPath, IntPtr.Zero, attrs, out writer));
                }
                finally
                {
                    Marshal.ReleaseComObject(attrs);
                }

                videoStreamIndex = ConfigureVideoStream(writer!);

                if (_loopback != null && _audioRing != null)
                {
                    try
                    {
                        audioStreamIndex = ConfigureAudioStream(writer!);
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[錄影] AAC 音訊軌略過: {ex.Message}");
                        audioStreamIndex = -1;
                        _loopback.Dispose();
                        _loopback = null;
                        _audioRing = null;
                    }
                }

                Marshal.ThrowExceptionForHR(writer!.BeginWriting());
                _log?.Invoke($"[錄影] 開始錄製 MP4: src={_srcWidth}x{_srcHeight} -> enc={_width}x{_height}@{_fps}fps, audio={audioStreamIndex >= 0} ({_audioSampleRate}Hz)");

                _clock.Restart();
                _isRecording = true;

                if (_loopback != null)
                {
                    _loopback.DataAvailable += Loopback_DataAvailable;
                    _loopback.StartRecording();
                }

                _startedEvent.Set();

                // Main capture + encode loop (all on this same MTA thread!)
                RunCaptureLoop(writer, videoStreamIndex, audioStreamIndex);
            }
            catch (Exception ex)
            {
                if (!_isRecording)
                {
                    _startException = ex;
                    _startedEvent.Set();
                }
                LastError = ex.Message;
                _log?.Invoke($"[錄影例外] {ex}");
            }
            finally
            {
                _isRecording = false;
                _clock.Stop();

                if (_loopback != null)
                {
                    try
                    {
                        _loopback.DataAvailable -= Loopback_DataAvailable;
                        _loopback.StopRecording();
                        _loopback.Dispose();
                    }
                    catch { }
                    _loopback = null;
                }

                if (writer != null)
                {
                    try
                    {
                        int hr = writer.FinalizeWriter();
                        if (hr < 0)
                        {
                            LastError = $"Finalize 失敗: 0x{hr:X8} (frames={_videoFramesWritten})";
                            _log?.Invoke($"[錄影錯誤] {LastError}");
                        }
                        else
                        {
                            _log?.Invoke($"[錄影] 完成封裝 ({_videoFramesWritten} 幀) -> {_outputPath}");
                        }
                    }
                    catch (Exception ex)
                    {
                        LastError = ex.Message;
                        _log?.Invoke($"[錄影 Finalize 例外] {ex.Message}");
                    }
                    try { Marshal.ReleaseComObject(writer); } catch { }
                }

                _startedEvent.Set();
            }
        }

        private int ConfigureVideoStream(IMFSinkWriter writer)
        {
            uint bitrate = (uint)Math.Clamp((long)_width * _height * 4L, 1_500_000L, 8_000_000L);
            int streamIdx;

            Marshal.ThrowExceptionForHR(MFCreateMediaType(out var outType));
            try
            {
                Marshal.ThrowExceptionForHR(outType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
                Marshal.ThrowExceptionForHR(outType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264));
                Marshal.ThrowExceptionForHR(outType.SetUINT32(MF_MT_AVG_BITRATE, bitrate));
                Marshal.ThrowExceptionForHR(outType.SetUINT32(MF_MT_INTERLACE_MODE, 2));
                Marshal.ThrowExceptionForHR(outType.SetUINT64(MF_MT_FRAME_SIZE, ((ulong)(uint)_width << 32) | (uint)_height));
                Marshal.ThrowExceptionForHR(outType.SetUINT64(MF_MT_FRAME_RATE, ((ulong)(uint)_fps << 32) | 1u));
                Marshal.ThrowExceptionForHR(outType.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1u));
                Marshal.ThrowExceptionForHR(writer.AddStream(outType, out streamIdx));
            }
            finally
            {
                Marshal.ReleaseComObject(outType);
            }

            Marshal.ThrowExceptionForHR(MFCreateMediaType(out var inType));
            try
            {
                Marshal.ThrowExceptionForHR(inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
                Marshal.ThrowExceptionForHR(inType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12));
                Marshal.ThrowExceptionForHR(inType.SetUINT32(MF_MT_INTERLACE_MODE, 2));
                Marshal.ThrowExceptionForHR(inType.SetUINT32(MF_MT_DEFAULT_STRIDE, (uint)_width));
                Marshal.ThrowExceptionForHR(inType.SetUINT64(MF_MT_FRAME_SIZE, ((ulong)(uint)_width << 32) | (uint)_height));
                Marshal.ThrowExceptionForHR(inType.SetUINT64(MF_MT_FRAME_RATE, ((ulong)(uint)_fps << 32) | 1u));
                Marshal.ThrowExceptionForHR(inType.SetUINT64(MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1u));
                Marshal.ThrowExceptionForHR(writer.SetInputMediaType(streamIdx, inType, null));
            }
            finally
            {
                Marshal.ReleaseComObject(inType);
            }

            return streamIdx;
        }

        private int ConfigureAudioStream(IMFSinkWriter writer)
        {
            int streamIdx;
            Marshal.ThrowExceptionForHR(MFCreateMediaType(out var outType));
            try
            {
                Marshal.ThrowExceptionForHR(outType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio));
                Marshal.ThrowExceptionForHR(outType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC));
                Marshal.ThrowExceptionForHR(outType.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16));
                Marshal.ThrowExceptionForHR(outType.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)_audioSampleRate));
                Marshal.ThrowExceptionForHR(outType.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, AudioChannels));
                Marshal.ThrowExceptionForHR(outType.SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 24000));
                Marshal.ThrowExceptionForHR(writer.AddStream(outType, out streamIdx));
            }
            finally
            {
                Marshal.ReleaseComObject(outType);
            }

            Marshal.ThrowExceptionForHR(MFCreateMediaType(out var inType));
            try
            {
                int blockAlign = AudioChannels * 2;
                Marshal.ThrowExceptionForHR(inType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio));
                Marshal.ThrowExceptionForHR(inType.SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM));
                Marshal.ThrowExceptionForHR(inType.SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16));
                Marshal.ThrowExceptionForHR(inType.SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)_audioSampleRate));
                Marshal.ThrowExceptionForHR(inType.SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, AudioChannels));
                Marshal.ThrowExceptionForHR(inType.SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, (uint)blockAlign));
                Marshal.ThrowExceptionForHR(inType.SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)(_audioSampleRate * blockAlign)));
                Marshal.ThrowExceptionForHR(writer.SetInputMediaType(streamIdx, inType, null));
            }
            finally
            {
                Marshal.ReleaseComObject(inType);
            }

            return streamIdx;
        }

        private void RunCaptureLoop(IMFSinkWriter writer, int videoStreamIndex, int audioStreamIndex)
        {
            long frameDuration100Ns = 10_000_000L / _fps;
            int nv12Size = _width * _height * 3 / 2;
            byte[] nv12Buf = new byte[nv12Size];

            int audioSamplesPerTick = _audioSampleRate / _fps;
            byte[] audioChunk = new byte[audioSamplesPerTick * AudioChannels * 2];

            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = _width,
                    biHeight = -_height, // top-down BGRA32 DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            IntPtr hBitmap = CreateDIBSection(memDc, ref bmi, 0, out IntPtr pBgraBits, IntPtr.Zero, 0);
            IntPtr oldObj = SelectObject(memDc, hBitmap);

            try
            {
                while (!_stopEvent.IsSet)
                {
                    long targetMs = _videoFramesWritten * 1000L / _fps;
                    long nowMs = _clock.ElapsedMilliseconds;
                    int sleepMs = (int)(targetMs - nowMs);
                    if (sleepMs > 1)
                    {
                        if (_stopEvent.Wait(Math.Min(sleepMs, 25)))
                            break;
                        continue;
                    }

                    if (_srcWidth == _width && _srcHeight == _height)
                    {
                        BitBlt(memDc, 0, 0, _width, _height, screenDc, _captureRect.X, _captureRect.Y, SRCCOPY);
                    }
                    else
                    {
                        SetStretchBltMode(memDc, HALFTONE);
                        StretchBlt(memDc, 0, 0, _width, _height, screenDc, _captureRect.X, _captureRect.Y, _srcWidth, _srcHeight, SRCCOPY);
                    }

                    ConvertBgra32ToNv12(pBgraBits, _width, _height, nv12Buf);

                    long videoTs = _videoFramesWritten * frameDuration100Ns;
                    WriteSample(writer, videoStreamIndex, nv12Buf, videoTs, frameDuration100Ns);
                    _videoFramesWritten++;

                    if (audioStreamIndex >= 0 && _audioRing != null)
                    {
                        _audioRing.Read(audioChunk, 0, audioChunk.Length);
                        long audioTs = _audioSamplesWritten * 10_000_000L / _audioSampleRate;
                        long audioDur = audioSamplesPerTick * 10_000_000L / _audioSampleRate;
                        WriteSample(writer, audioStreamIndex, audioChunk, audioTs, audioDur);
                        _audioSamplesWritten += audioSamplesPerTick;
                    }
                }
            }
            finally
            {
                SelectObject(memDc, oldObj);
                DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private void WriteSample(IMFSinkWriter writer, int streamIndex, byte[] data, long sampleTime100Ns, long duration100Ns)
        {
            if (MFCreateMemoryBuffer(data.Length, out var buf) != 0) return;
            if (MFCreateSample(out var sample) != 0)
            {
                Marshal.ReleaseComObject(buf);
                return;
            }
            try
            {
                if (buf.Lock(out IntPtr pDst, out _, out _) == 0)
                {
                    try
                    {
                        Marshal.Copy(data, 0, pDst, data.Length);
                    }
                    finally
                    {
                        buf.Unlock();
                    }
                    buf.SetCurrentLength(data.Length);
                    sample.AddBuffer(buf);
                    sample.SetSampleTime(sampleTime100Ns);
                    sample.SetSampleDuration(duration100Ns);
                    int hr = writer.WriteSample(streamIndex, sample);
                    if (hr < 0 && LastError == null)
                    {
                        LastError = $"WriteSample(stream={streamIndex}) 失敗: 0x{hr:X8}";
                        _log?.Invoke($"[錄影錯誤] {LastError}");
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(buf);
                Marshal.ReleaseComObject(sample);
            }
        }

        private static unsafe void ConvertBgra32ToNv12(IntPtr bgraPtr, int width, int height, byte[] nv12Out)
        {
            byte* src = (byte*)bgraPtr;
            int yPlaneSize = width * height;
            fixed (byte* dst = nv12Out)
            {
                byte* yPlane = dst;
                byte* uvPlane = dst + yPlaneSize;

                for (int y = 0; y < height; y++)
                {
                    byte* srcRow = src + y * width * 4;
                    byte* yRow = yPlane + y * width;
                    bool isEvenRow = (y & 1) == 0;
                    byte* uvRow = isEvenRow ? (uvPlane + (y >> 1) * width) : null;

                    for (int x = 0; x < width; x++)
                    {
                        int o = x * 4;
                        int b = srcRow[o];
                        int g = srcRow[o + 1];
                        int r = srcRow[o + 2];

                        int yVal = ((66 * r + 129 * g + 25 * b + 128) >> 8) + 16;
                        yRow[x] = (byte)(yVal < 16 ? 16 : (yVal > 235 ? 235 : yVal));

                        if (isEvenRow && (x & 1) == 0)
                        {
                            int uVal = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
                            int vVal = ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128;
                            uvRow![x] = (byte)(uVal < 16 ? 16 : (uVal > 240 ? 240 : uVal));
                            uvRow[x + 1] = (byte)(vVal < 16 ? 16 : (vVal > 240 ? 240 : vVal));
                        }
                    }
                }
            }
        }

        private void Loopback_DataAvailable(object? sender, WaveInEventArgs e)
        {
            if (!_isRecording || _audioRing == null || e.BytesRecorded <= 0 || _loopback == null)
                return;

            var wf = _loopback.WaveFormat;
            int srcChannels = wf.Channels;

            if (wf.Encoding == WaveFormatEncoding.IeeeFloat && wf.BitsPerSample == 32)
            {
                int frames = e.BytesRecorded / (4 * srcChannels);
                if (frames <= 0) return;
                byte[] pcm16 = new byte[frames * AudioChannels * 2];
                int outPos = 0;
                for (int f = 0; f < frames; f++)
                {
                    for (int ch = 0; ch < AudioChannels; ch++)
                    {
                        int srcIdx = (f * srcChannels + Math.Min(ch, srcChannels - 1)) * 4;
                        float val = Math.Clamp(BitConverter.ToSingle(e.Buffer, srcIdx), -1f, 1f);
                        short s = (short)(val * 32767f);
                        pcm16[outPos++] = (byte)(s & 0xFF);
                        pcm16[outPos++] = (byte)((s >> 8) & 0xFF);
                    }
                }
                _audioRing.AddSamples(pcm16, 0, pcm16.Length);
            }
            else if (wf.BitsPerSample == 16)
            {
                _audioRing.AddSamples(e.Buffer, 0, e.BytesRecorded);
            }
        }

        public void Stop()
        {
            _stopEvent.Set();
            try { _workerThread?.Join(5000); } catch { }
            _workerThread = null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Stop();
            try { _stopEvent.Dispose(); } catch { }
            try { _startedEvent.Dispose(); } catch { }
        }

        #region GDI32 / User32 / Media Foundation Interop

        private const int SRCCOPY = 0x00CC0020;
        private const int HALFTONE = 4;

        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h, IntPtr hdcSrc, int xSrc, int ySrc, int rop);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest, IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, [In] ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFStartup(int version, int dwFlags);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateSample(out IMFSample ppIMFSample);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMemoryBuffer(int cbMaxLength, out IMFMediaBuffer ppBuffer);

        [DllImport("mfreadwrite.dll", ExactSpelling = true)]
        private static extern int MFCreateSinkWriterFromURL(
            [MarshalAs(UnmanagedType.LPWStr)] string pwszOutputURL,
            IntPtr pByteStream,
            IMFAttributes? pAttributes,
            out IMFSinkWriter ppSinkWriter);

        [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFAttributes
        {
            [PreserveSig] int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
            [PreserveSig] int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
            [PreserveSig] int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr Value, out bool pbResult);
            [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
            [PreserveSig] int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
            [PreserveSig] int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
            [PreserveSig] int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
            [PreserveSig] int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
            [PreserveSig] int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
            [PreserveSig] int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
            [PreserveSig] int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr Value);
            [PreserveSig] int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
            [PreserveSig] int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
            [PreserveSig] int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
            [PreserveSig] int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
            [PreserveSig] int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] int SetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize);
            [PreserveSig] int SetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint pcItems);
            [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        }

        [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaType : IMFAttributes
        {
            [PreserveSig] new int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
            [PreserveSig] new int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
            [PreserveSig] new int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr Value, out bool pbResult);
            [PreserveSig] new int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
            [PreserveSig] new int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
            [PreserveSig] new int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
            [PreserveSig] new int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
            [PreserveSig] new int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
            [PreserveSig] new int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
            [PreserveSig] new int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] new int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] new int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] new int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] new int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] new int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
            [PreserveSig] new int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr Value);
            [PreserveSig] new int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
            [PreserveSig] new int DeleteAllItems();
            [PreserveSig] new int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
            [PreserveSig] new int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
            [PreserveSig] new int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
            [PreserveSig] new int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
            [PreserveSig] new int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] new int SetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize);
            [PreserveSig] new int SetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] new int LockStore();
            [PreserveSig] new int UnlockStore();
            [PreserveSig] new int GetCount(out uint pcItems);
            [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

            [PreserveSig] int GetMajorType(out Guid pguidMajorType);
            [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
            [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
            [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
            [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
        }

        [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out int pcbCurrentLength);
            [PreserveSig] int SetCurrentLength(int cbCurrentLength);
            [PreserveSig] int GetMaxLength(out int pcbMaxLength);
        }

        [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSample : IMFAttributes
        {
            [PreserveSig] new int GetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr pValue);
            [PreserveSig] new int GetItemType([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out int pType);
            [PreserveSig] new int CompareItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr Value, out bool pbResult);
            [PreserveSig] new int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
            [PreserveSig] new int GetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint punValue);
            [PreserveSig] new int GetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out ulong punValue);
            [PreserveSig] new int GetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out double pfValue);
            [PreserveSig] new int GetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out Guid pguidValue);
            [PreserveSig] new int GetStringLength([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcchLength);
            [PreserveSig] new int GetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
            [PreserveSig] new int GetAllocatedString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
            [PreserveSig] new int GetBlobSize([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out uint pcbBlobSize);
            [PreserveSig] new int GetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
            [PreserveSig] new int GetAllocatedBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
            [PreserveSig] new int GetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
            [PreserveSig] new int SetItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, IntPtr Value);
            [PreserveSig] new int DeleteItem([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey);
            [PreserveSig] new int DeleteAllItems();
            [PreserveSig] new int SetUINT32([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, uint unValue);
            [PreserveSig] new int SetUINT64([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, ulong unValue);
            [PreserveSig] new int SetDouble([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, double fValue);
            [PreserveSig] new int SetGUID([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidValue);
            [PreserveSig] new int SetString([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPWStr)] string wszValue);
            [PreserveSig] new int SetBlob([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize);
            [PreserveSig] new int SetUnknown([In, MarshalAs(UnmanagedType.LPStruct)] Guid guidKey, [In, MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
            [PreserveSig] new int LockStore();
            [PreserveSig] new int UnlockStore();
            [PreserveSig] new int GetCount(out uint pcItems);
            [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
            [PreserveSig] new int CopyAllItems(IMFAttributes pDest);

            [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
            [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
            [PreserveSig] int GetSampleTime(out long phnsSampleTime);
            [PreserveSig] int SetSampleTime(long hnsSampleTime);
            [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
            [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
            [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
            [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
            [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
            [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
            [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
            [PreserveSig] int RemoveAllBuffers();
            [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
            [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
        }

        [ComImport, Guid("3137F1CD-FE5E-4805-A5D8-FB477448CB3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSinkWriter
        {
            [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out int pdwStreamIndex);
            [PreserveSig] int SetInputMediaType(int dwStreamIndex, IMFMediaType pInputMediaType, IMFAttributes? pEncodingParameters);
            [PreserveSig] int BeginWriting();
            [PreserveSig] int WriteSample(int dwStreamIndex, IMFSample pSample);
            [PreserveSig] int SendStreamTick(int dwStreamIndex, long llTimestamp);
            [PreserveSig] int PlaceMarker(int dwStreamIndex, IntPtr pvContext);
            [PreserveSig] int NotifyEndOfSegment(int dwStreamIndex);
            [PreserveSig] int Flush(int dwStreamIndex);
            [PreserveSig] int FinalizeWriter();
            [PreserveSig] int GetServiceForStream(int dwStreamIndex, [In, MarshalAs(UnmanagedType.LPStruct)] Guid guidService, [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppvObject);
            [PreserveSig] int GetStatistics(int dwStreamIndex, IntPtr pStats);
        }

        #endregion
    }
}
