using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace ProjectUpdate
{
    /// <summary>一段连续的缺失块，对应一次 HTTP Range 请求。</summary>
    public class DownloadSpan
    {
        public int FileIndex;
        public int StartChunk;
        public int EndChunk;

        public int ChunkCount => EndChunk - StartChunk + 1;
    }

    /// <summary>
    /// 差异块下载（方案 5.1 第 3 步）。
    /// 把相邻缺失块合并成区间，一个 Range 请求取一段，避免每块一次往返；
    /// 块落盘遵循「先写 .tmp 再改名」，中断不会留下看起来完整的坏块。
    /// </summary>
    public static class ChunkDownloader
    {
        /// <summary>单个 Range 请求的上限，控制内存占用（4 MB）。</summary>
        private const long MaxSpanBytes = 4 * 1024 * 1024;

        /// <summary>
        /// 把「块坐标列表」压成「HTTP 请求列表」。
        /// 合并条件有三条，缺一不可：
        ///   1. 同一文件内块号连续（cur == prev + 1）
        ///   2. 累计字节不超过 MaxSpanBytes（控制内存）
        ///   3. 字节首尾严格相接（prev 块末尾 == cur 块起点）
        /// 第 3 条在 CDC 模式下才是真正起作用的约束：块长不等长，
        /// 块号连续不代表字节连续 —— BuildSpans 只收到「缺失块」，
        /// 中间可能有已命中的块被跳过。三条都满足时，一个 span 才必然对应连续字节，
        /// 服务端只支持单区间 Range 才够用。
        /// 例：缺失块 #1、#2（各 100 KB 且紧邻）→ Range: bytes=262144-466943 一次取回。
        /// </summary>
        public static List<DownloadSpan> BuildSpans(VersionManifest manifest, List<MissingChunk> missing)
        {
            var spans = new List<DownloadSpan>();
            var chunkSize = manifest.ChunkSize;

            foreach (var group in missing.GroupBy(m => m.FileIndex))
            {
                var file = manifest.Files[group.Key];
                var indices = group.Select(m => m.ChunkIndex).OrderBy(i => i).ToList();

                var start = indices[0];
                var prev = indices[0];
                long bytes = ChunkUtil.ChunkLength(file, chunkSize, start);
                // prev 块的末尾偏移（不含），用来判断下一块是否与它紧邻
                long prevEnd = ChunkUtil.ChunkOffset(file, chunkSize, start) + bytes;

                for (var i = 1; i < indices.Count; i++)
                {
                    var cur = indices[i];
                    var curLen = ChunkUtil.ChunkLength(file, chunkSize, cur);
                    var curOffset = ChunkUtil.ChunkOffset(file, chunkSize, cur);
                    if (cur == prev + 1 && curOffset == prevEnd && bytes + curLen <= MaxSpanBytes)
                    {
                        prev = cur;
                        bytes += curLen;
                        prevEnd = curOffset + curLen;
                        continue;
                    }

                    spans.Add(new DownloadSpan { FileIndex = group.Key, StartChunk = start, EndChunk = prev });
                    start = prev = cur;
                    bytes = curLen;
                    prevEnd = curOffset + curLen;
                }

                spans.Add(new DownloadSpan { FileIndex = group.Key, StartChunk = start, EndChunk = prev });
            }

            return spans;
        }

        /// <summary>
        /// 复用上次运行留下的块缓存（断点续传）：块文件存在且哈希匹配就从缺失列表里摘掉。
        /// </summary>
        public static int ReuseCachedChunks(VersionManifest manifest, List<MissingChunk> missing,
                                            string version, Action<long> onReused)
        {
            var reused = 0;
            for (var i = missing.Count - 1; i >= 0; i--)
            {
                var m = missing[i];
                var file = manifest.Files[m.FileIndex];
                var path = Path.Combine(GamePaths.ChunksDir(version, m.FileIndex), m.ChunkIndex + ".bin");
                if (!File.Exists(path)) continue;

                var expectLen = ChunkUtil.ChunkLength(file, manifest.ChunkSize, m.ChunkIndex);
                if (new FileInfo(path).Length != expectLen) continue;

                var data = File.ReadAllBytes(path);
                if (ChunkUtil.HashChunk(data, 0, data.Length) != file.Chunks[m.ChunkIndex]) continue;

                missing.RemoveAt(i);
                reused++;
                onReused?.Invoke(expectLen);
            }
            return reused;
        }

        public static async Task DownloadAsync(
            VersionManifest manifest,
            List<DownloadSpan> spans,
            string version,
            Action<long> onBytes,
            CancellationToken token)
        {
            if (spans.Count == 0) return;

            using (var http = new HttpClient())
            {
                http.Timeout = TimeSpan.FromSeconds(120);
                var semaphore = new SemaphoreSlim(UpdaterConfig.MaxConcurrency);
                var tasks = new List<Task>();

                foreach (var span in spans)
                {
                    await semaphore.WaitAsync(token).ConfigureAwait(false);
                    var local = span;
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            await DownloadSpanAsync(http, manifest, local, version, onBytes, token)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }, token));
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }

        private static async Task DownloadSpanAsync(
            HttpClient http, VersionManifest manifest, DownloadSpan span,
            string version, Action<long> onBytes, CancellationToken token)
        {
            var file = manifest.Files[span.FileIndex];
            var chunkSize = manifest.ChunkSize;

            long startOffset = ChunkUtil.ChunkOffset(file, chunkSize, span.StartChunk);
            long length = 0;
            for (var i = span.StartChunk; i <= span.EndChunk; i++)
                length += ChunkUtil.ChunkLength(file, chunkSize, i);

            // CDC 文件的块边界不与 256 KB 对齐，相邻缺失块之间可能夹着「已命中」的块。
            // BuildSpans 只合并真正连续的块（cur == prev+1 且字节首尾相接），
            // 所以这里取到的区间必然是一段连续字节，单区间 Range 足够。
            var endOffset = startOffset + length - 1;

            var url = $"{UpdaterConfig.ServerUrl.TrimEnd('/')}/files/{Uri.EscapeDataString(version)}/{EscapePath(file.Path)}";
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                request.Headers.Range = new RangeHeaderValue(startOffset, endOffset);
                using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                                             .ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    var data = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    if (data.LongLength != length)
                        throw new IOException($"块数据长度不符：{file.Path} 期望 {length} 实得 {data.LongLength}");
                    WriteChunks(file, span, data, chunkSize, version, onBytes);
                }
            }
        }

        private static void WriteChunks(ManifestFile file, DownloadSpan span, byte[] data,
                                        int chunkSize, string version, Action<long> onBytes)
        {
            var dir = GamePaths.ChunksDir(version, span.FileIndex);
            Directory.CreateDirectory(dir);

            var offset = 0;
            for (var ci = span.StartChunk; ci <= span.EndChunk; ci++)
            {
                var len = ChunkUtil.ChunkLength(file, chunkSize, ci);
                var chunk = new byte[len];
                Array.Copy(data, offset, chunk, 0, len);
                offset += len;

                // 块级校验：传输出错立刻暴露，不要等到拼装完才发现
                if (ChunkUtil.HashChunk(chunk, 0, len) != file.Chunks[ci])
                    throw new IOException($"块校验失败：{file.Path} #{ci}");

                var tmp = Path.Combine(dir, ci + ".tmp");
                var final = Path.Combine(dir, ci + ".bin");
                File.WriteAllBytes(tmp, chunk);
                if (File.Exists(final)) File.Delete(final);
                File.Move(tmp, final);

                onBytes?.Invoke(len);
            }
        }

        private static string EscapePath(string relative)
        {
            return string.Join("/", relative.Split('/').Select(Uri.EscapeDataString));
        }
    }
}
