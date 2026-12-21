using System;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;

namespace ProjectUpdate
{
    public static class UpdaterConfig
    {
        [Serializable]
        private class Settings
        {
            public string serverUrl = "";
            public string modulus = "";
            public int maxConcurrency = 4;
            public int timeoutSeconds = 10;
        }

        public static string ServerUrl { get; private set; }
        public static int MaxConcurrency { get; private set; }
        public static int RequestTimeoutSeconds { get; private set; }
        internal static string Modulus { get; private set; }
        internal static string EditorGameRoot =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "../Library/ProjectUpdatePreview"));

        // Only load Resources on the main thread. Worker threads use the cached values.
        public static void EnsureLoaded()
        {
            if (!string.IsNullOrEmpty(Modulus)) return;
            var asset = Resources.Load<TextAsset>("ProjectUpdateSettings");
            if (!asset) throw new InvalidOperationException("Missing ProjectUpdateSettings. Run tools/init_project.py first.");
            var cfg = JsonUtility.FromJson<Settings>(asset.text);
            if (cfg == null || !Uri.TryCreate(cfg.serverUrl, UriKind.Absolute, out var url) ||
                (url.Scheme != "https" && url.Scheme != "http") || url.UserInfo != "" ||
                url.Query != "" || url.Fragment != "" ||
                !Regex.IsMatch(cfg.modulus ?? "", @"\A[0-9a-fA-F]{512}\z"))
                throw new InvalidDataException("Invalid ProjectUpdateSettings");
            ServerUrl = cfg.serverUrl.TrimEnd('/');
            MaxConcurrency = Mathf.Clamp(cfg.maxConcurrency, 1, 16);
            RequestTimeoutSeconds = Mathf.Clamp(cfg.timeoutSeconds, 1, 300);
            Modulus = cfg.modulus;
        }

        internal static bool ValidVersion(string version) =>
            Regex.IsMatch(version ?? "", @"\A[0-9]+\.[0-9]+\.[0-9]+\z");
    }
}
