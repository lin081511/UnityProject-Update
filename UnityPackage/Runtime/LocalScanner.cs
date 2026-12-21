using System.Collections.Generic;
using System.IO;

namespace ProjectUpdate
{
    /// <summary>
    /// 某一块「数据从哪来」。
    /// 之所以不只用 bool 标记复用/下载，是因为 cdc 命中时源数据在本地文件的
    /// 偏移与清单里的偏移不一致 —— 拼装时必须用这个偏移去拷。
    /// </summary>
    public struct BlockSource
    {
        /// <summary>true = 从本地旧文件拷；false = 从下载好的块缓存里取。</summary>
        public bool FromLocal;

        /// <summary>FromLocal 时，该块在本地旧文件里的起始偏移。</summary>
        public long LocalOffset;

        /// <summary>该块字节长度（两种来源都一样，等于清单里这一块的长度）。</summary>
        public int Length;
    }

    /// <summary>本地比对结果。</summary>
    public class ScanResult
    {
        public List<MissingChunk> Missing = new List<MissingChunk>();
        public int TotalChunks;
        public int MatchedChunks;
        public long DownloadBytes;
        public long TotalBytes;
        public int ChangedFiles;

        /// <summary>
        /// 每个清单块的来源，键为清单文件下标，值为「按清单块下标索引」的数组。
        /// 本地文件不存在的条目不会出现在这里（那些文件全部走下载）。
        /// UpdateApplier 靠它决定每块从哪儿取数据。
        /// </summary>
        public Dictionary<int, BlockSource[]> Reuse = new Dictionary<int, BlockSource[]>();

        /// <summary>本次扫描复用了索引的文件数（其余文件是真读盘重算的）。</summary>
        public int IndexedFiles;

        /// <summary>本次扫描真读盘重算哈希的文件数。</summary>
        public int HashedFiles;

        /// <summary>走 CDC 模式的文件数 / 其总字节数，便于验证分块策略是否按预期生效。</summary>
        public int CdcFiles;
        public long CdcBytes;

        public bool IsClean => Missing.Count == 0;
    }

    /// <summary>
    /// 客户端本地比对：按清单逐块判断能否复用本地数据，得出缺失块列表（方案 5.1 第 2 步）。
    /// 全程只读本地文件，不产生网络请求。
    /// </summary>
    public static class LocalScanner
    {
        /// <summary>
        /// 入参：新版本清单 + 本地主版本目录（GamePaths.VersionDir，新布局下就是 GameRoot 根）
        ///       + 本地版本号（用来判断索引是否还有效；由调用方在主线程取好传进来，
        ///       这样本方法可以在后台线程里跑，不会碰到 Unity API）。
        /// 出参：ScanResult，其中 Missing 是待下载块坐标、Reuse 是各块的本地来源、
        ///       DownloadBytes 是预计传输量、TotalChunks/MatchedChunks 用来算命中率。
        /// 用 FileShare.Read 打开，避免与游戏自身正在读的资源文件互相排斥。
        /// </summary>
        public static ScanResult Scan(VersionManifest manifest, string versionDir, string localVersion)
        {
            var result = new ScanResult();
            var chunkSize = manifest.ChunkSize;

            // 固定偏移模式下按 chunkSize 切；CDC 模式整读文件（Unity 容器最大几十 MB），
            // 比对完就把字节丢掉，峰值内存只有一个文件。
            var buffer = new byte[chunkSize];

            var index = LocalIndexStore.Load(chunkSize, localVersion);
            var updated = new Dictionary<string, LocalIndexEntry>(index.Files.Count);

            for (var fi = 0; fi < manifest.Files.Length; fi++)
            {
                var file = manifest.Files[fi];
                result.TotalBytes += file.Size;
                result.TotalChunks += file.Chunks.Length;
                if (file.IsCdc)
                {
                    result.CdcFiles++;
                    result.CdcBytes += file.Size;
                }

                var localPath = GamePaths.CombineRel(versionDir, file.Path);
                if (!File.Exists(localPath))
                {
                    // 本地没有这个文件：没有可复用的数据
                    result.ChangedFiles++;
                    AddAllMissing(result, file, fi, chunkSize);
                    continue;
                }

                var localInfo = new FileInfo(localPath);
                var localSize = localInfo.Length;

                // 取本地「按自己边界切出的块」：优先用索引。
                // 索引可用条件：大小与 mtime 都一致 + 模式相同。
                // 注意不要拿「块数 == 清单块数」当条件 —— cdc 下本地文件的自然块数
                // 与新清单的块数本来就不相等，加了这条会让索引永远失效。
                LocalIndexEntry entry = null;
                if (index.Files.TryGetValue(file.Path, out var cached) && cached != null
                    && cached.Size == localSize
                    && cached.MtimeUtcTicks == localInfo.LastWriteTimeUtc.Ticks
                    && string.Equals(cached.Mode ?? ChunkMode.Fixed, file.Mode ?? ChunkMode.Fixed, System.StringComparison.Ordinal)
                    && cached.Chunks != null)
                {
                    entry = cached;
                }

                if (entry == null)
                {
                    entry = ReadLocalBlocks(file, localPath, localSize, chunkSize, buffer, localInfo);
                    result.HashedFiles++;
                }
                else
                {
                    result.IndexedFiles++;
                }
                updated[file.Path] = entry;

                // ---- 逐块判断来源 ----
                var sources = new BlockSource[file.Chunks.Length];
                var dirty = false;
                var localBlockCount = entry.Chunks.Length;

                if (file.IsCdc)
                {
                    // 内容寻址：建立 {本地块哈希 → 本地偏移} 表，再拿新清单的块去查。
                    // 同一哈希可能出现在多处，取第一处即可（内容相同，拷哪份都对）。
                    var map = new Dictionary<string, long>(localBlockCount);
                    var off = 0L;
                    for (var k = 0; k < localBlockCount; k++)
                    {
                        var len = entry.Lens != null && k < entry.Lens.Length ? entry.Lens[k] : 0;
                        var dg = entry.Chunks[k];
                        if (!string.IsNullOrEmpty(dg) && !map.ContainsKey(dg)) map[dg] = off;
                        off += len;
                    }

                    for (var ci = 0; ci < file.Chunks.Length; ci++)
                    {
                        var len = ChunkUtil.ChunkLength(file, chunkSize, ci);
                        var dg = file.Chunks[ci];
                        if (!string.IsNullOrEmpty(dg) && map.TryGetValue(dg, out var srcOff))
                        {
                            // 长度也要对得上：哈希取的是 sha256 前 16 字节，理论上碰撞极难，
                            // 但长度是白送的校验，加上更稳妥
                            if (srcOff + len <= localSize)
                            {
                                sources[ci] = new BlockSource { FromLocal = true, LocalOffset = srcOff, Length = len };
                                result.MatchedChunks++;
                                continue;
                            }
                        }

                        sources[ci] = new BlockSource { FromLocal = false, Length = len };
                        result.Missing.Add(new MissingChunk(fi, ci));
                        result.DownloadBytes += len;
                        dirty = true;
                    }
                }
                else
                {
                    // 固定偏移：块号一一对应，按下标比。本地文件比清单短时后面一律缺失。
                    for (var ci = 0; ci < file.Chunks.Length; ci++)
                    {
                        var len = ChunkUtil.ChunkLength(file, chunkSize, ci);
                        var srcOff = (long)ci * chunkSize;

                        if (ci < localBlockCount
                            && srcOff + len <= localSize
                            && entry.Chunks[ci] == file.Chunks[ci])
                        {
                            sources[ci] = new BlockSource { FromLocal = true, LocalOffset = srcOff, Length = len };
                            result.MatchedChunks++;
                            continue;
                        }

                        sources[ci] = new BlockSource { FromLocal = false, Length = len };
                        result.Missing.Add(new MissingChunk(fi, ci));
                        result.DownloadBytes += len;
                        dirty = true;
                    }
                }

                result.Reuse[fi] = sources;
                if (dirty) result.ChangedFiles++;
            }

            // 只保留本次清单涉及的文件，避免索引里堆积上一版的残留条目
            index.Files = updated;
            LocalIndexStore.Save(index);

            return result;
        }

        /// <summary>
        /// 读本地文件，按【它自己的】边界切块并算哈希。
        ///   fixed：边界 = 等距 chunkSize（与内容无关，也就是清单的边界）
        ///   cdc  ：边界由内容决定，用与两端一致的 CDC 算法现场算
        /// 返回的 entry.Lens 与 entry.Chunks 等长，长度之和等于 localSize。
        /// </summary>
        private static LocalIndexEntry ReadLocalBlocks(
            ManifestFile file, string localPath, long localSize, int chunkSize,
            byte[] buffer, FileInfo localInfo)
        {
            var entry = new LocalIndexEntry
            {
                Size = localSize,
                MtimeUtcTicks = localInfo.LastWriteTimeUtc.Ticks,
                Mode = file.Mode ?? ChunkMode.Fixed,
            };

            if (file.IsCdc)
            {
                // CDC 必须整文件在内存：候选切点要看任意位置的 8 字节窗口。
                var data = File.ReadAllBytes(localPath);
                var sizes = ChunkUtil.CdcCutSizes(data);
                var chunks = new string[sizes.Length];
                var off = 0;
                for (var k = 0; k < sizes.Length; k++)
                {
                    var len = sizes[k];
                    chunks[k] = len > 0 && off + len <= data.Length
                        ? ChunkUtil.HashChunk(data, off, len)
                        : "";
                    off += len;
                }
                entry.Lens = sizes;
                entry.Chunks = chunks;
                return entry;
            }

            // 固定偏移：流式读，几百 MB 的文件也只占一个 buffer
            var count = localSize <= 0 ? 0 : (int)((localSize + chunkSize - 1) / chunkSize);
            var fixedChunks = new string[count];
            using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read,
                                           FileShare.Read, 1 << 16))
            {
                for (var k = 0; k < count; k++)
                {
                    var expect = (int)System.Math.Min(chunkSize, localSize - (long)k * chunkSize);
                    var read = ReadFull(fs, buffer, expect);
                    fixedChunks[k] = read == expect ? ChunkUtil.HashChunk(buffer, 0, read) : "";
                    if (read < expect) break;  // 文件被截断，后面的块不可能完整
                }
            }
            entry.Chunks = fixedChunks;
            return entry;
        }

        /// <summary>整个文件都算缺失时，把它的每一块都记进缺失列表。</summary>
        private static void AddAllMissing(ScanResult result, ManifestFile file, int fileIndex, int chunkSize)
        {
            for (var ci = 0; ci < file.Chunks.Length; ci++)
            {
                var len = ChunkUtil.ChunkLength(file, chunkSize, ci);
                result.Missing.Add(new MissingChunk(fileIndex, ci));
                result.DownloadBytes += len;
            }
        }

        private static int ReadFull(Stream stream, byte[] buffer, int count)
        {
            var total = 0;
            while (total < count)
            {
                var n = stream.Read(buffer, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }
    }
}
