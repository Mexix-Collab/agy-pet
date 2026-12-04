using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AgyClaudeStyle
{
    public static class FileActionHelper
    {
        private static readonly Regex LineColAnchorRe = new Regex(
            @"#(?:L?\d+(?::C?\d+)?(?:-L?\d+(?::C?\d+)?)?)\z",
            RegexOptions.IgnoreCase | RegexOptions.Compiled
        );

        public static string StripLineColAnchor(string raw)
        {
            return string.IsNullOrEmpty(raw) ? "" : LineColAnchorRe.Replace(raw, "");
        }

        public static string ResolveLocalFilePath(string rawUri)
        {
            string input = (rawUri ?? "").Trim();
            if (input.Length == 0) throw new ArgumentException("路径为空");

            string fsPath = "";
            if (input.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                int qIdx = input.IndexOf('?');
                string withoutQuery = qIdx >= 0 ? input.Substring(0, qIdx) : input;
                string withoutAnchor = StripLineColAnchor(withoutQuery);
                string body = withoutAnchor.Substring(7); // strip file://
                if (body.StartsWith("localhost/", StringComparison.OrdinalIgnoreCase))
                {
                    body = body.Substring("localhost".Length);
                }
                else if (body.StartsWith("127.0.0.1/", StringComparison.OrdinalIgnoreCase))
                {
                    body = body.Substring("127.0.0.1".Length);
                }
                else if (!body.StartsWith("/", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("仅支持本地 file:// 路径");
                }
                try
                {
                    body = Uri.UnescapeDataString(body);
                }
                catch { }
                if (body.Length >= 3 && body[0] == '/' && char.IsLetter(body[1]) && body[2] == ':')
                {
                    body = body.Substring(1);
                }
                fsPath = body.Replace('/', '\\');
            }
            else if (input.StartsWith(@"\\", StringComparison.Ordinal) || input.StartsWith("//", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("不支持 UNC 网络路径");
            }
            else if ((input.Length >= 3 && char.IsLetter(input[0]) && input[1] == ':' && (input[2] == '\\' || input[2] == '/'))
                     || Path.IsPathRooted(input))
            {
                fsPath = StripLineColAnchor(input);
            }
            else
            {
                throw new InvalidOperationException("仅支持本地文件路径");
            }

            for (int i = 0; i < fsPath.Length; i++)
            {
                char ch = fsPath[i];
                if (ch < 0x20 || ch == 0x7f)
                {
                    throw new InvalidOperationException("路径包含非法控制字符");
                }
            }

            string normalized = Path.GetFullPath(fsPath);
            if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("不支持 UNC 网络路径");
            }
            return normalized;
        }

        private static bool EnsureExists(string path, out bool isDir, out string error)
        {
            isDir = Directory.Exists(path);
            if (isDir || File.Exists(path))
            {
                error = "";
                return true;
            }
            error = "文件或目录不存在: " + path;
            return false;
        }

        private const int ASFW_ANY = -1;
        private const int SW_SHOW = 5;
        private const int SW_RESTORE = 9;
        private static readonly IntPtr HWND_TOP = IntPtr.Zero;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const byte VK_MENU = 0x12;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP = 0x0002;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private static List<IntPtr> ListVisibleExplorerWindows()
        {
            List<IntPtr> list = new List<IntPtr>();
            EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                try
                {
                    if (!IsWindowVisible(hWnd)) return true;
                    StringBuilder cls = new StringBuilder(64);
                    GetClassName(hWnd, cls, cls.Capacity);
                    string clsName = cls.ToString();
                    if (string.Equals(clsName, "CabinetWClass", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(clsName, "ExploreWClass", StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(hWnd);
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        private static string ReadWindowTitle(IntPtr hWnd)
        {
            try
            {
                StringBuilder sb = new StringBuilder(260);
                GetWindowText(hWnd, sb, sb.Capacity);
                return sb.ToString();
            }
            catch
            {
                return "";
            }
        }

        public static bool ForceBringWindowToFront(IntPtr target)
        {
            if (target == IntPtr.Zero || !IsWindow(target)) return false;
            try { AllowSetForegroundWindow(ASFW_ANY); } catch { }
            if (!IsWindowVisible(target)) ShowWindow(target, SW_SHOW);
            if (IsIconic(target)) ShowWindow(target, SW_RESTORE);

            IntPtr fg = GetForegroundWindow();
            if (fg == target) return true;

            uint curTid = GetCurrentThreadId();
            uint ignoredPid;
            uint fgTid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out ignoredPid) : 0;
            uint targetTid = GetWindowThreadProcessId(target, out ignoredPid);

            bool attachedFg = false;
            bool attachedTarget = false;
            try
            {
                if (fgTid != 0 && fgTid != curTid)
                {
                    attachedFg = AttachThreadInput(curTid, fgTid, true);
                }
                if (targetTid != 0 && targetTid != curTid && targetTid != fgTid)
                {
                    attachedTarget = AttachThreadInput(curTid, targetTid, true);
                }
                BringWindowToTop(target);
                SetWindowPos(target, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                SetForegroundWindow(target);
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(curTid, targetTid, false);
                if (attachedFg) AttachThreadInput(curTid, fgTid, false);
            }

            if (GetForegroundWindow() != target)
            {
                try
                {
                    keybd_event(VK_MENU, 0x45, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
                    keybd_event(VK_MENU, 0x45, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
                    BringWindowToTop(target);
                    SetWindowPos(target, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                    SetForegroundWindow(target);
                }
                catch { }
            }
            return GetForegroundWindow() == target;
        }

        private static string GetExplorerTargetHint(string cleanPath, bool isDir, bool isDriveRoot)
        {
            if (isDriveRoot && cleanPath.Length >= 2)
            {
                return cleanPath.Substring(0, 2);
            }
            string dir = isDir ? cleanPath : Path.GetDirectoryName(cleanPath);
            if (string.IsNullOrEmpty(dir)) return cleanPath;
            string leaf = Path.GetFileName(dir.TrimEnd('\\', '/'));
            return string.IsNullOrEmpty(leaf) ? dir : leaf;
        }

        private static void WaitAndFocusExplorerWindow(List<IntPtr> beforeList, string targetHint)
        {
            HashSet<IntPtr> before = new HashSet<IntPtr>(beforeList);
            string hint = (targetHint ?? "").Trim();
            for (int attempt = 0; attempt < 28; attempt++)
            {
                Thread.Sleep(attempt == 0 ? 90 : 50);
                List<IntPtr> now = ListVisibleExplorerWindows();
                if (now.Count == 0) continue;

                IntPtr picked = IntPtr.Zero;
                // 1. Prefer newly spawned Explorer window
                for (int i = 0; i < now.Count; i++)
                {
                    if (!before.Contains(now[i]))
                    {
                        picked = now[i];
                        break;
                    }
                }
                // 2. If Explorer reused an existing window/tab, match its title with target folder hint
                if (picked == IntPtr.Zero && !string.IsNullOrEmpty(hint))
                {
                    for (int i = 0; i < now.Count; i++)
                    {
                        string title = ReadWindowTitle(now[i]);
                        if (!string.IsNullOrEmpty(title) && title.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            picked = now[i];
                            break;
                        }
                    }
                }
                // 3. Last resort when only existing Explorer windows exist after short grace
                if (picked == IntPtr.Zero && attempt >= 6)
                {
                    picked = now[0];
                }

                if (picked != IntPtr.Zero)
                {
                    ForceBringWindowToFront(picked);
                    return;
                }
            }
        }

        public static bool RevealInExplorer(string rawUri, out string error)
        {
            try
            {
                string path = ResolveLocalFilePath(rawUri);
                bool isDir;
                if (!EnsureExists(path, out isDir, out error)) return false;

                string normalized = path;
                if (normalized.Length >= 2 && char.IsLower(normalized[0]) && normalized[1] == ':')
                {
                    normalized = char.ToUpperInvariant(normalized[0]) + normalized.Substring(1);
                }
                bool isDriveRoot = normalized.Length <= 3 && normalized.Length >= 2 && normalized[1] == ':';
                string cleanPath = isDriveRoot ? normalized : normalized.TrimEnd('\\', '/').Replace("\"", "");
                string args = (isDriveRoot || isDir) ? "\"" + cleanPath + "\"" : "/select,\"" + cleanPath + "\"";

                List<IntPtr> beforeExplorer = ListVisibleExplorerWindows();
                string targetHint = GetExplorerTargetHint(cleanPath, isDir, isDriveRoot);

                try { AllowSetForegroundWindow(ASFW_ANY); } catch { }
                ProcessStartInfo psi = new ProcessStartInfo("explorer.exe", args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = false;
                Process.Start(psi);

                Task ignoredFocus = Task.Run(() =>
                {
                    try { WaitAndFocusExplorerWindow(beforeExplorer, targetHint); } catch { }
                });

                error = "";
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static bool OpenInDefaultApp(string rawUri, out string error)
        {
            try
            {
                string path = ResolveLocalFilePath(rawUri);
                bool isDir;
                if (!EnsureExists(path, out isDir, out error)) return false;

                try { AllowSetForegroundWindow(ASFW_ANY); } catch { }
                ProcessStartInfo psi = new ProcessStartInfo(path);
                psi.UseShellExecute = true;
                Process.Start(psi);
                error = "";
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool ParseCommandLine(string rawCmd, out string exePath, out string argTemplate)
        {
            exePath = "";
            argTemplate = "";
            if (string.IsNullOrEmpty(rawCmd)) return false;
            string s = rawCmd.Trim();
            if (s.StartsWith("\"", StringComparison.Ordinal))
            {
                int closeQuote = s.IndexOf('"', 1);
                if (closeQuote > 1)
                {
                    exePath = s.Substring(1, closeQuote - 1);
                    argTemplate = s.Substring(closeQuote + 1).Trim();
                }
            }
            else
            {
                int sp = s.IndexOf(' ');
                if (sp > 0)
                {
                    exePath = s.Substring(0, sp);
                    argTemplate = s.Substring(sp + 1).Trim();
                }
                else
                {
                    exePath = s;
                    argTemplate = "";
                }
            }
            return !string.IsNullOrEmpty(exePath) && File.Exists(exePath);
        }

        private static bool TryReadCommandFromKey(RegistryKey root, string subKeyPath, out string exePath, out string argTemplate)
        {
            exePath = "";
            argTemplate = "";
            try
            {
                using (RegistryKey cmdKey = root.OpenSubKey(subKeyPath))
                {
                    if (cmdKey != null)
                    {
                        object v = cmdKey.GetValue("");
                        if (v != null)
                        {
                            return ParseCommandLine(Convert.ToString(v), out exePath, out argTemplate);
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static string BuildBrowserArguments(string argTemplate, string fileUrl)
        {
            string cleanUrl = (fileUrl ?? "").Replace(" ", "%20").Replace("\"", "%22");
            string tmpl = (argTemplate ?? "").Trim();
            if (string.IsNullOrEmpty(tmpl)) return cleanUrl;

            bool isSingleArg = tmpl.IndexOf("--single-argument", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasQuotedPlaceholder =
                tmpl.IndexOf("\"%1\"", StringComparison.OrdinalIgnoreCase) >= 0 ||
                tmpl.IndexOf("\"%L\"", StringComparison.OrdinalIgnoreCase) >= 0;
            if (hasQuotedPlaceholder)
            {
                // Chromium --single-argument forwards trailing text literally including quotes, so keep URL unquoted.
                string rep = isSingleArg ? cleanUrl : ("\"" + cleanUrl + "\"");
                return tmpl
                    .Replace("\"%1\"", rep).Replace("\"%l\"", rep)
                    .Replace("\"%L\"", rep);
            }

            if (tmpl.IndexOf("%1", StringComparison.OrdinalIgnoreCase) >= 0
                || tmpl.IndexOf("%L", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return tmpl
                    .Replace("%1", cleanUrl).Replace("%l", cleanUrl)
                    .Replace("%L", cleanUrl);
            }

            return tmpl + " " + cleanUrl;
        }

        public static bool TryGetEgoBrowserCommand(out string exePath, out string argTemplate)
        {
            exePath = "";
            argTemplate = "";
            if (TryReadCommandFromKey(Registry.ClassesRoot, @"egoliteHTM\shell\open\command", out exePath, out argTemplate)) return true;
            if (TryReadCommandFromKey(Registry.ClassesRoot, @"ego-lite\shell\open\command", out exePath, out argTemplate)) return true;
            if (TryReadCommandFromKey(Registry.CurrentUser, @"Software\Clients\StartMenuInternet\ego lite\shell\open\command", out exePath, out argTemplate)) return true;
            if (TryReadCommandFromKey(Registry.LocalMachine, @"Software\Clients\StartMenuInternet\ego lite\shell\open\command", out exePath, out argTemplate)) return true;

            string[] roots = new string[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            };
            string[] relPaths = new string[]
            {
                @"Citro Labs\ego lite\Application\ego.exe",
                @"Programs\ego lite\Application\ego.exe"
            };
            for (int r = 0; r < roots.Length; r++)
            {
                if (string.IsNullOrEmpty(roots[r])) continue;
                for (int p = 0; p < relPaths.Length; p++)
                {
                    string cand = Path.Combine(roots[r], relPaths[p]);
                    if (File.Exists(cand))
                    {
                        exePath = cand;
                        argTemplate = "--single-argument %1";
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool TryGetSystemDefaultBrowserCommand(out string exePath, out string argTemplate)
        {
            exePath = "";
            argTemplate = "";
            string progId = "";
            string[] schemes = new string[] { "https", "http" };
            for (int i = 0; i < schemes.Length; i++)
            {
                try
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\" + schemes[i] + @"\UserChoice"))
                    {
                        if (k != null)
                        {
                            object v = k.GetValue("ProgId");
                            if (v != null)
                            {
                                string s = Convert.ToString(v).Trim();
                                if (!string.IsNullOrEmpty(s))
                                {
                                    progId = s;
                                    break;
                                }
                            }
                        }
                    }
                }
                catch { }
            }
            if (string.IsNullOrEmpty(progId)) return false;

            return TryReadCommandFromKey(Registry.ClassesRoot, progId + @"\shell\open\command", out exePath, out argTemplate);
        }

        public static bool OpenInDefaultBrowser(string rawUri, out string error)
        {
            return OpenInDefaultBrowser(rawUri, "ego", out error);
        }

        public static bool OpenInDefaultBrowser(string rawUri, string preferBrowser, out string error)
        {
            try
            {
                string path = ResolveLocalFilePath(rawUri);
                bool isDir;
                if (!EnsureExists(path, out isDir, out error)) return false;

                string fileUrl = new Uri(path).AbsoluteUri;
                string exePath = "";
                string argTemplate = "";
                bool preferSystem = string.Equals((preferBrowser ?? "").Trim(), "system", StringComparison.OrdinalIgnoreCase);
                bool hasBrowser = (!preferSystem && TryGetEgoBrowserCommand(out exePath, out argTemplate))
                    || TryGetSystemDefaultBrowserCommand(out exePath, out argTemplate);
                if (hasBrowser)
                {
                    try { AllowSetForegroundWindow(ASFW_ANY); } catch { }
                    string args = BuildBrowserArguments(argTemplate, fileUrl);
                    ProcessStartInfo psi = new ProcessStartInfo(exePath, args);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = false;
                    Process.Start(psi);
                    error = "";
                    return true;
                }

                // Fallback: ShellExecute file:/// URI
                try { AllowSetForegroundWindow(ASFW_ANY); } catch { }
                ProcessStartInfo fb = new ProcessStartInfo(fileUrl);
                fb.UseShellExecute = true;
                Process.Start(fb);
                error = "";
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static bool CopyFileToClipboard(string rawUri, out string error)
        {
            try
            {
                string path = ResolveLocalFilePath(rawUri);
                bool isDir;
                if (!EnsureExists(path, out isDir, out error)) return false;

                Exception staEx = null;
                Thread t = new Thread(() =>
                {
                    try
                    {
                        StringCollection list = new StringCollection();
                        list.Add(path);
                        Clipboard.SetFileDropList(list);
                    }
                    catch (Exception ex)
                    {
                        staEx = ex;
                    }
                });
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                t.Join(4000);
                if (staEx != null)
                {
                    error = staEx.Message;
                    return false;
                }
                error = "";
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static bool ExecuteFileAction(string actionType, string uri, out string error)
        {
            return ExecuteFileAction(actionType, uri, "ego", out error);
        }

        public static bool ExecuteFileAction(string actionType, string uri, string preferBrowser, out string error)
        {
            string act = (actionType ?? "").Trim();
            if (string.Equals(act, "file.reveal", StringComparison.OrdinalIgnoreCase))
            {
                return RevealInExplorer(uri, out error);
            }
            if (string.Equals(act, "file.openBrowser", StringComparison.OrdinalIgnoreCase))
            {
                return OpenInDefaultBrowser(uri, preferBrowser, out error);
            }
            if (string.Equals(act, "file.open", StringComparison.OrdinalIgnoreCase))
            {
                return OpenInDefaultApp(uri, out error);
            }
            if (string.Equals(act, "file.copy", StringComparison.OrdinalIgnoreCase))
            {
                return CopyFileToClipboard(uri, out error);
            }
            error = "不支持的文件操作: " + act;
            return false;
        }
    }
}
