using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace ProjectUpdate
{
    /// <summary>一次版本检查的结果。</summary>
    public class UpdateCheckResult
    {
        public bool HasUpdate;
        public string CurrentVersion = "-";
        public string LatestVersion = "-";
        public VersionManifest Manifest;
        public ScanResult Scan;
        public string Message = "";

        /// <summary>
        /// 清单验签结果。HasUpdate=true 时这里一定是 Ok（硬拒模式下）；
        /// </summary>
        public ManifestVerifyResult Verify;

        public bool IsEditorPreview;
    }

    /// <summary>
    /// 更新主流程：取清单比版本 → 本地比对差异 → 下载 → 拼装校验 → 拉起替换器。
    /// 前两步刻意拆成两个方法（ProbeAsync / ScanAsync）。
    /// </summary>
    public static class UpdateFlow
    {
        /// <summary>
        /// 只请求清单比对版本号，不做任何本地扫描。返回时 result.Scan 一定是 null，
        /// result.LatestVersion/Manifest 已就绪，可直接拿去弹「发现新版本」。
        /// 耗时只有一次 HTTP + 清单反序列化，局域网内通常几十毫秒。
        /// </summary>
        public static async Task<UpdateCheckResult> ProbeAsync(Action<string> status = null)
        {
            UpdaterConfig.EnsureLoaded();
            GamePaths.Resolve(true);
            var state = GamePaths.LoadState();
            var current = string.IsNullOrEmpty(state.CurrentVersion) ? Application.version : state.CurrentVersion;

            if (!Application.isEditor && !UpdaterConfig.ValidVersion(current))
                throw new InvalidDataException("Set a three-part Player version before publishing the first install.");
            var result = new UpdateCheckResult
            {
                CurrentVersion = current,
                LatestVersion = current,
                IsEditorPreview = Application.isEditor,
            };

            // 刚由替换器切换过来的这次启动不再检查，否则会陷入无限更新循环
            if (state.JustUpdated)
            {
                state.JustUpdated = false;
                GamePaths.SaveState(state);
                result.Message = "刚完成更新，本次跳过检查";
                return result;
            }

            status?.Invoke("连接更新服务...");
            var url = $"{UpdaterConfig.ServerUrl.TrimEnd('/')}/api/manifest?current={Uri.EscapeDataString(current)}";

            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(UpdaterConfig.RequestTimeoutSeconds) })
            {
                HttpResponseMessage response;
                try
                {
                    response = await http.GetAsync(url);
                }
                catch (Exception e)
                {
                    // 服务端不可达时不能让玩家进不去游戏，降级为「跳过更新」
                    result.Message = "连不上更新服务，已跳过更新：" + e.Message;
                    return result;
                }

                using (response)
                {
                    if (response.StatusCode == HttpStatusCode.NoContent)
                    {
                        result.Message = "已是最新版本";
                        return result;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        result.Message = $"更新服务返回 {(int)response.StatusCode}，已跳过更新";
                        return result;
                    }

                    var json = await response.Content.ReadAsStringAsync();
                    VersionManifest manifest;

                    // 反序列化和验签一起丢后台线程：验签要算一遍全文件的 sha256 摘要
                    // 有可感知的耗时，放主线程会掉帧。Newtonsoft 与 System.Security.Cryptography
                    // 都是纯托管代码，不碰 Unity API，后台线程安全。
                    ManifestVerifyResult verify;
                    try
                    {
                        var parsed = await Task.Run(() =>
                        {
                            var m = VersionManifest.Parse(json);
                            return new { Manifest = m, Verify = ManifestVerifier.Verify(m) };
                        });
                        manifest = parsed.Manifest;
                        verify = parsed.Verify;
                    }
                    catch (Exception e)
                    {
                        result.Message = "清单解析失败：" + e.Message;
                        return result;
                    }

                    result.Verify = verify;

                    if (manifest == null || manifest.Files == null)
                    {
                        result.Message = "清单内容为空，已跳过更新";
                        return result;
                    }

                    // ---- 信任根校验：必须在信任清单任何字段之前完成 ----
                    // 更新走的是明文 HTTP，没有 TLS 可用，中间人可以整份替换清单。
                    // 所以「签名不对」等同于「这不是我们的服务端发的」，一律不采纳。
                    //
                    // 客户端强制验证清单签名。
                    // 这里不再有「只告警放行」的分支 —— 验签不过就直接拒绝本次更新。
                    // 保留这行判断而不是把校验搬到调用方，是为了让「先验签、后信任」
                    // 这个次序在代码里可见：任何新增字段的读取都必须排在这段之后。
                    if (!verify.IsValid)
                    {
                        result.Message = verify.HasSignature
                            ? "更新清单验签失败，已拒绝本次更新：" + verify.Message
                            : "更新清单缺少签名，已拒绝本次更新（服务端未启用签名）";
                        Debug.LogError("[Update] " + result.Message);
                        return result;
                    }

                    if (manifest.Platform != "windows-x64" || !UpdaterConfig.ValidVersion(manifest.Version))
                        throw new InvalidDataException("清单平台或版本不匹配");
                    if (manifest.Version == current)
                    {
                        result.Message = "已是最新版本";
                        return result;
                    }

                    // CDC 参数必须两端一致，否则本地算出的块边界与新清单的边界不同，
                    // 每个块都会被判成「缺失」，静默退化成全量下载 —— 这正是本方案要消灭的
                    // 那个症状。所以宁可显式降级为「跳过更新」，也不要让玩家白下几百 MB。
                    // 旧版服务端发的清单没有 chunking 字段，同样按不匹配处理。
                    if (manifest.Chunking == null || !manifest.Chunking.MatchesClient)
                    {
                        var meta = manifest.Chunking;
                        result.Message = meta == null
                            ? "更新服务端版本过旧（清单缺少分块参数），已跳过更新，请升级服务端"
                            : $"分块参数不一致（服务端 {meta.Align}/{meta.MaskBits}/{meta.MinSize}/{meta.MaxSize}，" +
                              $"客户端 {ChunkUtil.CdcAlign}/{ChunkUtil.CdcMaskBits}/{ChunkUtil.CdcMinSize}/{ChunkUtil.CdcMaxSize}），" +
                              "已跳过更新，请把两端升到同一版本";
                        Debug.LogWarning("[Update] " + result.Message);
                        return result;
                    }

                    result.HasUpdate = true;
                    result.LatestVersion = manifest.Version;
                    result.Manifest = manifest;

                    // 到这里就已经能确定「有新版本」了 —— 版本号是清单自带的，
                    // 不需要碰任何本地文件。本地比对交给 ScanAsync 单独跑，
                    // 让调用方可以先把弹窗弹出来，再去等那几秒的读盘哈希。
                    result.Message = $"发现新版本 {manifest.Version}（下载量待计算）";
                    status?.Invoke(result.Message);
                    return result;
                }
            }
        }

        /// <summary>
        /// 本地逐块比对，得出「要下多少块、从本地哪块拷」。
        /// 纯磁盘读 + 哈希计算，几百 MB 包体要几秒，所以整段丢在后台线程：
        /// await 之后的 continuation 会回到主线程，在主线程同步扫描会把画面冻住。
        /// <para>返回 null 表示扫描本身失败（读盘权限、索引损坏等），调用方应放弃本次更新。</para>
        /// </summary>
        public static async Task<ScanResult> ScanAsync(
            VersionManifest manifest, string current, Action<string> status = null)
        {
            status?.Invoke($"比对本地文件（v{current}）...");
            var scanWatch = Stopwatch.StartNew();
            try
            {
                var scan = await Task.Run(() =>
                    LocalScanner.Scan(manifest, GamePaths.VersionDir, current));
                scanWatch.Stop();
                status?.Invoke(
                    $"本地比对完成，耗时 {scanWatch.ElapsedMilliseconds} ms" +
                    $"（复用索引 {scan.IndexedFiles} 个文件，重算 {scan.HashedFiles} 个，" +
                    $"CDC 文件 {scan.CdcFiles} 个 / {GamePaths.Human(scan.CdcBytes)}）");
                return scan;
            }
            catch (Exception e)
            {
                scanWatch.Stop();
                Debug.LogWarning($"[Update] 本地比对失败，本次跳过更新：{e}");
                return null;
            }
        }

        /// <summary>
        /// 把扫描结果整理成给玩家看的下载量文案（弹窗正文、日志共用）。
        /// </summary>
        public static string DescribeScan(UpdateCheckResult result)
        {
            if (result == null || result.Scan == null)
                return $"发现新版本 {result?.LatestVersion}";

            return result.Scan.IsClean
                ? $"新版本 {result.LatestVersion} 的本地内容已完整，可直接切换"
                : $"发现新版本 {result.LatestVersion}：需下载 {result.Scan.Missing.Count} 块 / " +
                  $"{GamePaths.Human(result.Scan.DownloadBytes)}（全量 {GamePaths.Human(result.Scan.TotalBytes)}）";
        }

        /// <summary>
        /// 下载差异块并拼装到 staging 目录，全部校验通过才算成功。
        /// 顺序：复用上次残留的块缓存 → 合并区间 → 并发下载 → 拼装 + 文件级校验
        ///      → state.json 写入 pendingVersion、status=downloaded。
        /// 注意这里只把新版本「准备好」，并不切换目录；切换是替换器的职责。
        /// </summary>
        public static async Task StageAsync(
            VersionManifest manifest,
            ScanResult scan,
            Action<long> onDownloadedBytes,
            Action<float> onAssembleProgress,
            Action<string> status,
            CancellationToken token)
        {
            if (Application.isEditor || Application.platform != RuntimePlatform.WindowsPlayer)
                throw new PlatformNotSupportedException("仅 Windows 播放器可安装更新");
            if (!ManifestVerifier.Verify(manifest).IsValid || !UpdaterConfig.ValidVersion(manifest.Version))
                throw new InvalidDataException("清单未通过校验");
            var version = manifest.Version;
            var stagingDir = GamePaths.StagingVersionDir(version);
            Directory.CreateDirectory(stagingDir);

            var missing = new List<MissingChunk>(scan.Missing);
            long reusedBytes = 0;
            var reused = ChunkDownloader.ReuseCachedChunks(manifest, missing, version, n => reusedBytes += n);
            if (reused > 0)
            {
                status?.Invoke($"复用上次已下载的 {reused} 个块");
                onDownloadedBytes?.Invoke(reusedBytes);
            }

            var spans = ChunkDownloader.BuildSpans(manifest, missing);
            status?.Invoke($"开始下载：{missing.Count} 个块，合并为 {spans.Count} 段请求");
            await ChunkDownloader.DownloadAsync(manifest, spans, version, onDownloadedBytes, token);

            status?.Invoke("拼装并逐文件校验...");

            // ---- 关键：拼装必须自己丢到后台线程，不能直接同步调用 ----
            // 这里紧跟在 DownloadAsync 的 await 之后。UpdateBootstrap 里调用 StageAsync 时
            // 没有 ConfigureAwait(false)，所以这一行仍然跑在 Unity 主线程上 ——
            // 而 Apply 是「几百 MB 逐块读写 + 每个文件整份 sha256」，同步跑就是
            // 下载条走满后整屏卡死 1~2 秒的直接原因。
            // 单独 Task.Run 包一层，把这段纯 IO + 哈希从主线程彻底剥离。
            //
            // 拼装需要 ScanResult 里的 Reuse（每块的本地来源与偏移），
            // 不能只传「缺失块清单」—— cdc 命中块的本地偏移与目标偏移不同。
            var assembleWatch = Stopwatch.StartNew();
            await Task.Run(() =>
                UpdateApplier.Apply(manifest, scan, GamePaths.VersionDir, stagingDir, onAssembleProgress, token));
            assembleWatch.Stop();
            status?.Invoke($"拼装校验完成，耗时 {assembleWatch.ElapsedMilliseconds} ms");

            var state = GamePaths.LoadState();
            state.PendingVersion = version;
            state.Status = "downloaded";
            GamePaths.SaveState(state);
        }

        /// <summary>
        /// 写入待应用状态、拉起替换器，然后退出游戏。
        /// 必须严格按「先写状态 → 再启动替换器 → 最后退出」的顺序：
        /// 替换器起来第一件事就是读 state.json 校验 pendingVersion 与自己的 --target 是否一致，
        /// 顺序反了它会认为这是一次无效切换而直接放弃。
        /// 启动替换器失败时把 status 退回 downloaded，下次启动可重试，不丢已下载内容。
        /// </summary>
        public static bool ApplyAndRestart(VersionManifest manifest)
        {
            if (Application.isEditor || Application.platform != RuntimePlatform.WindowsPlayer) return false;
            var state = GamePaths.LoadState();
            if (state.Status != "downloaded" || state.PendingVersion != manifest.Version ||
                !UpdaterConfig.ValidVersion(state.CurrentVersion) || !UpdaterConfig.ValidVersion(manifest.Version) ||
                !ManifestVerifier.Verify(manifest).IsValid) return false;
            state.PendingVersion = manifest.Version;
            state.Status = "pending";
            state.JustUpdated = false;
            GamePaths.SaveState(state);

            var exeName = UpdaterLauncher.ResolveExeName();
            var ok = UpdaterLauncher.Launch(GamePaths.GameRoot, state.CurrentVersion, manifest.Version, exeName);
            if (!ok)
            {
                // 拉起失败：把状态退回 downloaded，已下载的内容全部保住，下次启动可重试
                state.Status = "downloaded";
                GamePaths.SaveState(state);
                return false;
            }

            UpdaterLauncher.QuitGame();
            return true;
        }
    }
}
