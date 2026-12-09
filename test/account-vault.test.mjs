import test from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { DatabaseSync } from 'node:sqlite';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const ROOT_DIR = path.resolve(__dirname, '..');
const vault = require(path.join(ROOT_DIR, 'account-vault.js'));

function encodeVarint(n) {
  let v = BigInt(n);
  const bytes = [];
  while (v >= 0x80n) {
    bytes.push(Number((v & 0x7fn) | 0x80n));
    v >>= 7n;
  }
  bytes.push(Number(v));
  return Buffer.from(bytes);
}

function encodeBytesField(fieldNum, buf) {
  const b = Buffer.isBuffer(buf) ? buf : Buffer.from(String(buf), 'utf8');
  return Buffer.concat([encodeVarint((fieldNum << 3) | 2), encodeVarint(b.length), b]);
}

function encodeVarintField(fieldNum, val) {
  return Buffer.concat([encodeVarint((fieldNum << 3) | 0), encodeVarint(val)]);
}

function buildMockOAuthTokenProto({ accessToken, refreshToken, expirySec }) {
  const ts = encodeVarintField(1, expirySec);
  const inner = Buffer.concat([
    encodeBytesField(1, accessToken),
    encodeBytesField(2, 'Bearer'),
    encodeBytesField(3, refreshToken),
    encodeBytesField(4, ts),
  ]);
  const innerB64 = inner.toString('base64');
  const wrapped = encodeBytesField(1, innerB64);
  const entry = Buffer.concat([
    encodeBytesField(1, 'oauthTokenInfoSentinelKey'),
    encodeBytesField(2, wrapped),
  ]);
  return encodeBytesField(1, entry).toString('base64');
}

function createMockVscdb(vscdbPath, items) {
  fs.mkdirSync(path.dirname(vscdbPath), { recursive: true });
  const db = new DatabaseSync(vscdbPath);
  db.exec('CREATE TABLE IF NOT EXISTS ItemTable (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB)');
  const stmt = db.prepare('INSERT INTO ItemTable (key, value) VALUES (?, ?)');
  for (const [k, v] of Object.entries(items)) {
    stmt.run(k, v);
  }
  db.close();
}

test('decodeOAuthTokenBundle decodes nested protobuf access token, refresh token, and expiry', () => {
  const b64 = buildMockOAuthTokenProto({
    accessToken: 'ya29.mock-access-token',
    refreshToken: '1//0g-mock-refresh-token',
    expirySec: 1800000123,
  });
  const decoded = vault.decodeOAuthTokenBundle(b64);
  assert.equal(decoded.accessToken, 'ya29.mock-access-token');
  assert.equal(decoded.refreshToken, '1//0g-mock-refresh-token');
  assert.equal(decoded.tokenType, 'Bearer');
  assert.equal(decoded.expirySec, 1800000123);
});

test('captureCurrentAccount and switchAccountWithLifecycle swap state.vscdb atomically in close -> swap -> launch order', async () => {
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-vault-'));
  try {
    const paths = vault.resolveSystemPaths({ testRoot: tmpRoot, platform: 'win32' });
    const aliceItems = {
      antigravityAuthStatus: JSON.stringify({ email: 'Alice@gmail.com', name: 'Alice', apiKey: 'ya29.alice' }),
      'antigravityUnifiedStateSync.oauthToken': buildMockOAuthTokenProto({
        accessToken: 'ya29.alice',
        refreshToken: '1//alice',
        expirySec: 1900000000,
      }),
      'jetskiStateSync.agentManagerInitState': 'alice-init-blob',
    };
    const bobItems = {
      antigravityAuthStatus: JSON.stringify({ email: 'bob@gmail.com', name: 'Bob', apiKey: 'ya29.bob' }),
      'antigravityUnifiedStateSync.oauthToken': buildMockOAuthTokenProto({
        accessToken: 'ya29.bob',
        refreshToken: '1//bob',
        expirySec: 1900000000,
      }),
    };

    // 1. Capture Bob first
    createMockVscdb(paths.vscdbPath, bobItems);
    const capBob = vault.captureCurrentAccount({ testRoot: tmpRoot, platform: 'win32', nowMs: 1000 });
    assert.equal(capBob.ok, true);
    assert.equal(capBob.account.email, 'bob@gmail.com');

    // 2. Replace vscdb with Alice and capture Alice
    fs.rmSync(paths.vscdbPath, { force: true });
    createMockVscdb(paths.vscdbPath, aliceItems);
    const capAlice = vault.captureCurrentAccount({ testRoot: tmpRoot, platform: 'win32', nowMs: 2000 });
    assert.equal(capAlice.ok, true);
    assert.equal(capAlice.account.email, 'alice@gmail.com');

    // 3. Switch from Alice to Bob and assert lifecycle call order + stale key cleanup
    const events = [];
    const swRes = await vault.switchAccountWithLifecycle('bob@gmail.com', {
      testRoot: tmpRoot,
      platform: 'win32',
      nowMs: 3000,
      closeAntigravity: async () => {
        events.push('close');
        // Simulate Alice writing updated state right before closing
        return true;
      },
      launchAntigravity: async () => {
        events.push('launch');
        const currentItems = vault.readVscdbAuthItems(paths.vscdbPath);
        assert.equal(JSON.parse(currentItems.antigravityAuthStatus).email, 'bob@gmail.com');
        assert.equal(currentItems['jetskiStateSync.agentManagerInitState'], undefined);
        return true;
      },
    });
    assert.equal(swRes.ok, true);
    assert.equal(swRes.activeEmail, 'bob@gmail.com');
    assert.deepEqual(events, ['close', 'launch']);
    assert.equal(fs.existsSync(paths.vscdbPath + '.agy-pet.bak'), true);
    const finalState = vault.readVaultState({ testRoot: tmpRoot, platform: 'win32' });
    assert.equal(finalState.activeEmail, 'bob@gmail.com');
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('syncFromCockpitLocal imports summaries and latest quota observations, and pickBestFallbackAccount respects reset & empty pools', () => {
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-cockpit-'));
  try {
    const paths = vault.resolveSystemPaths({ testRoot: tmpRoot, platform: 'win32' });
    fs.mkdirSync(paths.cockpitDir, { recursive: true });

    const adb = new DatabaseSync(path.join(paths.cockpitDir, 'antigravity_accounts.sqlite'));
    adb.exec('CREATE TABLE summaries (source INTEGER, position INTEGER, account_id TEXT, email TEXT, name TEXT, created_at INTEGER, last_used INTEGER, plan_type TEXT, subscription_active_until TEXT, provider_login TEXT, provider_user_id TEXT, payload TEXT)');
    adb.prepare('INSERT INTO summaries VALUES (0, 0, ?, ?, ?, 1, 100, ?, NULL, NULL, NULL, NULL)').run('acc-1', 'one@gmail.com', 'One', 'Pro');
    adb.prepare('INSERT INTO summaries VALUES (0, 1, ?, ?, ?, 1, 200, ?, NULL, NULL, NULL, NULL)').run('acc-2', 'two@gmail.com', 'Two', 'Free');
    adb.close();

    const qdb = new DatabaseSync(path.join(paths.cockpitDir, 'platform-quota-history-v1.sqlite'));
    qdb.exec('CREATE TABLE quota_observations (platform TEXT, account_id TEXT, account_created_at INTEGER, metric TEXT, label TEXT, observed_at INTEGER, remaining INTEGER, reset_at INTEGER)');
    const ins = qdb.prepare('INSERT INTO quota_observations VALUES (?, ?, 1, ?, ?, ?, ?, ?)');
    ins.run('antigravity', 'acc-1', '3p-5h', 'Five Hour Limit Remaining', 5000, 0, 10000);
    ins.run('antigravity', 'acc-1', '3p-weekly', 'Weekly Limit Remaining', 5000, 40, 90000);
    ins.run('antigravity', 'acc-2', '3p-5h', 'Five Hour Limit Remaining', 5000, 85, 25000);
    ins.run('antigravity', 'acc-2', '3p-weekly', 'Weekly Limit Remaining', 5000, 90, 90000);
    qdb.close();

    const syncRes = vault.syncFromCockpitLocal({ testRoot: tmpRoot, platform: 'win32' });
    assert.equal(syncRes.ok, true);
    assert.equal(syncRes.syncedCount, 2);

    const state = vault.readVaultState({ testRoot: tmpRoot, platform: 'win32' });
    state.activeEmail = 'one@gmail.com';
    // Before acc-2 has snapshot, fallback picker must return null
    assert.equal(vault.pickBestFallbackAccount(state, 6000), null);

    // Mark acc-2 as captured
    state.accounts[1].hasSnapshot = true;
    state.accounts[1].snapshotFile = 'two.json';
    const picked = vault.pickBestFallbackAccount(state, 6000);
    assert.equal(picked.email, 'two@gmail.com');

    const label = vault.formatAccountMenuLabel(state.accounts[1], 'one@gmail.com', 6000, true);
    assert.match(label, /two@gmail\.com/);
    assert.match(label, /5h 85%/);
    assert.match(label, /周 90%/);

    // If acc-1 passed its 5h resetAt (10000), effective view projects 5h back to 100%
    const projView = vault.getEffectiveQuotaView(state.accounts[0], 11000);
    assert.equal(projView.fiveHourPct, 100);
    assert.equal(projView.fiveHourProjectedReset, true);
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('fetchQuotaForAccountViaOAuth refreshes expired token when client credentials are present and parses fetchAvailableModels', async () => {
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-oauth-'));
  try {
    const paths = vault.resolveSystemPaths({ testRoot: tmpRoot, platform: 'win32' });
    fs.mkdirSync(paths.vaultDir, { recursive: true });
    const snapFile = 'test_acc.json';
    fs.writeFileSync(
      path.join(paths.vaultDir, snapFile),
      JSON.stringify({
        version: 1,
        email: 'oauth@gmail.com',
        items: {
          antigravityAuthStatus: JSON.stringify({ email: 'oauth@gmail.com', apiKey: 'ya29.expired' }),
          'antigravityUnifiedStateSync.oauthToken': buildMockOAuthTokenProto({
            accessToken: 'ya29.expired',
            refreshToken: '1//refresh-xyz',
            expirySec: 1000,
          }),
        },
      }),
      'utf8'
    );

    const calls = [];
    const mockFetch = async (url, init) => {
      calls.push(url);
      if (url.includes('oauth2.googleapis.com/token')) {
        return {
          ok: true,
          json: async () => ({ access_token: 'ya29.fresh' }),
        };
      }
      assert.equal(init.headers.Authorization, 'Bearer ya29.fresh');
      return {
        ok: true,
        json: async () => ({
          models: {
            'claude-opus': {
              displayName: 'Claude Opus',
              quotaInfo: { remainingFraction: 0.72, resetTime: '2026-11-26T10:00:00Z' },
            },
          },
        }),
      };
    };

    const res = await vault.fetchQuotaForAccountViaOAuth(
      { email: 'oauth@gmail.com', hasSnapshot: true, snapshotFile: snapFile, quota: { weeklyPct: 88, weeklyResetAtMs: 0 } },
      { oauthClientId: 'cid', oauthClientSecret: 'csec' },
      { testRoot: tmpRoot, platform: 'win32', nowMs: 2000000, fetch: mockFetch }
    );
    assert.equal(res.ok, true);
    assert.equal(calls.length, 2);
    assert.equal(res.quota.fiveHourPct, 72);
    assert.equal(res.quota.weeklyPct, 88);
    assert.equal(res.quota.groups[0].name, 'Claude Opus');
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('pickBestFallbackAccount filters by activeGroup and autoSwitchThresholdPct, and prepareNewAccountLoginLifecycle clears state.vscdb', async () => {
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-loginnew-'));
  try {
    const paths = vault.resolveSystemPaths({ testRoot: tmpRoot, platform: 'win32' });
    createMockVscdb(paths.vscdbPath, {
      antigravityAuthStatus: JSON.stringify({ email: 'cur@gmail.com', name: 'Cur', apiKey: 'ya29.cur' }),
      'antigravityUnifiedStateSync.oauthToken': buildMockOAuthTokenProto({
        accessToken: 'ya29.cur',
        refreshToken: '1//cur',
        expirySec: 1900000000,
      }),
    });
    vault.captureCurrentAccount({ testRoot: tmpRoot, platform: 'win32', nowMs: 1000 });

    const st = vault.readVaultState({ testRoot: tmpRoot, platform: 'win32' });
    st.autoSwitchThresholdPct = 5;
    st.accounts.push({
      id: 'gemini_empty',
      email: 'gem0@gmail.com',
      hasSnapshot: true,
      snapshotFile: 'gem0.json',
      lastUsedAtMs: 500,
      quota: {
        updatedAtMs: 1000,
        fiveHourPct: 99,
        weeklyPct: 80,
        groups: [{ name: 'Gemini Models', b5hPct: 0, b5hResetAtMs: 9999999999999 }],
      },
    });
    st.accounts.push({
      id: 'gemini_full',
      email: 'gem90@gmail.com',
      hasSnapshot: true,
      snapshotFile: 'gem90.json',
      lastUsedAtMs: 900,
      quota: {
        updatedAtMs: 1000,
        fiveHourPct: 90,
        weeklyPct: 80,
        groups: [{ name: 'Gemini Models', b5hPct: 90, b5hResetAtMs: 9999999999999 }],
      },
    });
    const picked = vault.pickBestFallbackAccount(st, 2000, 'Gemini Models');
    assert.equal(picked.email, 'gem90@gmail.com');

    const prep = await vault.prepareNewAccountLoginLifecycle({
      testRoot: tmpRoot,
      platform: 'win32',
      closeAntigravity: async () => true,
      launchAntigravity: async () => true,
    });
    assert.equal(prep.ok, true);
    assert.equal(prep.state.activeEmail, '');
    const afterItems = vault.readVscdbAuthItems(paths.vscdbPath);
    assert.deepEqual(afterItems, {});
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('C# AccountVaultHelper executes winsqlite3 read/write/switch/login-prep cleanly on Windows', { skip: process.platform !== 'win32' }, () => {
  const winDir = process.env.WINDIR || 'C:\\Windows';
  const csc = [
    path.join(winDir, 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe'),
    path.join(winDir, 'Microsoft.NET', 'Framework', 'v4.0.30319', 'csc.exe'),
  ].find((p) => fs.existsSync(p));
  if (!csc) return;

  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-cs-vault-'));
  try {
    const driverCs = path.join(tmpRoot, 'Driver.cs');
    const driverExe = path.join(tmpRoot, 'Driver.exe');
    fs.writeFileSync(
      driverCs,
      `using System;
using System.Collections.Generic;
using System.Text;
using AgyClaudeStyle;
class Program {
    static int Main() {
        string target = AccountVaultHelper.GetCredTargetName();
        try {
            string aliceCredJson = "{\\"id_token_email\\":\\"alice@gmail.com\\",\\"access_token\\":\\"ya29.cred.alice\\"}";
            if (!AccountVaultHelper.WriteWinCredential(target, "antigravity", Convert.ToBase64String(Encoding.UTF8.GetBytes(aliceCredJson))))
                throw new Exception("write alice cred failed");
            string msg;
            var cap1 = AccountVaultHelper.CaptureCurrentAccount(out msg);
            if (cap1 == null || cap1.Email != "alice@gmail.com") throw new Exception("cap1 failed: " + msg);
            int synced = AccountVaultHelper.SyncFromCockpitLocal();
            if (synced < 1) throw new Exception("sync failed: " + synced);
            var prep = AccountVaultHelper.PrepareNewAccountLoginLifecycle(() => true, () => true);
            if (!prep.Ok) throw new Exception("prep failed: " + prep.Reason);
            var cleared = AccountVaultHelper.ReadVscdbAuthItems(AccountVaultHelper.GetVscdbPath());
            if (cleared.Count != 0) throw new Exception("expected cleared vscdb, got " + cleared.Count);
            string cu, cb;
            if (AccountVaultHelper.ReadWinCredential(target, out cu, out cb)) throw new Exception("expected deleted wincred");
            var itemsBob = new Dictionary<string, string>(StringComparer.Ordinal);
            itemsBob["antigravityAuthStatus"] = "{\\"email\\":\\"bob@gmail.com\\",\\"name\\":\\"Bob\\",\\"apiKey\\":\\"ya29.bob\\"}";
            AccountVaultHelper.WriteVscdbAuthItems(AccountVaultHelper.GetVscdbPath(), itemsBob);
            string bobCredJson = "{\\"id_token_email\\":\\"bob@gmail.com\\",\\"access_token\\":\\"ya29.cred.bob\\"}";
            AccountVaultHelper.WriteWinCredential(target, "antigravity", Convert.ToBase64String(Encoding.UTF8.GetBytes(bobCredJson)));
            var cap2 = AccountVaultHelper.CaptureCurrentAccount(out msg);
            if (cap2 == null || cap2.Email != "bob@gmail.com") throw new Exception("cap2 failed: " + msg);
            var sw = AccountVaultHelper.SwitchAccountWithLifecycle("alice@gmail.com", () => true, () => true);
            if (!sw.Ok || sw.ActiveEmail != "alice@gmail.com") throw new Exception("switch failed: " + sw.Reason);
            var afterSw = AccountVaultHelper.ReadVscdbAuthItems(AccountVaultHelper.GetVscdbPath());
            if (!afterSw.ContainsKey("jetskiStateSync.agentManagerInitState")) throw new Exception("alice init state missing after switch");
            if (afterSw["antigravityAuthStatus"].IndexOf("alice@gmail.com", StringComparison.OrdinalIgnoreCase) < 0) throw new Exception("wrong email after switch");
            if (!AccountVaultHelper.ReadWinCredential(target, out cu, out cb)) throw new Exception("alice wincred not restored");
            string restoredCred = Encoding.UTF8.GetString(Convert.FromBase64String(cb));
            if (restoredCred.IndexOf("alice@gmail.com", StringComparison.OrdinalIgnoreCase) < 0) throw new Exception("wrong wincred restored");
            string liveEmail;
            if (!AccountVaultHelper.HasValidLiveCredential(out liveEmail) || liveEmail != "alice@gmail.com") throw new Exception("HasValidLiveCredential failed: " + liveEmail);
            int pruned = AccountVaultHelper.PruneInvalidBackupSnapshots();
            if (pruned != 1) throw new Exception("expected 1 pruned invalid backup snapshot, got " + pruned);
            // Verify Antigravity 2.35 nested {"token":{"access_token":...},"id_token_email":...} capture when state.vscdb has no antigravityAuthStatus
            AccountVaultHelper.WriteVscdbAuthItems(AccountVaultHelper.GetVscdbPath(), new Dictionary<string, string>(StringComparer.Ordinal));
            string nestedCredJson = "{\\"token\\":{\\"access_token\\":\\"ya29.nested.ok\\",\\"token_type\\":\\"Bearer\\",\\"refresh_token\\":\\"1//nested\\",\\"expiry\\":\\"2026-11-26T22:30:00+08:00\\"},\\"auth_method\\":\\"consumer\\",\\"id_token_email\\":\\"nested@gmail.com\\"}";
            AccountVaultHelper.WriteWinCredential(target, "antigravity", Convert.ToBase64String(Encoding.UTF8.GetBytes(nestedCredJson)));
            var capNested = AccountVaultHelper.CaptureCurrentAccount(out msg);
            if (capNested == null || capNested.Email != "nested@gmail.com" || !capNested.HasSnapshot) throw new Exception("nested 2.35 cred capture failed: " + msg);
            // Verify fallback to standalone ~/.gemini/jetski-standalone-oauth-token with JWT id_token only (no id_token_email)
            AccountVaultHelper.DeleteWinCredential(target);
            string testRootEnv = Environment.GetEnvironmentVariable("AGY_CS_TEST_SYSTEM_ROOT");
            string gemDir = System.IO.Path.Combine(testRootEnv, "home", ".gemini");
            System.IO.Directory.CreateDirectory(gemDir);
            string jwtHdr = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\\"alg\\":\\"RS256\\"}")).TrimEnd('=').Replace('+','-').Replace('/','_');
            string jwtPay = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\\"email\\":\\"jwtuser@gmail.com\\",\\"email_verified\\":true}")).TrimEnd('=').Replace('+','-').Replace('/','_');
            string standaloneJson = "{\\"token\\":{\\"access_token\\":\\"ya29.jwt.ok\\",\\"token_type\\":\\"Bearer\\",\\"refresh_token\\":\\"1//jwt\\",\\"expiry\\":\\"2026-11-26T22:30:00Z\\"},\\"auth_method\\":\\"consumer\\",\\"id_token\\":\\"" + jwtHdr + "." + jwtPay + ".sig\\"}";
            System.IO.File.WriteAllText(System.IO.Path.Combine(gemDir, "jetski-standalone-oauth-token"), standaloneJson, Encoding.UTF8);
            string jwtLiveEmail;
            if (!AccountVaultHelper.HasValidLiveCredential(out jwtLiveEmail) || jwtLiveEmail != "jwtuser@gmail.com") throw new Exception("standalone JWT HasValidLiveCredential failed: " + jwtLiveEmail);
            var capJwt = AccountVaultHelper.CaptureCurrentAccount(out msg);
            if (capJwt == null || capJwt.Email != "jwtuser@gmail.com" || !capJwt.HasSnapshot) throw new Exception("standalone JWT capture failed: " + msg);
            Console.WriteLine("CS_VAULT_OK");
            return 0;
        } finally {
            AccountVaultHelper.DeleteWinCredential(target);
        }
    }
}`,
      'utf8'
    );

    execFileSync(
      csc,
      [
        '/nologo',
        '/utf8output',
        '/platform:x64',
        `/out:${driverExe}`,
        '/r:System.dll',
        '/r:System.Core.dll',
        '/r:System.Net.Http.dll',
        path.join(ROOT_DIR, 'installer', 'common', 'MiniJson.cs'),
        path.join(ROOT_DIR, 'installer', 'common', 'AccountVaultHelper.cs'),
        driverCs,
      ],
      { stdio: 'pipe' }
    );

    const sysRoot = path.join(tmpRoot, 'sysroot');
    const paths = vault.resolveSystemPaths({ testRoot: sysRoot, platform: 'win32' });
    createMockVscdb(paths.vscdbPath, {
      antigravityAuthStatus: JSON.stringify({ email: 'alice@gmail.com', name: 'Alice', apiKey: 'ya29.alice' }),
      'jetskiStateSync.agentManagerInitState': 'alice-init',
    });
    fs.mkdirSync(paths.cockpitDir, { recursive: true });
    const adb = new DatabaseSync(path.join(paths.cockpitDir, 'antigravity_accounts.sqlite'));
    adb.exec('CREATE TABLE summaries (source INTEGER, position INTEGER, account_id TEXT, email TEXT, name TEXT, created_at INTEGER, last_used INTEGER, plan_type TEXT, subscription_active_until TEXT, provider_login TEXT, provider_user_id TEXT, payload TEXT)');
    adb.prepare('INSERT INTO summaries VALUES (0, 0, ?, ?, ?, 1, 100, ?, NULL, NULL, NULL, NULL)').run('c1', 'carol@gmail.com', 'Carol', 'Pro');
    adb.close();
    // Pre-seed a broken cockpit-backup snapshot (empty access_token) to verify PruneInvalidBackupSnapshots cleans it up
    fs.mkdirSync(paths.vaultDir, { recursive: true });
    const badId = vault.sanitizeAccountId('erin@gmail.com');
    const badSnap = `${badId}.json`;
    fs.writeFileSync(
      path.join(paths.vaultDir, badSnap),
      JSON.stringify({
        version: 1,
        email: 'erin@gmail.com',
        source: 'cockpit-backup',
        winCredBlobB64: Buffer.from(JSON.stringify({ token: { access_token: '', refresh_token: '1//erin' }, id_token_email: 'erin@gmail.com' })).toString('base64'),
        items: {},
      })
    );
    fs.writeFileSync(
      path.join(paths.vaultDir, 'accounts.json'),
      JSON.stringify({
        version: 1,
        autoSwitchEnabled: true,
        autoSwitchThresholdPct: 5,
        autoSwitchCooldownSec: 90,
        accounts: [{ id: badId, email: 'erin@gmail.com', name: 'Erin', hasSnapshot: true, snapshotFile: badSnap }],
      })
    );

    const out = execFileSync(driverExe, [], {
      env: {
        ...process.env,
        AGY_CS_TEST_SYSTEM_ROOT: sysRoot,
        AGY_PET_CRED_TARGET: `agy_pet_test_cred_${process.pid}_${Date.now()}`,
      },
      encoding: 'utf8',
    });
    assert.match(out, /CS_VAULT_OK/);
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('syncFromCockpitLocal prioritizes gemini-5h/gemini-weekly over 3p metrics and excludes weekly metrics from 5h pools', () => {
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-gem5h-'));
  try {
    const paths = vault.resolveSystemPaths({ testRoot: tmpRoot, platform: 'win32' });
    fs.mkdirSync(paths.cockpitDir, { recursive: true });
    const adb = new DatabaseSync(path.join(paths.cockpitDir, 'antigravity_accounts.sqlite'));
    adb.exec('CREATE TABLE summaries (source INTEGER, position INTEGER, account_id TEXT, email TEXT, name TEXT, created_at INTEGER, last_used INTEGER, plan_type TEXT, subscription_active_until TEXT, provider_login TEXT, provider_user_id TEXT, payload TEXT)');
    adb.prepare('INSERT INTO summaries VALUES (0, 0, ?, ?, ?, 1, 100, ?, NULL, NULL, NULL, NULL)').run('g-1', 'gem@gmail.com', 'Gem', 'Pro');
    adb.close();

    const qdb = new DatabaseSync(path.join(paths.cockpitDir, 'platform-quota-history-v1.sqlite'));
    qdb.exec('CREATE TABLE quota_observations (platform TEXT, account_id TEXT, account_created_at INTEGER, metric TEXT, label TEXT, observed_at INTEGER, remaining INTEGER, reset_at INTEGER)');
    const ins = qdb.prepare('INSERT INTO quota_observations VALUES (?, ?, 1, ?, ?, ?, ?, ?)');
    ins.run('antigravity', 'g-1', '3p-5h', 'Five Hour Limit Remaining', 5000, 100, 20000);
    ins.run('antigravity', 'g-1', '3p-weekly', 'Weekly Limit Remaining', 5000, 99, 90000);
    ins.run('antigravity', 'g-1', 'gemini-5h', 'Five Hour Limit Remaining', 5000, 37, 25000);
    ins.run('antigravity', 'g-1', 'gemini-weekly', 'Weekly Limit Remaining', 5000, 84, 95000);
    ins.run('antigravity', 'g-1', 'gemini-argon-wtu-weekly', 'Gemini 4 Argon Weekly Limit', 5000, 18, 95000);
    qdb.close();

    const syncRes = vault.syncFromCockpitLocal({ testRoot: tmpRoot, platform: 'win32' });
    assert.equal(syncRes.ok, true);
    const acc = syncRes.state.accounts[0];
    assert.equal(acc.quota.fiveHourPct, 37);
    assert.equal(acc.quota.weeklyPct, 84);
    assert.equal(acc.quota.groups.length, 2);
    const view = vault.getEffectiveQuotaView(acc, 6000);
    assert.equal(view.fiveHourPct, 37);
    assert.equal(view.minFiveHourPct, 37);
    const label = vault.formatAccountMenuLabel(acc, '', 6000, true);
    assert.match(label, /5h 37%/);
    assert.doesNotMatch(label, /\/低/);
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('priority accounts take precedence in fallback selection and auto-return when 5h quota recovers', () => {
  const nowMs = 100000;
  const state = {
    version: 1,
    autoSwitchEnabled: true,
    priorityReturnEnabled: true,
    autoSwitchThresholdPct: 5,
    autoSwitchCooldownSec: 90,
    activeEmail: 'normal-cur@gmail.com',
    accounts: [
      {
        id: 'cur',
        email: 'normal-cur@gmail.com',
        hasSnapshot: true,
        snapshotFile: 'cur.json',
        priority: false,
        lastUsedAtMs: 90000,
        quota: { fiveHourPct: 80, fiveHourResetAtMs: nowMs + 3600000, weeklyPct: 90, weeklyResetAtMs: nowMs + 86400000 },
      },
      {
        id: 'normal-high',
        email: 'normal-high@gmail.com',
        hasSnapshot: true,
        snapshotFile: 'nh.json',
        priority: false,
        lastUsedAtMs: 10000,
        quota: { fiveHourPct: 98, fiveHourResetAtMs: nowMs + 3600000, weeklyPct: 95, weeklyResetAtMs: nowMs + 86400000 },
      },
      {
        id: 'prio-a',
        email: 'prio-a@gmail.com',
        hasSnapshot: true,
        snapshotFile: 'pa.json',
        priority: true,
        lastUsedAtMs: 20000,
        quota: { fiveHourPct: 2, fiveHourResetAtMs: nowMs - 1000, weeklyPct: 75, weeklyResetAtMs: nowMs + 86400000 },
      },
      {
        id: 'prio-b',
        email: 'prio-b@gmail.com',
        hasSnapshot: true,
        snapshotFile: 'pb.json',
        priority: true,
        lastUsedAtMs: 30000,
        quota: { fiveHourPct: 65, fiveHourResetAtMs: nowMs + 3600000, weeklyPct: 85, weeklyResetAtMs: nowMs + 86400000 },
      },
    ],
  };

  // Fallback picker prefers priority account even when normal account has higher remaining %
  const fb = vault.pickBestFallbackAccount(state, nowMs);
  assert.equal(fb.email, 'prio-a@gmail.com');

  // Priority return picks recovered priority account when active account is non-priority
  const ret = vault.pickRecoveredPriorityAccount(state, nowMs);
  assert.equal(ret.email, 'prio-a@gmail.com');

  // If already on a priority account with remaining quota, do not ping-pong to another priority account
  state.activeEmail = 'prio-b@gmail.com';
  assert.equal(vault.pickRecoveredPriorityAccount(state, nowMs), null);

  // Respect priorityReturnEnabled = false
  state.activeEmail = 'normal-cur@gmail.com';
  state.priorityReturnEnabled = false;
  assert.equal(vault.pickRecoveredPriorityAccount(state, nowMs), null);
});

test('pickBestFallbackAccount and pickRecoveredPriorityAccount reject exhausted weekly or missing-quota accounts even when threshold=0', () => {
  const nowMs = 1700000000000;
  const state = {
    activeEmail: 'cur@gmail.com',
    autoSwitchEnabled: true,
    priorityReturnEnabled: true,
    autoSwitchThresholdPct: 0,
    accounts: [
      {
        id: 'no-quota',
        email: 'noquota@gmail.com',
        hasSnapshot: true,
        snapshotFile: 'nq.json',
      },
      {
        id: 'prio-w0',
        email: 'prio-w0@gmail.com',
        hasSnapshot: true,
        snapshotFile: 'pw0.json',
        priority: true,
        quota: { fiveHourPct: 88, fiveHourResetAtMs: nowMs + 3600000, weeklyPct: 0, weeklyResetAtMs: nowMs + 86400000 },
      },
      {
        id: 'low-weekly',
        email: 'loww@gmail.com',
        hasSnapshot: true,
        snapshotFile: 'lw.json',
        quota: { fiveHourPct: 99, fiveHourResetAtMs: nowMs + 3600000, weeklyPct: 3.8, weeklyResetAtMs: nowMs + 86400000 },
      },
      {
        id: 'healthy',
        email: 'healthy@gmail.com',
        hasSnapshot: true,
        snapshotFile: 'ok.json',
        quota: { fiveHourPct: 99, fiveHourResetAtMs: nowMs + 3600000, weeklyPct: 80, weeklyResetAtMs: nowMs + 86400000 },
      },
    ],
  };

  assert.equal(vault.pickBestFallbackAccount(state, nowMs).email, 'healthy@gmail.com');
  assert.equal(vault.pickRecoveredPriorityAccount(state, nowMs), null);
});

test('syncFromCockpitLocal fast B-Tree seek reconciles stale pool metrics using fresher model observations', () => {
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-stale-pool-'));
  try {
    const paths = vault.resolveSystemPaths({ testRoot: tmpRoot, platform: 'win32' });
    fs.mkdirSync(paths.cockpitDir, { recursive: true });
    const adb = new DatabaseSync(path.join(paths.cockpitDir, 'antigravity_accounts.sqlite'));
    adb.exec('CREATE TABLE summaries (source INTEGER, position INTEGER, account_id TEXT, email TEXT, name TEXT, created_at INTEGER, last_used INTEGER, plan_type TEXT, subscription_active_until TEXT, provider_login TEXT, provider_user_id TEXT, payload TEXT)');
    adb.prepare('INSERT INTO summaries VALUES (0, 0, ?, ?, ?, 1779260369, 100, ?, NULL, NULL, NULL, NULL)').run('stale-1', 'stale@gmail.com', 'Stale', 'Pro');
    adb.close();

    const qdb = new DatabaseSync(path.join(paths.cockpitDir, 'platform-quota-history-v1.sqlite'));
    qdb.exec('CREATE TABLE quota_observations (platform TEXT NOT NULL, account_id TEXT NOT NULL, account_created_at INTEGER NOT NULL, metric TEXT NOT NULL, label TEXT NOT NULL, observed_at INTEGER NOT NULL, remaining INTEGER NOT NULL, reset_at INTEGER, PRIMARY KEY(platform, account_id, account_created_at, metric, observed_at)) WITHOUT ROWID');
    const ins = qdb.prepare('INSERT INTO quota_observations VALUES (?, ?, 1779260369, ?, ?, ?, ?, ?)');
    const oldObs = 1796000000000;
    const freshObs = oldObs + 3600000 * 48; // 48 hours later
    // Stale pool metrics from 2 days ago
    ins.run('antigravity', 'stale-1', 'gemini-5h', 'Five Hour Limit Remaining', oldObs, 42, oldObs + 18000000);
    ins.run('antigravity', 'stale-1', 'gemini-weekly', 'Weekly Limit Remaining', oldObs, 0, oldObs + 3600000 * 24);
    ins.run('antigravity', 'stale-1', '3p-5h', 'Five Hour Limit Remaining', oldObs, 15, oldObs + 18000000);
    ins.run('antigravity', 'stale-1', '3p-weekly', 'Weekly Limit Remaining', oldObs, 50, freshObs + 3600000 * 24);
    // Fresh model-level observations
    ins.run('antigravity', 'stale-1', 'gemini-4-neon-high', 'Gemini 4 Neon (High)', freshObs, 100, freshObs + 18000000);
    ins.run('antigravity', 'stale-1', 'claude-opus-5-5-high', 'Claude Opus 5.5 (High)', freshObs, 98, freshObs + 18000000);
    qdb.close();

    const syncRes = vault.syncFromCockpitLocal({ testRoot: tmpRoot, platform: 'win32' });
    assert.equal(syncRes.ok, true);
    const acc = syncRes.state.accounts[0];
    assert.equal(acc.quota.fiveHourPct, 100);
    assert.equal(acc.quota.weeklyPct, 100);
    assert.equal(acc.quota.updatedAtMs, freshObs);
    const clGroup = acc.quota.groups.find((g) => g.name.toLowerCase().includes('claude'));
    assert.equal(clGroup.b5hPct, 98);
    assert.equal(clGroup.bWeekPct, 50);
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('C# AccountVaultHelper exposes dual-pool quota, credits, tooltip and accurate effective active snapshot', { skip: process.platform !== 'win32' }, () => {
  const winDir = process.env.WINDIR || 'C:\\Windows';
  const csc = [
    path.join(winDir, 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe'),
    path.join(winDir, 'Microsoft.NET', 'Framework', 'v4.0.30319', 'csc.exe'),
  ].find((p) => fs.existsSync(p));
  if (!csc) return;

  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-cs-dual-'));
  try {
    const driverCs = path.join(tmpRoot, 'DualDriver.cs');
    const driverExe = path.join(tmpRoot, 'DualDriver.exe');
    fs.writeFileSync(
      driverCs,
      `using System;
using System.Collections.Generic;
using AgyClaudeStyle;
class Program {
    static int Main() {
        var payload = new Dictionary<string, object>(StringComparer.Ordinal);
        payload["email"] = "dual@gmail.com";
        payload["name"] = "Dual";
        payload["planName"] = "Pro";
        payload["tierName"] = "Google AI Ultra";
        payload["availableCredits"] = 12500.0;
        var g1 = new Dictionary<string, object>(StringComparer.Ordinal);
        g1["groupName"] = "Gemini Models";
        g1["b5h"] = new Dictionary<string, object>(StringComparer.Ordinal) { { "remainingPct", 92.0 }, { "resetAtMs", AccountVaultHelper.NowMs() + 3600000L } };
        g1["bWeek"] = new Dictionary<string, object>(StringComparer.Ordinal) { { "remainingPct", 65.0 }, { "resetAtMs", AccountVaultHelper.NowMs() + 86400000L } };
        var g2 = new Dictionary<string, object>(StringComparer.Ordinal);
        g2["groupName"] = "Claude and GPT models";
        g2["b5h"] = new Dictionary<string, object>(StringComparer.Ordinal) { { "remainingPct", 100.0 }, { "resetAtMs", 0L } };
        g2["bWeek"] = new Dictionary<string, object>(StringComparer.Ordinal) { { "remainingPct", 48.0 }, { "resetAtMs", AccountVaultHelper.NowMs() + 86400000L } };
        payload["groups"] = new List<object> { g1, g2 };
        AccountVaultHelper.UpdateAccountQuotaFromLive(payload);

        var st = AccountVaultHelper.ReadVaultState();
        if (st.Accounts.Count != 1) throw new Exception("expected 1 account");
        var acc = st.Accounts[0];
        if (!acc.Quota.AvailableCredits.HasValue || Math.Round(acc.Quota.AvailableCredits.Value) != 12500)
            throw new Exception("credits missing");

        long nowMs = AccountVaultHelper.NowMs();
        string tip = AccountVaultHelper.BuildAccountTooltip(acc, nowMs);
        if (tip.IndexOf("Gemini:", StringComparison.Ordinal) < 0 || tip.IndexOf("Claude/GPT:", StringComparison.Ordinal) < 0 || tip.IndexOf("48%", StringComparison.Ordinal) < 0 || tip.IndexOf("12,500", StringComparison.Ordinal) < 0)
            throw new Exception("tooltip missing dual pool or credits: " + tip);

        int usedPct;
        string bubble = AccountVaultHelper.BuildActiveQuotaBubbleSummary(acc, nowMs, out usedPct);
        if (bubble.IndexOf("Gemini", StringComparison.Ordinal) < 0 || bubble.IndexOf("Claude/GPT", StringComparison.Ordinal) < 0 || usedPct != 52)
            throw new Exception("bubble mismatch: used=" + usedPct + " text=" + bubble);

        var snap = AccountVaultHelper.BuildUiSnapshotPayload(nowMs);
        var list = snap["accounts"] as List<object>;
        var item = list[0] as Dictionary<string, object>;
        if (Convert.ToDouble(item["claudeWeeklyPct"]) != 48.0 || Convert.ToDouble(item["geminiWeeklyPct"]) != 65.0)
            throw new Exception("snapshot dual pool mismatch");
        if (Convert.ToString(item["sourceLabel"]) != "实测")
            throw new Exception("sourceLabel mismatch: " + Convert.ToString(item["sourceLabel"]));

        Console.WriteLine("CS_DUAL_OK");
        return 0;
    }
}`,
      'utf8'
    );
    execFileSync(
      csc,
      [
        '/nologo',
        '/utf8output',
        '/platform:x64',
        `/out:${driverExe}`,
        '/r:System.dll',
        '/r:System.Core.dll',
        '/r:System.Net.Http.dll',
        path.join(ROOT_DIR, 'installer', 'common', 'MiniJson.cs'),
        path.join(ROOT_DIR, 'installer', 'common', 'AccountVaultHelper.cs'),
        driverCs,
      ],
      { stdio: 'pipe' }
    );
    const sysRoot = path.join(tmpRoot, 'sysroot');
    const out = execFileSync(driverExe, [], {
      env: { ...process.env, AGY_CS_TEST_SYSTEM_ROOT: sysRoot },
      encoding: 'utf8',
    });
    assert.match(out, /CS_DUAL_OK/);
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('pendingResume persistence (JS & C#) tracks, expires, marks handled, and cleans up resumable chats', () => {
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-resume-'));
  try {
    const now = 1796457200000;
    const plan = vault.writePendingResume(
      {
        createdAtMs: now,
        expiresAtMs: now + 600000,
        targetEmail: 'next@gmail.com',
        switchReason: 'autoSwitchIfDepleted',
        items: [
          { cascadeId: 'cid-err-1', title: 'Error Chat', reason: 'error', stepCount: 12, isActivePage: true },
          { cascadeId: 'cid-stop-2', title: 'Stopped Chat', reason: 'stopped', stepCount: 8, isActivePage: false },
        ],
      },
      { testRoot: tmpRoot, platform: 'win32' }
    );
    assert.equal(plan.items.length, 2);

    const read1 = vault.readPendingResume({ testRoot: tmpRoot, platform: 'win32', nowMs: now + 1000 });
    assert.equal(read1.targetEmail, 'next@gmail.com');
    assert.equal(read1.items.length, 2);

    vault.markPendingResumeHandled('cid-err-1', { testRoot: tmpRoot, platform: 'win32', nowMs: now + 2000 });
    const read2 = vault.readPendingResume({ testRoot: tmpRoot, platform: 'win32', nowMs: now + 2000 });
    assert.equal(read2.items.length, 1);
    assert.equal(read2.items[0].cascadeId, 'cid-stop-2');

    vault.markPendingResumeHandled('cid-stop-2', { testRoot: tmpRoot, platform: 'win32', nowMs: now + 3000 });
    assert.equal(vault.readPendingResume({ testRoot: tmpRoot, platform: 'win32', nowMs: now + 3000 }), null);

    // Expired plan auto-cleans
    vault.writePendingResume(
      {
        createdAtMs: now,
        expiresAtMs: now + 1000,
        targetEmail: 'next@gmail.com',
        items: [{ cascadeId: 'cid-exp', title: 'Old', reason: 'error', stepCount: 1 }],
      },
      { testRoot: tmpRoot, platform: 'win32' }
    );
    assert.equal(vault.readPendingResume({ testRoot: tmpRoot, platform: 'win32', nowMs: now + 2000 }), null);
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('refreshAllAccountsQuota auto-discovers OAuth client from binary, refreshes winCredBlobB64, and parses dual-pool retrieveUserQuotaSummary', async () => {
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-oauth-rqs-'));
  try {
    const paths = vault.resolveSystemPaths({ testRoot: tmpRoot, platform: 'win32' });
    fs.mkdirSync(paths.vaultDir, { recursive: true });
    const snapFile = 'wincred_acc.json';
    const winCredObj = {
      id_token_email: 'spare@gmail.com',
      token: {
        access_token: 'ya29.expired-wincred',
        refresh_token: '1//refresh-wincred',
        expiry: '2026-01-01T00:00:00Z',
      },
    };
    fs.writeFileSync(
      path.join(paths.vaultDir, snapFile),
      JSON.stringify({
        version: 1,
        email: 'spare@gmail.com',
        winCredBlobB64: Buffer.from(JSON.stringify(winCredObj), 'utf8').toString('base64'),
        items: {},
      }),
      'utf8'
    );
    const st = vault.readVaultState({ testRoot: tmpRoot, platform: 'win32' });
    st.accounts.push({
      id: 'spare_1',
      email: 'spare@gmail.com',
      hasSnapshot: true,
      snapshotFile: snapFile,
      quota: {
        updatedAtMs: 1000,
        source: 'cockpit',
        fiveHourPct: 5,
        fiveHourResetAtMs: 50000,
        weeklyPct: 80,
        availableCredits: 420,
      },
    });
    vault.writeVaultState(st, { testRoot: tmpRoot, platform: 'win32' });

    const mockBin = path.join(tmpRoot, 'language_server.exe');
    const mockCid = ['1071006060591-mockclientid', '00000000000000000000.apps.', 'googleusercontent.com'].join('');
    const mockSec = ['GOCSPX', 'MockSecret1234567890abcdefgh'].join('-');
    fs.writeFileSync(mockBin, Buffer.from(`padding...${mockCid}....${mockSec}https://cloudcode-pa`, 'latin1'));

    let sawAidevUa = false;
    const mockFetch = async (url, init) => {
      if (url.includes('oauth2.googleapis.com/token')) {
        const body = String(init.body || '');
        assert.match(body, new RegExp(mockCid));
        assert.match(body, new RegExp(mockSec));
        assert.match(body, /refresh_token=1%2F%2Frefresh-wincred/);
        return {
          ok: true,
          json: async () => ({ access_token: 'ya29.refreshed-new', expires_in: 3599 }),
        };
      }
      assert.ok(url.includes('v1internal:retrieveUserQuotaSummary'), `unexpected url: ${url}`);
      assert.equal(init.headers.Authorization, 'Bearer ya29.refreshed-new');
      if (String(init.headers['User-Agent'] || '').includes('aidev_client')) sawAidevUa = true;
      return {
        ok: true,
        status: 200,
        json: async () => ({
          groups: [
            {
              displayName: 'Gemini Models',
              buckets: [
                { bucketId: 'gemini-5h', window: '5h', remainingFraction: 0.9994, resetTime: '2026-12-06T12:00:00Z' },
                { bucketId: 'gemini-weekly', window: 'weekly', remainingFraction: 0.912, resetTime: '2026-12-12T12:00:00Z' },
              ],
            },
            {
              displayName: 'Claude and GPT models',
              buckets: [
                { bucketId: '3p-5h', window: '5h', remainingFraction: 1.0, resetTime: '2026-12-06T13:00:00Z' },
                { bucketId: '3p-weekly', window: 'weekly', remainingFraction: 0.855, resetTime: '2026-12-10T12:00:00Z' },
              ],
            },
          ],
        }),
      };
    };

    const nowMs = Date.parse('2026-12-06T09:00:00Z');
    const result = await vault.refreshAllAccountsQuota({
      testRoot: tmpRoot,
      platform: 'win32',
      nowMs,
      antigravityBinaryPaths: [mockBin],
      fetch: mockFetch,
    });
    assert.equal(result.ok, true);
    assert.equal(result.refreshed, 1);
    assert.equal(sawAidevUa, true);

    const saved = vault.readVaultState({ testRoot: tmpRoot, platform: 'win32' });
    assert.equal(saved.oauthClientId, mockCid);
    assert.equal(saved.oauthClientSecret, mockSec);
    const updatedAcc = saved.accounts[0];
    assert.equal(updatedAcc.quota.source, 'oauth');
    assert.equal(updatedAcc.quota.fiveHourPct, 99.9);
    assert.equal(updatedAcc.quota.weeklyPct, 91.2);
    assert.equal(updatedAcc.quota.availableCredits, 420);
    assert.equal(updatedAcc.quota.groups.length, 2);
    assert.equal(updatedAcc.quota.groups[1].b5hPct, 100);
    assert.equal(updatedAcc.quota.groups[1].bWeekPct, 85.5);
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('C# AccountVaultHelper discovers OAuth pairs, parses retrieveUserQuotaSummary, and detects reset-due accounts', { skip: process.platform !== 'win32' }, () => {
  const winDir = process.env.WINDIR || 'C:\\Windows';
  const csc = [
    path.join(winDir, 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe'),
    path.join(winDir, 'Microsoft.NET', 'Framework', 'v4.0.30319', 'csc.exe'),
  ].find((p) => fs.existsSync(p));
  if (!csc) return;
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-cs-rqs-'));
  try {
    const driverCs = path.join(tmpRoot, 'Driver.cs');
    const driverExe = path.join(tmpRoot, 'Driver.exe');
    const sysRoot = path.join(tmpRoot, 'sysroot');
    const mockBinDir = path.join(tmpRoot, 'mock-agy', 'resources', 'bin');
    fs.mkdirSync(mockBinDir, { recursive: true });
    const mockExe = path.join(tmpRoot, 'mock-agy', 'Antigravity.exe');
    const mockLs = path.join(mockBinDir, 'language_server.exe');
    fs.writeFileSync(mockExe, 'stub', 'utf8');
    const mockCid = ['1071006060591-cstest', '0000000000000000000000000.apps.', 'googleusercontent.com'].join('');
    const mockSec = ['GOCSPX', 'CsTestSecret1234567890abcdef'].join('-');
    fs.writeFileSync(mockLs, Buffer.from(`...${mockCid}***${mockSec}https://daily-cloudcode`, 'latin1'));

    fs.writeFileSync(
      driverCs,
      `using System;
using System.Reflection;
using AgyClaudeStyle;

public static class Driver {
    public static int Main() {
        var st = new AccountVaultState();
        var acc = new AccountRecordInfo();
        acc.Id = "cs_1";
        acc.Email = "cs@gmail.com";
        acc.HasSnapshot = true;
        acc.SnapshotFile = "cs.json";
        acc.Quota = new AccountQuotaInfo();
        acc.Quota.UpdatedAtMs = 1000L;
        acc.Quota.FiveHourResetAtMs = 2000L;
        acc.Quota.AvailableCredits = 300;
        st.Accounts.Add(acc);
        AccountVaultHelper.WriteVaultState(st);

        if (!AccountVaultHelper.ShouldRefreshOnWakeOrMenu(3000L)) throw new Exception("expected reset-due true");

        var resolveMethod = typeof(AccountVaultHelper).GetMethod("ResolveOAuthCandidatePairs", BindingFlags.NonPublic | BindingFlags.Static);
        var pairs = resolveMethod.Invoke(null, new object[] { st, true }) as System.Collections.IList;
        if (pairs == null || pairs.Count == 0) throw new Exception("expected discovered OAuth pair");

        string sampleJson = "{\\"groups\\":[{\\"displayName\\":\\"Gemini Models\\",\\"buckets\\":[{\\"bucketId\\":\\"gemini-5h\\",\\"window\\":\\"5h\\",\\"remainingFraction\\":0.885,\\"resetTime\\":\\"2026-12-06T12:00:00Z\\"},{\\"bucketId\\":\\"gemini-weekly\\",\\"window\\":\\"weekly\\",\\"remainingFraction\\":0.92,\\"resetTime\\":\\"2026-12-12T12:00:00Z\\"}]},{\\"displayName\\":\\"Claude and GPT models\\",\\"buckets\\":[{\\"bucketId\\":\\"3p-5h\\",\\"window\\":\\"5h\\",\\"remainingFraction\\":1.0,\\"resetTime\\":\\"2026-12-06T12:30:00Z\\"},{\\"bucketId\\":\\"3p-weekly\\",\\"window\\":\\"weekly\\",\\"remainingFraction\\":0.75,\\"resetTime\\":\\"2026-12-10T12:00:00Z\\"}]}]}";
        var parseMethod = typeof(AccountVaultHelper).GetMethod("ParseQuotaSummaryResponse", BindingFlags.NonPublic | BindingFlags.Static);
        object[] args = new object[] { sampleJson, acc, 50000L, null };
        bool ok = (bool)parseMethod.Invoke(null, args);
        if (!ok) throw new Exception("ParseQuotaSummaryResponse returned false");
        var parsedQ = (AccountQuotaInfo)args[3];
        if (parsedQ.Groups.Count != 2) throw new Exception("expected 2 groups");
        if (Math.Abs(parsedQ.FiveHourPct.Value - 88.5) > 0.1 || Math.Abs(parsedQ.WeeklyPct.Value - 92.0) > 0.1) throw new Exception("unexpected pct");
        if (!parsedQ.AvailableCredits.HasValue || parsedQ.AvailableCredits.Value != 300) throw new Exception("credits lost");

        Console.WriteLine("CS_RQS_OK");
        return 0;
    }
}`,
      'utf8'
    );
    execFileSync(
      csc,
      [
        '/nologo',
        '/utf8output',
        '/platform:x64',
        `/out:${driverExe}`,
        '/r:System.dll',
        '/r:System.Core.dll',
        '/r:System.Net.Http.dll',
        path.join(ROOT_DIR, 'installer', 'common', 'MiniJson.cs'),
        path.join(ROOT_DIR, 'installer', 'common', 'AccountVaultHelper.cs'),
        driverCs,
      ],
      { stdio: 'pipe' }
    );
    const out = execFileSync(driverExe, [], {
      env: { ...process.env, AGY_CS_TEST_SYSTEM_ROOT: sysRoot, AGY_PET_ANTIGRAVITY_EXE: mockExe },
      encoding: 'utf8',
    });
    assert.match(out, /CS_RQS_OK/);
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});

test('fallback live quota update preserves existing OAuth dual-pool weekly quotas and heals mislabeled 5h windows (JS & C#)', () => {
  const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'agy-pet-dual-guard-'));
  try {
    const email = 'active-dual@gmail.com';
    const future4h = Math.floor(Date.now() / 1000) + 4 * 3600;
    const future4d = Math.floor(Date.now() / 1000) + 96 * 3600;
    vault.writeVaultState(
      {
        version: 1,
        activeEmail: email,
        accounts: [
          {
            id: vault.sanitizeAccountId(email),
            email,
            hasSnapshot: true,
            snapshotFile: 'snap.json',
            quota: {
              updatedAtMs: Date.now() - 10000,
              source: 'oauth',
              fiveHourPct: 90,
              fiveHourResetAtMs: future4h * 1000,
              weeklyPct: 22.5,
              weeklyResetAtMs: future4d * 1000,
              groups: [
                {
                  name: 'Gemini Models',
                  b5hPct: 90,
                  b5hResetAtMs: future4h * 1000,
                  bWeekPct: 22.5,
                  bWeekResetAtMs: future4d * 1000,
                  effectivePct: 22.5,
                },
                {
                  name: 'Claude and GPT models',
                  b5hPct: 100,
                  b5hResetAtMs: future4h * 1000,
                  bWeekPct: 80,
                  bWeekResetAtMs: future4d * 1000,
                  effectivePct: 80,
                },
              ],
            },
          },
        ],
      },
      { testRoot: tmpRoot, platform: 'win32' }
    );

    // Simulate 2.39.0 fallback live update (only 5h window, plus one legacy-style mislabeled 4h bWeek)
    const updated = vault.updateAccountQuotaFromLive(
      {
        email,
        fallbackOnly: true,
        groups: [
          { groupName: 'Gemini 4 Neon', b5h: { remainingPct: 66.7, resetSeconds: future4h }, bWeek: null, effectiveRemainingPct: 66.7 },
          { groupName: 'Claude Opus 5.5', b5h: null, bWeek: { remainingPct: 98.0, resetSeconds: future4h + 1800 }, effectiveRemainingPct: 98.0 },
        ],
      },
      { testRoot: tmpRoot, platform: 'win32' }
    );
    assert.equal(updated.quota.groups.length, 2);
    assert.equal(updated.quota.groups[0].b5hPct, 66.7);
    assert.equal(updated.quota.groups[0].bWeekPct, 22.5, 'must preserve existing Gemini weekly quota');
    assert.equal(updated.quota.groups[1].b5hPct, 98.0, 'must reclassify <=6h window into Claude 5h bucket');
    assert.equal(updated.quota.groups[1].bWeekPct, 80, 'must preserve existing Claude weekly quota');
    assert.equal(updated.quota.fiveHourPct, 66.7);
    assert.equal(updated.quota.weeklyPct, 22.5);

    if (process.platform === 'win32') {
      const winDir = process.env.WINDIR || 'C:\\Windows';
      const csc = [
        path.join(winDir, 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe'),
        path.join(winDir, 'Microsoft.NET', 'Framework', 'v4.0.30319', 'csc.exe'),
      ].find((p) => fs.existsSync(p));
      if (csc) {
        const driverCs = path.join(tmpRoot, 'DualGuardDriver.cs');
        const driverExe = path.join(tmpRoot, 'DualGuardDriver.exe');
        fs.writeFileSync(
          driverCs,
          `using System;
using System.Collections.Generic;
using AgyClaudeStyle;
class Program {
    static int Main() {
        long now = AccountVaultHelper.NowMs();
        long f4h = now + 4L * 3600L * 1000L;
        long f4d = now + 96L * 3600L * 1000L;
        var st = AccountVaultHelper.ReadVaultState();
        var acc = st.Accounts[0];
        if (!AccountVaultHelper.HasCompleteDualPoolQuota(acc.Quota, now)) throw new Exception("expected complete dual pool");

        var payload = new Dictionary<string, object>(StringComparer.Ordinal);
        payload["email"] = "${email}";
        payload["fallbackOnly"] = true;
        var g1 = new Dictionary<string, object>(StringComparer.Ordinal);
        g1["groupName"] = "Gemini 4 Neon";
        g1["b5h"] = new Dictionary<string, object>(StringComparer.Ordinal) { { "remainingPct", 61.5 }, { "resetAtMs", f4h } };
        var g2 = new Dictionary<string, object>(StringComparer.Ordinal);
        g2["groupName"] = "Claude Opus 5.5";
        g2["bWeek"] = new Dictionary<string, object>(StringComparer.Ordinal) { { "remainingPct", 95.0 }, { "resetAtMs", f4h } };
        payload["groups"] = new List<object> { g1, g2 };
        AccountVaultHelper.UpdateAccountQuotaFromLive(payload);

        var after = AccountVaultHelper.ReadVaultState().Accounts[0];
        if (after.Quota.Groups.Count != 2) throw new Exception("expected 2 dual pool groups preserved");
        if (Math.Abs(after.Quota.Groups[0].B5hPct.Value - 61.5) > 0.1 || Math.Abs(after.Quota.Groups[0].BWeekPct.Value - 22.5) > 0.1)
            throw new Exception("Gemini dual pool mismatch");
        if (Math.Abs(after.Quota.Groups[1].B5hPct.Value - 95.0) > 0.1 || Math.Abs(after.Quota.Groups[1].BWeekPct.Value - 80.0) > 0.1)
            throw new Exception("Claude dual pool mismatch");

        // Now simulate corrupted single-bucket live record: ShouldRefreshOnWakeOrMenu must return true to heal via OAuth
        after.Quota.Groups.Clear();
        var badG = new AccountQuotaGroupInfo();
        badG.Name = "Gemini 4 Neon";
        badG.BWeekPct = 66.7;
        badG.BWeekResetAtMs = f4h;
        after.Quota.Groups.Add(badG);
        var stMut = AccountVaultHelper.ReadVaultState();
        stMut.Accounts[0] = after;
        AccountVaultHelper.WriteVaultState(stMut);
        if (!AccountVaultHelper.ShouldRefreshOnWakeOrMenu(now)) throw new Exception("corrupted dual pool must trigger wake/menu OAuth heal");
        return 0;
    }
}`,
          'utf8'
        );
        execFileSync(
          csc,
          [
            '/nologo',
            '/utf8output',
            '/platform:x64',
            `/out:${driverExe}`,
            '/r:System.dll',
            '/r:System.Core.dll',
            '/r:System.Net.Http.dll',
            path.join(ROOT_DIR, 'installer', 'common', 'MiniJson.cs'),
            path.join(ROOT_DIR, 'installer', 'common', 'AccountVaultHelper.cs'),
            driverCs,
          ],
          { stdio: 'pipe' }
        );
        execFileSync(driverExe, [], {
          env: { ...process.env, AGY_CS_TEST_SYSTEM_ROOT: tmpRoot },
          encoding: 'utf8',
        });
      }
    }
  } finally {
    fs.rmSync(tmpRoot, { recursive: true, force: true });
  }
});
