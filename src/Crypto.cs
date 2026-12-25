using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace BasaltTray
{
    /// <summary>
    /// 提供符合 RFC 7693 的无密钥 BLAKE2b-512 摘要计算，用于校验 Minisign 预哈希签名。
    /// </summary>
    internal static class Blake2b
    {
        private static readonly ulong[] Iv = {
            0x6a09e667f3bcc908UL, 0xbb67ae8584caa73bUL, 0x3c6ef372fe94f82bUL, 0xa54ff53a5f1d36f1UL,
            0x510e527fade682d1UL, 0x9b05688c2b3e6c1fUL, 0x1f83d9abfb41bd6bUL, 0x5be0cd19137e2179UL
        };

        private static readonly byte[,] Sigma = {
            { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
            { 14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3 },
            { 11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4 },
            { 7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8 },
            { 9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13 },
            { 2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9 },
            { 12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11 },
            { 13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10 },
            { 6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5 },
            { 10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0 },
            { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
            { 14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3 }
        };

        private static ulong RotateRight(ulong value, int bits)
        {
            return (value >> bits) | (value << (64 - bits));
        }

        private static ulong ReadUInt64LE(byte[] buffer, int offset)
        {
            return (ulong)buffer[offset]
                | ((ulong)buffer[offset + 1] << 8)
                | ((ulong)buffer[offset + 2] << 16)
                | ((ulong)buffer[offset + 3] << 24)
                | ((ulong)buffer[offset + 4] << 32)
                | ((ulong)buffer[offset + 5] << 40)
                | ((ulong)buffer[offset + 6] << 48)
                | ((ulong)buffer[offset + 7] << 56);
        }

        private static void WriteUInt64LE(ulong value, byte[] target, int offset)
        {
            for (int i = 0; i < 8; i++)
                target[offset + i] = (byte)(value >> (8 * i));
        }

        private static void Mix(ulong[] v, int a, int b, int c, int d, ulong x, ulong y)
        {
            v[a] = unchecked(v[a] + v[b] + x);
            v[d] = RotateRight(v[d] ^ v[a], 32);
            v[c] = unchecked(v[c] + v[d]);
            v[b] = RotateRight(v[b] ^ v[c], 24);
            v[a] = unchecked(v[a] + v[b] + y);
            v[d] = RotateRight(v[d] ^ v[a], 16);
            v[c] = unchecked(v[c] + v[d]);
            v[b] = RotateRight(v[b] ^ v[c], 63);
        }

        private static void Compress(ulong[] h, byte[] block, ulong totalLow, ulong totalHigh, bool isLast)
        {
            var m = new ulong[16];
            for (int i = 0; i < 16; i++) m[i] = ReadUInt64LE(block, i * 8);
            var v = new ulong[16];
            for (int i = 0; i < 8; i++)
            {
                v[i] = h[i];
                v[i + 8] = Iv[i];
            }
            v[12] ^= totalLow;
            v[13] ^= totalHigh;
            if (isLast) v[14] = ~v[14];
            for (int r = 0; r < 12; r++)
            {
                Mix(v, 0, 4, 8, 12, m[Sigma[r, 0]], m[Sigma[r, 1]]);
                Mix(v, 1, 5, 9, 13, m[Sigma[r, 2]], m[Sigma[r, 3]]);
                Mix(v, 2, 6, 10, 14, m[Sigma[r, 4]], m[Sigma[r, 5]]);
                Mix(v, 3, 7, 11, 15, m[Sigma[r, 6]], m[Sigma[r, 7]]);
                Mix(v, 0, 5, 10, 15, m[Sigma[r, 8]], m[Sigma[r, 9]]);
                Mix(v, 1, 6, 11, 12, m[Sigma[r, 10]], m[Sigma[r, 11]]);
                Mix(v, 2, 7, 8, 13, m[Sigma[r, 12]], m[Sigma[r, 13]]);
                Mix(v, 3, 4, 9, 14, m[Sigma[r, 14]], m[Sigma[r, 15]]);
            }
            for (int i = 0; i < 8; i++) h[i] ^= v[i] ^ v[i + 8];
        }

        /// <summary>
        /// 计算给定字节数组的 64 字节 BLAKE2b-512 摘要。
        /// </summary>
        internal static byte[] Hash512(byte[] data)
        {
            if (data == null) throw new ArgumentNullException("data");
            var h = (ulong[])Iv.Clone();
            h[0] ^= 0x01010040UL;
            var block = new byte[128];
            if (data.Length == 0)
            {
                Compress(h, block, 0UL, 0UL, true);
            }
            else
            {
                int offset = 0;
                ulong total = 0;
                while (data.Length - offset > 128)
                {
                    Buffer.BlockCopy(data, offset, block, 0, 128);
                    total += 128UL;
                    Compress(h, block, total, 0UL, false);
                    offset += 128;
                }
                int remaining = data.Length - offset;
                Array.Clear(block, 0, 128);
                Buffer.BlockCopy(data, offset, block, 0, remaining);
                total += (ulong)remaining;
                Compress(h, block, total, 0UL, true);
            }
            var output = new byte[64];
            for (int i = 0; i < 8; i++) WriteUInt64LE(h[i], output, i * 8);
            return output;
        }
    }

    /// <summary>
    /// 提供符合 RFC 8032 §5.1.7 严格规范检查的 Ed25519 签名验证。
    /// </summary>
    internal static class Ed25519
    {
        private static readonly BigInteger P = (BigInteger.One << 255) - new BigInteger(19);
        private static readonly BigInteger L = (BigInteger.One << 252) +
            BigInteger.Parse("27742317777372353535851937790883648493", CultureInfo.InvariantCulture);
        private static readonly BigInteger D = Mod(new BigInteger(-121665) * Inv(new BigInteger(121666)), P);
        private static readonly BigInteger SqrtM1 = BigInteger.ModPow(new BigInteger(2), (P - BigInteger.One) / new BigInteger(4), P);
        private static readonly Point BasePoint = CreateBasePoint();
        private static readonly Point Neutral = new Point(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);

        private sealed class Point
        {
            internal readonly BigInteger X, Y, Z, T;
            internal Point(BigInteger x, BigInteger y, BigInteger z, BigInteger t)
            {
                X = x; Y = y; Z = z; T = t;
            }
        }

        private static BigInteger Mod(BigInteger value, BigInteger modulus)
        {
            BigInteger r = value % modulus;
            return r.Sign < 0 ? r + modulus : r;
        }

        private static BigInteger Inv(BigInteger value)
        {
            return BigInteger.ModPow(Mod(value, P), P - new BigInteger(2), P);
        }

        private static BigInteger Unsigned(byte[] littleEndian, int offset, int count)
        {
            var copy = new byte[count + 1];
            Buffer.BlockCopy(littleEndian, offset, copy, 0, count);
            return new BigInteger(copy);
        }

        private static bool TryRecoverX(BigInteger y, int signBit, out BigInteger x)
        {
            x = BigInteger.Zero;
            BigInteger y2 = Mod(y * y, P);
            BigInteger u = Mod(y2 - BigInteger.One, P);
            BigInteger v = Mod(D * y2 + BigInteger.One, P);
            BigInteger w = Mod(u * Inv(v), P);
            BigInteger candidate = BigInteger.ModPow(w, (P + new BigInteger(3)) / new BigInteger(8), P);
            if (Mod(candidate * candidate - w, P) != BigInteger.Zero)
            {
                candidate = Mod(candidate * SqrtM1, P);
                if (Mod(candidate * candidate - w, P) != BigInteger.Zero) return false;
            }
            if (candidate.IsZero && signBit == 1) return false;
            if ((int)(candidate & BigInteger.One) != signBit) candidate = P - candidate;
            x = candidate;
            return true;
        }

        private static Point CreateBasePoint()
        {
            BigInteger by = Mod(new BigInteger(4) * Inv(new BigInteger(5)), P);
            BigInteger bx;
            if (!TryRecoverX(by, 0, out bx)) throw new InvalidOperationException("Ed25519 基点初始化失败");
            return new Point(bx, by, BigInteger.One, Mod(bx * by, P));
        }

        private static Point DecodePoint(byte[] encoded, int offset)
        {
            var copy = new byte[32];
            Buffer.BlockCopy(encoded, offset, copy, 0, 32);
            int sign = (copy[31] >> 7) & 1;
            copy[31] &= 0x7f;
            BigInteger y = Unsigned(copy, 0, 32);
            if (y >= P) return null;
            BigInteger x;
            if (!TryRecoverX(y, sign, out x)) return null;
            return new Point(x, y, BigInteger.One, Mod(x * y, P));
        }

        private static Point Add(Point p1, Point p2)
        {
            BigInteger a = Mod((p1.Y - p1.X) * (p2.Y - p2.X), P);
            BigInteger b = Mod((p1.Y + p1.X) * (p2.Y + p2.X), P);
            BigInteger c = Mod(p1.T * new BigInteger(2) * D * p2.T, P);
            BigInteger d = Mod(p1.Z * new BigInteger(2) * p2.Z, P);
            BigInteger e = Mod(b - a, P);
            BigInteger f = Mod(d - c, P);
            BigInteger g = Mod(d + c, P);
            BigInteger h = Mod(b + a, P);
            return new Point(Mod(e * f, P), Mod(g * h, P), Mod(f * g, P), Mod(e * h, P));
        }

        private static Point Multiply(Point point, BigInteger scalar)
        {
            Point result = Neutral;
            Point addend = point;
            BigInteger k = scalar;
            while (k.Sign > 0)
            {
                if (!k.IsEven) result = Add(result, addend);
                addend = Add(addend, addend);
                k >>= 1;
            }
            return result;
        }

        private static Point Multiply8(Point point)
        {
            Point p = Add(point, point);
            p = Add(p, p);
            return Add(p, p);
        }

        private static bool EqualsProjective(Point a, Point b)
        {
            return Mod(a.X * b.Z - b.X * a.Z, P).IsZero && Mod(a.Y * b.Z - b.Y * a.Z, P).IsZero;
        }

        /// <summary>
        /// 校验 64 字节 Ed25519 签名与 32 字节公钥及原始消息是否匹配。
        /// </summary>
        internal static bool Verify(byte[] publicKey, byte[] message, byte[] signature)
        {
            if (publicKey == null || publicKey.Length != 32 || message == null ||
                signature == null || signature.Length != 64)
                return false;
            BigInteger s = Unsigned(signature, 32, 32);
            if (s >= L) return false;
            Point a = DecodePoint(publicKey, 0);
            Point r = DecodePoint(signature, 0);
            if (a == null || r == null) return false;
            byte[] digest;
            using (var sha = SHA512.Create())
            {
                var input = new byte[64 + message.Length];
                Buffer.BlockCopy(signature, 0, input, 0, 32);
                Buffer.BlockCopy(publicKey, 0, input, 32, 32);
                Buffer.BlockCopy(message, 0, input, 64, message.Length);
                digest = sha.ComputeHash(input);
            }
            BigInteger k = Mod(Unsigned(digest, 0, 64), L);
            Point left = Multiply8(Multiply(BasePoint, s));
            Point right = Multiply8(Add(r, Multiply(a, k)));
            return EqualsProjective(left, right);
        }
    }

    /// <summary>
    /// 校验 Basalt 发布清单的 Minisign 双层签名（支持 ED 预哈希与 Ed 原文模式，并核验 trusted comment 全局签名）。
    /// </summary>
    internal static class Minisign
    {
        /// <summary>Basalt 官方发布清单签名固定公钥（参见 docs/release-manifest.md）。</summary>
        internal const string BasaltPublicKey = "RWRhA2IaIZdjqpYwsI09d0kn79OedZqql6BE0BIpxuM49IRvLdET+a65";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        /// <summary>
        /// 使用指定的 Minisign Base64 公钥校验文件内容与 `.minisig` 签名文本，成功时输出受信任注释正文。
        /// </summary>
        internal static bool Verify(byte[] content, string minisigText, string publicKeyBase64, out string trustedComment)
        {
            trustedComment = null;
            if (content == null || String.IsNullOrWhiteSpace(minisigText) || String.IsNullOrWhiteSpace(publicKeyBase64))
                return false;
            byte[] pubRaw;
            try { pubRaw = Convert.FromBase64String(publicKeyBase64.Trim()); }
            catch (FormatException) { return false; }
            if (pubRaw.Length != 42 || pubRaw[0] != (byte)'E' || pubRaw[1] != (byte)'d') return false;
            var pubKey = new byte[32];
            Buffer.BlockCopy(pubRaw, 10, pubKey, 0, 32);

            string[] rawLines = minisigText.Replace("\r\n", "\n").Replace('\r', '\n')
                .Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (rawLines.Length != 4) return false;
            if (!rawLines[0].StartsWith("untrusted comment:", StringComparison.Ordinal)) return false;

            byte[] sigRaw;
            byte[] globalSig;
            try
            {
                sigRaw = Convert.FromBase64String(rawLines[1].Trim());
                globalSig = Convert.FromBase64String(rawLines[3].Trim());
            }
            catch (FormatException) { return false; }
            if (sigRaw.Length != 74 || globalSig.Length != 64 || sigRaw[0] != (byte)'E') return false;
            bool prehashed;
            if (sigRaw[1] == (byte)'D') prehashed = true;
            else if (sigRaw[1] == (byte)'d') prehashed = false;
            else return false;

            for (int i = 0; i < 8; i++)
                if (sigRaw[2 + i] != pubRaw[2 + i]) return false;

            var sig = new byte[64];
            Buffer.BlockCopy(sigRaw, 10, sig, 0, 64);
            byte[] payload = prehashed ? Blake2b.Hash512(content) : content;
            if (!Ed25519.Verify(pubKey, payload, sig)) return false;

            const string prefix = "trusted comment: ";
            if (!rawLines[2].StartsWith(prefix, StringComparison.Ordinal)) return false;
            string comment = rawLines[2].Substring(prefix.Length);
            for (int i = 0; i < comment.Length; i++)
                if (Char.IsControl(comment[i])) return false;

            byte[] commentBytes;
            try { commentBytes = Utf8.GetBytes(comment); }
            catch (EncoderFallbackException) { return false; }
            var globalPayload = new byte[64 + commentBytes.Length];
            Buffer.BlockCopy(sig, 0, globalPayload, 0, 64);
            Buffer.BlockCopy(commentBytes, 0, globalPayload, 64, commentBytes.Length);
            if (!Ed25519.Verify(pubKey, globalPayload, globalSig)) return false;

            trustedComment = comment;
            return true;
        }

        /// <summary>
        /// 计算字节数组的小写十六进制 SHA-256 摘要。
        /// </summary>
        internal static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
                return ToHex(sha.ComputeHash(data));
        }

        /// <summary>
        /// 计算本地文件的小写十六进制 SHA-256 摘要。
        /// </summary>
        internal static string Sha256File(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
                return ToHex(sha.ComputeHash(stream));
        }

        private static string ToHex(byte[] hash)
        {
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++)
                sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
