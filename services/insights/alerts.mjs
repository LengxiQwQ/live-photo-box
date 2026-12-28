import { appendFileSync, existsSync, mkdirSync, readdirSync, readFileSync, renameSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { fileURLToPath } from 'node:url';
import { compareVersions, FATAL_CRASH_SQL, NON_WORK_STATUSES } from './db.mjs';

const NON_WORK_SQL = NON_WORK_STATUSES.map(s => `'${s}'`).join(',');
const INPUT_ERROR_CATEGORIES = new Set(['Inspection', 'Ambiguous', 'Unsupported', 'Input', 'Format', 'Validation']);

function tableExists(db, name) {
  return Boolean(db.prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name=?").get(name));
}

export function evaluateAlerts(db, options = {}) {
  const now = options.now instanceof Date ? options.now : new Date();
  const nowMs = now.getTime();
  const cutoff24h = new Date(nowMs - 24 * 3600_000).toISOString();
  const yesterday = new Date(nowMs - 86_400_000).toISOString().slice(0, 10);
  const weekStart = new Date(nowMs - 6 * 86_400_000).toISOString().slice(0, 10);
  const silenceHours = Number(options.silenceHours ?? 24);
  const backupMaxAgeHours = Number(options.backupMaxAgeHours ?? 36);
  const backupsDir = options.backupsDir ?? null;
  const alerts = [];

  // 1. New fatal crash fingerprint first seen in last 24h (NonDev)
  const newFatalCrashes = db.prepare(`
    SELECT fingerprint, max(crash_source) AS crash_source, max(exception_type) AS exception_type,
      max(version) AS version, count(*) AS hits, count(DISTINCT installation_id) AS installs,
      min(occurred_at) AS first_seen, max(occurred_at) AS last_seen
    FROM crashes
    WHERE channel != 'Dev' AND ${FATAL_CRASH_SQL}
    GROUP BY fingerprint
    HAVING min(occurred_at) >= ?
    ORDER BY installs DESC, hits DESC
  `).all(cutoff24h);

  for (const r of newFatalCrashes) {
    alerts.push({
      id: `new_fatal_crash:${r.fingerprint}`,
      rule: 'new_fatal_crash',
      severity: 'critical',
      fingerprint: r.fingerprint,
      version: r.version,
      installs: r.installs,
      hits: r.hits,
      firstSeen: r.first_seen,
      title: `新增致命崩溃 ${r.fingerprint} (${r.version})`,
      detail: `${r.crash_source} / ${r.exception_type} · 影响 ${r.installs} 台安装 (${r.hits} 次)`,
    });
  }

  // 2. Version fatal crash-free rate < 99% (with >= 5 active installs on that version)
  const activeByVer = db.prepare(`
    SELECT version, count(DISTINCT installation_id) AS installs
    FROM daily_active
    WHERE channel != 'Dev' AND day >= ?
    GROUP BY version
    HAVING installs >= 5
  `).all(yesterday);

  if (activeByVer.length > 0) {
    const crashedByVer = new Map(
      db.prepare(`
        SELECT version, count(DISTINCT installation_id) AS crashed
        FROM crashes
        WHERE channel != 'Dev' AND ${FATAL_CRASH_SQL} AND occurred_at >= ?
        GROUP BY version
      `).all(cutoff24h).map(r => [r.version, r.crashed]),
    );

    for (const row of activeByVer) {
      const crashed = crashedByVer.get(row.version) || 0;
      const crashFreeRate = Number((Math.max(0, (row.installs - crashed) / row.installs) * 100).toFixed(2));
      if (crashFreeRate < 99) {
        alerts.push({
          id: `low_crash_free_rate:${row.version}`,
          rule: 'low_crash_free_rate',
          severity: 'critical',
          version: row.version,
          installs: row.installs,
          crashed,
          crashFreeRate,
          title: `版本 ${row.version} 无崩溃率跌破 99% (${crashFreeRate}%)`,
          detail: `近 24h ${crashed}/${row.installs} 台活跃安装发生致命崩溃`,
        });
      }
    }
  }

  // 3. Error fingerprint impacting >= 3 installs in last 24h (distinguishing software vs input)
  const highImpactErrors = db.prepare(`
    SELECT fingerprint, max(operation) AS operation, max(stage) AS stage,
      max(category) AS category, max(error_code) AS error_code, max(version) AS version,
      sum(occurrences) AS hits, count(DISTINCT installation_id) AS installs
    FROM errors
    WHERE channel != 'Dev' AND occurred_at >= ?
    GROUP BY fingerprint
    HAVING installs >= 3
    ORDER BY installs DESC, hits DESC
  `).all(cutoff24h);

  for (const r of highImpactErrors) {
    const kind = INPUT_ERROR_CATEGORIES.has(r.category) ? 'input' : 'software';
    alerts.push({
      id: `error_impact:${r.fingerprint}`,
      rule: 'error_impact',
      severity: kind === 'software' ? 'high' : 'warning',
      kind,
      fingerprint: r.fingerprint,
      version: r.version,
      operation: r.operation,
      stage: r.stage,
      category: r.category,
      errorCode: r.error_code,
      installs: r.installs,
      hits: r.hits,
      title: `${kind === 'software' ? '软件报错' : '输入异常'} ${r.fingerprint} 影响 ${r.installs} 台安装`,
      detail: `${r.operation}/${r.stage} [${r.category}:${r.error_code}] · ${r.version} · 近 24h 共 ${r.hits} 次`,
    });
  }

  // 4. Version failure rate spike > 2x vs previous SemVer version (both >= 20 processed items)
  const verStats = db.prepare(`
    SELECT version,
      coalesce(sum(succeeded_items), 0) AS succeeded,
      coalesce(sum(failed_count), 0) AS failed
    FROM tasks
    WHERE channel != 'Dev' AND day >= ? AND task_status NOT IN (${NON_WORK_SQL})
    GROUP BY version
    HAVING (coalesce(sum(succeeded_items), 0) + coalesce(sum(failed_count), 0)) >= 20
  `).all(weekStart).sort((a, b) => compareVersions(a.version, b.version));

  if (verStats.length >= 2) {
    const cur = verStats[0];
    const prev = verStats[1];
    const curTotal = cur.succeeded + cur.failed;
    const prevTotal = prev.succeeded + prev.failed;
    const curRate = Number(((cur.failed / curTotal) * 100).toFixed(2));
    const prevRate = Number(((prev.failed / prevTotal) * 100).toFixed(2));
    const spiked = prevRate > 0 ? curRate > prevRate * 2 : curRate >= 5;
    if (spiked) {
      alerts.push({
        id: `version_fail_rate_spike:${cur.version}:${prev.version}`,
        rule: 'version_fail_rate_spike',
        severity: 'high',
        version: cur.version,
        prevVersion: prev.version,
        failRate: curRate,
        prevFailRate: prevRate,
        items: curTotal,
        prevItems: prevTotal,
        title: `版本 ${cur.version} 失败率激增至 ${curRate}% (上版本 ${prev.version}: ${prevRate}%)`,
        detail: `近 7 日样本：${cur.version} ${cur.failed}/${curTotal} 失败 vs ${prev.version} ${prev.failed}/${prevTotal} 失败`,
      });
    }
  }

  // 5a. Collector silence (> silenceHours since last received event when total tasks > 0)
  const totalTasks = db.prepare('SELECT count(*) AS c FROM tasks').get().c;
  if (totalTasks > 0) {
    const sources = [
      'SELECT max(received_at) AS ts FROM tasks',
      'SELECT max(received_at) AS ts FROM errors',
      'SELECT max(received_at) AS ts FROM crashes',
    ];
    if (tableExists(db, 'sessions')) sources.push('SELECT max(received_at) AS ts FROM sessions');
    if (tableExists(db, 'update_events')) sources.push('SELECT max(received_at) AS ts FROM update_events');
    const lastReceived = db.prepare(`SELECT max(ts) AS ts FROM (${sources.join(' UNION ALL ')})`).get()?.ts || null;
    if (lastReceived) {
      const hoursSilent = (nowMs - Date.parse(lastReceived)) / 3600_000;
      if (hoursSilent > silenceHours) {
        alerts.push({
          id: 'collector_silence',
          rule: 'collector_silence',
          severity: 'critical',
          lastReceived,
          hoursSilent: Number(hoursSilent.toFixed(1)),
          title: `采集器已静默 ${hoursSilent.toFixed(1)} 小时`,
          detail: `最后入库时间 ${lastReceived}（阈值 ${silenceHours}h）`,
        });
      }
    }
  }

  // 5b. Stale backup (> backupMaxAgeHours if backupsDir exists)
  if (backupsDir && existsSync(backupsDir)) {
    const files = readdirSync(backupsDir)
      .filter(name => /^insights-\d{4}-\d{2}-\d{2}\.db$/.test(name))
      .map(name => ({ name, mtimeMs: statSync(join(backupsDir, name)).mtimeMs }))
      .sort((a, b) => b.mtimeMs - a.mtimeMs);
    if (files.length === 0) {
      alerts.push({
        id: 'stale_backup',
        rule: 'stale_backup',
        severity: 'warning',
        latestBackup: null,
        ageHours: null,
        title: '未找到有效数据库备份文件',
        detail: `备份目录 ${backupsDir} 中不存在 insights-YYYY-MM-DD.db`,
      });
    } else {
      const ageHours = (nowMs - files[0].mtimeMs) / 3600_000;
      if (ageHours > backupMaxAgeHours) {
        alerts.push({
          id: 'stale_backup',
          rule: 'stale_backup',
          severity: 'warning',
          latestBackup: files[0].name,
          ageHours: Number(ageHours.toFixed(1)),
          title: `数据库备份已过期 ${ageHours.toFixed(1)} 小时`,
          detail: `最新备份 ${files[0].name}（阈值 ${backupMaxAgeHours}h）`,
        });
      }
    }
  }

  return { evaluatedAt: now.toISOString(), active: alerts };
}

export function buildWebhookPayload(webhookUrl, evaluatedAt, alerts) {
  const header = `[Live Photo Box Insights] 发现 ${alerts.length} 条告警 (${evaluatedAt.slice(0, 16).replace('T', ' ')} UTC)`;
  const lines = [
    header,
    ...alerts.map(a => `- [${a.severity.toUpperCase()}] ${a.title}\n  ${a.detail}`),
  ];
  const text = lines.join('\n');
  if (/open\.feishu\.cn|larksuite\.com/i.test(webhookUrl)) {
    return { msg_type: 'text', content: { text } };
  }
  if (/discord(?:app)?\.com\/api\/webhooks/i.test(webhookUrl)) {
    return { content: text.slice(0, 1950) };
  }
  if (/api\.telegram\.org/i.test(webhookUrl)) {
    const out = { text: text.slice(0, 4000) };
    if (process.env.INSIGHTS_TELEGRAM_CHAT_ID) out.chat_id = process.env.INSIGHTS_TELEGRAM_CHAT_ID;
    return out;
  }
  return { source: 'live-photo-box-insights', evaluatedAt, summary: text, alerts };
}

async function runCli() {
  const dryRun = process.argv.includes('--dry-run');
  const dbPath = process.env.INSIGHTS_DB || '/data/insights.db';
  const statePath = process.env.INSIGHTS_ALERTS_STATE || '/data/alerts-state.json';
  const logPath = process.env.INSIGHTS_ALERTS_LOG || '/data/alerts.jsonl';
  const webhookUrl = process.env.INSIGHTS_ALERT_WEBHOOK || '';
  const cooldownMs = Math.max(1, Number(process.env.INSIGHTS_ALERT_COOLDOWN_HOURS || 6)) * 3600_000;
  const backupsDir = process.env.INSIGHTS_BACKUPS_DIR || join(dirname(dbPath), 'backups');

  let state = { updatedAt: null, active: [], sent: {} };
  try {
    if (existsSync(statePath)) {
      const parsed = JSON.parse(readFileSync(statePath, 'utf8'));
      if (parsed && typeof parsed === 'object') {
        state = { updatedAt: parsed.updatedAt || null, active: parsed.active || [], sent: parsed.sent || {} };
      }
    }
  } catch { /* start fresh */ }

  const db = new DatabaseSync(dbPath, { readOnly: true });
  let result;
  try {
    db.exec('PRAGMA query_only = ON; PRAGMA busy_timeout = 3000;');
    result = evaluateAlerts(db, { backupsDir });
  } finally {
    db.close();
  }

  const nowMs = Date.now();
  const toNotify = result.active.filter(a => {
    const prev = state.sent[a.id];
    return !prev || (nowMs - Date.parse(prev)) >= cooldownMs;
  });

  if (dryRun) {
    console.log(JSON.stringify({ dryRun: true, ...result, toNotify }, null, 2));
    return;
  }

  // Prune resolved entries older than 7 days from sent map
  const nextSent = {};
  for (const [k, ts] of Object.entries(state.sent)) {
    if (nowMs - Date.parse(ts) < 7 * 86_400_000) nextSent[k] = ts;
  }

  let delivered = true;
  if (toNotify.length > 0 && webhookUrl) {
    delivered = false;
    try {
      const payload = buildWebhookPayload(webhookUrl, result.evaluatedAt, toNotify);
      const res = await fetch(webhookUrl, {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify(payload),
        signal: AbortSignal.timeout(10_000),
      });
      if (res.ok) {
        delivered = true;
      } else {
        console.error(`Insights alert webhook returned HTTP ${res.status}`);
      }
    } catch (err) {
      console.error(`Insights alert webhook delivery failed: ${err?.message || err}`);
    }
  }

  if (toNotify.length > 0 && delivered) {
    for (const a of toNotify) nextSent[a.id] = result.evaluatedAt;
    mkdirSync(dirname(logPath), { recursive: true });
    for (const a of toNotify) {
      appendFileSync(logPath, JSON.stringify({ evaluatedAt: result.evaluatedAt, ...a }) + '\n', 'utf8');
    }
  }

  const nextState = { updatedAt: result.evaluatedAt, active: result.active, sent: nextSent };
  mkdirSync(dirname(statePath), { recursive: true });
  const tmp = `${statePath}.${process.pid}.tmp`;
  writeFileSync(tmp, JSON.stringify(nextState, null, 2), 'utf8');
  renameSync(tmp, statePath);
}

const isMain = process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (isMain) {
  await runCli();
}
