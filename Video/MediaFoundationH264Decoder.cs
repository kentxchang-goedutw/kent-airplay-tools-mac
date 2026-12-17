using System;
using System.Runtime.InteropServices;

namespace TouShangLaiAirPlay.Video
{
    public sealed class DecodedVideoFrame
    {
        public byte[] BgraPixels { get; init; } = Array.Empty<byte>();
        public int Width { get; init; }
        public int Height { get; init; }
        public int Stride => Width * 4;
    }

    /// <summary>
    /// Zero-dependency hardware/software H.264 Annex-B decoder using Windows built-in
    /// Media Foundation CMSH264DecoderMFT. Outputs BGRA32 frames ready for WPF WriteableBitmap.
    /// </summary>
    public sealed class MediaFoundationH264Decoder : IDisposable
    {
        private static readonly object MfInitLock = new();
        private static bool _mfStarted;

        private static readonly Guid CLSID_CMSH264DecoderMFT = new("62CE7E72-4C71-4D20-B15D-452831A87D9D");
        private static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
        private static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
        private static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
        private static readonly Guid MF_MT_INTERLACE_MODE = new("E2724BB8-E676-4806-B4B2-A8D6EFB44CCD");
        private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");
        private static readonly Guid MF_MT_MINIMUM_DISPLAY_APERTURE = new("D7388766-18FE-48C6-A177-EE894867C8C4");
        private static readonly Guid MF_LOW_LATENCY = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

        private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");

        private const int S_OK = 0;
        private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
        private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
        private const int MF_E_NO_MORE_TYPES = unchecked((int)0xC00D36B9);
        private const int MFT_MESSAGE_COMMAND_FLUSH = 0x00000000;
        private const int MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
        private const int MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;
        private const int MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000004;

        private readonly object _decodeLock = new();
        private IMFTransform? _mft;
        private int _codedWidth = 1920;
        private int _codedHeight = 1080;
        private int _displayWidth = 1920;
        private int _displayHeight = 1080;
        private int _stride = 1920;
        private int _outputBufferSize;
        private long _timestampCounter;
        private bool _disposed;

        public MediaFoundationH264Decoder(int initialWidth = 1920, int initialHeight = 1080)
        {
            EnsureMfStarted();
            InitializeMft(initialWidth > 16 ? initialWidth : 1920, initialHeight > 16 ? initialHeight : 1080);
        }

        private static void EnsureMfStarted()
        {
            lock (MfInitLock)
            {
                if (!_mfStarted)
                {
                    int hr = MFStartup(0x00020070, 0);
                    Marshal.ThrowExceptionForHR(hr);
                    _mfStarted = true;
                }
            }
        }

        private void InitializeMft(int width, int height)
        {
            ReleaseMft();

            var mftType = Type.GetTypeFromCLSID(CLSID_CMSH264DecoderMFT)
                ?? throw new InvalidOperationException("無法載入 Windows Media Foundation H.264 解碼器。");
            _mft = (IMFTransform)(Activator.CreateInstance(mftType)
                ?? throw new InvalidOperationException("無法建立 CMSH264DecoderMFT 執行個體。"));

            try
            {
                if (_mft.GetAttributes(out var attrs) == S_OK && attrs != null)
                {
                    attrs.SetUINT32(MF_LOW_LATENCY, 1);
                    Marshal.ReleaseComObject(attrs);
                }
            }
            catch { }

            Marshal.ThrowExceptionForHR(MFCreateMediaType(out var inputType));
            try
            {
                Marshal.ThrowExceptionForHR(inputType.SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
                Marshal.ThrowExceptionForHR(inputType.SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264));
                Marshal.ThrowExceptionForHR(inputType.SetUINT32(MF_MT_INTERLACE_MODE, 2)); // Progressive
                ulong frameSize = ((ulong)(uint)Math.Max(16, width) << 32) | (uint)Math.Max(16, height);
                Marshal.ThrowExceptionForHR(inputType.SetUINT64(MF_MT_FRAME_SIZE, frameSize));
                Marshal.ThrowExceptionForHR(_mft.SetInputType(0, inputType, 0));
            }
            finally
            {
                Marshal.ReleaseComObject(inputType);
            }

            ConfigureNv12OutputType();

            _mft.ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
            _mft.ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
        }

        private void ConfigureNv12OutputType()
        {
            if (_mft == null) return;

            for (uint i = 0; ; i++)
            {
                int hr = _mft.GetOutputAvailableType(0, i, out var outType);
                if (hr == MF_E_NO_MORE_TYPES || hr < 0 || outType == null)
                    break;

                try
                {
                    if (outType.GetGUID(MF_MT_SUBTYPE, out var subtype) == S_OK && subtype == MFVideoFormat_NV12)
                    {
                        Marshal.ThrowExceptionForHR(_mft.SetOutputType(0, outType, 0));
                        UpdateOutputGeometry(outType);
                        return;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(outType);
                }
            }

            throw new InvalidOperationException("Media Foundation H.264 解碼器不支援 NV12 輸出格式。");
        }

        private void UpdateOutputGeometry(IMFMediaType outType)
        {
            if (outType.GetUINT64(MF_MT_FRAME_SIZE, out ulong frameSize) == S_OK)
            {
                _codedWidth = (int)(frameSize >> 32);
                _codedHeight = (int)(frameSize & 0xFFFFFFFF);
                _displayWidth = _codedWidth;
                _displayHeight = _codedHeight;
            }

            if (outType.GetUINT32(MF_MT_DEFAULT_STRIDE, out uint defaultStride) == S_OK && defaultStride > 0)
            {
                _stride = (int)defaultStride;
            }
            else
            {
                _stride = _codedWidth;
            }

            // Read display aperture (e.g., 1920x1080 inside 1920x1088 coded buffer)
            byte[] areaBuf = new byte[16];
            if (outType.GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, areaBuf, 16, out uint blobLen) == S_OK && blobLen >= 16)
            {
                int areaW = BitConverter.ToInt32(areaBuf, 8);
                int areaH = BitConverter.ToInt32(areaBuf, 12);
                if (areaW > 0 && areaW <= _codedWidth && areaH > 0 && areaH <= _codedHeight)
                {
                    _displayWidth = areaW;
                    _displayHeight = areaH;
                }
            }

            if (_mft != null && _mft.GetOutputStreamInfo(0, out var streamInfo) == S_OK)
            {
                _outputBufferSize = Math.Max(streamInfo.cbSize, _stride * _codedHeight * 3 / 2);
            }
            else
            {
                _outputBufferSize = _stride * _codedHeight * 3 / 2;
            }
        }

        public void Reset()
        {
            lock (_decodeLock)
            {
                if (_disposed || _mft == null) return;
                _mft.ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero);
            }
        }

        public DecodedVideoFrame? Decode(byte[] annexBData)
        {
            if (annexBData == null || annexBData.Length == 0) return null;

            lock (_decodeLock)
            {
                if (_disposed || _mft == null) return null;

                Marshal.ThrowExceptionForHR(MFCreateSample(out var inSample));
                Marshal.ThrowExceptionForHR(MFCreateMemoryBuffer(annexBData.Length, out var inBuffer));
                try
                {
                    Marshal.ThrowExceptionForHR(inBuffer.Lock(out IntPtr pData, out _, out _));
                    try
                    {
                        Marshal.Copy(annexBData, 0, pData, annexBData.Length);
                    }
                    finally
                    {
                        inBuffer.Unlock();
                    }
                    Marshal.ThrowExceptionForHR(inBuffer.SetCurrentLength(annexBData.Length));
                    Marshal.ThrowExceptionForHR(inSample.AddBuffer(inBuffer));
                    long ts = _timestampCounter++ * 333333L; // ~30fps ticks
                    inSample.SetSampleTime(ts);
                    inSample.SetSampleDuration(333333L);

                    int inputHr = _mft.ProcessInput(0, inSample, 0);
                    if (inputHr < 0)
                    {
                        // Try draining output first if MFT buffer is full
                        DrainOneOutput();
                        inputHr = _mft.ProcessInput(0, inSample, 0);
                        if (inputHr < 0) return null;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(inBuffer);
                    Marshal.ReleaseComObject(inSample);
                }

                // Pull the latest decoded frame (if multiple queued, keep freshest)
                DecodedVideoFrame? latest = null;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    var frame = DrainOneOutput();
                    if (frame != null)
                        latest = frame;
                    else
                        break;
                }
                return latest;
            }
        }

        private DecodedVideoFrame? DrainOneOutput()
        {
            if (_mft == null) return null;

            for (int retry = 0; retry < 2; retry++)
            {
                int bufSize = Math.Max(_outputBufferSize, _stride * _codedHeight * 3 / 2);
                Marshal.ThrowExceptionForHR(MFCreateSample(out var outSample));
                Marshal.ThrowExceptionForHR(MFCreateMemoryBuffer(bufSize, out var outBuffer));
                try
                {
                    Marshal.ThrowExceptionForHR(outSample.AddBuffer(outBuffer));

                    var outputData = new MFT_OUTPUT_DATA_BUFFER
                    {
                        dwStreamID = 0,
                        pSample = Marshal.GetIUnknownForObject(outSample),
                        dwStatus = 0,
                        pEvents = IntPtr.Zero
                    };

                    int hr;
                    try
                    {
                        hr = _mft.ProcessOutput(0, 1, ref outputData, out _);
                    }
                    finally
                    {
                        if (outputData.pSample != IntPtr.Zero) Marshal.Release(outputData.pSample);
                        if (outputData.pEvents != IntPtr.Zero) Marshal.Release(outputData.pEvents);
                    }

                    if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
                    {
                        ConfigureNv12OutputType();
                        continue;
                    }

                    if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT || hr < 0)
                    {
                        return null;
                    }

                    Marshal.ThrowExceptionForHR(outSample.ConvertToContiguousBuffer(out var contigBuf));
                    try
                    {
                        Marshal.ThrowExceptionForHR(contigBuf.Lock(out IntPtr pNv12, out _, out int curLen));
                        try
                        {
                            int minNeeded = _stride * _codedHeight + _stride * (_displayHeight / 2);
                            if (curLen < minNeeded || _displayWidth <= 0 || _displayHeight <= 0)
                                return null;

                            byte[] bgra = new byte[_displayWidth * _displayHeight * 4];
                            ConvertNv12ToBgra32(pNv12, _stride, _codedHeight, _displayWidth, _displayHeight, bgra);
                            return new DecodedVideoFrame
                            {
                                BgraPixels = bgra,
                                Width = _displayWidth,
                                Height = _displayHeight
                            };
                        }
                        finally
                        {
                            contigBuf.Unlock();
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(contigBuf);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(outBuffer);
                    Marshal.ReleaseComObject(outSample);
                }
            }
            return null;
        }

        private static unsafe void ConvertNv12ToBgra32(
            IntPtr nv12Ptr,
            int stride,
            int codedHeight,
            int width,
            int height,
            byte[] bgraOut)
        {
            byte* yPlane = (byte*)nv12Ptr;
            byte* uvPlane = yPlane + (stride * codedHeight);

            fixed (byte* dstBase = bgraOut)
            {
                for (int y = 0; y < height; y++)
                {
                    byte* yRow = yPlane + y * stride;
                    byte* uvRow = uvPlane + (y >> 1) * stride;
                    byte* dstRow = dstBase + y * width * 4;

                    for (int x = 0; x < width; x++)
                    {
                        int c = yRow[x] - 16;
                        if (c < 0) c = 0;
                        int uvIdx = x & ~1;
                        int d = uvRow[uvIdx] - 128;
                        int e = uvRow[uvIdx + 1] - 128;

                        int r = (298 * c + 409 * e + 128) >> 8;
                        int g = (298 * c - 100 * d - 208 * e + 128) >> 8;
                        int b = (298 * c + 516 * d + 128) >> 8;

                        int o = x * 4;
                        dstRow[o] = (byte)(b < 0 ? 0 : (b > 255 ? 255 : b));
                        dstRow[o + 1] = (byte)(g < 0 ? 0 : (g > 255 ? 255 : g));
                        dstRow[o + 2] = (byte)(r < 0 ? 0 : (r > 255 ? 255 : r));
                        dstRow[o + 3] = 255;
                    }
                }
            }
        }

        private void ReleaseMft()
        {
            if (_mft != null)
            {
                try { _mft.ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, IntPtr.Zero); } catch { }
                try { Marshal.ReleaseComObject(_mft); } catch { }
                _mft = null;
            }
        }

        public void Dispose()
        {
            lock (_decodeLock)
            {
                if (_disposed) return;
                _disposed = true;
                ReleaseMft();
            }
        }

        #region Media Foundation P/Invoke & COM Interop

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFStartup(int version, int dwFlags);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateSample(out IMFSample ppIMFSample);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMemoryBuffer(int cbMaxLength, out IMFMediaBuffer ppBuffer);

        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_INPUT_STREAM_INFO
        {
            public long hnsMaxLatency;
            public int dwFlags;
            public int cbSize;
            public int cbMaxLookahead;
            public int cbAlignment;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_OUTPUT_STREAM_INFO
        {
            public int dwFlags;
            public int cbSize;
            public int cbAlignment;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MFT_OUTPUT_DATA_BUFFER
        {
            public int dwStreamID;
            public IntPtr pSample;
            public int dwStatus;
            public IntPtr pEvents;
        }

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

        [ComImport, Guid("BF94C121-5B05-4E6F-8000-BA598961414D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFTransform
        {
            [PreserveSig] int GetStreamLimits(out int pdwInputMinimum, out int pdwInputMaximum, out int pdwOutputMinimum, out int pdwOutputMaximum);
            [PreserveSig] int GetStreamCount(out int pcInputStreams, out int pcOutputStreams);
            [PreserveSig] int GetStreamIDs(int dwInputIDArraySize, [Out] int[] pdwInputIDs, int dwOutputIDArraySize, [Out] int[] pdwOutputIDs);
            [PreserveSig] int GetInputStreamInfo(int dwInputStreamID, out MFT_INPUT_STREAM_INFO pStreamInfo);
            [PreserveSig] int GetOutputStreamInfo(int dwOutputStreamID, out MFT_OUTPUT_STREAM_INFO pStreamInfo);
            [PreserveSig] int GetAttributes(out IMFAttributes pAttributes);
            [PreserveSig] int GetInputStreamAttributes(int dwInputStreamID, out IMFAttributes pAttributes);
            [PreserveSig] int GetOutputStreamAttributes(int dwOutputStreamID, out IMFAttributes pAttributes);
            [PreserveSig] int DeleteInputStream(int dwStreamID);
            [PreserveSig] int AddInputStreams(int cStreams, [In] int[] adwStreamIDs);
            [PreserveSig] int GetInputAvailableType(int dwInputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
            [PreserveSig] int GetOutputAvailableType(int dwOutputStreamID, uint dwTypeIndex, out IMFMediaType ppType);
            [PreserveSig] int SetInputType(int dwInputStreamID, IMFMediaType pType, int dwFlags);
            [PreserveSig] int SetOutputType(int dwOutputStreamID, IMFMediaType pType, int dwFlags);
            [PreserveSig] int GetInputCurrentType(int dwInputStreamID, out IMFMediaType ppType);
            [PreserveSig] int GetOutputCurrentType(int dwOutputStreamID, out IMFMediaType ppType);
            [PreserveSig] int GetInputStatus(int dwInputStreamID, out int pdwFlags);
            [PreserveSig] int GetOutputStatus(out int pdwFlags);
            [PreserveSig] int SetOutputBounds(long hnsLowerBound, long hnsUpperBound);
            [PreserveSig] int ProcessEvent(int dwInputStreamID, IntPtr pEvent);
            [PreserveSig] int ProcessMessage(int eMessage, IntPtr ulParam);
            [PreserveSig] int ProcessInput(int dwInputStreamID, IMFSample pSample, int dwFlags);
            [PreserveSig] int ProcessOutput(int dwFlags, int cOutputBufferCount, ref MFT_OUTPUT_DATA_BUFFER pOutputSamples, out int pdwStatus);
        }

        #endregion
    }
}
