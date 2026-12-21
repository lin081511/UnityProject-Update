using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace ProjectUpdate
{
    /// <summary>索引里单个文件的记录：本地文件按自己边界切出的块。</summary>
    [Serializable]
    public class LocalIndexEntry
    {
        [JsonProperty("size")] public long Size;

        /// <summary>本地文件最后修改时间（UTC ticks），用来判断文件有没有被改动过。</summary>
        [JsonProperty("mtime")] public long MtimeUtcTicks;

        /// <summary>算这些块时用的分块模式（"fixed" / "cdc"）。模式不同语义不同。</summary>
        [JsonProperty("mode")] public string Mode;

        /// <summary>本地文件自己各块的长度。cdc 必需；fixed 可省（等距可推）。</summary>
        [JsonProperty("lens", NullValueHandling = NullValueHandling.Ignore)] public int[] Lens;

        /// <summary>本地文件自己各块的哈希，与 Lens 一一对应，长度即块数。</summary>
        [JsonProperty("chunks")] public string[] Chunks;

        [JsonIgnore] public bool IsCdc => string.Equals(Mode, ChunkMode.Cdc, StringComparison.Ordinal);
    }

    /// <summary>索引文件本体。</summary>
    [Serializable]
    public class LocalIndex
    {
        /// <summary>索引结构版本。改动块哈希的语义（换分块算法）时必须递增。</summary>
        public const int CurrentSchema = 2;

        [JsonProperty("schema")] public int Schema = CurrentSchema;

        [JsonProperty("chunkSize")] public int ChunkSize;

        /// <summary>生成本索引时的本地版本号（state.json 的 currentVersion）。</summary>
        [JsonProperty("localVersion")] public string LocalVersion;

        [JsonProperty("builtAt")] public string BuiltAt;

        [JsonProperty("files")] public Dictionary<string, LocalIndexEntry> Files = new Dictionary<string, LocalIndexEntry>();
    }

    /// <summary>
    /// 索引的读写。所有失败都只打日志，绝不阻断更新流程——
    /// 索引只是加速手段，拿不到就退回到全量扫描。
    /// </summary>
    public static class LocalIndexStore
    {
        /// <summary>
        /// 读取索引。schema / chunkSize / localVersion 任一与当前不一致时返回一份空索引，
        /// 调用方视同没有索引，重新全量扫描一遍。
        /// </summary>
        public static LocalIndex Load(int chunkSize, string localVersion)
        {
            var empty = new LocalIndex { ChunkSize = chunkSize, LocalVersion = localVersion };
            try
            {
                var path = GamePaths.LocalIndexPath;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return empty;

                var index = JsonConvert.DeserializeObject<LocalIndex>(File.ReadAllText(path));
                if (index == null || index.Files == null) return empty;

                if (index.Schema != LocalIndex.CurrentSchema)
                {
                    Debug.Log($"[Update] 索引失效：结构版本 {index.Schema} → {LocalIndex.CurrentSchema}，重新扫描");
                    return empty;
                }

                if (index.ChunkSize != chunkSize)
                {
                    Debug.Log($"[Update] 索引失效：分块大小 {index.ChunkSize} → {chunkSize}，重新扫描");
                    return empty;
                }

                if (!string.Equals(index.LocalVersion, localVersion, StringComparison.Ordinal))
                {
                    Debug.Log($"[Update] 索引失效：本地版本 {index.LocalVersion} → {localVersion}，重新扫描");
                    return empty;
                }

                return index;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Update] 读取本地索引失败（忽略）：{e.Message}");
                return empty;
            }
        }

        /// <summary>
        /// 写回索引。先写临时文件再覆盖，避免中途崩溃留下半截 JSON
        /// （半截 JSON 会被当成坏文件丢弃，最坏也只是退化成全量扫描）。
        /// </summary>
        public static void Save(LocalIndex index)
        {
            if (index == null || index.Files == null) return;
            try
            {
                index.BuiltAt = DateTime.UtcNow.ToString("o");
                var path = GamePaths.LocalIndexPath;
                if (string.IsNullOrEmpty(path)) return;

                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(index, Formatting.None));
                File.Copy(tmp, path, true);
                File.Delete(tmp);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Update] 写入本地索引失败（忽略）：{e.Message}");
            }
        }
    }
}
