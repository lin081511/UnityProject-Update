using System;
using Newtonsoft.Json;

namespace ProjectUpdate
{
    /// <summary>清单里的单个文件条目。</summary>
    [Serializable]
    public class ManifestFile
    {
        [JsonProperty("path")] public string Path;
        [JsonProperty("size")] public long Size;
        [JsonProperty("sha256")] public string Sha256;

        /// <summary>"fixed" 固定偏移 / "cdc" 内容定义分块。缺省按 fixed 处理（兼容旧清单）。</summary>
        [JsonProperty("mode")] public string Mode;

        /// <summary>
        /// 每块的字节长度，仅 cdc 文件有；与 Chunks 等长，累加等于 Size。
        /// fixed 文件为 null —— 长度可由 chunkSize 推出来。
        /// </summary>
        [JsonProperty("lens")] public int[] Lens;

        /// <summary>按顺序排列的块哈希（取 sha256 前 16 字节的十六进制）。</summary>
        [JsonProperty("chunks")] public string[] Chunks;

        /// <summary>是否 CDC 分块。旧清单没有 mode 字段，按 fixed 处理。</summary>
        [JsonIgnore]
        public bool IsCdc => string.Equals(Mode, ChunkMode.Cdc, StringComparison.Ordinal);

        // cdc 文件的块偏移前缀和缓存：拼装时要按块号 seek，逐次累加会退化成 O(n²)。
        // 首次使用时算一遍并缓存，之后 O(1) 查表。[JsonIgnore]，不进索引也不进网络。
        [JsonIgnore] private long[] _offsetPrefix;

        /// <summary>第 index 块在文件中的起始偏移（仅 cdc 有意义）。</summary>
        public long OffsetPrefixAt(int index)
        {
            var prefix = _offsetPrefix;
            if (prefix == null || prefix.Length != (Chunks?.Length ?? 0) + 1)
            {
                var count = Chunks?.Length ?? 0;
                prefix = new long[count + 1];
                var acc = 0L;
                for (var i = 0; i < count; i++)
                {
                    prefix[i] = acc;
                    acc += Lens != null && i < Lens.Length ? Lens[i] : 0;
                }
                prefix[count] = acc;
                _offsetPrefix = prefix;
            }
            var idx = index < 0 ? 0 : (index >= prefix.Length ? prefix.Length - 1 : index);
            return prefix[idx];
        }
    }

    /// <summary>清单里的 CDC 参数，客户端用来自检两端算法是否同源。</summary>
    [Serializable]
    public class ChunkingInfo
    {
        [JsonProperty("align")] public int Align;
        [JsonProperty("maskBits")] public int MaskBits;
        [JsonProperty("minSize")] public int MinSize;
        [JsonProperty("maxSize")] public int MaxSize;

        /// <summary>与本端 ChunkUtil 的常量是否一致。不一致就别比对了，直接全量。</summary>
        public bool MatchesClient =>
            Align == ChunkUtil.CdcAlign
            && MaskBits == ChunkUtil.CdcMaskBits
            && MinSize == ChunkUtil.CdcMinSize
            && MaxSize == ChunkUtil.CdcMaxSize;
    }

    /// <summary>版本清单，对应服务端 /api/manifest 的返回体（方案 6.1）。</summary>
    [Serializable]
    public class VersionManifest
    {
        [JsonProperty("version")] public string Version;
        [JsonProperty("platform")] public string Platform;
        [JsonProperty("minUpdaterVersion")] public string MinUpdaterVersion;
        [JsonProperty("chunkSize")] public int ChunkSize;
        [JsonProperty("chunking")] public ChunkingInfo Chunking;
        [JsonProperty("files")] public ManifestFile[] Files;

        /// <summary>
        /// 服务端 RSA 私钥对「规范串」的签名，Base64（2048 位密钥 → 344 字符）。
        /// 规范串的构造见 ManifestVerifier.BuildCanonicalPayload，签什么/不签什么的取舍见
        /// server.py 的 canonical_payload() 注释。旧版服务端不下发此字段，为 null。
        /// </summary>
        [JsonProperty("sig")] public string Sig;

        /// <summary>签名算法标识，目前恒为 "rsa-sha256-pkcs1"。缺省视为该值（兼容只发 sig 的服务端）。</summary>
        [JsonProperty("sigAlg")] public string SigAlg;

        /// <summary>
        /// 更新说明（运营文案），服务端从 server/notes/&lt;版本&gt;.json 读出来附加在响应里。
        /// 旧服务端不发此字段，为 null。
        /// <para>
        /// 注意它**不在签名范围内**：规范串只覆盖 version/platform/chunking/files。
        /// 所以这里的内容可以被中间人篡改，只能当展示文案，绝不能用来做任何判断。
        /// </para>
        /// </summary>
        [JsonProperty("notes")] public ReleaseNotes Notes;

        public static VersionManifest Parse(string json)
        {
            return JsonConvert.DeserializeObject<VersionManifest>(json);
        }
    }

    /// <summary>
    /// 更新说明。由发布窗口写进 server/notes/&lt;版本&gt;.json，服务端随清单一起下发。
    /// 只做展示（更新确认弹窗的正文），不参与验签，见 <see cref="VersionManifest.Notes"/>。
    /// </summary>
    [Serializable]
    public class ReleaseNotes
    {
        [JsonProperty("title")] public string Title;

        /// <summary>正文，多行纯文本（换行用 \n）。</summary>
        [JsonProperty("notes")] public string Notes;

        [JsonIgnore] public bool HasContent =>
            !string.IsNullOrWhiteSpace(Title) || !string.IsNullOrWhiteSpace(Notes);
    }

    /// <summary>GameRoot/state.json，记录当前版本与待应用状态。</summary>
    [Serializable]
    public class GameState
    {
        [JsonProperty("currentVersion")] public string CurrentVersion;
        [JsonProperty("previousVersion")] public string PreviousVersion;
        [JsonProperty("pendingVersion")] public string PendingVersion;

        /// <summary>idle / downloaded / pending</summary>
        [JsonProperty("status")] public string Status;

        /// <summary>刚由替换器切换过来，本次启动跳过检查，防止无限更新循环。</summary>
        [JsonProperty("justUpdated")] public bool JustUpdated;
    }

    /// <summary>缺失块的位置。</summary>
    public struct MissingChunk
    {
        public int FileIndex;
        public int ChunkIndex;

        public MissingChunk(int fileIndex, int chunkIndex)
        {
            FileIndex = fileIndex;
            ChunkIndex = chunkIndex;
        }
    }
}
