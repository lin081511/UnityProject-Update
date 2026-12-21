using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace ProjectUpdate
{
    /// <summary>
    /// 玩家机器上的目录约定：主版本平铺在根，versions/ 只放过期版本。
    /// </summary>
    public static class GamePaths
    {
        public static string GameRoot { get; private set; }

        /// <summary>当前运行版本的基准目录。新布局下与 GameRoot 同一个目录。</summary>
        public static string VersionDir { get; private set; }

        /// <summary>过期版本备份目录（替换器把根目录的旧内容整体搬到这里）。</summary>
        public static string VersionsDir => CombineRoot("versions");

        public static string StagingDir => CombineRoot("staging");

        public static string LogsDir => CombineRoot("logs");

        public static string StatePath => CombineRoot("state.json");

        public static string UpdaterExe => CombineRoot("updater", "updater.exe");

        /// <summary>
        /// 拼根目录时兜底 Resolve()：GameRoot 还没算出来就退化成相对路径，
        /// </summary>
        private static string CombineRoot(string first, params string[] more)
        {
            if (string.IsNullOrEmpty(GameRoot)) Resolve();
            var parts = new string[more.Length + 1];
            parts[0] = first;
            more.CopyTo(parts, 1);
            return Path.Combine(GameRoot ?? ".", Path.Combine(parts));
        }

        /// <summary>
        /// 本地文件状态索引：记录本地文件的块哈希，避免每次启动都全量重算哈希。
        /// 文件名以 "." 开头是刻意的——替换器 Program.MoveEntries 会跳过根目录下所有
        /// 点开头的条目，版本切换时索引不会被当成游戏内容搬走。
        /// 注意这里会兜底 Resolve()：若调用方忘了先 Resolve，GameRoot 还是 null，
        /// Path.Combine(null, ...) 会退化成相对路径，索引就悄悄落到进程工作目录去了
        /// （实测过：索引写到了别处，导致每次扫描都全量重算、白跑几百 ms）。
        /// </summary>
        public static string LocalIndexPath
        {
            get
            {
                if (string.IsNullOrEmpty(GameRoot)) Resolve();
                return Path.Combine(GameRoot, ".update-index.json");
            }
        }

        public static string StagingVersionDir(string version) => Path.Combine(StagingDir, version);

        public static string ChunksDir(string version, int fileIndex) =>
            Path.Combine(StagingDir, version, ".chunks", fileIndex.ToString());

        private static bool _resolved;

        /// <summary>
        /// 推导 GameRoot 与 VersionDir，必须在任何路径属性被读取前调用。
        /// 构建版：Application.dataPath = &lt;GameRoot&gt;/&lt;Product&gt;_Data，
        ///         父目录即 GameRoot；VersionDir 与 GameRoot 相同。
        /// 编辑器版：用配置里的演示根目录做 dry-run，绝不碰 Unity 工程目录。
        /// force=true 用于启动时强制重算。
        /// </summary>
        public static void Resolve(bool force = false)
        {
            if (_resolved && !force) return;

#if UNITY_EDITOR
            GameRoot = UpdaterConfig.EditorGameRoot;
            VersionDir = GameRoot;
#else
            // Windows 构建：<GameRoot>/Game_Data → 父目录就是 GameRoot
            var dataDir = new DirectoryInfo(Application.dataPath);
            GameRoot = dataDir.Parent != null ? dataDir.Parent.FullName : dataDir.FullName;
            VersionDir = GameRoot;
#endif
            _resolved = true;
        }

        public static GameState LoadState()
        {
            try
            {
                if (File.Exists(StatePath))
                {
                    var st = JsonConvert.DeserializeObject<GameState>(File.ReadAllText(StatePath));
                    if (st != null) return st;
                }
            }
            catch (System.Exception e)
            {
                Debug.LogWarning($"[Update] 读取 state.json 失败：{e.Message}");
            }

            return new GameState
            {
                CurrentVersion = Application.version,
                Status = "idle",
                JustUpdated = false,
            };
        }

        public static void SaveState(GameState state)
        {
            Directory.CreateDirectory(GameRoot);
            File.WriteAllText(StatePath, JsonConvert.SerializeObject(state, Formatting.Indented));
        }

        /// <summary>把清单里的相对路径转成本地绝对路径。</summary>
        public static string CombineRel(string baseDir, string relPath)
        {
            var normalized = relPath.Replace('/', Path.DirectorySeparatorChar);
            var root = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(root, normalized));
            if (!full.StartsWith(root, System.StringComparison.OrdinalIgnoreCase) || normalized.Contains(":"))
                throw new InvalidDataException("Invalid manifest path");
            return full;
        }

        public static string Human(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double v = bytes;
            foreach (var unit in new[] { "KB", "MB", "GB" })
            {
                v /= 1024;
                if (v < 1024) return v.ToString("0.0") + " " + unit;
            }
            return v.ToString("0.0") + " TB";
        }
    }
}
