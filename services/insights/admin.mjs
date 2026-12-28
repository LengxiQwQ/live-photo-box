import { compareVersions, FATAL_CRASH_SQL, NON_WORK_STATUSES } from './db.mjs';

const NON_WORK_SQL = NON_WORK_STATUSES.map(s => `'${s}'`).join(',');

const isoDay = value => value && /^\d{4}-\d{2}-\d{2}$/.test(value) &&
  Number.isFinite(Date.parse(value)) && new Date(value).toISOString().slice(0, 10) === value;

export function getDashboard(db, params) {
  const now = new Date();
  const from = params.get('from') || new Date(now.getTime() - 29 * 86_400_000).toISOString().slice(0, 10);
  const to = params.get('to') || now.toISOString().slice(0, 10);
  const version = params.get('version') || '';
  const channel = params.get('channel') ?? 'NonDev';
  const surface = params.get('surface') || '';

  if (!isoDay(from) || !isoDay(to) || from > to ||
      (version && !/^[A-Za-z0-9_.\-+:/]{1,64}$/.test(version)) ||
      (channel && !['All', 'NonDev', 'Beta', 'Stable', 'Dev'].includes(channel)) ||
      (surface && !['Gui', 'Cli'].includes(surface))) {
    throw new RangeError('Invalid dashboard filters');
  }

  const f = { from, to, version, channel, surface };
  const chanCond = "($channel = 'All' OR ($channel = 'NonDev' AND channel != 'Dev') OR channel = $channel)";
  const chanCondA = "($channel = 'All' OR ($channel = 'NonDev' AND a.channel != 'Dev') OR a.channel = $channel)";
  const verCond = "($version = '' OR version = $version)";
  const surfCond = "($surface = '' OR surface = $surface)";
  const taskWhere = `day BETWEEN $from AND $to AND ${verCond} AND ${chanCond} AND ${surfCond}`;
  const workCond = `task_status NOT IN (${NON_WORK_SQL})`;
  const workCondT = `t.task_status NOT IN (${NON_WORK_SQL})`;
  const workTaskWhere = `${taskWhere} AND ${workCond}`;
  const routeWhere = `day BETWEEN $from AND $to AND ${verCond} AND ${chanCond}
    AND EXISTS (SELECT 1 FROM tasks t WHERE t.task_id = task_routes.task_id AND ${workCondT} AND ($surface = '' OR t.surface = $surface))`;
  const activeWhere = `day BETWEEN $from AND $to AND ${verCond} AND ${chanCond} AND ${surfCond}`;
  const activeWhereA = `a.day BETWEEN $from AND $to AND ($version = '' OR a.version = $version) AND ${chanCondA} AND ($surface = '' OR a.surface = $surface)`;

  const kpiTask = db.prepare(`
    SELECT
      count(*) AS tasks,
      coalesce(sum(succeeded_items), 0) AS succeededItems,
      coalesce(sum(live_count), 0) AS livePhotos,
      coalesce(sum(image_count), 0) AS images,
      coalesce(sum(video_count), 0) AS videos,
      coalesce(sum(failed_count), 0) AS failedItems,
      coalesce(sum(cancelled_count), 0) AS cancelledItems,
      coalesce(sum(skipped_count), 0) AS skippedItems,
      coalesce(sum(unsupported_count), 0) AS unsupportedItems,
      coalesce(sum(not_needed_count), 0) AS notNeededItems,
      coalesce(sum(remux_count), 0) AS remuxCount,
      coalesce(sum(reencode_count), 0) AS reencodeCount,
      coalesce(sum(hdr_degraded_count), 0) AS hdrDegradedCount,
      coalesce(sum(hw_fallback_count), 0) AS hwFallbackCount,
      coalesce(sum(CASE WHEN failed_count > 0 THEN 1 ELSE 0 END), 0) AS failedTasks,
      coalesce(round(avg(NULLIF(duration_ms, 0))), 0) AS avgDurationMs
    FROM tasks WHERE ${workTaskWhere}
  `).get(f);

  const kpiActive = db.prepare(`
    SELECT count(DISTINCT installation_id) AS activeInstallations,
      count(DISTINCT day || '|' || installation_id) AS activeUserDays
    FROM daily_active WHERE ${activeWhere}
  `).get(f);

  const kpiCrash = db.prepare(`
    SELECT count(*) AS crashes, count(DISTINCT installation_id) AS crashedInstallations
    FROM crashes WHERE ${taskWhere} AND ${FATAL_CRASH_SQL}
  `).get(f);

  const kpiError = db.prepare(`
    SELECT coalesce(sum(occurrences), 0) AS errorOccurrences, count(DISTINCT fingerprint) AS uniqueFingerprints
    FROM errors WHERE ${taskWhere}
  `).get(f);

  const totalProducts = kpiTask.livePhotos + kpiTask.images + kpiTask.videos;
  const totalSucceeded = kpiTask.succeededItems;
  const totalProcessed = totalSucceeded + kpiTask.failedItems;
  const itemFailRate = totalProcessed > 0 ? Number(((kpiTask.failedItems / totalProcessed) * 100).toFixed(2)) : 0;
  const videoTotal = kpiTask.remuxCount + kpiTask.reencodeCount;
  const remuxRate = videoTotal > 0 ? Number(((kpiTask.remuxCount / videoTotal) * 100).toFixed(1)) : 0;
  const hwFallbackRate = kpiTask.reencodeCount > 0
    ? Number(((kpiTask.hwFallbackCount / kpiTask.reencodeCount) * 100).toFixed(1))
    : 0;
  const crashFreeRate = kpiActive.activeInstallations > 0
    ? Number(Math.max(0, Math.min(100, ((kpiActive.activeInstallations - kpiCrash.crashedInstallations) / kpiActive.activeInstallations) * 100)).toFixed(2))
    : 100;

  const trend = db.prepare(`
    WITH days AS (
      SELECT day FROM daily_active WHERE ${activeWhere}
      UNION SELECT day FROM tasks WHERE ${workTaskWhere}
      UNION SELECT day FROM crashes WHERE ${taskWhere} AND ${FATAL_CRASH_SQL}
    )
    SELECT d.day,
      coalesce((SELECT count(DISTINCT installation_id) FROM daily_active a WHERE a.day = d.day AND ${verCond} AND ${chanCond} AND ${surfCond}), 0) AS dau,
      coalesce((SELECT count(*) FROM tasks t WHERE t.day = d.day AND ${verCond} AND ${chanCond} AND ${surfCond} AND ${workCondT}), 0) AS tasks,
      coalesce((SELECT sum(live_count + image_count + video_count) FROM tasks t WHERE t.day = d.day AND ${verCond} AND ${chanCond} AND ${surfCond} AND ${workCondT}), 0) AS products,
      coalesce((SELECT sum(failed_count) FROM tasks t WHERE t.day = d.day AND ${verCond} AND ${chanCond} AND ${surfCond} AND ${workCondT}), 0) AS failed,
      coalesce((SELECT count(*) FROM crashes c WHERE c.day = d.day AND ${verCond} AND ${chanCond} AND ${surfCond} AND ${FATAL_CRASH_SQL}), 0) AS crashes
    FROM days d ORDER BY d.day DESC
  `).all(f);

  const routes = db.prepare(`
    SELECT operation, source_protocol AS source, target_protocol AS target,
      requested_format AS requestedFormat, actual_format AS actualFormat,
      selected_encoder AS encoder,
      count(DISTINCT task_id) AS tasks,
      sum(succeeded_items) AS succeeded,
      sum(live_count) AS livePhotos, sum(image_count) AS images, sum(video_count) AS videos,
      sum(failed_count) AS failed,
      round(CASE WHEN (sum(succeeded_items + failed_count)) > 0
        THEN 100.0 * sum(failed_count) / sum(succeeded_items + failed_count) ELSE 0 END, 1) AS failPct
    FROM task_routes WHERE ${routeWhere}
    GROUP BY operation, source_protocol, target_protocol, requested_format, actual_format, selected_encoder
    ORDER BY (sum(succeeded_items) + sum(failed_count)) DESC LIMIT 100
  `).all(f);

  const issues = db.prepare(`
    SELECT fingerprint, operation, stage, sub_stage AS subStage,
      coalesce(exception_type, category) AS exceptionType,
      error_code AS errorCode, native_code AS nativeCode,
      sum(occurrences) AS occurrences,
      count(DISTINCT installation_id) AS installations,
      max(occurred_at) AS lastSeen
    FROM errors WHERE ${taskWhere}
    GROUP BY fingerprint
    ORDER BY installations DESC, occurrences DESC LIMIT 100
  `).all(f);

  const crashes = db.prepare(`
    SELECT fingerprint, crash_source AS source, exception_type AS exceptionType,
      hresult, active_operation AS activeOp,
      count(*) AS count, count(DISTINCT installation_id) AS installations,
      max(occurred_at) AS lastSeen
    FROM crashes WHERE ${taskWhere}
    GROUP BY fingerprint
    ORDER BY installations DESC, count DESC LIMIT 50
  `).all(f);

  const failedTasks = db.prepare(`
    SELECT task_id AS taskId, substr(installation_id, 1, 8) AS install,
      occurred_at AS occurredAt, version, surface, operation,
      succeeded_items AS succeeded,
      failed_count AS failed, duration_ms AS durationMs,
      (SELECT count(*) FROM errors e WHERE e.task_id = tasks.task_id) AS linkedErrors
    FROM tasks WHERE ${workTaskWhere} AND failed_count > 0
    ORDER BY occurred_at DESC LIMIT 50
  `).all(f);

  const cameras = db.prepare(`
    SELECT coalesce(camera_model, 'NotRead') AS camera,
      count(DISTINCT task_id) AS tasks,
      sum(succeeded_items) AS succeeded,
      sum(failed_count) AS failed,
      round(CASE WHEN sum(succeeded_items + failed_count) > 0
        THEN 100.0 * sum(failed_count) / sum(succeeded_items + failed_count) ELSE 0 END, 1) AS failPct
    FROM task_routes WHERE ${routeWhere}
    GROUP BY camera ORDER BY (succeeded + failed) DESC LIMIT 60
  `).all(f);

  const environments = db.prepare(`
    SELECT coalesce(i.os, 'Unknown') AS os,
      coalesce(i.gpu_vendor, 'Unknown') AS gpuVendor,
      coalesce(i.ram_bucket, '-') AS ramBucket,
      coalesce(i.cpu_bucket, '-') AS cpuBucket,
      coalesce(i.distribution, 'Unknown') AS distribution,
      count(DISTINCT a.installation_id) AS installations
    FROM daily_active a
    JOIN installations i ON i.id = a.installation_id
    WHERE ${activeWhereA}
    GROUP BY os, gpuVendor, ramBucket, cpuBucket, distribution
    ORDER BY installations DESC LIMIT 40
  `).all(f);

  const versionComparison = db.prepare(`
    SELECT t.version, t.channel,
      count(DISTINCT t.installation_id) AS installs,
      count(*) AS tasks,
      sum(t.live_count + t.image_count + t.video_count) AS products,
      sum(t.succeeded_items) AS succeeded,
      sum(t.failed_count) AS failed,
      round(CASE WHEN sum(t.succeeded_items + t.failed_count) > 0
        THEN 100.0 * sum(t.failed_count) / sum(t.succeeded_items + t.failed_count) ELSE 0 END, 2) AS failPct,
      coalesce((SELECT count(*) FROM crashes c WHERE c.version = t.version AND c.channel = t.channel AND c.day BETWEEN $from AND $to AND ($surface = '' OR c.surface = $surface) AND ${FATAL_CRASH_SQL}), 0) AS crashes
    FROM tasks t
    WHERE t.day BETWEEN $from AND $to AND ($channel = 'All' OR ($channel = 'NonDev' AND t.channel != 'Dev') OR t.channel = $channel) AND ($surface = '' OR t.surface = $surface) AND ${workCondT}
    GROUP BY t.version, t.channel
  `).all({ from, to, channel, surface })
    .sort((a, b) => compareVersions(a.version, b.version) || a.channel.localeCompare(b.channel))
    .slice(0, 20);

  const scanIssueCounts = new Map();
  for (const row of db.prepare(`SELECT operation, scan_issues_json FROM tasks WHERE ${taskWhere} AND scan_issues_json IS NOT NULL`).all(f)) {
    try {
      const obj = JSON.parse(row.scan_issues_json);
      for (const [code, cnt] of Object.entries(obj)) {
        const key = `${row.operation}|${code}`;
        const prev = scanIssueCounts.get(key) || { operation: row.operation, code, count: 0, tasks: 0 };
        prev.count += Number(cnt) || 0;
        prev.tasks += 1;
        scanIssueCounts.set(key, prev);
      }
    } catch { /* ignore */ }
  }
  const scanIssues = [...scanIssueCounts.values()].sort((a, b) => b.count - a.count).slice(0, 50);

  const regions = db.prepare(`
    SELECT coalesce(i.country, 'Unknown') AS country, i.subdivision,
      count(DISTINCT a.installation_id) AS installations
    FROM daily_active a
    JOIN installations i ON i.id = a.installation_id
    WHERE ${activeWhereA}
    GROUP BY i.country, i.subdivision ORDER BY installations DESC LIMIT 40
  `).all(f);

  const installations = db.prepare(`
    SELECT i.id AS installation, i.last_seen AS lastSeen, i.last_version AS version,
      i.channel, i.surface, i.os, i.gpu_vendor AS gpu, i.country,
      i.total_tasks AS tasks, i.total_errors AS errors, i.total_crashes AS crashes
    FROM installations i
    WHERE i.id IN (SELECT DISTINCT installation_id FROM daily_active WHERE ${activeWhere})
    ORDER BY i.last_seen DESC LIMIT 100
  `).all(f);

  const versions = db.prepare(`
    SELECT DISTINCT version FROM daily_active
    UNION SELECT DISTINCT version FROM tasks
    UNION SELECT DISTINCT version FROM daily_kpi
  `).all().map(r => r.version).sort(compareVersions);

  return {
    filters: { from, to, version, channel, surface },
    versions,
    kpi: {
      activeInstallations: kpiActive.activeInstallations,
      activeUserDays: kpiActive.activeUserDays,
      tasks: kpiTask.tasks,
      succeededItems: totalSucceeded,
      products: totalProducts,
      failedItems: kpiTask.failedItems,
      itemFailRate,
      errorOccurrences: kpiError.errorOccurrences,
      uniqueBugs: kpiError.uniqueFingerprints,
      crashes: kpiCrash.crashes,
      crashFreeRate,
      remuxRate,
      hwFallbackCount: kpiTask.hwFallbackCount,
      hwFallbackRate,
      hdrDegradedCount: kpiTask.hdrDegradedCount,
      avgDurationMs: kpiTask.avgDurationMs,
    },
    trend,
    versionComparison,
    issues,
    crashes,
    failedTasks,
    scanIssues,
    routes,
    cameras,
    environments,
    regions,
    installations,
  };
}

export function getIssueDetail(db, fingerprint) {
  const errorSamples = db.prepare(`
    SELECT e.*, i.os, i.gpu_vendor AS gpuVendor, i.gpu_model AS gpuModel, i.distribution
    FROM errors e
    JOIN installations i ON i.id = e.installation_id
    WHERE e.fingerprint = ?
    ORDER BY e.occurred_at DESC LIMIT 30
  `).all(fingerprint);

  const crashSamples = db.prepare(`
    SELECT c.*, i.os, i.gpu_vendor AS gpuVendor, i.gpu_model AS gpuModel, i.distribution
    FROM crashes c
    JOIN installations i ON i.id = c.installation_id
    WHERE c.fingerprint = ?
    ORDER BY c.occurred_at DESC LIMIT 30
  `).all(fingerprint);

  const summary = errorSamples.length > 0
    ? db.prepare(`
        SELECT fingerprint, operation, stage, sub_stage AS subStage, exception_type AS exceptionType,
          error_code AS errorCode, native_code AS nativeCode, hresult,
          sum(occurrences) AS totalOccurrences, count(DISTINCT installation_id) AS affectedInstallations,
          min(occurred_at) AS firstSeen, max(occurred_at) AS lastSeen
        FROM errors WHERE fingerprint = ?
      `).get(fingerprint)
    : crashSamples.length > 0
      ? db.prepare(`
          SELECT fingerprint, 'Crash' AS operation, crash_source AS stage, exception_type AS exceptionType,
            hresult, count(*) AS totalOccurrences, count(DISTINCT installation_id) AS affectedInstallations,
            min(occurred_at) AS firstSeen, max(occurred_at) AS lastSeen
          FROM crashes WHERE fingerprint = ?
        `).get(fingerprint)
      : null;

  const mediaBreakdown = {};
  for (const s of errorSamples) {
    if (!s.media_profile_json) continue;
    try {
      const m = JSON.parse(s.media_profile_json);
      for (const [k, v] of Object.entries(m)) {
        const key = `${k}=${v}`;
        mediaBreakdown[key] = (mediaBreakdown[key] || 0) + (s.occurrences || 1);
      }
    } catch { /* ignore */ }
  }

  const head = errorSamples[0] || crashSamples[0];
  const markdown = summary ? [
    `### Bug Fingerprint: \`${fingerprint}\``,
    `- **Operation / Stage**: ${summary.operation} / ${summary.stage}${summary.subStage ? ' → ' + summary.subStage : ''}`,
    `- **Exception / Code**: ${summary.exceptionType || '-'} | code=${summary.errorCode || '-'} | native=${summary.nativeCode || '-'} | hresult=${summary.hresult || '-'}`,
    `- **Impact**: ${summary.affectedInstallations} installs, ${summary.totalOccurrences} occurrences (${summary.firstSeen} ~ ${summary.lastSeen})`,
    head?.source_protocol || head?.target_protocol ? `- **Route**: ${head.source_protocol || '?'} → ${head.target_protocol || '?'} (${head.requested_format || '-'})` : null,
    head?.selected_encoder || head?.fallback_reason ? `- **Encoder**: ${head.selected_encoder || '-'} | fallback=${head.fallback_reason || '-'}` : null,
    head?.camera_model ? `- **Camera**: ${head.camera_model}` : null,
    head?.os || head?.gpuModel ? `- **Env Sample**: ${head.os || '?'} / ${head.gpuModel || head.gpuVendor || '?'}` : null,
    Object.keys(mediaBreakdown).length ? `- **Media Profile**: ${Object.entries(mediaBreakdown).sort((a, b) => b[1] - a[1]).slice(0, 8).map(([k, v]) => `${k}(${v})`).join(', ')}` : null,
    head?.stack_summary ? `\n\`\`\`\n${head.stack_summary}\n\`\`\`` : null,
  ].filter(Boolean).join('\n') : '未找到该指纹记录。';

  return { summary, mediaBreakdown, errorSamples, crashSamples, markdown };
}

export function getTaskDetail(db, taskId) {
  const task = db.prepare(`
    SELECT t.*, i.os, i.gpu_vendor AS gpuVendor, i.gpu_model AS gpuModel, i.distribution
    FROM tasks t JOIN installations i ON i.id = t.installation_id
    WHERE t.task_id = ?
  `).get(taskId);
  if (!task) return null;
  const routes = db.prepare('SELECT * FROM task_routes WHERE task_id = ?').all(taskId);
  const errors = db.prepare('SELECT * FROM errors WHERE task_id = ? ORDER BY occurrences DESC').all(taskId);
  return { task, routes, errors };
}

export function getInstallationDetail(db, id) {
  const installation = db
    .prepare(
      'SELECT id, first_seen, last_seen, last_version, channel, surface, os, os_build, arch, distribution, cli_distribution, gpu_vendor, gpu_model, gpu_driver, hw_encoders_mask, locale, app_language, ram_bucket, cpu_bucket, settings_json, session_seen, country, subdivision, total_tasks, total_errors, total_crashes FROM installations WHERE id = ?',
    )
    .get(id);
  if (!installation) return null;
  const tasks = db.prepare('SELECT * FROM tasks WHERE installation_id = ? ORDER BY occurred_at DESC LIMIT 50').all(id);
  const errors = db.prepare('SELECT * FROM errors WHERE installation_id = ? ORDER BY occurred_at DESC LIMIT 50').all(id);
  const crashes = db.prepare('SELECT * FROM crashes WHERE installation_id = ? ORDER BY occurred_at DESC LIMIT 20').all(id);
  return { installation, tasks, errors, crashes };
}

export function adminPage(response) {
  response.writeHead(200, {
    'content-type': 'text/html; charset=utf-8',
    'cache-control': 'no-store',
    'content-security-policy': "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'",
  });
  response.end(String.raw`<!doctype html>
<html lang="zh-Hans"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Live Photo Box Insights v2</title>
<style>
  :root{--bg:#f6f8fa;--card:#fff;--border:#d8dee4;--text:#1f2328;--muted:#59636e;--accent:#0969da;--danger:#cf222e;--ok:#1a7f37}
  body{font:14px/1.5 system-ui,-apple-system,sans-serif;margin:0;padding:24px;background:var(--bg);color:var(--text)}
  .wrap{max-width:1280px;margin:0 auto}
  h1{margin:0 0 16px;font-size:22px} h2{margin:24px 0 10px;font-size:16px}
  form{display:flex;gap:10px;flex-wrap:wrap;align-items:center;background:var(--card);padding:12px 14px;border:1px solid var(--border);border-radius:8px;margin-bottom:16px}
  label{display:flex;align-items:center;gap:6px;font-size:13px;color:var(--muted)}
  input,select,button{font:inherit;padding:5px 8px;border:1px solid var(--border);border-radius:6px;background:#fff}
  button{cursor:pointer;background:var(--accent);color:#fff;border-color:var(--accent)}
  button.link{background:none;border:none;color:var(--accent);padding:0;text-decoration:underline}
  .kpis{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:10px;margin-bottom:18px}
  .kpi{background:var(--card);border:1px solid var(--border);border-radius:8px;padding:12px}
  .kpi .label{font-size:12px;color:var(--muted)} .kpi .val{font-size:22px;font-weight:600;margin-top:4px}
  .kpi .val.bad{color:var(--danger)} .kpi .val.good{color:var(--ok)}
  .card{background:var(--card);border:1px solid var(--border);border-radius:8px;padding:12px;overflow-x:auto;margin-bottom:14px}
  table{width:100%;border-collapse:collapse;font-size:13px}
  th,td{text-align:left;padding:7px 8px;border-bottom:1px solid #eaeef2;white-space:nowrap}
  th{color:var(--muted);font-weight:600;background:#f6f8fa}
  #detail{background:var(--card);border:1px solid var(--accent);border-radius:8px;padding:16px;margin:16px 0}
  textarea{width:100%;min-height:220px;font:12px/1.45 ui-monospace,Consolas,monospace;margin-top:8px;padding:8px;border:1px solid var(--border);border-radius:6px}
  .bar{display:flex;gap:8px;align-items:center;margin-bottom:8px}
  .muted{color:var(--muted);font-size:13px}
</style>
<div class="wrap">
  <h1>Live Photo Box Insights v2 排障与运营看板</h1>
  <form id="filters">
    <label>开始 <input type="date" name="from"></label>
    <label>结束 <input type="date" name="to"></label>
    <label>渠道 <select name="channel"><option value="NonDev">正式+内测(排除Dev)</option><option value="All">全部</option><option value="Beta">仅Beta</option><option value="Stable">仅Stable</option><option value="Dev">仅Dev</option></select></label>
    <label>端 <select name="surface"><option value="">全部</option><option value="Gui">GUI</option><option value="Cli">CLI</option></select></label>
    <label>版本 <select name="version"><option value="">全部</option></select></label>
    <button type="submit">刷新</button>
    <span id="status" class="muted"></span>
  </form>
  <section id="kpis" class="kpis"></section>
  <section id="detail" hidden>
    <div class="bar"><strong id="detailTitle">详情</strong><button id="copyBtn" type="button">复制</button><button id="toggleJson" type="button">切换 JSON</button><button id="closeDetail" type="button">关闭</button></div>
    <textarea id="detailText" readonly></textarea>
  </section>
  <main id="tables"></main>
</div>
<script>
const filters = document.querySelector('#filters');
const kpisEl = document.querySelector('#kpis');
const tablesEl = document.querySelector('#tables');
const statusEl = document.querySelector('#status');
const detailEl = document.querySelector('#detail');
const detailTitle = document.querySelector('#detailTitle');
const detailText = document.querySelector('#detailText');
let curText = '', curJson = '', showJson = false;

async function api(path) {
  const r = await fetch(path);
  if (!r.ok) throw new Error('HTTP ' + r.status);
  return r.json();
}
function renderDetail() {
  detailText.value = showJson ? curJson : curText;
}
function openDetail(title, text, jsonObj) {
  detailTitle.textContent = title;
  curText = text;
  curJson = JSON.stringify(jsonObj, null, 2);
  showJson = false;
  detailEl.hidden = false;
  renderDetail();
  detailEl.scrollIntoView({ behavior: 'smooth' });
}
async function inspectIssue(fp) {
  const data = await api('/issue/' + encodeURIComponent(fp));
  openDetail('Bug 指纹详情: ' + fp, data.markdown, data);
}
async function inspectTask(taskId) {
  const data = await api('/task/' + encodeURIComponent(taskId));
  openDetail('任务与关联报错: ' + taskId, JSON.stringify(data, null, 2), data);
}
async function inspectInstall(id) {
  const data = await api('/installation/' + encodeURIComponent(id));
  openDetail('安装详情: ' + id, JSON.stringify(data, null, 2), data);
}
function renderKpis(k) {
  const items = [
    ['活跃安装数', k.activeInstallations, ''],
    ['累计活跃人天', k.activeUserDays, ''],
    ['完成任务', k.tasks, ''],
    ['成功成品', k.products, 'good'],
    ['失败项数', k.failedItems, k.failedItems > 0 ? 'bad' : ''],
    ['单项失败率', k.itemFailRate + '%', k.itemFailRate > 5 ? 'bad' : 'good'],
    ['无崩溃安装率', k.crashFreeRate + '%', k.crashFreeRate < 99 ? 'bad' : 'good'],
    ['报错事件 / 指纹', k.errorOccurrences + ' / ' + k.uniqueBugs, k.uniqueBugs > 0 ? 'bad' : ''],
    ['流复制命中率', k.remuxRate + '%', ''],
    ['硬编回退 / HDR降级', k.hwFallbackCount + ' (' + (k.hwFallbackRate ?? 0) + '%) / ' + k.hdrDegradedCount, ''],
    ['平均任务耗时', k.avgDurationMs + ' ms', ''],
  ];
  kpisEl.innerHTML = items.map(([l, v, c]) =>
    '<div class="kpi"><div class="label">' + l + '</div><div class="val ' + c + '">' + v + '</div></div>'
  ).join('');
}
const COL_LABELS = {
  day:'日期', dau:'日活', tasks:'任务数', products:'成品数', failed:'失败项', crashes:'崩溃数',
  version:'版本', channel:'渠道', installs:'安装数', failPct:'失败率%',
  fingerprint:'Bug 指纹', operation:'操作', stage:'阶段', subStage:'子阶段', exceptionType:'异常类型',
  errorCode:'错误码', nativeCode:'Native/系统码', occurrences:'发生次数', installations:'影响安装数', lastSeen:'最近出现',
  source:'来源', hresult:'HResult', activeOp:'崩溃时操作', count:'次数',
  taskId:'任务 ID', install:'安装前8位', occurredAt:'时间', surface:'端', succeeded:'成功', durationMs:'耗时(ms)', linkedErrors:'关联报错',
  code:'拦截/动作码', target:'目标协议', requestedFormat:'请求格式', actualFormat:'实际容器', encoder:'编码器',
  livePhotos:'实况', images:'图片', videos:'视频', camera:'手机型号',
  os:'操作系统', gpuVendor:'显卡厂商', ramBucket:'内存', cpuBucket:'CPU核数', distribution:'分发渠道',
  country:'国家/地区', subdivision:'省/州', installation:'安装 ID', gpu:'显卡', errors:'报错数'
};
function addTable(title, rows, linkCol) {
  const h = document.createElement('h2'); h.textContent = title; tablesEl.append(h);
  const card = document.createElement('div'); card.className = 'card';
  if (!rows || !rows.length) { card.textContent = '暂无数据'; tablesEl.append(card); return; }
  const cols = Object.keys(rows[0]);
  const t = document.createElement('table');
  const head = t.createTHead().insertRow();
  cols.forEach(c => { const th = document.createElement('th'); th.textContent = COL_LABELS[c] || c; head.append(th); });
  const tb = t.createTBody();
  rows.forEach(row => {
    const tr = tb.insertRow();
    cols.forEach(c => {
      const td = tr.insertCell();
      const val = row[c];
      if (linkCol && c === linkCol && val) {
        const b = document.createElement('button'); b.type = 'button'; b.className = 'link'; b.textContent = val;
        b.onclick = () => linkCol === 'fingerprint' ? inspectIssue(val) : linkCol === 'taskId' ? inspectTask(val) : inspectInstall(val);
        td.append(b);
      } else {
        td.textContent = val == null ? '-' : String(val);
      }
    });
  });
  card.append(t); tablesEl.append(card);
}
async function refresh() {
  statusEl.textContent = '加载中...';
  try {
    const data = await api('/dashboard?' + new URLSearchParams(new FormData(filters)));
    filters.elements.from.value = data.filters.from;
    filters.elements.to.value = data.filters.to;
    const prevVer = data.filters.version;
    filters.elements.version.replaceChildren(new Option('全部', ''), ...data.versions.map(v => new Option(v, v)));
    filters.elements.version.value = prevVer;
    renderKpis(data.kpi);
    tablesEl.replaceChildren();
    addTable('每日趋势 (DAU / 任务 / 成品 / 失败 / 崩溃)', data.trend);
    addTable('版本质量对比', data.versionComparison);
    addTable('Top Bug 聚类榜 (点击指纹看栈与素材画像)', data.issues, 'fingerprint');
    addTable('崩溃聚类榜 (点击指纹看栈)', data.crashes, 'fingerprint');
    addTable('近期高失败任务 (点击任务 ID 钻取关联报错)', data.failedTasks, 'taskId');
    addTable('扫描拦截与修复动作分布', data.scanIssues);
    addTable('常用路线与失败率', data.routes);
    addTable('手机型号覆盖与失败率', data.cameras);
    addTable('运行环境矩阵 (OS / GPU / 内存 / CPU / 渠道)', data.environments);
    if (data.regions && data.regions.some(r => r.country && r.country !== 'Unknown')) {
      addTable('地区分布', data.regions);
    }
    addTable('活跃安装列表 (点击查看详情)', data.installations, 'installation');
    statusEl.textContent = '已更新';
  } catch (e) { statusEl.textContent = '加载失败: ' + e.message; }
}
filters.onsubmit = e => { e.preventDefault(); refresh(); };
document.querySelector('#toggleJson').onclick = () => { showJson = !showJson; renderDetail(); };
document.querySelector('#closeDetail').onclick = () => { detailEl.hidden = true; };
document.querySelector('#copyBtn').onclick = () => navigator.clipboard?.writeText(detailText.value);
refresh();
</script></html>`);
}
