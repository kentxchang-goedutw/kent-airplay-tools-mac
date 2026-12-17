using System;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;

namespace AirPlay.Utils
{
    /// <summary>
    /// Exact byte-level AES-128-CTR stream cipher (big-endian 128-bit counter).
    /// Handles arbitrary non-16-byte-aligned AirPlay H.264 mirroring packets with zero buffering lag.
    /// </summary>
    public sealed class AesCtrStreamCipher : IStreamCipher
    {
        private readonly AesEngine _aes = new();
        private readonly byte[] _counter = new byte[16];
        private readonly byte[] _keystream = new byte[16];
        private int _keystreamPos = 16;

        public string AlgorithmName => "AES-128-CTR";

        public AesCtrStreamCipher(byte[] key16, byte[] iv16)
        {
            _aes.Init(true, new KeyParameter(key16, 0, 16));
            Buffer.BlockCopy(iv16, 0, _counter, 0, 16);
        }

        public void Init(bool forEncryption, ICipherParameters parameters) { }

        public byte ReturnByte(byte input)
        {
            if (_keystreamPos == 16)
            {
                NextKeystreamBlock();
            }
            return (byte)(input ^ _keystream[_keystreamPos++]);
        }

        public void ProcessBytes(byte[] input, int inOff, int length, byte[] output, int outOff)
        {
            for (int i = 0; i < length; i++)
            {
                if (_keystreamPos == 16)
                {
                    NextKeystreamBlock();
                }
                output[outOff + i] = (byte)(input[inOff + i] ^ _keystream[_keystreamPos++]);
            }
        }

        public void ProcessBytes(ReadOnlySpan<byte> input, Span<byte> output)
        {
            for (int i = 0; i < input.Length; i++)
            {
                if (_keystreamPos == 16)
                {
                    NextKeystreamBlock();
                }
                output[i] = (byte)(input[i] ^ _keystream[_keystreamPos++]);
            }
        }

        public void Reset()
        {
            _keystreamPos = 16;
        }

        private void NextKeystreamBlock()
        {
            _aes.ProcessBlock(_counter, 0, _keystream, 0);
            _keystreamPos = 0;
            // Big-endian 128-bit counter increment
            for (int i = 15; i >= 0; i--)
            {
                if (++_counter[i] != 0) break;
            }
        }
    }

    public static class Utilities
    {
        public static byte[] CopyOfRange(byte[] src, int start, int end)
        {
            int len = end - start;
            if (len < 0) len = 0;
            if (start + len > src.Length) len = src.Length - start;
            var dest = new byte[len];
            Array.Copy(src, start, dest, 0, len);
            return dest;
        }

        public static void Swap(byte[] arr, int idxA, int idxB)
        {
            for (int i = 0; i < 4; i++)
            {
                (arr[idxA + i], arr[idxB + i]) = (arr[idxB + i], arr[idxA + i]);
            }
        }

        public static byte[] Sha512(byte[] first, byte[] second)
        {
            using var sha = SHA512.Create();
            var combined = new byte[first.Length + second.Length];
            Buffer.BlockCopy(first, 0, combined, 0, first.Length);
            Buffer.BlockCopy(second, 0, combined, first.Length, second.Length);
            return sha.ComputeHash(combined);
        }

        public static IStreamCipher CreateAesCtrStreamCipher(byte[] key16, byte[] iv16)
        {
            return new AesCtrStreamCipher(key16, iv16);
        }

        public static IStreamCipher CreatePairVerifyCipher(byte[] sharedSecret)
        {
            var keyHash = Sha512(Encoding.UTF8.GetBytes("Pair-Verify-AES-Key"), sharedSecret);
            var ivHash = Sha512(Encoding.UTF8.GetBytes("Pair-Verify-AES-IV"), sharedSecret);

            var key = new byte[16];
            var iv = new byte[16];
            Buffer.BlockCopy(keyHash, 0, key, 0, 16);
            Buffer.BlockCopy(ivHash, 0, iv, 0, 16);

            return new AesCtrStreamCipher(key, iv);
        }
    }
}
