using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AgyClaudeStyle.Watcher
{
    internal class AttachedEntry
    {
        public CdpSession Session;
        public string BootstrapScriptId;
        public string ConfigScriptId;
        public string Title;
        public string Url;
        public bool IsMainPage;
    }

    internal static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        private static readonly object LogLock = new object();
        private static string _baseDir;
        private static string _logFile;
        private static string _pidFile;
        private static bool _isWatch;
        private static bool _noDesktop = false;
        private static int _pollMs = 2000;

        private static bool IsTempTestDir(string dir)
        {
            try
            {
                string full = Path.GetFullPath(dir).TrimEnd('\\', '/');
                string tmp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/');
                return full.StartsWith(tmp, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            try { Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null); } catch { }
            string mode = "watch";
            string customDir = null;
            int? overridePort = null;
            string outFile = null;
            bool exitOnHostCloseFlag = false;
            bool relaunchFlag = false;
            bool replaceFlag = false;
            int? parentPid = null;
            int startupGraceSeconds = CdpHelper.DefaultStartupGraceSeconds;

            string envPpid = Environment.GetEnvironmentVariable("AG_PARENT_PID");
            if (!string.IsNullOrEmpty(envPpid))
            {
                int parsedPpid;
                if (int.TryParse(envPpid.Trim(), out parsedPpid) && parsedPpid > 0) parentPid = parsedPpid;
            }

            string envGrace = Environment.GetEnvironmentVariable("AG_STARTUP_GRACE_SEC");
            if (!string.IsNullOrEmpty(envGrace))
            {
                int parsedGrace;
                if (int.TryParse(envGrace.Trim(), out parsedGrace) && parsedGrace > 0) startupGraceSeconds = parsedGrace;
            }

            string envPoll = Environment.GetEnvironmentVariable("AG_WATCH_POLL_MS");
            if (!string.IsNullOrEmpty(envPoll))
            {
                int parsedPoll;
                if (int.TryParse(envPoll.Trim(), out parsedPoll) && parsedPoll > 0)
                {
                    _pollMs = Math.Max(100, Math.Min(10000, parsedPoll));
                }
            }

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--watch") mode = "watch";
                else if (a == "--once") mode = "once";
                else if (a == "--remove") mode = "remove";
                else if (a == "--launch") mode = "launch";
                else if (a == "--no-desktop") _noDesktop = true;
                else if (a == "--relaunch") relaunchFlag = true;
                else if (a == "--replace") replaceFlag = true;
                else if (a == "--exit-on-host-close") exitOnHostCloseFlag = true;
                else if (a == "--parent-pid" && i + 1 < args.Length)
                {
                    int pp;
                    if (int.TryParse(args[++i], out pp) && pp > 0) parentPid = pp;
                }
                else if (a.StartsWith("--parent-pid=", StringComparison.Ordinal))
                {
                    int pp;
                    if (int.TryParse(a.Substring("--parent-pid=".Length), out pp) && pp > 0) parentPid = pp;
                }
                else if (a == "--dir" && i + 1 < args.Length) customDir = args[++i];
                else if (a.StartsWith("--dir=", StringComparison.Ordinal)) customDir = a.Substring("--dir=".Length);
                else if (a == "--cdp-port" && i + 1 < args.Length)
                {
                    int p;
                    if (int.TryParse(args[++i], out p) && p > 0) overridePort = p;
                }
                else if (a.StartsWith("--cdp-port=", StringComparison.Ordinal))
                {
                    int p;
                    if (int.TryParse(a.Substring("--cdp-port=".Length), out p) && p > 0) overridePort = p;
                }
                else if (a == "--out" && i + 1 < args.Length) outFile = args[++i];
                else if (a == "--startup-grace" && i + 1 < args.Length)
                {
                    int sg;
                    if (int.TryParse(args[++i], out sg) && sg > 0) startupGraceSeconds = sg;
                }
                else if (a.StartsWith("--startup-grace=", StringComparison.Ordinal))
                {
                    int sg;
                    if (int.TryParse(a.Substring("--startup-grace=".Length), out sg) && sg > 0) startupGraceSeconds = sg;
                }
            }

            _baseDir = Path.GetFullPath(string.IsNullOrEmpty(customDir) ? AppDomain.CurrentDomain.BaseDirectory : customDir).TrimEnd('\\', '/');
            _logFile = Path.Combine(_baseDir, "watch.log");
            _pidFile = Path.Combine(_baseDir, ".watch.pid");
            _isWatch = (mode == "watch" || mode == "launch");

            try
            {
                if (mode == "once")
                {
                    return RunOnceAsync(overridePort, outFile).GetAwaiter().GetResult();
                }
                if (mode == "remove")
                {
                    return RunRemoveAsync(overridePort, outFile).GetAwaiter().GetResult();
                }
                if (mode == "launch")
                {
                    return RunLaunchAndWatchAsync(overridePort, relaunchFlag, replaceFlag, parentPid, startupGraceSeconds, outFile).GetAwaiter().GetResult();
                }
                return RunWatchAsync(overridePort, exitOnHostCloseFlag, parentPid, exitOnHostCloseFlag, startupGraceSeconds, replaceFlag, false).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log("[!] Fatal error: " + ex.Message);
                WriteResult(outFile, false, ex.Message, null);
                if (mode == "launch")
                {
                    ShowLaunchErrorUiIfAllowed(outFile, ex.Message);
                }
                return 1;
            }
        }

        private static void ShowLaunchErrorUiIfAllowed(string outFile, string message)
        {
            if (!string.IsNullOrEmpty(outFile)) return;
            if (string.Equals(Environment.GetEnvironmentVariable("AGY_CS_NO_UI"), "1", StringComparison.Ordinal)) return;
            try
            {
                MessageBoxW(IntPtr.Zero, message ?? "启动失败", "AGY Pet", 0x00000010u);
            }
            catch { }
        }

        private static void Log(string line)
        {
            if (!_isWatch) return;
            lock (LogLock)
            {
                try
                {
                    FileInfo fi = new FileInfo(_logFile);
                    if (fi.Exists && fi.Length > 1024 * 1024)
                    {
                        File.WriteAllText(_logFile, "", new UTF8Encoding(false));
                    }
                    string entry = string.Format("[{0}] {1}\n", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), line);
                    byte[] bytes = new UTF8Encoding(false).GetBytes(entry);
                    using (FileStream fs = new FileStream(_logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                    }
                }
                catch { }
            }
        }

        private static void WriteResult(string outFile, bool ok, string message, List<string> pages)
        {
            if (string.IsNullOrEmpty(outFile)) return;
            try
            {
                Dictionary<string, object> res = new Dictionary<string, object>(StringComparer.Ordinal);
                res["ok"] = ok;
                res["message"] = message ?? "";
                if (pages != null) res["pages"] = pages;
                File.WriteAllText(outFile, MiniJson.Stringify(res, true), new UTF8Encoding(false));
            }
            catch { }
        }

        public static string GetDirHash(string dir)
        {
            return CdpHelper.ComputeHash(Path.GetFullPath(dir).TrimEnd('\\', '/').ToLowerInvariant());
        }

        private static int? ReadPidFile()
        {
            try
            {
                if (!File.Exists(_pidFile)) return null;
                int pid;
                if (int.TryParse(File.ReadAllText(_pidFile, Encoding.UTF8).Trim(), out pid) && pid > 0) return pid;
            }
            catch { }
            return null;
        }

        private static void ReleasePidFile(int selfPid)
        {
            try
            {
                int? current = ReadPidFile();
                if (current.HasValue && current.Value == selfPid)
                {
                    File.Delete(_pidFile);
                }
            }
            catch { }
        }

        private static async Task<int> RunOnceAsync(int? overridePort, string outFile)
        {
            PluginManifest manifest = PluginManifest.Load(_baseDir);
            int? port = CdpHelper.ReadPort(overridePort);
            if (!port.HasValue)
            {
                bool running = CdpHelper.GetAntigravityProcessIds().Count > 0;
                WriteResult(outFile, false, CdpHelper.CdpUnavailableMessage(running, null), null);
                return 1;
            }

            List<CdpPageInfo> pages;
            try
            {
                pages = await CdpHelper.ListPagesAsync(port.Value).ConfigureAwait(false);
            }
            catch
            {
                bool running = CdpHelper.GetAntigravityProcessIds().Count > 0;
                WriteResult(outFile, false, CdpHelper.CdpUnavailableMessage(running, port), null);
                return 1;
            }
            if (pages.Count == 0)
            {
                WriteResult(outFile, false, "未找到 Antigravity 窗口页面", null);
                return 1;
            }

            string expr = CdpHelper.BuildInjectExpression(_baseDir, manifest);
            List<string> injectedTitles = new List<string>();
            for (int i = 0; i < pages.Count; i++)
            {
                CdpPageInfo page = pages[i];
                using (CdpSession session = await CdpSession.ConnectAsync(page.WebSocketDebuggerUrl, 4000).ConfigureAwait(false))
                {
                    await session.EvaluateAsync(expr, false).ConfigureAwait(false);
                    injectedTitles.Add(CdpHelper.ShortTitle(page));
                }
            }
            WriteResult(outFile, true, "injected " + injectedTitles.Count + " page(s)", injectedTitles);
            return 0;
        }

        private static async Task<int> RunRemoveAsync(int? overridePort, string outFile)
        {
            PluginManifest manifest = null;
            try
            {
                if (File.Exists(Path.Combine(_baseDir, "manifest.json")))
                {
                    manifest = PluginManifest.Load(_baseDir);
                }
            }
            catch { }
            StopRunningWatcherInDir(_baseDir);

            int? port = CdpHelper.ReadPort(overridePort);
            List<string> cleaned = new List<string>();
            string removeExpr = manifest != null ? manifest.RemoveExpression : null;
            if (port.HasValue && !string.IsNullOrEmpty(removeExpr))
            {
                try
                {
                    List<CdpPageInfo> pages = await CdpHelper.ListPagesAsync(port.Value).ConfigureAwait(false);
                    for (int i = 0; i < pages.Count; i++)
                    {
                        CdpPageInfo page = pages[i];
                        try
                        {
                            using (CdpSession session = await CdpSession.ConnectAsync(page.WebSocketDebuggerUrl, 3000).ConfigureAwait(false))
                            {
                                await session.EvaluateAsync(removeExpr, false).ConfigureAwait(false);
                                cleaned.Add(CdpHelper.ShortTitle(page));
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
            WriteResult(outFile, true, "removed from " + cleaned.Count + " page(s)", cleaned);
            return 0;
        }

        private static void StopRunningWatcherInDir(string dir)
        {
            string pidFile = Path.Combine(dir, ".watch.pid");
            int? pid = null;
            try
            {
                if (File.Exists(pidFile))
                {
                    int p;
                    if (int.TryParse(File.ReadAllText(pidFile, Encoding.UTF8).Trim(), out p) && p > 0) pid = p;
                }
            }
            catch { }

            int selfPid = Process.GetCurrentProcess().Id;
            if (pid.HasValue && pid.Value != selfPid)
            {
                CdpHelper.WatcherPidClassification cls = CdpHelper.ClassifyWatcherPid(pid.Value, dir);
                if (cls.Status == CdpHelper.WatcherPidStatus.Unknown)
                {
                    // Fail closed: cannot verify process ownership, refuse to signal/kill or delete .watch.pid.
                    return;
                }
                if (cls.Status == CdpHelper.WatcherPidStatus.Dead || cls.Status == CdpHelper.WatcherPidStatus.Foreign)
                {
                    try { if (File.Exists(pidFile)) File.Delete(pidFile); } catch { }
                    return;
                }

                string hash = GetDirHash(dir);
                try
                {
                    using (EventWaitHandle stopEvt = EventWaitHandle.OpenExisting("Local\\AGYClaudeStyleStop_" + hash))
                    {
                        stopEvt.Set();
                    }
                }
                catch { }

                try
                {
                    using (Process proc = Process.GetProcessById(pid.Value))
                    {
                        if (!proc.WaitForExit(1500))
                        {
                            proc.Kill();
                            proc.WaitForExit(1500);
                        }
                    }
                }
                catch { }
            }
            try { if (File.Exists(pidFile)) File.Delete(pidFile); } catch { }
        }

        private static bool GetConfigBool(Dictionary<string, object> cfg, string key, bool fallback)
        {
            object v;
            if (cfg != null && cfg.TryGetValue(key, out v) && v is bool)
            {
                return (bool)v;
            }
            return fallback;
        }

        private static async Task<int> RunLaunchAndWatchAsync(
            int? overridePort,
            bool relaunchFlag,
            bool replaceExisting,
            int? parentPid,
            int startupGraceSeconds,
            string outFile)
        {
            PluginManifest manifest = PluginManifest.Load(_baseDir);
            Dictionary<string, object> initCfg = CdpHelper.ReadConfig(_baseDir, manifest);
            bool allowRelaunch = relaunchFlag || GetConfigBool(initCfg, "autoRelaunchWithCdp", true);

            EnsureAntigravityResult res = await CdpHelper.EnsureAntigravityWithCdpAsync(null, allowRelaunch, overridePort, 8000).ConfigureAwait(false);
            if (!res.Ok)
            {
                Log("[!] " + res.Message);
                WriteResult(outFile, false, res.Message, null);
                ShowLaunchErrorUiIfAllowed(outFile, res.Message);
                return 1;
            }

            string launchSummary = string.Format("[▶] 启动完成 ({0}): {1}", res.Action, res.Message);
            return await RunWatchAsync(overridePort, true, parentPid, true, startupGraceSeconds, replaceExisting, true, launchSummary).ConfigureAwait(false);
        }

        private static async Task<int> RunWatchAsync(
            int? overridePort,
            bool exitOnHostCloseFlag,
            int? parentPid,
            bool startupGraceEnabled,
            int startupGraceSeconds,
            bool replaceExisting,
            bool waitForLock,
            string initialLog = null)
        {
            string dirHash = GetDirHash(_baseDir);
            if (replaceExisting)
            {
                StopRunningWatcherInDir(_baseDir);
            }

            string mutexName = "Local\\AGYClaudeStyleWatcher_" + dirHash;
            Mutex mutex = new Mutex(false, mutexName);
            bool hasMutex = false;
            try
            {
                try
                {
                    hasMutex = mutex.WaitOne(waitForLock ? 1500 : 0, false);
                }
                catch (AbandonedMutexException)
                {
                    hasMutex = true;
                }

                if (!hasMutex)
                {
                    return 0;
                }

                int selfPid = Process.GetCurrentProcess().Id;
                int? existingPid = ReadPidFile();
                if (existingPid.HasValue && existingPid.Value != selfPid)
                {
                    CdpHelper.WatcherPidClassification cls = CdpHelper.ClassifyWatcherPid(existingPid.Value, _baseDir);
                    if (cls.Status == CdpHelper.WatcherPidStatus.Unknown)
                    {
                        Log(string.Format("[!] 无法验证 .watch.pid 进程归属 (PID {0})，出于安全策略拒绝覆盖锁文件", existingPid.Value));
                        return 1;
                    }
                    if (cls.Status == CdpHelper.WatcherPidStatus.Owned)
                    {
                        Log(string.Format("[*] 检测到同目录守护进程已在运行 (PID {0})，退出重复实例", existingPid.Value));
                        return 0;
                    }
                }

                File.WriteAllText(_pidFile, selfPid.ToString(), new UTF8Encoding(false));
                // 滚动备份上一次的 watch.log 至 watch.prev.log，避免重启后丢失卡死/切号现场日志
                try
                {
                    if (File.Exists(_logFile))
                    {
                        FileInfo logFi = new FileInfo(_logFile);
                        if (logFi.Length > 0)
                        {
                            string prevLog = Path.Combine(_baseDir, "watch.prev.log");
                            try { File.Copy(_logFile, prevLog, true); } catch { }
                        }
                    }
                    File.WriteAllText(_logFile, "", new UTF8Encoding(false));
                }
                catch { }
                if (!string.IsNullOrEmpty(initialLog))
                {
                    Log(initialLog);
                }

                PluginManifest manifest = PluginManifest.Load(_baseDir);
                Dictionary<string, object> initCfg = CdpHelper.ReadConfig(_baseDir, manifest);
                bool cfgAutoRelaunch = GetConfigBool(initCfg, "autoRelaunchWithCdp", true);
                bool cfgExitOnHostClose = GetConfigBool(initCfg, "exitOnHostClose", false);
                try
                {
                    string[] oldExes = Directory.GetFiles(_baseDir, "agy-*-watcher.exe.old*");
                    for (int oi = 0; oi < oldExes.Length; oi++)
                    {
                        try { File.Delete(oldExes[oi]); } catch { }
                    }
                }
                catch { }
                Log(string.Format("[*] AGY Pet (agy-pet) {0}启动 (PID {1})，每 {2}ms 检查一次窗口",
                    exitOnHostCloseFlag ? "托管监听模式" : "守护模式", selfPid, _pollMs));

                ConcurrentDictionary<string, AttachedEntry> attached = new ConcurrentDictionary<string, AttachedEntry>(StringComparer.Ordinal);
                object activateLock = new object();
                string pendingActivateCid = "";
                string pendingActivateTitle = "";
                string pendingActivateWinTitle = "";
                DateTime pendingActivateUntilUtc = DateTime.MinValue;
                DateTime lastBlankRecoverUtc = DateTime.MinValue;
                ManualResetEventSlim wakePollEvent = new ManualResetEventSlim(false);

                Func<CdpSession, Task<string>> probeWindowStateAsync = async (sess) =>
                {
                    if (sess == null || sess.IsClosed) return "closed";
                    const string probeJs = "(() => { try { "
                        + "const ready = !!document.querySelector('[data-testid=\"conversation-view\"], [data-testid=\"agent-input-box\"], [data-testid=\"conversation-row-sidebar\"], [data-testid=\"home-greeting\"], [data-testid=\"new-conversation-button\"], .agy-home'); "
                        + "if (ready) return 'ready'; "
                        + "const txt = (document.body && document.body.innerText || '').trim(); "
                        + "const inter = document.querySelectorAll('button, input, textarea, a[href], [role=\"dialog\"]').length; "
                        + "return (document.readyState === 'complete' && txt.length === 0 && inter === 0) ? 'blank-spinner' : 'loading'; "
                        + "} catch (e) { return 'err'; } })()";
                    try
                    {
                        object v = await sess.EvaluateAsync(probeJs, false).ConfigureAwait(false);
                        return Convert.ToString(v) ?? "err";
                    }
                    catch
                    {
                        return "err";
                    }
                };

                int accountSwitchingFlag = 0;
                DateTime accountSwitchGuardUntilUtc = DateTime.MinValue;
                object accountLock = new object();

                Func<bool> isInAccountSwitchProtection = () =>
                {
                    if (Volatile.Read(ref accountSwitchingFlag) != 0) return true;
                    lock (accountLock)
                    {
                        return DateTime.UtcNow <= accountSwitchGuardUntilUtc;
                    }
                };

                Func<AttachedEntry, Task> watchFreshWindowStallAsync = async (ae) =>
                {
                    if (ae == null || ae.Session == null || !ae.IsMainPage || IsTempTestDir(_baseDir)) return;
                    string u = ae.Url ?? "";
                    bool isLocalHub = u.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)
                        || u.StartsWith("https://127.0.0.1", StringComparison.OrdinalIgnoreCase)
                        || u.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase)
                        || u.StartsWith("https://localhost", StringComparison.OrdinalIgnoreCase);
                    if (!isLocalHub) return;

                    CdpSession sess = ae.Session;
                    await Task.Delay(5500).ConfigureAwait(false);
                    if (sess.IsClosed || isInAccountSwitchProtection()) return;
                    string st1 = await probeWindowStateAsync(sess).ConfigureAwait(false);
                    if (st1 != "blank-spinner") return;

                    await Task.Delay(3000).ConfigureAwait(false);
                    if (sess.IsClosed || isInAccountSwitchProtection()) return;
                    try
                    {
                        object hObj = await sess.EvaluateAsync("String(location.hash || '')", false).ConfigureAwait(false);
                        if ((Convert.ToString(hObj) ?? "").IndexOf("t=", StringComparison.OrdinalIgnoreCase) >= 0) return;
                    }
                    catch { }
                    string st2 = await probeWindowStateAsync(sess).ConfigureAwait(false);
                    if (st2 != "blank-spinner") return;

                    bool allowRecover = false;
                    lock (activateLock)
                    {
                        if ((DateTime.UtcNow - lastBlankRecoverUtc).TotalSeconds >= 25.0)
                        {
                            lastBlankRecoverUtc = DateTime.UtcNow;
                            allowRecover = true;
                        }
                    }
                    if (!allowRecover) return;

                    Log("[🩹] 检测到 Antigravity 首屏白屏转圈卡壳 (>8.5s)，尝试自动刷新恢复...");
                    try
                    {
                        Dictionary<string, object> reloadParams = new Dictionary<string, object>(StringComparer.Ordinal);
                        reloadParams["ignoreCache"] = false;
                        await sess.SendAsync("Page.reload", reloadParams, 5000).ConfigureAwait(false);
                    }
                    catch { }

                    for (int ri = 0; ri < 8; ri++)
                    {
                        await Task.Delay(500).ConfigureAwait(false);
                        if (sess.IsClosed || isInAccountSwitchProtection()) return;
                        string stAfter = await probeWindowStateAsync(sess).ConfigureAwait(false);
                        if (stAfter == "ready")
                        {
                            Log("[🩹] 自动刷新恢复成功，主界面已就绪");
                            return;
                        }
                    }

                    if (sess.IsClosed || isInAccountSwitchProtection()) return;
                    string stFinal = await probeWindowStateAsync(sess).ConfigureAwait(false);
                    if (stFinal != "blank-spinner") return;

                    Log("[🩹] 刷新未解除白屏卡壳，尝试忽略缓存强制重载...");
                    try
                    {
                        Dictionary<string, object> hardReloadParams = new Dictionary<string, object>(StringComparer.Ordinal);
                        hardReloadParams["ignoreCache"] = true;
                        await sess.SendAsync("Page.reload", hardReloadParams, 5000).ConfigureAwait(false);
                    }
                    catch { }

                    for (int ri2 = 0; ri2 < 8; ri2++)
                    {
                        await Task.Delay(500).ConfigureAwait(false);
                        if (sess.IsClosed || isInAccountSwitchProtection()) return;
                        string stHard = await probeWindowStateAsync(sess).ConfigureAwait(false);
                        if (stHard == "ready")
                        {
                            Log("[🩹] 忽略缓存重载恢复成功，主界面已就绪");
                            return;
                        }
                    }

                    if (sess.IsClosed || isInAccountSwitchProtection()) return;
                    string stAfterHard = await probeWindowStateAsync(sess).ConfigureAwait(false);
                    if (stAfterHard != "blank-spinner") return;

                    Log("[🩹] 强制重载仍未解除白屏卡壳，自动关闭卡死空白窗并纯净重唤 Antigravity...");
                    lock (activateLock)
                    {
                        if (!string.IsNullOrEmpty(pendingActivateCid) || !string.IsNullOrEmpty(pendingActivateTitle))
                        {
                            pendingActivateUntilUtc = DateTime.UtcNow.AddSeconds(20);
                        }
                    }
                    try { await sess.SendAsync("Page.close", null, 3000).ConfigureAwait(false); } catch { }
                    await Task.Delay(450).ConfigureAwait(false);
                    try { CdpHelper.WakeExistingAntigravityWindow(null); } catch { }
                };

                Func<AttachedEntry, string, string, string, bool, Task> activateEntryAsync = async (ae, actCid, actTitle, actWinTitle, isFreshWindow) =>
                {
                    if (ae == null || ae.Session == null || !ae.IsMainPage) return;
                    CdpSession sess = ae.Session;
                    // For freshly reopened windows from background tray, give Antigravity auth/bootstrap breathing room
                    // before issuing Page.bringToFront or SPA navigation so it never interrupts initial loading.
                    if (isFreshWindow)
                    {
                        await Task.Delay(900).ConfigureAwait(false);
                    }
                    else
                    {
                        try
                        {
                            await sess.SendAsync("Page.bringToFront", null, 3000).ConfigureAwait(false);
                        }
                        catch { }
                    }
                    const int maxAttempts = 36;
                    string lastPending = "";
                    for (int attempt = 0; attempt < maxAttempts; attempt++)
                    {
                        if (attempt > 0)
                        {
                            await Task.Delay(450).ConfigureAwait(false);
                        }
                        lock (activateLock)
                        {
                            if (DateTime.UtcNow > pendingActivateUntilUtc) break;
                            if (!string.Equals(pendingActivateCid, actCid ?? "", StringComparison.Ordinal)) break;
                        }
                        if (sess.IsClosed) break;
                        bool allowRouter = !isFreshWindow || attempt >= 8;
                        string js = "(() => { try { return window.__agClaudeStyle && typeof window.__agClaudeStyle.activateConversation === 'function' ? window.__agClaudeStyle.activateConversation("
                            + MiniJson.Stringify(actCid ?? "", false) + ", " + MiniJson.Stringify(actTitle ?? "", false)
                            + ", { allowRouterFallback: " + (allowRouter ? "true" : "false") + " }) : null; } catch (e) { return null; } })()";
                        try
                        {
                            object evalRes = await sess.EvaluateAsync(js, false).ConfigureAwait(false);
                            Dictionary<string, object> resDict = evalRes as Dictionary<string, object>;
                            if (resDict != null)
                            {
                                bool matched = resDict.ContainsKey("matched") && Equals(resDict["matched"], true);
                                if (matched)
                                {
                                    string by = resDict.ContainsKey("by") ? Convert.ToString(resDict["by"]) : (resDict.ContainsKey("alreadyActive") ? "alreadyActive" : "ok");
                                    Log(string.Format("[↪] 会话激活成功: {0} ({1}, attempt={2})", actCid, by, attempt + 1));
                                    if (isFreshWindow)
                                    {
                                        try { await sess.SendAsync("Page.bringToFront", null, 2000).ConfigureAwait(false); } catch { }
                                    }
                                    lock (activateLock)
                                    {
                                        if (string.Equals(pendingActivateCid, actCid ?? "", StringComparison.Ordinal))
                                        {
                                            pendingActivateCid = "";
                                            pendingActivateTitle = "";
                                            pendingActivateWinTitle = "";
                                            pendingActivateUntilUtc = DateTime.MinValue;
                                        }
                                    }
                                    break;
                                }
                                else if (resDict.ContainsKey("pending"))
                                {
                                    lastPending = Convert.ToString(resDict["pending"]) ?? "";
                                }
                            }
                        }
                        catch { }
                    }
                    if (!string.IsNullOrEmpty(lastPending))
                    {
                        lock (activateLock)
                        {
                            if (string.Equals(pendingActivateCid, actCid ?? "", StringComparison.Ordinal))
                            {
                                Log(string.Format("[↪] 会话激活未完成: {0} (lastPending={1})", actCid, lastPending));
                            }
                        }
                    }
                };

                Action<string, string, string> navigateConversation = (cid, taskTitle, winTitle) =>
                {
                    lock (activateLock)
                    {
                        pendingActivateCid = cid ?? "";
                        pendingActivateTitle = taskTitle ?? "";
                        pendingActivateWinTitle = winTitle ?? "";
                        pendingActivateUntilUtc = DateTime.UtcNow.AddSeconds(20);
                    }
                    try { wakePollEvent.Set(); } catch { }
                    List<AttachedEntry> candidates = new List<AttachedEntry>();
                    List<AttachedEntry> allMain = new List<AttachedEntry>();
                    foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                    {
                        AttachedEntry ae = kv.Value;
                        if (ae == null || ae.Session == null || !ae.IsMainPage) continue;
                        allMain.Add(ae);
                        if (!string.IsNullOrEmpty(winTitle) && !string.IsNullOrEmpty(ae.Title) &&
                            ae.Title.IndexOf(winTitle, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            candidates.Add(ae);
                        }
                    }
                    List<AttachedEntry> targets = candidates.Count > 0 ? candidates : allMain;
                    for (int i = 0; i < targets.Count; i++)
                    {
                        AttachedEntry targetEntry = targets[i];
                        Task.Run(() => activateEntryAsync(targetEntry, cid ?? "", taskTitle ?? "", winTitle ?? "", false));
                    }
                };

                DesktopNekoHost nekoHost = null;
                DateTime waitingLoginCaptureUntilUtc = DateTime.MinValue;
                DateTime lastAutoLiveBindUtc = DateTime.MinValue;
                DateTime lastPriorityCheckUtc = DateTime.MinValue;
                DateTime suppressAutoSwitchUntilUtc = DateTime.UtcNow.AddSeconds(25);
                DateTime loginPageYieldUntilUtc = DateTime.MinValue;
                DateTime lastLoginPageLogUtc = DateTime.MinValue;
                long lastAutoSwitchAttemptMs = 0;
                long lastMenuAutoRefreshMs = 0;
                long lastLiveDualHealMs = 0;
                int resumingPendingFlag = 0;
                string pendingSwitchWelcome = "";
                ManualResetEventSlim exitEvent = new ManualResetEventSlim(false);

                Func<string, string, Task> collectAndPersistPendingResumeAsync = async (targetEmail, switchReason) =>
                {
                    try
                    {
                        AccountVaultState stRes = AccountVaultHelper.ReadVaultState();
                        if (!stRes.AutoResumeEnabled)
                        {
                            AccountVaultHelper.ClearPendingResume();
                            return;
                        }
                        Dictionary<string, PendingResumeItem> byCid = new Dictionary<string, PendingResumeItem>(StringComparer.Ordinal);
                        List<AttachedEntry> mainEntries = new List<AttachedEntry>();
                        foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                        {
                            AttachedEntry ae = kv.Value;
                            if (ae != null && ae.IsMainPage && ae.Session != null && !ae.Session.IsClosed)
                            {
                                mainEntries.Add(ae);
                            }
                        }
                        for (int mi = 0; mi < mainEntries.Count; mi++)
                        {
                            AttachedEntry ae = mainEntries[mi];
                            try
                            {
                                Task<object> evalTask = ae.Session.EvaluateAsync(
                                    "(() => { try { return window.__agClaudeStyle && typeof window.__agClaudeStyle.collectResumableConversations === 'function' ? window.__agClaudeStyle.collectResumableConversations() : []; } catch (e) { return []; } })()",
                                    false);
                                Task done = await Task.WhenAny(evalTask, Task.Delay(900)).ConfigureAwait(false);
                                if (done == evalTask && !evalTask.IsFaulted && !evalTask.IsCanceled)
                                {
                                    List<object> list = evalTask.Result as List<object>;
                                    if (list != null)
                                    {
                                        for (int li = 0; li < list.Count; li++)
                                        {
                                            Dictionary<string, object> d = list[li] as Dictionary<string, object>;
                                            if (d == null) continue;
                                            string cid = d.ContainsKey("cascadeId") && d["cascadeId"] != null ? Convert.ToString(d["cascadeId"]).Trim() : "";
                                            if (string.IsNullOrEmpty(cid)) continue;
                                            PendingResumeItem item = new PendingResumeItem();
                                            item.CascadeId = cid;
                                            item.Title = d.ContainsKey("title") && d["title"] != null ? Convert.ToString(d["title"]) : "";
                                            item.Reason = d.ContainsKey("reason") && d["reason"] != null ? Convert.ToString(d["reason"]) : "stopped";
                                            try { item.StepCount = d.ContainsKey("stepCount") && d["stepCount"] != null ? Convert.ToInt32(d["stepCount"]) : 0; } catch { }
                                            item.IsActivePage = d.ContainsKey("isActivePage") && Equals(d["isActivePage"], true);
                                            PendingResumeItem existing;
                                            if (!byCid.TryGetValue(cid, out existing))
                                            {
                                                byCid[cid] = item;
                                            }
                                            else
                                            {
                                                if (item.IsActivePage) existing.IsActivePage = true;
                                                if (string.Equals(item.Reason, "running", StringComparison.Ordinal) ||
                                                    (string.Equals(item.Reason, "error", StringComparison.Ordinal) && string.Equals(existing.Reason, "stopped", StringComparison.Ordinal)))
                                                {
                                                    existing.Reason = item.Reason;
                                                }
                                                if (item.StepCount > existing.StepCount) existing.StepCount = item.StepCount;
                                                if (string.IsNullOrEmpty(existing.Title) && !string.IsNullOrEmpty(item.Title)) existing.Title = item.Title;
                                            }
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                        if (nekoHost != null)
                        {
                            List<NekoTaskItem> snaps = nekoHost.GetResumableTaskSnapshots();
                            for (int si = 0; si < snaps.Count; si++)
                            {
                                NekoTaskItem t = snaps[si];
                                if (t == null || string.IsNullOrEmpty(t.Id)) continue;
                                if (!byCid.ContainsKey(t.Id))
                                {
                                    PendingResumeItem item = new PendingResumeItem();
                                    item.CascadeId = t.Id;
                                    item.Title = !string.IsNullOrEmpty(t.TaskTitle) ? t.TaskTitle : (t.ShortTitle ?? "");
                                    item.Reason = t.Running ? "running" : "error";
                                    item.StepCount = t.Steps;
                                    item.IsActivePage = false;
                                    byCid[t.Id] = item;
                                }
                            }
                        }
                        if (byCid.Count > 0)
                        {
                            List<PendingResumeItem> ordered = new List<PendingResumeItem>(byCid.Values);
                            ordered.Sort((a, b) =>
                            {
                                if (a.IsActivePage != b.IsActivePage) return a.IsActivePage ? -1 : 1;
                                int pa = string.Equals(a.Reason, "running", StringComparison.Ordinal) ? 0 : (string.Equals(a.Reason, "error", StringComparison.Ordinal) ? 1 : 2);
                                int pb = string.Equals(b.Reason, "running", StringComparison.Ordinal) ? 0 : (string.Equals(b.Reason, "error", StringComparison.Ordinal) ? 1 : 2);
                                if (pa != pb) return pa.CompareTo(pb);
                                return b.StepCount.CompareTo(a.StepCount);
                            });
                            if (ordered.Count > 5) ordered = ordered.GetRange(0, 5);
                            long nowMsRes = AccountVaultHelper.NowMs();
                            PendingResumeState plan = new PendingResumeState();
                            plan.CreatedAtMs = nowMsRes;
                            plan.ExpiresAtMs = nowMsRes + 600000L;
                            plan.TargetEmail = (targetEmail ?? "").Trim().ToLowerInvariant();
                            plan.SwitchReason = switchReason ?? "";
                            plan.Items = ordered;
                            AccountVaultHelper.WritePendingResume(plan);
                            Log(string.Format("[🔁] 切号前已记录 {0} 个中断/报错对话，切号重启后将自动继续恢复", ordered.Count));
                        }
                        else
                        {
                            AccountVaultHelper.ClearPendingResume();
                        }
                    }
                    catch { }
                };

                Func<Task> tryResumePendingAfterSwitchAsync = async () =>
                {
                    if (Interlocked.CompareExchange(ref resumingPendingFlag, 1, 0) != 0) return;
                    try
                    {
                        PendingResumeState plan = AccountVaultHelper.ReadPendingResume();
                        if (plan == null || plan.Items == null || plan.Items.Count == 0) return;
                        AccountVaultState curSt = AccountVaultHelper.ReadVaultState();
                        if (!curSt.AutoResumeEnabled)
                        {
                            AccountVaultHelper.ClearPendingResume();
                            return;
                        }

                        List<AttachedEntry> readyEntries = new List<AttachedEntry>();
                        Dictionary<string, string> entryCurCid = new Dictionary<string, string>(StringComparer.Ordinal);
                        DateTime readyDeadline = DateTime.UtcNow.AddSeconds(26);
                        DateTime emailGraceDeadline = DateTime.MinValue;
                        while (DateTime.UtcNow < readyDeadline && !exitEvent.IsSet)
                        {
                            if (Volatile.Read(ref accountSwitchingFlag) != 0) return;
                            readyEntries.Clear();
                            entryCurCid.Clear();
                            bool targetEmailMatched = string.IsNullOrEmpty(plan.TargetEmail);
                            foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                            {
                                AttachedEntry ae = kv.Value;
                                if (ae == null || !ae.IsMainPage || ae.Session == null || ae.Session.IsClosed) continue;
                                try
                                {
                                    object rObj = await ae.Session.EvaluateAsync(
                                        "(() => { try { return window.__agClaudeStyle && typeof window.__agClaudeStyle.isResumeReady === 'function' ? window.__agClaudeStyle.isResumeReady() : null; } catch (e) { return null; } })()",
                                        false).ConfigureAwait(false);
                                    Dictionary<string, object> rd = rObj as Dictionary<string, object>;
                                    if (rd != null && rd.ContainsKey("ready") && Equals(rd["ready"], true))
                                    {
                                        string em = rd.ContainsKey("email") && rd["email"] != null ? Convert.ToString(rd["email"]).Trim().ToLowerInvariant() : "";
                                        string cCid = rd.ContainsKey("curCid") && rd["curCid"] != null ? Convert.ToString(rd["curCid"]).Trim() : "";
                                        if (!string.IsNullOrEmpty(plan.TargetEmail) && string.Equals(em, plan.TargetEmail, StringComparison.OrdinalIgnoreCase))
                                        {
                                            targetEmailMatched = true;
                                        }
                                        readyEntries.Add(ae);
                                        if (!string.IsNullOrEmpty(cCid)) entryCurCid[kv.Key] = cCid;
                                    }
                                }
                                catch { }
                            }
                            if (readyEntries.Count > 0)
                            {
                                if (targetEmailMatched) break;
                                if (emailGraceDeadline == DateTime.MinValue) emailGraceDeadline = DateTime.UtcNow.AddSeconds(3);
                                else if (DateTime.UtcNow >= emailGraceDeadline) break;
                            }
                            await Task.Delay(500).ConfigureAwait(false);
                        }

                        if (readyEntries.Count == 0)
                        {
                            Log("[!] 等待新账号主窗口就绪超时，暂缓本次自动恢复");
                            return;
                        }

                        await Task.Delay(900).ConfigureAwait(false);
                        int resumedCount = 0;

                        for (int idx = 0; idx < plan.Items.Count && !exitEvent.IsSet; idx++)
                        {
                            if (Volatile.Read(ref accountSwitchingFlag) != 0) return;
                            PendingResumeItem item = plan.Items[idx];
                            if (item == null || string.IsNullOrEmpty(item.CascadeId)) continue;

                            AttachedEntry hostEntry = readyEntries[0];
                            foreach (KeyValuePair<string, string> ec in entryCurCid)
                            {
                                if (string.Equals(ec.Value, item.CascadeId, StringComparison.Ordinal))
                                {
                                    AttachedEntry matchedAe;
                                    if (attached.TryGetValue(ec.Key, out matchedAe) && matchedAe != null && matchedAe.Session != null && !matchedAe.Session.IsClosed)
                                    {
                                        hostEntry = matchedAe;
                                    }
                                    break;
                                }
                            }
                            if (hostEntry == null || hostEntry.Session == null || hostEntry.Session.IsClosed) continue;

                            bool shouldSendResume = true;
                            try
                            {
                                string inspectJs = "(() => { try { return window.__agClaudeStyle && typeof window.__agClaudeStyle.inspectConversationForResume === 'function' ? window.__agClaudeStyle.inspectConversationForResume("
                                    + MiniJson.StringifyString(item.CascadeId) + ") : null; } catch (e) { return null; } })()";
                                object inspObj = await hostEntry.Session.EvaluateAsync(inspectJs, true).ConfigureAwait(false);
                                Dictionary<string, object> inspDict = inspObj as Dictionary<string, object>;
                                if (inspDict != null && inspDict.ContainsKey("ok") && Equals(inspDict["ok"], true))
                                {
                                    bool isRunNow = inspDict.ContainsKey("isRunning") && Equals(inspDict["isRunning"], true);
                                    bool needsRes = inspDict.ContainsKey("needsResume") && Equals(inspDict["needsResume"], true);
                                    int stepsNow = 0;
                                    try { stepsNow = inspDict.ContainsKey("steps") && inspDict["steps"] != null ? Convert.ToInt32(inspDict["steps"]) : 0; } catch { }
                                    if (isRunNow)
                                    {
                                        shouldSendResume = false;
                                        AccountVaultHelper.MarkPendingResumeHandled(item.CascadeId);
                                    }
                                    else if (!needsRes && item.StepCount > 0 && stepsNow > item.StepCount)
                                    {
                                        shouldSendResume = false;
                                        AccountVaultHelper.MarkPendingResumeHandled(item.CascadeId);
                                    }
                                    else if (!needsRes && !string.Equals(item.Reason, "running", StringComparison.Ordinal))
                                    {
                                        shouldSendResume = false;
                                        AccountVaultHelper.MarkPendingResumeHandled(item.CascadeId);
                                    }
                                }
                            }
                            catch { }

                            if (!shouldSendResume) continue;

                            bool itemHandled = false;
                            for (int attempt = 0; attempt < 6 && !exitEvent.IsSet; attempt++)
                            {
                                if (attempt > 0) await Task.Delay(750).ConfigureAwait(false);
                                if (hostEntry.Session == null || hostEntry.Session.IsClosed) break;
                                string resumeJs = "(() => { try { return window.__agClaudeStyle && typeof window.__agClaudeStyle.resumeConversation === 'function' ? window.__agClaudeStyle.resumeConversation("
                                    + MiniJson.StringifyString(item.CascadeId) + ", { title: " + MiniJson.StringifyString(item.Title ?? "") + ", reason: " + MiniJson.StringifyString(item.Reason ?? "") + " }) : { ok: false, pending: 'not-injected' }; } catch (e) { return { ok: false, reason: String(e) }; } })()";
                                try
                                {
                                    object resObj = await hostEntry.Session.EvaluateAsync(resumeJs, true).ConfigureAwait(false);
                                    Dictionary<string, object> resDict = resObj as Dictionary<string, object>;
                                    if (resDict != null)
                                    {
                                        bool ok = resDict.ContainsKey("ok") && Equals(resDict["ok"], true);
                                        if (ok)
                                        {
                                            bool submitted = resDict.ContainsKey("submitted") && Equals(resDict["submitted"], true);
                                            if (submitted) resumedCount++;
                                            AccountVaultHelper.MarkPendingResumeHandled(item.CascadeId);
                                            Log(string.Format("[🔁] 已自动恢复对话 {0} (reason={1}, submitted={2})", item.CascadeId, item.Reason, submitted));
                                            itemHandled = true;
                                            break;
                                        }
                                        string pend = resDict.ContainsKey("pending") && resDict["pending"] != null ? Convert.ToString(resDict["pending"]) : "";
                                        if (string.IsNullOrEmpty(pend))
                                        {
                                            string errR = resDict.ContainsKey("reason") && resDict["reason"] != null ? Convert.ToString(resDict["reason"]) : "unknown";
                                            Log(string.Format("[!] 自动恢复对话 {0} 失败: {1}", item.CascadeId, errR));
                                            break;
                                        }
                                    }
                                }
                                catch { }
                            }
                            if (itemHandled && idx + 1 < plan.Items.Count)
                            {
                                await Task.Delay(900).ConfigureAwait(false);
                            }
                        }

                        AccountVaultHelper.ClearPendingResume();
                        if (resumedCount > 0)
                        {
                            string okMsg = string.Format("🚀 已切至新账号并自动恢复继续 {0} 个中断/报错对话~", resumedCount);
                            Log("[🔁] " + okMsg);
                            if (nekoHost != null) nekoHost.ShowNotice(okMsg, "ciallo");
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("[!] 切号后自动恢复对话异常: " + ex.Message);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref resumingPendingFlag, 0);
                    }
                };
                try { AccountVaultHelper.PruneInvalidBackupSnapshots(); } catch { }
                if (!IsTempTestDir(_baseDir))
                {
                    try
                    {
                        string bootLiveEmail;
                        if (AccountVaultHelper.HasValidLiveCredential(out bootLiveEmail))
                        {
                            AccountVaultState bootSt = AccountVaultHelper.ReadVaultState();
                            AccountRecordInfo bootRec = null;
                            for (int bi = 0; bi < bootSt.Accounts.Count; bi++)
                            {
                                if (string.Equals(bootSt.Accounts[bi].Email, bootLiveEmail, StringComparison.OrdinalIgnoreCase))
                                {
                                    bootRec = bootSt.Accounts[bi];
                                    break;
                                }
                            }
                            if (bootRec == null || !bootRec.HasSnapshot || !string.Equals(bootSt.ActiveEmail, bootLiveEmail, StringComparison.OrdinalIgnoreCase))
                            {
                                string bootCapMsg;
                                AccountRecordInfo capBoot = AccountVaultHelper.CaptureCurrentAccount(out bootCapMsg);
                                if (capBoot != null)
                                {
                                    suppressAutoSwitchUntilUtc = DateTime.UtcNow.AddSeconds(90);
                                    Log("[🔑] 启动时检测到当前已登录账号并优先捕获快照（已挂 90s 免自动切号保护）: " + capBoot.Email);
                                }
                            }
                        }
                    }
                    catch { }
                }

                Func<Task> pushAccountsSnapshotAsync = async () =>
                {
                    try
                    {
                        if (IsTempTestDir(_baseDir)) return;
                        Dictionary<string, object> snap = AccountVaultHelper.BuildUiSnapshotPayload(AccountVaultHelper.NowMs());
                        List<object> accs = snap.ContainsKey("accounts") ? snap["accounts"] as List<object> : null;
                        string actEm = snap.ContainsKey("activeEmail") ? Convert.ToString(snap["activeEmail"]) : "";
                        if ((accs == null || accs.Count == 0) && string.IsNullOrEmpty(actEm)) return;
                        string js = "(() => { try { if (window.__agClaudeStyle && typeof window.__agClaudeStyle.setAccountsSnapshot === 'function') window.__agClaudeStyle.setAccountsSnapshot("
                            + MiniJson.Stringify(snap, false) + "); } catch (e) {} })()";
                        foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                        {
                            AttachedEntry ae = kv.Value;
                            if (ae == null || ae.Session == null || ae.Session.IsClosed || !ae.IsMainPage) continue;
                            try { await ae.Session.EvaluateAsync(js, false).ConfigureAwait(false); } catch { }
                        }
                    }
                    catch { }
                };

                Func<Task<int>> triggerFrontendQuotaRefreshAsync = async () =>
                {
                    int triggered = 0;
                    try
                    {
                        if (IsTempTestDir(_baseDir)) return 0;
                        const string js = "(() => { try { if (window.__agClaudeStyle && typeof window.__agClaudeStyle.refreshQuotaNow === 'function') { window.__agClaudeStyle.refreshQuotaNow(); return 1; } } catch (e) {} return 0; })()";
                        foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                        {
                            AttachedEntry ae = kv.Value;
                            if (ae == null || ae.Session == null || ae.Session.IsClosed || !ae.IsMainPage) continue;
                            try
                            {
                                object r = await ae.Session.EvaluateAsync(js, false).ConfigureAwait(false);
                                if (Convert.ToString(r) == "1") triggered++;
                            }
                            catch { }
                        }
                    }
                    catch { }
                    return triggered;
                };

                Func<string, string, Task> handleAccountActionAsync = null;
                handleAccountActionAsync = async (action, arg) =>
                {
                    try
                    {
                        if (action == "capture")
                        {
                            string msg;
                            AccountRecordInfo rec = AccountVaultHelper.CaptureCurrentAccount(out msg);
                            Log("[🔑] " + msg);
                            if (nekoHost != null) nekoHost.ShowNotice(msg, rec != null ? "ciallo" : "oops");
                            await pushAccountsSnapshotAsync().ConfigureAwait(false);
                        }
                        else if (action == "syncCockpit")
                        {
                            int cnt = AccountVaultHelper.SyncFromCockpitLocal();
                            string msg = cnt > 0
                                ? string.Format("🔄 已从 Cockpit 同步 {0} 个账号额度与重置时间", cnt)
                                : "未检测到 Cockpit 本地账号数据";
                            Log("[🔑] " + msg);
                            if (nekoHost != null) nekoHost.ShowNotice(msg, cnt > 0 ? "ciallo" : "oops");
                            await pushAccountsSnapshotAsync().ConfigureAwait(false);
                        }
                        else if (action == "refreshCurrentQuota")
                        {
                            try { AccountVaultHelper.SyncFromCockpitLocal(); } catch { }
                            Task<int> liveTask = triggerFrontendQuotaRefreshAsync();
                            bool resetDue = false;
                            try { resetDue = AccountVaultHelper.ShouldRefreshOnWakeOrMenu(AccountVaultHelper.NowMs()); } catch { }
                            if (resetDue)
                            {
                                await Task.WhenAll(liveTask, AccountVaultHelper.RefreshAllAccountsQuotaDetailedAsync(false)).ConfigureAwait(false);
                            }
                            else
                            {
                                await liveTask.ConfigureAwait(false);
                            }
                            await pushAccountsSnapshotAsync().ConfigureAwait(false);
                        }
                        else if (action == "refreshAll")
                        {
                            if (nekoHost != null) nekoHost.ShowNotice("🔁 正在刷新全部账号实时双池额度...", "ciallo");
                            Task<int> liveTask = triggerFrontendQuotaRefreshAsync();
                            Task<QuotaRefreshSummary> poolTask = AccountVaultHelper.RefreshAllAccountsQuotaDetailedAsync(true);
                            await Task.WhenAll(liveTask, poolTask).ConfigureAwait(false);
                            int liveTrig = liveTask.Result;
                            QuotaRefreshSummary qSum = poolTask.Result;
                            if (liveTrig > 0)
                            {
                                // 等待前端实测回写一小段时间再推送最新全池快照
                                await Task.Delay(650).ConfigureAwait(false);
                            }
                            string msg;
                            if (qSum.Refreshed > 0 && qSum.Failed == 0)
                            {
                                msg = string.Format("✅ 已联网刷新全部 {0} 个账号实时双池额度", qSum.Refreshed);
                            }
                            else if (qSum.Refreshed > 0)
                            {
                                msg = string.Format("⚠️ 已刷新 {0}/{1} 个账号额度（{2} 个需检查网络或重登快照）", qSum.Refreshed, qSum.Eligible, qSum.Failed);
                            }
                            else if (qSum.Eligible > 0)
                            {
                                msg = liveTrig > 0
                                    ? "⚠️ 当前号已刷新；备用号联网刷新失败 (0/" + qSum.Eligible + ")，请检查代理或快照凭证"
                                    : "⚠️ 备用号联网刷新失败 (0/" + qSum.Eligible + ")，请检查代理或快照凭证";
                            }
                            else
                            {
                                msg = liveTrig > 0
                                    ? "✅ 已实时刷新当前账号额度（暂无其他快照账号）"
                                    : "✅ 已同步本地与 Cockpit 全部账号额度";
                            }
                            Log("[🔑] " + msg);
                            if (nekoHost != null) nekoHost.ShowNotice(msg, qSum.Failed > 0 && qSum.Refreshed == 0 ? "oops" : "ciallo");
                            await pushAccountsSnapshotAsync().ConfigureAwait(false);
                        }
                        else if (action == "toggleAutoSwitch")
                        {
                            AccountVaultState st = AccountVaultHelper.ReadVaultState();
                            st.AutoSwitchEnabled = !st.AutoSwitchEnabled;
                            AccountVaultHelper.WriteVaultState(st);
                            string msg = st.AutoSwitchEnabled
                                ? string.Format("⚡ 已开启：额度低于 {0}% 时自动切号", st.AutoSwitchThresholdPct)
                                : "⏸ 已关闭：额度自动切号";
                            Log("[🔑] " + msg);
                            if (nekoHost != null) nekoHost.ShowNotice(msg, "ciallo");
                            await pushAccountsSnapshotAsync().ConfigureAwait(false);
                        }
                        else if (action == "setThreshold")
                        {
                            int val;
                            if (!int.TryParse(arg ?? "", out val)) val = 5;
                            val = Math.Max(0, Math.Min(50, val));
                            AccountVaultState st = AccountVaultHelper.ReadVaultState();
                            st.AutoSwitchThresholdPct = val;
                            st.AutoSwitchEnabled = true;
                            AccountVaultHelper.WriteVaultState(st);
                            string msg = string.Format("🎚️ 自动切号阈值已设为 ≤ {0}%", val);
                            Log("[🔑] " + msg);
                            if (nekoHost != null) nekoHost.ShowNotice(msg, "ciallo");
                            await pushAccountsSnapshotAsync().ConfigureAwait(false);
                        }
                        else if (action == "togglePriority")
                        {
                            string targetEmail = (arg ?? "").Trim().ToLowerInvariant();
                            AccountVaultState st = AccountVaultHelper.ReadVaultState();
                            AccountRecordInfo found = null;
                            for (int i = 0; i < st.Accounts.Count; i++)
                            {
                                if (string.Equals(st.Accounts[i].Email, targetEmail, StringComparison.OrdinalIgnoreCase))
                                {
                                    found = st.Accounts[i];
                                    break;
                                }
                            }
                            if (found != null)
                            {
                                found.Priority = !found.Priority;
                                AccountVaultHelper.WriteVaultState(st);
                                string msg = found.Priority
                                    ? string.Format("⭐ 已将 {0} 设为优先使用账号（5h 恢复后空闲自动切回）", found.Email)
                                    : string.Format("已取消 {0} 的优先使用标记", found.Email);
                                Log("[🔑] " + msg);
                                if (nekoHost != null) nekoHost.ShowNotice(msg, "ciallo");
                                await pushAccountsSnapshotAsync().ConfigureAwait(false);
                            }
                        }
                        else if (action == "togglePriorityReturn")
                        {
                            AccountVaultState st = AccountVaultHelper.ReadVaultState();
                            st.PriorityReturnEnabled = !st.PriorityReturnEnabled;
                            AccountVaultHelper.WriteVaultState(st);
                            string msg = st.PriorityReturnEnabled
                                ? "🔁 已开启：优先账号 5h 恢复后空闲自动切回"
                                : "⏸ 已关闭：优先账号恢复自动切回（仅耗尽切号时优先）";
                            Log("[🔑] " + msg);
                            if (nekoHost != null) nekoHost.ShowNotice(msg, "ciallo");
                            await pushAccountsSnapshotAsync().ConfigureAwait(false);
                        }
                        else if (action == "toggleAutoResume")
                        {
                            AccountVaultState st = AccountVaultHelper.ReadVaultState();
                            st.AutoResumeEnabled = !st.AutoResumeEnabled;
                            AccountVaultHelper.WriteVaultState(st);
                            string msg = st.AutoResumeEnabled
                                ? "🚀 已开启：切号后自动继续恢复报错/中断对话"
                                : "⏸ 已关闭：切号后不自动继续中断对话";
                            Log("[🔁] " + msg);
                            if (nekoHost != null) nekoHost.ShowNotice(msg, "ciallo");
                            await pushAccountsSnapshotAsync().ConfigureAwait(false);
                        }
                        else if (action == "requestList" || action == "pushSnapshot")
                        {
                            if (action == "requestList")
                            {
                                try { AccountVaultHelper.SyncFromCockpitLocal(); } catch { }
                            }
                            await pushAccountsSnapshotAsync().ConfigureAwait(false);
                            if (action == "requestList")
                            {
                                long mNow = AccountVaultHelper.NowMs();
                                bool needBgRefresh = false;
                                try
                                {
                                    if (mNow - lastMenuAutoRefreshMs >= 20000L && AccountVaultHelper.ShouldRefreshOnWakeOrMenu(mNow))
                                    {
                                        lastMenuAutoRefreshMs = mNow;
                                        needBgRefresh = true;
                                    }
                                }
                                catch { }
                                if (needBgRefresh)
                                {
                                    Task ignoredMenuRefresh = Task.Run(async delegate()
                                    {
                                        try
                                        {
                                            int n = await AccountVaultHelper.RefreshAllAccountsQuotaAsync().ConfigureAwait(false);
                                            if (n > 0) await pushAccountsSnapshotAsync().ConfigureAwait(false);
                                        }
                                        catch { }
                                    });
                                }
                            }
                        }
                        else if (action == "autoSwitch" || action == "autoSwitchQuotaErr")
                        {
                            bool isQuotaErrorTrigger = (action == "autoSwitchQuotaErr");
                            AccountVaultState st = AccountVaultHelper.ReadVaultState();
                            if (!st.AutoSwitchEnabled) return;

                            // 优先检查当前真实登录账号：若刚外部切入或尚未保存过快照，先原地保存快照并暂缓自动切号（绝不把用户刚切过来的低额度号踢回老号）
                            string liveNowEmail;
                            if (AccountVaultHelper.HasValidLiveCredential(out liveNowEmail))
                            {
                                AccountRecordInfo liveRec = null;
                                for (int li = 0; li < st.Accounts.Count; li++)
                                {
                                    if (string.Equals(st.Accounts[li].Email, liveNowEmail, StringComparison.OrdinalIgnoreCase))
                                    {
                                        liveRec = st.Accounts[li];
                                        break;
                                    }
                                }
                                bool isNewOrExternal = liveRec == null || !liveRec.HasSnapshot || !string.Equals(st.ActiveEmail, liveNowEmail, StringComparison.OrdinalIgnoreCase);
                                if (isNewOrExternal)
                                {
                                    string capMsg;
                                    AccountRecordInfo saved = AccountVaultHelper.CaptureCurrentAccount(out capMsg);
                                    lock (accountLock)
                                    {
                                        suppressAutoSwitchUntilUtc = DateTime.UtcNow.AddSeconds(90);
                                        lastAutoSwitchAttemptMs = AccountVaultHelper.NowMs();
                                    }
                                    if (saved != null)
                                    {
                                        string holdMsg = string.Format("📸 已自动保存 {0} 的登录快照（已暂缓自动切号，可随时手动切换）", saved.Email);
                                        Log("[🔑] " + holdMsg);
                                        if (nekoHost != null) nekoHost.ShowNotice(holdMsg, "ciallo");
                                        await pushAccountsSnapshotAsync().ConfigureAwait(false);
                                    }
                                    return;
                                }
                            }

                            long nowMs = AccountVaultHelper.NowMs();
                            long cooldownMs = Math.Max(30, st.AutoSwitchCooldownSec) * 1000L;
                            lock (accountLock)
                            {
                                if (DateTime.UtcNow < suppressAutoSwitchUntilUtc)
                                {
                                    Log("[🔑] 处于启动/新切入账号保护期内，暂缓本次自动切号");
                                    return;
                                }
                                if (nowMs - st.LastSwitchAtMs < cooldownMs) return;
                                if (nowMs - lastAutoSwitchAttemptMs < 30000L) return;
                                lastAutoSwitchAttemptMs = nowMs;
                            }
                            try { await AccountVaultHelper.RefreshAllAccountsQuotaAsync().ConfigureAwait(false); } catch { }
                            st = AccountVaultHelper.ReadVaultState();
                            long verifyNowMs = AccountVaultHelper.NowMs();
                            // 二次核实当前账号：若刚刷新后当前号其实仍有充足额度，说明是 UI 旧状态误报，不切号
                            AccountRecordInfo curVerifyRec = null;
                            for (int ci = 0; ci < st.Accounts.Count; ci++)
                            {
                                if (string.Equals(st.Accounts[ci].Email, st.ActiveEmail, StringComparison.OrdinalIgnoreCase))
                                {
                                    curVerifyRec = st.Accounts[ci];
                                    break;
                                }
                            }
                            if (curVerifyRec != null && curVerifyRec.Quota != null)
                            {
                                double? c5, cm5, cw, cmin, cp;
                                long cr5, crw;
                                bool cr5r, crwr;
                                AccountVaultHelper.ComputeEffectiveQuota(curVerifyRec, verifyNowMs, arg ?? "", out c5, out cr5, out cr5r, out cm5, out cw, out crw, out crwr, out cmin, out cp);
                                double curCheck = cp.HasValue ? Math.Min(cp.Value, cw.HasValue ? cw.Value : 100.0) : (cmin.HasValue ? cmin.Value : 0.0);
                                double curFloor = Math.Max(st.AutoSwitchThresholdPct + 5.0, 10.0);
                                if (curCheck >= curFloor)
                                {
                                    if (isQuotaErrorTrigger)
                                    {
                                        Log(string.Format("[🔑] 界面已捕获额度耗尽报错，跳过缓存额度校验 ({0}% >= {1}%)，继续切换备用账号", Math.Round(curCheck), Math.Round(curFloor)));
                                    }
                                    else
                                    {
                                        Log(string.Format("[🔑] 实测当前账号 {0} 仍有 {1}% 额度，取消本次自动切号", curVerifyRec.Email, Math.Round(curCheck)));
                                        return;
                                    }
                                }
                            }
                            AccountRecordInfo best = AccountVaultHelper.PickBestFallbackAccount(st, verifyNowMs, arg ?? "");
                            if (best == null && isQuotaErrorTrigger && !string.IsNullOrEmpty(arg))
                            {
                                best = AccountVaultHelper.PickBestFallbackAccount(st, verifyNowMs, "");
                            }
                            if (best == null)
                            {
                                int uncaptured = 0;
                                for (int i = 0; i < st.Accounts.Count; i++)
                                {
                                    if (!st.Accounts[i].HasSnapshot && !string.Equals(st.Accounts[i].Email, st.ActiveEmail, StringComparison.OrdinalIgnoreCase)) uncaptured++;
                                }
                                string emptyMsg = uncaptured > 0
                                    ? string.Format("😿 额度已低于 {0}%，但其余 {1} 个备用号尚未录入快照！请右键宠物点击「待录入」账号去登录一次", st.AutoSwitchThresholdPct, uncaptured)
                                    : string.Format("😿 额度已低于 {0}%，且所有已录入备用账号当前也无可用额度", st.AutoSwitchThresholdPct);
                                Log("[🔑] " + emptyMsg);
                                if (nekoHost != null) nekoHost.ShowNotice(emptyMsg, "oops");
                                return;
                            }
                            await handleAccountActionAsync("autoSwitchTo", best.Email).ConfigureAwait(false);
                        }
                        else if (action == "loginNew")
                        {
                            if (Interlocked.CompareExchange(ref accountSwitchingFlag, 1, 0) != 0)
                            {
                                if (nekoHost != null) nekoHost.ShowNotice("⏳ 正在执行账号切换，请稍候...", "ciallo");
                                return;
                            }
                            try
                            {
                                lock (accountLock)
                                {
                                    accountSwitchGuardUntilUtc = DateTime.UtcNow.AddSeconds(40);
                                }
                                string exePath = CdpHelper.FindAntigravityExePath();
                                if (string.IsNullOrEmpty(exePath))
                                {
                                    if (nekoHost != null) nekoHost.ShowNotice("❌ 未找到 Antigravity 可执行文件", "oops");
                                    return;
                                }
                                string hintEmail = (arg ?? "").Trim();
                                Log("[🔑] 准备登录新账号" + (string.IsNullOrEmpty(hintEmail) ? "" : " (" + hintEmail + ")") + "：保存当前快照 -> 暂隐桌宠 -> 清空登录态 -> 重启 Antigravity...");
                                if (nekoHost != null)
                                {
                                    nekoHost.ResetQuotaCache();
                                    nekoHost.SetLoginYieldMode(true);
                                }
                                // 主动断开旧 CDP 会话，避免关机过程中残留连接报错或干扰退出
                                foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                                {
                                    AttachedEntry oldAe;
                                    if (attached.TryRemove(kv.Key, out oldAe) && oldAe != null && oldAe.Session != null)
                                    {
                                        try { oldAe.Session.Close(); } catch { }
                                    }
                                }
                                AccountSwitchResult swRes = AccountVaultHelper.PrepareNewAccountLoginLifecycle(
                                    () => CdpHelper.CloseAntigravityGracefully(4000, true),
                                    () => CdpHelper.LaunchAntigravityWithCdp(exePath, 0)
                                );
                                lock (accountLock)
                                {
                                    accountSwitchGuardUntilUtc = DateTime.UtcNow.AddSeconds(40);
                                    if (swRes.Ok) waitingLoginCaptureUntilUtc = DateTime.UtcNow.AddMinutes(5);
                                }
                                if (swRes.Ok)
                                {
                                    lock (accountLock)
                                    {
                                        pendingSwitchWelcome = string.IsNullOrEmpty(hintEmail)
                                            ? "🔑 新账号登录完成后，宠物会自动永久记住该账号~"
                                            : "🔑 已完成 " + hintEmail + " 登录录入，随时可一键切换~";
                                    }
                                    // 等待新实例 DevToolsActivePort 就绪（最长 8s），再解除切换态并发锁
                                    DateTime portWaitUntil = DateTime.UtcNow.AddSeconds(8);
                                    while (DateTime.UtcNow < portWaitUntil)
                                    {
                                        if (CdpHelper.ReadPort(overridePort).HasValue) break;
                                        await Task.Delay(250).ConfigureAwait(false);
                                    }
                                    try { wakePollEvent.Set(); } catch { }
                                }
                                else if (nekoHost != null)
                                {
                                    nekoHost.SetLoginYieldMode(false);
                                    nekoHost.ShowNotice("❌ 重启进入登录页失败 (" + swRes.Reason + ")", "oops");
                                }
                            }
                            finally
                            {
                                Interlocked.Exchange(ref accountSwitchingFlag, 0);
                            }
                        }
                        else if (action == "switch" || action == "autoSwitchTo")
                        {
                            bool isManualSwitch = (action == "switch");
                            if (Interlocked.CompareExchange(ref accountSwitchingFlag, 1, 0) != 0)
                            {
                                if (nekoHost != null) nekoHost.ShowNotice("⏳ 正在执行账号切换，请稍候...", "ciallo");
                                return;
                            }
                            try
                            {
                                lock (accountLock)
                                {
                                    accountSwitchGuardUntilUtc = DateTime.UtcNow.AddSeconds(40);
                                }
                                string targetEmail = (arg ?? "").Trim().ToLowerInvariant();
                                string exePath = CdpHelper.FindAntigravityExePath();
                                if (string.IsNullOrEmpty(exePath))
                                {
                                    if (nekoHost != null) nekoHost.ShowNotice("❌ 未找到 Antigravity 可执行文件，无法重启切号", "oops");
                                    return;
                                }
                                Log("[🔑] 开始切换账号至 " + targetEmail + "（采集待恢复对话 -> 关闭 Antigravity -> 替换凭证 -> 重启）...");
                                await collectAndPersistPendingResumeAsync(targetEmail, isManualSwitch ? "switch" : "autoSwitch").ConfigureAwait(false);
                                if (nekoHost != null)
                                {
                                    nekoHost.ResetQuotaCache();
                                    nekoHost.ShowNotice("⚡ 正在关闭 Antigravity 并切换至 " + targetEmail + "...", "ciallo");
                                }
                                // 主动关闭并清理旧 CDP 会话，防止关闭宿主时 WebSocket 阻塞/重连竞态
                                foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                                {
                                    AttachedEntry oldAe;
                                    if (attached.TryRemove(kv.Key, out oldAe) && oldAe != null && oldAe.Session != null)
                                    {
                                        try { oldAe.Session.Close(); } catch { }
                                    }
                                }

                                AccountSwitchResult swRes = AccountVaultHelper.SwitchAccountWithLifecycle(
                                    targetEmail,
                                    () => CdpHelper.CloseAntigravityGracefully(4000, true),
                                    () => CdpHelper.LaunchAntigravityWithCdp(exePath, 0)
                                );
                                if (swRes.Ok && isManualSwitch)
                                {
                                    // 若用户手动切去了非优先号，给予 5 分钟防拉回宽限，避免临时查看其他号立刻被拉回优先号
                                    AccountVaultState stAfter = AccountVaultHelper.ReadVaultState();
                                    bool targetIsPrio = false;
                                    for (int pi = 0; pi < stAfter.Accounts.Count; pi++)
                                    {
                                        if (string.Equals(stAfter.Accounts[pi].Email, targetEmail, StringComparison.OrdinalIgnoreCase))
                                        {
                                            targetIsPrio = stAfter.Accounts[pi].Priority;
                                            break;
                                        }
                                    }
                                    if (!targetIsPrio)
                                    {
                                        lock (accountLock)
                                        {
                                            suppressAutoSwitchUntilUtc = DateTime.UtcNow.AddMinutes(5);
                                        }
                                    }
                                }
                                if (swRes.Ok)
                                {
                                    // 无论手动或自动切号，成功后给予至少 3 分钟防重复切号冷却（手动切非优先号维持 5 分钟）
                                    DateTime nextSuppress = DateTime.UtcNow.AddMinutes(3);
                                    lock (accountLock)
                                    {
                                        if (nextSuppress > suppressAutoSwitchUntilUtc) suppressAutoSwitchUntilUtc = nextSuppress;
                                        accountSwitchGuardUntilUtc = DateTime.UtcNow.AddSeconds(40);
                                        pendingSwitchWelcome = "✅ 已切换至账号 " + swRes.ActiveEmail;
                                    }
                                    Log("[✓] 账号切换完成并已重启 Antigravity: " + swRes.ActiveEmail);
                                    // 等待新实例 DevToolsActivePort 就绪（最长 8s），再解除切换态，防止新进程刚启动就被后台定时器争抢
                                    DateTime portWaitUntil = DateTime.UtcNow.AddSeconds(8);
                                    while (DateTime.UtcNow < portWaitUntil)
                                    {
                                        if (CdpHelper.ReadPort(overridePort).HasValue) break;
                                        await Task.Delay(250).ConfigureAwait(false);
                                    }
                                    try { wakePollEvent.Set(); } catch { }
                                }
                                else
                                {
                                    AccountVaultHelper.ClearPendingResume();
                                    string failMsg = "❌ 切换账号失败 (" + swRes.Reason + ")";
                                    Log("[!] " + failMsg);
                                    if (nekoHost != null) nekoHost.ShowNotice(failMsg, "oops");
                                }
                            }
                            finally
                            {
                                Interlocked.Exchange(ref accountSwitchingFlag, 0);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("[!] 账号调度异常: " + ex.Message);
                    }
                };

                Action<string, string> dispatchAccountAction = (action, arg) =>
                {
                    Task ignoredAccTask = Task.Run(() => handleAccountActionAsync(action, arg));
                };

                if (!_noDesktop && !IsTempTestDir(_baseDir))
                {
                    bool mascotOn = !initCfg.ContainsKey("mascot") || !string.Equals(Convert.ToString(initCfg["mascot"]), "off", StringComparison.OrdinalIgnoreCase);
                    bool desktopOn = !initCfg.ContainsKey("desktopPet") || !Equals(initCfg["desktopPet"], false);
                    nekoHost = DesktopNekoHost.TryStart(
                        _baseDir,
                        mascotOn && desktopOn,
                        (vis) =>
                        {
                            try { CdpHelper.UpdateConfigSetting(_baseDir, manifest, "desktopPet", vis); } catch { }
                        },
                        navigateConversation,
                        dispatchAccountAction);
                }

                string currentCodeHash;
                string currentCssHash;
                CdpHelper.ReadBundleAndCssHashes(_baseDir, manifest, out currentCodeHash, out currentCssHash);
                string currentExpr = CdpHelper.BuildInjectExpression(_baseDir, manifest);
                string currentConfigExpr = CdpHelper.BuildConfigScriptExpression(_baseDir, manifest, currentCodeHash);
                object exprLock = new object();
                bool hadAttachedWindow = false;
                EventWaitHandle stopSignal = new EventWaitHandle(false, EventResetMode.ManualReset, "Local\\AGYClaudeStyleStop_" + dirHash);

                RegisteredWaitHandle stopWaitReg = ThreadPool.RegisterWaitForSingleObject(stopSignal, (state, timedOut) =>
                {
                    try { exitEvent.Set(); } catch { }
                }, null, -1, true);

                AppDomain.CurrentDomain.ProcessExit += (s, e) =>
                {
                    try { exitEvent.Set(); } catch { }
                    ReleasePidFile(selfPid);
                };

                Func<AttachedEntry, string, string, bool, Task<Dictionary<string, object>>> applyAsync = async (entry, fullExprToUse, configExprToUse, refreshOnly) =>
                {
                    if (refreshOnly && !string.IsNullOrEmpty(entry.BootstrapScriptId) && !string.IsNullOrEmpty(configExprToUse))
                    {
                        if (!string.IsNullOrEmpty(entry.ConfigScriptId))
                        {
                            try
                            {
                                Dictionary<string, object> rmCfg = new Dictionary<string, object>(StringComparer.Ordinal);
                                rmCfg["identifier"] = entry.ConfigScriptId;
                                await entry.Session.SendAsync("Page.removeScriptToEvaluateOnNewDocument", rmCfg, 5000).ConfigureAwait(false);
                            }
                            catch { }
                            entry.ConfigScriptId = null;
                        }
                        Dictionary<string, object> addCfgParams = new Dictionary<string, object>(StringComparer.Ordinal);
                        addCfgParams["source"] = configExprToUse;
                        Dictionary<string, object> addCfgRes = await entry.Session.SendAsync("Page.addScriptToEvaluateOnNewDocument", addCfgParams, 15000).ConfigureAwait(false);
                        object cfgIdVal;
                        if (addCfgRes.TryGetValue("identifier", out cfgIdVal)) entry.ConfigScriptId = cfgIdVal as string;

                        try
                        {
                            object fastVal = await entry.Session.EvaluateAsync(configExprToUse, false).ConfigureAwait(false);
                            Dictionary<string, object> fastDict = fastVal as Dictionary<string, object>;
                            object stObj;
                            if (fastDict != null && fastDict.TryGetValue("status", out stObj) && string.Equals(stObj as string, "refreshed", StringComparison.Ordinal))
                            {
                                return fastDict;
                            }
                        }
                        catch { }
                    }

                    if (!string.IsNullOrEmpty(entry.ConfigScriptId))
                    {
                        try
                        {
                            Dictionary<string, object> rmCfg = new Dictionary<string, object>(StringComparer.Ordinal);
                            rmCfg["identifier"] = entry.ConfigScriptId;
                            await entry.Session.SendAsync("Page.removeScriptToEvaluateOnNewDocument", rmCfg, 5000).ConfigureAwait(false);
                        }
                        catch { }
                        entry.ConfigScriptId = null;
                    }
                    if (!string.IsNullOrEmpty(entry.BootstrapScriptId))
                    {
                        try
                        {
                            Dictionary<string, object> rmBoot = new Dictionary<string, object>(StringComparer.Ordinal);
                            rmBoot["identifier"] = entry.BootstrapScriptId;
                            await entry.Session.SendAsync("Page.removeScriptToEvaluateOnNewDocument", rmBoot, 5000).ConfigureAwait(false);
                        }
                        catch { }
                        entry.BootstrapScriptId = null;
                    }
                    Dictionary<string, object> addBootParams = new Dictionary<string, object>(StringComparer.Ordinal);
                    addBootParams["source"] = fullExprToUse;
                    Dictionary<string, object> addBootRes = await entry.Session.SendAsync("Page.addScriptToEvaluateOnNewDocument", addBootParams, 15000).ConfigureAwait(false);
                    object bootIdVal;
                    if (addBootRes.TryGetValue("identifier", out bootIdVal)) entry.BootstrapScriptId = bootIdVal as string;

                    if (!string.IsNullOrEmpty(configExprToUse))
                    {
                        Dictionary<string, object> addCfgParams = new Dictionary<string, object>(StringComparer.Ordinal);
                        addCfgParams["source"] = configExprToUse;
                        Dictionary<string, object> addCfgRes = await entry.Session.SendAsync("Page.addScriptToEvaluateOnNewDocument", addCfgParams, 15000).ConfigureAwait(false);
                        object cfgIdVal;
                        if (addCfgRes.TryGetValue("identifier", out cfgIdVal)) entry.ConfigScriptId = cfgIdVal as string;
                        try
                        {
                            await entry.Session.EvaluateAsync(configExprToUse, false).ConfigureAwait(false);
                        }
                        catch { }
                    }

                    object evalVal = await entry.Session.EvaluateAsync(fullExprToUse, false).ConfigureAwait(false);
                    return evalVal as Dictionary<string, object>;
                };

                Func<CdpPageInfo, Task> attachAsync = async (page) =>
                {
                    if (!attached.TryAdd(page.Id, null)) return;
                    CdpSession session = null;
                    try
                    {
                        session = await CdpSession.ConnectAsync(page.WebSocketDebuggerUrl, 4000).ConfigureAwait(false);
                        AttachedEntry entry = new AttachedEntry();
                        entry.Session = session;
                        entry.BootstrapScriptId = null;
                        entry.ConfigScriptId = null;
                        entry.Title = CdpHelper.ShortTitle(page);
                        entry.Url = page.Url ?? "";
                        entry.IsMainPage = string.Equals(page.Type, "page", StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrEmpty(entry.Url) && !entry.Url.StartsWith("plugin://", StringComparison.OrdinalIgnoreCase));

                        // 绝不向 Antigravity 登录/授权页注入脚本或汉化器，防止干扰官方登录流程，并自动让出桌宠置顶
                        if (entry.IsMainPage && !IsTempTestDir(_baseDir))
                        {
                            try
                            {
                                const string loginProbeJs = "(() => { try { "
                                    + "if (document.querySelector('[data-testid=\"conversation-view\"], [data-testid=\"agent-input-box\"], [data-testid=\"conversation-row-sidebar\"], [data-testid=\"home-greeting\"], [data-testid=\"new-conversation-button\"], .agy-home')) return 'app'; "
                                    + "const t = (document.body && document.body.innerText || ''); "
                                    + "if (/Welcome to Antigravity|Continue with Google|Use Business Account|Sign in to Antigravity|使用 Google 继续|登录遇到问题/i.test(t)) return 'login'; "
                                    + "return 'other'; } catch (e) { return 'other'; } })()";
                                object probeVal = await session.EvaluateAsync(loginProbeJs, false).ConfigureAwait(false);
                                if (string.Equals(Convert.ToString(probeVal), "login", StringComparison.Ordinal))
                                {
                                    AttachedEntry ignLogin;
                                    attached.TryRemove(page.Id, out ignLogin);
                                    try { session.Close(); } catch { }
                                    bool shouldLog = false;
                                    lock (accountLock)
                                    {
                                        loginPageYieldUntilUtc = DateTime.UtcNow.AddSeconds(6);
                                        if ((DateTime.UtcNow - lastLoginPageLogUtc).TotalSeconds >= 20.0)
                                        {
                                            lastLoginPageLogUtc = DateTime.UtcNow;
                                            shouldLog = true;
                                        }
                                    }
                                    if (nekoHost != null) nekoHost.SetLoginYieldMode(true);
                                    if (shouldLog) Log("[🔑] 检测到 Antigravity 官方登录页，跳过注入并暂隐桌宠以免遮挡/干扰登录");
                                    return;
                                }
                            }
                            catch { }
                        }

                        attached[page.Id] = entry;

                        session.OnClose = () =>
                        {
                            AttachedEntry ignored;
                            attached.TryRemove(page.Id, out ignored);
                            if (nekoHost != null) nekoHost.RemoveSource(page.Id);
                            Log("[-] 窗口已关闭: " + entry.Title);
                        };

                        await session.SendAsync("Page.enable", null, 5000).ConfigureAwait(false);
                        session.On("Runtime.bindingCalled", (p) =>
                        {
                            object bNameObj;
                            object payloadObj;
                            if (!p.TryGetValue("name", out bNameObj) || !(bNameObj is string)) return;
                            if (!p.TryGetValue("payload", out payloadObj) || !(payloadObj is string)) return;
                            string bName = (string)bNameObj;
                            if (string.Equals(bName, "__agCsNekoBinding", StringComparison.Ordinal))
                            {
                                try
                                {
                                    Dictionary<string, object> kvSync = MiniJson.ParseObject((string)payloadObj);
                                    object syncObj;
                                    if (kvSync.TryGetValue("__agCsNekoSync", out syncObj) && syncObj is Dictionary<string, object>)
                                    {
                                        if (nekoHost != null) nekoHost.UpdateTelemetry((Dictionary<string, object>)syncObj, page.Id, entry.Title);
                                    }
                                }
                                catch { }
                                return;
                            }
                            if (string.Equals(bName, "__agCsAccountBinding", StringComparison.Ordinal))
                            {
                                try
                                {
                                    Dictionary<string, object> kvAcc = MiniJson.ParseObject((string)payloadObj);
                                    string reqType = kvAcc.ContainsKey("type") && kvAcc["type"] != null ? Convert.ToString(kvAcc["type"]) : "";
                                    if (string.Equals(reqType, "syncLiveQuota", StringComparison.Ordinal))
                                    {
                                        AccountVaultState prevSt = AccountVaultHelper.ReadVaultState();
                                        HashSet<string> prevCaptured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                        for (int pi = 0; pi < prevSt.Accounts.Count; pi++)
                                        {
                                            if (prevSt.Accounts[pi].HasSnapshot && !string.IsNullOrEmpty(prevSt.Accounts[pi].Email))
                                                prevCaptured.Add(prevSt.Accounts[pi].Email);
                                        }
                                        AccountVaultHelper.UpdateAccountQuotaFromLive(kvAcc);
                                        AccountVaultState afterSt = AccountVaultHelper.ReadVaultState();
                                        if (!string.IsNullOrEmpty(afterSt.ActiveEmail) && !prevCaptured.Contains(afterSt.ActiveEmail))
                                        {
                                            int capCount = 0;
                                            bool activeNowCaptured = false;
                                            for (int ai = 0; ai < afterSt.Accounts.Count; ai++)
                                            {
                                                if (afterSt.Accounts[ai].HasSnapshot)
                                                {
                                                    capCount++;
                                                    if (string.Equals(afterSt.Accounts[ai].Email, afterSt.ActiveEmail, StringComparison.OrdinalIgnoreCase))
                                                        activeNowCaptured = true;
                                                }
                                            }
                                            if (activeNowCaptured && capCount > 0)
                                            {
                                                string capMsg = string.Format("🎉 已自动录入账号 {0}（当前共 {1} 个可切换账号）", afterSt.ActiveEmail, capCount);
                                                Log("[🔑] " + capMsg);
                                                if (nekoHost != null) nekoHost.ShowNotice(capMsg, "ciallo");
                                            }
                                        }
                                        Task ignoredPush = Task.Run(() => pushAccountsSnapshotAsync());
                                        long hNow = AccountVaultHelper.NowMs();
                                        if (!string.IsNullOrEmpty(afterSt.ActiveEmail) &&
                                            !AccountVaultHelper.HasCompleteDualPoolForEmail(afterSt, afterSt.ActiveEmail, hNow) &&
                                            (hNow - lastLiveDualHealMs) >= 20000L)
                                        {
                                            lastLiveDualHealMs = hNow;
                                            Task ignoredHeal = Task.Run(async delegate()
                                            {
                                                try
                                                {
                                                    int healed = await AccountVaultHelper.RefreshAllAccountsQuotaAsync().ConfigureAwait(false);
                                                    if (healed > 0) await pushAccountsSnapshotAsync().ConfigureAwait(false);
                                                }
                                                catch { }
                                            });
                                        }
                                    }
                                    else if (string.Equals(reqType, "requestList", StringComparison.Ordinal))
                                    {
                                        dispatchAccountAction("requestList", "");
                                    }
                                    else if (string.Equals(reqType, "captureCurrent", StringComparison.Ordinal))
                                    {
                                        dispatchAccountAction("capture", "");
                                    }
                                    else if (string.Equals(reqType, "syncCockpit", StringComparison.Ordinal))
                                    {
                                        dispatchAccountAction("syncCockpit", "");
                                    }
                                    else if (string.Equals(reqType, "refreshAll", StringComparison.Ordinal))
                                    {
                                        dispatchAccountAction("refreshAll", "");
                                    }
                                    else if (string.Equals(reqType, "setAutoSwitch", StringComparison.Ordinal))
                                    {
                                        bool wantOn = kvAcc.ContainsKey("enabled") && Equals(kvAcc["enabled"], true);
                                        AccountVaultState stAcc = AccountVaultHelper.ReadVaultState();
                                        stAcc.AutoSwitchEnabled = wantOn;
                                        AccountVaultHelper.WriteVaultState(stAcc);
                                        Task ignoredPush = Task.Run(() => pushAccountsSnapshotAsync());
                                    }
                                    else if (string.Equals(reqType, "setThreshold", StringComparison.Ordinal))
                                    {
                                        string th = kvAcc.ContainsKey("threshold") && kvAcc["threshold"] != null ? Convert.ToString(kvAcc["threshold"]) : "5";
                                        dispatchAccountAction("setThreshold", th);
                                    }
                                    else if (string.Equals(reqType, "togglePriority", StringComparison.Ordinal))
                                    {
                                        string em = kvAcc.ContainsKey("email") && kvAcc["email"] != null ? Convert.ToString(kvAcc["email"]) : "";
                                        dispatchAccountAction("togglePriority", em);
                                    }
                                    else if (string.Equals(reqType, "setPriorityReturn", StringComparison.Ordinal))
                                    {
                                        bool wantOn = kvAcc.ContainsKey("enabled") && Equals(kvAcc["enabled"], true);
                                        AccountVaultState stAcc = AccountVaultHelper.ReadVaultState();
                                        stAcc.PriorityReturnEnabled = wantOn;
                                        AccountVaultHelper.WriteVaultState(stAcc);
                                        Task ignoredPush = Task.Run(() => pushAccountsSnapshotAsync());
                                    }
                                    else if (string.Equals(reqType, "setAutoResume", StringComparison.Ordinal))
                                    {
                                        bool wantOn = kvAcc.ContainsKey("enabled") && Equals(kvAcc["enabled"], true);
                                        AccountVaultState stAcc = AccountVaultHelper.ReadVaultState();
                                        stAcc.AutoResumeEnabled = wantOn;
                                        AccountVaultHelper.WriteVaultState(stAcc);
                                        Task ignoredPush = Task.Run(() => pushAccountsSnapshotAsync());
                                    }
                                    else if (string.Equals(reqType, "loginNew", StringComparison.Ordinal))
                                    {
                                        string em = kvAcc.ContainsKey("email") && kvAcc["email"] != null ? Convert.ToString(kvAcc["email"]) : "";
                                        dispatchAccountAction("loginNew", em);
                                    }
                                    else if (string.Equals(reqType, "switchAccount", StringComparison.Ordinal))
                                    {
                                        string em = kvAcc.ContainsKey("email") && kvAcc["email"] != null ? Convert.ToString(kvAcc["email"]) : "";
                                        dispatchAccountAction("switch", em);
                                    }
                                    else if (string.Equals(reqType, "autoSwitchIfDepleted", StringComparison.Ordinal))
                                    {
                                        string grp = kvAcc.ContainsKey("activeGroup") && kvAcc["activeGroup"] != null ? Convert.ToString(kvAcc["activeGroup"]) : "";
                                        string rsn = kvAcc.ContainsKey("reason") && kvAcc["reason"] != null ? Convert.ToString(kvAcc["reason"]) : "";
                                        bool isQErr = (kvAcc.ContainsKey("quotaError") && Equals(kvAcc["quotaError"], true))
                                            || string.Equals(rsn, "quota_error", StringComparison.Ordinal);
                                        dispatchAccountAction(isQErr ? "autoSwitchQuotaErr" : "autoSwitch", grp);
                                    }
                                }
                                catch { }
                                return;
                            }
                            if (!string.Equals(bName, manifest.SettingBinding, StringComparison.Ordinal)) return;
                            try
                            {
                                Dictionary<string, object> kv = MiniJson.ParseObject((string)payloadObj);
                                object kObj;
                                object vObj;
                                if (kv.TryGetValue("key", out kObj) && kObj is string && kv.TryGetValue("value", out vObj))
                                {
                                    string key = (string)kObj;
                                    if (string.Equals(key, "__fileAction", StringComparison.Ordinal))
                                    {
                                        Dictionary<string, object> fa = vObj as Dictionary<string, object>;
                                        if (fa != null)
                                        {
                                            string reqId = fa.ContainsKey("reqId") && fa["reqId"] != null ? Convert.ToString(fa["reqId"]) : "";
                                            string faType = fa.ContainsKey("type") && fa["type"] != null ? Convert.ToString(fa["type"]) : "";
                                            string faUri = fa.ContainsKey("uri") && fa["uri"] != null ? Convert.ToString(fa["uri"]) : "";
                                            Task ignoredFa = Task.Run(() =>
                                            {
                                                string faBrowser = "ego";
                                                try
                                                {
                                                    Dictionary<string, object> curCfg = CdpHelper.ReadConfig(_baseDir, manifest);
                                                    object bPrefObj;
                                                    if (curCfg.TryGetValue("htmlBrowser", out bPrefObj) && bPrefObj != null)
                                                    {
                                                        string bPref = Convert.ToString(bPrefObj).Trim();
                                                        if (!string.IsNullOrEmpty(bPref)) faBrowser = bPref;
                                                    }
                                                }
                                                catch { }
                                                string faErr;
                                                bool faOk = FileActionHelper.ExecuteFileAction(faType, faUri, faBrowser, out faErr);
                                                if (!faOk) Log("[📂] 文件操作失败 (" + faType + "): " + faErr);
                                                if (!string.IsNullOrEmpty(reqId))
                                                {
                                                    Dictionary<string, object> reply = new Dictionary<string, object>(StringComparer.Ordinal);
                                                    reply["ok"] = faOk;
                                                    if (!faOk) reply["error"] = faErr ?? "操作失败";
                                                    string expr = "window.__agCsFileActionReply && window.__agCsFileActionReply("
                                                        + MiniJson.StringifyString(reqId) + ", " + MiniJson.Stringify(reply, false) + ");";
                                                    Dictionary<string, object> evalP = new Dictionary<string, object>(StringComparer.Ordinal);
                                                    evalP["expression"] = expr;
                                                    try
                                                    {
                                                        session.SendAsync("Runtime.evaluate", evalP, 4000).GetAwaiter().GetResult();
                                                    }
                                                    catch { }
                                                }
                                            });
                                        }
                                        return;
                                    }
                                    if (CdpHelper.UpdateConfigSetting(_baseDir, manifest, key, vObj))
                                    {
                                        Log("[⚙] 设置已保存: " + key + " = " + MiniJson.Stringify(vObj, false));
                                        if (nekoHost != null && (key == "desktopPet" || key == "mascot"))
                                        {
                                            Dictionary<string, object> nextCfg = CdpHelper.ReadConfig(_baseDir, manifest);
                                            bool mOn = !nextCfg.ContainsKey("mascot") || !string.Equals(Convert.ToString(nextCfg["mascot"]), "off", StringComparison.OrdinalIgnoreCase);
                                            bool dOn = !nextCfg.ContainsKey("desktopPet") || !Equals(nextCfg["desktopPet"], false);
                                            Dictionary<string, object> t = new Dictionary<string, object>(StringComparer.Ordinal);
                                            t["enabled"] = mOn && dOn;
                                            nekoHost.UpdateTelemetry(t);
                                        }
                                    }
                                }
                            }
                            catch { }
                        });

                        await session.SendAsync("Runtime.enable", null, 5000).ConfigureAwait(false);
                        Dictionary<string, object> bindParams = new Dictionary<string, object>(StringComparer.Ordinal);
                        bindParams["name"] = manifest.SettingBinding;
                        await session.SendAsync("Runtime.addBinding", bindParams, 5000).ConfigureAwait(false);
                        Dictionary<string, object> nekoBindParams = new Dictionary<string, object>(StringComparer.Ordinal);
                        nekoBindParams["name"] = "__agCsNekoBinding";
                        await session.SendAsync("Runtime.addBinding", nekoBindParams, 5000).ConfigureAwait(false);
                        Dictionary<string, object> accBindParams = new Dictionary<string, object>(StringComparer.Ordinal);
                        accBindParams["name"] = "__agCsAccountBinding";
                        await session.SendAsync("Runtime.addBinding", accBindParams, 5000).ConfigureAwait(false);

                        if (entry.IsMainPage && !string.IsNullOrEmpty(entry.Url) && entry.Url.IndexOf("#t=", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            // Antigravity 2.37 切号/冷启动时 language_server State refresh 常需 4~5s，放宽至最多 8s（完成即立刻跳出），避免打断 AuthBootstrap
                            for (int bi = 0; bi < 40; bi++)
                            {
                                await Task.Delay(200).ConfigureAwait(false);
                                if (session.IsClosed) break;
                                try
                                {
                                    object hObj = await session.EvaluateAsync("String(location.hash || '')", false).ConfigureAwait(false);
                                    string hStr = Convert.ToString(hObj) ?? "";
                                    if (hStr.IndexOf("t=", StringComparison.OrdinalIgnoreCase) < 0) break;
                                }
                                catch { break; }
                            }
                        }

                        string exprSnapshot;
                        string cfgExprSnapshot;
                        lock (exprLock)
                        {
                            exprSnapshot = currentExpr;
                            cfgExprSnapshot = currentConfigExpr;
                        }
                        Dictionary<string, object> res = await applyAsync(entry, exprSnapshot, cfgExprSnapshot, false).ConfigureAwait(false);
                        string status = (res != null && res.ContainsKey("status")) ? Convert.ToString(res["status"]) : "ok";
                        lock (exprLock) { hadAttachedWindow = true; }
                        Log(string.Format("[✓] 已注入 agy-pet: {0} ({1})", entry.Title, status));
                        if (entry.IsMainPage)
                        {
                            bool stillWaitingLogin = false;
                            lock (accountLock)
                            {
                                loginPageYieldUntilUtc = DateTime.MinValue;
                                stillWaitingLogin = DateTime.UtcNow <= waitingLoginCaptureUntilUtc;
                            }
                            if (!stillWaitingLogin && nekoHost != null) nekoHost.SetLoginYieldMode(false);
                            Task ignoredStallWatch = Task.Run(() => watchFreshWindowStallAsync(entry));
                            Task ignoredPushSnap = Task.Run(() => pushAccountsSnapshotAsync());
                            string welcomeText = "";
                            lock (accountLock)
                            {
                                if (!string.IsNullOrEmpty(pendingSwitchWelcome))
                                {
                                    welcomeText = pendingSwitchWelcome;
                                    pendingSwitchWelcome = "";
                                }
                            }
                            if (!string.IsNullOrEmpty(welcomeText) && nekoHost != null)
                            {
                                nekoHost.ShowNotice(welcomeText, "ciallo");
                            }
                            if (Volatile.Read(ref accountSwitchingFlag) == 0 && AccountVaultHelper.ReadPendingResume() != null)
                            {
                                Task ignoredResume = Task.Run(() => tryResumePendingAfterSwitchAsync());
                            }
                        }

                        string actCid = "";
                        string actTitle = "";
                        string actWinTitle = "";
                        bool shouldAct = false;
                        if (entry.IsMainPage)
                        {
                            lock (activateLock)
                            {
                                if (DateTime.UtcNow <= pendingActivateUntilUtc && (!string.IsNullOrEmpty(pendingActivateCid) || !string.IsNullOrEmpty(pendingActivateTitle)))
                                {
                                    actCid = pendingActivateCid;
                                    actTitle = pendingActivateTitle;
                                    actWinTitle = pendingActivateWinTitle;
                                    shouldAct = true;
                                }
                            }
                        }
                        if (shouldAct)
                        {
                            Task ignoredAct = Task.Run(() => activateEntryAsync(entry, actCid, actTitle, actWinTitle, true));
                        }
                    }
                    catch (Exception ex)
                    {
                        AttachedEntry removed;
                        if (attached.TryRemove(page.Id, out removed) && removed != null && removed.Session != null)
                        {
                            try { removed.Session.Close(); } catch { }
                        }
                        if (session != null)
                        {
                            try { session.Close(); } catch { }
                        }
                        Log(string.Format("[!] 注入失败，稍后重试: {0} — {1}", CdpHelper.ShortTitle(page), ex.Message));
                    }
                };

                Timer reloadTimer = null;
                string pendingFilename = null;
                object timerLock = new object();

                FileSystemWatcher fsw = null;
                try
                {
                    fsw = new FileSystemWatcher(_baseDir);
                    fsw.IncludeSubdirectories = false;
                    fsw.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime;
                    FileSystemEventHandler onFsChange = (sender, e) =>
                    {
                        string name = e.Name;
                        if (string.IsNullOrEmpty(name) || name.StartsWith(".", StringComparison.Ordinal)) return;
                        if (string.Equals(name, "desktop-pet.json", StringComparison.OrdinalIgnoreCase)) return;
                        if (!name.EndsWith(".css", StringComparison.OrdinalIgnoreCase) &&
                            !name.EndsWith(".js", StringComparison.OrdinalIgnoreCase) &&
                            !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }
                        lock (timerLock)
                        {
                            pendingFilename = name;
                            if (reloadTimer == null)
                            {
                                reloadTimer = new Timer(async (_) =>
                                {
                                    string changedName;
                                    lock (timerLock) { changedName = pendingFilename; }
                                    try
                                    {
                                        manifest = PluginManifest.Load(_baseDir);
                                        Dictionary<string, object> nextCfg = CdpHelper.ReadConfig(_baseDir, manifest);
                                        string nextCodeHash;
                                        string nextCssHash;
                                        CdpHelper.ReadBundleAndCssHashes(_baseDir, manifest, out nextCodeHash, out nextCssHash);
                                        string nextConfigExpr = CdpHelper.BuildConfigScriptExpression(_baseDir, manifest, nextCodeHash);
                                        bool refreshOnly;
                                        string nextExpr;
                                        lock (exprLock)
                                        {
                                            refreshOnly = !string.IsNullOrEmpty(currentCodeHash) &&
                                                string.Equals(nextCodeHash, currentCodeHash, StringComparison.Ordinal) &&
                                                string.Equals(nextCssHash, currentCssHash, StringComparison.Ordinal);
                                            nextExpr = refreshOnly ? currentExpr : CdpHelper.BuildInjectExpression(_baseDir, manifest);
                                            currentCodeHash = nextCodeHash;
                                            currentCssHash = nextCssHash;
                                            currentExpr = nextExpr;
                                            currentConfigExpr = nextConfigExpr;
                                            cfgAutoRelaunch = GetConfigBool(nextCfg, "autoRelaunchWithCdp", true);
                                            cfgExitOnHostClose = GetConfigBool(nextCfg, "exitOnHostClose", false);
                                        }

                                        int n = 0;
                                        foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                                        {
                                            AttachedEntry entry = kv.Value;
                                            if (entry == null) continue;
                                            try
                                            {
                                                await applyAsync(entry, nextExpr, nextConfigExpr, refreshOnly).ConfigureAwait(false);
                                                n++;
                                            }
                                            catch { }
                                        }
                                        Log(string.Format("[↻] {0} 已变更，已热更新 {1} 个窗口{2}", changedName, n, refreshOnly ? "（轻量配置同步）" : ""));
                                    }
                                    catch (Exception ex)
                                    {
                                        Log("[!] 读取文件失败: " + ex.Message);
                                    }
                                }, null, 180, Timeout.Infinite);
                            }
                            else
                            {
                                reloadTimer.Change(180, Timeout.Infinite);
                            }
                        }
                    };
                    fsw.Changed += onFsChange;
                    fsw.Created += onFsChange;
                    fsw.Renamed += (s, e) => onFsChange(s, e);
                    fsw.EnableRaisingEvents = true;
                }
                catch { }

                bool isExplicitPort = overridePort.HasValue || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AG_CDP_PORT"));
                int? lastPort = null;
                int consecutivePortFailures = 0;
                int noCdpRunningTicks = 0;
                string warnedNoCdpSig = "";
                string relaunchedPidSig = "";
                bool relaunchAttemptedForCurrentRun = false;
                DateTime lastRelaunchUtc = DateTime.MinValue;
                string cdpFlagCheckedSig = "";
                bool cdpFlagCheckedVal = false;
                DateTime watchStartUtc = DateTime.UtcNow;
                Timer accountRefreshTimer = new Timer((_) =>
                {
                    try
                    {
                        if (Volatile.Read(ref accountSwitchingFlag) != 0) return;
                        Task ignoredRef = Task.Run(async () =>
                        {
                            try
                            {
                                await AccountVaultHelper.RefreshAllAccountsQuotaAsync().ConfigureAwait(false);
                                await pushAccountsSnapshotAsync().ConfigureAwait(false);
                            }
                            catch { }
                        });
                    }
                    catch { }
                }, null, 4000, 45000);

                try
                {
                    while (!exitEvent.IsSet)
                    {
                        if (parentPid.HasValue && !CdpHelper.IsProcessAlive(parentPid.Value))
                        {
                            Log("[*] 父进程 " + parentPid.Value + " 已退出，守护进程自动停止");
                            break;
                        }

                        // 登录等待期间：轮询 Windows 凭据管理器，一旦官方登录完成立即自动录入快照并恢复桌宠显示
                        if (!IsTempTestDir(_baseDir))
                        {
                            bool checkLoginCap = false;
                            bool shouldRestoreYield = false;
                            lock (accountLock)
                            {
                                if (waitingLoginCaptureUntilUtc > DateTime.MinValue)
                                {
                                    if (DateTime.UtcNow <= waitingLoginCaptureUntilUtc) checkLoginCap = true;
                                    else
                                    {
                                        waitingLoginCaptureUntilUtc = DateTime.MinValue;
                                        shouldRestoreYield = true;
                                    }
                                }
                                else if (loginPageYieldUntilUtc > DateTime.MinValue && DateTime.UtcNow > loginPageYieldUntilUtc)
                                {
                                    loginPageYieldUntilUtc = DateTime.MinValue;
                                    shouldRestoreYield = true;
                                }
                            }
                            if (checkLoginCap && Volatile.Read(ref accountSwitchingFlag) == 0)
                            {
                                string liveEmail;
                                if (AccountVaultHelper.HasValidLiveCredential(out liveEmail))
                                {
                                    string capMsg;
                                    AccountRecordInfo capRec = AccountVaultHelper.CaptureCurrentAccount(out capMsg);
                                    lock (accountLock)
                                    {
                                        waitingLoginCaptureUntilUtc = DateTime.MinValue;
                                        loginPageYieldUntilUtc = DateTime.MinValue;
                                    }
                                    if (nekoHost != null) nekoHost.SetLoginYieldMode(false);
                                    if (capRec != null)
                                    {
                                        AccountVaultState afterCap = AccountVaultHelper.ReadVaultState();
                                        int capCnt = 0;
                                        for (int ci = 0; ci < afterCap.Accounts.Count; ci++) { if (afterCap.Accounts[ci].HasSnapshot) capCnt++; }
                                        string okMsg = string.Format("🎉 已自动录入账号 {0}（当前共 {1} 个可切换账号）", capRec.Email, capCnt);
                                        Log("[🔑] " + okMsg);
                                        if (nekoHost != null) nekoHost.ShowNotice(okMsg, "ciallo");
                                        Task ignoredP = Task.Run(() => pushAccountsSnapshotAsync());
                                    }
                                }
                            }
                            else if (shouldRestoreYield && nekoHost != null)
                            {
                                nekoHost.SetLoginYieldMode(false);
                            }
                            else if (!checkLoginCap && Volatile.Read(ref accountSwitchingFlag) == 0
                                && (DateTime.UtcNow - lastAutoLiveBindUtc).TotalSeconds >= 8.0)
                            {
                                // 自动感知外部切号（如通过 Cockpit Tools 或手动登录）：若当前真实登录号变化或未存快照，原地自动绑定/刷新快照
                                lastAutoLiveBindUtc = DateTime.UtcNow;
                                string liveEmail;
                                if (AccountVaultHelper.HasValidLiveCredential(out liveEmail))
                                {
                                    AccountVaultState curSt = AccountVaultHelper.ReadVaultState();
                                    AccountRecordInfo liveRec = null;
                                    for (int li = 0; li < curSt.Accounts.Count; li++)
                                    {
                                        if (string.Equals(curSt.Accounts[li].Email, liveEmail, StringComparison.OrdinalIgnoreCase))
                                        {
                                            liveRec = curSt.Accounts[li];
                                            break;
                                        }
                                    }
                                    bool activeChanged = !string.Equals(curSt.ActiveEmail, liveEmail, StringComparison.OrdinalIgnoreCase);
                                    bool needsFirstSnap = liveRec == null || !liveRec.HasSnapshot;
                                    if (activeChanged || needsFirstSnap)
                                    {
                                        string autoCapMsg;
                                        AccountRecordInfo capRec = AccountVaultHelper.CaptureCurrentAccount(out autoCapMsg);
                                        if (capRec != null)
                                        {
                                            lock (accountLock)
                                            {
                                                suppressAutoSwitchUntilUtc = DateTime.UtcNow.AddSeconds(90);
                                            }
                                            if (activeChanged && nekoHost != null)
                                            {
                                                nekoHost.ResetQuotaCache();
                                            }
                                            Log("[🔑] 自动感知当前已登录账号并绑定快照（已挂 90s 免自动切号保护）: " + capRec.Email);
                                            if (needsFirstSnap && nekoHost != null)
                                            {
                                                nekoHost.ShowNotice(string.Format("📸 检测到已登录 {0}，已自动绑定登录快照✦", capRec.Email), "ciallo");
                                            }
                                            Task ignoredP = Task.Run(() => pushAccountsSnapshotAsync());
                                        }
                                    }
                                }
                            }

                            // 优先账号 5h 额度恢复巡检（每 30 秒一次；仅在空闲无运行中任务且超过冷却与保护期时自动切回优先号）
                            if (!checkLoginCap && Volatile.Read(ref accountSwitchingFlag) == 0
                                && (DateTime.UtcNow - lastPriorityCheckUtc).TotalSeconds >= 30.0)
                            {
                                lastPriorityCheckUtc = DateTime.UtcNow;
                                bool inGuard = false;
                                lock (accountLock)
                                {
                                    inGuard = DateTime.UtcNow < suppressAutoSwitchUntilUtc || DateTime.UtcNow < accountSwitchGuardUntilUtc;
                                }
                                bool isBusy = nekoHost != null && nekoHost.HasRunningTask;
                                if (!inGuard && !isBusy)
                                {
                                    AccountVaultState pSt = AccountVaultHelper.ReadVaultState();
                                    long pNowMs = AccountVaultHelper.NowMs();
                                    long pCoolMs = Math.Max(30, pSt.AutoSwitchCooldownSec) * 1000L;
                                    if (pSt.AutoSwitchEnabled && pSt.PriorityReturnEnabled && (pNowMs - pSt.LastSwitchAtMs >= pCoolMs))
                                    {
                                        AccountRecordInfo cand = AccountVaultHelper.PickRecoveredPriorityAccount(pSt, pNowMs, 50.0);
                                        if (cand != null)
                                        {
                                            // 若缓存较旧，先联网/本地同步一次确认 5h 确实已恢复
                                            long candAgeMs = cand.Quota != null ? (pNowMs - cand.Quota.UpdatedAtMs) : long.MaxValue;
                                            if (candAgeMs > 60000L)
                                            {
                                                try { await AccountVaultHelper.RefreshAllAccountsQuotaAsync().ConfigureAwait(false); } catch { }
                                                pSt = AccountVaultHelper.ReadVaultState();
                                                pNowMs = AccountVaultHelper.NowMs();
                                                cand = AccountVaultHelper.PickRecoveredPriorityAccount(pSt, pNowMs, 50.0);
                                            }
                                            if (cand != null && (nekoHost == null || !nekoHost.HasRunningTask))
                                            {
                                                double? c5, cm5, cw, cmin, cp;
                                                long cr5, crw;
                                                bool cr5r, crwr;
                                                AccountVaultHelper.ComputeEffectiveQuota(cand, pNowMs, "", out c5, out cr5, out cr5r, out cm5, out cw, out crw, out crwr, out cmin, out cp);
                                                string pMsg = string.Format("⭐ 优先账号 {0} 的 5h 额度已恢复 ({1}%)，正在自动切回...", cand.Email, c5.HasValue ? Math.Round(c5.Value) : 100);
                                                Log("[🔑] " + pMsg);
                                                if (nekoHost != null) nekoHost.ShowNotice(pMsg, "ciallo");
                                                await handleAccountActionAsync("autoSwitchTo", cand.Email).ConfigureAwait(false);
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        int sleepMs = _pollMs;
                        try
                        {
                            int? port = CdpHelper.ReadPort(overridePort);
                            List<CdpPageInfo> pages = null;
                            if (port.HasValue)
                            {
                                try
                                {
                                    pages = await CdpHelper.ListPagesAsync(port.Value).ConfigureAwait(false);
                                }
                                catch
                                {
                                    pages = null;
                                }
                            }

                            if (port.HasValue && pages != null)
                            {
                                consecutivePortFailures = 0;
                                noCdpRunningTicks = 0;
                                warnedNoCdpSig = "";
                                relaunchAttemptedForCurrentRun = false;
                                cdpFlagCheckedSig = "";
                                cdpFlagCheckedVal = false;

                                if (!lastPort.HasValue || lastPort.Value != port.Value)
                                {
                                    // Close stale sessions if Antigravity restarted on a new port
                                    foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                                    {
                                        AttachedEntry oldEntry;
                                        if (attached.TryRemove(kv.Key, out oldEntry) && oldEntry != null && oldEntry.Session != null)
                                        {
                                            try { oldEntry.Session.Close(); } catch { }
                                        }
                                    }
                                    Log("[+] 连接到调试端口 " + port.Value);
                                    lastPort = port.Value;
                                }

                                List<Task> tasks = new List<Task>();
                                for (int i = 0; i < pages.Count; i++)
                                {
                                    CdpPageInfo pInfo = pages[i];
                                    AttachedEntry existingEntry;
                                    if (!attached.TryGetValue(pInfo.Id, out existingEntry))
                                    {
                                        tasks.Add(attachAsync(pInfo));
                                    }
                                    else if (existingEntry != null)
                                    {
                                        if (!string.IsNullOrEmpty(pInfo.Url)) existingEntry.Url = pInfo.Url;
                                        string freshTitle = CdpHelper.ShortTitle(pInfo);
                                        if (!string.IsNullOrEmpty(freshTitle)) existingEntry.Title = freshTitle;
                                        if (!existingEntry.IsMainPage &&
                                            (string.Equals(pInfo.Type, "page", StringComparison.OrdinalIgnoreCase) ||
                                             (!string.IsNullOrEmpty(existingEntry.Url) && !existingEntry.Url.StartsWith("plugin://", StringComparison.OrdinalIgnoreCase))))
                                        {
                                            existingEntry.IsMainPage = true;
                                        }
                                    }
                                }
                                if (tasks.Count > 0)
                                {
                                    await Task.WhenAll(tasks).ConfigureAwait(false);
                                }
                            }
                            else
                            {
                                consecutivePortFailures++;
                                if (consecutivePortFailures >= 3)
                                {
                                    foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                                    {
                                        AttachedEntry oldEntry;
                                        if (attached.TryRemove(kv.Key, out oldEntry) && oldEntry != null && oldEntry.Session != null)
                                        {
                                            try { oldEntry.Session.Close(); } catch { }
                                        }
                                    }
                                    lastPort = null;
                                }

                                bool hadWin;
                                bool autoRelaunch;
                                bool exitOnClose;
                                lock (exprLock)
                                {
                                    hadWin = hadAttachedWindow;
                                    autoRelaunch = cfgAutoRelaunch;
                                    exitOnClose = exitOnHostCloseFlag || cfgExitOnHostClose;
                                }

                                bool isAccountSwitchActive = Volatile.Read(ref accountSwitchingFlag) != 0;
                                lock (accountLock)
                                {
                                    if (DateTime.UtcNow <= accountSwitchGuardUntilUtc) isAccountSwitchActive = true;
                                }

                                List<int> runningPids = isExplicitPort ? new List<int>() : CdpHelper.GetAntigravityProcessIds();
                                if (!isAccountSwitchActive && exitOnClose && hadWin && attached.IsEmpty && consecutivePortFailures >= 3 && runningPids.Count == 0)
                                {
                                    Log("[*] Antigravity 宿主已关闭，守护进程自动退出");
                                    break;
                                }
                                if (!isAccountSwitchActive && exitOnClose && startupGraceEnabled && !hadWin && attached.IsEmpty && consecutivePortFailures >= 2 &&
                                    runningPids.Count == 0 && (DateTime.UtcNow - watchStartUtc).TotalSeconds >= startupGraceSeconds)
                                {
                                    Log(string.Format("[*] 超过启动宽限 ({0}s) 仍未检测到 Antigravity 窗口，监听自动退出", startupGraceSeconds));
                                    break;
                                }

                                if (runningPids.Count > 0)
                                {
                                    noCdpRunningTicks++;
                                    string pidSig = string.Join(",", runningPids);
                                    if (noCdpRunningTicks >= 3)
                                    {
                                        if (cdpFlagCheckedSig != pidSig)
                                        {
                                            cdpFlagCheckedSig = pidSig;
                                            cdpFlagCheckedVal = CdpHelper.HasAntigravityCdpFlag();
                                        }
                                        if (cdpFlagCheckedVal)
                                        {
                                            if (warnedNoCdpSig != "cdp:" + pidSig)
                                            {
                                                warnedNoCdpSig = "cdp:" + pidSig;
                                                Log("[*] 检测到 Antigravity 已携带 --remote-debugging-port 参数，继续等待调试端口响应...");
                                            }
                                        }
                                        else
                                        {
                                            if (warnedNoCdpSig != pidSig)
                                            {
                                                warnedNoCdpSig = pidSig;
                                                Log("[!] " + CdpHelper.CdpUnavailableMessage(true, port));
                                                if (!autoRelaunch)
                                                {
                                                    Log("[*] 提示：可在 config.json 中设置 \"autoRelaunchWithCdp\": true 以启用自动温和重启接管");
                                                }
                                            }
                                            if (autoRelaunch && !relaunchAttemptedForCurrentRun && relaunchedPidSig != pidSig &&
                                                (DateTime.UtcNow - lastRelaunchUtc).TotalSeconds >= 60.0)
                                            {
                                                relaunchedPidSig = pidSig;
                                                relaunchAttemptedForCurrentRun = true;
                                                lastRelaunchUtc = DateTime.UtcNow;
                                                Log("[↻] autoRelaunchWithCdp 已启用：正在温和重启 Antigravity 并附加 --remote-debugging-port=0 ...");
                                                bool ok = CdpHelper.RelaunchAntigravityWithCdp(null, 0, 8000);
                                                if (ok)
                                                {
                                                    Log("[✓] 已以 CDP 模式重启 Antigravity，等待窗口就绪...");
                                                    noCdpRunningTicks = 0;
                                                    relaunchAttemptedForCurrentRun = false;
                                                    cdpFlagCheckedSig = "";
                                                    cdpFlagCheckedVal = false;
                                                }
                                                else
                                                {
                                                    Log("[!] 自动重启未完成（为保护正在使用的会话已停止重复关窗），请从「Antigravity (AGY Pet)」快捷方式或完全退出后以 --remote-debugging-port=0 启动");
                                                }
                                            }
                                        }
                                    }
                                }
                                else
                                {
                                    noCdpRunningTicks = 0;
                                    warnedNoCdpSig = "";
                                    relaunchedPidSig = "";
                                    relaunchAttemptedForCurrentRun = false;
                                    cdpFlagCheckedSig = "";
                                    cdpFlagCheckedVal = false;
                                    if (consecutivePortFailures >= 3 && !(startupGraceEnabled && !hadWin))
                                    {
                                        sleepMs = Math.Max(_pollMs, 5000);
                                    }
                                }
                            }
                        }
                        catch { }

                        if (nekoHost != null && !nekoHost.IsPetUiAlive)
                        {
                            try
                            {
                                Log("[↻] 检测到桌面宠物窗体意外退出，正在自动恢复...");
                                try { nekoHost.Dispose(); } catch { }
                                Dictionary<string, object> curCfg = CdpHelper.ReadConfig(_baseDir, manifest);
                                bool mOn = !curCfg.ContainsKey("mascot") || !string.Equals(Convert.ToString(curCfg["mascot"]), "off", StringComparison.OrdinalIgnoreCase);
                                bool dOn = !curCfg.ContainsKey("desktopPet") || !Equals(curCfg["desktopPet"], false);
                                nekoHost = DesktopNekoHost.TryStart(
                                    _baseDir,
                                    mOn && dOn,
                                    (vis) => { try { CdpHelper.UpdateConfigSetting(_baseDir, manifest, "desktopPet", vis); } catch { } },
                                    navigateConversation,
                                    dispatchAccountAction);
                            }
                            catch { }
                        }

                        bool hasPendingActivate = false;
                        lock (activateLock)
                        {
                            hasPendingActivate = DateTime.UtcNow <= pendingActivateUntilUtc &&
                                (!string.IsNullOrEmpty(pendingActivateCid) || !string.IsNullOrEmpty(pendingActivateTitle));
                        }
                        int effectiveSleepMs = hasPendingActivate ? Math.Min(sleepMs, 250) : sleepMs;
                        WaitHandle.WaitAny(new WaitHandle[] { exitEvent.WaitHandle, wakePollEvent.WaitHandle }, effectiveSleepMs);
                        try { wakePollEvent.Reset(); } catch { }
                    }
                }
                finally
                {
                    if (nekoHost != null) { try { nekoHost.Dispose(); } catch { } }
                    if (accountRefreshTimer != null) { try { accountRefreshTimer.Dispose(); } catch { } }
                    if (fsw != null) { try { fsw.Dispose(); } catch { } }
                    if (reloadTimer != null) { try { reloadTimer.Dispose(); } catch { } }
                    foreach (KeyValuePair<string, AttachedEntry> kv in attached)
                    {
                        if (kv.Value != null && kv.Value.Session != null)
                        {
                            try { kv.Value.Session.Close(); } catch { }
                        }
                    }
                    try { stopWaitReg.Unregister(null); } catch { }
                    try { stopSignal.Dispose(); } catch { }
                    try { wakePollEvent.Dispose(); } catch { }
                    try { exitEvent.Dispose(); } catch { }
                    ReleasePidFile(selfPid);
                }
            }
            finally
            {
                if (hasMutex)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
                try { mutex.Dispose(); } catch { }
            }
            return 0;
        }
    }
}
