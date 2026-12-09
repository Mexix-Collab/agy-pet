using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AgyClaudeStyle
{
    public sealed class AccountQuotaGroupInfo
    {
        public string Name = "";
        public double? B5hPct = null;
        public long B5hResetAtMs = 0;
        public double? BWeekPct = null;
        public long BWeekResetAtMs = 0;
        public double EffectivePct = 0;
    }

    public sealed class AccountQuotaInfo
    {
        public long UpdatedAtMs = 0;
        public string Source = "cache";
        public double? FiveHourPct = null;
        public long FiveHourResetAtMs = 0;
        public double? WeeklyPct = null;
        public long WeeklyResetAtMs = 0;
        public double? AvailableCredits = null;
        public List<AccountQuotaGroupInfo> Groups = new List<AccountQuotaGroupInfo>();
    }

    public sealed class AccountRecordInfo
    {
        public string Id = "";
        public string Email = "";
        public string Name = "";
        public string PlanName = "";
        public string TierName = "";
        public string CockpitAccountId = "";
        public bool HasSnapshot = false;
        public string SnapshotFile = "";
        public bool Priority = false;
        public long CapturedAtMs = 0;
        public long LastUsedAtMs = 0;
        public AccountQuotaInfo Quota = null;
    }

    public sealed class AccountVaultState
    {
        public int Version = 1;
        public bool AutoSwitchEnabled = true;
        public bool PriorityReturnEnabled = true;
        public bool AutoResumeEnabled = true;
        public int AutoSwitchThresholdPct = 5;
        public int AutoSwitchCooldownSec = 90;
        public long LastSwitchAtMs = 0;
        public string ActiveEmail = "";
        public string OAuthClientId = "";
        public string OAuthClientSecret = "";
        public List<AccountRecordInfo> Accounts = new List<AccountRecordInfo>();
    }

    public sealed class PendingResumeItem
    {
        public string CascadeId = "";
        public string Title = "";
        public string Reason = "";
        public int StepCount = 0;
        public bool IsActivePage = false;
        public bool Resumed = false;
    }

    public sealed class PendingResumeState
    {
        public long CreatedAtMs = 0;
        public long ExpiresAtMs = 0;
        public string TargetEmail = "";
        public string SwitchReason = "";
        public List<PendingResumeItem> Items = new List<PendingResumeItem>();
    }

    public sealed class AccountSwitchResult
    {
        public bool Ok = false;
        public string Reason = "";
        public string ActiveEmail = "";
    }

    public sealed class QuotaRefreshSummary
    {
        public int Refreshed = 0;
        public int Eligible = 0;
        public int Failed = 0;
        public bool UsedOAuthDiscovery = false;
    }

    public static class AccountVaultHelper
    {
        public static readonly string[] AuthStateKeys = new string[]
        {
            "antigravityAuthStatus",
            "antigravityUnifiedStateSync.oauthToken",
            "antigravityUnifiedStateSync.userStatus",
            "antigravityUnifiedStateSync.modelCredits",
            "jetskiStateSync.agentManagerInitState",
            "antigravity.profileUrl"
        };

        private static readonly HttpClient SharedHttp = CreateHttpClient();
        private static readonly object VaultIoLock = new object();

        private static HttpClient CreateHttpClient()
        {
            HttpClient c = new HttpClient();
            c.Timeout = TimeSpan.FromSeconds(8);
            return c;
        }

        // --- winsqlite3.dll P/Invoke (Windows 10/11 built-in, zero external DLLs) ---
        private const int SQLITE_OK = 0;
        private const int SQLITE_ROW = 100;
        private const int SQLITE_DONE = 101;
        private const int SQLITE_OPEN_READONLY = 0x00000001;
        private const int SQLITE_OPEN_READWRITE = 0x00000002;
        private const int SQLITE_NULL = 5;

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(IntPtr filename, out IntPtr ppDb, int flags, IntPtr zVfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close_v2(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_exec(IntPtr db, IntPtr sql, IntPtr cb, IntPtr arg, out IntPtr errMsg);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void sqlite3_free(IntPtr ptr);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, IntPtr zSql, int nByte, out IntPtr ppStmt, out IntPtr pzTail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(IntPtr stmt, int idx, IntPtr val, int nBytes, IntPtr destructor);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_int64(IntPtr stmt, int idx, long val);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_type(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern long sqlite3_column_int64(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern double sqlite3_column_double(IntPtr stmt, int iCol);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_errmsg(IntPtr db);

        // --- Windows Credential Manager (advapi32.dll) for gemini:antigravity ---
        private const uint CRED_TYPE_GENERIC = 1;
        private const uint CRED_PERSIST_LOCAL_MACHINE = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct NATIVE_CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            public IntPtr TargetName;
            public IntPtr Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public IntPtr TargetAlias;
            public IntPtr UserName;
        }

        [DllImport("advapi32.dll", EntryPoint = "CredReadW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CredReadW(string target, uint type, int reservedFlag, out IntPtr credentialPtr);

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CredWriteW(ref NATIVE_CREDENTIAL userCredential, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CredDeleteW(string target, uint type, int flags);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern void CredFree(IntPtr cred);

        public static string GetCredTargetName()
        {
            string ov = Environment.GetEnvironmentVariable("AGY_PET_CRED_TARGET");
            if (!string.IsNullOrEmpty(ov) && ov.Trim().Length > 0) return ov.Trim();
            string testRoot = Environment.GetEnvironmentVariable("AGY_CS_TEST_SYSTEM_ROOT");
            if (!string.IsNullOrEmpty(testRoot) && testRoot.Trim().Length > 0) return "";
            return "gemini:antigravity";
        }

        public static bool ReadWinCredential(string target, out string userName, out string blobBase64)
        {
            userName = "";
            blobBase64 = "";
            if (string.IsNullOrEmpty(target)) return false;
            IntPtr ptr = IntPtr.Zero;
            if (!CredReadW(target, CRED_TYPE_GENERIC, 0, out ptr) || ptr == IntPtr.Zero) return false;
            try
            {
                NATIVE_CREDENTIAL c = (NATIVE_CREDENTIAL)Marshal.PtrToStructure(ptr, typeof(NATIVE_CREDENTIAL));
                userName = c.UserName != IntPtr.Zero ? (Marshal.PtrToStringUni(c.UserName) ?? "") : "";
                if (c.CredentialBlobSize > 0 && c.CredentialBlob != IntPtr.Zero)
                {
                    byte[] raw = new byte[c.CredentialBlobSize];
                    Marshal.Copy(c.CredentialBlob, raw, 0, raw.Length);
                    blobBase64 = Convert.ToBase64String(raw);
                }
                return true;
            }
            finally
            {
                CredFree(ptr);
            }
        }

        public static bool WriteWinCredential(string target, string userName, string blobBase64)
        {
            if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(blobBase64)) return false;
            byte[] raw = Convert.FromBase64String(blobBase64);
            IntPtr targetPtr = Marshal.StringToHGlobalUni(target);
            IntPtr userPtr = Marshal.StringToHGlobalUni(string.IsNullOrEmpty(userName) ? "antigravity" : userName);
            IntPtr blobPtr = raw.Length > 0 ? Marshal.AllocHGlobal(raw.Length) : IntPtr.Zero;
            try
            {
                if (raw.Length > 0) Marshal.Copy(raw, 0, blobPtr, raw.Length);
                NATIVE_CREDENTIAL cred = new NATIVE_CREDENTIAL();
                cred.Flags = 0;
                cred.Type = CRED_TYPE_GENERIC;
                cred.TargetName = targetPtr;
                cred.Comment = IntPtr.Zero;
                cred.CredentialBlobSize = (uint)raw.Length;
                cred.CredentialBlob = blobPtr;
                cred.Persist = CRED_PERSIST_LOCAL_MACHINE;
                cred.AttributeCount = 0;
                cred.Attributes = IntPtr.Zero;
                cred.TargetAlias = IntPtr.Zero;
                cred.UserName = userPtr;
                return CredWriteW(ref cred, 0);
            }
            finally
            {
                if (targetPtr != IntPtr.Zero) Marshal.FreeHGlobal(targetPtr);
                if (userPtr != IntPtr.Zero) Marshal.FreeHGlobal(userPtr);
                if (blobPtr != IntPtr.Zero) Marshal.FreeHGlobal(blobPtr);
            }
        }

        public static bool DeleteWinCredential(string target)
        {
            if (string.IsNullOrEmpty(target)) return false;
            if (CredDeleteW(target, CRED_TYPE_GENERIC, 0)) return true;
            return Marshal.GetLastWin32Error() == 1168; // ERROR_NOT_FOUND
        }

        private static string[] GetStandaloneOAuthTokenPaths()
        {
            string testRoot = Environment.GetEnvironmentVariable("AGY_CS_TEST_SYSTEM_ROOT");
            string homeDir = !string.IsNullOrEmpty(testRoot) && testRoot.Trim().Length > 0
                ? Path.Combine(testRoot.Trim(), "home")
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return new string[]
            {
                Path.Combine(homeDir, ".gemini", "jetski-standalone-oauth-token"),
                Path.Combine(homeDir, ".gemini", "antigravity-cli", "antigravity-oauth-token")
            };
        }

        private static void DeleteStandaloneOAuthTokenFiles()
        {
            string[] paths = GetStandaloneOAuthTokenPaths();
            for (int i = 0; i < paths.Length; i++)
            {
                try { if (File.Exists(paths[i])) File.Delete(paths[i]); } catch { }
            }
        }

        private static void SyncStandaloneOAuthTokenFiles(string blobBase64)
        {
            if (string.IsNullOrEmpty(blobBase64))
            {
                DeleteStandaloneOAuthTokenFiles();
                return;
            }
            try
            {
                byte[] raw = Convert.FromBase64String(blobBase64);
                string u8 = Encoding.UTF8.GetString(raw).Trim('\uFEFF', ' ', '\t', '\r', '\n');
                if (!u8.StartsWith("{")) return;
                string[] paths = GetStandaloneOAuthTokenPaths();
                for (int i = 0; i < paths.Length; i++)
                {
                    try
                    {
                        if (File.Exists(paths[i]))
                        {
                            WriteFileAtomic(paths[i], u8);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static bool ReadLiveCredentialBlob(out string userName, out string blobBase64)
        {
            userName = "";
            blobBase64 = "";
            string cu, cb;
            if (ReadWinCredential(GetCredTargetName(), out cu, out cb) && !string.IsNullOrEmpty(cb))
            {
                string ce, ca, cr;
                long cx;
                if (TryParseWinCredEmailAndTokens(cb, out ce, out ca, out cr, out cx) && !string.IsNullOrEmpty(ce) && !string.IsNullOrEmpty(ca))
                {
                    userName = cu;
                    blobBase64 = cb;
                    return true;
                }
            }
            // 兜底读取 Antigravity 2.35 独立 OAuth 凭证文件（~/.gemini/jetski-standalone-oauth-token 等）
            string[] paths = GetStandaloneOAuthTokenPaths();
            string bestB64 = "";
            DateTime bestTime = DateTime.MinValue;
            for (int i = 0; i < paths.Length; i++)
            {
                try
                {
                    if (!File.Exists(paths[i])) continue;
                    byte[] raw = File.ReadAllBytes(paths[i]);
                    if (raw == null || raw.Length == 0) continue;
                    string b64 = Convert.ToBase64String(raw);
                    string ce, ca, cr;
                    long cx;
                    if (TryParseWinCredEmailAndTokens(b64, out ce, out ca, out cr, out cx) && !string.IsNullOrEmpty(ce) && !string.IsNullOrEmpty(ca))
                    {
                        DateTime wt = File.GetLastWriteTimeUtc(paths[i]);
                        if (string.IsNullOrEmpty(bestB64) || wt >= bestTime)
                        {
                            bestB64 = b64;
                            bestTime = wt;
                        }
                    }
                }
                catch { }
            }
            if (!string.IsNullOrEmpty(bestB64))
            {
                userName = "antigravity";
                blobBase64 = bestB64;
                return true;
            }
            if (!string.IsNullOrEmpty(cb))
            {
                userName = cu;
                blobBase64 = cb;
                return true;
            }
            return false;
        }

        // 快照/切号时剔除“明确属于其他账号”的身份项（userStatus 等 protobuf 内嵌邮箱），避免串号导致 Antigravity 界面显示错账号
        private static void CollectDecodedText(string b64, StringBuilder sb, int depth)
        {
            if (string.IsNullOrEmpty(b64) || depth > 3) return;
            try
            {
                string t = b64.Trim();
                while (t.Length % 4 != 0) t += "=";
                string s = Encoding.GetEncoding(28591).GetString(Convert.FromBase64String(t));
                sb.Append(s).Append('\n');
                foreach (Match m in Regex.Matches(s, "[A-Za-z0-9+/=]{40,}"))
                {
                    CollectDecodedText(m.Value, sb, depth + 1);
                }
            }
            catch { }
        }

        private static string RefreshOfCred(string credB64)
        {
            string e, a, r;
            long x;
            return TryParseWinCredEmailAndTokens(credB64, out e, out a, out r, out x) ? (r ?? "") : "";
        }

        private static string RefreshOfOAuthItem(string v)
        {
            if (string.IsNullOrEmpty(v)) return "";
            StringBuilder sb = new StringBuilder();
            CollectDecodedText(v, sb, 0);
            Match m = Regex.Match(sb.ToString(), "1//[A-Za-z0-9_\\-]{20,}");
            return m.Success ? m.Value : "";
        }

        private static bool SameRefresh(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a.Length < 40 || b.Length < 40) return false;
            return a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);
        }

        private static string SnapshotCredBlob(AccountRecordInfo acc)
        {
            try
            {
                if (acc == null || !acc.HasSnapshot || string.IsNullOrEmpty(acc.SnapshotFile)) return "";
                string p = Path.Combine(GetVaultDir(), acc.SnapshotFile);
                if (!File.Exists(p)) return "";
                Dictionary<string, object> root = MiniJson.ParseObject(File.ReadAllText(p, Encoding.UTF8));
                return root.ContainsKey("winCredBlobB64") && root["winCredBlobB64"] != null ? Convert.ToString(root["winCredBlobB64"]) : "";
            }
            catch { return ""; }
        }

        // refresh_token 唯一对应一个 Google 账号：按 token 找真实归属（多个快照重号时取最早捕获者，后来者视为串号拷贝）
        private static string FindOwnerByRefresh(string refresh, AccountVaultState st)
        {
            if (string.IsNullOrEmpty(refresh) || refresh.Length < 40 || st == null) return "";
            AccountRecordInfo owner = null;
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                AccountRecordInfo acc = st.Accounts[i];
                if (!SameRefresh(refresh, RefreshOfCred(SnapshotCredBlob(acc)))) continue;
                if (owner == null || (acc.CapturedAtMs > 0 && (owner.CapturedAtMs <= 0 || acc.CapturedAtMs < owner.CapturedAtMs))) owner = acc;
            }
            return owner != null ? owner.Email : "";
        }

        private static string ReadLiveRefresh()
        {
            try
            {
                string cu, cb;
                if (ReadLiveCredentialBlob(out cu, out cb))
                {
                    string r = RefreshOfCred(cb);
                    if (r.Length >= 40) return r;
                }
                Dictionary<string, string> items = ReadVscdbAuthItems(GetVscdbPath());
                string ov;
                if (items != null && items.TryGetValue("antigravityUnifiedStateSync.oauthToken", out ov)) return RefreshOfOAuthItem(ov);
            }
            catch { }
            return "";
        }

        private static long _lastDupPruneMs = 0;

        // 同一 refresh_token 出现在多个快照里：保留最早捕获者，其余标记为未录入（需重新登录）
        public static int PruneDuplicateTokenSnapshots()
        {
            try
            {
                AccountVaultState st = ReadVaultState();
                int changed = 0;
                for (int i = 0; i < st.Accounts.Count; i++)
                {
                    AccountRecordInfo a = st.Accounts[i];
                    string ra = RefreshOfCred(SnapshotCredBlob(a));
                    if (ra.Length < 40) continue;
                    for (int j = 0; j < st.Accounts.Count; j++)
                    {
                        if (i == j) continue;
                        AccountRecordInfo b = st.Accounts[j];
                        if (!b.HasSnapshot || !a.HasSnapshot) continue;
                        if (!SameRefresh(ra, RefreshOfCred(SnapshotCredBlob(b)))) continue;
                        AccountRecordInfo loser = (a.CapturedAtMs > 0 && (b.CapturedAtMs <= 0 || a.CapturedAtMs <= b.CapturedAtMs)) ? b : a;
                        string lp = string.IsNullOrEmpty(loser.SnapshotFile) ? "" : Path.Combine(GetVaultDir(), loser.SnapshotFile);
                        loser.HasSnapshot = false;
                        loser.SnapshotFile = "";
                        loser.CapturedAtMs = 0;
                        try { if (lp.Length > 0 && File.Exists(lp)) { string bak = lp + ".conflict.bak"; if (File.Exists(bak)) File.Delete(bak); File.Move(lp, bak); } } catch { }
                        changed++;
                    }
                }
                if (changed > 0) WriteVaultState(st);
                return changed;
            }
            catch { return 0; }
        }

        private static bool ItemBelongsToOtherAccount(string key, string value, string email, string credRefresh)
        {
            if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(email)) return false;
            if (key == "antigravityUnifiedStateSync.oauthToken")
            {
                string ir = RefreshOfOAuthItem(value);
                return !string.IsNullOrEmpty(credRefresh) && credRefresh.Length >= 40 && ir.Length >= 40 && !SameRefresh(ir, credRefresh);
            }
            if (key == "antigravityAuthStatus")
            {
                string ae, an, ak;
                return TryParseAuthStatus(value, out ae, out an, out ak) && !string.IsNullOrEmpty(ae)
                    && !string.Equals(ae, email, StringComparison.OrdinalIgnoreCase);
            }
            if (key != "antigravityUnifiedStateSync.userStatus" && key != "antigravityUnifiedStateSync.modelCredits" && key != "jetskiStateSync.agentManagerInitState") return false;
            StringBuilder sb = new StringBuilder();
            CollectDecodedText(value, sb, 0);
            string text = sb.ToString();
            if (!Regex.IsMatch(text, "[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\\.[A-Za-z]{2,}")) return false;
            return text.IndexOf(email, StringComparison.OrdinalIgnoreCase) < 0;
        }

        private static int StripForeignIdentityItems(Dictionary<string, string> items, string email, string credRefresh)
        {
            if (items == null) return 0;
            List<string> drop = new List<string>();
            foreach (KeyValuePair<string, string> kv in items)
            {
                if (ItemBelongsToOtherAccount(kv.Key, kv.Value, email, credRefresh)) drop.Add(kv.Key);
            }
            for (int i = 0; i < drop.Count; i++) items.Remove(drop[i]);
            return drop.Count;
        }

        private static string TryExtractJwtEmail(string jwt)
        {
            if (string.IsNullOrEmpty(jwt)) return "";
            try
            {
                string[] parts = jwt.Split('.');
                if (parts.Length < 2) return "";
                string p = parts[1].Replace('-', '+').Replace('_', '/');
                int mod = p.Length % 4;
                if (mod == 2) p += "==";
                else if (mod == 3) p += "=";
                else if (mod == 1) return "";
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(p));
                Dictionary<string, object> payload = MiniJson.ParseObject(json);
                if (payload != null && payload.ContainsKey("email") && payload["email"] != null)
                {
                    return Convert.ToString(payload["email"]).Trim().ToLowerInvariant();
                }
            }
            catch { }
            return "";
        }

        private static bool TryParseWinCredEmailAndTokens(string blobBase64, out string email, out string accessToken, out string refreshToken, out long expirySec)
        {
            email = "";
            accessToken = "";
            refreshToken = "";
            expirySec = 0;
            if (string.IsNullOrEmpty(blobBase64)) return false;
            try
            {
                byte[] raw = Convert.FromBase64String(blobBase64);
                string u8 = Encoding.UTF8.GetString(raw).Trim('\uFEFF', ' ', '\t', '\r', '\n');
                string json = u8.StartsWith("{") ? u8 : Encoding.Unicode.GetString(raw).Trim('\uFEFF', ' ', '\t', '\r', '\n');
                if (!json.StartsWith("{")) return false;
                Dictionary<string, object> obj = MiniJson.ParseObject(json);
                if (obj.ContainsKey("id_token_email") && obj["id_token_email"] != null)
                    email = Convert.ToString(obj["id_token_email"]).Trim().ToLowerInvariant();
                else if (obj.ContainsKey("email") && obj["email"] != null)
                    email = Convert.ToString(obj["email"]).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(email) && obj.ContainsKey("id_token") && obj["id_token"] != null)
                    email = TryExtractJwtEmail(Convert.ToString(obj["id_token"]).Trim());

                if (obj.ContainsKey("access_token") && obj["access_token"] != null)
                    accessToken = Convert.ToString(obj["access_token"]).Trim();
                if (obj.ContainsKey("refresh_token") && obj["refresh_token"] != null)
                    refreshToken = Convert.ToString(obj["refresh_token"]).Trim();
                expirySec = ToLong(obj.ContainsKey("expiry") ? obj["expiry"] : (obj.ContainsKey("expiry_timestamp") ? obj["expiry_timestamp"] : null), 0);

                // Antigravity 2.35+ 将 access_token/refresh_token/expiry 嵌套在 "token": { ... } 对象中
                Dictionary<string, object> tok = obj.ContainsKey("token") ? obj["token"] as Dictionary<string, object> : null;
                if (tok != null)
                {
                    if (string.IsNullOrEmpty(accessToken) && tok.ContainsKey("access_token") && tok["access_token"] != null)
                        accessToken = Convert.ToString(tok["access_token"]).Trim();
                    if (string.IsNullOrEmpty(refreshToken) && tok.ContainsKey("refresh_token") && tok["refresh_token"] != null)
                        refreshToken = Convert.ToString(tok["refresh_token"]).Trim();
                    if (expirySec <= 0 && tok.ContainsKey("expiry") && tok["expiry"] != null)
                    {
                        expirySec = ToLong(tok["expiry"], 0);
                        if (expirySec <= 0)
                        {
                            DateTimeOffset dto;
                            if (DateTimeOffset.TryParse(Convert.ToString(tok["expiry"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out dto))
                            {
                                expirySec = (long)(dto.UtcDateTime - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                            }
                        }
                    }
                }
                return !string.IsNullOrEmpty(email) || !string.IsNullOrEmpty(accessToken);
            }
            catch
            {
                return false;
            }
        }

        private sealed class Utf8Ptr : IDisposable
        {
            public IntPtr Ptr;
            public int ByteLength;
            public Utf8Ptr(string s)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(s ?? "");
                ByteLength = bytes.Length;
                Ptr = Marshal.AllocHGlobal(bytes.Length + 1);
                if (bytes.Length > 0) Marshal.Copy(bytes, 0, Ptr, bytes.Length);
                Marshal.WriteByte(Ptr, bytes.Length, 0);
            }
            public void Dispose()
            {
                if (Ptr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(Ptr);
                    Ptr = IntPtr.Zero;
                }
            }
        }

        private static string PtrToUtf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return null;
            int len = 0;
            while (Marshal.ReadByte(p, len) != 0) len++;
            if (len == 0) return "";
            byte[] buf = new byte[len];
            Marshal.Copy(p, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        private static void ExecSql(IntPtr db, string sql)
        {
            IntPtr errMsg = IntPtr.Zero;
            using (Utf8Ptr uSql = new Utf8Ptr(sql))
            {
                int rc = sqlite3_exec(db, uSql.Ptr, IntPtr.Zero, IntPtr.Zero, out errMsg);
                if (rc != SQLITE_OK)
                {
                    string msg = errMsg != IntPtr.Zero ? PtrToUtf8(errMsg) : ("sqlite rc=" + rc);
                    if (errMsg != IntPtr.Zero) sqlite3_free(errMsg);
                    throw new InvalidOperationException("SQLite error: " + msg);
                }
            }
        }

        public static long NowMs()
        {
            DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            return (long)(DateTime.UtcNow - epoch).TotalMilliseconds;
        }

        public static string GetAppDataRoot()
        {
            string testRoot = Environment.GetEnvironmentVariable("AGY_CS_TEST_SYSTEM_ROOT");
            if (!string.IsNullOrEmpty(testRoot) && testRoot.Trim().Length > 0)
            {
                return Path.Combine(Path.GetFullPath(testRoot.Trim()), "AppData", "Roaming");
            }
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(appData)) return appData;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Roaming");
        }

        public static string GetHomeRoot()
        {
            string testRoot = Environment.GetEnvironmentVariable("AGY_CS_TEST_SYSTEM_ROOT");
            if (!string.IsNullOrEmpty(testRoot) && testRoot.Trim().Length > 0)
            {
                return Path.GetFullPath(testRoot.Trim());
            }
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        public static string GetVaultDir()
        {
            return Path.Combine(GetAppDataRoot(), "agy-pet", "accounts");
        }

        public static string GetAccountsIndexPath()
        {
            return Path.Combine(GetVaultDir(), "accounts.json");
        }

        public static string GetVscdbPath()
        {
            string overridePath = Environment.GetEnvironmentVariable("AGY_PET_VSCDB_PATH");
            if (!string.IsNullOrEmpty(overridePath) && overridePath.Trim().Length > 0)
            {
                return Path.GetFullPath(overridePath.Trim());
            }
            return Path.Combine(GetAppDataRoot(), "Antigravity", "User", "globalStorage", "state.vscdb");
        }

        public static string GetCockpitDir()
        {
            return Path.Combine(GetHomeRoot(), ".antigravity_cockpit");
        }

        private static void WriteFileAtomic(string filePath, string content)
        {
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = Path.Combine(dir ?? ".", "." + Path.GetFileName(filePath) + ".tmp." + Guid.NewGuid().ToString("N"));
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            try
            {
                if (File.Exists(filePath))
                {
                    File.Replace(tmp, filePath, null, true);
                }
                else
                {
                    File.Move(tmp, filePath);
                }
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        public static string SanitizeAccountId(string email)
        {
            string clean = (email ?? "").Trim().ToLowerInvariant();
            StringBuilder slug = new StringBuilder();
            bool lastUnderscore = false;
            for (int i = 0; i < clean.Length; i++)
            {
                char c = clean[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
                if (ok)
                {
                    slug.Append(c);
                    lastUnderscore = false;
                }
                else if (!lastUnderscore && slug.Length > 0)
                {
                    slug.Append('_');
                    lastUnderscore = true;
                }
                if (slug.Length >= 32) break;
            }
            string s = slug.ToString().Trim('_');
            if (string.IsNullOrEmpty(s)) s = "account";
            string hash;
            using (SHA1 sha1 = SHA1.Create())
            {
                byte[] bytes = sha1.ComputeHash(Encoding.UTF8.GetBytes(clean));
                StringBuilder h = new StringBuilder(8);
                for (int i = 0; i < 4; i++) h.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
                hash = h.ToString();
            }
            return s + "_" + hash;
        }

        private static long ToLong(object v, long defVal)
        {
            if (v == null) return defVal;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return defVal; }
        }

        private static double? ToNullableDouble(object v)
        {
            if (v == null) return null;
            try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return null; }
        }

        public static AccountVaultState ReadVaultState()
        {
            lock (VaultIoLock)
            {
                return ReadVaultStateUnlocked();
            }
        }

        private static AccountVaultState ReadVaultStateUnlocked()
        {
            AccountVaultState st = new AccountVaultState();
            string path = GetAccountsIndexPath();
            if (!File.Exists(path)) return st;
            try
            {
                Dictionary<string, object> root = MiniJson.ParseObject(File.ReadAllText(path, Encoding.UTF8));
                st.Version = (int)ToLong(root.ContainsKey("version") ? root["version"] : null, 1);
                if (root.ContainsKey("autoSwitchEnabled") && root["autoSwitchEnabled"] is bool)
                {
                    st.AutoSwitchEnabled = (bool)root["autoSwitchEnabled"];
                }
                if (root.ContainsKey("priorityReturnEnabled") && root["priorityReturnEnabled"] is bool)
                {
                    st.PriorityReturnEnabled = (bool)root["priorityReturnEnabled"];
                }
                if (root.ContainsKey("autoResumeEnabled") && root["autoResumeEnabled"] is bool)
                {
                    st.AutoResumeEnabled = (bool)root["autoResumeEnabled"];
                }
                st.AutoSwitchThresholdPct = (int)ToLong(root.ContainsKey("autoSwitchThresholdPct") ? root["autoSwitchThresholdPct"] : null, 5);
                if (st.AutoSwitchThresholdPct < 0) st.AutoSwitchThresholdPct = 0;
                if (st.AutoSwitchThresholdPct > 50) st.AutoSwitchThresholdPct = 50;
                st.AutoSwitchCooldownSec = (int)ToLong(root.ContainsKey("autoSwitchCooldownSec") ? root["autoSwitchCooldownSec"] : null, 90);
                st.LastSwitchAtMs = ToLong(root.ContainsKey("lastSwitchAtMs") ? root["lastSwitchAtMs"] : null, 0);
                st.ActiveEmail = root.ContainsKey("activeEmail") && root["activeEmail"] != null ? Convert.ToString(root["activeEmail"]).Trim().ToLowerInvariant() : "";
                st.OAuthClientId = root.ContainsKey("oauthClientId") && root["oauthClientId"] != null ? Convert.ToString(root["oauthClientId"]).Trim() : "";
                st.OAuthClientSecret = root.ContainsKey("oauthClientSecret") && root["oauthClientSecret"] != null ? Convert.ToString(root["oauthClientSecret"]).Trim() : "";
                if (root.ContainsKey("accounts") && root["accounts"] is List<object>)
                {
                    List<object> list = (List<object>)root["accounts"];
                    for (int i = 0; i < list.Count; i++)
                    {
                        Dictionary<string, object> ad = list[i] as Dictionary<string, object>;
                        if (ad == null) continue;
                        AccountRecordInfo rec = new AccountRecordInfo();
                        rec.Id = ad.ContainsKey("id") ? Convert.ToString(ad["id"]) ?? "" : "";
                        rec.Email = ad.ContainsKey("email") ? (Convert.ToString(ad["email"]) ?? "").Trim().ToLowerInvariant() : "";
                        if (string.IsNullOrEmpty(rec.Email)) continue;
                        if (string.IsNullOrEmpty(rec.Id)) rec.Id = SanitizeAccountId(rec.Email);
                        rec.Name = ad.ContainsKey("name") ? Convert.ToString(ad["name"]) ?? "" : "";
                        rec.PlanName = ad.ContainsKey("planName") ? Convert.ToString(ad["planName"]) ?? "" : "";
                        rec.TierName = ad.ContainsKey("tierName") ? Convert.ToString(ad["tierName"]) ?? "" : "";
                        rec.CockpitAccountId = ad.ContainsKey("cockpitAccountId") ? Convert.ToString(ad["cockpitAccountId"]) ?? "" : "";
                        rec.HasSnapshot = ad.ContainsKey("hasSnapshot") && Equals(ad["hasSnapshot"], true);
                        rec.SnapshotFile = ad.ContainsKey("snapshotFile") ? Convert.ToString(ad["snapshotFile"]) ?? "" : "";
                        rec.Priority = ad.ContainsKey("priority") && Equals(ad["priority"], true);
                        rec.CapturedAtMs = ToLong(ad.ContainsKey("capturedAtMs") ? ad["capturedAtMs"] : null, 0);
                        rec.LastUsedAtMs = ToLong(ad.ContainsKey("lastUsedAtMs") ? ad["lastUsedAtMs"] : null, 0);
                        if (ad.ContainsKey("quota") && ad["quota"] is Dictionary<string, object>)
                        {
                            Dictionary<string, object> qd = (Dictionary<string, object>)ad["quota"];
                            AccountQuotaInfo qi = new AccountQuotaInfo();
                            qi.UpdatedAtMs = ToLong(qd.ContainsKey("updatedAtMs") ? qd["updatedAtMs"] : null, 0);
                            qi.Source = qd.ContainsKey("source") && qd["source"] != null ? Convert.ToString(qd["source"]) : "cache";
                            qi.FiveHourPct = qd.ContainsKey("fiveHourPct") ? ToNullableDouble(qd["fiveHourPct"]) : null;
                            qi.FiveHourResetAtMs = ToLong(qd.ContainsKey("fiveHourResetAtMs") ? qd["fiveHourResetAtMs"] : null, 0);
                            qi.WeeklyPct = qd.ContainsKey("weeklyPct") ? ToNullableDouble(qd["weeklyPct"]) : null;
                            qi.WeeklyResetAtMs = ToLong(qd.ContainsKey("weeklyResetAtMs") ? qd["weeklyResetAtMs"] : null, 0);
                            qi.AvailableCredits = qd.ContainsKey("availableCredits") ? ToNullableDouble(qd["availableCredits"]) : null;
                            if (qd.ContainsKey("groups") && qd["groups"] is List<object>)
                            {
                                List<object> gl = (List<object>)qd["groups"];
                                for (int gi = 0; gi < gl.Count; gi++)
                                {
                                    Dictionary<string, object> gd = gl[gi] as Dictionary<string, object>;
                                    if (gd == null) continue;
                                    AccountQuotaGroupInfo g = new AccountQuotaGroupInfo();
                                    g.Name = gd.ContainsKey("name") ? Convert.ToString(gd["name"]) ?? "" : "";
                                    g.B5hPct = gd.ContainsKey("b5hPct") ? ToNullableDouble(gd["b5hPct"]) : null;
                                    g.B5hResetAtMs = ToLong(gd.ContainsKey("b5hResetAtMs") ? gd["b5hResetAtMs"] : null, 0);
                                    g.BWeekPct = gd.ContainsKey("bWeekPct") ? ToNullableDouble(gd["bWeekPct"]) : null;
                                    g.BWeekResetAtMs = ToLong(gd.ContainsKey("bWeekResetAtMs") ? gd["bWeekResetAtMs"] : null, 0);
                                    double? eff = gd.ContainsKey("effectivePct") ? ToNullableDouble(gd["effectivePct"]) : null;
                                    g.EffectivePct = eff.HasValue ? eff.Value : 0;
                                    qi.Groups.Add(g);
                                }
                            }
                            rec.Quota = qi;
                        }
                        st.Accounts.Add(rec);
                    }
                }
            }
            catch { }
            return st;
        }

        public static void WriteVaultState(AccountVaultState st)
        {
            lock (VaultIoLock)
            {
                WriteVaultStateUnlocked(st);
            }
        }

        private static void WriteVaultStateUnlocked(AccountVaultState st)
        {
            if (st == null) st = new AccountVaultState();
            Dictionary<string, object> root = new Dictionary<string, object>(StringComparer.Ordinal);
            root["version"] = st.Version > 0 ? st.Version : 1;
            root["autoSwitchEnabled"] = st.AutoSwitchEnabled;
            root["priorityReturnEnabled"] = st.PriorityReturnEnabled;
            root["autoResumeEnabled"] = st.AutoResumeEnabled;
            root["autoSwitchThresholdPct"] = st.AutoSwitchThresholdPct;
            root["autoSwitchCooldownSec"] = st.AutoSwitchCooldownSec > 0 ? st.AutoSwitchCooldownSec : 90;
            root["lastSwitchAtMs"] = st.LastSwitchAtMs;
            root["activeEmail"] = st.ActiveEmail ?? "";
            root["oauthClientId"] = st.OAuthClientId ?? "";
            root["oauthClientSecret"] = st.OAuthClientSecret ?? "";
            List<object> list = new List<object>();
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                AccountRecordInfo a = st.Accounts[i];
                Dictionary<string, object> ad = new Dictionary<string, object>(StringComparer.Ordinal);
                ad["id"] = string.IsNullOrEmpty(a.Id) ? SanitizeAccountId(a.Email) : a.Id;
                ad["email"] = a.Email ?? "";
                ad["name"] = a.Name ?? "";
                ad["planName"] = a.PlanName ?? "";
                ad["tierName"] = a.TierName ?? "";
                ad["cockpitAccountId"] = a.CockpitAccountId ?? "";
                ad["hasSnapshot"] = a.HasSnapshot;
                ad["snapshotFile"] = a.SnapshotFile ?? "";
                ad["priority"] = a.Priority;
                ad["capturedAtMs"] = a.CapturedAtMs;
                ad["lastUsedAtMs"] = a.LastUsedAtMs;
                if (a.Quota != null)
                {
                    Dictionary<string, object> qd = new Dictionary<string, object>(StringComparer.Ordinal);
                    qd["updatedAtMs"] = a.Quota.UpdatedAtMs;
                    qd["source"] = a.Quota.Source ?? "cache";
                    qd["fiveHourPct"] = a.Quota.FiveHourPct.HasValue ? (object)a.Quota.FiveHourPct.Value : null;
                    qd["fiveHourResetAtMs"] = a.Quota.FiveHourResetAtMs;
                    qd["weeklyPct"] = a.Quota.WeeklyPct.HasValue ? (object)a.Quota.WeeklyPct.Value : null;
                    qd["weeklyResetAtMs"] = a.Quota.WeeklyResetAtMs;
                    qd["availableCredits"] = a.Quota.AvailableCredits.HasValue ? (object)a.Quota.AvailableCredits.Value : null;
                    List<object> gl = new List<object>();
                    for (int gi = 0; gi < a.Quota.Groups.Count; gi++)
                    {
                        AccountQuotaGroupInfo g = a.Quota.Groups[gi];
                        Dictionary<string, object> gd = new Dictionary<string, object>(StringComparer.Ordinal);
                        gd["name"] = g.Name ?? "";
                        gd["b5hPct"] = g.B5hPct.HasValue ? (object)g.B5hPct.Value : null;
                        gd["b5hResetAtMs"] = g.B5hResetAtMs;
                        gd["bWeekPct"] = g.BWeekPct.HasValue ? (object)g.BWeekPct.Value : null;
                        gd["bWeekResetAtMs"] = g.BWeekResetAtMs;
                        gd["effectivePct"] = g.EffectivePct;
                        gl.Add(gd);
                    }
                    qd["groups"] = gl;
                    ad["quota"] = qd;
                }
                else
                {
                    ad["quota"] = null;
                }
                list.Add(ad);
            }
            root["accounts"] = list;
            WriteFileAtomic(GetAccountsIndexPath(), MiniJson.Stringify(root, true) + "\n");
        }

        public static Dictionary<string, string> ReadVscdbAuthItems(string vscdbPath)
        {
            if (string.IsNullOrEmpty(vscdbPath) || !File.Exists(vscdbPath)) return null;
            IntPtr db = IntPtr.Zero;
            Dictionary<string, string> items = new Dictionary<string, string>(StringComparer.Ordinal);
            using (Utf8Ptr uPath = new Utf8Ptr(vscdbPath))
            {
                int rc = sqlite3_open_v2(uPath.Ptr, out db, SQLITE_OPEN_READONLY, IntPtr.Zero);
                if (rc != SQLITE_OK || db == IntPtr.Zero)
                {
                    if (db != IntPtr.Zero) sqlite3_close_v2(db);
                    return null;
                }
            }
            try
            {
                sqlite3_busy_timeout(db, 3000);
                StringBuilder sb = new StringBuilder("SELECT key, value FROM ItemTable WHERE key IN (");
                for (int i = 0; i < AuthStateKeys.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append('\'').Append(AuthStateKeys[i].Replace("'", "''")).Append('\'');
                }
                sb.Append(')');
                IntPtr stmt = IntPtr.Zero;
                IntPtr tail = IntPtr.Zero;
                using (Utf8Ptr uSql = new Utf8Ptr(sb.ToString()))
                {
                    if (sqlite3_prepare_v2(db, uSql.Ptr, uSql.ByteLength, out stmt, out tail) != SQLITE_OK) return items;
                }
                try
                {
                    while (sqlite3_step(stmt) == SQLITE_ROW)
                    {
                        string k = PtrToUtf8(sqlite3_column_text(stmt, 0));
                        string v = sqlite3_column_type(stmt, 1) == SQLITE_NULL ? null : PtrToUtf8(sqlite3_column_text(stmt, 1));
                        if (!string.IsNullOrEmpty(k) && v != null) items[k] = v;
                    }
                }
                finally
                {
                    if (stmt != IntPtr.Zero) sqlite3_finalize(stmt);
                }
            }
            finally
            {
                sqlite3_close_v2(db);
            }
            return items;
        }

        public static void WriteVscdbAuthItems(string vscdbPath, Dictionary<string, string> items)
        {
            if (string.IsNullOrEmpty(vscdbPath) || !File.Exists(vscdbPath))
            {
                throw new FileNotFoundException("state.vscdb not found", vscdbPath ?? "");
            }
            try
            {
                File.Copy(vscdbPath, vscdbPath + ".agy-pet.bak", true);
            }
            catch { }

            IntPtr db = IntPtr.Zero;
            using (Utf8Ptr uPath = new Utf8Ptr(vscdbPath))
            {
                int rc = sqlite3_open_v2(uPath.Ptr, out db, SQLITE_OPEN_READWRITE, IntPtr.Zero);
                if (rc != SQLITE_OK || db == IntPtr.Zero)
                {
                    string err = db != IntPtr.Zero ? PtrToUtf8(sqlite3_errmsg(db)) : ("open rc=" + rc);
                    if (db != IntPtr.Zero) sqlite3_close_v2(db);
                    throw new InvalidOperationException("Cannot open state.vscdb: " + err);
                }
            }

            try
            {
                sqlite3_busy_timeout(db, 5000);
                ExecSql(db, "BEGIN IMMEDIATE");
                try
                {
                    IntPtr upsertStmt = IntPtr.Zero;
                    IntPtr delStmt = IntPtr.Zero;
                    IntPtr tail;
                    using (Utf8Ptr uUp = new Utf8Ptr("INSERT OR REPLACE INTO ItemTable (key, value) VALUES (?1, ?2)"))
                    {
                        if (sqlite3_prepare_v2(db, uUp.Ptr, uUp.ByteLength, out upsertStmt, out tail) != SQLITE_OK)
                            throw new InvalidOperationException(PtrToUtf8(sqlite3_errmsg(db)));
                    }
                    using (Utf8Ptr uDel = new Utf8Ptr("DELETE FROM ItemTable WHERE key = ?1"))
                    {
                        if (sqlite3_prepare_v2(db, uDel.Ptr, uDel.ByteLength, out delStmt, out tail) != SQLITE_OK)
                            throw new InvalidOperationException(PtrToUtf8(sqlite3_errmsg(db)));
                    }
                    try
                    {
                        IntPtr transient = new IntPtr(-1);
                        for (int i = 0; i < AuthStateKeys.Length; i++)
                        {
                            string key = AuthStateKeys[i];
                            string val;
                            if (items != null && items.TryGetValue(key, out val) && val != null)
                            {
                                using (Utf8Ptr uk = new Utf8Ptr(key))
                                using (Utf8Ptr uv = new Utf8Ptr(val))
                                {
                                    sqlite3_bind_text(upsertStmt, 1, uk.Ptr, uk.ByteLength, transient);
                                    sqlite3_bind_text(upsertStmt, 2, uv.Ptr, uv.ByteLength, transient);
                                    if (sqlite3_step(upsertStmt) != SQLITE_DONE)
                                        throw new InvalidOperationException(PtrToUtf8(sqlite3_errmsg(db)));
                                }
                                ExecReset(upsertStmt);
                            }
                            else
                            {
                                using (Utf8Ptr uk = new Utf8Ptr(key))
                                {
                                    sqlite3_bind_text(delStmt, 1, uk.Ptr, uk.ByteLength, transient);
                                    if (sqlite3_step(delStmt) != SQLITE_DONE)
                                        throw new InvalidOperationException(PtrToUtf8(sqlite3_errmsg(db)));
                                }
                                ExecReset(delStmt);
                            }
                        }
                    }
                    finally
                    {
                        if (upsertStmt != IntPtr.Zero) sqlite3_finalize(upsertStmt);
                        if (delStmt != IntPtr.Zero) sqlite3_finalize(delStmt);
                    }
                    ExecSql(db, "COMMIT");
                    try { ExecSql(db, "PRAGMA wal_checkpoint(TRUNCATE)"); } catch { }
                }
                catch
                {
                    try { ExecSql(db, "ROLLBACK"); } catch { }
                    throw;
                }
            }
            finally
            {
                sqlite3_close_v2(db);
            }
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_reset(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_clear_bindings(IntPtr stmt);

        private static void ExecReset(IntPtr stmt)
        {
            sqlite3_reset(stmt);
            sqlite3_clear_bindings(stmt);
        }

        private static bool TryParseAuthStatus(string raw, out string email, out string name, out string apiKey)
        {
            email = "";
            name = "";
            apiKey = "";
            if (string.IsNullOrEmpty(raw)) return false;
            try
            {
                Dictionary<string, object> obj = MiniJson.ParseObject(raw);
                if (obj.ContainsKey("email") && obj["email"] != null)
                    email = Convert.ToString(obj["email"]).Trim().ToLowerInvariant();
                if (obj.ContainsKey("name") && obj["name"] != null)
                    name = Convert.ToString(obj["name"]).Trim();
                if (obj.ContainsKey("apiKey") && obj["apiKey"] != null)
                    apiKey = Convert.ToString(obj["apiKey"]).Trim();
                return !string.IsNullOrEmpty(email);
            }
            catch
            {
                return false;
            }
        }

        public static AccountRecordInfo CaptureCurrentAccount(out string message)
        {
            string vscdbPath = GetVscdbPath();
            Dictionary<string, string> items = ReadVscdbAuthItems(vscdbPath);
            if (items == null)
            {
                message = "未找到 Antigravity 本地状态库 (state.vscdb)";
                return null;
            }
            string credUser;
            string credBlobB64;
            bool hasCred = ReadLiveCredentialBlob(out credUser, out credBlobB64);

            string authJson;
            string email = "";
            string name = "";
            string apiKey = "";
            string authEmail = "";
            bool hasVscdbAuth = items.TryGetValue("antigravityAuthStatus", out authJson) && TryParseAuthStatus(authJson, out authEmail, out name, out apiKey);
            bool hasAuth = false;

            // Antigravity 2.35 以 Windows 凭据管理器 gemini:antigravity 为权威登录态，优先取其 id_token_email
            if (hasCred)
            {
                string cEmail, cAcc, cRef;
                long cExp;
                if (TryParseWinCredEmailAndTokens(credBlobB64, out cEmail, out cAcc, out cRef, out cExp) && !string.IsNullOrEmpty(cEmail) && !string.IsNullOrEmpty(cAcc))
                {
                    email = cEmail;
                    hasAuth = true;
                    if (!string.Equals(authEmail, cEmail, StringComparison.OrdinalIgnoreCase))
                    {
                        name = "";
                    }
                }
            }
            if (!hasAuth && hasVscdbAuth && !string.IsNullOrEmpty(authEmail))
            {
                email = authEmail;
                hasAuth = true;
            }
            if (!hasAuth || string.IsNullOrEmpty(email))
            {
                message = "当前 Antigravity 尚未登录账号";
                return null;
            }

            // 按 refresh_token 校正归属：凭据/authStatus 标签可能串号，以 token 真实所有者为准，避免把 A 的 token 存成 B 的快照
            string liveRefreshTok = hasCred ? RefreshOfCred(credBlobB64) : "";
            if (liveRefreshTok.Length < 40)
            {
                string ovTok;
                if (items.TryGetValue("antigravityUnifiedStateSync.oauthToken", out ovTok)) liveRefreshTok = RefreshOfOAuthItem(ovTok);
            }
            string tokOwner = FindOwnerByRefresh(liveRefreshTok, ReadVaultState());
            if (!string.IsNullOrEmpty(tokOwner) && !string.Equals(tokOwner, email, StringComparison.OrdinalIgnoreCase))
            {
                email = tokOwner.Trim().ToLowerInvariant();
                name = "";
            }

            long now = NowMs();
            string id = SanitizeAccountId(email);
            string snapFile = id + ".json";
            string snapPath = Path.Combine(GetVaultDir(), snapFile);

            // Preserve previously captured state.vscdb keys if state.vscdb is temporarily sparse while Windows Credential still held the account
            Dictionary<string, object> itemsObj = new Dictionary<string, object>(StringComparer.Ordinal);
            if (File.Exists(snapPath))
            {
                try
                {
                    Dictionary<string, object> oldSnap = MiniJson.ParseObject(File.ReadAllText(snapPath, Encoding.UTF8));
                    Dictionary<string, object> oldItems = oldSnap.ContainsKey("items") ? oldSnap["items"] as Dictionary<string, object> : null;
                    if (oldItems != null)
                    {
                        foreach (KeyValuePair<string, object> kv in oldItems)
                        {
                            if (kv.Value != null) itemsObj[kv.Key] = kv.Value;
                        }
                    }
                    if (!hasCred && oldSnap.ContainsKey("winCredBlobB64") && oldSnap["winCredBlobB64"] != null)
                    {
                        credBlobB64 = Convert.ToString(oldSnap["winCredBlobB64"]);
                        credUser = oldSnap.ContainsKey("winCredUserName") && oldSnap["winCredUserName"] != null
                            ? Convert.ToString(oldSnap["winCredUserName"]) : "antigravity";
                        hasCred = !string.IsNullOrEmpty(credBlobB64);
                    }
                }
                catch { }
            }
            // 仅当 state.vscdb 里的账号与权威凭据账号一致时才合并 vscdb 项，否则（如 Cockpit 刚切号）会污染快照导致串号
            bool itemsBelongToEmail = !hasVscdbAuth || string.IsNullOrEmpty(authEmail) || string.Equals(authEmail, email, StringComparison.OrdinalIgnoreCase);
            if (itemsBelongToEmail)
            {
                foreach (KeyValuePair<string, string> kv in items) itemsObj[kv.Key] = kv.Value;
            }

            // 历史快照可能已被污染：合并后再次剔除不属于该账号的身份项
            List<string> dirtyKeys = new List<string>();
            foreach (KeyValuePair<string, object> kv in itemsObj)
            {
                if (ItemBelongsToOtherAccount(kv.Key, Convert.ToString(kv.Value), email, RefreshOfCred(credBlobB64))) dirtyKeys.Add(kv.Key);
            }
            for (int di = 0; di < dirtyKeys.Count; di++) itemsObj.Remove(dirtyKeys[di]);

            Dictionary<string, object> snapRoot = new Dictionary<string, object>(StringComparer.Ordinal);
            snapRoot["version"] = 1;
            snapRoot["email"] = email;
            snapRoot["name"] = name;
            snapRoot["capturedAtMs"] = now;
            snapRoot["winCredUserName"] = credUser;
            snapRoot["winCredBlobB64"] = credBlobB64;
            snapRoot["items"] = itemsObj;
            WriteFileAtomic(snapPath, MiniJson.Stringify(snapRoot, true) + "\n");

            AccountVaultState st = ReadVaultState();
            AccountRecordInfo existing = null;
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                if (string.Equals(st.Accounts[i].Email, email, StringComparison.OrdinalIgnoreCase))
                {
                    existing = st.Accounts[i];
                    break;
                }
            }
            if (existing == null)
            {
                existing = new AccountRecordInfo();
                st.Accounts.Add(existing);
            }
            existing.Id = id;
            existing.Email = email;
            if (!string.IsNullOrEmpty(name)) existing.Name = name;
            else if (string.IsNullOrEmpty(existing.Name)) existing.Name = email.Split('@')[0];
            existing.HasSnapshot = true;
            existing.SnapshotFile = snapFile;
            existing.CapturedAtMs = now;
            existing.LastUsedAtMs = now;
            st.ActiveEmail = email;
            WriteVaultState(st);
            message = "✅ 已捕获/刷新账号快照: " + email;
            return existing;
        }

        public static void UpdateAccountQuotaFromLive(Dictionary<string, object> payload)
        {
            if (payload == null) return;
            string email = payload.ContainsKey("email") && payload["email"] != null
                ? Convert.ToString(payload["email"]).Trim().ToLowerInvariant()
                : "";
            if (string.IsNullOrEmpty(email))
            {
                try
                {
                    string cu, cb, ce, ca, cr;
                    long cx;
                    if (ReadLiveCredentialBlob(out cu, out cb) && TryParseWinCredEmailAndTokens(cb, out ce, out ca, out cr, out cx) && !string.IsNullOrEmpty(ce) && !string.IsNullOrEmpty(ca))
                    {
                        email = ce;
                    }
                    else
                    {
                        Dictionary<string, string> vItems = ReadVscdbAuthItems(GetVscdbPath());
                        string authRaw;
                        string em, nm, ak;
                        if (vItems != null && vItems.TryGetValue("antigravityAuthStatus", out authRaw) && TryParseAuthStatus(authRaw, out em, out nm, out ak))
                        {
                            email = em;
                        }
                    }
                }
                catch { }
            }
            if (string.IsNullOrEmpty(email)) return;

            bool needCapture = false;
            lock (VaultIoLock)
            {
            long now = NowMs();
            AccountVaultState st = ReadVaultStateUnlocked();
            AccountRecordInfo rec = null;
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                if (string.Equals(st.Accounts[i].Email, email, StringComparison.OrdinalIgnoreCase))
                {
                    rec = st.Accounts[i];
                    break;
                }
            }
            if (rec == null)
            {
                rec = new AccountRecordInfo();
                rec.Id = SanitizeAccountId(email);
                rec.Email = email;
                st.Accounts.Add(rec);
            }
            if (payload.ContainsKey("name") && payload["name"] != null)
            {
                string n = Convert.ToString(payload["name"]).Trim();
                if (!string.IsNullOrEmpty(n)) rec.Name = n;
            }
            if (payload.ContainsKey("planName") && payload["planName"] != null)
            {
                string p = Convert.ToString(payload["planName"]).Trim();
                if (!string.IsNullOrEmpty(p)) rec.PlanName = p;
            }
            if (payload.ContainsKey("tierName") && payload["tierName"] != null)
            {
                string t = Convert.ToString(payload["tierName"]).Trim();
                if (!string.IsNullOrEmpty(t)) rec.TierName = t;
            }
            rec.LastUsedAtMs = now;

            AccountQuotaInfo q = new AccountQuotaInfo();
            q.UpdatedAtMs = now;
            q.Source = "live";
            List<AccountQuotaGroupInfo> parsedGroups = new List<AccountQuotaGroupInfo>();
            bool hasFullDualGroup = false;

            if (payload.ContainsKey("groups") && payload["groups"] is List<object>)
            {
                List<object> gl = (List<object>)payload["groups"];
                for (int i = 0; i < gl.Count; i++)
                {
                    Dictionary<string, object> gd = gl[i] as Dictionary<string, object>;
                    if (gd == null) continue;
                    AccountQuotaGroupInfo g = new AccountQuotaGroupInfo();
                    g.Name = gd.ContainsKey("groupName") ? (Convert.ToString(gd["groupName"]) ?? "")
                        : (gd.ContainsKey("name") ? (Convert.ToString(gd["name"]) ?? "") : "");

                    Dictionary<string, object> b5h = gd.ContainsKey("b5h") ? gd["b5h"] as Dictionary<string, object> : null;
                    if (b5h != null)
                    {
                        g.B5hPct = ToNullableDouble(b5h.ContainsKey("remainingPct") ? b5h["remainingPct"] : null);
                        long rSec = ToLong(b5h.ContainsKey("resetSeconds") ? b5h["resetSeconds"] : null, 0);
                        g.B5hResetAtMs = rSec > 0 ? rSec * 1000L : ToLong(b5h.ContainsKey("resetAtMs") ? b5h["resetAtMs"] : null, 0);
                    }
                    Dictionary<string, object> bw = gd.ContainsKey("bWeek") ? gd["bWeek"] as Dictionary<string, object> : null;
                    if (bw != null)
                    {
                        g.BWeekPct = ToNullableDouble(bw.ContainsKey("remainingPct") ? bw["remainingPct"] : null);
                        long rSec = ToLong(bw.ContainsKey("resetSeconds") ? bw["resetSeconds"] : null, 0);
                        g.BWeekResetAtMs = rSec > 0 ? rSec * 1000L : ToLong(bw.ContainsKey("resetAtMs") ? bw["resetAtMs"] : null, 0);
                    }
                    // Self-heal fallback payloads that mistakenly put <=6h 5h-window quota into bWeek.
                    if (!g.B5hPct.HasValue && g.BWeekPct.HasValue && g.BWeekResetAtMs > now && (g.BWeekResetAtMs - now) <= 21600000L)
                    {
                        g.B5hPct = g.BWeekPct;
                        g.B5hResetAtMs = g.BWeekResetAtMs;
                        g.BWeekPct = null;
                        g.BWeekResetAtMs = 0L;
                    }
                    if (g.B5hPct.HasValue && g.BWeekPct.HasValue) hasFullDualGroup = true;
                    double? eff = gd.ContainsKey("effectiveRemainingPct") ? ToNullableDouble(gd["effectiveRemainingPct"]) : null;
                    g.EffectivePct = eff.HasValue ? eff.Value : (g.B5hPct.HasValue ? g.B5hPct.Value : (g.BWeekPct.HasValue ? g.BWeekPct.Value : 0));
                    parsedGroups.Add(g);
                }
            }

            bool fallbackOnlyFlag = payload.ContainsKey("fallbackOnly") && Equals(payload["fallbackOnly"], true);
            bool isPartialLive = fallbackOnlyFlag || !hasFullDualGroup;
            bool prevHasDual = HasCompleteDualPoolQuota(rec.Quota, now);

            if (isPartialLive && prevHasDual && rec.Quota != null && rec.Quota.Groups != null)
            {
                double? gem5 = null; long gem5R = 0; double? gemW = null; long gemWR = 0;
                double? cl5 = null; long cl5R = 0; double? clW = null; long clWR = 0;
                for (int pi = 0; pi < parsedGroups.Count; pi++)
                {
                    AccountQuotaGroupInfo pg = parsedGroups[pi];
                    string gn = (pg.Name ?? "").ToLowerInvariant();
                    bool isClaude = gn.IndexOf("claude", StringComparison.Ordinal) >= 0
                        || gn.IndexOf("gpt", StringComparison.Ordinal) >= 0
                        || gn.IndexOf("opus", StringComparison.Ordinal) >= 0
                        || gn.IndexOf("sonnet", StringComparison.Ordinal) >= 0
                        || gn.IndexOf("3p", StringComparison.Ordinal) >= 0;
                    bool isGem = !isClaude && (gn.IndexOf("gemini", StringComparison.Ordinal) >= 0
                        || gn.IndexOf("argon", StringComparison.Ordinal) >= 0
                        || gn.IndexOf("neon", StringComparison.Ordinal) >= 0
                        || gn.IndexOf("carbon", StringComparison.Ordinal) >= 0
                        || gn.IndexOf("hydrogen", StringComparison.Ordinal) >= 0);
                    if (isGem)
                    {
                        if (pg.B5hPct.HasValue && (!gem5.HasValue || pg.B5hPct.Value < gem5.Value)) { gem5 = pg.B5hPct; gem5R = pg.B5hResetAtMs; }
                        if (pg.BWeekPct.HasValue && (!gemW.HasValue || pg.BWeekPct.Value < gemW.Value)) { gemW = pg.BWeekPct; gemWR = pg.BWeekResetAtMs; }
                    }
                    else if (isClaude)
                    {
                        if (pg.B5hPct.HasValue && (!cl5.HasValue || pg.B5hPct.Value < cl5.Value)) { cl5 = pg.B5hPct; cl5R = pg.B5hResetAtMs; }
                        if (pg.BWeekPct.HasValue && (!clW.HasValue || pg.BWeekPct.Value < clW.Value)) { clW = pg.BWeekPct; clWR = pg.BWeekResetAtMs; }
                    }
                }
                for (int oi = 0; oi < rec.Quota.Groups.Count; oi++)
                {
                    AccountQuotaGroupInfo og = rec.Quota.Groups[oi];
                    if (og == null) continue;
                    AccountQuotaGroupInfo ng = new AccountQuotaGroupInfo();
                    ng.Name = og.Name;
                    ng.B5hPct = og.B5hPct;
                    ng.B5hResetAtMs = og.B5hResetAtMs;
                    ng.BWeekPct = og.BWeekPct;
                    ng.BWeekResetAtMs = og.BWeekResetAtMs;
                    string ogn = (og.Name ?? "").ToLowerInvariant();
                    if (ogn.IndexOf("gemini", StringComparison.Ordinal) >= 0)
                    {
                        if (gem5.HasValue) { ng.B5hPct = gem5; if (gem5R > 0) ng.B5hResetAtMs = gem5R; }
                        if (gemW.HasValue) { ng.BWeekPct = gemW; if (gemWR > 0) ng.BWeekResetAtMs = gemWR; }
                    }
                    else if (ogn.IndexOf("claude", StringComparison.Ordinal) >= 0 || ogn.IndexOf("gpt", StringComparison.Ordinal) >= 0 || ogn.IndexOf("3p", StringComparison.Ordinal) >= 0)
                    {
                        if (cl5.HasValue) { ng.B5hPct = cl5; if (cl5R > 0) ng.B5hResetAtMs = cl5R; }
                        if (clW.HasValue) { ng.BWeekPct = clW; if (clWR > 0) ng.BWeekResetAtMs = clWR; }
                    }
                    if (ng.B5hPct.HasValue && ng.BWeekPct.HasValue) ng.EffectivePct = Math.Min(ng.B5hPct.Value, ng.BWeekPct.Value);
                    else if (ng.B5hPct.HasValue) ng.EffectivePct = ng.B5hPct.Value;
                    else if (ng.BWeekPct.HasValue) ng.EffectivePct = ng.BWeekPct.Value;
                    else ng.EffectivePct = og.EffectivePct;
                    q.Groups.Add(ng);
                }
            }
            else
            {
                for (int pi = 0; pi < parsedGroups.Count; pi++)
                {
                    q.Groups.Add(parsedGroups[pi]);
                }
            }

            double? primary5h = null;
            long primary5hReset = 0;
            double? primaryW = null;
            long primaryWReset = 0;
            for (int gi = 0; gi < q.Groups.Count; gi++)
            {
                AccountQuotaGroupInfo gg = q.Groups[gi];
                if (!primary5h.HasValue && gg.B5hPct.HasValue)
                {
                    primary5h = Math.Round(gg.B5hPct.Value, 1);
                    primary5hReset = gg.B5hResetAtMs;
                }
                if (!primaryW.HasValue && gg.BWeekPct.HasValue)
                {
                    primaryW = Math.Round(gg.BWeekPct.Value, 1);
                    primaryWReset = gg.BWeekResetAtMs;
                }
            }
            if (!primary5h.HasValue && rec.Quota != null) { primary5h = rec.Quota.FiveHourPct; primary5hReset = rec.Quota.FiveHourResetAtMs; }
            if (!primaryW.HasValue && rec.Quota != null && rec.Quota.WeeklyPct.HasValue && IsValidWeeklyWindow(rec.Quota.WeeklyResetAtMs, now))
            {
                primaryW = rec.Quota.WeeklyPct;
                primaryWReset = rec.Quota.WeeklyResetAtMs;
            }
            q.FiveHourPct = primary5h;
            q.FiveHourResetAtMs = primary5hReset;
            q.WeeklyPct = primaryW;
            q.WeeklyResetAtMs = primaryWReset;
            double? liveCredits = payload.ContainsKey("availableCredits") ? ToNullableDouble(payload["availableCredits"]) : null;
            if (liveCredits.HasValue && liveCredits.Value >= 0) q.AvailableCredits = liveCredits.Value;
            else if (rec.Quota != null) q.AvailableCredits = rec.Quota.AvailableCredits;
            rec.Quota = q;
            st.ActiveEmail = email;

            // Auto-capture snapshot if missing, older than 5 minutes, or missing winCredBlobB64
            bool needsCredUpgrade = false;
            if (rec.HasSnapshot && !string.IsNullOrEmpty(rec.SnapshotFile))
            {
                try
                {
                    string sp = Path.Combine(GetVaultDir(), rec.SnapshotFile);
                    if (File.Exists(sp))
                    {
                        Dictionary<string, object> sObj = MiniJson.ParseObject(File.ReadAllText(sp, Encoding.UTF8));
                        if (!sObj.ContainsKey("winCredBlobB64") || string.IsNullOrEmpty(Convert.ToString(sObj["winCredBlobB64"])))
                        {
                            needsCredUpgrade = true;
                        }
                    }
                }
                catch { }
            }
            if (!rec.HasSnapshot || needsCredUpgrade || (now - rec.CapturedAtMs) > 300000L)
            {
                WriteVaultStateUnlocked(st);
                needCapture = true;
            }
            else
            {
                WriteVaultStateUnlocked(st);
            }
            }
            if (needCapture)
            {
                string dummy;
                CaptureCurrentAccount(out dummy);
            }
        }

        private static bool QuerySingleCockpitObs(IntPtr stmt, string accountId, long createdAt, string metric, out double rem, out long obsAt, out long resetAt)
        {
            rem = 0;
            obsAt = 0;
            resetAt = 0;
            IntPtr transient = new IntPtr(-1);
            ExecReset(stmt);
            using (Utf8Ptr uAid = new Utf8Ptr(accountId))
            using (Utf8Ptr uMet = new Utf8Ptr(metric))
            {
                sqlite3_bind_text(stmt, 1, uAid.Ptr, uAid.ByteLength, transient);
                sqlite3_bind_int64(stmt, 2, createdAt);
                sqlite3_bind_text(stmt, 3, uMet.Ptr, uMet.ByteLength, transient);
                if (sqlite3_step(stmt) == SQLITE_ROW)
                {
                    obsAt = sqlite3_column_int64(stmt, 0);
                    rem = sqlite3_column_double(stmt, 1);
                    resetAt = sqlite3_column_type(stmt, 2) == SQLITE_NULL ? 0 : sqlite3_column_int64(stmt, 2);
                    ExecReset(stmt);
                    return true;
                }
            }
            ExecReset(stmt);
            return false;
        }

        public static int SyncFromCockpitLocal()
        {
            string cockpitDir = GetCockpitDir();
            string adbPath = Path.Combine(cockpitDir, "antigravity_accounts.sqlite");
            string qdbPath = Path.Combine(cockpitDir, "platform-quota-history-v1.sqlite");
            if (!File.Exists(adbPath) && !File.Exists(qdbPath)) return 0;

            AccountVaultState st = ReadVaultState();
            Dictionary<string, string> idToEmail = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, long> idToCreatedAt = new Dictionary<string, long>(StringComparer.Ordinal);
            int touched = 0;

            if (File.Exists(adbPath))
            {
                IntPtr db = IntPtr.Zero;
                using (Utf8Ptr uPath = new Utf8Ptr(adbPath))
                {
                    if (sqlite3_open_v2(uPath.Ptr, out db, SQLITE_OPEN_READONLY, IntPtr.Zero) == SQLITE_OK && db != IntPtr.Zero)
                    {
                        try
                        {
                            sqlite3_busy_timeout(db, 2000);
                            IntPtr stmt = IntPtr.Zero;
                            IntPtr tail;
                            bool hasCreatedAtCol = true;
                            using (Utf8Ptr uSql = new Utf8Ptr("SELECT account_id, email, name, plan_type, last_used, created_at FROM summaries"))
                            {
                                if (sqlite3_prepare_v2(db, uSql.Ptr, uSql.ByteLength, out stmt, out tail) != SQLITE_OK)
                                {
                                    hasCreatedAtCol = false;
                                    stmt = IntPtr.Zero;
                                }
                            }
                            if (!hasCreatedAtCol)
                            {
                                using (Utf8Ptr uSql2 = new Utf8Ptr("SELECT account_id, email, name, plan_type, last_used FROM summaries"))
                                {
                                    if (sqlite3_prepare_v2(db, uSql2.Ptr, uSql2.ByteLength, out stmt, out tail) != SQLITE_OK)
                                    {
                                        stmt = IntPtr.Zero;
                                    }
                                }
                            }
                            if (stmt != IntPtr.Zero)
                            {
                                try
                                {
                                    while (sqlite3_step(stmt) == SQLITE_ROW)
                                    {
                                        string aid = PtrToUtf8(sqlite3_column_text(stmt, 0)) ?? "";
                                        string email = (PtrToUtf8(sqlite3_column_text(stmt, 1)) ?? "").Trim().ToLowerInvariant();
                                        if (string.IsNullOrEmpty(email)) continue;
                                        string name = PtrToUtf8(sqlite3_column_text(stmt, 2)) ?? "";
                                        string plan = PtrToUtf8(sqlite3_column_text(stmt, 3)) ?? "";
                                        long lastUsed = sqlite3_column_int64(stmt, 4);
                                        long createdAt = hasCreatedAtCol ? sqlite3_column_int64(stmt, 5) : 0;
                                        if (!string.IsNullOrEmpty(aid))
                                        {
                                            idToEmail[aid] = email;
                                            if (createdAt > 0) idToCreatedAt[aid] = createdAt;
                                        }

                                        AccountRecordInfo rec = null;
                                        for (int i = 0; i < st.Accounts.Count; i++)
                                        {
                                            if (string.Equals(st.Accounts[i].Email, email, StringComparison.OrdinalIgnoreCase))
                                            {
                                                rec = st.Accounts[i];
                                                break;
                                            }
                                        }
                                        if (rec == null)
                                        {
                                            rec = new AccountRecordInfo();
                                            rec.Id = SanitizeAccountId(email);
                                            rec.Email = email;
                                            rec.LastUsedAtMs = lastUsed;
                                            st.Accounts.Add(rec);
                                        }
                                        if (!string.IsNullOrEmpty(aid)) rec.CockpitAccountId = aid;
                                        if (string.IsNullOrEmpty(rec.Name)) rec.Name = !string.IsNullOrEmpty(name) ? name : email.Split('@')[0];
                                        if (string.IsNullOrEmpty(rec.PlanName) && !string.IsNullOrEmpty(plan)) rec.PlanName = plan;
                                        if (string.IsNullOrEmpty(rec.TierName) && !string.IsNullOrEmpty(plan)) rec.TierName = plan;
                                        touched++;
                                    }
                                }
                                finally { if (stmt != IntPtr.Zero) sqlite3_finalize(stmt); }
                            }
                        }
                        finally { sqlite3_close_v2(db); }
                    }
                    else if (db != IntPtr.Zero) sqlite3_close_v2(db);
                }
            }

            if (File.Exists(qdbPath) && idToEmail.Count > 0)
            {
                IntPtr db = IntPtr.Zero;
                using (Utf8Ptr uPath = new Utf8Ptr(qdbPath))
                {
                    if (sqlite3_open_v2(uPath.Ptr, out db, SQLITE_OPEN_READONLY, IntPtr.Zero) == SQLITE_OK && db != IntPtr.Zero)
                    {
                        try
                        {
                            sqlite3_busy_timeout(db, 2000);
                            Dictionary<string, AccountQuotaInfo> byEmail = new Dictionary<string, AccountQuotaInfo>(StringComparer.OrdinalIgnoreCase);
                            string[] gemModelMetrics = new string[] { "gemini-4-neon-high", "gemini-4-hydrogen-high", "gemini-3-flash" };
                            string[] clModelMetrics = new string[] { "claude-opus-5-5-high", "claude-sonnet-5-5-high", "claude-opus-4-6-thinking" };
                            const long STALE_POOL_GAP_MS = 600000L; // 10 minutes

                            // 极速路径：直接命中 PRIMARY KEY(platform, account_id, account_created_at, metric, observed_at) B-Tree 尾节点 (~4ms，免扫 175 万行)
                            bool usedFastPath = false;
                            if (idToCreatedAt.Count > 0)
                            {
                                IntPtr seekStmt = IntPtr.Zero;
                                IntPtr tail;
                                const string seekSql = "SELECT observed_at, remaining, reset_at FROM quota_observations " +
                                    "WHERE platform='antigravity' AND account_id=?1 AND account_created_at=?2 AND metric=?3 " +
                                    "ORDER BY observed_at DESC LIMIT 1";
                                using (Utf8Ptr uSeek = new Utf8Ptr(seekSql))
                                {
                                    if (sqlite3_prepare_v2(db, uSeek.Ptr, uSeek.ByteLength, out seekStmt, out tail) == SQLITE_OK && seekStmt != IntPtr.Zero)
                                    {
                                        try
                                        {
                                            foreach (KeyValuePair<string, string> akv in idToEmail)
                                            {
                                                string aid = akv.Key;
                                                string em = akv.Value;
                                                long cAt;
                                                if (!idToCreatedAt.TryGetValue(aid, out cAt) || cAt <= 0) continue;

                                                double? g5 = null, gW = null, t5 = null, tW = null;
                                                long g5R = 0, gWR = 0, t5R = 0, tWR = 0;
                                                long g5Obs = 0, gWObs = 0, t5Obs = 0, tWObs = 0;

                                                double rv; long ov; long rsv;
                                                if (QuerySingleCockpitObs(seekStmt, aid, cAt, "gemini-5h", out rv, out ov, out rsv)) { g5 = rv; g5Obs = ov; g5R = rsv; }
                                                if (QuerySingleCockpitObs(seekStmt, aid, cAt, "gemini-weekly", out rv, out ov, out rsv)) { gW = rv; gWObs = ov; gWR = rsv; }
                                                if (QuerySingleCockpitObs(seekStmt, aid, cAt, "3p-5h", out rv, out ov, out rsv)) { t5 = rv; t5Obs = ov; t5R = rsv; }
                                                if (QuerySingleCockpitObs(seekStmt, aid, cAt, "3p-weekly", out rv, out ov, out rsv)) { tW = rv; tWObs = ov; tWR = rsv; }

                                                // 检查代表性模型观测：若池子 metric 已停更超过 10 分钟，用新鲜的模型级观测纠偏 5h，避免陈旧指标伪装最新数据
                                                double? gmRem = null; long gmObs = 0; long gmRst = 0;
                                                for (int mi = 0; mi < gemModelMetrics.Length; mi++)
                                                {
                                                    if (QuerySingleCockpitObs(seekStmt, aid, cAt, gemModelMetrics[mi], out rv, out ov, out rsv))
                                                    {
                                                        if (ov > gmObs) { gmObs = ov; gmRem = rv; gmRst = rsv; }
                                                    }
                                                }
                                                if (gmRem.HasValue && (!g5.HasValue || gmObs - g5Obs > STALE_POOL_GAP_MS))
                                                {
                                                    g5 = gmRem.Value;
                                                    g5Obs = gmObs;
                                                    g5R = gmRst;
                                                }
                                                if (gmRem.HasValue && gW.HasValue && gmObs - gWObs > STALE_POOL_GAP_MS && gWR > 0 && gWR <= gmObs)
                                                {
                                                    gW = 100.0;
                                                    gWObs = gmObs;
                                                    gWR = 0;
                                                }

                                                double? cmRem = null; long cmObs = 0; long cmRst = 0;
                                                for (int mi = 0; mi < clModelMetrics.Length; mi++)
                                                {
                                                    if (QuerySingleCockpitObs(seekStmt, aid, cAt, clModelMetrics[mi], out rv, out ov, out rsv))
                                                    {
                                                        if (ov > cmObs) { cmObs = ov; cmRem = rv; cmRst = rsv; }
                                                    }
                                                }
                                                if (cmRem.HasValue && (!t5.HasValue || cmObs - t5Obs > STALE_POOL_GAP_MS))
                                                {
                                                    t5 = cmRem.Value;
                                                    t5Obs = cmObs;
                                                    t5R = cmRst;
                                                }
                                                if (cmRem.HasValue && tW.HasValue && cmObs - tWObs > STALE_POOL_GAP_MS && tWR > 0 && tWR <= cmObs)
                                                {
                                                    tW = 100.0;
                                                    tWObs = cmObs;
                                                    tWR = 0;
                                                }

                                                if (!g5.HasValue && !gW.HasValue && !t5.HasValue && !tW.HasValue) continue;
                                                usedFastPath = true;

                                                AccountQuotaInfo qi = new AccountQuotaInfo();
                                                qi.Source = "cockpit";
                                                // UpdatedAtMs 只取实际采纳的池子数据的最新观测时间
                                                long bestObs = Math.Max(Math.Max(g5Obs, gWObs), Math.Max(t5Obs, tWObs));
                                                qi.UpdatedAtMs = bestObs;

                                                if (g5.HasValue) { qi.FiveHourPct = g5.Value; qi.FiveHourResetAtMs = g5R; }
                                                else if (t5.HasValue) { qi.FiveHourPct = t5.Value; qi.FiveHourResetAtMs = t5R; }

                                                if (gW.HasValue) { qi.WeeklyPct = gW.Value; qi.WeeklyResetAtMs = gWR; }
                                                else if (tW.HasValue) { qi.WeeklyPct = tW.Value; qi.WeeklyResetAtMs = tWR; }

                                                if (g5.HasValue || gW.HasValue)
                                                {
                                                    AccountQuotaGroupInfo gg = new AccountQuotaGroupInfo();
                                                    gg.Name = "Gemini Models";
                                                    gg.B5hPct = g5;
                                                    gg.B5hResetAtMs = g5R;
                                                    gg.BWeekPct = gW;
                                                    gg.BWeekResetAtMs = gWR;
                                                    gg.EffectivePct = g5.HasValue ? g5.Value : (gW.HasValue ? gW.Value : 0);
                                                    qi.Groups.Add(gg);
                                                }
                                                if (t5.HasValue || tW.HasValue)
                                                {
                                                    AccountQuotaGroupInfo tg = new AccountQuotaGroupInfo();
                                                    tg.Name = "Claude and GPT models";
                                                    tg.B5hPct = t5;
                                                    tg.B5hResetAtMs = t5R;
                                                    tg.BWeekPct = tW;
                                                    tg.BWeekResetAtMs = tWR;
                                                    tg.EffectivePct = t5.HasValue ? t5.Value : (tW.HasValue ? tW.Value : 0);
                                                    qi.Groups.Add(tg);
                                                }
                                                byEmail[em] = qi;
                                            }
                                        }
                                        finally { sqlite3_finalize(seekStmt); }
                                    }
                                }
                            }

                            // 兜底路径：仅当无 account_created_at 或快速寻址未命中任何记录时执行
                            if (!usedFastPath)
                            {
                                string sql = "SELECT q.account_id, q.metric, q.label, q.observed_at, q.remaining, q.reset_at " +
                                    "FROM quota_observations q " +
                                    "INNER JOIN (SELECT account_id, metric, MAX(observed_at) AS max_obs FROM quota_observations WHERE platform='antigravity' GROUP BY account_id, metric) m " +
                                    "ON q.account_id = m.account_id AND q.metric = m.metric AND q.observed_at = m.max_obs " +
                                    "WHERE q.platform='antigravity'";
                                Dictionary<string, double?> gem5hByEmail = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
                                Dictionary<string, long> gem5hRstByEmail = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                                Dictionary<string, double?> gemWByEmail = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
                                Dictionary<string, long> gemWRstByEmail = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                                Dictionary<string, double?> tp5hByEmail = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
                                Dictionary<string, long> tp5hRstByEmail = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                                Dictionary<string, double?> tpWByEmail = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
                                Dictionary<string, long> tpWRstByEmail = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                                IntPtr stmt = IntPtr.Zero;
                                IntPtr tail;
                                using (Utf8Ptr uSql = new Utf8Ptr(sql))
                                {
                                    if (sqlite3_prepare_v2(db, uSql.Ptr, uSql.ByteLength, out stmt, out tail) == SQLITE_OK)
                                    {
                                        try
                                        {
                                            while (sqlite3_step(stmt) == SQLITE_ROW)
                                            {
                                                string aid = PtrToUtf8(sqlite3_column_text(stmt, 0)) ?? "";
                                                string email;
                                                if (!idToEmail.TryGetValue(aid, out email)) continue;
                                                string metric = (PtrToUtf8(sqlite3_column_text(stmt, 1)) ?? "").Trim();
                                                string label = (PtrToUtf8(sqlite3_column_text(stmt, 2)) ?? "").Trim();
                                                long obsAt = sqlite3_column_int64(stmt, 3);
                                                double rem = sqlite3_column_double(stmt, 4);
                                                long resetAt = sqlite3_column_type(stmt, 5) == SQLITE_NULL ? 0 : sqlite3_column_int64(stmt, 5);

                                                AccountQuotaInfo qi;
                                                if (!byEmail.TryGetValue(email, out qi))
                                                {
                                                    qi = new AccountQuotaInfo();
                                                    qi.Source = "cockpit";
                                                    byEmail[email] = qi;
                                                }
                                                if (obsAt > qi.UpdatedAtMs) qi.UpdatedAtMs = obsAt;
                                                string mLow = metric.ToLowerInvariant();
                                                if (mLow == "gemini-5h") { gem5hByEmail[email] = rem; gem5hRstByEmail[email] = resetAt; }
                                                else if (mLow == "gemini-weekly") { gemWByEmail[email] = rem; gemWRstByEmail[email] = resetAt; }
                                                else if (mLow == "3p-5h") { tp5hByEmail[email] = rem; tp5hRstByEmail[email] = resetAt; }
                                                else if (mLow == "3p-weekly") { tpWByEmail[email] = rem; tpWRstByEmail[email] = resetAt; }
                                                else if (mLow.IndexOf("weekly", StringComparison.Ordinal) < 0 && label.IndexOf("weekly", StringComparison.OrdinalIgnoreCase) < 0)
                                                {
                                                    if (qi.Groups.Count < 8)
                                                    {
                                                        AccountQuotaGroupInfo g = new AccountQuotaGroupInfo();
                                                        g.Name = !string.IsNullOrEmpty(label) ? label : metric;
                                                        g.B5hPct = rem;
                                                        g.B5hResetAtMs = resetAt;
                                                        g.EffectivePct = rem;
                                                        qi.Groups.Add(g);
                                                    }
                                                }
                                            }
                                        }
                                        finally { if (stmt != IntPtr.Zero) sqlite3_finalize(stmt); }
                                    }
                                }
                                foreach (KeyValuePair<string, AccountQuotaInfo> kv in byEmail)
                                {
                                    string em = kv.Key;
                                    AccountQuotaInfo qi = kv.Value;
                                    double? g5 = gem5hByEmail.ContainsKey(em) ? gem5hByEmail[em] : null;
                                    long g5R = gem5hRstByEmail.ContainsKey(em) ? gem5hRstByEmail[em] : 0;
                                    double? gW = gemWByEmail.ContainsKey(em) ? gemWByEmail[em] : null;
                                    long gWR = gemWRstByEmail.ContainsKey(em) ? gemWRstByEmail[em] : 0;
                                    double? t5 = tp5hByEmail.ContainsKey(em) ? tp5hByEmail[em] : null;
                                    long t5R = tp5hRstByEmail.ContainsKey(em) ? tp5hRstByEmail[em] : 0;
                                    double? tW = tpWByEmail.ContainsKey(em) ? tpWByEmail[em] : null;
                                    long tWR = tpWRstByEmail.ContainsKey(em) ? tpWRstByEmail[em] : 0;

                                    if (g5.HasValue) { qi.FiveHourPct = g5.Value; qi.FiveHourResetAtMs = g5R; }
                                    else if (t5.HasValue) { qi.FiveHourPct = t5.Value; qi.FiveHourResetAtMs = t5R; }
                                    else if (qi.Groups.Count > 0) { qi.FiveHourPct = qi.Groups[0].EffectivePct; qi.FiveHourResetAtMs = qi.Groups[0].B5hResetAtMs; }

                                    if (gW.HasValue) { qi.WeeklyPct = gW.Value; qi.WeeklyResetAtMs = gWR; }
                                    else if (tW.HasValue) { qi.WeeklyPct = tW.Value; qi.WeeklyResetAtMs = tWR; }

                                    if (g5.HasValue || gW.HasValue || t5.HasValue || tW.HasValue)
                                    {
                                        qi.Groups.Clear();
                                        if (g5.HasValue || gW.HasValue)
                                        {
                                            AccountQuotaGroupInfo gg = new AccountQuotaGroupInfo();
                                            gg.Name = "Gemini Models";
                                            gg.B5hPct = g5; gg.B5hResetAtMs = g5R;
                                            gg.BWeekPct = gW; gg.BWeekResetAtMs = gWR;
                                            gg.EffectivePct = g5.HasValue ? g5.Value : (gW.HasValue ? gW.Value : 0);
                                            qi.Groups.Add(gg);
                                        }
                                        if (t5.HasValue || tW.HasValue)
                                        {
                                            AccountQuotaGroupInfo tg = new AccountQuotaGroupInfo();
                                            tg.Name = "Claude and GPT models";
                                            tg.B5hPct = t5; tg.B5hResetAtMs = t5R;
                                            tg.BWeekPct = tW; tg.BWeekResetAtMs = tWR;
                                            tg.EffectivePct = t5.HasValue ? t5.Value : (tW.HasValue ? tW.Value : 0);
                                            qi.Groups.Add(tg);
                                        }
                                    }
                                }
                            }

                            string liveActEmail;
                            string activeForSync = HasValidLiveCredentialRaw(out liveActEmail) && !string.IsNullOrEmpty(liveActEmail)
                                ? liveActEmail.Trim().ToLowerInvariant()
                                : (st.ActiveEmail ?? "");
                            long syncNowMs = NowMs();

                            lock (VaultIoLock)
                            {
                                st = ReadVaultStateUnlocked();
                                // 合并上面从 summaries 新增或补全的基础信息
                                foreach (KeyValuePair<string, string> akv in idToEmail)
                                {
                                    string em = akv.Value;
                                    AccountRecordInfo found = null;
                                    for (int i = 0; i < st.Accounts.Count; i++)
                                    {
                                        if (string.Equals(st.Accounts[i].Email, em, StringComparison.OrdinalIgnoreCase))
                                        {
                                            found = st.Accounts[i];
                                            break;
                                        }
                                    }
                                    if (found == null)
                                    {
                                        found = new AccountRecordInfo();
                                        found.Id = SanitizeAccountId(em);
                                        found.Email = em;
                                        found.CockpitAccountId = akv.Key;
                                        found.Name = em.Split('@')[0];
                                        st.Accounts.Add(found);
                                    }
                                    else if (string.IsNullOrEmpty(found.CockpitAccountId))
                                    {
                                        found.CockpitAccountId = akv.Key;
                                    }
                                }
                                foreach (KeyValuePair<string, AccountQuotaInfo> kv in byEmail)
                                {
                                    string em = kv.Key;
                                    AccountQuotaInfo qi = kv.Value;
                                    for (int i = 0; i < st.Accounts.Count; i++)
                                    {
                                        if (string.Equals(st.Accounts[i].Email, em, StringComparison.OrdinalIgnoreCase))
                                        {
                                            AccountQuotaInfo oldQ = st.Accounts[i].Quota;
                                            long oldTs = oldQ != null ? oldQ.UpdatedAtMs : 0;
                                            bool legacyCockpit = oldQ != null && string.Equals(oldQ.Source, "cockpit", StringComparison.OrdinalIgnoreCase) && oldQ.Groups != null && oldQ.Groups.Count > 2;
                                            bool isLiveFresher = oldQ != null && string.Equals(oldQ.Source, "live", StringComparison.OrdinalIgnoreCase)
                                                && (oldTs >= qi.UpdatedAtMs || (string.Equals(em, activeForSync, StringComparison.OrdinalIgnoreCase) && (syncNowMs - oldTs) < 300000L));
                                            if (!isLiveFresher && (qi.UpdatedAtMs > oldTs || (legacyCockpit && qi.UpdatedAtMs >= oldTs) || (oldQ != null && string.Equals(oldQ.Source, "cockpit", StringComparison.OrdinalIgnoreCase) && qi.UpdatedAtMs >= oldTs)))
                                            {
                                                if (oldQ != null && oldQ.AvailableCredits.HasValue && !qi.AvailableCredits.HasValue)
                                                {
                                                    qi.AvailableCredits = oldQ.AvailableCredits;
                                                }
                                                st.Accounts[i].Quota = qi;
                                            }
                                            break;
                                        }
                                    }
                                }
                                WriteVaultStateUnlocked(st);
                            }
                            return touched;
                        }
                        finally { sqlite3_close_v2(db); }
                    }
                    else if (db != IntPtr.Zero) sqlite3_close_v2(db);
                }
            }

            WriteVaultState(st);
            return touched;
        }

        public static bool HasValidLiveCredential(out string email)
        {
            bool ok = HasValidLiveCredentialRaw(out email);
            if (!ok) return false;
            try
            {
                long nowMs = NowMs();
                if (nowMs - _lastDupPruneMs > 30000L)
                {
                    _lastDupPruneMs = nowMs;
                    PruneDuplicateTokenSnapshots();
                }
                string owner = FindOwnerByRefresh(ReadLiveRefresh(), ReadVaultState());
                if (!string.IsNullOrEmpty(owner)) email = owner.Trim().ToLowerInvariant();
            }
            catch { }
            return true;
        }

        private static bool HasValidLiveCredentialRaw(out string email)
        {
            email = "";
            try
            {
                string cu, cb;
                if (ReadLiveCredentialBlob(out cu, out cb) && !string.IsNullOrEmpty(cb))
                {
                    string cEmail, cAcc, cRef;
                    long cExp;
                    if (TryParseWinCredEmailAndTokens(cb, out cEmail, out cAcc, out cRef, out cExp) &&
                        !string.IsNullOrEmpty(cEmail) && !string.IsNullOrEmpty(cAcc))
                    {
                        email = cEmail;
                        return true;
                    }
                }
            }
            catch { }
            try
            {
                Dictionary<string, string> items = ReadVscdbAuthItems(GetVscdbPath());
                string authJson;
                if (items != null && items.TryGetValue("antigravityAuthStatus", out authJson))
                {
                    string em, nm, ak;
                    if (TryParseAuthStatus(authJson, out em, out nm, out ak) && !string.IsNullOrEmpty(em))
                    {
                        email = em;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        // 清理早期从 Cockpit 明文备份合成的空 access_token 残次快照（Antigravity 2.35 会把空 access_token 判为未登录）
        public static int PruneInvalidBackupSnapshots()
        {
            AccountVaultState st = ReadVaultState();
            int pruned = 0;
            string vaultDir = GetVaultDir();
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                AccountRecordInfo acc = st.Accounts[i];
                if (acc == null || !acc.HasSnapshot || string.IsNullOrEmpty(acc.SnapshotFile)) continue;
                string snapPath = Path.Combine(vaultDir, acc.SnapshotFile);
                if (!File.Exists(snapPath))
                {
                    acc.HasSnapshot = false;
                    acc.SnapshotFile = "";
                    pruned++;
                    continue;
                }
                try
                {
                    Dictionary<string, object> snap = MiniJson.ParseObject(File.ReadAllText(snapPath, Encoding.UTF8));
                    string cb = snap.ContainsKey("winCredBlobB64") && snap["winCredBlobB64"] != null ? Convert.ToString(snap["winCredBlobB64"]).Trim() : "";
                    bool hasWinCred = !string.IsNullOrEmpty(cb);
                    bool hasValidWinCred = false;
                    if (hasWinCred)
                    {
                        try
                        {
                            Dictionary<string, object> cred = MiniJson.ParseObject(Encoding.UTF8.GetString(Convert.FromBase64String(cb)));
                            string at = cred.ContainsKey("access_token") && cred["access_token"] != null ? Convert.ToString(cred["access_token"]).Trim() : "";
                            if (string.IsNullOrEmpty(at))
                            {
                                Dictionary<string, object> tok = cred.ContainsKey("token") ? cred["token"] as Dictionary<string, object> : null;
                                at = tok != null && tok.ContainsKey("access_token") && tok["access_token"] != null ? Convert.ToString(tok["access_token"]).Trim() : "";
                            }
                            hasValidWinCred = !string.IsNullOrEmpty(at);
                        }
                        catch { }
                    }
                    bool hasValidStateKeys = false;
                    if (!hasWinCred)
                    {
                        Dictionary<string, object> sk = snap.ContainsKey("stateKeys") ? snap["stateKeys"] as Dictionary<string, object> : null;
                        if (sk != null)
                        {
                            string asVal = sk.ContainsKey("antigravityAuthStatus") && sk["antigravityAuthStatus"] != null ? Convert.ToString(sk["antigravityAuthStatus"]).Trim() : "";
                            string jsVal = sk.ContainsKey("jetskiStateSync.agentManagerInitState") && sk["jetskiStateSync.agentManagerInitState"] != null ? Convert.ToString(sk["jetskiStateSync.agentManagerInitState"]).Trim() : "";
                            hasValidStateKeys = (!string.IsNullOrEmpty(asVal) && asVal != "{}") || !string.IsNullOrEmpty(jsVal);
                        }
                    }
                    if (!(hasWinCred ? hasValidWinCred : hasValidStateKeys))
                    {
                        acc.HasSnapshot = false;
                        acc.SnapshotFile = "";
                        acc.CapturedAtMs = 0;
                        try { File.Delete(snapPath); } catch { }
                        pruned++;
                    }
                }
                catch { }
            }
            if (pruned > 0) WriteVaultState(st);
            return pruned;
        }

        // --- Minimal Protobuf Decoder for antigravityUnifiedStateSync.oauthToken ---
        private static ulong ReadVarint(byte[] buf, ref int off)
        {
            ulong val = 0;
            int shift = 0;
            while (off < buf.Length)
            {
                byte b = buf[off++];
                val |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return val;
        }

        private static void DecodeOAuthBundle(string b64, out string accessToken, out string refreshToken, out long expirySec)
        {
            accessToken = "";
            refreshToken = "";
            expirySec = 0;
            if (string.IsNullOrEmpty(b64)) return;
            try
            {
                byte[] outer = Convert.FromBase64String(b64.Trim());
                int off = 0;
                while (off < outer.Length)
                {
                    ulong key = ReadVarint(outer, ref off);
                    int field = (int)(key >> 3);
                    int wire = (int)(key & 7);
                    if (field == 0) break;
                    if (wire == 0) { ReadVarint(outer, ref off); continue; }
                    if (wire != 2) break;
                    int len = (int)ReadVarint(outer, ref off);
                    if (len < 0 || off + len > outer.Length) break;
                    int end = off + len;
                    if (field == 1)
                    {
                        string kName = "";
                        string innerB64 = "";
                        int sub = off;
                        while (sub < end)
                        {
                            ulong sk = ReadVarint(outer, ref sub);
                            int sf = (int)(sk >> 3);
                            int sw = (int)(sk & 7);
                            if (sw == 0) { ReadVarint(outer, ref sub); continue; }
                            if (sw != 2) break;
                            int sl = (int)ReadVarint(outer, ref sub);
                            if (sl < 0 || sub + sl > end) break;
                            if (sf == 1) kName = Encoding.UTF8.GetString(outer, sub, sl);
                            else if (sf == 2)
                            {
                                int w = sub;
                                int wEnd = sub + sl;
                                while (w < wEnd)
                                {
                                    ulong wk = ReadVarint(outer, ref w);
                                    int wf = (int)(wk >> 3);
                                    int ww = (int)(wk & 7);
                                    if (ww != 2) break;
                                    int wl = (int)ReadVarint(outer, ref w);
                                    if (wl < 0 || w + wl > wEnd) break;
                                    if (wf == 1) innerB64 = Encoding.UTF8.GetString(outer, w, wl);
                                    w += wl;
                                }
                            }
                            sub += sl;
                        }
                        if (kName == "oauthTokenInfoSentinelKey" && !string.IsNullOrEmpty(innerB64))
                        {
                            byte[] inner = Convert.FromBase64String(innerB64.Trim());
                            int ioff = 0;
                            while (ioff < inner.Length)
                            {
                                ulong ik = ReadVarint(inner, ref ioff);
                                int ifield = (int)(ik >> 3);
                                int iwire = (int)(ik & 7);
                                if (ifield == 0) break;
                                if (iwire == 0) { ReadVarint(inner, ref ioff); continue; }
                                if (iwire != 2) break;
                                int ilen = (int)ReadVarint(inner, ref ioff);
                                if (ilen < 0 || ioff + ilen > inner.Length) break;
                                if (ifield == 1) accessToken = Encoding.UTF8.GetString(inner, ioff, ilen);
                                else if (ifield == 3) refreshToken = Encoding.UTF8.GetString(inner, ioff, ilen);
                                else if (ifield == 4)
                                {
                                    int toff = ioff;
                                    int tend = ioff + ilen;
                                    while (toff < tend)
                                    {
                                        ulong tk = ReadVarint(inner, ref toff);
                                        int tf = (int)(tk >> 3);
                                        int tw = (int)(tk & 7);
                                        if (tw == 0)
                                        {
                                            ulong tv = ReadVarint(inner, ref toff);
                                            if (tf == 1) expirySec = (long)tv;
                                        }
                                        else break;
                                    }
                                }
                                ioff += ilen;
                            }
                        }
                    }
                    off = end;
                }
            }
            catch { }
        }

        private sealed class CachedOAuthAccessToken
        {
            public string AccessToken = "";
            public long ExpirySec = 0;
        }

        private sealed class OAuthClientPair
        {
            public string ClientId = "";
            public string ClientSecret = "";
            public OAuthClientPair(string cid, string csec) { ClientId = cid; ClientSecret = csec; }
        }

        private const string AidevQuotaUserAgent = "antigravity/2.39.0 (aidev_client; os_type=windows; arch=amd64; cl=1003475615)";
        private static readonly ConcurrentDictionary<string, CachedOAuthAccessToken> OAuthTokenCache = new ConcurrentDictionary<string, CachedOAuthAccessToken>(StringComparer.OrdinalIgnoreCase);
        private static readonly object OAuthDiscoverLock = new object();
        private static List<OAuthClientPair> _discoveredPairsCache = null;

        private static long ParseIsoResetMs(object rawVal)
        {
            if (rawVal == null) return 0;
            try
            {
                DateTime dt;
                if (DateTime.TryParse(Convert.ToString(rawVal), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                {
                    DateTime epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                    return (long)(dt.ToUniversalTime() - epoch).TotalMilliseconds;
                }
            }
            catch { }
            return 0;
        }

        private static string ResolveQuotaHttpUserAgent()
        {
            return AidevQuotaUserAgent;
        }

        private static List<string> GetAntigravityBinaryCandidates()
        {
            List<string> files = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> addFile = delegate(string p)
            {
                if (string.IsNullOrEmpty(p)) return;
                try
                {
                    string full = Path.GetFullPath(p);
                    if (seen.Add(full) && File.Exists(full)) files.Add(full);
                }
                catch { }
            };

            string envBin = Environment.GetEnvironmentVariable("AGY_PET_ANTIGRAVITY_EXE");
            if (!string.IsNullOrEmpty(envBin))
            {
                addFile(envBin);
                string envDir = Path.GetDirectoryName(envBin);
                if (!string.IsNullOrEmpty(envDir))
                {
                    addFile(Path.Combine(envDir, "resources", "bin", "language_server.exe"));
                    addFile(Path.Combine(envDir, "resources", "app.asar"));
                }
            }

            try
            {
                Process[] procs = Process.GetProcessesByName("Antigravity");
                for (int i = 0; i < procs.Length; i++)
                {
                    try
                    {
                        string exe = procs[i].MainModule != null ? procs[i].MainModule.FileName : "";
                        if (!string.IsNullOrEmpty(exe))
                        {
                            string baseDir = Path.GetDirectoryName(exe);
                            if (!string.IsNullOrEmpty(baseDir))
                            {
                                addFile(Path.Combine(baseDir, "resources", "bin", "language_server.exe"));
                                addFile(Path.Combine(baseDir, "resources", "app.asar"));
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { procs[i].Dispose(); } catch { }
                    }
                }
            }
            catch { }

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localApp))
            {
                addFile(Path.Combine(localApp, "Programs", "antigravity", "resources", "bin", "language_server.exe"));
                addFile(Path.Combine(localApp, "Programs", "Antigravity", "resources", "bin", "language_server.exe"));
                addFile(Path.Combine(localApp, "Programs", "antigravity", "resources", "app.asar"));
                addFile(Path.Combine(localApp, "Cockpit Tools", "cockpit-tools.exe"));
            }
            return files;
        }

        private static List<OAuthClientPair> ScanOAuthPairsFromFile(string filePath)
        {
            List<string> cids = new List<string>();
            List<string> secs = new List<string>();
            HashSet<string> cidSeen = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> secSeen = new HashSet<string>(StringComparer.Ordinal);
            Regex cidRx = new Regex(@"\d{6,20}-[a-z0-9]{10,64}\.apps\.googleusercontent\.com", RegexOptions.Compiled);
            Regex secRx = new Regex(@"GOCSPX-[A-Za-z0-9_-]{28}", RegexOptions.Compiled);

            try
            {
                const int chunkSize = 4 * 1024 * 1024;
                const int overlap = 512;
                byte[] buf = new byte[chunkSize + overlap];
                Encoding latin1 = Encoding.GetEncoding(28591);
                using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    int carry = 0;
                    while (true)
                    {
                        int read = fs.Read(buf, carry, chunkSize);
                        if (read <= 0) break;
                        int total = carry + read;
                        string text = latin1.GetString(buf, 0, total);
                        MatchCollection mc = cidRx.Matches(text);
                        for (int i = 0; i < mc.Count; i++)
                        {
                            string v = mc[i].Value;
                            if (cidSeen.Add(v)) cids.Add(v);
                        }
                        MatchCollection ms = secRx.Matches(text);
                        for (int i = 0; i < ms.Count; i++)
                        {
                            string v = ms[i].Value;
                            if (secSeen.Add(v)) secs.Add(v);
                        }
                        if (read < chunkSize) break;
                        carry = Math.Min(overlap, total);
                        Buffer.BlockCopy(buf, total - carry, buf, 0, carry);
                    }
                }
            }
            catch { }

            cids.Sort(delegate(string a, string b)
            {
                bool aPref = a.StartsWith("107100606059", StringComparison.Ordinal);
                bool bPref = b.StartsWith("107100606059", StringComparison.Ordinal);
                if (aPref == bPref) return 0;
                return aPref ? -1 : 1;
            });

            List<OAuthClientPair> pairs = new List<OAuthClientPair>();
            for (int i = 0; i < cids.Count; i++)
            {
                for (int j = 0; j < secs.Count; j++)
                {
                    pairs.Add(new OAuthClientPair(cids[i], secs[j]));
                }
            }
            return pairs;
        }

        private static List<OAuthClientPair> ResolveOAuthCandidatePairs(AccountVaultState st, bool forceRescan)
        {
            List<OAuthClientPair> list = new List<OAuthClientPair>();
            if (!forceRescan)
            {
                string cid = (st != null && !string.IsNullOrEmpty(st.OAuthClientId)) ? st.OAuthClientId.Trim() : (Environment.GetEnvironmentVariable("AGY_PET_OAUTH_CLIENT_ID") ?? "").Trim();
                string csec = (st != null && !string.IsNullOrEmpty(st.OAuthClientSecret)) ? st.OAuthClientSecret.Trim() : (Environment.GetEnvironmentVariable("AGY_PET_OAUTH_CLIENT_SECRET") ?? "").Trim();
                if (!string.IsNullOrEmpty(cid) && !string.IsNullOrEmpty(csec))
                {
                    list.Add(new OAuthClientPair(cid, csec));
                    return list;
                }
            }

            lock (OAuthDiscoverLock)
            {
                if (!forceRescan && _discoveredPairsCache != null && _discoveredPairsCache.Count > 0)
                {
                    return new List<OAuthClientPair>(_discoveredPairsCache);
                }
                List<OAuthClientPair> found = new List<OAuthClientPair>();
                HashSet<string> dedup = new HashSet<string>(StringComparer.Ordinal);
                List<string> candidates = GetAntigravityBinaryCandidates();
                for (int i = 0; i < candidates.Count; i++)
                {
                    List<OAuthClientPair> pList = ScanOAuthPairsFromFile(candidates[i]);
                    for (int j = 0; j < pList.Count; j++)
                    {
                        string key = pList[j].ClientId + "|" + pList[j].ClientSecret;
                        if (dedup.Add(key)) found.Add(pList[j]);
                    }
                    if (found.Count > 0) break;
                }
                if (found.Count > 0) _discoveredPairsCache = found;
                return new List<OAuthClientPair>(found);
            }
        }

        private static async Task<CachedOAuthAccessToken> ExchangeRefreshTokenAsync(string refreshToken, string cid, string csec, long nowSec)
        {
            try
            {
                FormUrlEncodedContent form = new FormUrlEncodedContent(new KeyValuePair<string, string>[]
                {
                    new KeyValuePair<string, string>("client_id", cid),
                    new KeyValuePair<string, string>("client_secret", csec),
                    new KeyValuePair<string, string>("refresh_token", refreshToken),
                    new KeyValuePair<string, string>("grant_type", "refresh_token")
                });
                HttpResponseMessage tokRes = await SharedHttp.PostAsync("https://oauth2.googleapis.com/token", form).ConfigureAwait(false);
                string tokJson = await tokRes.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (tokRes.IsSuccessStatusCode)
                {
                    Dictionary<string, object> tokObj = MiniJson.ParseObject(tokJson);
                    if (tokObj.ContainsKey("access_token") && tokObj["access_token"] != null)
                    {
                        string tok = Convert.ToString(tokObj["access_token"]).Trim();
                        long expIn = tokObj.ContainsKey("expires_in") ? ToLong(tokObj["expires_in"], 3599) : 3599;
                        if (!string.IsNullOrEmpty(tok))
                        {
                            CachedOAuthAccessToken res = new CachedOAuthAccessToken();
                            res.AccessToken = tok;
                            res.ExpirySec = nowSec + Math.Max(300L, expIn);
                            return res;
                        }
                    }
                }
                else if (tokJson.IndexOf("invalid_client", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    tokJson.IndexOf("unauthorized_client", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return new CachedOAuthAccessToken { AccessToken = "__INVALID_CLIENT__" };
                }
            }
            catch { }
            return null;
        }

        private static bool ParseQuotaSummaryResponse(string body, AccountRecordInfo acc, long nowMs, out AccountQuotaInfo quota)
        {
            quota = null;
            if (string.IsNullOrEmpty(body)) return false;
            Dictionary<string, object> data = MiniJson.ParseObject(body);
            List<object> rawGroups = data.ContainsKey("groups") ? data["groups"] as List<object> : null;
            if (rawGroups == null || rawGroups.Count == 0) return false;

            AccountQuotaInfo q = new AccountQuotaInfo();
            q.UpdatedAtMs = nowMs;
            q.Source = "oauth";

            double? gem5h = null; long gem5hR = 0;
            double? gemW = null; long gemWR = 0;
            double? cl5h = null; long cl5hR = 0;
            double? clW = null; long clWR = 0;

            for (int gi = 0; gi < rawGroups.Count; gi++)
            {
                Dictionary<string, object> gObj = rawGroups[gi] as Dictionary<string, object>;
                if (gObj == null) continue;
                string gName = gObj.ContainsKey("displayName") && gObj["displayName"] != null
                    ? Convert.ToString(gObj["displayName"]).Trim()
                    : (gObj.ContainsKey("name") && gObj["name"] != null ? Convert.ToString(gObj["name"]).Trim() : "");
                List<object> buckets = gObj.ContainsKey("buckets") ? gObj["buckets"] as List<object> : null;
                if (buckets == null || buckets.Count == 0) continue;

                double? b5 = null; long b5R = 0;
                double? bW = null; long bWR = 0;
                for (int bi = 0; bi < buckets.Count; bi++)
                {
                    Dictionary<string, object> bObj = buckets[bi] as Dictionary<string, object>;
                    if (bObj == null) continue;
                    string win = bObj.ContainsKey("window") && bObj["window"] != null ? Convert.ToString(bObj["window"]).Trim().ToLowerInvariant() : "";
                    string bid = bObj.ContainsKey("bucketId") && bObj["bucketId"] != null ? Convert.ToString(bObj["bucketId"]).Trim().ToLowerInvariant() : "";
                    double? rf = bObj.ContainsKey("remainingFraction") ? ToNullableDouble(bObj["remainingFraction"]) : null;
                    if (!rf.HasValue) continue;
                    double pct = Math.Max(0.0, Math.Min(100.0, rf.Value * 100.0));
                    long rMs = ParseIsoResetMs(bObj.ContainsKey("resetTime") ? bObj["resetTime"] : null);

                    if (win == "5h" || bid.IndexOf("5h", StringComparison.Ordinal) >= 0)
                    {
                        b5 = pct;
                        b5R = rMs;
                    }
                    else if (win == "weekly" || bid.IndexOf("weekly", StringComparison.Ordinal) >= 0)
                    {
                        bW = pct;
                        bWR = rMs;
                    }
                }

                if (!b5.HasValue && !bW.HasValue) continue;
                AccountQuotaGroupInfo grp = new AccountQuotaGroupInfo();
                grp.Name = !string.IsNullOrEmpty(gName) ? gName : "Model Group";
                grp.B5hPct = b5;
                grp.B5hResetAtMs = b5R;
                grp.BWeekPct = bW;
                grp.BWeekResetAtMs = bWR;
                grp.EffectivePct = b5.HasValue ? b5.Value : (bW.HasValue ? bW.Value : 0.0);
                q.Groups.Add(grp);

                string gLow = grp.Name.ToLowerInvariant();
                if (gLow.IndexOf("gemini", StringComparison.Ordinal) >= 0)
                {
                    if (b5.HasValue) { gem5h = b5; gem5hR = b5R; }
                    if (bW.HasValue) { gemW = bW; gemWR = bWR; }
                }
                else if (gLow.IndexOf("claude", StringComparison.Ordinal) >= 0 || gLow.IndexOf("gpt", StringComparison.Ordinal) >= 0 || gLow.IndexOf("3p", StringComparison.Ordinal) >= 0)
                {
                    if (b5.HasValue) { cl5h = b5; cl5hR = b5R; }
                    if (bW.HasValue) { clW = bW; clWR = bWR; }
                }
            }

            if (q.Groups.Count == 0) return false;
            double? pri5h = gem5h.HasValue ? gem5h : cl5h;
            long pri5hR = gem5h.HasValue ? gem5hR : cl5hR;
            double? priW = gemW.HasValue ? gemW : clW;
            long priWR = gemW.HasValue ? gemWR : clWR;
            q.FiveHourPct = pri5h.HasValue ? (double?)(Math.Round(pri5h.Value * 10.0) / 10.0) : null;
            q.FiveHourResetAtMs = pri5hR;
            q.WeeklyPct = priW.HasValue ? (double?)(Math.Round(priW.Value * 10.0) / 10.0) : null;
            q.WeeklyResetAtMs = priWR;
            if (acc != null && acc.Quota != null)
            {
                q.AvailableCredits = acc.Quota.AvailableCredits;
            }
            quota = q;
            return true;
        }

        private static bool IsValidWeeklyWindow(long resetAtMs, long nowMs)
        {
            if (resetAtMs <= 0) return true;
            return (resetAtMs - nowMs) > 21600000L;
        }

        public static bool HasCompleteDualPoolQuota(AccountQuotaInfo q, long nowMs)
        {
            if (q == null || q.Groups == null || q.Groups.Count == 0) return false;
            bool hasDualGroup = false;
            for (int i = 0; i < q.Groups.Count; i++)
            {
                AccountQuotaGroupInfo g = q.Groups[i];
                if (g == null) continue;
                if (g.B5hPct.HasValue && g.BWeekPct.HasValue && IsValidWeeklyWindow(g.BWeekResetAtMs, nowMs))
                {
                    hasDualGroup = true;
                    break;
                }
            }
            return hasDualGroup;
        }

        public static bool HasCompleteDualPoolForEmail(AccountVaultState st, string email, long nowMs)
        {
            if (st == null || st.Accounts == null || string.IsNullOrEmpty(email)) return false;
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                AccountRecordInfo acc = st.Accounts[i];
                if (acc != null && string.Equals(acc.Email, email, StringComparison.OrdinalIgnoreCase))
                {
                    return HasCompleteDualPoolQuota(acc.Quota, nowMs);
                }
            }
            return false;
        }

        private static bool HasAnyQuotaStaleOrResetDue(AccountVaultState st, long nowMs, long staleThresholdMs)
        {
            if (st == null || st.Accounts == null) return false;
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                AccountRecordInfo acc = st.Accounts[i];
                if (acc == null || !acc.HasSnapshot || string.IsNullOrEmpty(acc.SnapshotFile)) continue;
                if (acc.Quota == null || acc.Quota.UpdatedAtMs <= 0) return true;
                if (!HasCompleteDualPoolQuota(acc.Quota, nowMs)) return true;
                long updated = acc.Quota.UpdatedAtMs;
                if (staleThresholdMs > 0 && (nowMs - updated) >= staleThresholdMs) return true;
                if (acc.Quota.FiveHourResetAtMs > 0 && nowMs >= acc.Quota.FiveHourResetAtMs && updated < acc.Quota.FiveHourResetAtMs)
                    return true;
                if (acc.Quota.WeeklyResetAtMs > 0 && nowMs >= acc.Quota.WeeklyResetAtMs && updated < acc.Quota.WeeklyResetAtMs)
                    return true;
                if (acc.Quota.Groups != null)
                {
                    for (int gi = 0; gi < acc.Quota.Groups.Count; gi++)
                    {
                        AccountQuotaGroupInfo g = acc.Quota.Groups[gi];
                        if (g == null) continue;
                        if (g.B5hResetAtMs > 0 && nowMs >= g.B5hResetAtMs && updated < g.B5hResetAtMs) return true;
                        if (g.BWeekResetAtMs > 0 && nowMs >= g.BWeekResetAtMs && updated < g.BWeekResetAtMs) return true;
                    }
                }
            }
            return false;
        }

        public static bool ShouldRefreshOnWakeOrMenu(long nowMs)
        {
            AccountVaultState st = ReadVaultState();
            return HasAnyQuotaStaleOrResetDue(st, nowMs, 120000L);
        }

        public static async Task<int> RefreshAllAccountsQuotaAsync()
        {
            QuotaRefreshSummary sum = await RefreshAllAccountsQuotaDetailedAsync(false).ConfigureAwait(false);
            return sum.Refreshed;
        }

        public static async Task<QuotaRefreshSummary> RefreshAllAccountsQuotaDetailedAsync(bool forceAll)
        {
            SyncFromCockpitLocal();
            AccountVaultState st = ReadVaultState();
            string liveEmail;
            string effectiveActive = HasValidLiveCredentialRaw(out liveEmail) && !string.IsNullOrEmpty(liveEmail)
                ? liveEmail.Trim().ToLowerInvariant()
                : (st.ActiveEmail ?? "");
            long nowMs = NowMs();
            long nowSec = nowMs / 1000L;
            QuotaRefreshSummary summary = new QuotaRefreshSummary();
            string vaultDir = GetVaultDir();

            bool hadStoredClient = !string.IsNullOrEmpty(st.OAuthClientId) && !string.IsNullOrEmpty(st.OAuthClientSecret);
            List<OAuthClientPair> clientPairs = ResolveOAuthCandidatePairs(st, false);
            if (!hadStoredClient && clientPairs.Count > 0) summary.UsedOAuthDiscovery = true;

            ConcurrentDictionary<string, AccountQuotaInfo> oauthUpdates = new ConcurrentDictionary<string, AccountQuotaInfo>(StringComparer.OrdinalIgnoreCase);
            string verifiedCid = "";
            string verifiedSec = "";
            object pairWinnerLock = new object();

            List<AccountRecordInfo> targets = new List<AccountRecordInfo>();
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                AccountRecordInfo acc = st.Accounts[i];
                if (acc == null || !acc.HasSnapshot || string.IsNullOrEmpty(acc.SnapshotFile)) continue;
                bool isActive = string.Equals(acc.Email, effectiveActive, StringComparison.OrdinalIgnoreCase);
                long liveWindowMs = forceAll ? 15000L : 60000L;
                bool activeFreshLive = isActive &&
                    acc.Quota != null &&
                    string.Equals(acc.Quota.Source, "live", StringComparison.OrdinalIgnoreCase) &&
                    HasCompleteDualPoolQuota(acc.Quota, nowMs) &&
                    (nowMs - acc.Quota.UpdatedAtMs) < liveWindowMs &&
                    !(acc.Quota.FiveHourResetAtMs > 0 && nowMs >= acc.Quota.FiveHourResetAtMs && acc.Quota.UpdatedAtMs < acc.Quota.FiveHourResetAtMs);
                if (activeFreshLive) continue;
                targets.Add(acc);
            }
            summary.Eligible = targets.Count;
            if (targets.Count == 0) return summary;

            SemaphoreSlim gate = new SemaphoreSlim(4, 4);
            List<Task> tasks = new List<Task>();
            for (int ti = 0; ti < targets.Count; ti++)
            {
                AccountRecordInfo acc = targets[ti];
                tasks.Add(Task.Run(async delegate()
                {
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        string snapPath = Path.Combine(vaultDir, acc.SnapshotFile);
                        if (!File.Exists(snapPath)) return;
                        Dictionary<string, object> snap = MiniJson.ParseObject(File.ReadAllText(snapPath, Encoding.UTF8));
                        Dictionary<string, object> items = snap.ContainsKey("items") ? snap["items"] as Dictionary<string, object> : null;
                        if (items == null) return;

                        string oauthB64 = items.ContainsKey("antigravityUnifiedStateSync.oauthToken")
                            ? Convert.ToString(items["antigravityUnifiedStateSync.oauthToken"]) : "";
                        string accessToken;
                        string refreshToken;
                        long expirySec;
                        DecodeOAuthBundle(oauthB64, out accessToken, out refreshToken, out expirySec);

                        if (string.IsNullOrEmpty(accessToken))
                        {
                            string authRaw = items.ContainsKey("antigravityAuthStatus") ? Convert.ToString(items["antigravityAuthStatus"]) : "";
                            string em, nm, ak;
                            if (TryParseAuthStatus(authRaw, out em, out nm, out ak)) accessToken = ak;
                        }
                        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(refreshToken))
                        {
                            string wb = snap.ContainsKey("winCredBlobB64") && snap["winCredBlobB64"] != null ? Convert.ToString(snap["winCredBlobB64"]) : "";
                            string ce, ca, cr;
                            long cx;
                            if (TryParseWinCredEmailAndTokens(wb, out ce, out ca, out cr, out cx))
                            {
                                if (string.IsNullOrEmpty(accessToken)) accessToken = ca;
                                if (string.IsNullOrEmpty(refreshToken)) refreshToken = cr;
                                if (expirySec <= 0 && cx > 0) expirySec = cx;
                            }
                        }

                        CachedOAuthAccessToken cachedTok;
                        if (!string.IsNullOrEmpty(acc.Email) && OAuthTokenCache.TryGetValue(acc.Email, out cachedTok) &&
                            cachedTok != null && !string.IsNullOrEmpty(cachedTok.AccessToken) && cachedTok.ExpirySec > nowSec + 90)
                        {
                            accessToken = cachedTok.AccessToken;
                            expirySec = cachedTok.ExpirySec;
                        }

                        Func<bool, Task<string>> ensureFreshTokenAsync = async delegate(bool forceRefresh)
                        {
                            if (!forceRefresh && !string.IsNullOrEmpty(accessToken) && !(expirySec > 0 && expirySec <= nowSec + 90))
                            {
                                return accessToken;
                            }
                            if (string.IsNullOrEmpty(refreshToken)) return accessToken;

                            List<OAuthClientPair> pairs = clientPairs;
                            string winC; string winS;
                            lock (pairWinnerLock) { winC = verifiedCid; winS = verifiedSec; }
                            if (!string.IsNullOrEmpty(winC) && !string.IsNullOrEmpty(winS))
                            {
                                pairs = new List<OAuthClientPair>(1);
                                pairs.Add(new OAuthClientPair(winC, winS));
                            }

                            bool sawInvalidClient = false;
                            for (int pi = 0; pi < pairs.Count; pi++)
                            {
                                CachedOAuthAccessToken ex = await ExchangeRefreshTokenAsync(refreshToken, pairs[pi].ClientId, pairs[pi].ClientSecret, nowSec).ConfigureAwait(false);
                                if (ex != null && ex.AccessToken == "__INVALID_CLIENT__")
                                {
                                    sawInvalidClient = true;
                                    continue;
                                }
                                if (ex != null && !string.IsNullOrEmpty(ex.AccessToken))
                                {
                                    accessToken = ex.AccessToken;
                                    expirySec = ex.ExpirySec;
                                    if (!string.IsNullOrEmpty(acc.Email)) OAuthTokenCache[acc.Email] = ex;
                                    lock (pairWinnerLock)
                                    {
                                        if (string.IsNullOrEmpty(verifiedCid))
                                        {
                                            verifiedCid = pairs[pi].ClientId;
                                            verifiedSec = pairs[pi].ClientSecret;
                                        }
                                    }
                                    return accessToken;
                                }
                            }

                            if (sawInvalidClient)
                            {
                                List<OAuthClientPair> rescanned = ResolveOAuthCandidatePairs(st, true);
                                for (int ri = 0; ri < rescanned.Count; ri++)
                                {
                                    CachedOAuthAccessToken ex = await ExchangeRefreshTokenAsync(refreshToken, rescanned[ri].ClientId, rescanned[ri].ClientSecret, nowSec).ConfigureAwait(false);
                                    if (ex != null && ex.AccessToken != "__INVALID_CLIENT__" && !string.IsNullOrEmpty(ex.AccessToken))
                                    {
                                        accessToken = ex.AccessToken;
                                        expirySec = ex.ExpirySec;
                                        if (!string.IsNullOrEmpty(acc.Email)) OAuthTokenCache[acc.Email] = ex;
                                        lock (pairWinnerLock)
                                        {
                                            verifiedCid = rescanned[ri].ClientId;
                                            verifiedSec = rescanned[ri].ClientSecret;
                                        }
                                        return accessToken;
                                    }
                                }
                            }
                            return accessToken;
                        };

                        accessToken = await ensureFreshTokenAsync(false).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(accessToken)) return;

                        string ua = ResolveQuotaHttpUserAgent();
                        long fetchNowMs = NowMs();

                        Func<string, string, Task<HttpResponseMessage>> postV1Async = async delegate(string endpoint, string token)
                        {
                            HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, "https://daily-cloudcode-pa.googleapis.com/v1internal:" + endpoint);
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                            req.Headers.TryAddWithoutValidation("User-Agent", ua);
                            req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                            return await SharedHttp.SendAsync(req).ConfigureAwait(false);
                        };

                        using (HttpResponseMessage rqsRes = await postV1Async("retrieveUserQuotaSummary", accessToken).ConfigureAwait(false))
                        {
                            HttpResponseMessage activeRes = rqsRes;
                            HttpResponseMessage retryRes = null;
                            try
                            {
                                if (activeRes.StatusCode == System.Net.HttpStatusCode.Unauthorized && !string.IsNullOrEmpty(refreshToken))
                                {
                                    CachedOAuthAccessToken removed;
                                    if (!string.IsNullOrEmpty(acc.Email)) OAuthTokenCache.TryRemove(acc.Email, out removed);
                                    string retriedTok = await ensureFreshTokenAsync(true).ConfigureAwait(false);
                                    if (!string.IsNullOrEmpty(retriedTok))
                                    {
                                        retryRes = await postV1Async("retrieveUserQuotaSummary", retriedTok).ConfigureAwait(false);
                                        activeRes = retryRes;
                                    }
                                }
                                if (activeRes.IsSuccessStatusCode)
                                {
                                    string rqsBody = await activeRes.Content.ReadAsStringAsync().ConfigureAwait(false);
                                    AccountQuotaInfo parsedSummary;
                                    if (ParseQuotaSummaryResponse(rqsBody, acc, fetchNowMs, out parsedSummary))
                                    {
                                        oauthUpdates[acc.Email] = parsedSummary;
                                        return;
                                    }
                                }
                            }
                            finally
                            {
                                if (retryRes != null) retryRes.Dispose();
                            }
                        }

                        // 兜底：若 retrieveUserQuotaSummary 未返回分组，降级调用 fetchAvailableModels（同样使用新版 UA）
                        using (HttpResponseMessage res = await postV1Async("fetchAvailableModels", accessToken).ConfigureAwait(false))
                        {
                            if (!res.IsSuccessStatusCode) return;
                            string body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                            Dictionary<string, object> data = MiniJson.ParseObject(body);
                            Dictionary<string, object> models = data.ContainsKey("models") ? data["models"] as Dictionary<string, object> : null;
                            if (models == null || models.Count == 0) return;

                            AccountQuotaInfo q = new AccountQuotaInfo();
                            q.UpdatedAtMs = fetchNowMs;
                            q.Source = "oauth";
                            double? gemMin = null; long gemRst = 0;
                            double? clMin = null; long clRst = 0;
                            double minPct = 100.0;
                            long earliestReset = 0;
                            int matchedModels = 0;
                            foreach (KeyValuePair<string, object> mkv in models)
                            {
                                Dictionary<string, object> mo = mkv.Value as Dictionary<string, object>;
                                if (mo == null) continue;
                                Dictionary<string, object> qi = mo.ContainsKey("quotaInfo") ? mo["quotaInfo"] as Dictionary<string, object> : null;
                                if (qi == null || !qi.ContainsKey("remainingFraction")) continue;
                                double? rf = ToNullableDouble(qi["remainingFraction"]);
                                if (!rf.HasValue) continue;
                                double pct = Math.Max(0.0, Math.Min(100.0, Math.Round(rf.Value * 1000.0) / 10.0));
                                long rMs = ParseIsoResetMs(qi.ContainsKey("resetTime") ? qi["resetTime"] : null);
                                matchedModels++;
                                if (pct < minPct) minPct = pct;
                                if (rMs > 0 && (earliestReset == 0 || rMs < earliestReset)) earliestReset = rMs;
                                string mLabel = (mo.ContainsKey("displayName") && mo["displayName"] != null ? Convert.ToString(mo["displayName"]) : mkv.Key).ToLowerInvariant();
                                string mKeyLow = (mkv.Key ?? "").ToLowerInvariant();
                                if (mLabel.IndexOf("gemini", StringComparison.Ordinal) >= 0 || mKeyLow.IndexOf("gemini", StringComparison.Ordinal) >= 0)
                                {
                                    if (!gemMin.HasValue || pct < gemMin.Value) { gemMin = pct; gemRst = rMs; }
                                }
                                else if (mLabel.IndexOf("claude", StringComparison.Ordinal) >= 0 || mLabel.IndexOf("gpt", StringComparison.Ordinal) >= 0 ||
                                    mKeyLow.IndexOf("claude", StringComparison.Ordinal) >= 0 || mKeyLow.IndexOf("gpt", StringComparison.Ordinal) >= 0)
                                {
                                    if (!clMin.HasValue || pct < clMin.Value) { clMin = pct; clRst = rMs; }
                                }
                            }
                            if (matchedModels > 0)
                            {
                                double? prevGemW = null; long prevGemWR = 0;
                                double? prevClW = null; long prevClWR = 0;
                                if (acc.Quota != null && acc.Quota.Groups != null)
                                {
                                    for (int gi = 0; gi < acc.Quota.Groups.Count; gi++)
                                    {
                                        AccountQuotaGroupInfo og = acc.Quota.Groups[gi];
                                        if (og == null) continue;
                                        string on = (og.Name ?? "").ToLowerInvariant();
                                        if (on.IndexOf("gemini", StringComparison.Ordinal) >= 0) { prevGemW = og.BWeekPct; prevGemWR = og.BWeekResetAtMs; }
                                        else if (on.IndexOf("claude", StringComparison.Ordinal) >= 0 || on.IndexOf("gpt", StringComparison.Ordinal) >= 0) { prevClW = og.BWeekPct; prevClWR = og.BWeekResetAtMs; }
                                    }
                                }
                                if (gemMin.HasValue || prevGemW.HasValue)
                                {
                                    AccountQuotaGroupInfo gg = new AccountQuotaGroupInfo();
                                    gg.Name = "Gemini Models";
                                    gg.B5hPct = gemMin;
                                    gg.B5hResetAtMs = gemRst;
                                    gg.BWeekPct = prevGemW;
                                    gg.BWeekResetAtMs = prevGemWR;
                                    gg.EffectivePct = gemMin.HasValue ? gemMin.Value : (prevGemW.HasValue ? prevGemW.Value : 0);
                                    q.Groups.Add(gg);
                                }
                                if (clMin.HasValue || prevClW.HasValue)
                                {
                                    AccountQuotaGroupInfo cg = new AccountQuotaGroupInfo();
                                    cg.Name = "Claude and GPT models";
                                    cg.B5hPct = clMin;
                                    cg.B5hResetAtMs = clRst;
                                    cg.BWeekPct = prevClW;
                                    cg.BWeekResetAtMs = prevClWR;
                                    cg.EffectivePct = clMin.HasValue ? clMin.Value : (prevClW.HasValue ? prevClW.Value : 0);
                                    q.Groups.Add(cg);
                                }
                                q.FiveHourPct = gemMin.HasValue ? gemMin.Value : (clMin.HasValue ? clMin.Value : minPct);
                                q.FiveHourResetAtMs = gemMin.HasValue ? gemRst : (clMin.HasValue ? clRst : earliestReset);
                                if (acc.Quota != null)
                                {
                                    q.WeeklyPct = acc.Quota.WeeklyPct;
                                    q.WeeklyResetAtMs = acc.Quota.WeeklyResetAtMs;
                                    q.AvailableCredits = acc.Quota.AvailableCredits;
                                }
                                oauthUpdates[acc.Email] = q;
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        gate.Release();
                    }
                }));
            }
            await Task.WhenAll(tasks.ToArray()).ConfigureAwait(false);
            gate.Dispose();

            summary.Refreshed = oauthUpdates.Count;
            summary.Failed = Math.Max(0, summary.Eligible - summary.Refreshed);

            if (oauthUpdates.Count > 0 || !string.IsNullOrEmpty(verifiedCid))
            {
                lock (VaultIoLock)
                {
                    AccountVaultState freshSt = ReadVaultStateUnlocked();
                    long mergeNowMs = NowMs();
                    if (!string.IsNullOrEmpty(verifiedCid) && !string.IsNullOrEmpty(verifiedSec))
                    {
                        freshSt.OAuthClientId = verifiedCid;
                        freshSt.OAuthClientSecret = verifiedSec;
                    }
                    for (int i = 0; i < freshSt.Accounts.Count; i++)
                    {
                        AccountRecordInfo a = freshSt.Accounts[i];
                        AccountQuotaInfo upd;
                        if (a == null || !oauthUpdates.TryGetValue(a.Email, out upd)) continue;
                        // 若刚刚 15s 内前端已回写最新 live 数据则不覆盖；其余场景采纳最新双池实测
                        long protectWindowMs = forceAll ? 15000L : 60000L;
                        if (a.Quota != null && string.Equals(a.Quota.Source, "live", StringComparison.OrdinalIgnoreCase) &&
                            HasCompleteDualPoolQuota(a.Quota, mergeNowMs) &&
                            (mergeNowMs - a.Quota.UpdatedAtMs) < protectWindowMs &&
                            !(a.Quota.FiveHourResetAtMs > 0 && mergeNowMs >= a.Quota.FiveHourResetAtMs && a.Quota.UpdatedAtMs < a.Quota.FiveHourResetAtMs))
                        {
                            continue;
                        }
                        if (a.Quota != null && a.Quota.AvailableCredits.HasValue && !upd.AvailableCredits.HasValue)
                        {
                            upd.AvailableCredits = a.Quota.AvailableCredits;
                        }
                        a.Quota = upd;
                    }
                    WriteVaultStateUnlocked(freshSt);
                }
            }
            return summary;
        }

        public static void ComputeEffectiveQuota(AccountRecordInfo acc, long nowMs, out double? eff5h, out long r5At, out bool r5Reset, out double? effW, out long rWAt, out bool rWReset, out double? effMin)
        {
            double? min5h, prefPct;
            ComputeEffectiveQuota(acc, nowMs, "", out eff5h, out r5At, out r5Reset, out min5h, out effW, out rWAt, out rWReset, out effMin, out prefPct);
        }

        public static void ComputeEffectiveQuota(
            AccountRecordInfo acc,
            long nowMs,
            string preferredGroup,
            out double? eff5h,
            out long r5At,
            out bool r5Reset,
            out double? min5h,
            out double? effW,
            out long rWAt,
            out bool rWReset,
            out double? effMin,
            out double? preferredPct)
        {
            eff5h = null; r5At = 0; r5Reset = false; min5h = null;
            effW = null; rWAt = 0; rWReset = false;
            effMin = null; preferredPct = null;
            if (acc == null || acc.Quota == null) return;

            r5At = acc.Quota.FiveHourResetAtMs;
            r5Reset = r5At > 0 && nowMs >= r5At;
            eff5h = r5Reset ? 100.0 : acc.Quota.FiveHourPct;
            if (r5Reset) r5At = 0;

            rWAt = acc.Quota.WeeklyResetAtMs;
            rWReset = rWAt > 0 && nowMs >= rWAt;
            effW = rWReset ? 100.0 : acc.Quota.WeeklyPct;
            if (rWReset) rWAt = 0;

            min5h = eff5h;
            string want = (preferredGroup ?? "").Trim().ToLowerInvariant();
            bool wantGemini = want.IndexOf("gemini", StringComparison.Ordinal) >= 0;
            bool wantClaude = want.IndexOf("claude", StringComparison.Ordinal) >= 0 || want.IndexOf("gpt", StringComparison.Ordinal) >= 0 || want.IndexOf("3p", StringComparison.Ordinal) >= 0;
            if (acc.Quota.Groups != null)
            {
                for (int i = 0; i < acc.Quota.Groups.Count; i++)
                {
                    AccountQuotaGroupInfo g = acc.Quota.Groups[i];
                    if (g == null || !g.B5hPct.HasValue) continue;
                    string gn = (g.Name ?? "").ToLowerInvariant();
                    if (gn.IndexOf("weekly", StringComparison.Ordinal) >= 0) continue;
                    long grAt = g.B5hResetAtMs;
                    double gEff = (grAt > 0 && nowMs >= grAt) ? 100.0 : g.B5hPct.Value;
                    if (!min5h.HasValue || gEff < min5h.Value) min5h = gEff;
                    if (!string.IsNullOrEmpty(want))
                    {
                        if ((wantGemini && gn.IndexOf("gemini", StringComparison.Ordinal) >= 0) ||
                            (wantClaude && (gn.IndexOf("claude", StringComparison.Ordinal) >= 0 || gn.IndexOf("gpt", StringComparison.Ordinal) >= 0)))
                        {
                            preferredPct = preferredPct.HasValue ? Math.Min(preferredPct.Value, gEff) : gEff;
                        }
                    }
                }
            }

            if (eff5h.HasValue && effW.HasValue) effMin = Math.Min(eff5h.Value, effW.Value);
            else if (eff5h.HasValue) effMin = eff5h.Value;
            else if (effW.HasValue) effMin = effW.Value;
        }

        public static string FormatResetCountdown(long resetAtMs, long nowMs)
        {
            if (resetAtMs <= 0) return "";
            long diffSec = (resetAtMs - nowMs) / 1000L;
            if (diffSec <= 0) return "已重置";
            long days = diffSec / 86400L;
            long hours = (diffSec % 86400L) / 3600L;
            long mins = Math.Max(1L, (diffSec % 3600L) / 60L);
            if (days > 0) return string.Format(CultureInfo.InvariantCulture, "{0}天{1}时后", days, hours);
            if (hours > 0) return string.Format(CultureInfo.InvariantCulture, "{0}时{1}分后", hours, mins);
            return string.Format(CultureInfo.InvariantCulture, "{0}分后", mins);
        }

        public static string ResolveTierBadge(AccountRecordInfo acc)
        {
            if (acc == null) return "";
            string raw = ((acc.PlanName ?? "") + " " + (acc.TierName ?? "")).Trim().ToLowerInvariant();
            if (raw.IndexOf("ultra", StringComparison.Ordinal) >= 0) return "ULTRA";
            if (raw.IndexOf("pro", StringComparison.Ordinal) >= 0) return "PRO";
            if (raw.IndexOf("team", StringComparison.Ordinal) >= 0 || raw.IndexOf("enterprise", StringComparison.Ordinal) >= 0 || raw.IndexOf("business", StringComparison.Ordinal) >= 0) return "TEAM";
            if (raw.IndexOf("free", StringComparison.Ordinal) >= 0 || raw.IndexOf("standard", StringComparison.Ordinal) >= 0 || raw.IndexOf("basic", StringComparison.Ordinal) >= 0) return "FREE";
            string fallback = !string.IsNullOrEmpty(acc.PlanName) ? acc.PlanName.Trim() : (acc.TierName ?? "").Trim();
            if (string.IsNullOrEmpty(fallback)) return acc.Quota != null ? "FREE" : "";
            return fallback.Length > 8 ? fallback.Substring(0, 8).ToUpperInvariant() : fallback.ToUpperInvariant();
        }

        public static string FormatAccountMenuLabel(AccountRecordInfo acc, string activeEmail, long nowMs)
        {
            string email = acc != null ? (acc.Email ?? "") : "";
            bool isActive = string.Equals(email, activeEmail ?? "", StringComparison.OrdinalIgnoreCase);
            string prefix = isActive ? "✓ " : (acc != null && acc.HasSnapshot ? "○ " : "◌ ");
            string tier = ResolveTierBadge(acc);
            string tierTag = !string.IsNullOrEmpty(tier) ? " [" + tier + "]" : "";

            double? eff5h, min5h, effW, effMin, prefPct;
            long r5At, rWAt;
            bool r5Reset, rWReset;
            ComputeEffectiveQuota(acc, nowMs, "", out eff5h, out r5At, out r5Reset, out min5h, out effW, out rWAt, out rWReset, out effMin, out prefPct);

            List<string> parts = new List<string>();
            if (eff5h.HasValue)
            {
                string r5Str = r5Reset ? "已重置" : FormatResetCountdown(r5At, nowMs);
                parts.Add(string.Format(CultureInfo.InvariantCulture, "5h {0}%{1}", Math.Round(eff5h.Value), string.IsNullOrEmpty(r5Str) ? "" : "(" + r5Str + ")"));
            }
            if (effW.HasValue)
            {
                string rwStr = rWReset ? "已重置" : FormatResetCountdown(rWAt, nowMs);
                parts.Add(string.Format(CultureInfo.InvariantCulture, "周 {0}%{1}", Math.Round(effW.Value), string.IsNullOrEmpty(rwStr) ? "" : "(" + rwStr + ")"));
            }
            string snapHint = (acc != null && !acc.HasSnapshot) ? " · 点此登录录入" : "";
            string quotaStr = parts.Count > 0 ? " · " + string.Join(" · ", parts.ToArray()) : " · 暂无额度数据";
            return prefix + email + tierTag + quotaStr + snapHint;
        }

        public static string FormatQuotaAge(long updatedAtMs, long nowMs)
        {
            if (updatedAtMs <= 0) return "";
            long diffSec = (nowMs - updatedAtMs) / 1000L;
            if (diffSec < 60L) return "刚刚";
            long mins = diffSec / 60L;
            if (mins < 60L) return string.Format(CultureInfo.InvariantCulture, "{0}分前", mins);
            long hours = mins / 60L;
            if (hours < 24L) return string.Format(CultureInfo.InvariantCulture, "{0}时前", hours);
            long days = hours / 24L;
            return string.Format(CultureInfo.InvariantCulture, "{0}天前", days);
        }

        public static string FormatQuotaSourceLabel(string source)
        {
            string s = (source ?? "").Trim().ToLowerInvariant();
            if (s == "live") return "实测";
            if (s == "oauth") return "联网";
            if (s == "cockpit") return "Cockpit";
            return "缓存";
        }

        public static void ExtractDualPoolQuota(
            AccountRecordInfo acc,
            long nowMs,
            out double? gem5h,
            out long gem5hR,
            out bool gem5hRst,
            out double? gemW,
            out long gemWR,
            out bool gemWRst,
            out double? cl5h,
            out long cl5hR,
            out bool cl5hRst,
            out double? clW,
            out long clWR,
            out bool clWRst)
        {
            gem5h = null; gem5hR = 0; gem5hRst = false;
            gemW = null; gemWR = 0; gemWRst = false;
            cl5h = null; cl5hR = 0; cl5hRst = false;
            clW = null; clWR = 0; clWRst = false;
            if (acc == null || acc.Quota == null) return;

            AccountQuotaGroupInfo gemG = null;
            AccountQuotaGroupInfo clG = null;
            if (acc.Quota.Groups != null)
            {
                for (int i = 0; i < acc.Quota.Groups.Count; i++)
                {
                    AccountQuotaGroupInfo g = acc.Quota.Groups[i];
                    if (g == null) continue;
                    string gn = (g.Name ?? "").ToLowerInvariant();
                    if (gemG == null && gn.IndexOf("gemini", StringComparison.Ordinal) >= 0 && gn.IndexOf("weekly", StringComparison.Ordinal) < 0)
                        gemG = g;
                    else if (clG == null && (gn.IndexOf("claude", StringComparison.Ordinal) >= 0 || gn.IndexOf("gpt", StringComparison.Ordinal) >= 0 || gn.IndexOf("3p", StringComparison.Ordinal) >= 0))
                        clG = g;
                }
            }

            if (gemG != null)
            {
                gem5hR = gemG.B5hResetAtMs;
                gem5hRst = gem5hR > 0 && nowMs >= gem5hR;
                gem5h = gem5hRst ? (double?)100.0 : gemG.B5hPct;
                if (gem5hRst) gem5hR = 0;

                gemWR = gemG.BWeekResetAtMs;
                gemWRst = gemWR > 0 && nowMs >= gemWR;
                gemW = gemWRst ? (double?)100.0 : gemG.BWeekPct;
                if (gemWRst) gemWR = 0;
            }
            else
            {
                gem5hR = acc.Quota.FiveHourResetAtMs;
                gem5hRst = gem5hR > 0 && nowMs >= gem5hR;
                gem5h = gem5hRst ? (double?)100.0 : acc.Quota.FiveHourPct;
                if (gem5hRst) gem5hR = 0;

                gemWR = acc.Quota.WeeklyResetAtMs;
                gemWRst = gemWR > 0 && nowMs >= gemWR;
                gemW = gemWRst ? (double?)100.0 : acc.Quota.WeeklyPct;
                if (gemWRst) gemWR = 0;
            }

            if (clG != null)
            {
                cl5hR = clG.B5hResetAtMs;
                cl5hRst = cl5hR > 0 && nowMs >= cl5hR;
                cl5h = cl5hRst ? (double?)100.0 : clG.B5hPct;
                if (cl5hRst) cl5hR = 0;

                clWR = clG.BWeekResetAtMs;
                clWRst = clWR > 0 && nowMs >= clWR;
                clW = clWRst ? (double?)100.0 : clG.BWeekPct;
                if (clWRst) clWR = 0;
            }
        }

        public static string BuildActiveQuotaBubbleSummary(AccountRecordInfo acc, long nowMs, out int usedPct)
        {
            usedPct = -1;
            if (acc == null || acc.Quota == null) return "";
            double? g5, gW, c5, cW;
            long g5R, gWR, c5R, cWR;
            bool g5Rst, gWRst, c5Rst, cWRst;
            ExtractDualPoolQuota(acc, nowMs, out g5, out g5R, out g5Rst, out gW, out gWR, out gWRst, out c5, out c5R, out c5Rst, out cW, out cWR, out cWRst);

            StringBuilder sb = new StringBuilder();
            string tier = ResolveTierBadge(acc);
            sb.Append("【额度总览");
            if (!string.IsNullOrEmpty(tier)) sb.Append(" · ").Append(tier);
            sb.Append("】");

            double minEff = 100.0;
            bool hasAny = false;
            if (g5.HasValue || gW.HasValue)
            {
                sb.Append('\n').Append("Gemini：");
                if (g5.HasValue)
                {
                    string r5 = g5Rst ? "已重置" : FormatResetCountdown(g5R, nowMs);
                    sb.Append(string.Format(CultureInfo.InvariantCulture, "5h {0}%{1}", Math.Round(g5.Value), string.IsNullOrEmpty(r5) ? "" : "(" + r5 + ")"));
                    if (g5.Value < minEff) minEff = g5.Value;
                    hasAny = true;
                }
                if (gW.HasValue)
                {
                    if (g5.HasValue) sb.Append(" · ");
                    string rw = gWRst ? "已重置" : FormatResetCountdown(gWR, nowMs);
                    sb.Append(string.Format(CultureInfo.InvariantCulture, "周 {0}%{1}", Math.Round(gW.Value), string.IsNullOrEmpty(rw) ? "" : "(" + rw + ")"));
                    if (gW.Value < minEff) minEff = gW.Value;
                    hasAny = true;
                }
            }
            if (c5.HasValue || cW.HasValue)
            {
                sb.Append('\n').Append("Claude/GPT：");
                if (c5.HasValue)
                {
                    string r5 = c5Rst ? "已重置" : FormatResetCountdown(c5R, nowMs);
                    sb.Append(string.Format(CultureInfo.InvariantCulture, "5h {0}%{1}", Math.Round(c5.Value), string.IsNullOrEmpty(r5) ? "" : "(" + r5 + ")"));
                    if (c5.Value < minEff) minEff = c5.Value;
                    hasAny = true;
                }
                if (cW.HasValue)
                {
                    if (c5.HasValue) sb.Append(" · ");
                    string rw = cWRst ? "已重置" : FormatResetCountdown(cWR, nowMs);
                    sb.Append(string.Format(CultureInfo.InvariantCulture, "周 {0}%{1}", Math.Round(cW.Value), string.IsNullOrEmpty(rw) ? "" : "(" + rw + ")"));
                    if (cW.Value < minEff) minEff = cW.Value;
                    hasAny = true;
                }
            }
            if (acc.Quota.AvailableCredits.HasValue && acc.Quota.AvailableCredits.Value > 0)
            {
                sb.Append('\n').Append(string.Format(CultureInfo.InvariantCulture, "AI Credits：{0:N0}", Math.Round(acc.Quota.AvailableCredits.Value)));
            }
            string age = FormatQuotaAge(acc.Quota.UpdatedAtMs, nowMs);
            if (!string.IsNullOrEmpty(age))
            {
                sb.Append('\n').Append("更新：").Append(FormatQuotaSourceLabel(acc.Quota.Source)).Append(" · ").Append(age);
            }
            if (hasAny)
            {
                usedPct = Math.Max(0, Math.Min(100, (int)Math.Round(100.0 - minEff)));
            }
            return sb.ToString();
        }

        public static string BuildAccountTooltip(AccountRecordInfo acc, long nowMs)
        {
            if (acc == null) return "";
            StringBuilder sb = new StringBuilder();
            sb.Append(acc.HasSnapshot ? "点击立即切换至此账号（关闭并重启 Antigravity）" : "尚未录入本地快照，点击将引导登录此账号并自动永久记住");
            if (acc.Quota != null)
            {
                double? g5, gW, c5, cW;
                long g5R, gWR, c5R, cWR;
                bool g5Rst, gWRst, c5Rst, cWRst;
                ExtractDualPoolQuota(acc, nowMs, out g5, out g5R, out g5Rst, out gW, out gWR, out gWRst, out c5, out c5R, out c5Rst, out cW, out cWR, out cWRst);
                sb.AppendLine();
                if (g5.HasValue || gW.HasValue)
                {
                    string s5 = g5.HasValue ? string.Format(CultureInfo.InvariantCulture, "5h {0}%{1}", Math.Round(g5.Value), (g5Rst ? "(已重置)" : (g5R > 0 ? "(" + FormatResetCountdown(g5R, nowMs) + ")" : ""))) : "";
                    string sw = gW.HasValue ? string.Format(CultureInfo.InvariantCulture, "周 {0}%{1}", Math.Round(gW.Value), (gWRst ? "(已重置)" : (gWR > 0 ? "(" + FormatResetCountdown(gWR, nowMs) + ")" : ""))) : "";
                    sb.AppendLine("• Gemini: " + s5 + (!string.IsNullOrEmpty(s5) && !string.IsNullOrEmpty(sw) ? " · " : "") + sw);
                }
                if (c5.HasValue || cW.HasValue)
                {
                    string s5 = c5.HasValue ? string.Format(CultureInfo.InvariantCulture, "5h {0}%{1}", Math.Round(c5.Value), (c5Rst ? "(已重置)" : (c5R > 0 ? "(" + FormatResetCountdown(c5R, nowMs) + ")" : ""))) : "";
                    string sw = cW.HasValue ? string.Format(CultureInfo.InvariantCulture, "周 {0}%{1}", Math.Round(cW.Value), (cWRst ? "(已重置)" : (cWR > 0 ? "(" + FormatResetCountdown(cWR, nowMs) + ")" : ""))) : "";
                    sb.AppendLine("• Claude/GPT: " + s5 + (!string.IsNullOrEmpty(s5) && !string.IsNullOrEmpty(sw) ? " · " : "") + sw);
                }
                if (acc.Quota.AvailableCredits.HasValue && acc.Quota.AvailableCredits.Value > 0)
                {
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "• AI Credits: {0:N0}", Math.Round(acc.Quota.AvailableCredits.Value)));
                }
                string age = FormatQuotaAge(acc.Quota.UpdatedAtMs, nowMs);
                if (!string.IsNullOrEmpty(age))
                {
                    sb.AppendLine("• 更新: " + FormatQuotaSourceLabel(acc.Quota.Source) + " · " + age);
                }
            }
            return sb.ToString().TrimEnd();
        }

        public static AccountRecordInfo PickBestFallbackAccount(AccountVaultState st, long nowMs)
        {
            return PickBestFallbackAccount(st, nowMs, "");
        }

        public static AccountRecordInfo PickBestFallbackAccount(AccountVaultState st, long nowMs, string activeGroup)
        {
            if (st == null || st.Accounts == null) return null;
            string active = (st.ActiveEmail ?? "").Trim().ToLowerInvariant();
            double threshold = Math.Max(0, st.AutoSwitchThresholdPct);
            double minTargetFloor = Math.Max(threshold + 5.0, 10.0);
            AccountRecordInfo best = null;
            bool bestPriority = false;
            double bestScore = -1.0;
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                AccountRecordInfo acc = st.Accounts[i];
                if (acc == null || !acc.HasSnapshot || string.IsNullOrEmpty(acc.SnapshotFile) || acc.Quota == null) continue;
                if (string.Equals(acc.Email, active, StringComparison.OrdinalIgnoreCase)) continue;

                double? eff5h, min5h, effW, effMin, prefPct;
                long r5At, rWAt;
                bool r5Reset, rWReset;
                ComputeEffectiveQuota(acc, nowMs, activeGroup, out eff5h, out r5At, out r5Reset, out min5h, out effW, out rWAt, out rWReset, out effMin, out prefPct);
                if (!eff5h.HasValue) continue;
                if (effW.HasValue && effW.Value < minTargetFloor) continue;

                double score = prefPct.HasValue
                    ? Math.Min(prefPct.Value, effW.HasValue ? effW.Value : 100.0)
                    : (effMin.HasValue ? effMin.Value : eff5h.Value);
                if (score < minTargetFloor) continue;
                if (string.IsNullOrEmpty(activeGroup) && min5h.HasValue && min5h.Value <= threshold) continue;

                bool effPrio = acc.Priority && score >= Math.Max(minTargetFloor, 20.0);
                bool isBetter = best == null
                    || (effPrio && !bestPriority)
                    || (effPrio == bestPriority && (score > bestScore || (Math.Abs(score - bestScore) < 0.01 && acc.LastUsedAtMs < best.LastUsedAtMs)));
                if (isBetter)
                {
                    best = acc;
                    bestPriority = effPrio;
                    bestScore = score;
                }
            }
            return best;
        }

        // 挑选 5h 额度已恢复可用的优先账号（若当前已在用有额度的优先账号，则返回 null，避免多优先号之间横跳）
        public static AccountRecordInfo PickRecoveredPriorityAccount(AccountVaultState st, long nowMs, double minRecoveredPct)
        {
            if (st == null || st.Accounts == null || !st.AutoSwitchEnabled || !st.PriorityReturnEnabled) return null;
            string active = (st.ActiveEmail ?? "").Trim().ToLowerInvariant();
            double threshold = Math.Max(0, st.AutoSwitchThresholdPct);
            double recoverFloor = Math.Max(minRecoveredPct, threshold + 10.0);
            double minWeeklyFloor = Math.Max(threshold + 10.0, 15.0);

            for (int i = 0; i < st.Accounts.Count; i++)
            {
                AccountRecordInfo cur = st.Accounts[i];
                if (cur == null || !string.Equals(cur.Email, active, StringComparison.OrdinalIgnoreCase)) continue;
                if (cur.Priority)
                {
                    double? c5, cm5, cw, cmin, cp;
                    long cr5, crw;
                    bool cr5r, crwr;
                    ComputeEffectiveQuota(cur, nowMs, "", out c5, out cr5, out cr5r, out cm5, out cw, out crw, out crwr, out cmin, out cp);
                    if (!c5.HasValue || c5.Value > threshold) return null;
                }
                break;
            }

            AccountRecordInfo best = null;
            double best5h = -1.0;
            double bestW = -1.0;
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                AccountRecordInfo acc = st.Accounts[i];
                if (acc == null || !acc.Priority || !acc.HasSnapshot || string.IsNullOrEmpty(acc.SnapshotFile) || acc.Quota == null) continue;
                if (string.Equals(acc.Email, active, StringComparison.OrdinalIgnoreCase)) continue;

                double? eff5h, min5h, effW, effMin, prefPct;
                long r5At, rWAt;
                bool r5Reset, rWReset;
                ComputeEffectiveQuota(acc, nowMs, "", out eff5h, out r5At, out r5Reset, out min5h, out effW, out rWAt, out rWReset, out effMin, out prefPct);
                if (!eff5h.HasValue) continue;
                if (eff5h.Value < recoverFloor && !r5Reset) continue;
                if (eff5h.Value <= threshold) continue;
                if (!effW.HasValue || effW.Value < minWeeklyFloor) continue;
                if (min5h.HasValue && min5h.Value <= threshold) continue;

                double wScore = effW.Value;
                if (best == null || eff5h.Value > best5h || (Math.Abs(eff5h.Value - best5h) < 0.01 && (wScore > bestW || (Math.Abs(wScore - bestW) < 0.01 && acc.LastUsedAtMs < best.LastUsedAtMs))))
                {
                    best = acc;
                    best5h = eff5h.Value;
                    bestW = wScore;
                }
            }
            return best;
        }

        public static Dictionary<string, object> BuildUiSnapshotPayload(long nowMs)
        {
            AccountVaultState st = ReadVaultState();
            string liveEmail;
            string effectiveActive = HasValidLiveCredential(out liveEmail) && !string.IsNullOrEmpty(liveEmail)
                ? liveEmail.Trim().ToLowerInvariant()
                : (st.ActiveEmail ?? "");
            Dictionary<string, object> root = new Dictionary<string, object>(StringComparer.Ordinal);
            root["activeEmail"] = effectiveActive;
            root["autoSwitchEnabled"] = st.AutoSwitchEnabled;
            root["priorityReturnEnabled"] = st.PriorityReturnEnabled;
            root["autoResumeEnabled"] = st.AutoResumeEnabled;
            root["autoSwitchThresholdPct"] = st.AutoSwitchThresholdPct;
            root["autoSwitchCooldownSec"] = st.AutoSwitchCooldownSec;
            root["lastSwitchAtMs"] = st.LastSwitchAtMs;
            List<object> list = new List<object>();
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                AccountRecordInfo acc = st.Accounts[i];
                double? eff5h, min5h, effW, effMin, prefPct;
                long r5At, rWAt;
                bool r5Reset, rWReset;
                ComputeEffectiveQuota(acc, nowMs, "", out eff5h, out r5At, out r5Reset, out min5h, out effW, out rWAt, out rWReset, out effMin, out prefPct);

                double? g5, gW, c5, cW;
                long g5R, gWR, c5R, cWR;
                bool g5Rst, gWRst, c5Rst, cWRst;
                ExtractDualPoolQuota(acc, nowMs, out g5, out g5R, out g5Rst, out gW, out gWR, out gWRst, out c5, out c5R, out c5Rst, out cW, out cWR, out cWRst);

                Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
                item["id"] = acc.Id;
                item["email"] = acc.Email;
                item["name"] = acc.Name;
                item["planName"] = acc.PlanName;
                item["tierName"] = acc.TierName;
                item["tierBadge"] = ResolveTierBadge(acc);
                item["hasSnapshot"] = acc.HasSnapshot;
                item["priority"] = acc.Priority;
                item["isActive"] = string.Equals(acc.Email, effectiveActive, StringComparison.OrdinalIgnoreCase);
                item["fiveHourPct"] = eff5h.HasValue ? (object)Math.Round(eff5h.Value, 1) : null;
                item["minFiveHourPct"] = min5h.HasValue ? (object)Math.Round(min5h.Value, 1) : null;
                item["fiveHourResetAtMs"] = r5At;
                item["fiveHourResetText"] = r5Reset ? "已重置" : FormatResetCountdown(r5At, nowMs);
                item["weeklyPct"] = effW.HasValue ? (object)Math.Round(effW.Value, 1) : null;
                item["weeklyResetAtMs"] = rWAt;
                item["weeklyResetText"] = rWReset ? "已重置" : FormatResetCountdown(rWAt, nowMs);
                item["gemini5hPct"] = g5.HasValue ? (object)Math.Round(g5.Value, 1) : null;
                item["gemini5hResetText"] = g5Rst ? "已重置" : FormatResetCountdown(g5R, nowMs);
                item["geminiWeeklyPct"] = gW.HasValue ? (object)Math.Round(gW.Value, 1) : null;
                item["geminiWeeklyResetText"] = gWRst ? "已重置" : FormatResetCountdown(gWR, nowMs);
                item["claude5hPct"] = c5.HasValue ? (object)Math.Round(c5.Value, 1) : null;
                item["claude5hResetText"] = c5Rst ? "已重置" : FormatResetCountdown(c5R, nowMs);
                item["claudeWeeklyPct"] = cW.HasValue ? (object)Math.Round(cW.Value, 1) : null;
                item["claudeWeeklyResetText"] = cWRst ? "已重置" : FormatResetCountdown(cWR, nowMs);
                item["updatedAtMs"] = acc.Quota != null ? acc.Quota.UpdatedAtMs : 0L;
                item["updatedAgeText"] = acc.Quota != null ? FormatQuotaAge(acc.Quota.UpdatedAtMs, nowMs) : "";
                item["source"] = acc.Quota != null ? (acc.Quota.Source ?? "cache") : "";
                item["sourceLabel"] = acc.Quota != null ? FormatQuotaSourceLabel(acc.Quota.Source) : "";
                item["availableCredits"] = (acc.Quota != null && acc.Quota.AvailableCredits.HasValue) ? (object)Math.Round(acc.Quota.AvailableCredits.Value) : null;
                item["menuLabel"] = FormatAccountMenuLabel(acc, effectiveActive, nowMs);
                list.Add(item);
            }
            root["accounts"] = list;
            return root;
        }

        public static AccountSwitchResult SwitchAccountWithLifecycle(
            string targetEmail,
            Func<bool> closeAntigravityFn,
            Func<bool> launchAntigravityFn)
        {
            AccountSwitchResult res = new AccountSwitchResult();
            string cleanTarget = (targetEmail ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(cleanTarget))
            {
                res.Reason = "missing-target-email";
                return res;
            }
            AccountVaultState st = ReadVaultState();
            AccountRecordInfo target = null;
            for (int i = 0; i < st.Accounts.Count; i++)
            {
                if (string.Equals(st.Accounts[i].Email, cleanTarget, StringComparison.OrdinalIgnoreCase))
                {
                    target = st.Accounts[i];
                    break;
                }
            }
            if (target == null || !target.HasSnapshot || string.IsNullOrEmpty(target.SnapshotFile))
            {
                res.Reason = "target-snapshot-not-found";
                return res;
            }
            string snapPath = Path.Combine(GetVaultDir(), target.SnapshotFile);
            if (!File.Exists(snapPath))
            {
                res.Reason = "snapshot-file-missing";
                return res;
            }
            Dictionary<string, object> snapRoot = MiniJson.ParseObject(File.ReadAllText(snapPath, Encoding.UTF8));
            Dictionary<string, object> itemsRaw = snapRoot.ContainsKey("items") ? snapRoot["items"] as Dictionary<string, object> : null;
            if (itemsRaw == null)
            {
                res.Reason = "invalid-snapshot";
                return res;
            }
            Dictionary<string, string> items = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> kv in itemsRaw)
            {
                if (kv.Value != null) items[kv.Key] = Convert.ToString(kv.Value);
            }
            string targetCredUser = snapRoot.ContainsKey("winCredUserName") && snapRoot["winCredUserName"] != null
                ? Convert.ToString(snapRoot["winCredUserName"]) : "antigravity";
            string targetCredBlob = snapRoot.ContainsKey("winCredBlobB64") && snapRoot["winCredBlobB64"] != null
                ? Convert.ToString(snapRoot["winCredBlobB64"]) : "";

            // 切号前校验快照凭据归属，避免把别的账号凭据写回导致“切不过去”
            if (!string.IsNullOrEmpty(targetCredBlob))
            {
                string snapCredEmail, sAcc, sRef;
                long sExp;
                if (TryParseWinCredEmailAndTokens(targetCredBlob, out snapCredEmail, out sAcc, out sRef, out sExp)
                    && !string.IsNullOrEmpty(snapCredEmail)
                    && !string.Equals(snapCredEmail, cleanTarget, StringComparison.OrdinalIgnoreCase))
                {
                    target.HasSnapshot = false;
                    target.SnapshotFile = "";
                    target.CapturedAtMs = 0;
                    WriteVaultState(st);
                    res.Reason = "snapshot-cred-mismatch";
                    return res;
                }
            }

            if (closeAntigravityFn != null && !closeAntigravityFn())
            {
                res.Reason = "close-antigravity-failed";
                return res;
            }

            // Capture latest flushed state of outgoing account after Antigravity cleanly exited
            try
            {
                string ignoreMsg;
                CaptureCurrentAccount(out ignoreMsg);
            }
            catch { }

            StripForeignIdentityItems(items, cleanTarget, RefreshOfCred(targetCredBlob));
            WriteVscdbAuthItems(GetVscdbPath(), items);
            if (!string.IsNullOrEmpty(targetCredBlob))
            {
                WriteWinCredential(GetCredTargetName(), targetCredUser, targetCredBlob);
                SyncStandaloneOAuthTokenFiles(targetCredBlob);
            }
            else
            {
                DeleteWinCredential(GetCredTargetName());
                DeleteStandaloneOAuthTokenFiles();
            }

            long now = NowMs();
            AccountVaultState nextSt = ReadVaultState();
            nextSt.ActiveEmail = cleanTarget;
            nextSt.LastSwitchAtMs = now;
            for (int i = 0; i < nextSt.Accounts.Count; i++)
            {
                if (string.Equals(nextSt.Accounts[i].Email, cleanTarget, StringComparison.OrdinalIgnoreCase))
                {
                    nextSt.Accounts[i].LastUsedAtMs = now;
                    break;
                }
            }
            WriteVaultState(nextSt);

            bool launched = launchAntigravityFn == null || launchAntigravityFn();
            res.Ok = launched;
            res.Reason = launched ? "ok" : "launch-failed";
            res.ActiveEmail = cleanTarget;
            return res;
        }

        public static AccountSwitchResult PrepareNewAccountLoginLifecycle(
            Func<bool> closeAntigravityFn,
            Func<bool> launchAntigravityFn)
        {
            AccountSwitchResult res = new AccountSwitchResult();
            if (closeAntigravityFn != null && !closeAntigravityFn())
            {
                res.Reason = "close-antigravity-failed";
                return res;
            }
            try
            {
                string ignoreMsg;
                CaptureCurrentAccount(out ignoreMsg);
            }
            catch { }

            WriteVscdbAuthItems(GetVscdbPath(), new Dictionary<string, string>(StringComparer.Ordinal));
            DeleteWinCredential(GetCredTargetName());
            DeleteStandaloneOAuthTokenFiles();

            AccountVaultState st = ReadVaultState();
            st.ActiveEmail = "";
            WriteVaultState(st);

            bool launched = launchAntigravityFn == null || launchAntigravityFn();
            res.Ok = launched;
            res.Reason = launched ? "ok" : "launch-failed";
            return res;
        }

        public static string GetPendingResumePath()
        {
            return Path.Combine(GetVaultDir(), "pending-resume.json");
        }

        public static PendingResumeState ReadPendingResume()
        {
            lock (VaultIoLock)
            {
                string path = GetPendingResumePath();
                if (!File.Exists(path)) return null;
                try
                {
                    Dictionary<string, object> root = MiniJson.ParseObject(File.ReadAllText(path, Encoding.UTF8));
                    if (root == null) return null;
                    PendingResumeState st = new PendingResumeState();
                    st.CreatedAtMs = ToLong(root.ContainsKey("createdAtMs") ? root["createdAtMs"] : null, 0);
                    st.ExpiresAtMs = ToLong(root.ContainsKey("expiresAtMs") ? root["expiresAtMs"] : null, 0);
                    st.TargetEmail = root.ContainsKey("targetEmail") && root["targetEmail"] != null ? Convert.ToString(root["targetEmail"]).Trim().ToLowerInvariant() : "";
                    st.SwitchReason = root.ContainsKey("switchReason") && root["switchReason"] != null ? Convert.ToString(root["switchReason"]) : "";
                    long now = NowMs();
                    if (st.ExpiresAtMs > 0 && now > st.ExpiresAtMs)
                    {
                        try { File.Delete(path); } catch { }
                        return null;
                    }
                    if (root.ContainsKey("items") && root["items"] is List<object>)
                    {
                        List<object> rawList = (List<object>)root["items"];
                        for (int i = 0; i < rawList.Count; i++)
                        {
                            Dictionary<string, object> d = rawList[i] as Dictionary<string, object>;
                            if (d == null) continue;
                            string cid = d.ContainsKey("cascadeId") && d["cascadeId"] != null ? Convert.ToString(d["cascadeId"]).Trim() : "";
                            if (string.IsNullOrEmpty(cid)) continue;
                            PendingResumeItem item = new PendingResumeItem();
                            item.CascadeId = cid;
                            item.Title = d.ContainsKey("title") && d["title"] != null ? Convert.ToString(d["title"]) : "";
                            item.Reason = d.ContainsKey("reason") && d["reason"] != null ? Convert.ToString(d["reason"]) : "stopped";
                            item.StepCount = (int)ToLong(d.ContainsKey("stepCount") ? d["stepCount"] : null, 0);
                            item.IsActivePage = d.ContainsKey("isActivePage") && Equals(d["isActivePage"], true);
                            item.Resumed = d.ContainsKey("resumed") && Equals(d["resumed"], true);
                            if (!item.Resumed) st.Items.Add(item);
                        }
                    }
                    if (st.Items.Count == 0)
                    {
                        try { File.Delete(path); } catch { }
                        return null;
                    }
                    return st;
                }
                catch
                {
                    return null;
                }
            }
        }

        public static void WritePendingResume(PendingResumeState st)
        {
            lock (VaultIoLock)
            {
                string path = GetPendingResumePath();
                if (st == null || st.Items == null || st.Items.Count == 0)
                {
                    try { if (File.Exists(path)) File.Delete(path); } catch { }
                    return;
                }
                Dictionary<string, object> root = new Dictionary<string, object>(StringComparer.Ordinal);
                root["createdAtMs"] = st.CreatedAtMs;
                root["expiresAtMs"] = st.ExpiresAtMs;
                root["targetEmail"] = st.TargetEmail ?? "";
                root["switchReason"] = st.SwitchReason ?? "";
                List<object> items = new List<object>();
                for (int i = 0; i < st.Items.Count; i++)
                {
                    PendingResumeItem it = st.Items[i];
                    if (it == null || string.IsNullOrEmpty(it.CascadeId)) continue;
                    Dictionary<string, object> d = new Dictionary<string, object>(StringComparer.Ordinal);
                    d["cascadeId"] = it.CascadeId;
                    d["title"] = it.Title ?? "";
                    d["reason"] = it.Reason ?? "stopped";
                    d["stepCount"] = it.StepCount;
                    d["isActivePage"] = it.IsActivePage;
                    d["resumed"] = it.Resumed;
                    items.Add(d);
                }
                root["items"] = items;
                WriteFileAtomic(path, MiniJson.Stringify(root, true) + "\n");
            }
        }

        public static void MarkPendingResumeHandled(string cascadeId)
        {
            if (string.IsNullOrEmpty(cascadeId)) return;
            lock (VaultIoLock)
            {
                PendingResumeState cur = ReadPendingResume();
                if (cur == null) return;
                List<PendingResumeItem> remaining = new List<PendingResumeItem>();
                for (int i = 0; i < cur.Items.Count; i++)
                {
                    if (!string.Equals(cur.Items[i].CascadeId, cascadeId, StringComparison.Ordinal))
                    {
                        remaining.Add(cur.Items[i]);
                    }
                }
                cur.Items = remaining;
                WritePendingResume(cur);
            }
        }

        public static void ClearPendingResume()
        {
            lock (VaultIoLock)
            {
                string path = GetPendingResumePath();
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
    }
}
