using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ProjectUpdate
{
    /// <summary>分块模式。清单里以字符串 "fixed" / "cdc" 出现，两端必须一致。</summary>
    public static class ChunkMode
    {
        public const string Fixed = "fixed";
        public const string Cdc = "cdc";
    }

    /// <summary>分块哈希、块边界计算与文件级哈希。</summary>
    public static class ChunkUtil
    {
        // ---- CDC 参数：必须与服务端 server.py 的同名常量逐项相同 ----
        public const int CdcAlign = 8;
        public const int CdcMaskBits = 12;
        public const int CdcMinSize = 8192;
        public const int CdcMaxSize = 131072;

        private const ulong SmMul1 = 0xBF58476D1CE4E5B9UL;
        private const ulong SmMul2 = 0x94D049BB133111EBUL;

        // 单线程复用 SHA256 实例，扫描几 GB 文件时能省掉大量对象分配
        [ThreadStatic] private static SHA256 _sha;

        private static SHA256 Sha => _sha ?? (_sha = SHA256.Create());

        /// <summary>块哈希：sha256 前 16 字节，与服务端实现保持一致。</summary>
        public static string HashChunk(byte[] buffer, int offset, int count)
        {
            var hash = Sha.ComputeHash(buffer, offset, count);
            var sb = new StringBuilder(32);
            for (var i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }

        /// <summary>整文件 sha256，小写十六进制。</summary>
        public static string HashFile(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(64);
                foreach (var b in hash) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        public static string HashBytes(byte[] data)
        {
            var hash = Sha.ComputeHash(data);
            var sb = new StringBuilder(64);
            foreach (var b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>splitmix64 finalizer：把 8 字节内容雪崩成一个伪随机 64 位数。</summary>
        private static ulong Mix64(ulong x)
        {
            x ^= x >> 30;
            x *= SmMul1;
            x ^= x >> 27;
            x *= SmMul2;
            x ^= x >> 31;
            return x;
        }

        /// <summary>
        /// 计算 CDC 各块长度。返回数组各元素之和恒等于 data.Length。
        /// 与 server.py 的 cdc_cut_sizes() 逐位等价，任一侧改动都必须在另一侧同步验证。
        /// </summary>
        public static int[] CdcCutSizes(byte[] data)
        {
            var n = data.Length;
            if (n <= 0) return Array.Empty<int>();
            if (n <= CdcMinSize) return new[] { n };

            var mask = (1UL << CdcMaskBits) - 1;

            // 先把所有候选切点扫出来（位置 8 字节对齐，窗口为 8 字节）。
            // 候选点密度约 1/4096，所以这个列表通常只有几千项，内存开销可忽略。
            var candidates = new System.Collections.Generic.List<int>();
            var lastStart = n - 8;
            for (var p = 0; p <= lastStart; p += CdcAlign)
            {
                // 小端读 8 字节；用移位拼接而不是 BitConverter，
                // 保证在任何 CPU 字节序下结果都一样（BitConverter 依机器而变）。
                ulong x = data[p]
                          | ((ulong)data[p + 1] << 8)
                          | ((ulong)data[p + 2] << 16)
                          | ((ulong)data[p + 3] << 24)
                          | ((ulong)data[p + 4] << 32)
                          | ((ulong)data[p + 5] << 40)
                          | ((ulong)data[p + 6] << 48)
                          | ((ulong)data[p + 7] << 56);
                if ((Mix64(x) & mask) == 0) candidates.Add(p);
            }

            // 贪心串接成块，规则与服务端完全一致
            var sizes = new System.Collections.Generic.List<int>(CdcCutSizesGuess(n));
            var last = 0;
            var i = 0;
            var nc = candidates.Count;
            while (last < n)
            {
                if (n - last <= CdcMinSize)
                {
                    // 剩余不足一个最小块，直接收到末尾，避免出现极小的尾块
                    sizes.Add(n - last);
                    break;
                }

                var limitMin = last + CdcMinSize;
                var limitMax = last + CdcMaxSize;
                while (i < nc && candidates[i] < limitMin) i++;

                int next;
                if (i < nc && candidates[i] <= limitMax)
                {
                    next = candidates[i];
                    i++;
                }
                else
                {
                    next = Math.Min(limitMax, n);
                }

                if (next <= last) next = Math.Min(limitMax, n);
                sizes.Add(next - last);
                last = next;
            }

            return sizes.ToArray();
        }

        private static int CdcCutSizesGuess(int n) => Math.Max(4, n / (CdcMaxSize / 2));

        /// <summary>
        /// 某块的字节长度。fixed 由 chunkSize 推出来；cdc 直接取清单里的 lens[]。
        /// 所有调用方都走这里，不要再去自己算 offset —— 两种模式的算法完全不同。
        /// </summary>
        public static int ChunkLength(ManifestFile file, int chunkSize, int index)
        {
            if (file == null || index < 0 || index >= file.Chunks.Length) return 0;
            if (file.IsCdc)
            {
                if (file.Lens == null || index >= file.Lens.Length) return 0;
                return file.Lens[index];
            }

            var offset = (long)index * chunkSize;
            var remain = file.Size - offset;
            if (remain <= 0) return 0;
            return (int)Math.Min(chunkSize, remain);
        }

        /// <summary>
        /// 某块的起始偏移。
        /// fixed 是 index*chunkSize；cdc 要把前面所有块的长度累加起来，
        /// 所以对 cdc 文件预先算好前缀和能避免每次 O(index)。
        /// </summary>
        public static long ChunkOffset(ManifestFile file, int chunkSize, int index)
        {
            if (file == null || index <= 0) return 0;
            if (!file.IsCdc) return (long)index * chunkSize;
            return file.OffsetPrefixAt(index);
        }
    }
}
