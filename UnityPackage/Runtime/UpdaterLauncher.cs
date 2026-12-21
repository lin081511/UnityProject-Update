using System;
using System.Diagnostics;
using System.IO;
using UnityEngine;

namespace ProjectUpdate
{
    /// <summary>
    /// 拉起外部替换器并退出游戏（方案 5.1 第 5 步）。
    /// 运行中的进程没法替换自己的文件，所以切换动作必须交给独立进程。
    /// </summary>
    public static class UpdaterLauncher
    {
        /// <summary>当前 exe 名称：Game_Data 去掉 _Data 后缀。</summary>
        public static string ResolveExeName()
        {
            var dataDirName = Path.GetFileName(Application.dataPath);
            const string suffix = "_Data";
            if (!string.IsNullOrEmpty(dataDirName) && dataDirName.EndsWith(suffix, StringComparison.Ordinal))
                return dataDirName.Substring(0, dataDirName.Length - suffix.Length) + ".exe";
            return Application.productName + ".exe";
        }

        public static bool Launch(string gameRoot, string currentVersion, string targetVersion, string exeName)
        {
            var updaterExe = Path.Combine(gameRoot, "updater", "updater.exe");
            if (!File.Exists(updaterExe))
            {
                UnityEngine.Debug.LogError($"[Update] 找不到替换器：{updaterExe}");
                return false;
            }

            var args = $"--game-root \"{gameRoot}\" " +
                       $"--game-pid {Process.GetCurrentProcess().Id} " +
                       $"--current \"{currentVersion}\" " +
                       $"--target \"{targetVersion}\" " +
                       $"--game-exe \"{exeName}\"";

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = updaterExe,
                    Arguments = args,
                    WorkingDirectory = Path.GetDirectoryName(updaterExe) ?? gameRoot,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                Process.Start(psi);
                UnityEngine.Debug.Log($"[Update] 已启动替换器，等待游戏退出后切换版本。命令：{args}");
                return true;
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogError($"[Update] 启动替换器失败：{e}");
                return false;
            }
        }

        public static void QuitGame()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }
    }
}
