import { createHash, timingSafeEqual } from 'node:crypto';
import { chmodSync, existsSync, unlinkSync } from 'node:fs';
import { createServer } from 'node:http';
import { DatabaseSync } from 'node:sqlite';
import { adminPage, getDashboard } from './admin.mjs';

const database = process.env.INSIGHTS_DB || 'insights.db';
const deletionPath = process.env.INSIGHTS_DELETIONS_DB || database + '.deletions';
if (process.env.INSIGHTS_RESTORE === '1' && (!process.env.INSIGHTS_DELETIONS_DB || !existsSync(deletionPath)))
  throw new Error('Restoring Insights requires the current deletion ledger');
const db = new DatabaseSync(database);
// Kept separately from point-in-time snapshots so restore can apply later deletions.
const deletions = new DatabaseSync(deletionPath);
deletions.exec('PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; CREATE TABLE IF NOT EXISTS removed (id TEXT PRIMARY KEY, token TEXT NOT NULL)');
db.exec(`
  PRAGMA journal_mode = WAL;
  PRAGMA foreign_keys = ON;
  CREATE TABLE IF NOT EXISTS installations (
    id TEXT PRIMARY KEY, token TEXT NOT NULL, deleted INTEGER NOT NULL DEFAULT 0
  );
  CREATE TABLE IF NOT EXISTS records (
    id TEXT PRIMARY KEY, installation TEXT NOT NULL REFERENCES installations(id),
    received TEXT NOT NULL, created TEXT NOT NULL, kind TEXT NOT NULL, version TEXT NOT NULL,
    operation TEXT NOT NULL, payload TEXT NOT NULL
  );
  CREATE INDEX IF NOT EXISTS records_installation ON records(installation, created);
  CREATE INDEX IF NOT EXISTS records_received ON records(received);
  CREATE TABLE IF NOT EXISTS regions (
    installation TEXT NOT NULL REFERENCES installations(id), day TEXT NOT NULL,
    country TEXT NOT NULL, subdivision TEXT,
    PRIMARY KEY (installation, day)
  );
  CREATE TABLE IF NOT EXISTS daily_totals (
    day TEXT NOT NULL, version TEXT NOT NULL, operation TEXT NOT NULL, kind TEXT NOT NULL,
    records INTEGER NOT NULL, exported INTEGER NOT NULL, failures INTEGER NOT NULL,
    PRIMARY KEY (day, version, operation, kind)
  );
`);

const install = db.prepare('INSERT OR IGNORE INTO installations (id,token) VALUES (?,?)');
const identity = db.prepare('SELECT token, deleted FROM installations WHERE id = ?');
const insert = db.prepare('INSERT OR IGNORE INTO records VALUES (?,?,?,?,?,?,?,?)');
const recordOwner = db.prepare('SELECT installation FROM records WHERE id = ?');
const purge = db.prepare(`DELETE FROM records WHERE received < strftime('%Y-%m-%dT%H:%M:%fZ','now',
  CASE WHEN kind = 'active' THEN '-90 days' ELSE '-30 days' END)`);
const deleteRecords = db.prepare('DELETE FROM records WHERE installation = ?');
const deleteIdentity = db.prepare('UPDATE installations SET deleted = 1 WHERE id = ?');
const oldDeletions = db.prepare('SELECT id, token FROM installations WHERE deleted = 1');
const rememberDeletion = deletions.prepare('INSERT OR IGNORE INTO removed VALUES (?,?)');
const removedIdentity = deletions.prepare('SELECT token FROM removed WHERE id = ?');
const saveRegion = db.prepare('INSERT OR IGNORE INTO regions VALUES (?,?,?,?)');
const forgetRegions = db.prepare('DELETE FROM regions WHERE installation = ?');
const regionToday = db.prepare('SELECT 1 FROM regions WHERE installation = ? AND day = ?');
const latestRegion = db.prepare('SELECT day, country, subdivision FROM regions WHERE installation = ? ORDER BY day DESC LIMIT 1');
const geoPath = process.env.INSIGHTS_GEOLITE_CITY;
let geo = null;
if (geoPath) {
  try {
    const { default: maxmind } = await import('maxmind');
    geo = await maxmind.open(geoPath, { watchForUpdates: true });
  } catch (error) { console.error('Insights GeoLite lookup unavailable', error.code || error.name); }
}
const port = Number(process.env.INSIGHTS_PORT || 8080);
const guid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const installationId = /^[0-9a-f]{32}$/i;
const safeLabel = /^[A-Za-z0-9_.-]{1,64}$/;
const cameraCodes = new Set(['Unknown', 'iPhone13', 'iPhone14', 'iPhone15', 'iPhone15Pro', 'iPhone16',
  'iPhone16Pro', 'iPhone17', 'iPhone17Pro', 'VivoX300', 'VivoX300Pro']);
const date = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:[+-]\d{2}:\d{2}|Z)$/;
const rate = new Map();
let globalRequests = 0;

function rateAllowed(hash) {
  const now = Date.now();
  if (now - rateWindow >= 60_000) {
    rate.clear();
    rateWindow = now;
    globalRequests = 0;
  }
  if (++globalRequests > 2048) return false;
  const requests = (rate.get(hash) || 0) + 1;
  rate.set(hash, requests);
  return requests <= 30;
}
let rateWindow = Date.now();

function transaction(work) {
  db.exec('BEGIN IMMEDIATE');
  try {
    const value = work();
    db.exec('COMMIT');
    return value;
  } catch (error) {
    db.exec('ROLLBACK');
    throw error;
  }
}

function json(response, status, value) {
  response.writeHead(status, { 'content-type': 'application/json', 'cache-control': 'no-store' });
  response.end(value === undefined ? undefined : JSON.stringify(value));
}

async function readJson(request) {
  const buffers = [];
  let bytes = 0;
  for await (const buffer of request.iterator({ destroyOnReturn: false })) {
    bytes += buffer.length;
    if (bytes > 128 * 1024) throw new RangeError('body limit');
    buffers.push(buffer);
  }
  return JSON.parse(Buffer.concat(buffers).toString('utf8'));
}

function name(value) {
  if (typeof value !== 'string' || !safeLabel.test(value)) throw new TypeError('invalid label');
  return value;
}

function count(value) {
  if (!Number.isSafeInteger(value) || value < 0 || value > 1_000_000) throw new TypeError('invalid count');
  return value;
}

function optionalCount(object, key) {
  return Object.hasOwn(object, key) ? count(object[key]) : null;
}

function validate(entry) {
  if (!entry || typeof entry.id !== 'string' || !guid.test(entry.id) || !date.test(entry.created))
    throw new TypeError('invalid record');
  const created = new Date(entry.created).toISOString();
  const id = entry.id.toLowerCase();
  const { kind } = entry;
  const base = { id, kind, created, operation: name(entry.operation), version: name(entry.version) };
  if (kind === 'active' && entry.operation === 'Active') return base;
  if (kind === 'task' && Array.isArray(entry.routes) && entry.routes.length <= 256 &&
      (entry.routes.length > 0 || ['NoWork', 'PreparationFailed', 'CancelledBeforeWork'].includes(entry.taskStatus))) {
    if (entry.taskStatus != null && !['NoWork', 'PreparationFailed', 'CancelledBeforeWork'].includes(entry.taskStatus))
      throw new TypeError('invalid task status');
    if (entry.routes.some(row => row.camera != null && !cameraCodes.has(row.camera)))
      throw new TypeError('invalid camera code');
    return { ...base, taskStatus: entry.taskStatus ?? null, routes: entry.routes.map(row => ({
      operation: name(row.operation), target: row.target == null ? null : name(row.target),
      format: row.format == null ? null : name(row.format),
      source: row.source == null ? null : name(row.source),
      camera: row.camera == null ? null : name(row.camera),
      cameraCount: row.camera == null ? 0 : count(row.cameraCount ?? 1),
      selection: row.selection == null ? null : name(row.selection),
      actualFormat: row.actualFormat == null ? null : name(row.actualFormat),
      exported: count(row.exported), failed: count(row.failed), cancelled: count(row.cancelled),
      images: count(row.images ?? 0), videos: count(row.videos ?? 0),
      skipped: optionalCount(row, 'skipped'),
      unsupported: optionalCount(row, 'unsupported'),
      notNeeded: optionalCount(row, 'notNeeded'),
      unstarted: optionalCount(row, 'unstarted')
    })) };
  }
  if (kind === 'error' && Array.isArray(entry.errors) && entry.errors.length > 0 && entry.errors.length <= 128) {
    return { ...base, errors: entry.errors.map(({ error, count: occurrences, source, target, exportCompleted }) => ({
      error: { stage: name(error.stage), code: name(error.code),
        evidence: name(error.evidence), confidence: name(error.confidence),
        sourceState: error.sourceState == null ? null : name(error.sourceState),
        cleanupState: error.cleanupState == null ? null : name(error.cleanupState) },
      count: count(occurrences), source: source == null ? null : name(source),
      target: target == null ? null : name(target),
      exportCompleted: typeof exportCompleted === 'boolean' ? exportCompleted : null
    })) };
  }
  throw new TypeError('invalid record kind');
}

function tokenHash(request) {
  const match = /^Bearer ([A-Fa-f0-9]{64})$/.exec(request.headers.authorization ?? '');
  return match ? createHash('sha256').update(match[1]).digest('hex') : null;
}

function owns(id, hash) {
  const row = identity.get(id);
  return row && timingSafeEqual(Buffer.from(row.token, 'hex'), Buffer.from(hash, 'hex')) ? row : null;
}

function applyDeletion(id, hash) {
  install.run(id, hash);
  deleteRecords.run(id);
  forgetRegions.run(id);
  deleteIdentity.run(id);
}

for (const row of oldDeletions.all()) rememberDeletion.run(row.id, row.token);
transaction(() => {
  for (const row of deletions.prepare('SELECT id, token FROM removed').iterate()) applyDeletion(row.id, row.token);
});

const publicServer = createServer({ requestTimeout: 8000, headersTimeout: 5000, connectionsCheckingInterval: 1000 },
async (request, response) => {
  if (request.url === '/health' && request.method === 'GET') return json(response, 200, { ok: true });
  if (request.url !== '/v1/batches') return json(response, 404);
  const hash = tokenHash(request);
  if (!hash) return json(response, 401);
  if (!rateAllowed(hash)) return json(response, 429);
  try {
    if (request.method !== 'POST' || request.url !== '/v1/batches') return json(response, 405);
    if (Number(request.headers['content-length']) > 128 * 1024) {
      response.setHeader('connection', 'close');
      return json(response, 413);
    }
    const body = await readJson(request);
    if (typeof body?.installation !== 'string' || !installationId.test(body.installation) ||
        !Array.isArray(body.records) || body.records.length < 1 || body.records.length > 16) return json(response, 400);
    const entries = body.records.map(validate);
    if (entries.some(entry => entry.kind === 'error' ? body.diagnostics !== true : body.usage !== true) ||
        body.region === true && body.usage !== true ||
        body.camera !== true && entries.some(entry => entry.routes?.some(route => route.camera != null)))
      return json(response, 400);
    const id = body.installation.toLowerCase();
    const now = new Date().toISOString();
    const accepted = transaction(() => {
      if (removedIdentity.get(id)) return false;
      install.run(id, hash);
      const owner = owns(id, hash);
      if (!owner || owner.deleted) return false;
      if (entries.some(row => {
        const existing = recordOwner.get(row.id);
        return existing && existing.installation !== id;
      })) return false;
      const day = now.slice(0, 10);
      if (geo && body.region === true && !regionToday.get(id, day)) {
        const ip = process.env.INSIGHTS_TRUST_CADDY === '1'
          ? request.headers['x-insights-client-ip']
          : request.socket.remoteAddress;
        if (typeof ip === 'string' && ip.length <= 45) {
          try {
            const location = geo.get(ip);
            const country = location?.country?.iso_code;
            const subdivision = location?.subdivisions?.[0]?.iso_code;
            if (country && /^[A-Z]{2}$/.test(country))
              saveRegion.run(id, day, country, subdivision && /^[A-Z0-9]{1,4}$/.test(subdivision) ? subdivision : null);
          } catch { /* The region may remain unknown; task ingestion can still proceed. */ }
        }
      }
      for (const row of entries)
        insert.run(row.id, id, now, row.created, row.kind, row.version, row.operation, JSON.stringify(row));
      return true;
    });
    return json(response, accepted ? 200 : 403, accepted ? { acknowledged: entries.map(row => row.id) } : undefined);
  } catch (error) {
    if (error instanceof RangeError && error.message === 'body limit') {
      response.setHeader('connection', 'close');
      return json(response, 413);
    }
    if (error instanceof SyntaxError || error instanceof TypeError || error instanceof RangeError)
      return json(response, 400);
    console.error('Insights request failed', error.code || error.name);
    return json(response, 503);
  }
});

const byInstallation = db.prepare(`SELECT id, installation, version, operation, kind, created, payload
  FROM records WHERE installation = ? ORDER BY created DESC LIMIT 200`);
const overview = db.prepare(`SELECT version, kind, operation, count(*) AS records,
  count(DISTINCT installation) AS installations FROM records GROUP BY version, kind, operation`);
const issues = db.prepare(`SELECT version, operation, json_extract(e.value,'$.error.stage') AS stage,
  json_extract(e.value,'$.error.code') AS code,
  json_extract(e.value,'$.source') AS source, json_extract(e.value,'$.target') AS target,
  sum(json_extract(e.value,'$.count')) AS occurrences,
  count(DISTINCT installation) AS installations
  FROM records, json_each(records.payload, '$.errors') e
  WHERE kind = 'error' GROUP BY version, operation, stage, code, source, target ORDER BY occurrences DESC LIMIT 200`);

const advice = {
  DiskFull: ['系统报告磁盘空间不足。', '释放输出磁盘空间，或更换输出目录后重试。',
    '在低空间环境重现，确认临时文件清理，双文件成品不会只留下其中一个。'],
  AccessDenied: ['系统拒绝访问。', '确认能读取源文件，并选择当前账户可写的输出目录。',
    '分别模拟源文件不可读和目标不可写，确认报告指出正确的失败阶段。'],
  FileNotFound: ['系统报告所需文件已不存在。', '确认源照片和配对视频仍可访问，再重新选择文件。',
    '复现源文件或配对文件消失，核对失败阶段和原文件保护。'],
  HardwareFallback: ['硬件编码出现故障，软件编码回退已生效。', '保留成品。若频繁发生，可在设置中选 CPU 继续工作。',
    '用同一协议和编码方式重现硬件故障，再核对软件回退及成品。']
};
function copyReport(report) {
  return report.errors?.map(({ error, count, source, target, exportCompleted }) => {
    const [cause, action, verify] = advice[error.code] ?? [
      '已记录失败阶段和核心返回的分类，具体根因待确认。',
      '在原任务的失败详情中查看建议。可将这份报告交给维护者。',
      '按操作、版本和失败阶段同条件复现；先确认该阶段实际返回的证据，再判断修复。'
    ];
    return [
      `${report.operation} · ${report.version} · ${count} 次`,
      `阶段 ${error.stage} / 编号 ${error.code} / 证据 ${error.evidence}`,
      `路线 ${source ?? '未知'} → ${target ?? '未知'}。导出完成 ${exportCompleted == null ? '未确认' : exportCompleted ? '是' : '否'}。`,
      `模块 ${report.operation}。原因确定程度 ${error.confidence}。原文件状态 ${error.sourceState ?? '未确认'}，清理状态 ${error.cleanupState ?? '未确认'}。`,
      `原因 ${cause}`, `处理 ${action}`, `验证 ${verify}`
    ].join('\n');
  }).join('\n\n') ?? null;
}
const adminServer = createServer((request, response) => {
  if (request.method !== 'GET') return json(response, 405);
  const url = new URL(request.url, 'http://localhost');
  if (url.pathname === '/') return adminPage(response);
  if (url.pathname === '/dashboard') {
    try { return json(response, 200, getDashboard(db, url.searchParams)); }
    catch (error) {
      if (error instanceof RangeError) return json(response, 400);
      console.error('Insights dashboard failed', error.code || error.name);
      return json(response, 503);
    }
  }
  if (request.url === '/overview') return json(response, 200, overview.all());
  if (request.url === '/issues') return json(response, 200, issues.all());
  if (request.url === '/installations') return json(response, 200, db.prepare(`
    SELECT installation, max(created) AS lastSeen, min(created) AS firstSeen, count(*) AS records
    FROM records GROUP BY installation ORDER BY lastSeen DESC LIMIT 200
  `).all());
  if (request.url === '/routes') return json(response, 200, db.prepare(`
    SELECT version, json_extract(r.value, '$.source') AS source, json_extract(r.value, '$.target') AS target,
      sum(json_extract(r.value, '$.exported')) AS exported,
      sum(json_extract(r.value, '$.failed')) AS failed,
      count(DISTINCT installation) AS installations
    FROM records, json_each(records.payload, '$.routes') r
    WHERE kind='task' GROUP BY version, source, target ORDER BY exported DESC LIMIT 200
  `).all());
  if (request.url === '/archive') return json(response, 200,
    db.prepare('SELECT * FROM daily_totals ORDER BY day DESC LIMIT 1000').all());
  const match = /^\/installation\/([a-f0-9]{32})$/i.exec(request.url);
  if (!match) return json(response, 404);
  const id = match[1].toLowerCase();
  return json(response, 200, {
    region: latestRegion.get(id) ?? null,
    records: byInstallation.all(id).map(row => {
      const payload = JSON.parse(row.payload);
      return { ...row, payload, copyReport: copyReport(payload) };
    })
  });
});

const purgeRegions = db.prepare("DELETE FROM regions WHERE day < date('now','-90 days')");
const archive = db.prepare(`
  INSERT INTO daily_totals
  SELECT substr(created, 1, 10), version, operation, kind, count(*),
    sum(coalesce((SELECT sum(json_extract(value, '$.exported')) FROM json_each(payload, '$.routes')),0)),
    sum(coalesce((SELECT sum(json_extract(value, '$.count')) FROM json_each(payload, '$.errors')),0))
  FROM records WHERE received < strftime('%Y-%m-%dT%H:%M:%fZ','now',
    CASE WHEN kind = 'active' THEN '-90 days' ELSE '-30 days' END)
  GROUP BY substr(created, 1, 10), version, operation, kind
  ON CONFLICT(day, version, operation, kind) DO UPDATE SET
    records = daily_totals.records + excluded.records,
    exported = daily_totals.exported + excluded.exported, failures = daily_totals.failures + excluded.failures
`);
function expire() {
  transaction(() => { archive.run(); purge.run(); purgeRegions.run(); });
}
expire();
setInterval(expire, 60 * 60 * 1000).unref();
publicServer.listen(port, process.env.INSIGHTS_BIND || '127.0.0.1');
const adminSocket = process.env.INSIGHTS_ADMIN_SOCKET;
if (adminSocket) {
  try { unlinkSync(adminSocket); }
  catch (error) { if (error.code !== 'ENOENT') throw error; }
  adminServer.listen(adminSocket, () => chmodSync(adminSocket, 0o600));
} else {
  adminServer.listen(Number(process.env.INSIGHTS_ADMIN_PORT || 8081), '127.0.0.1');
}
