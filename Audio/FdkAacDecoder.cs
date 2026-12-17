using System;
using System.Runtime.InteropServices;

namespace TouShangLaiAirPlay.Audio
{
    public enum AirPlayAudioCodec
    {
        AacEld = 0x1000000,
        AacLc = 0x400000,
        Alac = 0x40000,
        Pcm = 0
    }

    /// <summary>
    /// Native FDK-AAC decoder wrapper (libAACdec.dll from NuGet fdk-aac 2.0.3).
    /// Reads exact decoded frameSize & numChannels from CStreamInfo for glitch-free PCM output.
    /// </summary>
    public sealed unsafe class FdkAacDecoder : IDisposable
    {
        private const int TT_MP4_RAW = 0;
        private const int AAC_DEC_OK = 0;

        // AirPlay AAC-ELD: AOT 39, 44100Hz (index 4), 2ch, 480 samples/frame
        private static readonly byte[] AacEldConfig = { 0xF8, 0xE8, 0x50, 0x00 };
        // AirPlay AAC-LC: AOT 2, 44100Hz (index 4), 2ch, 1024 samples/frame
        private static readonly byte[] AacLcConfig = { 0x12, 0x10 };

        private IntPtr _decoder;
        private readonly short[] _pcmShortBuf = new short[4096 * 2];
        private readonly int _defaultSamplesPerFrame;
        private bool _disposed;

        public int PcmBytesPerFrame => _defaultSamplesPerFrame * 2;

        public FdkAacDecoder(AirPlayAudioCodec codec)
        {
            _decoder = aacDecoder_Open(TT_MP4_RAW, 1);
            if (_decoder == IntPtr.Zero)
            {
                throw new InvalidOperationException("無法初始化 FDK-AAC 解碼器 (libAACdec.dll)。");
            }

            byte[] asc = codec == AirPlayAudioCodec.AacLc ? AacLcConfig : AacEldConfig;
            _defaultSamplesPerFrame = codec == AirPlayAudioCodec.AacLc ? 1024 * 2 : 480 * 2;

            fixed (byte* pAsc = asc)
            {
                byte*[] confPtrs = { pAsc };
                uint confLen = (uint)asc.Length;
                int err = aacDecoder_ConfigRaw(_decoder, confPtrs, &confLen);
                if (err != AAC_DEC_OK)
                {
                    aacDecoder_Close(_decoder);
                    _decoder = IntPtr.Zero;
                    throw new InvalidOperationException($"FDK-AAC ConfigRaw 失敗 (錯誤碼 0x{err:X})。");
                }
            }
        }

        public byte[]? DecodeFrame(byte[] rawAacFrame)
        {
            if (_disposed || _decoder == IntPtr.Zero || rawAacFrame.Length == 0)
                return null;

            fixed (byte* pIn = rawAacFrame)
            {
                byte*[] inPtrs = { pIn };
                uint bufSize = (uint)rawAacFrame.Length;
                uint bytesValid = bufSize;

                int fillErr = aacDecoder_Fill(_decoder, inPtrs, &bufSize, &bytesValid);
                if (fillErr != AAC_DEC_OK)
                {
                    return null;
                }
            }

            fixed (short* pOut = _pcmShortBuf)
            {
                int decErr = aacDecoder_DecodeFrame(_decoder, pOut, _pcmShortBuf.Length, 0);
                if (decErr != AAC_DEC_OK)
                {
                    return null;
                }
            }

            int totalSamples = _defaultSamplesPerFrame;
            CStreamInfo* info = aacDecoder_GetStreamInfo(_decoder);
            if (info != null && info->frameSize > 0 && info->numChannels > 0)
            {
                int actual = info->frameSize * info->numChannels;
                if (actual > 0 && actual <= _pcmShortBuf.Length)
                {
                    totalSamples = actual;
                }
            }

            byte[] pcmBytes = new byte[totalSamples * 2];
            Buffer.BlockCopy(_pcmShortBuf, 0, pcmBytes, 0, pcmBytes.Length);
            return pcmBytes;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_decoder != IntPtr.Zero)
            {
                try { aacDecoder_Close(_decoder); } catch { }
                _decoder = IntPtr.Zero;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CStreamInfo
        {
            public int sampleRate;
            public int frameSize;
            public int numChannels;
        }

        [DllImport("libAACdec.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr aacDecoder_Open(int transportFmt, uint nrOfLayers);

        [DllImport("libAACdec.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int aacDecoder_ConfigRaw(IntPtr self, byte*[] conf, uint* length);

        [DllImport("libAACdec.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int aacDecoder_Fill(IntPtr self, byte*[] pBuffer, uint* bufferSize, uint* bytesValid);

        [DllImport("libAACdec.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int aacDecoder_DecodeFrame(IntPtr self, short* pTimeData, int timeDataSize, uint flags);

        [DllImport("libAACdec.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern CStreamInfo* aacDecoder_GetStreamInfo(IntPtr self);

        [DllImport("libAACdec.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void aacDecoder_Close(IntPtr self);
    }
}
