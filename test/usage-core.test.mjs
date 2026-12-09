import test from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const usageCore = require('../usage-core.js');

test('formatCompactTokens matches expected units and rounding', () => {
  assert.equal(usageCore.formatCompactTokens(0), '0');
  assert.equal(usageCore.formatCompactTokens(949), '949');
  assert.equal(usageCore.formatCompactTokens(1540), '1.5k');
  assert.equal(usageCore.formatCompactTokens(999990), '1M');
  assert.equal(usageCore.formatCompactTokens(647800000), '647.8M');
  assert.equal(usageCore.formatCompactTokens(2500000000), '2.5B');
});

test('formatHomeHour formats AM/PM in zh and en', () => {
  assert.equal(usageCore.formatHomeHour(0, true), '上午 12 点');
  assert.equal(usageCore.formatHomeHour(12, true), '下午 12 点');
  assert.equal(usageCore.formatHomeHour(15, true), '下午 3 点');
  assert.equal(usageCore.formatHomeHour(0, false), '12 AM');
  assert.equal(usageCore.formatHomeHour(14, false), '2 PM');
});

test('analyzeTrajectoryForUsage extracts calls, days, hours, models, and retryInfos fallback', () => {
  const t0 = Math.floor(new Date(2026, 10, 10, 14, 15, 0).getTime() / 1000);
  const t1 = Math.floor(new Date(2026, 10, 11, 9, 30, 0).getTime() / 1000);
  const traj = {
    trajectory: {
      steps: [
        { metadata: { createdAt: { seconds: String(t0), nanos: 0 } } },
        { metadata: { createdAt: { seconds: String(t1), nanos: 0 } } },
      ],
      generatorMetadata: [
        {
          stepIndices: [0],
          metadata: {
            value: {
              modelDisplayName: 'Gemini 4 Argon (High)',
              usage: { inputTokens: '1000', cacheReadTokens: '4000', outputTokens: '500' },
            },
          },
        },
        {
          stepIndices: [1],
          metadata: {
            value: {
              responseModel: 'claude-opus-5.5',
              retryInfos: [
                { usage: { inputTokens: '100', outputTokens: '10' } },
                { usage: { inputTokens: '2000', cacheReadTokens: '8000', cacheWriteTokens: '500', outputTokens: '1000' } },
              ],
            },
          },
        },
      ],
    },
  };
  const rec = usageCore.analyzeTrajectoryForUsage(traj, { stepCount: 2, lastModifiedTime: { seconds: String(t1) } }, 'c1');
  assert.equal(rec.cascadeId, 'c1');
  assert.equal(rec.subagent, false);
  assert.equal(rec.calls, 2);
  assert.equal(rec.days['2026-11-10'].total, 5500);
  assert.equal(rec.days['2026-11-10'].hours[14], 1);
  assert.equal(rec.days['2026-11-11'].total, 11500);
  assert.equal(rec.days['2026-11-11'].hours[9], 1);
  assert.equal(rec.days['2026-11-11'].models['claude-opus-5.5'].total, 11500);
});

test('aggregateUsageRollup excludes subagents from sessions, filters ranges, and picks book yardstick', () => {
  const now = new Date(2026, 10, 14, 12, 0, 0);
  const dToday = usageCore.homeDayKey(now);
  const d10 = usageCore.homeDayKey(new Date(2026, 10, 4, 12, 0, 0));
  const d45 = usageCore.homeDayKey(new Date(2026, 8, 25, 12, 0, 0));

  const records = [
    {
      cascadeId: 'main-1',
      subagent: false,
      days: {
        [dToday]: {
          calls: 3,
          input: 10000,
          output: 2000,
          cacheRead: 30000,
          cacheWrite: 0,
          total: 42000,
          hours: (() => { const a = new Array(24).fill(0); a[15] = 3; return a; })(),
          models: { 'Gemini 4 Argon': { input: 10000, output: 2000, cacheRead: 30000, cacheWrite: 0, total: 42000, calls: 3 } },
        },
        [d45]: {
          calls: 1,
          input: 5000,
          output: 1000,
          cacheRead: 0,
          cacheWrite: 0,
          total: 6000,
          hours: (() => { const a = new Array(24).fill(0); a[8] = 1; return a; })(),
          models: { 'Claude Opus': { input: 5000, output: 1000, cacheRead: 0, cacheWrite: 0, total: 6000, calls: 1 } },
        },
      },
    },
    {
      cascadeId: 'sub-1',
      subagent: true,
      days: {
        [d10]: {
          calls: 2,
          input: 8000,
          output: 2000,
          cacheRead: 0,
          cacheWrite: 0,
          total: 10000,
          hours: (() => { const a = new Array(24).fill(0); a[15] = 2; return a; })(),
          models: { 'Gemini 4 Argon': { input: 8000, output: 2000, cacheRead: 0, cacheWrite: 0, total: 10000, calls: 2 } },
        },
      },
    },
  ];

  const all = usageCore.aggregateUsageRollup(records, 'all', 0.0, true, now);
  assert.equal(all.sessions, 1); // sub-1 excluded!
  assert.equal(all.calls, 6);
  assert.equal(all.tokens, 58000);
  assert.equal(all.activeDays, 3);
  assert.equal(all.peakHour, '下午 3 点');
  assert.equal(all.model, 'Gemini 4 Argon');
  assert.match(all.funBook, /《道德经》/);

  const seven = usageCore.aggregateUsageRollup(records, '7d', 0.0, true, now);
  assert.equal(seven.sessions, 1);
  assert.equal(seven.calls, 3);
  assert.equal(seven.tokens, 42000);
  assert.equal(seven.activeDays, 1);

  const thirty = usageCore.aggregateUsageRollup(records, '30d', 0.0, false, now);
  assert.equal(thirty.tokens, 52000);
  assert.equal(thirty.activeDays, 2);
});

test('homeHeatGrid produces Sunday-aligned 26+ week cells with levels 0..5', () => {
  const now = new Date(2026, 10, 14, 12, 0, 0); // Saturday
  const dToday = usageCore.homeDayKey(now);
  const dPrev = usageCore.homeDayKey(new Date(2026, 10, 13, 12, 0, 0));
  const grid = usageCore.homeHeatGrid({ [dToday]: 10000, [dPrev]: 1500 }, now);
  assert.ok(grid.cells.length >= 26 * 7);
  assert.equal(grid.cells[0].date.length, 10);
  const last = grid.cells[grid.cells.length - 1];
  assert.equal(last.date, dToday);
  assert.equal(last.level, 5);
  const prevCell = grid.cells.find((c) => c.date === dPrev);
  assert.equal(prevCell.level, 1);
});

test('homeChartTicks never produce overlapping labels', () => {
  const widths = new Array(30).fill(42);
  const ticks = usageCore.homeChartTicks(widths, 420, 8, 2);
  assert.ok(ticks.length >= 1);
  assert.equal(ticks[ticks.length - 1].index, 29);
  for (let i = 1; i < ticks.length; i++) {
    assert.ok(ticks[i - 1].left + widths[ticks[i - 1].index] + 8 <= ticks[i].left);
  }
});

test('analyzeActiveConversation handles empty and populated trajectories', () => {
  const empty = usageCore.analyzeActiveConversation(null);
  assert.equal(empty.calls, 0);
  assert.equal(empty.contextUsed, 0);
  assert.equal(empty.isRunning, false);

  const traj = {
    steps: [
      { status: 3, step: { case: 'userInput' } },
      { status: 1, step: { case: 'plannerResponse', value: {} } },
    ],
    generatorMetadata: [
      {
        metadata: {
          value: {
            usage: { inputTokens: '2000', cacheReadTokens: '18000', outputTokens: '500', thinkingOutputTokens: '100' },
            streamingDuration: { seconds: '1', nanos: 0 },
            timeToFirstToken: { seconds: '0', nanos: 500000000 },
            chatStartMetadata: {
              contextWindowMetadata: {
                estimatedTokensUsed: 50000,
                maxContextTokens: 256000,
                tokenBreakdown: {
                  groups: [
                    { type: 1, name: 'System', numTokens: 10000 },
                    { type: 2, name: 'Tools', numTokens: 5000 },
                    { type: 7, name: 'Chat', numTokens: 35000 },
                  ],
                },
              },
            },
          },
        },
      },
    ],
  };
  const info = usageCore.analyzeActiveConversation(traj);
  assert.equal(info.calls, 1);
  assert.equal(info.steps, 2);
  assert.equal(info.contextUsed, 50000);
  assert.equal(info.sysTokens, 10000);
  assert.equal(info.toolsTokens, 5000);
  assert.equal(info.msgTokens, 35000);
  assert.equal(info.cacheHitPct, 90);
  assert.equal(info.lastSpeed, 500);
  assert.equal(info.isRunning, true);
  assert.equal(info.isThinking, true);
});

test('computeRingTelemetry calculates remaining percentage, color thresholds, draft deduction, and quota mode', () => {
  // 1. > 30% remaining -> ok (#257de0)
  const okRing = usageCore.computeRingTelemetry({
    activeInfo: { contextUsed: 51500, maxContextTokens: 256000 },
    draftTokens: 0,
    ringMode: 'context',
  });
  assert.equal(okRing.mode, 'context');
  assert.equal(okRing.remainingTokens, 204500);
  assert.equal(okRing.pctRound, 80);
  assert.equal(okRing.level, 'ok');
  assert.equal(okRing.color, '#257de0');

  // 2. <= 30% remaining -> warn (#fbb315)
  const warnRing = usageCore.computeRingTelemetry({
    activeInfo: { contextUsed: 185000, maxContextTokens: 256000 },
    draftTokens: 5000,
    ringMode: 'context',
  });
  assert.equal(warnRing.usedTokens, 190000);
  assert.equal(warnRing.remainingTokens, 66000);
  assert.equal(warnRing.pctRound, 26);
  assert.equal(warnRing.level, 'warn');
  assert.equal(warnRing.color, '#fbb315');

  // 3. <= 10% remaining -> danger (#dc3c3d)
  const dangerRing = usageCore.computeRingTelemetry({
    activeInfo: { contextUsed: 240000, maxContextTokens: 256000 },
    draftTokens: 0,
    ringMode: 'context',
  });
  assert.equal(dangerRing.pctRound, 6);
  assert.equal(dangerRing.level, 'danger');
  assert.equal(dangerRing.color, '#dc3c3d');

  // 4. Quota mode with valid quotaInfo vs fallback when quotaInfo is null
  const quotaRing = usageCore.computeRingTelemetry({
    activeInfo: { contextUsed: 50000, maxContextTokens: 256000 },
    quotaInfo: { effectiveRemainingPct: 71.3 },
    ringMode: 'quota',
  });
  assert.equal(quotaRing.mode, 'quota');
  assert.equal(quotaRing.pctRound, 71);
  assert.equal(quotaRing.color, '#257de0');

  const fallbackRing = usageCore.computeRingTelemetry({
    activeInfo: { contextUsed: 128000, maxContextTokens: 256000 },
    quotaInfo: null,
    ringMode: 'quota',
  });
  assert.equal(fallbackRing.mode, 'context');
  assert.equal(fallbackRing.pctRound, 50);
});

test('estimateTextTokens, normalizeQuotaData, and getActiveQuotaInfo handle CJK, code, and model pools', () => {
  assert.equal(usageCore.estimateTextTokens('').tokens, 0);
  const est = usageCore.estimateTextTokens('把右下角的圆环改成显示用量剩余 const x = 42;');
  assert.ok(est.tokens > 5);
  assert.ok(est.cjk >= 10);

  const qData = usageCore.normalizeQuotaData(
    null,
    {
      userStatus: {
        cascadeModelConfigData: {
          clientModelConfigs: [
            {
              label: 'Gemini 4 Argon (High)',
              quotaInfo: { remainingFraction: 0.75, resetTime: { seconds: String(Math.floor(Date.now() / 1000) + 3600) } },
            },
            {
              label: 'Claude Opus 5.5 (High)',
              quotaInfo: { remainingFraction: 0.2, resetTime: { seconds: String(Math.floor(Date.now() / 1000) + 7200) } },
            },
          ],
        },
      },
    }
  );
  assert.ok(qData.groups.length >= 2);
  assert.equal(qData.isFallbackOnly, true);
  assert.equal(qData.groups[0].b5h.remainingPct, 75);
  assert.equal(qData.groups[0].b5h.window, '5h');
  assert.equal(qData.groups[0].bWeek, null);
  const activeArgon = usageCore.getActiveQuotaInfo(qData, 'Gemini 4 Argon (High)');
  assert.ok(activeArgon);
  assert.equal(Math.round(activeArgon.effectiveRemainingPct), 75);

  const longWinData = usageCore.normalizeQuotaData(
    null,
    {
      userStatus: {
        cascadeModelConfigData: {
          clientModelConfigs: [
            {
              label: 'Gemini 4 Pro (High)',
              quotaInfo: { remainingFraction: 0.4, resetTime: { seconds: String(Math.floor(Date.now() / 1000) + 48 * 3600) } },
            },
          ],
        },
      },
    }
  );
  assert.equal(longWinData.groups[0].b5h, null);
  assert.equal(longWinData.groups[0].bWeek.window, 'weekly');
  assert.equal(longWinData.groups[0].bWeek.remainingPct, 40);
});

test('analyzeActiveConversation splits chatMsgTokens and toolResultsTokens without double-counting and attaches subagent telemetry', () => {
  const traj = {
    steps: [
      { status: 3, metadata: { createdAt: { seconds: '1700000000' } }, step: { case: 'userInput', value: { query: 'Inspect files' } } },
      { status: 3, metadata: { createdAt: { seconds: '1700000005' }, toolCall: { name: 'read_file' } }, step: { case: 'generic', value: {} } },
      { status: 3, metadata: { createdAt: { seconds: '1700000010' } }, step: { case: 'plannerResponse', value: { response: 'Done' } } },
    ],
    generatorMetadata: [
      {
        stepIndices: [0, 1, 2],
        metadata: {
          value: {
            modelDisplayName: 'Gemini 4 Argon (High)',
            usage: { inputTokens: '4000', cacheReadTokens: '124000', outputTokens: '500', thinkingOutputTokens: '100' },
            chatStartMetadata: {
              contextWindowMetadata: {
                estimatedTokensUsed: 131200,
                maxContextTokens: 256000,
                tokenBreakdown: {
                  groups: [
                    { type: 1, name: 'System', numTokens: 11900, children: [{ name: 'SYSTEM_PROMPT', numTokens: 11900 }] },
                    { type: 2, name: 'Tools', numTokens: 8200, children: [{ name: 'read_file', numTokens: 8200 }] },
                    {
                      type: 7,
                      name: 'Messages',
                      numTokens: 111100,
                      children: [
                        { name: '0: USER_INPUT', numTokens: 12000 },
                        { name: '1: GENERIC', numTokens: 89200 },
                        { name: '2: PLANNER_RESPONSE', numTokens: 9900 },
                      ],
                    },
                  ],
                },
              },
            },
          },
        },
      },
    ],
  };

  const info = usageCore.analyzeActiveConversation(traj, {
    cascadeId: 'parent-1',
    subagents: [
      {
        id: 'sub-abc12345',
        parentId: 'parent-1',
        rootId: 'parent-1',
        status: 1,
        createdAtSec: 1700000006,
        analysis: {
          totalCalls: 4,
          totalSteps: 12,
          totalTokens: 45000,
          totalOutput: 2100,
          contextUsed: 18000,
          lastModel: 'Gemini 4 Argon (High)',
          toolBreakdown: [{ name: 'run_command', count: 3, tokens: 4000 }],
        },
      },
    ],
  });

  // Verify no double counting: sys + tools + chatMsgTokens + toolResultsTokens === contextUsed
  assert.equal(info.sysTokens, 11900);
  assert.equal(info.toolsTokens, 8200);
  assert.equal(info.msgTokens, 111100);
  assert.equal(info.toolResultsTokens, 89200);
  assert.equal(info.chatMsgTokens, 21900);
  assert.equal(info.sysTokens + info.toolsTokens + info.chatMsgTokens + info.toolResultsTokens, 131200);

  // Verify subagent aggregation and per-turn attribution
  assert.equal(info.subagentCount, 1);
  assert.equal(info.subagentCalls, 4);
  assert.equal(info.subagentTokens, 45000);
  assert.equal(info.turnDetails.length, 1);
  assert.equal(info.turnDetails[0].toolCalls, 1);
  assert.equal(info.turnDetails[0].subagentCount, 1);
  assert.equal(info.turnDetails[0].subagentCalls, 4);
  assert.equal(info.turnDetails[0].subagentTokens, 45000);
});

test('analyzeActiveConversation exposes liveTokens and liveSpeed during Turn 1 before generatorMetadata completes', () => {
  const traj = {
    steps: [
      { status: 3, step: { case: 'userInput', value: { query: 'Hello' } } },
      {
        status: 1,
        metadata: { viewableAt: { seconds: '1000', nanos: 0 }, modelUsage: { outputTokens: '42' } },
        step: { case: 'plannerResponse', value: { thinking: 'Analyzing the workspace files carefully...', response: '' } },
      },
    ],
    generatorMetadata: [],
  };
  const info = usageCore.analyzeActiveConversation(traj, { cascadeId: 'new-c1', nowSec: 1002 });
  assert.equal(info.calls, 0);
  assert.equal(info.steps, 2);
  assert.equal(info.totalTokens, 0);
  assert.equal(info.isRunning, true);
  assert.equal(info.isThinking, true);
  assert.equal(info.liveTokens, 42);
  assert.equal(info.liveSpeed, 21);
  assert.equal(info.displaySpeed, 21);
});

test('getActiveQuotaInfo prioritizes Argon and Claude/GPT before matching specific or default Gemini groups', () => {
  const quota = {
    groups: [
      { name: 'Gemini', buckets: [{ window: '5h', disabled: false, remainingPct: 60 }] },
      { name: 'Gemini 4 Argon', buckets: [{ window: '5h', disabled: false, remainingPct: 25 }] },
      { name: 'Gemini 3.8 Flash', buckets: [{ window: '5h', disabled: false, remainingPct: 90 }] },
      { name: 'Claude / GPT', buckets: [{ window: 'weekly', disabled: false, remainingPct: 40 }] },
    ],
    modelConfigs: [],
  };
  assert.equal(usageCore.getActiveQuotaInfo(quota, 'Gemini 4 Argon (High)')?.groupName, 'Gemini 4 Argon');
  assert.equal(usageCore.getActiveQuotaInfo(quota, 'Gemini 3.8 Flash (Low)')?.groupName, 'Gemini 3.8 Flash');
  assert.equal(usageCore.getActiveQuotaInfo(quota, 'Gemini 4 Hydrogen Extra')?.groupName, 'Gemini');
  assert.equal(usageCore.getActiveQuotaInfo(quota, 'Claude Opus 5.5')?.groupName, 'Claude / GPT');
});

test('analyzeActiveConversation tracks growing usage when chatStartMetadata repeats stale Turn 1 values or omits contextWindowMetadata', () => {
  const staleStartCw = {
    estimatedTokensUsed: 30000,
    maxContextTokens: 734000,
    tokenBreakdown: {
      groups: [
        { type: 1, name: 'System', numTokens: 12000 },
        { type: 2, name: 'Tools', numTokens: 8000 },
        {
          type: 7,
          name: 'Messages',
          numTokens: 10000,
          children: [
            { name: '0: USER_INPUT', numTokens: 4000 },
            { name: '1: PLANNER_RESPONSE', numTokens: 6000 },
          ],
        },
      ],
    },
  };
  const traj = {
    steps: [
      { status: 3, step: { case: 'userInput', value: { query: 'Turn 1' } } },
      { status: 3, step: { case: 'plannerResponse', value: { response: 'Reply 1' } } },
      { status: 3, step: { case: 'userInput', value: { query: 'Inspect large codebase' } } },
      { status: 3, metadata: { toolCall: { name: 'read_file' } }, step: { case: 'viewFile', value: { absolutePathUri: 'file:///repo/big.js', content: 'x'.repeat(4000) } } },
      { status: 3, step: { case: 'plannerResponse', value: { response: 'Done inspecting.' } } },
    ],
    generatorMetadata: [
      {
        stepIndices: [0, 1],
        metadata: {
          value: {
            modelDisplayName: 'Orchestrator (Carbon)',
            usage: { inputTokens: '10000', cacheReadTokens: '18000', outputTokens: '2000' },
            chatStartMetadata: { contextWindowMetadata: staleStartCw },
          },
        },
      },
      {
        stepIndices: [2, 3, 4],
        metadata: {
          value: {
            modelDisplayName: 'Orchestrator (Carbon)',
            usage: { inputTokens: '25000', cacheReadTokens: '380000', outputTokens: '2000', thinkingOutputTokens: '0' },
            // Stale Turn 1 chatStartMetadata repeated across handoff / tool loop
            chatStartMetadata: { contextWindowMetadata: staleStartCw },
          },
        },
      },
      {
        stepIndices: [4],
        metadata: {
          value: {
            modelDisplayName: 'Orchestrator (Carbon)',
            usage: { inputTokens: '25000', cacheReadTokens: '380000', outputTokens: '2000' },
            // Partial cwMeta with only maxContextTokens (must not zero out contextUsed)
            chatStartMetadata: { contextWindowMetadata: { maxContextTokens: 734000 } },
          },
        },
      },
    ],
  };

  const info = usageCore.analyzeActiveConversation(traj, { cascadeId: 'carbon-1' });
  assert.equal(info.maxContextTokens, 734000);
  assert.equal(info.contextUsed, 407000);
  assert.equal(info.hasActiveLimits, true);
  assert.equal(info.turnDetails[info.turnDetails.length - 1].ctxUsed, 407000);
  assert.equal(
    info.sysTokens + info.toolsTokens + info.chatMsgTokens + info.toolResultsTokens + info.overheadTokens,
    info.contextUsed
  );
  assert.ok(info.overheadTokens < 1000, `Expected post-breakdown reconciliation to avoid huge overhead, got ${info.overheadTokens}`);

  const ring = usageCore.computeRingTelemetry({ activeInfo: info, ringMode: 'context' });
  assert.equal(ring.pctRound, 45);
});

test('analyzeActiveConversation handles post-checkpoint compaction and ISO/string timestamps & durations', () => {
  const traj = {
    steps: [
      { status: 3, metadata: { createdAt: '2026-11-17T12:00:00Z' }, step: { case: 'userInput', value: { query: 'Before compact' } } },
      { status: 3, metadata: { createdAt: '2026-11-17T12:01:00Z' }, step: { case: 'plannerResponse', value: { response: 'Long output' } } },
      { status: 3, metadata: { createdAt: '2026-11-17T12:02:00Z' }, step: { case: 'checkpoint', value: {} } },
      { status: 3, metadata: { createdAt: '2026-11-17T12:03:00Z' }, step: { case: 'userInput', value: { query: 'After compact' } } },
      { status: 3, metadata: { createdAt: '2026-11-17T12:04:00Z' }, step: { case: 'plannerResponse', value: { response: 'Compact reply' } } },
    ],
    generatorMetadata: [
      {
        stepIndices: [0, 1],
        metadata: {
          value: {
            modelDisplayName: 'Gemini 4 Argon (High)',
            usage: { inputTokens: '10000', cacheReadTokens: '190000', outputTokens: '5000' },
            streamingDuration: '2.5s',
            timeToFirstToken: '0.5s',
            chatStartMetadata: { checkpointIndex: -1, contextWindowMetadata: { maxContextTokens: 256000 } },
          },
        },
      },
      {
        stepIndices: [3, 4],
        metadata: {
          value: {
            modelDisplayName: 'Gemini 4 Argon (High)',
            usage: { inputTokens: '4000', cacheReadTokens: '26000', outputTokens: '1000' },
            streamingDuration: '1.0s',
            timeToFirstToken: '0.25s',
            chatStartMetadata: { checkpointIndex: 2, contextWindowMetadata: { maxContextTokens: 256000 } },
          },
        },
      },
    ],
  };

  const info = usageCore.analyzeActiveConversation(traj, { cascadeId: 'compact-1' });
  assert.equal(info.contextUsed, 31000);
  assert.equal(info.lastSpeed, 1000);
  assert.equal(info.lastTtft, 0.25);
  assert.equal(usageCore.durSec('1.5s'), 1.5);
  assert.equal(Math.floor(usageCore.tsSec('2026-11-17T12:00:00Z')), Math.floor(Date.parse('2026-11-17T12:00:00Z') / 1000));

  const rec = usageCore.analyzeTrajectoryForUsage(traj, { stepCount: 5, lastModifiedTime: '2026-11-17T12:04:00Z' }, 'compact-1');
  assert.equal(rec.lastModifiedSec, Math.floor(Date.parse('2026-11-17T12:04:00Z') / 1000));
  assert.equal(rec.calls, 2);
});

test('analyzeActiveConversation merges consecutive user inputs, handles alternate userInput shapes, and avoids counting tool calls as turns', () => {
  assert.equal(usageCore.isUserTurnBoundary({ step: { case: 'userInput' } }), true);
  assert.equal(usageCore.isUserTurnBoundary({ type: 'CORTEX_STEP_TYPE_USER_INPUT' }), true);
  assert.equal(usageCore.isUserTurnBoundary({ type: 'USER_INPUT' }), true);
  assert.equal(usageCore.isUserTurnBoundary({ userInput: { query: 'hi' } }), true);
  assert.equal(usageCore.isUserTurnBoundary({ step: { case: 'plannerResponse' } }), false);

  const cleaned = usageCore.extractUserPromptText({
    type: 'CORTEX_STEP_TYPE_USER_INPUT',
    userInput: {
      query: '<CONTEXT_SUMMARY>ignore</CONTEXT_SUMMARY><USER_REQUEST>\nFix turn badge alignment\n</USER_REQUEST><ADDITIONAL_METADATA>ts</ADDITIONAL_METADATA>',
    },
  });
  assert.equal(cleaned, 'Fix turn badge alignment');

  // Consecutive user inputs (cancelled + follow-up + duplicate) before first model response,
  // followed by multi-step tool loop including a call with missing stepIndices: []
  const traj = {
    steps: [
      { status: 3, metadata: { createdAt: { seconds: '1700001000' } }, type: 'CORTEX_STEP_TYPE_USER_INPUT', userInput: { query: 'First question' } },
      { status: 3, metadata: { createdAt: { seconds: '1700001001' } }, step: { case: 'userInput', value: { query: 'First question' } } },
      { status: 3, metadata: { createdAt: { seconds: '1700001002' } }, step: { case: 'userInput', value: { query: 'Extra detail' } } },
      { status: 3, metadata: { createdAt: { seconds: '1700001005' } }, step: { case: 'plannerResponse', value: { response: 'Calling tool' } } },
      { status: 3, metadata: { createdAt: { seconds: '1700001006' }, toolCall: { name: 'read_file' } }, step: { case: 'viewFile', value: {} } },
      { status: 3, metadata: { createdAt: { seconds: '1700001010' } }, step: { case: 'plannerResponse', value: { response: 'Turn 1 done' } } },
      { status: 3, metadata: { createdAt: { seconds: '1700002000' } }, type: 'USER_INPUT', userInput: { text: 'Second question' } },
      { status: 3, metadata: { createdAt: { seconds: '1700002005' } }, step: { case: 'plannerResponse', value: { response: 'Turn 2 done' } } },
    ],
    generatorMetadata: [
      {
        stepIndices: [3],
        metadata: { value: { modelDisplayName: 'Gemini 4 Neon', usage: { inputTokens: '5000', cacheReadTokens: '10000', outputTokens: '300' } } },
      },
      {
        // Missing stepIndices in the middle of Turn 1 must stay in Turn 1, NOT jump to Turn 2
        stepIndices: [],
        metadata: { value: { modelDisplayName: 'Gemini 4 Neon', usage: { inputTokens: '6000', cacheReadTokens: '12000', outputTokens: '400' } } },
      },
      {
        stepIndices: [5],
        metadata: { value: { modelDisplayName: 'Gemini 4 Neon', usage: { inputTokens: '7000', cacheReadTokens: '15000', outputTokens: '500' } } },
      },
      {
        stepIndices: [7],
        metadata: { value: { modelDisplayName: 'Gemini 4 Neon', usage: { inputTokens: '8000', cacheReadTokens: '20000', outputTokens: '600' } } },
      },
    ],
  };

  const info = usageCore.analyzeActiveConversation(traj, {
    cascadeId: 'turns-test-1',
    subagents: [
      {
        id: 'sub-turn1',
        createdAtMs: 1700001007000,
        calls: 2,
        totalTokens: 9000,
      },
    ],
  });

  assert.equal(info.turns, 2);
  assert.equal(info.turnDetails.length, 2);
  assert.equal(info.turnDetails[0].turn, 1);
  assert.equal(info.turnDetails[0].calls, 3);
  assert.equal(info.turnDetails[0].output, 1200);
  assert.equal(info.turnDetails[0].toolCalls, 1);
  assert.equal(info.turnDetails[0].userPreview, 'First question / Extra detail');
  assert.equal(info.turnDetails[0].subagentCount, 1);
  assert.equal(info.turnDetails[0].subagentTokens, 9000);
  assert.equal(info.subagents[0].rootTurnIndex, 1);

  assert.equal(info.turnDetails[1].turn, 2);
  assert.equal(info.turnDetails[1].calls, 1);
  assert.equal(info.turnDetails[1].output, 600);
  assert.equal(info.turnDetails[1].userPreview, 'Second question');
  assert.equal(info.turnDetails[1].subagentCount, 0);

  // When ALL generatorMetadata lack stepIndices, 1 user turn with 3 model calls still counts as 1 turn
  const noIndicesTraj = {
    steps: [
      { status: 3, step: { case: 'userInput', value: { query: 'Single turn tool loop' } } },
      { status: 3, step: { case: 'plannerResponse', value: { response: 'Step 1' } } },
      { status: 3, step: { case: 'viewFile', value: {} } },
      { status: 3, step: { case: 'plannerResponse', value: { response: 'Step 2' } } },
    ],
    generatorMetadata: [
      { metadata: { value: { usage: { inputTokens: '2000', outputTokens: '200' } } } },
      { metadata: { value: { usage: { inputTokens: '4000', outputTokens: '300' } } } },
      { metadata: { value: { usage: { inputTokens: '6000', outputTokens: '400' } } } },
    ],
  };
  const noIdxInfo = usageCore.analyzeActiveConversation(noIndicesTraj);
  assert.equal(noIdxInfo.turns, 1);
  assert.equal(noIdxInfo.turnDetails.length, 1);
  assert.equal(noIdxInfo.turnDetails[0].calls, 3);
  assert.equal(noIdxInfo.turnDetails[0].output, 900);
});

test('streaming new turn closes previous turn boundary and prevents tool/badge bleed, plus alternate userInput pending estimation', () => {
  const traj = {
    steps: [
      { status: 3, metadata: { createdAt: { seconds: '1700001000' } }, type: 'CORTEX_STEP_TYPE_USER_INPUT', userInput: { query: 'Turn 1' } },
      { status: 3, metadata: { createdAt: { seconds: '1700001005' } }, step: { case: 'plannerResponse', value: { response: 'Done 1' } } },
      { status: 3, metadata: { createdAt: { seconds: '1700002000' } }, type: 'CORTEX_STEP_TYPE_USER_INPUT', userInput: { query: 'Turn 2 streaming prompt with detail' } },
      { status: 3, metadata: { createdAt: { seconds: '1700002001' }, toolCall: { name: 'read_file' } }, step: { case: 'viewFile', value: { content: 'abc' } } },
      { status: 2, metadata: { createdAt: { seconds: '1700002002' } }, step: { case: 'plannerResponse', value: { response: 'Streaming...' } } },
    ],
    generatorMetadata: [
      {
        stepIndices: [1],
        metadata: {
          value: {
            modelDisplayName: 'Gemini 4 Neon',
            usage: { inputTokens: '4000', cacheReadTokens: '6000', outputTokens: '500' },
          },
        },
      },
    ],
  };

  const info = usageCore.analyzeActiveConversation(traj, { cascadeId: 'streaming-boundary-1' });
  assert.equal(info.turns, 1);
  assert.equal(info.turnDetails.length, 1);
  assert.equal(info.turnDetails[0].userStepIdx, 0);
  assert.equal(info.turnDetails[0].nextUserStepIdx, 2, 'Turn 1 must be closed at Turn 2 user boundary');
  assert.equal(info.turnDetails[0].nextStartTimeSec, 1700002000);
  assert.equal(info.turnDetails[0].toolCalls, 0, 'Turn 2 tool call must not leak into Turn 1');
  assert.ok(info.contextUsed > 10500, 'Pending Turn 2 userInput/tool/streaming tokens should increment contextUsed');
});

test('analyzeTrajectoryForUsage avoids double-counting when generatorMetadata omits stepIndices and normalizes numeric epoch seconds', () => {
  const traj = {
    steps: [
      { status: 3, metadata: { createdAt: 1700001000 }, step: { case: 'userInput', value: { query: 'Q1' } } },
      {
        status: 3,
        metadata: {
          createdAt: 1700001005,
          modelUsage: { modelDisplayName: 'Gemini 4 Neon', inputTokens: '3000', outputTokens: '400' },
        },
        step: { case: 'plannerResponse', value: { response: 'A1' } },
      },
      { status: 3, metadata: { createdAt: 1700002000 }, step: { case: 'userInput', value: { query: 'Q2' } } },
      {
        status: 3,
        metadata: {
          createdAt: 1700002005,
          modelUsage: { modelDisplayName: 'Gemini 4 Neon', inputTokens: '5000', outputTokens: '600' },
        },
        step: { case: 'plannerResponse', value: { response: 'A2' } },
      },
    ],
    generatorMetadata: [
      {
        metadata: { value: { modelDisplayName: 'Gemini 4 Neon', usage: { inputTokens: '3000', outputTokens: '400' } } },
      },
      {
        metadata: { value: { modelDisplayName: 'Gemini 4 Neon', usage: { inputTokens: '5000', outputTokens: '600' } } },
      },
    ],
  };

  const rec = usageCore.analyzeTrajectoryForUsage(traj, { stepCount: 4, lastModifiedTime: 1700002005 }, 'no-idx-usage');
  assert.equal(rec.calls, 2, 'Must not double-count step modelUsage when generatorMetadata lacks stepIndices');
  const dayKeys = Object.keys(rec.days);
  assert.equal(dayKeys.length, 1);
  assert.ok(/^2023-11-1[45]$/.test(dayKeys[0]), `Expected numeric epoch seconds to normalize to 2023-11-14/15, got ${dayKeys[0]}`);
  assert.equal(rec.days[dayKeys[0]].total, 9000);
});

test('timestamp-fallback turn bucketing does not let a 0-timestamp call swallow later user turns', () => {
  const traj = {
    steps: [
      { status: 3, metadata: { createdAt: { seconds: '1700001000' } }, step: { case: 'userInput', value: { query: 'First' } } },
      { status: 3, metadata: { createdAt: { seconds: '1700001005' } }, step: { case: 'plannerResponse', value: { response: 'R1' } } },
      { status: 3, metadata: { createdAt: { seconds: '1700002000' } }, step: { case: 'userInput', value: { query: 'Second' } } },
      { status: 3, metadata: { createdAt: { seconds: '1700002005' } }, step: { case: 'plannerResponse', value: { response: 'R2' } } },
    ],
    generatorMetadata: [
      { metadata: { value: { usage: { inputTokens: '1000', outputTokens: '100' } } } },
      { metadata: { value: { createdAt: { seconds: '1700001005' }, usage: { inputTokens: '2000', outputTokens: '200' } } } },
      { metadata: { value: { createdAt: { seconds: '1700002005' }, usage: { inputTokens: '3000', outputTokens: '300' } } } },
    ],
  };

  const info = usageCore.analyzeActiveConversation(traj, { cascadeId: 'zero-ts-fallback' });
  assert.equal(info.turns, 2);
  assert.equal(info.turnDetails[0].calls, 2);
  assert.equal(info.turnDetails[0].userPreview, 'First');
  assert.equal(info.turnDetails[1].calls, 1);
  assert.equal(info.turnDetails[1].userPreview, 'Second');
});

test('analyzeActiveConversation and analyzeTrajectoryForUsage parse remote/cloud AgentState step modelUsage, timings, prompts, and modelInfo limits', () => {
  const remoteAgentState = {
    conversationId: '9108d632-06be-4d5d-8338-3e81f464fbfd',
    status: 1,
    fullyIdle: true,
    turns: [
      { startStepIndex: 0, startTimeMs: 1795180381431 },
      { startStepIndex: 4, startTimeMs: 1795181503618 },
    ],
    trajectorySlice: {
      conversationId: '9108d632-06be-4d5d-8338-3e81f464fbfd',
      totalStepsLength: 6,
      stepsSlice: { startIndex: 0 },
      stepsInSlice: [
        {
          status: 3,
          metadata: {
            createdAt: { seconds: '1795180381', nanos: 0 },
            sourceTrajectoryStepInfo: { stepIndex: 0, cascadeId: 'v1/default/jetski_remote_agents_3p/9108d632-06be-4d5d-8338-3e81f464fbfd' },
          },
          step: {
            case: 'userInput',
            value: {
              query: '',
              userResponse: '看看 issue #4',
              items: [{ chunk: { case: 'text', value: '看看 issue #4' } }],
            },
          },
        },
        {
          status: 3,
          metadata: {
            createdAt: { seconds: '1795180385', nanos: 0 },
            viewableAt: { seconds: '1795180388', nanos: 0 },
            finishedGeneratingAt: { seconds: '1795180390', nanos: 0 },
            modelUsage: {
              inputTokens: '16834',
              cacheReadTokens: '0',
              cacheWriteTokens: '0',
              outputTokens: '200',
              thinkingOutputTokens: '120',
              responseOutputTokens: '80',
            },
            modelInfo: {
              displayName: 'Gemini 4 Neon (High)',
              modelName: 'gemini-4-neon-high',
              maxTokens: 1048576,
              maxOutputTokens: 262144,
            },
            sourceTrajectoryStepInfo: { stepIndex: 1 },
          },
          step: { case: 'plannerResponse', value: { response: '' } },
        },
        {
          status: 3,
          metadata: {
            createdAt: { seconds: '1795180390', nanos: 500000000 },
            toolSummary: 'Read inject.js',
            sourceTrajectoryStepInfo: { stepIndex: 2 },
          },
          step: {
            case: 'viewFile',
            value: { absolutePathUri: 'file:///home/antigravity/repo/inject.js', content: '', lineRangeBytes: 8372 },
          },
        },
        {
          status: 3,
          metadata: {
            createdAt: { seconds: '1795180392', nanos: 0 },
            viewableAt: { seconds: '1795180395', nanos: 0 },
            finishedGeneratingAt: { seconds: '1795180400', nanos: 0 },
            modelUsage: {
              inputTokens: '5000',
              cacheReadTokens: '16834',
              cacheWriteTokens: '0',
              outputTokens: '1000',
              thinkingOutputTokens: '400',
              responseOutputTokens: '600',
            },
            modelInfo: {
              displayName: 'Gemini 4 Neon (High)',
              modelName: 'gemini-4-neon-high',
              maxTokens: 1048576,
            },
            sourceTrajectoryStepInfo: { stepIndex: 3 },
          },
          step: { case: 'plannerResponse', value: { response: '分析完成。' } },
        },
        {
          status: 3,
          metadata: {
            createdAt: { seconds: '1795181503', nanos: 0 },
            sourceTrajectoryStepInfo: { stepIndex: 4 },
          },
          step: {
            case: 'userInput',
            value: {
              query: '',
              userResponse: '@[Quote] 就这个计划回复建议',
              items: [
                { chunk: { case: 'item', value: { scopeItem: { case: 'textBlock', value: { content: '方案 A' } } } } },
                { chunk: { case: 'text', value: ' 就这个计划回复建议' } },
              ],
            },
          },
        },
        {
          status: 3,
          metadata: {
            createdAt: { seconds: '1795181510', nanos: 0 },
            viewableAt: { seconds: '1795181513', nanos: 0 },
            finishedGeneratingAt: { seconds: '1795181515', nanos: 0 },
            modelUsage: {
              inputTokens: '2345',
              cacheReadTokens: '22434',
              cacheWriteTokens: '0',
              outputTokens: '400',
              thinkingOutputTokens: '100',
              responseOutputTokens: '300',
            },
            modelInfo: {
              displayName: 'Gemini 4 Hydrogen (High)',
              modelName: 'gemini-4-hydrogen-high',
              maxTokens: 1048576,
            },
            sourceTrajectoryStepInfo: { stepIndex: 5 },
          },
          step: { case: 'plannerResponse', value: { response: '已回复 Issue #4。' } },
        },
      ],
      // Remote/Cloud mode populates generatorMetadatasInSlice with empty metadata: {} stubs
      generatorMetadatasInSlice: [0, 1, 2, 3, 4, 5].map((i) => ({
        stepIndices: [i],
        metadata: {},
        plannerConfig: { modelName: i < 4 ? 'Gemini 4 Neon (High)' : 'Gemini 4 Hydrogen (High)' },
      })),
    },
  };

  const info = usageCore.analyzeActiveConversation(remoteAgentState, { cascadeId: remoteAgentState.conversationId });
  assert.equal(info.calls, 3, 'Must count real model calls, not empty generatorMetadata stubs');
  assert.equal(info.totalCalls, 3);
  assert.equal(info.turns, 2);
  assert.equal(info.steps, 6);
  assert.equal(info.lastModel, 'Gemini 4 Hydrogen (High)');
  assert.equal(info.maxContextTokens, 1048576);
  assert.equal(info.hasActiveLimits, true);
  assert.equal(info.hasExactContextLimits, false);
  assert.equal(info.contextUsed, 2345 + 22434 + 300);
  assert.equal(
    info.sysTokens + info.toolsTokens + info.chatMsgTokens + info.toolResultsTokens + info.overheadTokens,
    info.contextUsed
  );
  assert.ok(info.sysTokens > 15000, 'Should attribute Call 0 base prompt to sysTokens when tokenBreakdown is absent');
  assert.equal(info.displaySpeed, 200);
  assert.equal(info.avgTtft, 3);
  assert.equal(info.turnDetails.length, 2);
  assert.equal(info.turnDetails[0].userPreview, '看看 issue #4');
  assert.equal(info.turnDetails[0].toolCalls, 1);
  assert.equal(info.turnDetails[1].userPreview, '方案 A 就这个计划回复建议');
  assert.equal(info.turnDetails[1].model, 'Gemini 4 Hydrogen (High)');
  assert.equal(info.toolBreakdown[0].name, 'read_file');

  const rollup = usageCore.analyzeTrajectoryForUsage(
    remoteAgentState,
    { stepCount: 0, cloud: true, lastModifiedTime: { seconds: '1795181515' } },
    remoteAgentState.conversationId
  );
  assert.equal(rollup.calls, 3);
  assert.equal(rollup.summaryStepCount, 0);
  assert.equal(rollup.stepCount, 6);
  const day = Object.values(rollup.days)[0];
  assert.ok(day.models['Gemini 4 Neon (High)']);
  assert.ok(day.models['Gemini 4 Hydrogen (High)']);
  assert.equal(day.models.unknown, undefined);
});

test('normalizeAgentStateToTrajectory handles sliced steps, contextWindowUsage tokenGroups, and model slug prettification', () => {
  const slicedState = {
    conversationId: 'sliced-remote-1',
    status: 1,
    fullyIdle: true,
    contextWindowUsage: {
      estimatedTokensUsed: 290000,
      maxContextTokens: 734000,
      tokenGroups: [
        { name: 'System Prompt', type: 1, numTokens: 4000, children: [] },
        { name: 'Skills', type: 5, numTokens: 5000, children: [] },
        { name: 'Plugins', type: 9, numTokens: 1000, children: [] },
        { name: 'Tools', type: 2, numTokens: 8000, children: [] },
        { name: 'Mcp Tools', type: 4, numTokens: 2000, children: [] },
        { name: 'Chat Messages', type: 7, numTokens: 270000, children: [] },
      ],
    },
    trajectorySlice: {
      conversationId: 'sliced-remote-1',
      totalStepsLength: 250,
      stepsSlice: { startIndex: -2 },
      stepsInSlice: [
        {
          status: 3,
          metadata: { createdAt: { seconds: '1795180000' }, sourceTrajectoryStepInfo: { stepIndex: 248 } },
          step: { case: 'userInput', value: { userResponse: 'Continue' } },
        },
        {
          status: 3,
          metadata: {
            createdAt: { seconds: '1795180005' },
            modelUsage: { inputTokens: '5000', cacheReadTokens: '280000', outputTokens: '600', thinkingOutputTokens: '100', responseOutputTokens: '500' },
            modelInfo: { displayName: 'gemini-4-hydrogen-xhigh', modelName: 'gemini-4-hydrogen-xhigh', maxTokens: 1000000 },
            sourceTrajectoryStepInfo: { stepIndex: 249 },
          },
          step: { case: 'plannerResponse', value: { response: 'Done' } },
        },
      ],
      generatorMetadatasInSlice: [
        { stepIndices: [249], metadata: {}, plannerConfig: { modelName: 'Gemini 4 Hydrogen (XHigh)' } },
      ],
    },
  };

  const info = usageCore.analyzeActiveConversation(slicedState);
  assert.equal(info.steps, 250);
  assert.equal(info.totalSteps, 250);
  assert.equal(info.maxContextTokens, 734000);
  assert.equal(info.hasExactContextLimits, true);
  assert.equal(info.sysTokens, 10000);
  assert.equal(info.toolsTokens, 10000);
  assert.equal(info.lastModel, 'Gemini 4 Hydrogen (XHigh)');
  assert.equal(info.turnDetails.length, 1);
  assert.equal(info.turnDetails[0].userStepIdx, 248);
  assert.equal(info.turnDetails[0].lastStepIdx, 249);
});

test('analyzeActiveConversation tracks multi-step tool progress, toolSummary, turnSteps, and awaitingNextTurn accurately', () => {
  const midTurn = {
    steps: [
      { status: 3, step: { case: 'userInput', value: { query: '重构桌面宠物' } } },
      { status: 3, step: { case: 'plannerResponse', value: { thinking: 'plan', toolCalls: [{ name: 'read_file' }] } } },
      {
        status: 3,
        metadata: { toolCall: { name: 'read_file' }, toolSummary: '读取 DesktopNeko.cs' },
        step: { case: 'viewFile', value: { absolutePathUri: 'file:///DesktopNeko.cs' } },
      },
      {
        status: 3,
        metadata: { toolCall: { name: 'run_command' }, toolSummary: '编译打包安装器' },
        step: { case: 'runCommand', value: {} },
      },
    ],
    generatorMetadata: [],
  };
  const infoMid = usageCore.analyzeActiveConversation(midTurn, { cascadeId: 'turn-progress-1' });
  assert.equal(infoMid.turnSteps, 3);
  assert.equal(infoMid.awaitingNextTurn, true);
  assert.equal(infoMid.recentSteps.length, 3);
  assert.equal(infoMid.recentSteps[1].summary, '读取 DesktopNeko.cs');
  assert.equal(infoMid.recentSteps[2].summary, '编译打包安装器');
  assert.equal(infoMid.recentSteps[2].tool, 'run_command');

  const doneTurn = {
    steps: [
      ...midTurn.steps,
      { status: 3, step: { case: 'plannerResponse', value: { response: '已全部完成！' } } },
    ],
    generatorMetadata: [],
  };
  const infoDone = usageCore.analyzeActiveConversation(doneTurn, { cascadeId: 'turn-progress-1' });
  assert.equal(infoDone.turnSteps, 4);
  assert.equal(infoDone.awaitingNextTurn, false);
  assert.equal(infoDone.isRunning, false);
});

test('analyzeActiveConversation immediately reflects tail /compact checkpoint before next LLM turn', () => {
  const baseTraj = {
    steps: [
      { status: 3, metadata: { createdAt: '2026-11-23T04:00:00Z' }, step: { case: 'userInput', value: { query: 'First question' } } },
      { status: 3, metadata: { createdAt: '2026-11-23T04:01:00Z' }, step: { case: 'plannerResponse', value: { response: 'First reply' } } },
      { status: 3, metadata: { createdAt: '2026-11-23T04:50:00Z' }, step: { case: 'userInput', value: { query: 'Heavy question' } } },
      { status: 3, metadata: { createdAt: '2026-11-23T04:55:00Z' }, step: { case: 'plannerResponse', value: { response: 'Heavy reply' } } },
      { status: 3, metadata: { createdAt: '2026-11-23T05:00:00Z' }, step: { case: 'userInput', value: { query: '/compact' } } },
      {
        status: 3,
        metadata: {
          createdAt: '2026-11-23T05:00:10Z',
          modelUsage: {
            inputTokens: 2890,
            cacheReadTokens: 401391,
            outputTokens: 3697,
            thinkingOutputTokens: 58,
            responseOutputTokens: 3639,
          },
        },
        step: { case: 'checkpoint', value: {} },
      },
    ],
    generatorMetadata: [
      {
        stepIndices: [1],
        metadata: {
          value: {
            modelDisplayName: 'Gemini 4 Neon',
            usage: { inputTokens: 16629, cacheReadTokens: 0, outputTokens: 500, responseOutputTokens: 400 },
            chatStartMetadata: { checkpointIndex: -1, contextWindowMetadata: { maxContextTokens: 512000, estimatedTokensUsed: 23100 } },
          },
        },
      },
      {
        stepIndices: [3],
        metadata: {
          value: {
            modelDisplayName: 'Gemini 4 Neon',
            usage: { inputTokens: 3000, cacheReadTokens: 398390, outputTokens: 1980, responseOutputTokens: 900 },
            chatStartMetadata: { checkpointIndex: -1, contextWindowMetadata: { maxContextTokens: 512000, estimatedTokensUsed: 391444 } },
          },
        },
      },
    ],
  };

  // Immediately after /compact (no post-compact LLM turn yet):
  const rightAfter = usageCore.analyzeActiveConversation(baseTraj, { cascadeId: 'tail-compact-1' });
  assert.equal(rightAfter.compactedAtTail, true);
  assert.equal(rightAfter.contextUsed, 16629 + 3639, 'Must immediately drop from 402K to baseSysTools + summaryTokens');
  assert.ok(rightAfter.contextPct < 10, `Expected < 10% right after compact, got ${rightAfter.contextPct}`);
  assert.equal(rightAfter.checkpoints.length, 1);
  assert.equal(rightAfter.checkpoints[0].stepIdx, 5);
  assert.equal(rightAfter.checkpoints[0].beforeCtx, 402290);
  assert.equal(rightAfter.checkpoints[0].afterCtx, 16629 + 3639);
  assert.equal(rightAfter.checkpoints[0].isEstimated, true);
  assert.equal(rightAfter.checkpoints[0].savedTokens, 402290 - (16629 + 3639));

  // Once the next turn arrives, switch seamlessly to server-measured post-compact usage:
  const afterNextTurn = {
    steps: [
      ...baseTraj.steps,
      { status: 3, metadata: { createdAt: '2026-11-23T05:01:00Z' }, step: { case: 'userInput', value: { query: 'Next' } } },
      { status: 3, metadata: { createdAt: '2026-11-23T05:01:05Z' }, step: { case: 'plannerResponse', value: { response: 'Ok' } } },
    ],
    generatorMetadata: [
      ...baseTraj.generatorMetadata,
      {
        stepIndices: [7],
        metadata: {
          value: {
            modelDisplayName: 'Gemini 4 Neon',
            usage: { inputTokens: 28603, cacheReadTokens: 0, outputTokens: 880, responseOutputTokens: 500 },
            chatStartMetadata: { checkpointIndex: 0, contextWindowMetadata: { maxContextTokens: 512000, estimatedTokensUsed: 35110 } },
          },
        },
      },
    ],
  };
  const settled = usageCore.analyzeActiveConversation(afterNextTurn, { cascadeId: 'tail-compact-1' });
  assert.equal(settled.compactedAtTail, false);
  assert.equal(settled.contextUsed, 35110);
  assert.equal(settled.checkpoints.length, 1);
  assert.equal(settled.checkpoints[0].afterCtx, 28603);
  assert.equal(settled.checkpoints[0].isEstimated, false);
  assert.equal(settled.checkpoints[0].savedTokens, 402290 - 28603);
});

test('analyzeActiveConversation clears TimerCondition-bound schedule timers and honors empty manage_task list', () => {
  // Case 1: schedule timer bound to task-603 via TimerCondition auto-cancels when task-603 finishes
  const trajTimerCond = {
    steps: [
      { status: 3, step: { case: 'userInput', value: { query: 'Run build' } } },
      { status: 3, step: { case: 'plannerResponse', value: { toolCalls: [{ name: 'run_command' }] } } },
      { status: 2, step: { case: 'runCommand', value: { output: 'Tool is running as a background task with task id: conv/task-603' } } },
      { status: 3, step: { case: 'plannerResponse', value: { toolCalls: [{ name: 'schedule', args: { DurationSeconds: 300, TimerCondition: 'conv/task-603' } }] } } },
      { status: 2, step: { case: 'generic', value: { output: 'Tool is running as a background task with task id: conv/task-605' } } },
      { status: 3, step: { case: 'plannerResponse', value: { response: '等待测试完成。' } } },
      { status: 3, step: { case: 'systemMessage', value: { text: '<SYSTEM_MESSAGE> sender=conv/task-603 Task id "conv/task-603" finished with result: OK </SYSTEM_MESSAGE>' } } },
      { status: 3, step: { case: 'plannerResponse', value: { response: '全部完成！' } } },
    ],
    generatorMetadata: [],
  };
  const r1 = usageCore.analyzeActiveConversation(trajTimerCond, { cascadeId: 'timer-cond-1' });
  assert.equal(r1.pendingBgTasks, 0);
  assert.equal(r1.isRunning, false);

  // Case 2: even without schedule args (stripped by RPC), manage_task(list) empty output clears stale pending tasks
  const trajEmptyList = {
    steps: [
      { status: 3, step: { case: 'userInput', value: { query: 'Run build' } } },
      { status: 2, step: { case: 'generic', value: { output: 'Tool is running as a background task with task id: conv/task-705' } } },
      { status: 3, step: { case: 'generic', value: { output: 'No background tasks are currently running.' } } },
      { status: 3, step: { case: 'plannerResponse', value: { response: '全部完成！' } } },
    ],
    generatorMetadata: [],
  };
  const r2 = usageCore.analyzeActiveConversation(trajEmptyList, { cascadeId: 'timer-cond-2' });
  assert.equal(r2.pendingBgTasks, 0);
  assert.equal(r2.isRunning, false);
});

test('analyzeActiveConversation marks in-progress thinking turns and filters 0-token startup stubs', () => {
  const traj = {
    steps: [
      { status: 3, metadata: { createdAt: '2026-11-23T05:00:00Z' }, step: { case: 'userInput', value: { query: 'Turn 1' } } },
      { status: 3, metadata: { createdAt: '2026-11-23T05:00:05Z' }, step: { case: 'plannerResponse', value: { response: 'Done 1' } } },
      { status: 3, metadata: { createdAt: '2026-11-23T05:01:00Z' }, step: { case: 'userInput', value: { query: 'Turn 2' } } },
      { status: 2, metadata: { createdAt: '2026-11-23T05:01:02Z' }, step: { case: 'plannerResponse', value: { thinking: 'thinking...' } } },
    ],
    generatorMetadata: [
      {
        stepIndices: [1],
        metadata: {
          value: {
            modelDisplayName: 'Gemini 4 Neon',
            usage: { inputTokens: 1000, cacheReadTokens: 0, outputTokens: 200, responseOutputTokens: 200 },
            chatStartMetadata: { contextWindowMetadata: { maxContextTokens: 512000, estimatedTokensUsed: 1200 } },
          },
        },
      },
      {
        stepIndices: [3],
        metadata: {
          value: {
            modelDisplayName: 'Gemini 4 Neon',
            usage: {},
            chatStartMetadata: { contextWindowMetadata: { maxContextTokens: 512000, estimatedTokensUsed: 1400 } },
          },
        },
      },
    ],
  };
  const info = usageCore.analyzeActiveConversation(traj, { cascadeId: 'inprog-1' });
  assert.equal(info.calls, 1, '0-token startup placeholder must not count as completed call');
  assert.equal(info.turnDetails.length, 1);
  assert.equal(info.turnDetails[0].inProgress, false);
  assert.ok(info.liveTokens > 0, 'in-progress thinking should contribute liveTokens');
  assert.equal(
    info.contextUsed,
    1400 + usageCore.estimateTextTokens('Turn 2').tokens,
    'chatStartMetadata should still update live context window usage'
  );
});

test('analyzeActiveConversation detects CortexStepStatus.ERROR(7), errorMessage, and ExecutorTerminationReason.ERROR without misreporting running', () => {
  // Case 1: Individual quota reached errorMessage step after an earlier tool call (must NOT stay isRunning/awaitingNextTurn)
  const quotaTraj = {
    status: 1, // CascadeRunStatus.IDLE
    steps: [
      { status: 3, step: { case: 'userInput', value: { query: 'Optimize code' } } },
      { status: 3, step: { case: 'plannerResponse', value: { toolCalls: [{ name: 'read_file' }] } } },
      { status: 3, step: { case: 'generic', value: { output: 'Tool is running as a background task with task id: conv/task-999' } } },
      {
        status: 7, // CortexStepStatus.ERROR
        step: {
          case: 'errorMessage',
          value: {
            error: {
              errorCode: 429,
              userErrorMessage: 'Individual quota reached. Please upgrade your subscription to increase your limits.',
            },
          },
        },
      },
    ],
    executorMetadatas: [{ terminationReason: 1 }], // ExecutorTerminationReason.ERROR
    generatorMetadata: [],
  };
  const rQuota = usageCore.analyzeActiveConversation(quotaTraj, { cascadeId: 'err-quota-1' });
  assert.equal(rQuota.hasError, true);
  assert.equal(rQuota.isRunning, false);
  assert.equal(rQuota.isThinking, false);
  assert.equal(rQuota.isWaiting, false);
  assert.equal(rQuota.awaitingNextTurn, false);
  assert.equal(rQuota.isQuotaError, true);
  assert.match(rQuota.lastErrorMessage, /Individual quota reached/i);

  // Case 2: User-canceled / interrupted step (6 / 12) and terminationReason 2 must report isStopped and not running
  const stoppedTraj = {
    status: 1,
    steps: [
      { status: 3, step: { case: 'userInput', value: { query: 'Do work' } } },
      { status: 6, step: { case: 'plannerResponse', value: { thinking: 'Thinking...' } } },
    ],
    executorMetadatas: [{ terminationReason: 2 }],
    generatorMetadata: [],
  };
  const rStop = usageCore.analyzeActiveConversation(stoppedTraj, { cascadeId: 'stop-1' });
  assert.equal(rStop.isRunning, false);
  assert.equal(rStop.hasError, true);
  assert.equal(rStop.isStopped, true);

  // Case 3: WAITING (status=9) on an already-IDLE trajectory with error termination must not look running
  const waitErrTraj = usageCore.normalizeAgentStateToTrajectory(
    {
      conversationId: 'wait-err-1',
      status: 1, // IDLE
      fullyIdle: true,
      latestExecutorTerminationReason: 1,
      lastStepError: { errorCode: 429, shortError: 'Model quota reached' },
      trajectorySlice: {
        stepsInSlice: [
          { status: 3, step: { case: 'userInput', value: { query: 'Test' } } },
          { status: 9, step: { case: 'runCommand', value: { commandLine: 'echo hi' } } },
        ],
      },
    },
    'wait-err-1'
  );
  const rWaitErr = usageCore.analyzeActiveConversation(waitErrTraj, { cascadeId: 'wait-err-1' });
  assert.equal(rWaitErr.hasError, true);
  assert.equal(rWaitErr.isRunning, false);
  assert.equal(rWaitErr.isQuotaError, true);
});

test('analyzeActiveConversation detects askQuestion step, ask_question tool call, and waitingSteps', () => {
  const askStepTraj = {
    cascadeId: 'ask-step-1',
    status: 2, // RUNNING
    steps: [
      { status: 3, step: { case: 'userInput', value: { query: 'Help' } } },
      {
        status: 9, // WAITING
        step: {
          case: 'askQuestion',
          value: { questions: [{ question: '需要保留旧配置吗？' }] },
        },
      },
    ],
  };
  const rAskStep = usageCore.analyzeActiveConversation(askStepTraj, { cascadeId: 'ask-step-1' });
  assert.equal(rAskStep.isRunning, true);
  assert.equal(rAskStep.isWaiting, true);
  assert.equal(rAskStep.isAskingQuestion, true);
  assert.equal(rAskStep.waitingQuestionText, '需要保留旧配置吗？');

  const askToolTraj = {
    cascadeId: 'ask-tool-1',
    status: 2, // RUNNING
    steps: [
      { status: 3, step: { case: 'userInput', value: { query: 'Check' } } },
      {
        status: 2,
        step: {
          case: 'plannerResponse',
          value: {
            toolCalls: [
              {
                name: 'default_api:ask_question',
                args: { questions: [{ question: '请选择目标分支？' }] },
              },
            ],
          },
        },
      },
    ],
  };
  const rAskTool = usageCore.analyzeActiveConversation(askToolTraj, { cascadeId: 'ask-tool-1' });
  assert.equal(rAskTool.isRunning, true);
  assert.equal(rAskTool.isWaiting, true);
  assert.equal(rAskTool.isAskingQuestion, true);
  assert.equal(rAskTool.waitingQuestionText, '请选择目标分支？');

  const waitingSummaryTraj = usageCore.normalizeAgentStateToTrajectory(
    {
      conversationId: 'ask-wait-summary-1',
      status: 2,
      waitingSteps: [
        {
          status: 9,
          step: {
            case: 'askQuestion',
            value: { questions: [{ question: '确认覆盖生产配置吗？' }] },
          },
        },
      ],
      trajectorySlice: {
        stepsInSlice: [
          { status: 3, step: { case: 'userInput', value: { query: 'Deploy' } } },
        ],
      },
    },
    'ask-wait-summary-1'
  );
  const rWaitingSummary = usageCore.analyzeActiveConversation(waitingSummaryTraj, { cascadeId: 'ask-wait-summary-1' });
  assert.equal(rWaitingSummary.isRunning, true);
  assert.equal(rWaitingSummary.isWaiting, true);
  assert.equal(rWaitingSummary.isAskingQuestion, true);
  assert.equal(rWaitingSummary.waitingQuestionText, '确认覆盖生产配置吗？');
});
