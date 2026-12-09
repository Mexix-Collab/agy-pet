// Inject AGY Claude Style (agy-claude-style) into every open Antigravity window over CDP.
//
//   node inject.js            one-shot: inject now and exit
//   node inject.js --watch    daemon mode: auto-inject into new/reloaded windows
//                             and hot-reload style.css / *.js / config.json
//   node inject.js --launch   launch Antigravity with --remote-debugging-port=0
//                             (add --relaunch to restart a running instance without CDP)
//   node inject.js --managed  managed mode (equivalent to --launch --watch --exit-on-host-close):
//                             launch/attach Antigravity with CDP, watch windows, and exit when host closes
//   Options: --exit-on-host-close, --startup-grace <sec> (default 90s), --poll-ms <ms>, --replace
const fs = require('fs');
const path = require('path');
let cdpApi = require('./cdp');
let accountVault = null;
try {
  accountVault = require('./account-vault');
} catch {}
const {
  PID_FILE,
  CONFIG_FILE,
  SETTING_BINDING,
  STARTUP_GRACE_SECONDS,
} = cdpApi;
const ACCOUNT_BINDING = '__agCsAccountBinding';

const MANAGED = process.argv.includes('--managed');
const LAUNCH = MANAGED || process.argv.includes('--launch');
const WATCH = MANAGED || process.argv.includes('--watch');
const RELAUNCH = process.argv.includes('--relaunch');
const REPLACE_EXISTING = process.argv.includes('--replace');
const SKIP_IF_RUNNING = process.argv.includes('--skip-if-running');
const EXIT_ON_HOST_CLOSE_FLAG = MANAGED || process.argv.includes('--exit-on-host-close');
const LOG_FILE = path.join(__dirname, 'watch.log');

function parseIntArg(flag, envName) {
  const prefix = `${flag}=`;
  for (let i = 0; i < process.argv.length; i++) {
    const arg = process.argv[i];
    let raw = null;
    if (arg === flag && i + 1 < process.argv.length) {
      raw = process.argv[i + 1];
    } else if (arg.startsWith(prefix)) {
      raw = arg.slice(prefix.length);
    }
    if (raw !== null) {
      const n = parseInt(raw, 10);
      if (Number.isInteger(n) && n > 0) return n;
    }
  }
  if (envName && process.env[envName]) {
    const n = parseInt(process.env[envName], 10);
    if (Number.isInteger(n) && n > 0) return n;
  }
  return null;
}

const PARENT_PID = parseIntArg('--parent-pid', 'AG_PARENT_PID');
const STARTUP_GRACE_SECONDS_VAL =
  parseIntArg('--startup-grace', 'AG_STARTUP_GRACE_SEC') || STARTUP_GRACE_SECONDS;
const POLL_INTERVAL_MS = Math.max(
  100,
  Math.min(10000, parseIntArg('--poll-ms', 'AG_WATCH_POLL_MS') || 2000)
);

function log(...args) {
  const line = args.map((a) => (typeof a === 'string' ? a : JSON.stringify(a))).join(' ');
  try {
    console.log(line);
  } catch {}
  if (WATCH) {
    try {
      const stat = fs.existsSync(LOG_FILE) ? fs.statSync(LOG_FILE) : null;
      if (stat && stat.size > 1024 * 1024) {
        fs.writeFileSync(LOG_FILE, '');
      }
      fs.appendFileSync(LOG_FILE, `[${new Date().toISOString()}] ${line}\n`);
    } catch {}
  }
}

function shortTitle(page) {
  const t = page.title || page.url;
  return t.length > 60 ? t.slice(0, 57) + '...' : t;
}

async function injectOnce() {
  const port = cdpApi.readPort();
  if (!port) {
    const proc = cdpApi.detectAntigravityProcess();
    throw new Error(cdpApi.formatCdpUnavailableMessage({ running: proc.running, port: null }));
  }
  let pages;
  try {
    pages = await cdpApi.listPages(port);
  } catch {
    const proc = cdpApi.detectAntigravityProcess();
    throw new Error(cdpApi.formatCdpUnavailableMessage({ running: proc.running, port }));
  }
  if (pages.length === 0) throw new Error('未找到 Antigravity 窗口页面');

  log(`[+] 调试端口 ${port}，发现 ${pages.length} 个窗口`);
  const expr = cdpApi.buildInjectExpression();
  for (const page of pages) {
    const session = await cdpApi.CdpSession.connect(page.webSocketDebuggerUrl);
    try {
      const res = await session.evaluate(expr);
      log(`[✓] ${shortTitle(page)} (agy-claude-style ${res.version} · 状态: ${res.status})`);
    } finally {
      session.close();
    }
  }
}

async function launchWithCdp({ autoRelaunchFromConfig = false } = {}) {
  const autoRelaunchWithCdp =
    WATCH || autoRelaunchFromConfig ? cdpApi.readConfig().autoRelaunchWithCdp === true : false;
  const res = await cdpApi.ensureAntigravityWithCdp({
    port: 0,
    relaunch: RELAUNCH,
    autoRelaunchWithCdp,
  });
  if (res.action === 'already-cdp') {
    log(`[✓] Antigravity 已在调试端口 ${res.port} 运行 (${res.pagesCount} 个窗口)`);
    return;
  }
  if (res.action === 'waiting-cdp') {
    log(`[*] Antigravity 已携带调试参数启动 (PID: ${res.pids.join(', ')})，等待调试端口就绪...`);
    return;
  }
  if (res.action === 'relaunched') {
    log('[✓] 已重新启动 Antigravity（CDP 远程调试端口已开启）');
    return;
  }
  if (res.action === 'launched') {
    log('[✓] 已以 --remote-debugging-port=0 启动 Antigravity');
    return;
  }
  if (res.action === 'running-without-cdp') {
    throw new Error(
      `Antigravity 正在运行但未开启 CDP 端口（PID: ${res.pids.join(', ')}）。` +
        `请先完全退出 Antigravity，或运行 node inject.js --launch --relaunch 自动重启。`
    );
  }
  if (res.action === 'relaunch-failed') {
    throw new Error(`自动重启失败 (${res.reason})，请手动完全退出 Antigravity 后重试`);
  }
  throw new Error('未找到 Antigravity 可执行程序，请手动以 --remote-debugging-port=0 启动');
}

function isAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return err && err.code === 'EPERM';
  }
}

function releasePidFile() {
  try {
    if (fs.readFileSync(PID_FILE, 'utf8').trim() === String(process.pid)) {
      fs.unlinkSync(PID_FILE);
    }
  } catch {}
}

function sleepSync(ms) {
  Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, ms);
}

function acquireLock(opts = {}) {
  const pidFile = opts.pidFile || PID_FILE;
  const targetDir = opts.targetDir || __dirname;
  const replaceExisting = opts.replaceExisting !== undefined ? opts.replaceExisting : REPLACE_EXISTING;
  const allowGracefulDuplicateExit = Boolean(opts.allowGracefulDuplicateExit);
  const duplicateWaitMs = Number.isInteger(opts.duplicateWaitMs) && opts.duplicateWaitMs >= 0 ? opts.duplicateWaitMs : 1500;
  const killFn = typeof opts.killFn === 'function' ? opts.killFn : (p, sig) => process.kill(p, sig);
  const exitFn = typeof opts.exitFn === 'function' ? opts.exitFn : (code) => process.exit(code);
  const aliveCheck = (p) => {
    try {
      killFn(p, 0);
      return true;
    } catch (err) {
      return Boolean(err && err.code === 'EPERM');
    }
  };

  const decision = cdpApi.resolveExistingWatchPidAction(pidFile, targetDir, {
    selfPid: opts.selfPid,
    killFn,
    inspectFn: opts.inspectFn,
    platform: opts.platform,
  });

  if (decision.action === 'refuse') {
    const errMsg = `[!] 无法验证 .watch.pid 进程归属 (PID ${decision.pid})，出于安全策略拒绝终止或覆盖锁文件`;
    console.error(errMsg);
    return exitFn(1, { blocked: true, reason: decision.reason || 'unknown', pid: decision.pid });
  }

  if (decision.action === 'owned') {
    const pid = decision.pid;
    if (replaceExisting) {
      try {
        killFn(pid, 'SIGTERM');
      } catch {}
      const deadline = Date.now() + 2000;
      while (Date.now() < deadline && aliveCheck(pid)) {
        sleepSync(50);
      }
      if (aliveCheck(pid)) {
        try {
          killFn(pid, 'SIGKILL');
        } catch {}
      }
    } else if (allowGracefulDuplicateExit) {
      const deadline = Date.now() + duplicateWaitMs;
      while (Date.now() < deadline && aliveCheck(pid)) {
        sleepSync(100);
      }
      if (aliveCheck(pid)) {
        log(`[*] 监听进程已在运行 (PID ${pid})，跳过重复启动`);
        return { acquired: false, duplicate: true, pid };
      }
      const reDecision = cdpApi.resolveExistingWatchPidAction(pidFile, targetDir, {
        selfPid: opts.selfPid,
        killFn,
        inspectFn: opts.inspectFn,
        platform: opts.platform,
      });
      if (reDecision.action === 'refuse') {
        const errMsg = `[!] 无法验证 .watch.pid 进程归属 (PID ${reDecision.pid})，出于安全策略拒绝终止或覆盖锁文件`;
        console.error(errMsg);
        return exitFn(1, { blocked: true, reason: reDecision.reason || 'unknown', pid: reDecision.pid });
      }
      if (reDecision.action === 'owned') {
        log(`[*] 监听进程已在运行 (PID ${reDecision.pid})，跳过重复启动`);
        return { acquired: false, duplicate: true, pid: reDecision.pid };
      }
    } else {
      console.error(`[!] 守护进程已在运行 (PID ${pid})。如需重启请先运行 remove.sh / remove.bat 或附加 --replace`);
      return exitFn(1, { blocked: true, reason: 'already-running', pid });
    }
  }

  // Only reached when action is 'write', 'clear' (dead/foreign/invalid), or 'owned' resolved via --replace / prior exit.
  cdpApi.writeFileAtomic(pidFile, String(opts.selfPid || process.pid));
  if (!opts.skipExitHook) {
    process.on('exit', releasePidFile);
  }
  return { acquired: true, replaced: decision.action === 'owned', priorStatus: decision.status };
}

async function applyPageScripts(entry, { expr, configExpr, refreshOnly = false } = {}) {
  if (refreshOnly && configExpr && entry.bootstrapScriptId) {
    if (entry.configScriptId) {
      await entry.session
        .send('Page.removeScriptToEvaluateOnNewDocument', { identifier: entry.configScriptId })
        .catch(() => {});
      entry.configScriptId = null;
    }
    const { identifier } = await entry.session.send('Page.addScriptToEvaluateOnNewDocument', {
      source: configExpr,
    });
    entry.configScriptId = identifier;
    const fastRes = await entry.session.evaluate(configExpr).catch(() => null);
    if (fastRes && fastRes.status === 'refreshed') return fastRes;
  }

  if (entry.configScriptId) {
    await entry.session
      .send('Page.removeScriptToEvaluateOnNewDocument', { identifier: entry.configScriptId })
      .catch(() => {});
    entry.configScriptId = null;
  }
  if (entry.bootstrapScriptId) {
    await entry.session
      .send('Page.removeScriptToEvaluateOnNewDocument', { identifier: entry.bootstrapScriptId })
      .catch(() => {});
    entry.bootstrapScriptId = null;
  }
  const { identifier: bootstrapId } = await entry.session.send('Page.addScriptToEvaluateOnNewDocument', {
    source: expr,
  });
  entry.bootstrapScriptId = bootstrapId;
  if (configExpr) {
    const { identifier: cfgId } = await entry.session.send('Page.addScriptToEvaluateOnNewDocument', {
      source: configExpr,
    });
    entry.configScriptId = cfgId;
    // Apply latest config override before evaluating (possibly cached) full bootstrap expr.
    await entry.session.evaluate(configExpr).catch(() => null);
  }
  return await entry.session.evaluate(expr);
}

async function watch({
  forceExitOnHostClose = false,
  startupGraceEnabled = false,
  allowGracefulDuplicateExit = false,
} = {}) {
  const lockRes = acquireLock({ allowGracefulDuplicateExit });
  if (!lockRes || !lockRes.acquired) return;
  try {
    fs.writeFileSync(LOG_FILE, '');
  } catch {}
  log(
    `[*] AGY Claude Style (agy-claude-style) 守护模式启动 (PID ${process.pid})，每 ${POLL_INTERVAL_MS / 1000} 秒检查一次窗口`
  );

  const watchStartedAt = Date.now();
  const startupGraceMs = STARTUP_GRACE_SECONDS_VAL * 1000;
  const effectiveExitOnCloseFlag = EXIT_ON_HOST_CLOSE_FLAG || forceExitOnHostClose;

  const attached = new Map();
  let currentConfig = cdpApi.readConfig();
  let currentCodeHash = cdpApi.computeHash(cdpApi.readRuntimeBundle());
  let currentCssHash = cdpApi.computeHash(cdpApi.readCss());
  let expr = cdpApi.buildInjectExpression(currentConfig);
  let configExpr = cdpApi.buildConfigScriptExpression(currentConfig, currentCodeHash);
  let shuttingDown = false;
  let tickTimer = null;
  let reloadTimer = null;
  let watcher = null;

  function closeAllSessions() {
    for (const entry of attached.values()) {
      if (entry && entry.session) {
        try {
          entry.session.onClose = null;
          entry.session.close();
        } catch {}
      }
    }
    attached.clear();
  }

  function shutdown(code = 0, reason = '') {
    if (shuttingDown) return;
    shuttingDown = true;
    if (reason) log(`[*] 守护进程退出: ${reason}`);
    if (tickTimer) {
      clearTimeout(tickTimer);
      tickTimer = null;
    }
    if (reloadTimer) {
      clearTimeout(reloadTimer);
      reloadTimer = null;
    }
    if (watcher) {
      try {
        watcher.close();
      } catch {}
      watcher = null;
    }
    closeAllSessions();
    releasePidFile();
    process.exit(code);
  }

  for (const sig of ['SIGINT', 'SIGTERM', 'SIGBREAK']) {
    process.on(sig, () => shutdown(0, `收到信号 ${sig}`));
  }

  // Prevent orphan CPU spin when stdout/stderr pipe disconnects (e.g. ELECTRON_RUN_AS_NODE=1)
  for (const stream of [process.stdout, process.stderr]) {
    if (stream && typeof stream.on === 'function') {
      stream.on('error', (err) => {
        if (err && (err.code === 'EPIPE' || err.code === 'EOF' || err.code === 'ERR_STREAM_DESTROYED')) {
          shutdown(0);
        }
      });
    }
  }
  if ((PARENT_PID || process.env.ELECTRON_RUN_AS_NODE === '1') && process.stdin && !process.stdin.isTTY) {
    try {
      const st = fs.fstatSync(0);
      if (st.isFIFO() || st.isSocket()) {
        process.stdin.resume();
        process.stdin.on('end', () => shutdown(0, '标准输入管道已关闭'));
        process.stdin.on('close', () => shutdown(0, '标准输入管道已断开'));
      }
    } catch {}
  }

  let accountSwitching = false;
  let accountSwitchGuardUntil = 0;
  let lastAutoSwitchAttemptAt = 0;

  async function pushAccountsSnapshotToPages() {
    if (!accountVault) return;
    try {
      accountVault.syncFromCockpitLocal();
    } catch {}
    const st = accountVault.readVaultState();
    const nowMs = Date.now();
    const payload = {
      activeEmail: st.activeEmail || '',
      autoSwitchEnabled: st.autoSwitchEnabled !== false,
      priorityReturnEnabled: st.priorityReturnEnabled !== false,
      autoResumeEnabled: st.autoResumeEnabled !== false,
      autoSwitchThresholdPct: Number(st.autoSwitchThresholdPct ?? 5),
      autoSwitchCooldownSec: st.autoSwitchCooldownSec || 90,
      lastSwitchAtMs: st.lastSwitchAtMs || 0,
      accounts: (st.accounts || []).map((acc) => {
        const view = accountVault.getEffectiveQuotaView(acc, nowMs);
        return {
          id: acc.id,
          email: acc.email,
          name: acc.name,
          planName: acc.planName,
          tierName: acc.tierName,
          hasSnapshot: Boolean(acc.hasSnapshot),
          isActive: String(acc.email || '').toLowerCase() === String(st.activeEmail || '').toLowerCase(),
          fiveHourPct: view.fiveHourPct,
          minFiveHourPct: view.minFiveHourPct,
          fiveHourResetAtMs: view.fiveHourResetAtMs,
          fiveHourResetText: view.fiveHourProjectedReset ? '已重置' : accountVault.formatResetCountdown(view.fiveHourResetAtMs, nowMs, true),
          weeklyPct: view.weeklyPct,
          weeklyResetAtMs: view.weeklyResetAtMs,
          weeklyResetText: view.weeklyProjectedReset ? '已重置' : accountVault.formatResetCountdown(view.weeklyResetAtMs, nowMs, true),
          menuLabel: accountVault.formatAccountMenuLabel(acc, st.activeEmail, nowMs, true),
        };
      }),
    };
    const js = `(() => { try { if (window.__agClaudeStyle && typeof window.__agClaudeStyle.setAccountsSnapshot === 'function') window.__agClaudeStyle.setAccountsSnapshot(${JSON.stringify(payload)}); } catch {} })()`;
    for (const entry of attached.values()) {
      if (!entry?.session || entry.session.closed) continue;
      try {
        await entry.session.evaluate(js);
      } catch {}
    }
  }

  let resumingPending = false;

  async function collectAndPersistPendingResume(targetEmail, switchReason) {
    if (!accountVault) return;
    try {
      const byCid = new Map();
      for (const entry of attached.values()) {
        if (!entry?.session || entry.session.closed) continue;
        try {
          const list = await Promise.race([
            entry.session.evaluate(
              '(() => { try { return window.__agClaudeStyle && typeof window.__agClaudeStyle.collectResumableConversations === "function" ? window.__agClaudeStyle.collectResumableConversations() : []; } catch { return []; } })()'
            ),
            new Promise((r) => setTimeout(() => r([]), 900)),
          ]);
          if (Array.isArray(list)) {
            for (const d of list) {
              const cid = String(d?.cascadeId || '').trim();
              if (!cid) continue;
              const prev = byCid.get(cid);
              if (!prev) {
                byCid.set(cid, {
                  cascadeId: cid,
                  title: String(d.title || ''),
                  reason: String(d.reason || 'stopped'),
                  stepCount: Number(d.stepCount || 0),
                  isActivePage: Boolean(d.isActivePage),
                });
              } else {
                if (d.isActivePage) prev.isActivePage = true;
                if (d.reason === 'running' || (d.reason === 'error' && prev.reason === 'stopped')) prev.reason = d.reason;
                if (Number(d.stepCount || 0) > prev.stepCount) prev.stepCount = Number(d.stepCount || 0);
                if (!prev.title && d.title) prev.title = String(d.title || '');
              }
            }
          }
        } catch {}
      }
      if (byCid.size > 0) {
        const ordered = Array.from(byCid.values())
          .sort((a, b) => {
            if (a.isActivePage !== b.isActivePage) return a.isActivePage ? -1 : 1;
            const rank = (r) => (r === 'running' ? 0 : r === 'error' ? 1 : 2);
            const diff = rank(a.reason) - rank(b.reason);
            return diff !== 0 ? diff : b.stepCount - a.stepCount;
          })
          .slice(0, 5);
        const now = Date.now();
        accountVault.writePendingResume({
          createdAtMs: now,
          expiresAtMs: now + 600000,
          targetEmail: String(targetEmail || '').trim().toLowerCase(),
          switchReason: String(switchReason || ''),
          items: ordered,
        });
        log(`[🔁] 切号前已记录 ${ordered.length} 个中断/报错对话，切号重启后将自动恢复`);
      } else {
        accountVault.clearPendingResume();
      }
    } catch {}
  }

  async function tryResumePendingAfterSwitch() {
    if (!accountVault || resumingPending || shuttingDown) return;
    resumingPending = true;
    try {
      const plan = accountVault.readPendingResume();
      if (!plan || !Array.isArray(plan.items) || plan.items.length === 0) return;
      const st = accountVault.readVaultState();
      if (st.autoResumeEnabled === false) {
        accountVault.clearPendingResume();
        return;
      }

      const deadline = Date.now() + 26000;
      let readyEntries = [];
      const entryCurCid = new Map();
      let emailGraceUntil = 0;

      while (Date.now() < deadline && !shuttingDown) {
        if (accountSwitching) return;
        readyEntries = [];
        entryCurCid.clear();
        let targetMatched = !plan.targetEmail;
        for (const [pageId, entry] of attached.entries()) {
          if (!entry?.session || entry.session.closed) continue;
          try {
            const rd = await entry.session.evaluate(
              '(() => { try { return window.__agClaudeStyle && typeof window.__agClaudeStyle.isResumeReady === "function" ? window.__agClaudeStyle.isResumeReady() : null; } catch { return null; } })()'
            );
            if (rd && rd.ready) {
              if (plan.targetEmail && String(rd.email || '').toLowerCase() === plan.targetEmail) targetMatched = true;
              readyEntries.push(entry);
              if (rd.curCid) entryCurCid.set(pageId, String(rd.curCid));
            }
          } catch {}
        }
        if (readyEntries.length > 0) {
          if (targetMatched) break;
          if (!emailGraceUntil) emailGraceUntil = Date.now() + 3000;
          else if (Date.now() >= emailGraceUntil) break;
        }
        await new Promise((r) => setTimeout(r, 500));
      }
      if (readyEntries.length === 0) return;
      await new Promise((r) => setTimeout(r, 900));

      let resumedCount = 0;
      for (let i = 0; i < plan.items.length && !shuttingDown; i++) {
        if (accountSwitching) return;
        const item = plan.items[i];
        if (!item?.cascadeId) continue;
        let hostEntry = readyEntries[0];
        for (const [pid, cid] of entryCurCid.entries()) {
          if (cid === item.cascadeId && attached.get(pid)?.session && !attached.get(pid).session.closed) {
            hostEntry = attached.get(pid);
            break;
          }
        }
        if (!hostEntry?.session || hostEntry.session.closed) continue;

        let shouldSend = true;
        try {
          const insp = await hostEntry.session.evaluate(
            `(() => { try { return window.__agClaudeStyle && typeof window.__agClaudeStyle.inspectConversationForResume === 'function' ? window.__agClaudeStyle.inspectConversationForResume(${JSON.stringify(item.cascadeId)}) : null; } catch { return null; } })()`,
            true
          );
          if (insp && insp.ok) {
            if (insp.isRunning || (!insp.needsResume && (item.reason !== 'running' || (item.stepCount > 0 && insp.steps > item.stepCount)))) {
              shouldSend = false;
              accountVault.markPendingResumeHandled(item.cascadeId);
            }
          }
        } catch {}
        if (!shouldSend) continue;

        for (let attempt = 0; attempt < 6 && !shuttingDown; attempt++) {
          if (attempt > 0) await new Promise((r) => setTimeout(r, 750));
          if (hostEntry.session.closed) break;
          try {
            const res = await hostEntry.session.evaluate(
              `(() => { try { return window.__agClaudeStyle && typeof window.__agClaudeStyle.resumeConversation === 'function' ? window.__agClaudeStyle.resumeConversation(${JSON.stringify(item.cascadeId)}, { title: ${JSON.stringify(item.title || '')}, reason: ${JSON.stringify(item.reason || '')} }) : { ok: false, pending: 'not-injected' }; } catch (e) { return { ok: false, reason: String(e) }; } })()`,
              true
            );
            if (res && res.ok) {
              if (res.submitted) resumedCount++;
              accountVault.markPendingResumeHandled(item.cascadeId);
              log(`[🔁] 已自动恢复对话 ${item.cascadeId} (reason=${item.reason}, submitted=${Boolean(res.submitted)})`);
              break;
            }
            if (!res?.pending) break;
          } catch {}
        }
        if (i + 1 < plan.items.length) await new Promise((r) => setTimeout(r, 900));
      }
      accountVault.clearPendingResume();
      if (resumedCount > 0) {
        log(`[🔁] 账号切换后已自动恢复继续 ${resumedCount} 个对话`);
      }
    } catch (err) {
      log(`[!] 切号后自动恢复对话异常: ${err.message}`);
    } finally {
      resumingPending = false;
    }
  }

  async function handleAccountAction(msg) {
    if (!accountVault) return;
    const type = String(msg?.type || '');
    try {
      if (type === 'syncLiveQuota') {
        accountVault.updateAccountQuotaFromLive(msg);
        const st = accountVault.readVaultState();
        const cur = st.accounts.find((a) => String(a.email || '').toLowerCase() === String(st.activeEmail || '').toLowerCase());
        if (!cur?.hasSnapshot || Date.now() - Number(cur.capturedAtMs || 0) > 300000) {
          try { accountVault.captureCurrentAccount(); } catch {}
        }
        await pushAccountsSnapshotToPages();
      } else if (type === 'requestList') {
        await pushAccountsSnapshotToPages();
      } else if (type === 'captureCurrent') {
        const res = accountVault.captureCurrentAccount();
        log(res.ok ? `[🔑] 已录入/更新账号: ${res.account.email}` : `[!] 录入账号失败: ${res.reason}`);
        await pushAccountsSnapshotToPages();
      } else if (type === 'syncCockpit') {
        accountVault.syncFromCockpitLocal();
        await pushAccountsSnapshotToPages();
      } else if (type === 'refreshAll') {
        await accountVault.refreshAllAccountsQuota();
        await pushAccountsSnapshotToPages();
      } else if (type === 'setAutoSwitch') {
        const st = accountVault.readVaultState();
        st.autoSwitchEnabled = Boolean(msg?.enabled);
        accountVault.writeVaultState(st);
        await pushAccountsSnapshotToPages();
      } else if (type === 'setPriorityReturn') {
        const st = accountVault.readVaultState();
        st.priorityReturnEnabled = Boolean(msg?.enabled);
        accountVault.writeVaultState(st);
        await pushAccountsSnapshotToPages();
      } else if (type === 'setAutoResume') {
        const st = accountVault.readVaultState();
        st.autoResumeEnabled = Boolean(msg?.enabled);
        accountVault.writeVaultState(st);
        await pushAccountsSnapshotToPages();
      } else if (type === 'setThreshold') {
        const st = accountVault.readVaultState();
        const th = Math.max(0, Math.min(50, Number(msg?.threshold ?? 5) || 0));
        st.autoSwitchThresholdPct = th;
        st.autoSwitchEnabled = true;
        accountVault.writeVaultState(st);
        await pushAccountsSnapshotToPages();
      } else if (type === 'loginNew') {
        if (accountSwitching) return;
        accountSwitching = true;
        accountSwitchGuardUntil = Date.now() + 25000;
        try {
          const initialProc = cdpApi.detectAntigravityProcess();
          const resolvedPath =
            cdpApi.resolveRunningAntigravityPath(initialProc.pids || []) || cdpApi.findAntigravityExecutable();
          if (!resolvedPath || !fs.existsSync(resolvedPath)) return;
          const swRes = await accountVault.prepareNewAccountLoginLifecycle({
            closeAntigravity: async () => {
              const r = await cdpApi.closeAntigravityGracefully({ waitMs: 8000, forceKillOnTimeout: true });
              return r.closed;
            },
            launchAntigravity: async () => cdpApi.launchAntigravityWithCdp({ port: 0, appPath: resolvedPath }),
          });
          accountSwitchGuardUntil = Date.now() + 25000;
          log(swRes.ok ? '[🔑] 已清空登录态并重启 Antigravity 进入登录页' : `[!] 登录引导失败: ${swRes.reason}`);
        } finally {
          accountSwitching = false;
        }
      } else if (type === 'switchAccount' || type === 'autoSwitchIfDepleted') {
        if (accountSwitching) return;
        let targetEmail = String(msg?.email || '').trim().toLowerCase();
        if (type === 'autoSwitchIfDepleted') {
          const st = accountVault.readVaultState();
          if (st.autoSwitchEnabled === false) return;
          const isQuotaErr = Boolean(msg?.quotaError || msg?.reason === 'quota_error');
          const nowMs = Date.now();
          const cooldownMs = Math.max(30, Number(st.autoSwitchCooldownSec || 90)) * 1000;
          if (nowMs - Number(st.lastSwitchAtMs || 0) < cooldownMs) return;
          if (nowMs - lastAutoSwitchAttemptAt < 30000) return;
          lastAutoSwitchAttemptAt = nowMs;
          try { await accountVault.refreshAllAccountsQuota(); } catch {}
          const freshSt = accountVault.readVaultState();
          let best = accountVault.pickBestFallbackAccount(freshSt, Date.now(), String(msg?.activeGroup || ''));
          if (!best && isQuotaErr && msg?.activeGroup) {
            best = accountVault.pickBestFallbackAccount(freshSt, Date.now(), '');
          }
          if (!best) {
            log('[🔑] 当前账号额度低于阈值，且暂无可用已录入备用账号');
            return;
          }
          targetEmail = best.email;
        }
        if (!targetEmail) return;
        accountSwitching = true;
        accountSwitchGuardUntil = Date.now() + 25000;
        try {
          const stBefore = accountVault.readVaultState();
          if (stBefore.autoResumeEnabled !== false) {
            await collectAndPersistPendingResume(targetEmail, type);
          } else {
            accountVault.clearPendingResume();
          }
          const initialProc = cdpApi.detectAntigravityProcess();
          const resolvedPath =
            cdpApi.resolveRunningAntigravityPath(initialProc.pids || []) || cdpApi.findAntigravityExecutable();
          if (!resolvedPath || !fs.existsSync(resolvedPath)) {
            accountVault.clearPendingResume();
            log('[!] 切号失败：未找到 Antigravity 可执行文件');
            return;
          }
          log(`[🔑] 正在关闭 Antigravity 并切换至 ${targetEmail}...`);
          const swRes = await accountVault.switchAccountWithLifecycle(targetEmail, {
            closeAntigravity: async () => {
              const r = await cdpApi.closeAntigravityGracefully({ waitMs: 8000, forceKillOnTimeout: true });
              return r.closed;
            },
            launchAntigravity: async () => cdpApi.launchAntigravityWithCdp({ port: 0, appPath: resolvedPath }),
          });
          if (!swRes.ok) accountVault.clearPendingResume();
          accountSwitchGuardUntil = Date.now() + 25000;
          log(swRes.ok ? `[✓] 已切换账号并重启 Antigravity: ${targetEmail}` : `[!] 切号失败: ${swRes.reason}`);
        } finally {
          accountSwitching = false;
        }
      }
    } catch (err) {
      log(`[!] 账号调度异常: ${err.message}`);
    }
  }

  async function apply(entry, opts = {}) {
    return applyPageScripts(entry, { expr, configExpr, refreshOnly: opts.refreshOnly });
  }

  async function attach(page) {
    attached.set(page.id, null);
    try {
      const session = await cdpApi.CdpSession.connect(page.webSocketDebuggerUrl);
      const entry = { session, bootstrapScriptId: null, configScriptId: null };
      attached.set(page.id, entry);
      session.onClose = () => {
        attached.delete(page.id);
        log(`[-] 窗口已关闭: ${shortTitle(page)}`);
      };
      await session.send('Page.enable');
      session.on('Runtime.bindingCalled', ({ name, payload }) => {
        if (name === ACCOUNT_BINDING) {
          try {
            const msg = JSON.parse(payload);
            handleAccountAction(msg);
          } catch {}
          return;
        }
        if (name !== SETTING_BINDING) return;
        try {
          const { key, value } = JSON.parse(payload);
          if (key === '__fileAction' && value && typeof value === 'object') {
            const res = cdpApi.executeFileAction({
              type: value.type,
              uri: value.uri,
              htmlBrowser: currentConfig.htmlBrowser,
            });
            if (value.reqId) {
              const expr = `window.__agCsFileActionReply && window.__agCsFileActionReply(${JSON.stringify(String(value.reqId))}, ${JSON.stringify(res)});`;
              session.send('Runtime.evaluate', { expression: expr }).catch(() => {});
            }
            return;
          }
          if (cdpApi.updateConfigSetting(key, value)) {
            currentConfig = cdpApi.readConfig();
            log(`[⚙] 设置已保存: ${key} = ${JSON.stringify(value)}`);
          }
        } catch {}
      });
      await session.send('Runtime.enable');
      await session.send('Runtime.addBinding', { name: SETTING_BINDING });
      await session.send('Runtime.addBinding', { name: ACCOUNT_BINDING });
      const res = await apply(entry);
      hadAttachedWindow = true;
      log(`[✓] 已注入 agy-claude-style: ${shortTitle(page)} (${res.status})`);
      pushAccountsSnapshotToPages();
      if (!accountSwitching && accountVault && accountVault.readPendingResume()) {
        tryResumePendingAfterSwitch();
      }
    } catch (err) {
      const entry = attached.get(page.id);
      if (entry) entry.session.close();
      attached.delete(page.id);
      log(`[!] 注入失败，稍后重试: ${shortTitle(page)} — ${err.message}`);
    }
  }

  let busy = false;
  let lastPort = null;
  let hadAttachedWindow = false;
  let consecutivePortFailures = 0;
  let noCdpRunningTicks = 0;
  let warnedNoCdpSig = '';
  let relaunchedPidSig = '';
  let lastRelaunchAt = 0;
  let cdpFlagCache = { pidSig: '', hasFlag: false };

  async function tick() {
    if (busy || shuttingDown) return;
    if (PARENT_PID && !isAlive(PARENT_PID)) {
      shutdown(0, `父进程 ${PARENT_PID} 已退出`);
      return;
    }
    busy = true;
    let nextDelayMs = POLL_INTERVAL_MS;
    try {
      const port = cdpApi.readPort();
      let pages = null;
      if (port) {
        try {
          pages = await cdpApi.listPages(port);
        } catch {
          pages = null;
        }
      }

      if (port && pages !== null) {
        consecutivePortFailures = 0;
        noCdpRunningTicks = 0;
        warnedNoCdpSig = '';
        cdpFlagCache = { pidSig: '', hasFlag: false };
        if (port !== lastPort) {
          closeAllSessions();
          log(`[+] 连接到调试端口 ${port}`);
          lastPort = port;
        }
        await Promise.all(pages.filter((p) => !attached.has(p.id)).map(attach));
      } else {
        consecutivePortFailures++;
        if (consecutivePortFailures >= 3 && (attached.size > 0 || lastPort !== null)) {
          closeAllSessions();
          lastPort = null;
        }

        const proc = process.env.AG_CDP_PORT ? { running: false, pids: [] } : cdpApi.detectAntigravityProcess();
        const isSwitchGuard = accountSwitching || Date.now() <= accountSwitchGuardUntil;
        const shouldExitOnClose = effectiveExitOnCloseFlag || currentConfig.exitOnHostClose === true;
        if (!isSwitchGuard && shouldExitOnClose && hadAttachedWindow && attached.size === 0 && consecutivePortFailures >= 3 && !proc.running) {
          shutdown(0, 'Antigravity 宿主已关闭');
          return;
        }
        if (
          !isSwitchGuard &&
          shouldExitOnClose &&
          startupGraceEnabled &&
          !hadAttachedWindow &&
          attached.size === 0 &&
          consecutivePortFailures >= 2 &&
          !proc.running &&
          Date.now() - watchStartedAt >= startupGraceMs
        ) {
          shutdown(0, `启动超过 ${STARTUP_GRACE_SECONDS_VAL} 秒仍未检测到 Antigravity CDP 端口`);
          return;
        }

        if (proc.running) {
          noCdpRunningTicks++;
          const pidSig = proc.pids.slice().sort((a, b) => a - b).join(',');
          if (noCdpRunningTicks >= 3) {
            if (cdpFlagCache.pidSig !== pidSig) {
              cdpFlagCache = { pidSig, hasFlag: cdpApi.hasRemoteDebuggingFlag(proc.pids) };
            }
            if (cdpFlagCache.hasFlag) {
              if (warnedNoCdpSig !== `cdp:${pidSig}`) {
                warnedNoCdpSig = `cdp:${pidSig}`;
                log('[*] 检测到 Antigravity 已携带 --remote-debugging-port 参数，继续等待调试端口响应...');
              }
            } else {
              if (warnedNoCdpSig !== pidSig) {
                warnedNoCdpSig = pidSig;
                log(`[!] ${cdpApi.formatCdpUnavailableMessage({ running: true, port })}`);
                if (!currentConfig.autoRelaunchWithCdp) {
                  log('[*] 提示：可在 config.json 中设置 "autoRelaunchWithCdp": true 以启用自动温和重启接管');
                }
              }
              if (
                currentConfig.autoRelaunchWithCdp === true &&
                relaunchedPidSig !== pidSig &&
                Date.now() - lastRelaunchAt >= 60000
              ) {
                relaunchedPidSig = pidSig;
                lastRelaunchAt = Date.now();
                log('[↻] autoRelaunchWithCdp 已启用：正在温和重启 Antigravity 并附加 --remote-debugging-port=0 ...');
                const res = await cdpApi.relaunchAntigravityWithCdp({ port: 0 });
                if (res.relaunched) {
                  log('[✓] 已以 CDP 模式重启 Antigravity，等待窗口就绪...');
                  noCdpRunningTicks = 0;
                  cdpFlagCache = { pidSig: '', hasFlag: false };
                } else {
                  log(`[!] 自动重启未完成 (${res.reason})，请手动完全退出 Antigravity 后以 --remote-debugging-port=0 启动`);
                }
              }
            }
          }
        } else {
          noCdpRunningTicks = 0;
          warnedNoCdpSig = '';
          cdpFlagCache = { pidSig: '', hasFlag: false };
          if (consecutivePortFailures >= 3 && !(startupGraceEnabled && !hadAttachedWindow)) {
            nextDelayMs = Math.max(5000, POLL_INTERVAL_MS);
          }
        }
      }
    } finally {
      busy = false;
      if (!shuttingDown) {
        tickTimer = setTimeout(tick, nextDelayMs);
      }
    }
  }

  watcher = fs.watch(__dirname, (_, filename) => {
    if (!filename || !/\.(css|js|json)$/i.test(filename) || filename.startsWith('.')) return;
    clearTimeout(reloadTimer);
    reloadTimer = setTimeout(async () => {
      let refreshOnly = false;
      try {
        delete require.cache[require.resolve('./cdp')];
        cdpApi = require('./cdp');
        currentConfig = cdpApi.readConfig();
        const nextCodeHash = cdpApi.computeHash(cdpApi.readRuntimeBundle());
        const nextCssHash = cdpApi.computeHash(cdpApi.readCss());
        refreshOnly =
          Boolean(currentCodeHash) &&
          nextCodeHash === currentCodeHash &&
          nextCssHash === currentCssHash;
        currentCodeHash = nextCodeHash;
        currentCssHash = nextCssHash;
        if (!refreshOnly) {
          expr = cdpApi.buildInjectExpression(currentConfig);
        }
        configExpr = cdpApi.buildConfigScriptExpression(currentConfig, currentCodeHash);
      } catch (err) {
        log(`[!] 读取文件失败: ${err.message}`);
        return;
      }
      let n = 0;
      for (const entry of attached.values()) {
        if (!entry) continue;
        try {
          await apply(entry, { refreshOnly });
          n++;
        } catch {}
      }
      log(`[↻] ${filename} 已变更，已热更新 ${n} 个窗口${refreshOnly ? '（轻量配置同步）' : ''}`);
    }, 180);
  });

  if (WATCH) {
    process.on('uncaughtException', (err) => {
      log(`[!] 未捕获异常: ${err && err.stack ? err.stack : err}`);
    });
    process.on('unhandledRejection', (err) => {
      log(`[!] 未处理 Promise 拒绝: ${err && err.stack ? err.stack : err}`);
    });
  }

  await tick();
}

async function main() {
  if (LAUNCH && WATCH) {
    await launchWithCdp({ autoRelaunchFromConfig: true });
    await watch({
      forceExitOnHostClose: true,
      startupGraceEnabled: true,
      allowGracefulDuplicateExit: true,
    });
  } else if (LAUNCH) {
    await launchWithCdp({ autoRelaunchFromConfig: false });
  } else if (WATCH) {
    await watch({
      forceExitOnHostClose: false,
      startupGraceEnabled: EXIT_ON_HOST_CLOSE_FLAG,
      allowGracefulDuplicateExit: SKIP_IF_RUNNING,
    });
  } else {
    await injectOnce();
  }
}

module.exports = {
  acquireLock,
  applyPageScripts,
};

if (require.main === module) {
  main().catch((err) => {
    console.error(`[✗] ${err.message}`);
    process.exit(1);
  });
}
