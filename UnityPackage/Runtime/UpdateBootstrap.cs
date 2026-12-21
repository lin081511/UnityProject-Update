using System;
using System.Threading;
using UnityEngine;

namespace ProjectUpdate
{
    // Optional, self-contained prompt. Projects with their own UI can call UpdateFlow directly.
    [DisallowMultipleComponent]
    public sealed class UpdateBootstrap : MonoBehaviour
    {
        public bool checkOnStart = true;
        public bool showPreviewInEditor = true;
        private UpdateCheckResult pending;
        private CancellationTokenSource lifetime;
        private string status;
        private bool busy;
        private long received;
        private volatile float assembled;
        private Vector2 scroll;

        private void Awake() => lifetime = new CancellationTokenSource();
        private void Start() { if (checkOnStart) Check(); }
        private void OnDestroy() { lifetime?.Cancel(); lifetime?.Dispose(); }

        public async void Check()
        {
            if (busy || pending != null || (Application.isEditor && !showPreviewInEditor)) return;
            busy = true;
            try
            {
                var result = await UpdateFlow.ProbeAsync();
                if (!this) return;
                if (!result.HasUpdate) { Debug.Log("[Update] " + result.Message); return; }
                result.Scan = await UpdateFlow.ScanAsync(result.Manifest, result.CurrentVersion);
                if (!this || result.Scan == null) return;
                pending = result;
                status = null;
            }
            catch (Exception ex) { Debug.LogWarning("[Update] " + ex.Message); }
            finally { busy = false; }
        }

        public async void Install()
        {
            if (busy || pending == null || Application.isEditor) return;
            busy = true;
            received = 0;
            assembled = 0;
            try
            {
                await UpdateFlow.StageAsync(pending.Manifest, pending.Scan,
                    bytes => Interlocked.Add(ref received, bytes), value => assembled = value,
                    text => status = text, lifetime.Token);
                if (this && !UpdateFlow.ApplyAndRestart(pending.Manifest))
                    throw new InvalidOperationException("Check updater/updater.exe and the installed version.");
            }
            catch (OperationCanceledException) { busy = false; }
            catch (Exception ex) { status = ex.Message; busy = false; }
        }

        private void OnGUI()
        {
            if (pending == null) return;
            var w = Mathf.Min(Screen.width - 24, 480);
            var h = Mathf.Min(Screen.height - 24, 240);
            GUILayout.BeginArea(new Rect((Screen.width-w)/2, (Screen.height-h)/2, w, h), GUI.skin.window);
            GUILayout.Label("Update   " + pending.CurrentVersion + "  →  " + pending.LatestVersion);
            scroll = GUILayout.BeginScrollView(scroll);
            GUILayout.Label(status ?? UpdateFlow.DescribeScan(pending));
            if (busy) GUILayout.Label(GamePaths.Human(Interlocked.Read(ref received)) + " / " +
                GamePaths.Human(pending.Scan.DownloadBytes) + "   " + assembled.ToString("P0"));
            else if (pending.Manifest.Notes != null)
                GUILayout.Label(pending.Manifest.Notes.Title + "  " + pending.Manifest.Notes.Notes, new GUIStyle(GUI.skin.label) { richText = false, wordWrap = true });
            GUILayout.EndScrollView();
            if (!busy)
            {
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(Application.isEditor ? "Close preview" : "Later")) pending = null;
                if (!Application.isEditor && GUILayout.Button("Update and restart")) Install();
                GUILayout.EndHorizontal();
            }
            GUILayout.EndArea();
        }
    }
}
