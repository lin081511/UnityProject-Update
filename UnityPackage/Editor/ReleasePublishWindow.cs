using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace ProjectUpdate.Editor
{
    public class ReleasePublishWindow : EditorWindow
    {
        private enum Phase
        {
            Idle,
            Building,
            Publishing,
            Done,
            Failed,
        }

        // ---------------- 参数 ----------------
        private string _version = string.Empty;
        private string _notesTitle = string.Empty;
        private string _notesBody = string.Empty;
        private bool _publishNow = true;
        private bool _keepBundleVersion;
        private bool _askSaveScenes = true;
        private string _pythonPath = string.Empty;
        private string _opensslPath = string.Empty;

        // ---------------- 状态 ----------------
        private Phase _phase = Phase.Idle;
        private ReleasePipeline.PublishJob _job;
        private string _pendingVersion;
        private bool _pendingPublish;

        private readonly StringBuilder _logBuilder = new StringBuilder();
        private string _logText = string.Empty;
        private Vector2 _logScroll;
        private bool _autoScroll = true;

        private const string PrefPython = "ProjectUpdate.Release.Python";
        private const string PrefOpenssl = "ProjectUpdate.Release.Openssl";

        private bool IsBusy => _phase == Phase.Building || _phase == Phase.Publishing;

        [MenuItem("Tools/Project Update/Build and Publish", false, 0)]
        public static void Open()
        {
            var win = GetWindow<ReleasePublishWindow>("一键打包发布");
            win.minSize = new Vector2(600f, 700f);
            win.Show();
        }

        private void OnEnable()
        {
            _pythonPath = EditorPrefs.GetString(PrefPython, string.Empty);
            _opensslPath = EditorPrefs.GetString(PrefOpenssl, string.Empty);

            // 版本号与说明标题默认取工程当前值；用户改过就不再动
            if (string.IsNullOrEmpty(_version))
                _version = PlayerSettings.bundleVersion;
            if (string.IsNullOrEmpty(_notesTitle))
                _notesTitle = "版本 v" + _version;

            EditorApplication.update += OnEditorUpdate;
        }

        private void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;

            EditorPrefs.SetString(PrefPython, _pythonPath ?? string.Empty);
            EditorPrefs.SetString(PrefOpenssl, _opensslPath ?? string.Empty);
        }

        // =====================================================================
        // 界面
        // =====================================================================
        private void OnGUI()
        {
            DrawHeader();
            EditorGUILayout.Space(4f);
            DrawVersionSection();
            EditorGUILayout.Space(4f);
            DrawNotesSection();
            EditorGUILayout.Space(4f);
            DrawOptionsSection();
            EditorGUILayout.Space(4f);
            DrawEnvironmentSection();
            EditorGUILayout.Space(6f);
            DrawActions();
            EditorGUILayout.Space(6f);
            DrawLog();
        }

        private void DrawHeader()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("当前工程", EditorStyles.boldLabel);
                using (new EditorGUI.DisabledScope(true))
                {
                    EditorGUILayout.TextField("主程序名（必须与线上一致）", ReleasePipeline.ExeStem + ".exe");
                    EditorGUILayout.TextField("工程版本号", PlayerSettings.bundleVersion);
                    EditorGUILayout.TextField("线上版本号（config.json）",
                        ReleasePipeline.ReadServerCurrentVersion() ?? "(读不到)");
                    EditorGUILayout.TextField("构建目标",
                        EditorUserBuildSettings.activeBuildTarget.ToString());
                    EditorGUILayout.TextField("启用场景", ReleasePipeline.EnabledScenes().Length + " 个");
                }
            }
        }

        private void DrawVersionSection()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("版本号", EditorStyles.boldLabel);
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(IsBusy))
                    {
                        _version = EditorGUILayout.TextField(_version ?? string.Empty,
                            GUILayout.Height(20f));
                        if (GUILayout.Button("补丁号 +1", GUILayout.Width(76f)))
                            _version = ReleasePipeline.BumpPatch(_version);
                        if (GUILayout.Button("取工程值", GUILayout.Width(72f)))
                            _version = PlayerSettings.bundleVersion;
                        if (GUILayout.Button(new GUIContent("取服务器最大版本", "比较线上版本、预置包和清单，填入最高版本号"), GUILayout.Width(122f)))
                        {
                            try
                            {
                                var highest = ReleasePipeline.ReadServerMaxVersion();
                                if (highest == null)
                                    Log("更新服务器中没有找到有效版本号，已保留原值。");
                                else
                                {
                                    GUI.FocusControl(null);
                                    _version = highest;
                                    Log($"服务器最大版本号为 {highest}");
                                }
                            }
                            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                            {
                                Log($"读取服务器版本失败：{ex.Message}");
                            }
                        }
                    }
                }

                if (!ReleasePipeline.IsValidVersion(_version, out var verError))
                {
                    EditorGUILayout.HelpBox(verError, MessageType.Error);
                }
                else if (string.Equals(_version.Trim(), ReleasePipeline.ReadServerCurrentVersion(),
                             StringComparison.Ordinal))
                {
                    EditorGUILayout.HelpBox(
                        "此版本已发布，请更换版本号。" +
                        "已经下过该版本的玩家不会收到任何更新。", MessageType.Warning);
                }
            }
        }

        private void DrawNotesSection()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("更新说明", EditorStyles.boldLabel);
                EditorGUILayout.HelpBox(
                    "写进 server/notes/<版本>.json，随清单一起下发给客户端，" +
                    "显示在「发现新版本」弹窗的标题与正文里。留空则弹窗只显示下载量。",
                    MessageType.None);

                using (new EditorGUI.DisabledScope(IsBusy))
                {
                    _notesTitle = EditorGUILayout.TextField("标题", _notesTitle);
                    EditorGUILayout.LabelField("正文");
                    _notesBody = EditorGUILayout.TextArea(_notesBody, GUILayout.MinHeight(90f));
                }

                var len = (_notesBody ?? string.Empty).Length;
                if (len > 0)
                {
                    EditorGUILayout.LabelField(
                        len > NotesLimit
                            ? $"正文 {len} 字，超出弹窗显示上限（{NotesLimit} 字），游戏里会被截断成「…」"
                            : $"正文 {len} 字（弹窗上限 {NotesLimit} 字）",
                        len > NotesLimit ? EditorStyles.boldLabel : EditorStyles.miniLabel);
                }
            }
        }

        /// <summary>与 UpdateBootstrap.MaxNotesChars 保持一致（弹窗正文区能装下的字数）。</summary>
        private const int NotesLimit = 200;

        private void DrawOptionsSection()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("发布设置", EditorStyles.boldLabel);
                using (new EditorGUI.DisabledScope(IsBusy))
                {
                    _publishNow = EditorGUILayout.ToggleLeft(
                        new GUIContent("直接发布（同时改 server/config.json 的 currentVersion）",
                            "不勾：只把包装进 packages/<版本>/，线上版本号不动，玩家拉不到。"),
                        _publishNow);

                    EditorGUILayout.HelpBox(
                        _publishNow
                            ? "出包完成后玩家下次启动就会收到更新。上线前确认包体可以给人玩。"
                            : "预置包模式：包与清单都会生成，但 config.json 不改，玩家检查到的仍是旧版本。" +
                              "之后要上线，把 config.json 的 currentVersion 改成该版本即可，无需重新出包。",
                        MessageType.Info);

                    EditorGUILayout.Space(2f);
                    _keepBundleVersion = EditorGUILayout.ToggleLeft(
                        new GUIContent("把版本号写进工程设置",
                            "勾上：ProjectSettings.asset 的 bundleVersion 会变成本次版本号（产生 git diff）。" +
                            "不勾：出包后还原，工程设置不变。"),
                        _keepBundleVersion);
                    _askSaveScenes = EditorGUILayout.ToggleLeft(
                        new GUIContent("出包前提示保存当前场景",
                            "有未保存修改时弹保存对话框，取消则中止出包。"),
                        _askSaveScenes);
                }
            }
        }

        private void DrawEnvironmentSection()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("工具链", EditorStyles.boldLabel);
                using (new EditorGUI.DisabledScope(IsBusy))
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        _pythonPath = EditorGUILayout.TextField("python", _pythonPath);
                        if (GUILayout.Button("自动找", GUILayout.Width(60f)))
                            _pythonPath = ReleasePipeline.ResolvePython(null) ?? string.Empty;
                    }
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        _opensslPath = EditorGUILayout.TextField("openssl", _opensslPath);
                        if (GUILayout.Button("自动找", GUILayout.Width(60f)))
                            _opensslPath = ReleasePipeline.ResolveOpenssl(null) ?? string.Empty;
                    }

                    if (GUILayout.Button("检测环境", GUILayout.Height(24f)))
                        RunEnvironmentCheck();
                }

                EditorGUILayout.HelpBox(
                    "openssl 用来给清单签名，客户端强制验签，缺了整份清单会被拒（MissingSignature）。\n" +
                    "本机通常在 C:\\Program Files\\Git\\usr\\bin\\openssl.exe —— Unity 的 PATH 里没有，必须显式指定。",
                    MessageType.None);
            }
        }

        private void DrawActions()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(IsBusy))
                {
                    var label = _publishNow ? "出包并发布" : "出包（预置，不发布）";
                    if (GUILayout.Button(label, GUILayout.Height(40f)))
                        StartFlow(_publishNow);
                }

                using (new EditorGUI.DisabledScope(IsBusy))
                {
                    if (GUILayout.Button("只出包不发布", GUILayout.Height(40f), GUILayout.Width(120f)))
                        StartFlow(false);
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("打开 Builds 目录"))
                    Reveal(ReleasePipeline.BuildsRoot);
                if (GUILayout.Button("打开 server 目录"))
                    Reveal(ReleasePipeline.ServerDir);
                if (GUILayout.Button("清空日志"))
                {
                    _logBuilder.Clear();
                    _logText = string.Empty;
                    if (_phase == Phase.Done || _phase == Phase.Failed) _phase = Phase.Idle;
                }
            }

            if (IsBusy)
            {
                EditorGUILayout.HelpBox(
                    _phase == Phase.Building
                        ? "正在出包…（出包期间编辑器会无响应，属正常现象）"
                        : "正在发布：拷包 + 重建清单，进度见下方日志",
                    MessageType.Info);
            }
        }

        private void DrawLog()
        {
            EditorGUILayout.LabelField("日志", EditorStyles.boldLabel);

            // 用 SelectableLabel 而不是 TextArea：日志不该能编辑（TextArea 里打字会被下一帧
            // 的内容覆盖，看起来像卡住）。SelectableLabel 只读且可选中复制，高度按行数撑开，
            // 外面套 ScrollView 才真的能滚。
            var lineHeight = EditorGUIUtility.singleLineHeight;
            var text = string.IsNullOrEmpty(_logText) ? "（暂无日志）" : _logText;
            var lines = 1;
            foreach (var c in text)
                if (c == '\n') lines++;
            var contentHeight = Mathf.Max(lines * lineHeight + lineHeight, lineHeight * 2f);

            using (var scope = new EditorGUILayout.ScrollViewScope(_logScroll, "box",
                       GUILayout.ExpandHeight(true)))
            {
                // 只有用户真的滚了滚轮才关掉自动滚动；不能靠「位置变了」判断 ——
                // Log 里把 y 设成 MaxValue 后会被 clamp 成实际最大值，那也会被当成用户滚动。
                if (Event.current.type == EventType.ScrollWheel) _autoScroll = false;

                _logScroll = scope.scrollPosition;

                var rect = GUILayoutUtility.GetRect(0f, contentHeight,
                    GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(false));
                EditorGUI.SelectableLabel(rect, text, EditorStyles.label);
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                _autoScroll = EditorGUILayout.ToggleLeft("自动滚到底部", _autoScroll,
                    GUILayout.Width(120f));
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("复制日志", GUILayout.Width(80f)))
                {
                    EditorGUIUtility.systemCopyBuffer = _logText;
                    Log("已复制日志到剪贴板");
                }
            }
        }

        // =====================================================================
        // 流程
        // =====================================================================
        private void StartFlow(bool publishNow)
        {
            var version = (_version ?? string.Empty).Trim();
            if (!ReleasePipeline.IsValidVersion(version, out var error))
            {
                EditorUtility.DisplayDialog("版本号不合法", error, "知道了");
                return;
            }

            if (Directory.Exists(Path.Combine(ReleasePipeline.ServerDir, "packages", version)))
            {
                EditorUtility.DisplayDialog("版本已存在", "请使用新的版本号", "确定");
                return;
            }
            if (!File.Exists(Path.Combine(ReleasePipeline.ServerDir, "keys", "updater_priv.pem")) ||
                !File.Exists(Path.Combine(Application.dataPath, "Resources", "ProjectUpdateSettings.json")))
            {
                EditorUtility.DisplayDialog("尚未绑定更新服务", "请先运行 tools/init_project.py", "确定");
                return;
            }
            if (!ReleasePipeline.CheckBuildTarget(out var targetError))
            {
                EditorUtility.DisplayDialog("构建目标不对", targetError, "知道了");
                return;
            }

            if (_askSaveScenes && EditorSceneManager.GetActiveScene().isDirty)
            {
                if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                {
                    Log("已取消：当前场景未保存");
                    Repaint();
                    return;
                }
            }

            var python = ReleasePipeline.ResolvePython(_pythonPath);
            if (python == null)
            {
                EditorUtility.DisplayDialog("找不到 python",
                    "无法定位 python 解释器。请在「工具链」里手动填写 python.exe 的绝对路径。", "知道了");
                return;
            }
            _pythonPath = python;

            var openssl = ReleasePipeline.ResolveOpenssl(_opensslPath);
            if (openssl == null)
            {
                EditorUtility.DisplayDialog("缺少 OpenSSL", "请在工具链中填写 OpenSSL 路径。发布和预置都需要签名。", "确定");
                return;
            }
            _opensslPath = openssl;

            if (publishNow)
            {
                var current = ReleasePipeline.ReadServerCurrentVersion();
                var tip = $"即将发布 v{version}：\n\n当前版本 {current ?? "(未知)"} → {version}\n\n" +
                          "出包完成后玩家下次启动就会收到更新。";
                if (!EditorUtility.DisplayDialog("确认发布", tip, "开始", "取消"))
                    return;
            }

            _pendingVersion = version;
            _pendingPublish = publishNow;
            _logBuilder.Clear();
            _logText = string.Empty;
            _phase = Phase.Building;
            Repaint();

            Log("========================================================");
            Log($"开始：出包 v{version}（{(publishNow ? "出包后直接发布" : "仅出包，不发布")}）");
            Log("========================================================");

            try
            {
                BuildAndContinue(publishNow);
            }
            catch (Exception e)
            {
                Fail("未预期的异常：" + e);
            }
            finally
            {
                Repaint();
            }
        }

        private void BuildAndContinue(bool publishNow)
        {
            var version = _pendingVersion;

            var outcome = ReleasePipeline.Build(version, _keepBundleVersion, Log);
            if (!outcome.Ok)
            {
                Fail(outcome.Error);
                return;
            }

            if (!ReleasePipeline.VerifyBuiltVersion(outcome.BuildDir, ReleasePipeline.ExeStem, version,
                    out var verifyError, out var hits))
            {
                Fail(verifyError);
                return;
            }
            Log($"版本串校验通过：globalgamemanagers 命中 {hits} 次 {version}");

            // 更新说明先落盘：即使发布脚本失败，说明也留好了，重跑发布不会再丢。
            try
            {
                ReleasePipeline.WriteNotes(version, _notesTitle, _notesBody, publishNow);
                Log($"更新说明已写入 server/notes/{version}.json");
            }
            catch (Exception e)
            {
                Fail("写更新说明失败：" + e.Message);
                return;
            }

            var args = ReleasePipeline.BuildPublishArguments(outcome.BuildDir, version, publishNow);
            Log($"执行：python tools/publish.py {args}");

            _job = ReleasePipeline.PublishJob.Start(_pythonPath, ReleasePipeline.PublishScript,
                args, ReleasePipeline.ServiceRoot, _opensslPath);
            _phase = Phase.Publishing;
            Repaint();
        }

        /// <summary>主线程轮询后台发布进程：吐日志、判完成、跑事后校验。</summary>
        private void OnEditorUpdate()
        {
            var job = _job;
            if (job == null) return;

            var appended = false;
            while (job.Lines.TryDequeue(out var line))
            {
                Log(line);
                appended = true;
            }

            if (!job.Finished)
            {
                if (appended) Repaint();
                return;
            }

            _job = null;

            if (!string.IsNullOrEmpty(job.StartError))
            {
                Fail("启动 publish.py 失败：" + job.StartError);
                return;
            }
            if (job.ExitCode != 0)
            {
                Fail($"publish.py 返回 {job.ExitCode}，发布未完成（看上方日志定位）");
                return;
            }

            var version = _pendingVersion;
            if (!ReleasePipeline.ManifestHasSignature(version, out var sigError))
            {
                Fail(sigError);
                return;
            }

            var current = ReleasePipeline.ReadServerCurrentVersion();
            if (_pendingPublish)
            {
                if (!string.Equals(current, version, StringComparison.Ordinal))
                {
                    Fail($"发布后 config.json 的 currentVersion 是 {current ?? "(空)"}，不是 {version}");
                    return;
                }
                Log($"清单已签名；currentVersion = {version}，玩家下次启动即可收到更新。");
            }
            else
            {
                Log($"清单已签名；currentVersion 保持 {current ?? "(空)"}（未发布）。");
                Log($"上线时把 config.json 的 currentVersion 改成 {version} 即可，无需重新出包。");
            }

            _phase = Phase.Done;
            Log("========================================================");
            Log(_pendingPublish
                ? $"完成：v{version} 已发布"
                : $"完成：v{version} 已进 packages，未发布");
            Log("========================================================");
            Repaint();
        }

        private void RunEnvironmentCheck()
        {
            Log("--------------------------------------------------------");
            Log("环境检测");

            var python = ReleasePipeline.ResolvePython(_pythonPath);
            if (python == null)
            {
                Log("[失败] 找不到 python.exe");
            }
            else
            {
                _pythonPath = python;
                var ok = ReleasePipeline.ProbeTool(python, "--version", out var output);
                Log(ok ? $"[通过] python：{python} → {output}" : $"[失败] python：{python} → {output}");
                if (!ok && python.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0)
                    Log("  这条是应用商店的占位壳，跑不了脚本。请手动指定真解释器。");
            }

            var openssl = ReleasePipeline.ResolveOpenssl(_opensslPath);
            if (openssl == null)
            {
                Log("[失败] 找不到 openssl.exe（清单将没有签名，发布必失败）");
            }
            else
            {
                _opensslPath = openssl;
                var ok = ReleasePipeline.ProbeTool(openssl, "version", out var output);
                Log(ok ? $"[通过] openssl：{openssl} → {output}" : $"[失败] openssl：{openssl} → {output}");
            }

            var key = Path.Combine(ReleasePipeline.ServerDir, "keys", "updater_priv.pem");
            Log(File.Exists(key) ? $"[通过] 签名私钥存在：{key}" : $"[失败] 签名私钥缺失：{key}");

            Log(File.Exists(ReleasePipeline.PublishScript)
                ? $"[通过] publish.py：{ReleasePipeline.PublishScript}"
                : $"[失败] 找不到 publish.py：{ReleasePipeline.PublishScript}");

            Log(ReleasePipeline.CheckBuildTarget(out var targetError)
                ? "[通过] 构建目标是 StandaloneWindows64"
                : "[失败] " + targetError);

            var scenes = ReleasePipeline.EnabledScenes();
            Log(scenes.Length > 0
                ? $"[通过] 启用场景 {scenes.Length} 个"
                : "[失败] Build Settings 里没有启用场景");

            var current = ReleasePipeline.ReadServerCurrentVersion();
            Log(current != null
                ? $"[通过] server/config.json 可读，currentVersion = {current}"
                : "[失败] 读不到 server/config.json");

            Log("--------------------------------------------------------");
            Repaint();
        }

        // =====================================================================
        // 工具
        // =====================================================================
        private void Fail(string message)
        {
            _phase = Phase.Failed;
            Log("[失败] " + message);
            Debug.LogError("[Release] " + message);
            Repaint();
            EditorUtility.DisplayDialog("发布失败", message, "知道了");
        }

        private void Log(string line)
        {
            _logBuilder.Append(line).Append('\n');
            _logText = _logBuilder.ToString();
            if (_autoScroll) _logScroll.y = float.MaxValue;
        }

        private static void Reveal(string path)
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            EditorUtility.RevealInFinder(path);
        }
    }
}
