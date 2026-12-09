// Account vault, state.vscdb snapshot/switch, Cockpit read-only sync, and quota scheduling for AGY Pet.
// Uses Node >= 22 built-in modules only (node:fs, node:path, node:os, node:crypto, node:sqlite).
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const AUTH_STATE_KEYS = [
  'antigravityAuthStatus',
  'antigravityUnifiedStateSync.oauthToken',
  'antigravityUnifiedStateSync.userStatus',
  'antigravityUnifiedStateSync.modelCredits',
  'jetskiStateSync.agentManagerInitState',
  'antigravity.profileUrl',
];

const DEFAULT_VAULT_STATE = {
  version: 1,
  autoSwitchEnabled: true,
  priorityReturnEnabled: true,
  autoResumeEnabled: true,
  autoSwitchThresholdPct: 5,
  autoSwitchCooldownSec: 90,
  lastSwitchAtMs: 0,
  activeEmail: '',
  oauthClientId: '',
  oauthClientSecret: '',
  accounts: [],
};

function getDatabaseSync() {
  return require('node:sqlite').DatabaseSync;
}

function resolveSystemPaths(opts = {}) {
  const testRoot = opts.testRoot || process.env.AGY_CS_TEST_SYSTEM_ROOT || '';
  const platform = opts.platform || process.platform;
  const homeDir = testRoot ? path.resolve(testRoot) : os.homedir();
  const appData = testRoot
    ? platform === 'darwin'
      ? path.join(homeDir, 'Library', 'Application Support')
      : platform === 'win32'
      ? path.join(homeDir, 'AppData', 'Roaming')
      : path.join(homeDir, '.config')
    : platform === 'darwin'
    ? path.join(homeDir, 'Library', 'Application Support')
    : platform === 'win32'
    ? process.env.APPDATA || path.join(homeDir, 'AppData', 'Roaming')
    : process.env.XDG_CONFIG_HOME || path.join(homeDir, '.config');

  const vaultDir = opts.vaultDir || path.join(appData, 'agy-pet', 'accounts');
  const vscdbPath =
    opts.vscdbPath ||
    process.env.AGY_PET_VSCDB_PATH ||
    path.join(appData, 'Antigravity', 'User', 'globalStorage', 'state.vscdb');
  const cockpitDir = opts.cockpitDir || path.join(homeDir, '.antigravity_cockpit');
  return { homeDir, appData, vaultDir, vscdbPath, cockpitDir };
}

function writeFileAtomic(filePath, content) {
  const dir = path.dirname(filePath);
  fs.mkdirSync(dir, { recursive: true });
  const tmpPath = path.join(dir, `.${path.basename(filePath)}.tmp.${process.pid}.${Date.now()}`);
  try {
    fs.writeFileSync(tmpPath, content, 'utf8');
    fs.renameSync(tmpPath, filePath);
  } catch (err) {
    try {
      if (fs.existsSync(tmpPath)) fs.unlinkSync(tmpPath);
    } catch {}
    throw err;
  }
}

function sanitizeAccountId(email) {
  const clean = String(email || '')
    .trim()
    .toLowerCase();
  const slug = clean.replace(/[^a-z0-9]+/g, '_').replace(/^_+|_+$/g, '').slice(0, 32) || 'account';
  const hash = crypto.createHash('sha1').update(clean).digest('hex').slice(0, 8);
  return `${slug}_${hash}`;
}

function readVarint(buf, state) {
  let val = 0n;
  let shift = 0n;
  while (state.off < buf.length) {
    const b = BigInt(buf[state.off++]);
    val |= (b & 0x7fn) << shift;
    if ((b & 0x80n) === 0n) break;
    shift += 7n;
  }
  return val;
}

function parseProtoFields(buf) {
  const fields = [];
  const state = { off: 0 };
  while (state.off < buf.length) {
    const key = Number(readVarint(buf, state));
    const field = key >>> 3;
    const wire = key & 7;
    if (field === 0) break;
    if (wire === 0) {
      fields.push({ field, wire, value: readVarint(buf, state) });
    } else if (wire === 2) {
      const len = Number(readVarint(buf, state));
      if (len < 0 || state.off + len > buf.length) break;
      const slice = buf.subarray(state.off, state.off + len);
      state.off += len;
      fields.push({ field, wire, value: slice });
    } else if (wire === 5) {
      if (state.off + 4 > buf.length) break;
      state.off += 4;
    } else if (wire === 1) {
      if (state.off + 8 > buf.length) break;
      state.off += 8;
    } else {
      break;
    }
  }
  return fields;
}

function decodeOAuthTokenBundle(b64Value) {
  const result = { accessToken: '', refreshToken: '', tokenType: 'Bearer', expirySec: 0 };
  if (!b64Value || typeof b64Value !== 'string') return result;
  try {
    const outerBuf = Buffer.from(b64Value.trim(), 'base64');
    for (const entry of parseProtoFields(outerBuf)) {
      if (entry.field !== 1 || entry.wire !== 2) continue;
      let keyName = '';
      let innerStrB64 = '';
      for (const kv of parseProtoFields(entry.value)) {
        if (kv.field === 1 && kv.wire === 2) keyName = kv.value.toString('utf8');
        if (kv.field === 2 && kv.wire === 2) {
          for (const wrapped of parseProtoFields(kv.value)) {
            if (wrapped.field === 1 && wrapped.wire === 2) {
              innerStrB64 = wrapped.value.toString('utf8');
            }
          }
        }
      }
      if (keyName === 'oauthTokenInfoSentinelKey' && innerStrB64) {
        const innerBuf = Buffer.from(innerStrB64.trim(), 'base64');
        for (const f of parseProtoFields(innerBuf)) {
          if (f.field === 1 && f.wire === 2) result.accessToken = f.value.toString('utf8');
          if (f.field === 2 && f.wire === 2) result.tokenType = f.value.toString('utf8') || 'Bearer';
          if (f.field === 3 && f.wire === 2) result.refreshToken = f.value.toString('utf8');
          if (f.field === 4 && f.wire === 2) {
            for (const tf of parseProtoFields(f.value)) {
              if (tf.field === 1 && tf.wire === 0) result.expirySec = Number(tf.value);
            }
          }
        }
      }
    }
  } catch {}
  return result;
}

function parseAuthStatusJson(raw) {
  if (!raw || typeof raw !== 'string') return null;
  try {
    const obj = JSON.parse(raw);
    if (!obj || typeof obj !== 'object') return null;
    const email = String(obj.email || '').trim().toLowerCase();
    if (!email) return null;
    return {
      email,
      name: String(obj.name || '').trim(),
      apiKey: String(obj.apiKey || '').trim(),
    };
  } catch {
    return null;
  }
}

function readVaultState(opts = {}) {
  const { vaultDir } = resolveSystemPaths(opts);
  const indexPath = path.join(vaultDir, 'accounts.json');
  try {
    const raw = JSON.parse(fs.readFileSync(indexPath, 'utf8'));
    return {
      ...DEFAULT_VAULT_STATE,
      ...(raw && typeof raw === 'object' ? raw : {}),
      accounts: Array.isArray(raw?.accounts) ? raw.accounts : [],
    };
  } catch {
    return { ...DEFAULT_VAULT_STATE, accounts: [] };
  }
}

function writeVaultState(state, opts = {}) {
  const { vaultDir } = resolveSystemPaths(opts);
  const indexPath = path.join(vaultDir, 'accounts.json');
  const next = {
    ...DEFAULT_VAULT_STATE,
    ...(state || {}),
    accounts: Array.isArray(state?.accounts) ? state.accounts : [],
  };
  writeFileAtomic(indexPath, JSON.stringify(next, null, 2) + '\n');
  return next;
}

function decodedTextDeep(b64, depth = 0) {
  if (!b64 || depth > 3) return '';
  try {
    const s = Buffer.from(String(b64), 'base64').toString('latin1');
    let out = s + '\n';
    for (const m of s.match(/[A-Za-z0-9+/=]{40,}/g) || []) out += decodedTextDeep(m, depth + 1);
    return out;
  } catch {
    return '';
  }
}

const IDENTITY_ITEM_KEYS = [
  'antigravityUnifiedStateSync.userStatus',
  'antigravityUnifiedStateSync.modelCredits',
  'jetskiStateSync.agentManagerInitState',
];

// 剔除“明确属于其他账号”的身份项，避免快照/切号串号导致界面显示错账号
function stripForeignIdentityItems(items, email) {
  const out = { ...(items || {}) };
  const em = String(email || '').toLowerCase();
  if (!em) return out;
  const auth = parseAuthStatusJson(out.antigravityAuthStatus);
  if (auth && auth.email && String(auth.email).toLowerCase() !== em) delete out.antigravityAuthStatus;
  for (const k of IDENTITY_ITEM_KEYS) {
    if (out[k] == null) continue;
    const text = decodedTextDeep(out[k]).toLowerCase();
    if (/[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}/.test(text) && !text.includes(em)) delete out[k];
  }
  return out;
}

function readVscdbAuthItems(vscdbPath) {
  if (!vscdbPath || !fs.existsSync(vscdbPath)) return null;
  const DatabaseSync = getDatabaseSync();
  const db = new DatabaseSync(vscdbPath, { readOnly: true });
  try {
    const placeholders = AUTH_STATE_KEYS.map(() => '?').join(', ');
    const rows = db.prepare(`SELECT key, value FROM ItemTable WHERE key IN (${placeholders})`).all(...AUTH_STATE_KEYS);
    const items = {};
    for (const r of rows) {
      if (r && typeof r.key === 'string' && r.value != null) {
        items[r.key] = String(r.value);
      }
    }
    return items;
  } finally {
    db.close();
  }
}

function writeVscdbAuthItems(vscdbPath, items) {
  if (!vscdbPath || !fs.existsSync(vscdbPath)) {
    throw new Error(`未找到 state.vscdb: ${vscdbPath}`);
  }
  const bakPath = `${vscdbPath}.agy-pet.bak`;
  try {
    fs.copyFileSync(vscdbPath, bakPath);
  } catch {}
  const DatabaseSync = getDatabaseSync();
  const db = new DatabaseSync(vscdbPath);
  try {
    db.exec('BEGIN IMMEDIATE');
    const upsert = db.prepare('INSERT OR REPLACE INTO ItemTable (key, value) VALUES (?, ?)');
    const del = db.prepare('DELETE FROM ItemTable WHERE key = ?');
    for (const k of AUTH_STATE_KEYS) {
      if (items && Object.prototype.hasOwnProperty.call(items, k) && items[k] != null) {
        upsert.run(k, String(items[k]));
      } else {
        del.run(k);
      }
    }
    db.exec('COMMIT');
  } catch (err) {
    try {
      db.exec('ROLLBACK');
    } catch {}
    throw err;
  } finally {
    db.close();
  }
}

function captureCurrentAccount(opts = {}) {
  const paths = resolveSystemPaths(opts);
  const items = readVscdbAuthItems(paths.vscdbPath);
  if (!items) return { ok: false, reason: 'vscdb-not-found' };
  const authInfo = parseAuthStatusJson(items.antigravityAuthStatus);
  if (!authInfo || !authInfo.email) return { ok: false, reason: 'no-active-account' };

  const nowMs = Number(opts.nowMs || Date.now());
  const id = sanitizeAccountId(authInfo.email);
  const snapshotFile = `${id}.json`;
  const snapshotPath = path.join(paths.vaultDir, snapshotFile);

  writeFileAtomic(
    snapshotPath,
    JSON.stringify(
      {
        version: 1,
        email: authInfo.email,
        name: authInfo.name,
        capturedAtMs: nowMs,
        items: stripForeignIdentityItems(items, authInfo.email),
      },
      null,
      2
    ) + '\n'
  );

  const state = readVaultState(opts);
  const idx = state.accounts.findIndex(
    (a) => String(a.email || '').toLowerCase() === authInfo.email
  );
  const existing = idx >= 0 ? state.accounts[idx] : {};
  const record = {
    ...existing,
    id,
    email: authInfo.email,
    name: authInfo.name || existing.name || authInfo.email.split('@')[0],
    hasSnapshot: true,
    snapshotFile,
    capturedAtMs: nowMs,
    lastUsedAtMs: nowMs,
  };
  if (idx >= 0) state.accounts[idx] = record;
  else state.accounts.push(record);
  state.activeEmail = authInfo.email;
  writeVaultState(state, opts);
  return { ok: true, account: record, state };
}

function updateAccountQuotaFromLive(payload, opts = {}) {
  let email = String(payload?.email || '').trim().toLowerCase();
  if (!email) {
    try {
      const paths = resolveSystemPaths(opts);
      const items = readVscdbAuthItems(paths.vscdbPath);
      const auth = parseAuthStatusJson(items?.antigravityAuthStatus);
      if (auth?.email) email = auth.email;
    } catch {}
  }
  if (!email) return null;
  const nowMs = Number(opts.nowMs || Date.now());
  const state = readVaultState(opts);
  const idx = state.accounts.findIndex((a) => String(a.email || '').toLowerCase() === email);
  const existing = idx >= 0 ? state.accounts[idx] : { id: sanitizeAccountId(email), email, hasSnapshot: false };

  const rawGroups = Array.isArray(payload?.groups) ? payload.groups : [];
  const parsedGroups = rawGroups.map((g) => {
    let b5hPct = typeof g?.b5h?.remainingPct === 'number' ? Math.round(g.b5h.remainingPct * 10) / 10 : null;
    const b5hSec = Number(g?.b5h?.resetSeconds || 0);
    let b5hResetAtMs = b5hSec > 0 ? b5hSec * 1000 : Number(g?.b5h?.resetAtMs || 0);
    let bWeekPct = typeof g?.bWeek?.remainingPct === 'number' ? Math.round(g.bWeek.remainingPct * 10) / 10 : null;
    const bWeekSec = Number(g?.bWeek?.resetSeconds || 0);
    let bWeekResetAtMs = bWeekSec > 0 ? bWeekSec * 1000 : Number(g?.bWeek?.resetAtMs || 0);
    // Repair single-bucket fallback payloads that mistakenly placed <=6h 5h-window quota into bWeek.
    if (b5hPct == null && bWeekPct != null && bWeekResetAtMs > nowMs && bWeekResetAtMs - nowMs <= 6 * 3600 * 1000) {
      b5hPct = bWeekPct;
      b5hResetAtMs = bWeekResetAtMs;
      bWeekPct = null;
      bWeekResetAtMs = 0;
    }
    const eff =
      typeof g?.effectiveRemainingPct === 'number'
        ? Math.round(g.effectiveRemainingPct * 10) / 10
        : b5hPct ?? bWeekPct ?? 0;
    return {
      name: String(g?.groupName || g?.name || ''),
      b5hPct,
      b5hResetAtMs,
      bWeekPct,
      bWeekResetAtMs,
      effectivePct: eff,
    };
  });

  const hasFullDualGroup = parsedGroups.some((g) => g.b5hPct != null && g.bWeekPct != null);
  const isPartialLive = Boolean(payload?.fallbackOnly) || !hasFullDualGroup;
  const prevGroups = Array.isArray(existing.quota?.groups) ? existing.quota.groups : [];
  const prevHasDual = prevGroups.some(
    (g) =>
      g &&
      typeof g.b5hPct === 'number' &&
      typeof g.bWeekPct === 'number' &&
      !(g.bWeekResetAtMs > nowMs && g.bWeekResetAtMs - nowMs <= 6 * 3600 * 1000)
  );

  let groups = parsedGroups;
  if (isPartialLive && prevHasDual) {
    // Merge live 5h/partial observations into existing dual-pool groups without erasing OAuth weekly quotas.
    let gem5 = null;
    let gem5R = 0;
    let gemW = null;
    let gemWR = 0;
    let cl5 = null;
    let cl5R = 0;
    let clW = null;
    let clWR = 0;
    for (const g of parsedGroups) {
      const gn = String(g.name || '').toLowerCase();
      const isClaude = gn.includes('claude') || gn.includes('gpt') || gn.includes('opus') || gn.includes('sonnet') || gn.includes('3p');
      const isGem = !isClaude && (gn.includes('gemini') || gn.includes('argon') || gn.includes('neon') || gn.includes('carbon') || gn.includes('hydrogen'));
      if (isGem) {
        if (g.b5hPct != null && (gem5 == null || g.b5hPct < gem5)) {
          gem5 = g.b5hPct;
          gem5R = g.b5hResetAtMs;
        }
        if (g.bWeekPct != null && (gemW == null || g.bWeekPct < gemW)) {
          gemW = g.bWeekPct;
          gemWR = g.bWeekResetAtMs;
        }
      } else if (isClaude) {
        if (g.b5hPct != null && (cl5 == null || g.b5hPct < cl5)) {
          cl5 = g.b5hPct;
          cl5R = g.b5hResetAtMs;
        }
        if (g.bWeekPct != null && (clW == null || g.bWeekPct < clW)) {
          clW = g.bWeekPct;
          clWR = g.bWeekResetAtMs;
        }
      }
    }
    groups = prevGroups.map((og) => {
      if (!og) return og;
      const gn = String(og.name || '').toLowerCase();
      const copy = { ...og };
      if (gn.includes('gemini')) {
        if (gem5 != null) {
          copy.b5hPct = gem5;
          if (gem5R > 0) copy.b5hResetAtMs = gem5R;
        }
        if (gemW != null) {
          copy.bWeekPct = gemW;
          if (gemWR > 0) copy.bWeekResetAtMs = gemWR;
        }
      } else if (gn.includes('claude') || gn.includes('gpt') || gn.includes('3p')) {
        if (cl5 != null) {
          copy.b5hPct = cl5;
          if (cl5R > 0) copy.b5hResetAtMs = cl5R;
        }
        if (clW != null) {
          copy.bWeekPct = clW;
          if (clWR > 0) copy.bWeekResetAtMs = clWR;
        }
      }
      const pList = [copy.b5hPct, copy.bWeekPct].filter((v) => typeof v === 'number');
      if (pList.length > 0) copy.effectivePct = Math.min(...pList);
      return copy;
    });
  }

  const primary5h = groups.find((g) => g.b5hPct != null) || null;
  const primaryWeek = groups.find((g) => g.bWeekPct != null) || null;
  const existingWeeklyValid =
    typeof existing.quota?.weeklyPct === 'number' &&
    !(existing.quota.weeklyResetAtMs > nowMs && existing.quota.weeklyResetAtMs - nowMs <= 6 * 3600 * 1000);

  const updated = {
    ...existing,
    email,
    name: String(payload?.name || existing.name || email.split('@')[0]),
    planName: String(payload?.planName || existing.planName || ''),
    tierName: String(payload?.tierName || existing.tierName || ''),
    lastUsedAtMs: nowMs,
    quota: {
      updatedAtMs: nowMs,
      source: 'live',
      fiveHourPct: primary5h ? primary5h.b5hPct : existing.quota?.fiveHourPct ?? null,
      fiveHourResetAtMs: primary5h ? primary5h.b5hResetAtMs : existing.quota?.fiveHourResetAtMs ?? 0,
      weeklyPct: primaryWeek ? primaryWeek.bWeekPct : existingWeeklyValid ? existing.quota.weeklyPct : null,
      weeklyResetAtMs: primaryWeek ? primaryWeek.bWeekResetAtMs : existingWeeklyValid ? existing.quota.weeklyResetAtMs : 0,
      availableCredits:
        typeof payload?.availableCredits === 'number' && Number.isFinite(payload.availableCredits) && payload.availableCredits >= 0
          ? payload.availableCredits
          : existing.quota?.availableCredits ?? null,
      groups,
    },
  };
  if (idx >= 0) state.accounts[idx] = updated;
  else state.accounts.push(updated);
  state.activeEmail = email;
  writeVaultState(state, opts);
  return updated;
}

function syncFromCockpitLocal(opts = {}) {
  const paths = resolveSystemPaths(opts);
  const adbPath = path.join(paths.cockpitDir, 'antigravity_accounts.sqlite');
  const qdbPath = path.join(paths.cockpitDir, 'platform-quota-history-v1.sqlite');
  if (!fs.existsSync(adbPath) && !fs.existsSync(qdbPath)) {
    return { ok: false, reason: 'cockpit-not-found', syncedCount: 0 };
  }

  const DatabaseSync = getDatabaseSync();
  const state = readVaultState(opts);
  const idToEmail = new Map();
  const idToCreatedAt = new Map();
  let touched = 0;

  if (fs.existsSync(adbPath)) {
    const adb = new DatabaseSync(adbPath, { readOnly: true });
    try {
      let rows;
      try {
        rows = adb.prepare('SELECT account_id, email, name, plan_type, last_used, created_at FROM summaries').all();
      } catch {
        rows = adb.prepare('SELECT account_id, email, name, plan_type, last_used FROM summaries').all();
      }
      for (const r of rows) {
        const email = String(r.email || '').trim().toLowerCase();
        if (!email) continue;
        const aid = String(r.account_id);
        idToEmail.set(aid, email);
        if (Number(r.created_at || 0) > 0) idToCreatedAt.set(aid, Number(r.created_at));
        const idx = state.accounts.findIndex((a) => String(a.email || '').toLowerCase() === email);
        if (idx >= 0) {
          state.accounts[idx] = {
            ...state.accounts[idx],
            cockpitAccountId: aid,
            name: state.accounts[idx].name || String(r.name || email.split('@')[0]),
            planName: state.accounts[idx].planName || String(r.plan_type || ''),
          };
        } else {
          state.accounts.push({
            id: sanitizeAccountId(email),
            cockpitAccountId: aid,
            email,
            name: String(r.name || email.split('@')[0]),
            planName: String(r.plan_type || ''),
            tierName: String(r.plan_type || ''),
            hasSnapshot: false,
            snapshotFile: '',
            capturedAtMs: 0,
            lastUsedAtMs: Number(r.last_used || 0),
            quota: null,
          });
        }
        touched++;
      }
    } finally {
      adb.close();
    }
  }

  if (fs.existsSync(qdbPath) && idToEmail.size > 0) {
    const qdb = new DatabaseSync(qdbPath, { readOnly: true });
    try {
      const STALE_POOL_GAP_MS = 600000;
      const gemModelMetrics = ['gemini-4-neon-high', 'gemini-4-hydrogen-high', 'gemini-3-flash'];
      const clModelMetrics = ['claude-opus-5-5-high', 'claude-sonnet-5-5-high', 'claude-opus-4-6-thinking'];
      let usedFastPath = false;

      if (idToCreatedAt.size > 0) {
        let seekStmt = null;
        try {
          seekStmt = qdb.prepare(
            `SELECT observed_at, remaining, reset_at FROM quota_observations
             WHERE platform = 'antigravity' AND account_id = ? AND account_created_at = ? AND metric = ?
             ORDER BY observed_at DESC LIMIT 1`
          );
        } catch {}
        if (seekStmt) {
          for (const [aid, email] of idToEmail.entries()) {
            const cAt = idToCreatedAt.get(aid) || 0;
            if (!cAt) continue;
            const idx = state.accounts.findIndex((a) => String(a.email || '').toLowerCase() === email);
            if (idx < 0) continue;

            let g5 = seekStmt.get(aid, cAt, 'gemini-5h') || null;
            let gW = seekStmt.get(aid, cAt, 'gemini-weekly') || null;
            let t5 = seekStmt.get(aid, cAt, '3p-5h') || null;
            let tW = seekStmt.get(aid, cAt, '3p-weekly') || null;

            let gmBest = null;
            for (const m of gemModelMetrics) {
              const r = seekStmt.get(aid, cAt, m);
              if (r && (!gmBest || Number(r.observed_at) > Number(gmBest.observed_at))) gmBest = r;
            }
            if (gmBest && (!g5 || Number(gmBest.observed_at) - Number(g5.observed_at) > STALE_POOL_GAP_MS)) {
              g5 = gmBest;
            }
            if (gmBest && gW && Number(gmBest.observed_at) - Number(gW.observed_at) > STALE_POOL_GAP_MS && Number(gW.reset_at || 0) > 0 && Number(gW.reset_at) <= Number(gmBest.observed_at)) {
              gW = { observed_at: gmBest.observed_at, remaining: 100, reset_at: 0 };
            }

            let cmBest = null;
            for (const m of clModelMetrics) {
              const r = seekStmt.get(aid, cAt, m);
              if (r && (!cmBest || Number(r.observed_at) > Number(cmBest.observed_at))) cmBest = r;
            }
            if (cmBest && (!t5 || Number(cmBest.observed_at) - Number(t5.observed_at) > STALE_POOL_GAP_MS)) {
              t5 = cmBest;
            }
            if (cmBest && tW && Number(cmBest.observed_at) - Number(tW.observed_at) > STALE_POOL_GAP_MS && Number(tW.reset_at || 0) > 0 && Number(tW.reset_at) <= Number(cmBest.observed_at)) {
              tW = { observed_at: cmBest.observed_at, remaining: 100, reset_at: 0 };
            }

            if (!g5 && !gW && !t5 && !tW) continue;
            usedFastPath = true;

            const maxObsMs = Math.max(
              Number(g5?.observed_at || 0),
              Number(gW?.observed_at || 0),
              Number(t5?.observed_at || 0),
              Number(tW?.observed_at || 0)
            );
            const oldQ = state.accounts[idx].quota;
            const existingObsMs = Number(oldQ?.updatedAtMs || 0);
            if (oldQ?.source === 'live' && existingObsMs >= maxObsMs && existingObsMs > 0) continue;
            if (existingObsMs > maxObsMs) continue;

            const primary5h = g5 || t5 || null;
            const primaryW = gW || tW || null;
            const cleanGroups = [];
            if (g5 || gW) {
              cleanGroups.push({
                name: 'Gemini Models',
                b5hPct: g5 ? Number(g5.remaining) : null,
                b5hResetAtMs: g5 ? Number(g5.reset_at || 0) : 0,
                bWeekPct: gW ? Number(gW.remaining) : null,
                bWeekResetAtMs: gW ? Number(gW.reset_at || 0) : 0,
                effectivePct: g5 ? Number(g5.remaining) : Number(gW.remaining),
              });
            }
            if (t5 || tW) {
              cleanGroups.push({
                name: 'Claude and GPT models',
                b5hPct: t5 ? Number(t5.remaining) : null,
                b5hResetAtMs: t5 ? Number(t5.reset_at || 0) : 0,
                bWeekPct: tW ? Number(tW.remaining) : null,
                bWeekResetAtMs: tW ? Number(tW.reset_at || 0) : 0,
                effectivePct: t5 ? Number(t5.remaining) : Number(tW.remaining),
              });
            }

            state.accounts[idx].quota = {
              updatedAtMs: maxObsMs,
              source: 'cockpit',
              fiveHourPct: primary5h ? Number(primary5h.remaining) : null,
              fiveHourResetAtMs: primary5h ? Number(primary5h.reset_at || 0) : 0,
              weeklyPct: primaryW ? Number(primaryW.remaining) : null,
              weeklyResetAtMs: primaryW ? Number(primaryW.reset_at || 0) : 0,
              availableCredits: oldQ?.availableCredits ?? null,
              groups: cleanGroups,
            };
          }
        }
      }

      if (!usedFastPath) {
        const rows = qdb
          .prepare(
            `SELECT q.account_id, q.metric, q.label, q.observed_at, q.remaining, q.reset_at
             FROM quota_observations q
             INNER JOIN (
               SELECT account_id, metric, MAX(observed_at) AS max_obs
               FROM quota_observations
               WHERE platform = 'antigravity'
               GROUP BY account_id, metric
             ) m ON q.account_id = m.account_id AND q.metric = m.metric AND q.observed_at = m.max_obs
             WHERE q.platform = 'antigravity'`
          )
          .all();

        const byEmail = new Map();
        for (const r of rows) {
          const email = idToEmail.get(String(r.account_id));
          if (!email) continue;
          if (!byEmail.has(email)) byEmail.set(email, []);
          byEmail.get(email).push(r);
        }

        for (const [email, obsList] of byEmail.entries()) {
          const idx = state.accounts.findIndex((a) => String(a.email || '').toLowerCase() === email);
          if (idx < 0) continue;
          const maxObsMs = Math.max(...obsList.map((o) => Number(o.observed_at || 0)));
          const oldQ = state.accounts[idx].quota;
          const existingObsMs = Number(oldQ?.updatedAtMs || 0);
          if (existingObsMs >= maxObsMs && existingObsMs > 0) continue;

          const g5 = obsList.find((o) => String(o.metric || '').toLowerCase() === 'gemini-5h');
          const gW = obsList.find((o) => String(o.metric || '').toLowerCase() === 'gemini-weekly');
          const t5 = obsList.find((o) => String(o.metric || '').toLowerCase() === '3p-5h');
          const tW = obsList.find((o) => String(o.metric || '').toLowerCase() === '3p-weekly');
          const fallbackModels = obsList
            .filter((o) => {
              const m = String(o.metric || '').toLowerCase();
              const l = String(o.label || '').toLowerCase();
              return m !== 'gemini-5h' && m !== 'gemini-weekly' && m !== '3p-5h' && m !== '3p-weekly' && !m.includes('weekly') && !l.includes('weekly');
            })
            .slice(0, 8)
            .map((o) => ({
              name: String(o.label || o.metric),
              b5hPct: Number(o.remaining),
              b5hResetAtMs: Number(o.reset_at || 0),
              bWeekPct: null,
              bWeekResetAtMs: 0,
              effectivePct: Number(o.remaining),
            }));

          const primary5h = g5 || t5 || null;
          const primaryW = gW || tW || null;
          const cleanGroups = [];
          if (g5 || gW) {
            cleanGroups.push({
              name: 'Gemini Models',
              b5hPct: g5 ? Number(g5.remaining) : null,
              b5hResetAtMs: g5 ? Number(g5.reset_at || 0) : 0,
              bWeekPct: gW ? Number(gW.remaining) : null,
              bWeekResetAtMs: gW ? Number(gW.reset_at || 0) : 0,
              effectivePct: g5 ? Number(g5.remaining) : Number(gW.remaining),
            });
          }
          if (t5 || tW) {
            cleanGroups.push({
              name: 'Claude and GPT models',
              b5hPct: t5 ? Number(t5.remaining) : null,
              b5hResetAtMs: t5 ? Number(t5.reset_at || 0) : 0,
              bWeekPct: tW ? Number(tW.remaining) : null,
              bWeekResetAtMs: tW ? Number(tW.reset_at || 0) : 0,
              effectivePct: t5 ? Number(t5.remaining) : Number(tW.remaining),
            });
          }

          state.accounts[idx].quota = {
            updatedAtMs: maxObsMs,
            source: 'cockpit',
            fiveHourPct: primary5h ? Number(primary5h.remaining) : fallbackModels[0]?.effectivePct ?? null,
            fiveHourResetAtMs: primary5h ? Number(primary5h.reset_at || 0) : fallbackModels[0]?.b5hResetAtMs ?? 0,
            weeklyPct: primaryW ? Number(primaryW.remaining) : null,
            weeklyResetAtMs: primaryW ? Number(primaryW.reset_at || 0) : 0,
            availableCredits: oldQ?.availableCredits ?? null,
            groups: cleanGroups.length > 0 ? cleanGroups : fallbackModels,
          };
        }
      }
    } finally {
      qdb.close();
    }
  }

  writeVaultState(state, opts);
  return { ok: true, syncedCount: touched, state };
}

function getEffectiveQuotaView(account, nowMs = Date.now(), preferredGroup = '') {
  const q = account?.quota || null;
  if (!q) {
    return {
      fiveHourPct: null,
      fiveHourResetAtMs: 0,
      fiveHourProjectedReset: false,
      minFiveHourPct: null,
      weeklyPct: null,
      weeklyResetAtMs: 0,
      weeklyProjectedReset: false,
      effectivePct: null,
      preferredPct: null,
      source: 'unknown',
    };
  }
  const r5At = Number(q.fiveHourResetAtMs || 0);
  const r5Expired = r5At > 0 && nowMs >= r5At;
  const eff5h = r5Expired ? 100 : typeof q.fiveHourPct === 'number' ? q.fiveHourPct : null;

  const rWAt = Number(q.weeklyResetAtMs || 0);
  const rWExpired = rWAt > 0 && nowMs >= rWAt;
  const effW = rWExpired ? 100 : typeof q.weeklyPct === 'number' ? q.weeklyPct : null;

  let min5h = eff5h;
  let preferredPct = null;
  const wantGroup = String(preferredGroup || '').trim().toLowerCase();
  const isGeminiWant = wantGroup.includes('gemini');
  const isClaudeWant = wantGroup.includes('claude') || wantGroup.includes('gpt') || wantGroup.includes('3p');
  for (const g of Array.isArray(q.groups) ? q.groups : []) {
    if (typeof g?.b5hPct !== 'number') continue;
    const gName = String(g.name || '').toLowerCase();
    if (gName.includes('weekly')) continue;
    const grAt = Number(g.b5hResetAtMs || 0);
    const gEff = grAt > 0 && nowMs >= grAt ? 100 : g.b5hPct;
    if (min5h === null || gEff < min5h) min5h = gEff;
    if (wantGroup && ((isGeminiWant && gName.includes('gemini')) || (isClaudeWant && (gName.includes('claude') || gName.includes('gpt'))))) {
      preferredPct = preferredPct === null ? gEff : Math.min(preferredPct, gEff);
    }
  }

  const nums = [eff5h, effW].filter((x) => typeof x === 'number');
  const effectivePct = nums.length > 0 ? Math.min(...nums) : null;
  return {
    fiveHourPct: eff5h,
    fiveHourResetAtMs: r5Expired ? 0 : r5At,
    fiveHourProjectedReset: r5Expired,
    minFiveHourPct: min5h,
    weeklyPct: effW,
    weeklyResetAtMs: rWExpired ? 0 : rWAt,
    weeklyProjectedReset: rWExpired,
    effectivePct,
    preferredPct,
    source: q.source || 'cache',
    updatedAtMs: Number(q.updatedAtMs || 0),
  };
}

function formatResetCountdown(resetAtMs, nowMs = Date.now(), zh = true) {
  const target = Number(resetAtMs || 0);
  if (target <= 0) return '';
  const diffSec = Math.floor((target - nowMs) / 1000);
  if (diffSec <= 0) return zh ? '已重置' : 'Reset';
  const days = Math.floor(diffSec / 86400);
  const hours = Math.floor((diffSec % 86400) / 3600);
  const mins = Math.max(1, Math.floor((diffSec % 3600) / 60));
  if (days > 0) return zh ? `${days}天${hours}时后` : `${days}d${hours}h`;
  if (hours > 0) return zh ? `${hours}时${mins}分后` : `${hours}h${mins}m`;
  return zh ? `${mins}分后` : `${mins}m`;
}

function formatAccountMenuLabel(account, activeEmail, nowMs = Date.now(), zh = true) {
  const email = String(account?.email || '');
  const isActive = email.toLowerCase() === String(activeEmail || '').toLowerCase();
  const prefix = isActive ? '✓ ' : account?.hasSnapshot ? '○ ' : '◌ ';
  const tier = account?.planName || account?.tierName || '';
  const tierTag = tier ? ` [${tier}]` : '';
  const view = getEffectiveQuotaView(account, nowMs);

  const parts = [];
  if (typeof view.fiveHourPct === 'number') {
    const r5 = view.fiveHourProjectedReset
      ? zh
        ? '已重置'
        : 'Reset'
      : formatResetCountdown(view.fiveHourResetAtMs, nowMs, zh);
    parts.push(`5h ${Math.round(view.fiveHourPct)}%${r5 ? `(${r5})` : ''}`);
  }
  if (typeof view.weeklyPct === 'number') {
    const rw = view.weeklyProjectedReset
      ? zh
        ? '已重置'
        : 'Reset'
      : formatResetCountdown(view.weeklyResetAtMs, nowMs, zh);
    parts.push(`${zh ? '周' : 'W'} ${Math.round(view.weeklyPct)}%${rw ? `(${rw})` : ''}`);
  }
  const snapHint = !account?.hasSnapshot ? (zh ? ' · 点此登录录入' : ' · Click to Login') : '';
  const quotaStr = parts.length > 0 ? ` · ${parts.join(' · ')}` : zh ? ' · 暂无额度数据' : ' · No quota';
  return `${prefix}${email}${tierTag}${quotaStr}${snapHint}`;
}

function pickBestFallbackAccount(state, nowMs = Date.now(), activeGroup = '') {
  const active = String(state?.activeEmail || '').toLowerCase();
  const threshold = Math.max(0, Number(state?.autoSwitchThresholdPct ?? 5));
  const minTargetFloor = Math.max(threshold + 5, 10);
  const candidates = (state?.accounts || []).filter(
    (a) => a && a.hasSnapshot && a.snapshotFile && a.quota && String(a.email || '').toLowerCase() !== active
  );
  let best = null;
  let bestPriority = false;
  let bestScore = -1;
  for (const acc of candidates) {
    const view = getEffectiveQuotaView(acc, nowMs, activeGroup);
    if (typeof view.fiveHourPct !== 'number') continue;
    if (typeof view.weeklyPct === 'number' && view.weeklyPct < minTargetFloor) continue;
    const baseScore =
      typeof view.preferredPct === 'number'
        ? Math.min(view.preferredPct, typeof view.weeklyPct === 'number' ? view.weeklyPct : 100)
        : typeof view.effectivePct === 'number'
        ? view.effectivePct
        : view.fiveHourPct;
    if (baseScore < minTargetFloor) continue;
    if (!activeGroup && typeof view.minFiveHourPct === 'number' && view.minFiveHourPct <= threshold) continue;
    const isPrio = Boolean(acc.priority) && baseScore >= Math.max(minTargetFloor, 20);
    const isBetter =
      !best ||
      (isPrio && !bestPriority) ||
      (isPrio === bestPriority &&
        (baseScore > bestScore ||
          (baseScore === bestScore && Number(acc.lastUsedAtMs || 0) < Number(best.lastUsedAtMs || 0))));
    if (isBetter) {
      best = acc;
      bestPriority = isPrio;
      bestScore = baseScore;
    }
  }
  return best;
}

function pickRecoveredPriorityAccount(state, nowMs = Date.now(), minRecoveredPct = 50) {
  if (!state || state.autoSwitchEnabled === false || state.priorityReturnEnabled === false) return null;
  const active = String(state.activeEmail || '').toLowerCase();
  const threshold = Math.max(0, Number(state.autoSwitchThresholdPct ?? 5));
  const recoverFloor = Math.max(Number(minRecoveredPct || 50), threshold + 10);
  const minWeeklyFloor = Math.max(threshold + 10, 15);

  const activeAcc = (state.accounts || []).find(
    (a) => a && String(a.email || '').toLowerCase() === active
  );
  if (activeAcc && activeAcc.priority) {
    const av = getEffectiveQuotaView(activeAcc, nowMs);
    if (typeof av.fiveHourPct !== 'number' || av.fiveHourPct > threshold) return null;
  }

  let best = null;
  let best5h = -1;
  let bestW = -1;
  for (const acc of state.accounts || []) {
    if (!acc || !acc.priority || !acc.hasSnapshot || !acc.snapshotFile || !acc.quota) continue;
    if (String(acc.email || '').toLowerCase() === active) continue;
    const view = getEffectiveQuotaView(acc, nowMs);
    if (typeof view.fiveHourPct !== 'number') continue;
    if (view.fiveHourPct < recoverFloor && !view.fiveHourProjectedReset) continue;
    if (view.fiveHourPct <= threshold) continue;
    if (typeof view.weeklyPct !== 'number' || view.weeklyPct < minWeeklyFloor) continue;
    if (typeof view.minFiveHourPct === 'number' && view.minFiveHourPct <= threshold) continue;
    const wScore = view.weeklyPct;
    if (
      !best ||
      view.fiveHourPct > best5h ||
      (view.fiveHourPct === best5h &&
        (wScore > bestW || (wScore === bestW && Number(acc.lastUsedAtMs || 0) < Number(best.lastUsedAtMs || 0))))
    ) {
      best = acc;
      best5h = view.fiveHourPct;
      bestW = wScore;
    }
  }
  return best;
}

const AIDEV_QUOTA_USER_AGENT =
  process.platform === 'darwin'
    ? 'antigravity/2.38.0 (aidev_client; os_type=darwin; arch=arm64; cl=1003475615)'
    : 'antigravity/2.38.0 (aidev_client; os_type=windows; arch=amd64; cl=1003475615)';
const oauthAccessTokenCache = new Map();
let discoveredOAuthPairsCache = null;

function parseWinCredBlob(blobBase64) {
  if (!blobBase64 || typeof blobBase64 !== 'string') return null;
  try {
    const raw = Buffer.from(blobBase64, 'base64');
    let text = raw.toString('utf8').replace(/^\uFEFF/, '').trim();
    if (!text.startsWith('{')) text = raw.toString('utf16le').replace(/^\uFEFF/, '').trim();
    if (!text.startsWith('{')) return null;
    const obj = JSON.parse(text);
    const tok = obj.token && typeof obj.token === 'object' ? obj.token : {};
    const email = String(obj.id_token_email || obj.email || '').trim().toLowerCase();
    const accessToken = String(obj.access_token || tok.access_token || '').trim();
    const refreshToken = String(obj.refresh_token || tok.refresh_token || '').trim();
    let expRaw = tok.expiry ?? obj.expiry ?? obj.expiry_timestamp ?? 0;
    let expirySec = Number(expRaw);
    if (!Number.isFinite(expirySec) || expirySec <= 0) {
      const parsed = Date.parse(String(expRaw || ''));
      expirySec = Number.isFinite(parsed) ? Math.floor(parsed / 1000) : 0;
    } else if (expirySec > 1e12) {
      expirySec = Math.floor(expirySec / 1000);
    }
    return { email, accessToken, refreshToken, expirySec };
  } catch {
    return null;
  }
}

function getAntigravityBinaryCandidates(opts = {}) {
  const candidates = [];
  const seen = new Set();
  const addFile = (p) => {
    if (!p) return;
    try {
      const full = path.resolve(String(p));
      if (!seen.has(full) && fs.existsSync(full) && fs.statSync(full).isFile()) {
        seen.add(full);
        candidates.push(full);
      }
    } catch {}
  };
  if (Array.isArray(opts.antigravityBinaryPaths)) {
    for (const p of opts.antigravityBinaryPaths) addFile(p);
  }
  if (process.env.AGY_PET_ANTIGRAVITY_EXE) {
    const envExe = process.env.AGY_PET_ANTIGRAVITY_EXE;
    addFile(envExe);
    const dir = path.dirname(envExe);
    addFile(path.join(dir, 'resources', 'bin', 'language_server.exe'));
    addFile(path.join(dir, 'resources', 'app.asar'));
  }
  const localApp = process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local');
  if ((opts.platform || process.platform) === 'win32') {
    addFile(path.join(localApp, 'Programs', 'antigravity', 'resources', 'bin', 'language_server.exe'));
    addFile(path.join(localApp, 'Programs', 'Antigravity', 'resources', 'bin', 'language_server.exe'));
    addFile(path.join(localApp, 'Programs', 'antigravity', 'resources', 'app.asar'));
    addFile(path.join(localApp, 'Cockpit Tools', 'cockpit-tools.exe'));
  } else if ((opts.platform || process.platform) === 'darwin') {
    addFile('/Applications/Antigravity.app/Contents/Resources/app/extensions/antigravity/bin/language_server_macos_arm64');
    addFile('/Applications/Antigravity.app/Contents/Resources/app/extensions/antigravity/bin/language_server_macos_x64');
    addFile('/Applications/Antigravity.app/Contents/Resources/bin/language_server');
    addFile('/Applications/Antigravity.app/Contents/Resources/app.asar');
  }
  return candidates;
}

function scanOAuthPairsFromFile(filePath) {
  const cidSeen = new Set();
  const secSeen = new Set();
  const cids = [];
  const secs = [];
  const cidRx = /\d{6,20}-[a-z0-9]{10,64}\.apps\.googleusercontent\.com/g;
  const secRx = /GOCSPX-[A-Za-z0-9_-]{28}/g;
  try {
    const chunkSize = 4 * 1024 * 1024;
    const overlap = 512;
    const buf = Buffer.allocUnsafe(chunkSize + overlap);
    const fd = fs.openSync(filePath, 'r');
    try {
      let carry = 0;
      while (true) {
        const read = fs.readSync(fd, buf, carry, chunkSize, null);
        if (read <= 0) break;
        const total = carry + read;
        const text = buf.subarray(0, total).toString('latin1');
        for (const m of text.matchAll(cidRx)) {
          if (!cidSeen.has(m[0])) { cidSeen.add(m[0]); cids.push(m[0]); }
        }
        for (const m of text.matchAll(secRx)) {
          if (!secSeen.has(m[0])) { secSeen.add(m[0]); secs.push(m[0]); }
        }
        if (read < chunkSize) break;
        carry = Math.min(overlap, total);
        buf.copy(buf, 0, total - carry, total);
      }
    } finally {
      fs.closeSync(fd);
    }
  } catch {}
  cids.sort((a, b) => {
    const ap = a.startsWith('107100606059');
    const bp = b.startsWith('107100606059');
    return ap === bp ? 0 : ap ? -1 : 1;
  });
  const pairs = [];
  for (const cid of cids) {
    for (const sec of secs) pairs.push({ clientId: cid, clientSecret: sec });
  }
  return pairs;
}

function resolveOAuthCandidatePairs(state, opts = {}, forceRescan = false) {
  if (!forceRescan) {
    const clientId = String(state?.oauthClientId || process.env.AGY_PET_OAUTH_CLIENT_ID || '').trim();
    const clientSecret = String(state?.oauthClientSecret || process.env.AGY_PET_OAUTH_CLIENT_SECRET || '').trim();
    if (clientId && clientSecret) return [{ clientId, clientSecret }];
  }
  if (!forceRescan && Array.isArray(discoveredOAuthPairsCache) && discoveredOAuthPairsCache.length > 0 && !opts.antigravityBinaryPaths) {
    return discoveredOAuthPairsCache;
  }
  const found = [];
  const seen = new Set();
  for (const binPath of getAntigravityBinaryCandidates(opts)) {
    for (const pair of scanOAuthPairsFromFile(binPath)) {
      const k = `${pair.clientId}|${pair.clientSecret}`;
      if (!seen.has(k)) { seen.add(k); found.push(pair); }
    }
    if (found.length > 0) break;
  }
  if (found.length > 0 && !opts.antigravityBinaryPaths) discoveredOAuthPairsCache = found;
  return found;
}

function parseQuotaSummaryGroupsPayload(data, account, nowMs) {
  const rawGroups = Array.isArray(data?.groups) ? data.groups : [];
  if (rawGroups.length === 0) return null;
  const groups = [];
  let gem5h = null; let gem5hR = 0; let gemW = null; let gemWR = 0;
  let cl5h = null; let cl5hR = 0; let clW = null; let clWR = 0;
  for (const g of rawGroups) {
    if (!g || typeof g !== 'object') continue;
    const gName = String(g.displayName || g.name || '').trim() || 'Model Group';
    const buckets = Array.isArray(g.buckets) ? g.buckets : [];
    let b5 = null; let b5R = 0; let bW = null; let bWR = 0;
    for (const b of buckets) {
      if (!b || typeof b.remainingFraction !== 'number') continue;
      const pct = Math.max(0, Math.min(100, b.remainingFraction * 100));
      const rMs = b.resetTime ? Date.parse(b.resetTime) || 0 : 0;
      const win = String(b.window || '').trim().toLowerCase();
      const bid = String(b.bucketId || '').trim().toLowerCase();
      if (win === '5h' || bid.includes('5h')) { b5 = pct; b5R = rMs; }
      else if (win === 'weekly' || bid.includes('weekly')) { bW = pct; bWR = rMs; }
    }
    if (b5 === null && bW === null) continue;
    groups.push({
      name: gName,
      b5hPct: b5,
      b5hResetAtMs: b5R,
      bWeekPct: bW,
      bWeekResetAtMs: bWR,
      effectivePct: b5 ?? bW ?? 0,
    });
    const gLow = gName.toLowerCase();
    if (gLow.includes('gemini')) {
      if (b5 !== null) { gem5h = b5; gem5hR = b5R; }
      if (bW !== null) { gemW = bW; gemWR = bWR; }
    } else if (gLow.includes('claude') || gLow.includes('gpt') || gLow.includes('3p')) {
      if (b5 !== null) { cl5h = b5; cl5hR = b5R; }
      if (bW !== null) { clW = bW; clWR = bWR; }
    }
  }
  if (groups.length === 0) return null;
  const pri5h = gem5h ?? cl5h;
  const pri5hR = gem5h !== null ? gem5hR : cl5hR;
  const priW = gemW ?? clW;
  const priWR = gemW !== null ? gemWR : clWR;
  return {
    updatedAtMs: nowMs,
    source: 'oauth',
    fiveHourPct: pri5h !== null ? Math.round(pri5h * 10) / 10 : null,
    fiveHourResetAtMs: pri5hR,
    weeklyPct: priW !== null ? Math.round(priW * 10) / 10 : (account?.quota?.weeklyPct ?? null),
    weeklyResetAtMs: priWR || account?.quota?.weeklyResetAtMs || 0,
    availableCredits: account?.quota?.availableCredits ?? null,
    groups,
  };
}

function parseFetchAvailableModelsPayload(data, account, nowMs) {
  const modelsMap = data?.models || {};
  const groups = [];
  let minPct = 100;
  let earliestResetMs = 0;
  for (const [mName, mObj] of Object.entries(modelsMap)) {
    const q = mObj?.quotaInfo;
    if (!q || typeof q.remainingFraction !== 'number') continue;
    const pct = Math.max(0, Math.min(100, Math.round(q.remainingFraction * 1000) / 10));
    const resetMs = q.resetTime ? Date.parse(q.resetTime) || 0 : 0;
    if (pct < minPct) minPct = pct;
    if (resetMs > 0 && (earliestResetMs === 0 || resetMs < earliestResetMs)) earliestResetMs = resetMs;
    groups.push({
      name: String(mObj?.displayName || mName),
      b5hPct: pct,
      b5hResetAtMs: resetMs,
      bWeekPct: null,
      bWeekResetAtMs: 0,
      effectivePct: pct,
    });
  }
  if (groups.length === 0) return null;
  return {
    updatedAtMs: nowMs,
    source: 'oauth',
    fiveHourPct: minPct,
    fiveHourResetAtMs: earliestResetMs,
    weeklyPct: account?.quota?.weeklyPct ?? null,
    weeklyResetAtMs: account?.quota?.weeklyResetAtMs ?? 0,
    availableCredits: account?.quota?.availableCredits ?? null,
    groups,
  };
}

async function fetchQuotaForAccountViaOAuth(account, state, opts = {}) {
  const paths = resolveSystemPaths(opts);
  if (!account?.snapshotFile) return { ok: false, reason: 'no-snapshot' };
  const snapPath = path.join(paths.vaultDir, account.snapshotFile);
  if (!fs.existsSync(snapPath)) return { ok: false, reason: 'snapshot-missing' };
  const snap = JSON.parse(fs.readFileSync(snapPath, 'utf8'));
  const bundle = decodeOAuthTokenBundle(snap?.items?.['antigravityUnifiedStateSync.oauthToken']);
  const authInfo = parseAuthStatusJson(snap?.items?.antigravityAuthStatus);
  const winCred = parseWinCredBlob(snap?.winCredBlobB64);

  let accessToken = bundle.accessToken || authInfo?.apiKey || winCred?.accessToken || '';
  const refreshToken = bundle.refreshToken || winCred?.refreshToken || '';
  let expirySec = bundle.expirySec > 0 ? bundle.expirySec : winCred?.expirySec || 0;
  const nowSec = Math.floor(Number(opts.nowMs || Date.now()) / 1000);
  const fetchFn = opts.fetch || globalThis.fetch;

  const emailKey = String(account.email || '').trim().toLowerCase();
  const cached = !opts.fetch && emailKey ? oauthAccessTokenCache.get(emailKey) : null;
  if (cached && cached.accessToken && cached.expirySec > nowSec + 90) {
    accessToken = cached.accessToken;
    expirySec = cached.expirySec;
  }

  let discoveredClient = null;
  const refreshWithPair = async (pair) => {
    const res = await fetchFn('https://oauth2.googleapis.com/token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
      body: new URLSearchParams({
        client_id: pair.clientId,
        client_secret: pair.clientSecret,
        refresh_token: refreshToken,
        grant_type: 'refresh_token',
      }).toString(),
      signal: AbortSignal.timeout(8000),
    });
    if (res.ok) {
      const tok = await res.json();
      if (tok?.access_token) {
        const expIn = Number(tok.expires_in || 3599);
        const nextExp = nowSec + Math.max(300, Number.isFinite(expIn) ? expIn : 3599);
        if (!opts.fetch && emailKey) oauthAccessTokenCache.set(emailKey, { accessToken: tok.access_token, expirySec: nextExp });
        return { ok: true, accessToken: tok.access_token, pair };
      }
    }
    let errText = '';
    try { errText = typeof res.text === 'function' ? await res.text() : ''; } catch {}
    const invalidClient = errText.includes('invalid_client') || errText.includes('unauthorized_client');
    return { ok: false, invalidClient };
  };

  const ensureAccessToken = async (forceRefresh = false) => {
    if (!forceRefresh && accessToken && !(expirySec > 0 && expirySec <= nowSec + 90)) return accessToken;
    if (!refreshToken) return accessToken;
    const pairs = resolveOAuthCandidatePairs(state, opts, false);
    let sawInvalidClient = false;
    for (const pair of pairs) {
      const r = await refreshWithPair(pair);
      if (r.ok) {
        accessToken = r.accessToken;
        discoveredClient = r.pair;
        return accessToken;
      }
      if (r.invalidClient) sawInvalidClient = true;
    }
    if (sawInvalidClient) {
      for (const pair of resolveOAuthCandidatePairs(state, opts, true)) {
        const r = await refreshWithPair(pair);
        if (r.ok) {
          accessToken = r.accessToken;
          discoveredClient = r.pair;
          return accessToken;
        }
      }
    }
    return accessToken;
  };

  accessToken = await ensureAccessToken(false);
  if (!accessToken) return { ok: false, reason: 'token-expired-or-missing' };

  const postQuota = async (endpoint, tok) =>
    fetchFn(`https://daily-cloudcode-pa.googleapis.com/v1internal:${endpoint}`, {
      method: 'POST',
      headers: {
        Authorization: `Bearer ${tok}`,
        'Content-Type': 'application/json',
        'User-Agent': AIDEV_QUOTA_USER_AGENT,
      },
      body: JSON.stringify({}),
      signal: AbortSignal.timeout(8000),
    });

  const nowMs = Number(opts.nowMs || Date.now());
  let rqsRes = await postQuota('retrieveUserQuotaSummary', accessToken);
  if (rqsRes.status === 401 && refreshToken) {
    if (emailKey) oauthAccessTokenCache.delete(emailKey);
    const nextTok = await ensureAccessToken(true);
    if (nextTok) rqsRes = await postQuota('retrieveUserQuotaSummary', nextTok);
  }
  if (rqsRes.ok) {
    const rqsData = await rqsRes.json();
    const summaryQuota = parseQuotaSummaryGroupsPayload(rqsData, account, nowMs);
    if (summaryQuota) return { ok: true, quota: summaryQuota, discoveredClient };
    // Mock compatibility: if caller's mock returned fetchAvailableModels shape directly on first call
    if (rqsData?.models && typeof rqsData.models === 'object') {
      const modelsQuota = parseFetchAvailableModelsPayload(rqsData, account, nowMs);
      if (modelsQuota) return { ok: true, quota: modelsQuota, discoveredClient };
    }
  }

  const famRes = await postQuota('fetchAvailableModels', accessToken);
  if (!famRes.ok) return { ok: false, reason: `http-${famRes.status}` };
  const famData = await famRes.json();
  const famQuota = parseFetchAvailableModelsPayload(famData, account, nowMs);
  if (!famQuota) return { ok: false, reason: 'empty-models' };
  return { ok: true, quota: famQuota, discoveredClient };
}

async function refreshAllAccountsQuota(opts = {}) {
  syncFromCockpitLocal(opts);
  const state = readVaultState(opts);
  const nowMs = Number(opts.nowMs || Date.now());
  let refreshed = 0;
  let foundClient = null;
  const jobs = state.accounts.map(async (acc, idx) => {
    if (!acc.hasSnapshot) return;
    try {
      const res = await fetchQuotaForAccountViaOAuth(acc, state, { ...opts, nowMs });
      if (res.ok && res.quota) {
        state.accounts[idx] = { ...acc, quota: res.quota };
        refreshed++;
        if (res.discoveredClient && !foundClient) foundClient = res.discoveredClient;
      }
    } catch {}
  });
  await Promise.all(jobs);
  if (foundClient && (!state.oauthClientId || !state.oauthClientSecret)) {
    state.oauthClientId = foundClient.clientId;
    state.oauthClientSecret = foundClient.clientSecret;
  }
  writeVaultState(state, opts);
  return { ok: true, refreshed, state };
}

async function switchAccountWithLifecycle(targetEmail, opts = {}) {
  const cleanTarget = String(targetEmail || '').trim().toLowerCase();
  if (!cleanTarget) return { ok: false, reason: 'missing-target-email' };

  const paths = resolveSystemPaths(opts);
  const state = readVaultState(opts);
  const targetAcc = state.accounts.find((a) => String(a.email || '').toLowerCase() === cleanTarget);
  if (!targetAcc || !targetAcc.hasSnapshot || !targetAcc.snapshotFile) {
    return { ok: false, reason: 'target-snapshot-not-found' };
  }
  const snapPath = path.join(paths.vaultDir, targetAcc.snapshotFile);
  if (!fs.existsSync(snapPath)) return { ok: false, reason: 'snapshot-file-missing' };
  const targetSnap = JSON.parse(fs.readFileSync(snapPath, 'utf8'));
  if (!targetSnap || !targetSnap.items) return { ok: false, reason: 'invalid-snapshot' };

  const closeAntigravityFn = opts.closeAntigravity;
  const launchAntigravityFn = opts.launchAntigravity;
  if (typeof closeAntigravityFn === 'function') {
    const closed = await closeAntigravityFn();
    if (!closed) return { ok: false, reason: 'close-antigravity-failed' };
  }

  // After Antigravity cleanly exits & flushes SQLite WAL, capture latest state of outgoing account first.
  try {
    captureCurrentAccount(opts);
  } catch {}

  writeVscdbAuthItems(paths.vscdbPath, stripForeignIdentityItems(targetSnap.items, cleanTarget));

  const nowMs = Number(opts.nowMs || Date.now());
  const nextState = readVaultState(opts);
  nextState.activeEmail = cleanTarget;
  nextState.lastSwitchAtMs = nowMs;
  const idx = nextState.accounts.findIndex((a) => String(a.email || '').toLowerCase() === cleanTarget);
  if (idx >= 0) nextState.accounts[idx].lastUsedAtMs = nowMs;
  writeVaultState(nextState, opts);

  let launched = true;
  if (typeof launchAntigravityFn === 'function') {
    launched = await launchAntigravityFn();
  }
  return { ok: Boolean(launched), reason: launched ? 'ok' : 'launch-failed', activeEmail: cleanTarget, state: nextState };
}

async function prepareNewAccountLoginLifecycle(opts = {}) {
  const paths = resolveSystemPaths(opts);
  const closeAntigravityFn = opts.closeAntigravity;
  const launchAntigravityFn = opts.launchAntigravity;
  if (typeof closeAntigravityFn === 'function') {
    const closed = await closeAntigravityFn();
    if (!closed) return { ok: false, reason: 'close-antigravity-failed' };
  }
  try {
    captureCurrentAccount(opts);
  } catch {}
  writeVscdbAuthItems(paths.vscdbPath, {});
  const nextState = readVaultState(opts);
  nextState.activeEmail = '';
  writeVaultState(nextState, opts);
  let launched = true;
  if (typeof launchAntigravityFn === 'function') {
    launched = await launchAntigravityFn();
  }
  return { ok: Boolean(launched), reason: launched ? 'ok' : 'launch-failed', state: nextState };
}

function readPendingResume(opts = {}) {
  const { vaultDir } = resolveSystemPaths(opts);
  const p = path.join(vaultDir, 'pending-resume.json');
  try {
    if (!fs.existsSync(p)) return null;
    const raw = JSON.parse(fs.readFileSync(p, 'utf8'));
    if (!raw || typeof raw !== 'object') return null;
    const now = Number(opts.nowMs || Date.now());
    if (Number(raw.expiresAtMs || 0) > 0 && now > Number(raw.expiresAtMs)) {
      try { fs.unlinkSync(p); } catch {}
      return null;
    }
    const items = (Array.isArray(raw.items) ? raw.items : []).filter(
      (it) => it && String(it.cascadeId || '').trim() && !it.resumed
    );
    if (items.length === 0) {
      try { fs.unlinkSync(p); } catch {}
      return null;
    }
    return {
      createdAtMs: Number(raw.createdAtMs || 0),
      expiresAtMs: Number(raw.expiresAtMs || 0),
      targetEmail: String(raw.targetEmail || '').trim().toLowerCase(),
      switchReason: String(raw.switchReason || ''),
      items,
    };
  } catch {
    return null;
  }
}

function writePendingResume(plan, opts = {}) {
  const { vaultDir } = resolveSystemPaths(opts);
  const p = path.join(vaultDir, 'pending-resume.json');
  const items = Array.isArray(plan?.items)
    ? plan.items.filter((it) => it && String(it.cascadeId || '').trim() && !it.resumed)
    : [];
  if (!plan || items.length === 0) {
    try { if (fs.existsSync(p)) fs.unlinkSync(p); } catch {}
    return null;
  }
  const next = {
    createdAtMs: Number(plan.createdAtMs || Date.now()),
    expiresAtMs: Number(plan.expiresAtMs || Date.now() + 600000),
    targetEmail: String(plan.targetEmail || '').trim().toLowerCase(),
    switchReason: String(plan.switchReason || ''),
    items: items.map((it) => ({
      cascadeId: String(it.cascadeId).trim(),
      title: String(it.title || ''),
      reason: String(it.reason || 'stopped'),
      stepCount: Number(it.stepCount || 0),
      isActivePage: Boolean(it.isActivePage),
      resumed: Boolean(it.resumed),
    })),
  };
  writeFileAtomic(p, JSON.stringify(next, null, 2) + '\n');
  return next;
}

function markPendingResumeHandled(cascadeId, opts = {}) {
  const clean = String(cascadeId || '').trim();
  if (!clean) return;
  const cur = readPendingResume(opts);
  if (!cur) return;
  cur.items = cur.items.filter((it) => String(it.cascadeId || '').trim() !== clean);
  writePendingResume(cur, opts);
}

function clearPendingResume(opts = {}) {
  const { vaultDir } = resolveSystemPaths(opts);
  const p = path.join(vaultDir, 'pending-resume.json');
  try { if (fs.existsSync(p)) fs.unlinkSync(p); } catch {}
}

module.exports = {
  AUTH_STATE_KEYS,
  stripForeignIdentityItems,
  DEFAULT_VAULT_STATE,
  resolveSystemPaths,
  sanitizeAccountId,
  decodeOAuthTokenBundle,
  parseAuthStatusJson,
  readVaultState,
  writeVaultState,
  readVscdbAuthItems,
  writeVscdbAuthItems,
  captureCurrentAccount,
  updateAccountQuotaFromLive,
  syncFromCockpitLocal,
  getEffectiveQuotaView,
  formatResetCountdown,
  formatAccountMenuLabel,
  pickBestFallbackAccount,
  pickRecoveredPriorityAccount,
  fetchQuotaForAccountViaOAuth,
  refreshAllAccountsQuota,
  switchAccountWithLifecycle,
  prepareNewAccountLoginLifecycle,
  readPendingResume,
  writePendingResume,
  markPendingResumeHandled,
  clearPendingResume,
};
