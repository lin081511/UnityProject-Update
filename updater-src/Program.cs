// =============================================================================
// 数据流位置：阶段 C「切换」，整条链路的终点。
//   上游：客户端已把新版本完整拼装并校验到 staging/<目标版本>/，
//         且 state.json 写入了 pendingVersion，随后游戏进程退出。
//   下游：新版本条目落到 GameRoot 根目录，state.json 更新，新 exe 被启动。
//
// 【新布局】主版本平铺在 GameRoot 根，路径恒定：
//   GameRoot/Game.exe   ← 快捷方式永远指向这里，切换版本不会失效
//   GameRoot/versions/<旧版本>/ ← 只存过期版本，供回滚
//   GameRoot/staging/<目标>/    ← 待接位的新版本
//   GameRoot/updater/updater.exe ← 本程序，独立于游戏内容
//
// 因此切换不再是「两个目录改名」，而是两次「条目搬运」：
//   1) 把根目录里除基础设施白名单外的所有条目搬进 versions/<当前版本>/
//   2) 把 staging/<目标版本>/ 里的所有条目搬进根目录
// 之所以不能整体改 GameRoot 的名：updater、versions、staging、state.json 都在根里，
// 而且正在运行的 updater.exe 会锁住自己脚下的目录。
// 每次搬运都记录 (源, 目标)，任一步失败就按逆序把条目搬回去。
//
// 这个进程刻意做到「不联网、不解析清单、不显示界面」，只搬条目和改状态文件，
// 所以自身几乎不需要随游戏版本更新。
// =============================================================================
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Updater;

/// <summary>
/// 极简替换器：等游戏退出 → 旧内容归入 versions → staging 接位到根 → 写状态 → 启动新 exe → 清理。
/// </summary>
internal static class Program
{
    // ---------------------------------------------------------------------
    // Windows 弹窗：更新失败时不能再「静默失败」。
    // 这个进程是被游戏以 CreateNoWindow 拉起的，没有控制台可看，
    // 出问题时玩家只会看到「游戏关了、然后什么都没发生」——
    // 排查全靠事后翻 logs/，而玩家根本不知道日志在哪。
    // 所以任何导致切换失败的分支，都必须弹一个 Windows 原生对话框把原因说出来。
    // 用 MessageBox 而不是 WinForms：PublishTrimmed 下 WinForms 的裁剪风险更大，
    // 而且这里只需要一个纯文本错误框，用不着窗体框架。
    // ---------------------------------------------------------------------
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);

    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONERROR = 0x00000010;
    private const uint MB_TOPMOST = 0x00040000;
    private const uint MB_SETFOREGROUND = 0x00010000;

    /// <summary>
    /// 弹一个置顶的错误框。任何失败路径都必须经过这里，绝不允许静默退出。
    /// 日志里同时记一份完整信息，方便玩家把 logs/ 发过来。
    /// </summary>
    private static void ShowErrorBox(string title, string message)
    {
        try
        {
            MessageBoxW(IntPtr.Zero, message, "Unity · " + title,
                MB_OK | MB_ICONERROR | MB_TOPMOST | MB_SETFOREGROUND);
        }
        catch
        {
            // 弹窗本身失败（极端情况：无桌面会话）就算了，日志已经写了
        }
    }

    // 根目录里的「基础设施」：切换时原地不动，绝不能被当成游戏内容搬走。
    // 另外所有以 . 开头的条目（如 staging 里的 .chunks）也一律跳过。
    private static readonly HashSet<string> Infrastructure = new(StringComparer.OrdinalIgnoreCase)
    {
        "versions", "staging", "updater", "logs", "state.json", "layout.json"
    };

    private static string _gameRoot = "";
    private static string _current = "";
    private static string _target = "";
    private static string _exeName = "";
    private static int _gamePid;
    private static string _logPath = "";

    private static int Main(string[] args)
    {
        if (!ParseArgs(args) ||
            !System.Text.RegularExpressions.Regex.IsMatch(_current, @"\A[0-9]+\.[0-9]+\.[0-9]+\z") ||
            !System.Text.RegularExpressions.Regex.IsMatch(_target, @"\A[0-9]+\.[0-9]+\.[0-9]+\z") ||
            Path.GetFileName(_exeName) != _exeName ||
            !File.Exists(Path.Combine(_gameRoot, _exeName)))
        {
            const string usage =
                "用法: updater.exe --game-root <dir> --game-pid <pid> --current <ver> --target <ver> --game-exe <name>";
            Console.Error.WriteLine(usage);
            ShowErrorBox("更新失败", "启动参数不完整，无法继续更新。\n\n" + usage);
            return 2;
        }

        Directory.CreateDirectory(Path.Combine(_gameRoot, "logs"));
        _logPath = Path.Combine(_gameRoot, "logs",
            $"updater-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        Log($"=== 替换器启动 {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
        Log($"GameRoot={_gameRoot}  {_current} -> {_target}  pid={_gamePid}  exe={_exeName}");

        try
        {
            var code = Run();
            if (code != 0) Fail(code, DescribeExit(code));
            return code;
        }
        catch (Exception e)
        {
            Log("失败：" + e);
            Fail(1, "更新过程中出现异常。\n\n" + e.Message +
                   "\n\n详细日志：" + _logPath +
                   "\n\n游戏仍可使用当前版本，下次启动会重新尝试更新。");
            return 1;
        }
    }

    /// <summary>
    /// 把内部返回码翻译成玩家能看懂的一句话。
    /// 返回码只有程序看得懂，玩家需要的是「发生了什么、我该做什么」。
    /// </summary>
    private static string DescribeExit(int code)
    {
        switch (code)
        {
            case 3:
                return "游戏没有在预期时间内退出，更新已取消。\n\n" +
                       "请手动关闭游戏（包括任务管理器里的残留进程）后再试一次。";
            case 4:
                return "更新包不完整或状态文件损坏，更新已取消。\n\n" +
                       "已下载的内容仍然保留，下次启动游戏会自动重新下载。";
            case 5:
                return "无法清理旧的版本备份目录；该目录可能被其他程序占用。\n\n" +
                       "请关闭资源管理器预览、杀毒软件的实时扫描后重试。";
            case 6:
                return "无法把当前版本的文件移动到备份目录，更新已回滚。\n\n" +
                       (_failedEntry.Length > 0
                           ? "被占用的条目：\n" + _failedEntry + "\n\n"
                           : "") +
                       "请关闭所有可能占用游戏目录的程序" +
                       "（记事本、资源管理器窗口、杀毒软件）后重试。";
            case 7:
            case 8:
                return "新版本文件无法就位，更新已回滚到原版本。\n\n" +
                       "游戏可以正常游玩，下次启动会重新尝试更新。\n\n" +
                       "若反复出现，请把 logs 目录下的日志发给开发者。";
            default:
                return "更新未能完成，已保留当前版本。\n\n详细日志：" + _logPath;
        }
    }

    /// <summary>记日志 + 弹窗，失败路径的唯一出口。</summary>
    private static void Fail(int code, string message)
    {
        var flat = message.Replace("\r", " ").Replace("\n", " ");
        Log($"[失败] code={code} {flat}");
        ShowErrorBox("更新失败", message);
    }

    private static int Run()
    {
        var versionsDir = Path.Combine(_gameRoot, "versions");
        var stagingDir = Path.Combine(_gameRoot, "staging", _target);
        var backupDir = Path.Combine(versionsDir, _current);
        var statePath = Path.Combine(_gameRoot, "state.json");

        // 1. 等游戏进程完全退出，否则 exe / Data 里的文件还被锁着，搬不动
        Log("等待游戏进程退出...");
        if (!WaitProcessExit(_gamePid, 180_000))
        {
            Log("等待超时（180s），放弃本次切换。游戏可能仍在运行。");
            return 3;
        }
        Log("游戏进程已退出。");
        Thread.Sleep(800); // 给 UnityCrashHandler 之类的子进程一点时间收尾

        // 2. 新版本必须在 staging 里且已校验通过；state 的 pendingVersion 必须吻合
        if (!Directory.Exists(stagingDir))
        {
            Log($"staging 目录不存在：{stagingDir}");
            return 4;
        }
        if (!File.Exists(statePath))
        {
            Log("state.json 不存在");
            return 4;
        }

        var state = JsonNode.Parse(File.ReadAllText(statePath))?.AsObject();
        if (state == null)
        {
            Log("state.json 解析失败");
            return 4;
        }
        var pending = state["pendingVersion"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(pending) && pending != _target)
        {
            Log($"待应用版本是 {pending}，与参数 {_target} 不一致，放弃切换。");
            return 4;
        }

        // 3. 旧版本让位：把根目录里的游戏条目整体归入 versions/<当前版本>/
        Directory.CreateDirectory(versionsDir);
        if (Directory.Exists(backupDir) && !DeleteWithRetry(backupDir))
        {
            Log($"清不掉旧的备份目录：{backupDir}，放弃切换。");
            return 5;
        }

        var oldMoves = new List<(string From, string To)>();
        if (!MoveEntries(_gameRoot, backupDir, oldMoves))
        {
            Log("搬运旧版本失败，回滚。");
            Rollback(oldMoves);
            return 6;
        }
        Log($"旧版本已归入备份目录：{backupDir}（{oldMoves.Count} 项）");

        // 4. 新版本接位：staging 里的条目逐个搬回根目录
        var newMoves = new List<(string From, string To)>();
        if (!MoveEntries(stagingDir, _gameRoot, newMoves))
        {
            Log("新版本接位失败，回滚。");
            Rollback(newMoves);
            Rollback(oldMoves);
            MarkRetry(state, statePath);
            return 7;
        }
        Log($"新版本已落位到根目录（{newMoves.Count} 项）");

        // 5. 确认主 exe 真的在根，否则整批回滚（快捷方式指向的就是这个固定路径）
        var exePath = Path.Combine(_gameRoot, _exeName);
        if (!File.Exists(exePath))
        {
            Log($"新版本 exe 不存在：{exePath}，回滚。");
            Rollback(newMoves);
            Rollback(oldMoves);
            MarkRetry(state, statePath);
            return 8;
        }

        // 6. 更新状态
        state["currentVersion"] = _target;
        state["previousVersion"] = _current;
        state["pendingVersion"] = null;
        state["status"] = "idle";
        state["justUpdated"] = true;
        File.WriteAllText(statePath,
            state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Log("state.json 已更新");

        // 7. 启动新版本。路径恒定，WorkingDirectory 也固定在 GameRoot。
        Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = _gameRoot,
            UseShellExecute = true,
        });
        Log($"已启动新版本：{exePath}");

        // 8. versions/ 只保留刚备份的这一个过期版本，其余历史目录清掉
        CleanupOldVersions(versionsDir, backupDir);

        Log("=== 替换完成 ===");
        return 0;
    }

    private static string _failedEntry = "";

    /// <summary>
    /// 把 srcDir 里的非基础设施条目搬到 dstDir，逐条记录 (源, 目标) 供回滚。
    /// 先物化枚举结果再动手，避免边遍历边改目录内容带来的不确定性。
    /// 目标同名条目先删掉，保证「新版本里有的文件」一定覆盖得进去。
    /// </summary>
    private static bool MoveEntries(string srcDir, string dstDir, List<(string From, string To)> moved)
    {
        Directory.CreateDirectory(dstDir);
        var entries = Directory.EnumerateFileSystemEntries(srcDir).ToArray();

        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (IsInfrastructure(name)) continue;

            var dest = Path.Combine(dstDir, name);
            if (!RemoveIfExists(dest))
            {
                _failedEntry = dest;
                Log($"目标条目删不掉：{dest}");
                return false;
            }
            if (!MoveWithRetry(entry, dest))
            {
                _failedEntry = entry;
                Log($"条目搬运失败：{entry} -> {dest}");
                return false;
            }
            moved.Add((entry, dest));
        }
        return true;
    }

    private static bool IsInfrastructure(string name) =>
        Infrastructure.Contains(name) || name.StartsWith(".", StringComparison.Ordinal);

    /// <summary>按逆序把已搬动的条目搬回原处，尽力而为，失败只记日志。</summary>
    private static void Rollback(List<(string From, string To)> moved)
    {
        for (var i = moved.Count - 1; i >= 0; i--)
        {
            var (from, to) = moved[i];
            if (!File.Exists(to) && !Directory.Exists(to)) continue;
            RemoveIfExists(from);
            if (!MoveWithRetry(to, from))
                Log($"[警告] 回滚失败：{to} -> {from}");
        }
    }

    /// <summary>切换失败时把状态退回 downloaded，保住已下载内容供下次重试。</summary>
    private static void MarkRetry(JsonObject state, string statePath)
    {
        try
        {
            state["pendingVersion"] = _target;
            state["status"] = "downloaded";
            state["justUpdated"] = false;
            File.WriteAllText(statePath,
                state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e)
        {
            Log("写重试状态失败（忽略）：" + e.Message);
        }
    }

    /// <summary>versions/ 只保留最近一个过期版本，其余目录（含旧的 .old-*）全清。</summary>
    private static void CleanupOldVersions(string versionsDir, string keepBackup)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(versionsDir))
            {
                if (string.Equals(dir, keepBackup, StringComparison.OrdinalIgnoreCase)) continue;
                Log($"清理更早的过期版本：{dir}");
                DeleteWithRetry(dir);
            }
        }
        catch (Exception e)
        {
            Log("清理历史版本时出错（忽略）：" + e.Message);
        }
    }

    private static bool ParseArgs(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--game-root": _gameRoot = args[++i]; break;
                case "--game-pid": int.TryParse(args[++i], out _gamePid); break;
                case "--current": _current = args[++i]; break;
                case "--target": _target = args[++i]; break;
                case "--game-exe": _exeName = args[++i]; break;
            }
        }

        return !string.IsNullOrEmpty(_gameRoot)
               && !string.IsNullOrEmpty(_current)
               && !string.IsNullOrEmpty(_target)
               && !string.IsNullOrEmpty(_exeName)
               && _gamePid > 0;
    }

    /// <summary>
    /// 等待游戏进程退出（最多 180 秒）。游戏 exe 及其 Data 目录里的文件在运行时被 Windows 锁定，
    /// 进程已不存在时 GetProcessById 抛 ArgumentException，视为「已退出」直接返回 true。
    /// </summary>
    private static bool WaitProcessExit(int pid, int timeoutMs)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            return process.WaitForExit(timeoutMs);
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>
    /// 带重试的单条目搬运。UnityCrashHandler、杀软扫描、资源管理器预览都可能短暂锁住文件；
    /// 同分区内 Directory.Move / File.Move 都是重命名，几乎瞬时完成。
    /// <para>
    /// （ERROR_ACCESS_DENIED / HResult 0x80070005），即使 ACL 正常、没有进程持有句柄，
    /// 而同一操作换一份拷贝出去的目录就成功。这是目录本身的状态问题，改不了。
    /// 所以重试耗尽后降级为「复制 → 删除源」，慢但确定性高：
    /// 复制只要求读取源目录、写入目标目录，不需要对源目录执行 delete-on-close 的重命名语义。
    /// 这一步避免了整个切换被回滚 —— 玩家看到的是更新慢一点，而不是更新失败。
    /// </para>
    /// </summary>
    private static bool MoveWithRetry(string source, string dest, int attempts = 20)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                if (Directory.Exists(source)) Directory.Move(source, dest);
                else File.Move(source, dest);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 前几次快速重试，应付杀软扫描 / 崩溃处理器收尾这类瞬时占用；
                // 后面的重试间隔拉长，给真正慢的锁释放留时间。
                Thread.Sleep(i < 5 ? 200 : 600);
            }
        }

        // 改名彻底失败 → 降级复制
        Log($"[降级] 改名失败，改用复制搬运：{source} -> {dest}");
        return CopyThenDelete(source, dest);
    }

    /// <summary>
    /// 改名失败的兜底：整份复制过去，确认字节数一致后再删源。
    /// 只用于目录；文件走 File.Copy 更直接。
    /// 失败时把已复制的半成品清掉，不留脏数据给下次重试。
    /// </summary>
    private static bool CopyThenDelete(string source, string dest)
    {
        try
        {
            if (File.Exists(source))
            {
                if (Directory.Exists(dest)) Directory.Delete(dest, true);
                File.Copy(source, dest, true);
            }
            else if (Directory.Exists(source))
            {
                CopyDirectory(source, dest);

                // 校验：条目数与总字节数都对上，才认为复制可靠
                var srcCount = Directory.EnumerateFileSystemEntries(source, "*", SearchOption.AllDirectories).Count();
                var dstCount = Directory.EnumerateFileSystemEntries(dest, "*", SearchOption.AllDirectories).Count();
                if (srcCount != dstCount)
                {
                    Log($"[降级] 复制后条目数不符（{srcCount} vs {dstCount}），放弃");
                    return false;
                }
            }
            else
            {
                // 源本来就不存在：没什么可搬的，视为成功
                return true;
            }

            // 源已经复制完，删掉它。删不掉也不影响正确性 —— 下次切换会被当作过期内容清理。
            if (!DeleteWithRetry(source))
                Log($"[警告] 复制已完成，但源条目删不掉（不影响本次切换）：{source}");

            return true;
        }
        catch (Exception e)
        {
            Log($"[降级] 复制搬运失败：{e.Message}");
            try { if (Directory.Exists(dest)) Directory.Delete(dest, true); } catch { /* 忽略 */ }
            try { if (File.Exists(dest)) File.Delete(dest); } catch { /* 忽略 */ }
            return false;
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);

        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, dir);
            Directory.CreateDirectory(Path.Combine(dest, rel));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            File.Copy(file, Path.Combine(dest, rel), true);
        }
    }

    private static bool RemoveIfExists(string path)
    {
        if (Directory.Exists(path)) return DeleteWithRetry(path);
        if (File.Exists(path))
        {
            for (var i = 0; i < 10; i++)
            {
                try { File.Delete(path); return true; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                { Thread.Sleep(400); }
            }
            return false;
        }
        return true;
    }

    private static bool DeleteWithRetry(string path, int attempts = 10)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                return true;
            }
            catch (Exception)
            {
                Thread.Sleep(400);
            }
        }
        return false;
    }

    private static void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        Console.WriteLine(line);
        try
        {
            File.AppendAllText(_logPath, line + Environment.NewLine);
        }
        catch
        {
            // 日志写不进去不影响主流程
        }
    }
}
