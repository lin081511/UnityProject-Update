using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace ProjectUpdate.Editor
{
    /// <summary>一次出包的结果。末尾的目录/exe 名要给后续发布步骤复用。</summary>
    internal struct BuildOutcome
    {
        public bool Ok;
        public string BuildDir;
        public string ExeName;
        public string Error;
    }

    /// <summary>
    /// 打包与发布的落地实现。全部方法要求在主线程调用（除了 PublishJob 内部读进程输出）。
    /// </summary>
    internal static class ReleasePipeline
    {
        /// <summary>更新说明的落点：<c>server/notes/&lt;版本&gt;.json</c>，由 server.py 注入清单响应。</summary>
        internal const string NotesDirName = "notes";

        internal static string ProjectRoot => Path.GetDirectoryName(Application.dataPath);
        internal static string BuildsRoot => Path.Combine(ProjectRoot, "Builds");
        internal static string ServiceRoot
        {
            get
            {
                var path = Path.Combine(ProjectRoot, "UserSettings", "ProjectUpdate.local.txt");
                return File.Exists(path) ? File.ReadAllText(path).Trim() : Path.Combine(ProjectRoot, "UpdateService");
            }
        }
        internal static string PublishScript => Path.Combine(ServiceRoot, "tools", "publish.py");
        internal static string ServerDir => Path.Combine(ServiceRoot, "server");
        internal static string NotesDir => Path.Combine(ServerDir, NotesDirName);
        internal static string ServerConfigPath => Path.Combine(ServerDir, "config.json");

        /// <summary>主程序名（不含扩展名），必须与线上一致，否则替换器切换时会回滚。</summary>
        internal static string ExeStem => PlayerSettings.productName;

        internal static readonly Regex VersionPattern =
            new Regex(@"^\d+\.\d+\.\d+$", RegexOptions.Compiled);

        // ---------------- 版本号 ----------------

        internal static bool IsValidVersion(string version, out string error)
        {
            if (string.IsNullOrWhiteSpace(version))
            {
                error = "版本号不能为空";
                return false;
            }
            if (!VersionPattern.IsMatch(version.Trim()))
            {
                error = $"版本号必须形如 1.2.3（纯数字三段）：{version}";
                return false;
            }
            error = null;
            return true;
        }

        /// <summary>把 1.2.3 的最后一段 +1，给窗口上的「补丁号 +1」按钮用。</summary>
        internal static string BumpPatch(string version)
        {
            if (!VersionPattern.IsMatch(version ?? string.Empty)) return version;
            var parts = version.Split('.');
            if (!int.TryParse(parts[2], out var patch)) return version;
            return $"{parts[0]}.{parts[1]}.{patch + 1}";
        }

        // 预置包也占用版本号，不能只看已经上线的 currentVersion。
        internal static string ReadServerMaxVersion()
        {
            string highest = null;
            Version max = null;
            void Consider(string candidate)
            {
                if (string.IsNullOrEmpty(candidate) || !VersionPattern.IsMatch(candidate)
                    || !Version.TryParse(candidate, out var parsed)) return;
                if (max != null && parsed <= max) return;
                max = parsed;
                highest = candidate;
            }

            Consider(ReadServerCurrentVersion()?.Trim());
            var packages = Path.Combine(ServerDir, "packages");
            if (Directory.Exists(packages))
                foreach (var dir in Directory.EnumerateDirectories(packages))
                    Consider(Path.GetFileName(dir));
            var manifests = Path.Combine(ServerDir, "manifests");
            if (Directory.Exists(manifests))
                foreach (var file in Directory.EnumerateFiles(manifests, "*.json"))
                    Consider(Path.GetFileNameWithoutExtension(file));
            return highest;
        }

        // ---------------- 环境预检 ----------------

        /// <summary>
        /// 出包目标必须是 Windows 64 位。为 true 时不切换平台：切平台会触发一次全量重导入，
        /// 那是分钟级的副作用，不该由一个「点一下」的按钮偷偷干。
        /// </summary>
        internal static bool CheckBuildTarget(out string error)
        {
            if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
            {
                var actual = EditorUserBuildSettings.activeBuildTarget;
                error = $"当前构建目标是 {actual}，本流水线只支持 StandaloneWindows64。" +
                        "请在 File → Build Profiles 里切到 Windows 64 位后再打包。";
                return false;
            }
            error = null;
            return true;
        }

        internal static string[] EnabledScenes()
        {
            return EditorBuildSettings.scenes
                .Where(s => s.enabled)
                .Select(s => s.path)
                .ToArray();
        }

        // ---------------- 出包 ----------------

        /// <summary>
        /// 出包到 <c>Builds/&lt;版本&gt;/</c>。
        /// 版本号只能改运行时值（<see cref="PlayerSettings.bundleVersion"/>）：
        /// 直接 sed 改 ProjectSettings.asset 会被 Unity 内存里的旧值覆盖，出出来的包
        /// </summary>
        internal static BuildOutcome Build(string version, bool keepBundleVersion,
            Action<string> log)
        {
            var outcome = new BuildOutcome { ExeName = ExeStem };

            var scenes = EnabledScenes();
            if (scenes.Length == 0)
            {
                outcome.Error = "Build Settings 里没有启用任何场景，无法出包";
                return outcome;
            }

            var targetDir = Path.Combine(BuildsRoot, version);
            if (Directory.Exists(targetDir))
            {
                outcome.Error = $"构建目录已存在，请更换版本号或手动归档：{targetDir}";
                return outcome;
            }
            Directory.CreateDirectory(targetDir);

            var exePath = Path.Combine(targetDir, ExeStem + ".exe");
            var original = PlayerSettings.bundleVersion;
            var applied = false;

            log($"工程版本 {original} → 本次出包版本 {version}");
            log($"主程序名（必须与线上一致）：{ExeStem}.exe");
            log($"场景 {scenes.Length} 个：" + string.Join("、", scenes.Select(Path.GetFileName)));

            try
            {
                if (original != version)
                {
                    PlayerSettings.bundleVersion = version;
                    applied = true;
                }

                var options = new BuildPlayerOptions
                {
                    scenes = scenes,
                    locationPathName = exePath,
                    target = BuildTarget.StandaloneWindows64,
                    targetGroup = BuildTargetGroup.Standalone,
                    options = BuildOptions.None,
                };

                EditorUtility.DisplayProgressBar("一键打包", $"正在出包 v{version}，请勿关闭编辑器…", 0.5f);
                var report = BuildPipeline.BuildPlayer(options);
                var summary = report.summary;

                if (summary.result != BuildResult.Succeeded)
                {
                    // BuildStepMessage.type 是 UnityEngine.LogType，不是自定义枚举
                    var detail = report.steps
                        .SelectMany(s => s.messages)
                        .Where(m => m.type == LogType.Error)
                        .Select(m => m.content)
                        .Take(5)
                        .ToArray();
                    outcome.Error = $"出包失败（{summary.result}，{summary.totalErrors} 个错误）" +
                                    (detail.Length > 0 ? "：" + string.Join("；", detail) : "");
                    return outcome;
                }

                outcome.BuildDir = targetDir;
                outcome.Ok = true;
                log($"出包成功：{exePath}");
                log($"  体积 {summary.totalSize / 1048576.0:F1} MB，用时 {summary.totalTime.TotalSeconds:F0}s");
                return outcome;
            }
            catch (Exception e)
            {
                outcome.Error = "出包异常：" + e.Message;
                return outcome;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                if (applied)
                {
                    if (keepBundleVersion)
                    {
                        log($"版本号已写入工程设置：{version}（会出现在 ProjectSettings.asset 的 diff 里）");
                        AssetDatabase.SaveAssets();
                    }
                    else
                    {
                        // 还原成原值并立刻落盘，避免 ProjectSettings.asset 带着出包版本进 git。
                        PlayerSettings.bundleVersion = original;
                        AssetDatabase.SaveAssets();
                        log($"已把工程版本号还原为 {original}（未改动工程设置）");
                    }
                }
            }
        }

        /// <summary>
        /// 校验包体里真的写着目标版本。出包「声明版本」和「实际写进包里的版本」可能不一致，
        /// 而客户端是靠 Application.version 比版本的：包里的版本比清单新 → 玩家永远看不到更新。
        /// 所以这一步是硬门槛，不过就中止发布。
        /// </summary>
        internal static bool VerifyBuiltVersion(string buildDir, string exeStem, string version,
            out string error, out int hits)
        {
            hits = 0;
            var man = Path.Combine(buildDir, exeStem + "_Data", "globalgamemanagers");
            if (!File.Exists(man))
            {
                error = $"找不到 {man}，这个目录不像 Unity 的 Windows 构建产物";
                return false;
            }

            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(man);
            }
            catch (Exception e)
            {
                error = "读 globalgamemanagers 失败：" + e.Message;
                return false;
            }

            hits = CountOccurrences(bytes, Encoding.ASCII.GetBytes(version));
            if (hits == 0)
            {
                error = $"globalgamemanagers 里找不到版本串 {version}（0 次命中）——" +
                        "出包用的版本号与预期不一致，发布出去会让客户端版本比较错乱";
                return false;
            }
            error = null;
            return true;
        }

        private static int CountOccurrences(byte[] haystack, byte[] needle)
        {
            if (needle.Length == 0 || haystack.Length < needle.Length) return 0;
            var count = 0;
            var limit = haystack.Length - needle.Length;
            for (var i = 0; i <= limit; i++)
            {
                if (haystack[i] != needle[0]) continue;
                var ok = true;
                for (var j = 1; j < needle.Length; j++)
                {
                    if (haystack[i + j] == needle[j]) continue;
                    ok = false;
                    break;
                }
                if (!ok) continue;
                count++;
                i += needle.Length - 1;
            }
            return count;
        }

        // ---------------- 更新说明 ----------------

        [Serializable]
        private class NotesFile
        {
            public string version;
            public string title;
            public string notes;
            public bool published;
            public long publishedAt;
        }

        /// <summary>
        /// 落更新说明。server.py 每条清单请求都会从这里读，所以写完立刻生效，不需要重启服务。
        /// 注意：说明是**不进签名**的（规范串只签 version/platform/chunking/files），
        /// 它只能当展示文案用，不能承载任何信任决策。
        /// </summary>
        internal static void WriteNotes(string version, string title, string notes, bool published)
        {
            Directory.CreateDirectory(NotesDir);
            var payload = new NotesFile
            {
                version = version,
                title = title ?? string.Empty,
                notes = notes ?? string.Empty,
                published = published,
                publishedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            var path = Path.Combine(NotesDir, version + ".json");
            File.WriteAllText(path, JsonUtility.ToJson(payload, true), new UTF8Encoding(false));
        }

        // ---------------- 服务端配置 / 清单事后检查 ----------------

        [Serializable]
        private class ServerConfigLite
        {
            public string currentVersion;
            public string platform;
        }

        internal static string ReadServerCurrentVersion()
        {
            try
            {
                if (!File.Exists(ServerConfigPath)) return null;
                var cfg = JsonUtility.FromJson<ServerConfigLite>(File.ReadAllText(ServerConfigPath));
                return cfg != null ? cfg.currentVersion : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>清单里必须带 sig。没有 sig 客户端一律拒收（RequireSignature 是 const true）。</summary>
        internal static bool ManifestHasSignature(string version, out string error)
        {
            var path = Path.Combine(ServerDir, "manifests", version + ".json");
            if (!File.Exists(path))
            {
                error = $"找不到清单 {path}，publish.py 可能没跑完";
                return false;
            }
            try
            {
                var text = File.ReadAllText(path);
                if (text.IndexOf("\"sig\":\"", StringComparison.Ordinal) < 0)
                {
                    error = "清单没有签名（sig 字段缺失）。检查 OPENSSL_BIN 是否能执行，" +
                            "否则客户端会以 MissingSignature 拒收整份清单";
                    return false;
                }
            }
            catch (Exception e)
            {
                error = "读清单失败：" + e.Message;
                return false;
            }
            error = null;
            return true;
        }

        // ---------------- 工具路径解析 ----------------

        /// <summary>
        /// 找 python 解释器。Unity 继承的 PATH 里那条 python.exe 往往只是应用商店占位壳
        /// （双击会拉出商店），所以先按常见安装位置找真解释器，最后才退回 PATH。
        /// </summary>
        internal static string ResolvePython(string configured)
        {
            var candidates = new List<string>();

            if (!string.IsNullOrWhiteSpace(configured))
                candidates.Add(configured.Trim());

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(Path.Combine(home, "anaconda3", "python.exe"));
            candidates.Add(Path.Combine(home, "miniconda3", "python.exe"));
            candidates.Add(Path.Combine(local, "Programs", "Python", "Python313", "python.exe"));
            candidates.Add(Path.Combine(local, "Programs", "Python", "Python312", "python.exe"));
            candidates.Add(Path.Combine(local, "Programs", "Python", "Python311", "python.exe"));

            candidates.AddRange(ScanPath("python.exe"));
            candidates.Add(Path.Combine(local, "Microsoft", "WindowsApps", "python.exe"));

            return candidates.FirstOrDefault(File.Exists);
        }

        /// <summary>找 openssl。本机只在 Git 自带的 usr/bin 下有，所以显式列出来。</summary>
        internal static string ResolveOpenssl(string configured)
        {
            var candidates = new List<string>();

            if (!string.IsNullOrWhiteSpace(configured))
                candidates.Add(configured.Trim());

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            candidates.Add(Path.Combine(programFiles, "Git", "usr", "bin", "openssl.exe"));
            candidates.Add(Path.Combine(programFiles, "Git", "mingw64", "bin", "openssl.exe"));
            candidates.Add(Path.Combine(programFiles, "OpenSSL-Win64", "bin", "openssl.exe"));

            candidates.AddRange(ScanPath("openssl.exe"));
            return candidates.FirstOrDefault(File.Exists);
        }

        private static IEnumerable<string> ScanPath(string fileName)
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in path.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string full;
                try
                {
                    full = Path.Combine(dir.Trim(), fileName);
                }
                catch
                {
                    continue;
                }
                if (File.Exists(full)) yield return full;
            }
        }

        /// <summary>跑一次 --version 确认这个可执行文件真的能用（占位壳会在这里露馅）。</summary>
        internal static bool ProbeTool(string exe, string arguments, out string output)
        {
            output = string.Empty;
            if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            {
                output = "路径不存在：" + (exe ?? "(空)");
                return false;
            }
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        output = "进程没能启动";
                        return false;
                    }
                    var stdout = proc.StandardOutput.ReadToEnd();
                    var stderr = proc.StandardError.ReadToEnd();
                    proc.WaitForExit(5000);
                    output = (stdout + stderr).Trim();
                    if (proc.ExitCode != 0)
                    {
                        output = $"退出码 {proc.ExitCode}：{output}";
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception e)
            {
                output = e.Message;
                return false;
            }
        }

        // ---------------- 调 publish.py ----------------

        /// <summary>
        /// 一次发布作业。进程 + 输出读取全在后台线程，主线程靠 <see cref="Finished"/> 轮询，
        /// 这样发布时（拷 1G 包体 + 算清单要几十秒）编辑器不会假死。
        /// </summary>
        internal sealed class PublishJob
        {
            public readonly ConcurrentQueue<string> Lines = new ConcurrentQueue<string>();
            public volatile bool Finished;
            public int ExitCode = -1;
            public string StartError;

            public static PublishJob Start(string python, string script, string arguments,
                string workDir, string openssl)
            {
                var job = new PublishJob();
                var thread = new Thread(() => job.Run(python, script, arguments, workDir, openssl))
                {
                    IsBackground = true,
                    Name = "ReleasePublish",
                };
                thread.Start();
                return job;
            }

            private void Run(string python, string script, string arguments, string workDir,
                string openssl)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = python,
                        Arguments = $"\"{script}\" {arguments}",
                        WorkingDirectory = workDir,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    };
                    // 中文输出 + 不缓冲：不设 PYTHONIOENCODING 时 Windows 上会按 GBK 编码，
                    // 读进日志就是乱码；不设 PYTHONUNBUFFERED 则要等进程退出才一股脑吐出来。
                    psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
                    psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
                    if (!string.IsNullOrWhiteSpace(openssl) && File.Exists(openssl))
                        psi.EnvironmentVariables["OPENSSL_BIN"] = openssl;

                    using (var proc = new Process())
                    {
                        proc.StartInfo = psi;
                        proc.OutputDataReceived += (_, e) =>
                        {
                            if (e.Data != null) Lines.Enqueue(e.Data);
                        };
                        proc.ErrorDataReceived += (_, e) =>
                        {
                            if (e.Data != null) Lines.Enqueue("[stderr] " + e.Data);
                        };
                        proc.Start();
                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();
                        proc.WaitForExit();
                        ExitCode = proc.ExitCode;
                    }
                }
                catch (Exception e)
                {
                    StartError = e.Message;
                }
                finally
                {
                    Finished = true;
                }
            }
        }

        /// <summary>
        /// 拼 publish.py 的命令行。<paramref name="publishNow"/> = false 时只把包放进
        /// packages/（玩家拉不到），true 才加 --set-latest 改 config.json 的 currentVersion。
        /// </summary>
        internal static string BuildPublishArguments(string buildDir, string version, bool publishNow)
        {
            var args = $"\"{buildDir}\" {version}";
            if (publishNow) args += " --set-latest";
            return args;
        }
    }
}
