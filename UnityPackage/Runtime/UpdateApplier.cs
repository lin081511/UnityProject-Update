using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace ProjectUpdate
{
    /// <summary>
    /// 拼装与校验（方案 5.1 第 4 步）。
    /// 逐块按来源取数据拼出新文件，最后整文件校验 sha256；
    /// 任何文件对不上就整批作废，绝不把坏包应用出去。
    /// </summary>
    public static class UpdateApplier
    {
        public static void Apply(VersionManifest manifest, ScanResult scan,
                                 string versionDir, string stagingDir,
                                 Action<float> onProgress, CancellationToken token)
        {
            var chunkSize = manifest.ChunkSize;
            var version = manifest.Version;

            for (var fi = 0; fi < manifest.Files.Length; fi++)
            {
                token.ThrowIfCancellationRequested();
                var file = manifest.Files[fi];
                var dst = GamePaths.CombineRel(stagingDir, file.Path);
                var dstDir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);

                var localPath = GamePaths.CombineRel(versionDir, file.Path);

                try
                {
                    scan.Reuse.TryGetValue(fi, out var sources);

                    if (sources == null)
                    {
                        // 本地没有这个文件：全是下载来的块，先撑出文件再填
                        AssembleFromChunksOnly(file, dst, version, fi, chunkSize);
                    }
                    else if (CanCopyWholeFile(file, sources, chunkSize))
                    {
                        // 快速路径：全部命中且偏移完全对齐（fixed 场景的常态）
                        File.Copy(localPath, dst, true);
                    }
                    else
                    {
                        AssemblePerBlock(file, sources, dst, localPath, version, fi, chunkSize);
                    }

                    // 文件级校验：拼装顺序错、块与清单不匹配都会在这里暴露
                    var hash = ChunkUtil.HashFile(dst);
                    if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"文件校验失败：{file.Path}");
                }
                catch
                {
                    TryDelete(dst);
                    throw;
                }

                onProgress?.Invoke((fi + 1) / (float)manifest.Files.Length);
            }

            // 拼装完成，块缓存可以清了（新版本目录里已有完整内容）
            TryDeleteDirectory(Path.Combine(stagingDir, ".chunks"));
        }

        /// <summary>
        /// 能否整份复制本地文件当作成品：所有块都来自本地，且每块的本地偏移
        /// 与目标偏移一致，且长度之和等于文件大小。三者同时成立时，
        /// 旧文件的每一个字节都落在新文件的同一位置上，整拷即为正确结果。
        /// </summary>
        private static bool CanCopyWholeFile(ManifestFile file, BlockSource[] sources, int chunkSize)
        {
            if (sources.Length != file.Chunks.Length) return false;
            long acc = 0;
            for (var ci = 0; ci < sources.Length; ci++)
            {
                var src = sources[ci];
                if (!src.FromLocal) return false;
                var targetOffset = ChunkUtil.ChunkOffset(file, chunkSize, ci);
                if (src.LocalOffset != targetOffset) return false;
                if (src.Length != ChunkUtil.ChunkLength(file, chunkSize, ci)) return false;
                acc += src.Length;
            }
            return acc == file.Size;
        }

        /// <summary>本地文件不存在：所有块都从块缓存取。</summary>
        private static void AssembleFromChunksOnly(ManifestFile file, string dst, string version,
                                                   int fileIndex, int chunkSize)
        {
            using (var output = new FileStream(dst, FileMode.Create, FileAccess.Write,
                                               FileShare.None, 1 << 16))
            {
                output.SetLength(file.Size);
                WriteChunkBlocks(output, file, version, fileIndex, chunkSize, 0, file.Chunks.Length - 1);
            }
        }

        /// <summary>逐块按来源拼装：命中的从旧文件读，缺失的从块缓存读。</summary>
        private static void AssemblePerBlock(ManifestFile file, BlockSource[] sources, string dst,
                                             string localPath, string version, int fileIndex,
                                             int chunkSize)
        {
            using (var output = new FileStream(dst, FileMode.Create, FileAccess.Write,
                                               FileShare.None, 1 << 16))
            using (var local = new FileStream(localPath, FileMode.Open, FileAccess.Read,
                                              FileShare.Read, 1 << 16))
            {
                output.SetLength(file.Size);

                var buf = new byte[ChunkUtil.CdcMaxSize > chunkSize ? ChunkUtil.CdcMaxSize : chunkSize];

                for (var ci = 0; ci < sources.Length; ci++)
                {
                    var src = sources[ci];
                    var targetOffset = ChunkUtil.ChunkOffset(file, chunkSize, ci);
                    var len = src.Length;

                    if (src.FromLocal)
                    {
                        if (len > buf.Length) buf = new byte[len];
                        local.Seek(src.LocalOffset, SeekOrigin.Begin);
                        var read = ReadFull(local, buf, len);
                        if (read != len)
                            throw new IOException(
                                $"本地数据不足：{file.Path} 块#{ci} 期望 {len} 实得 {read}（偏移 {src.LocalOffset}）");
                        output.Seek(targetOffset, SeekOrigin.Begin);
                        output.Write(buf, 0, len);
                        continue;
                    }

                    var chunkPath = Path.Combine(GamePaths.ChunksDir(version, fileIndex), ci + ".bin");
                    if (!File.Exists(chunkPath))
                        throw new FileNotFoundException($"块缓存缺失：{file.Path} #{ci}");

                    var data = File.ReadAllBytes(chunkPath);
                    if (data.Length != len)
                        throw new IOException($"块长度不符：{file.Path} #{ci} 期望 {len} 实得 {data.Length}");
                    output.Seek(targetOffset, SeekOrigin.Begin);
                    output.Write(data, 0, data.Length);
                }
            }
        }

        /// <summary>把 [startChunk, endChunk] 区间全部从块缓存写进输出流。</summary>
        private static void WriteChunkBlocks(FileStream output, ManifestFile file, string version,
                                             int fileIndex, int chunkSize, int startChunk, int endChunk)
        {
            for (var ci = startChunk; ci <= endChunk; ci++)
            {
                var chunkPath = Path.Combine(GamePaths.ChunksDir(version, fileIndex), ci + ".bin");
                if (!File.Exists(chunkPath))
                    throw new FileNotFoundException($"块缓存缺失：{file.Path} #{ci}");

                var data = File.ReadAllBytes(chunkPath);
                var expect = ChunkUtil.ChunkLength(file, chunkSize, ci);
                if (data.Length != expect)
                    throw new IOException($"块长度不符：{file.Path} #{ci} 期望 {expect} 实得 {data.Length}");

                output.Seek(ChunkUtil.ChunkOffset(file, chunkSize, ci), SeekOrigin.Begin);
                output.Write(data, 0, data.Length);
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

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* 忽略清理失败 */ }
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { /* 忽略 */ }
        }
    }
}
