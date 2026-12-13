import { createHash, timingSafeEqual } from 'node:crypto';
import { chmodSync, unlinkSync } from 'node:fs';
import { createServer } from 'node:http';
import {
  fingerprintOf,
  inferChannel,
  inferSurface,
  insertLegacyErrors,
  insertLegacyTask,
  normalizeOperation,
  openDatabase,
  runRetentionAndRollup,
  transaction,
} from './db.mjs';
import {
  adminPage,
  getDashboard,
  getInstallationDetail,
  getIssueDetail,
  getTaskDetail,
} from './admin.mjs';

const dbPath = process.env.INSIGHTS_DB || 'insights.db';
const { db, stmts } = openDatabase(dbPath);

const geoPath = process.env.INSIGHTS_GEOLITE_CITY;
let geo = null;
if (geoPath) {
  try {
    const { default: maxmind } = await import('maxmind');
    geo = await maxmind.open(geoPath, { watchForUpdates: true });
  } catch (error) {
    console.error('Insights GeoLite lookup unavailable:', error.code || error.name);
  }
}

const port = Number(process.env.INSIGHTS_PORT || 8080);
const RE_GUID = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const RE_INSTALL = /^[0-9a-f]{32}$/i;
const RE_ISO_DATE = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:[+-]\d{2}:\d{2}|Z)$/;
const RE_SAFE_TOKEN = /^[A-Za-z0-9_.\-+:/<>=#]{1,64}$/;
const RE_SAFE_TEXT = /^[A-Za-z0-9 ._+\-/:()[\],;=<>#]{1,128}$/;
const RE_CAMERA = /^[A-Za-z0-9 ._+/\-]{1,48}$/;
const RE_STACK = /^[A-Za-z0-9_.+<>$`[\],:;\- \n|]{1,1024}$/;

const rate = new Map();
let globalRequests = 0;
let rateWindow = Date.now();

function rateAllowed(hash) {
  const now = Date.now();
  if (now - rateWindow >= 60_000) {
    rate.clear();
    rateWindow = now;
    globalRequests = 0;
  }
  if (++globalRequests > 4096) return false;
  const count = (rate.get(hash) || 0) + 1;
  rate.set(hash, count);
  return count <= 60;
}

function json(response, status, value) {
  response.writeHead(status, { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store' });
  response.end(value === undefined ? undefined : JSON.stringify(value));
}

async function readJson(request, maxBytes = 256 * 1024) {
  const buffers = [];
  let bytes = 0;
  for await (const chunk of request.iterator({ destroyOnReturn: false })) {
    bytes += chunk.length;
    if (bytes > maxBytes) throw new RangeError('body limit');
    buffers.push(chunk);
  }
  return JSON.parse(Buffer.concat(buffers).toString('utf8'));
}

function tokenHash(request) {
  const match = /^Bearer ([A-Fa-f0-9]{64})$/.exec(request.headers.authorization ?? '');
  return match ? createHash('sha256').update(match[1]).digest('hex') : null;
}

function verifyOwner(installId, hash, now, version, channel, surface) {
  stmts.insertInstall.run(installId, hash, now, now, version, channel, surface);
  const row = stmts.getInstall.get(installId);
  if (!row) return false;
  const a = Buffer.from(row.token_hash, 'hex');
  const b = Buffer.from(hash, 'hex');
  return a.length === b.length && timingSafeEqual(a, b);
}

function lookupRegion(request) {
  if (!geo) return null;
  const ip = process.env.INSIGHTS_TRUST_CADDY === '1'
    ? request.headers['x-insights-client-ip']
    : request.socket.remoteAddress;
  if (typeof ip !== 'string' || ip.length > 45) return null;
  try {
    const loc = geo.get(ip);
    const country = loc?.country?.iso_code;
    const subdivision = loc?.subdivisions?.[0]?.iso_code;
    if (country && /^[A-Z]{2}$/.test(country)) {
      return {
        country,
        subdivision: subdivision && /^[A-Z0-9]{1,4}$/.test(subdivision) ? subdivision : null,
      };
    }
  } catch { /* ignore GeoIP lookup errors */ }
  return null;
}

function optToken(value, maxLen = 64) {
  if (value == null || value === '') return null;
  if (typeof value !== 'string') return null;
  const trimmed = value.trim().slice(0, maxLen);
  return RE_SAFE_TOKEN.test(trimmed) ? trimmed : null;
}

function optText(value, maxLen = 128) {
  if (value == null || value === '') return null;
  if (typeof value !== 'string') return null;
  const trimmed = value.trim().slice(0, maxLen);
  return RE_SAFE_TEXT.test(trimmed) ? trimmed : null;
}

function optCamera(value) {
  if (value == null || value === '') return null;
  if (typeof value !== 'string') return null;
  const trimmed = value.trim().slice(0, 48);
  return RE_CAMERA.test(trimmed) ? trimmed : null;
}

function optStack(value) {
  if (value == null || value === '') return null;
  if (typeof value !== 'string') return null;
  // Strip any accidental drive path patterns just in case
  const cleaned = value.replace(/[A-Za-z]:\\[^\s|]+/g, '<path>').trim().slice(0, 1024);
  return RE_STACK.test(cleaned) ? cleaned : cleaned.replace(/[^A-Za-z0-9_.+<>$`[\],:;\- \n|]/g, '').slice(0, 1024) || null;
}

function nonNegInt(value, fallback = 0, max = 100_000_000) {
  const n = Number(value);
  if (!Number.isFinite(n) || n < 0) return fallback;
  return Math.min(max, Math.trunc(n));
}

function sanitizeJsonObject(obj, maxKeys = 24, maxBytes = 2048) {
  if (!obj || typeof obj !== 'object' || Array.isArray(obj)) return null;
  const out = {};
  let count = 0;
  for (const [k, v] of Object.entries(obj)) {
    if (count >= maxKeys) break;
    if (!RE_SAFE_TOKEN.test(k)) continue;
    if (v == null) continue;
    if (typeof v === 'boolean' || (typeof v === 'number' && Number.isFinite(v))) {
      out[k] = v;
      count++;
    } else if (typeof v === 'string') {
      const cleaned = optText(v, 64);
      if (cleaned) {
        out[k] = cleaned;
        count++;
      }
    }
  }
  if (count === 0) return null;
  const text = JSON.stringify(out);
  return text.length <= maxBytes ? text : null;
}

function sanitizeEvent(raw) {
  if (!raw || typeof raw !== 'object') return { ok: false, id: null };
  const eventId = typeof raw.eventId === 'string' && RE_GUID.test(raw.eventId)
    ? raw.eventId.toLowerCase()
    : null;
  if (!eventId) return { ok: false, id: null };
  if (typeof raw.occurredAt !== 'string' || !RE_ISO_DATE.test(raw.occurredAt)) {
    return { ok: false, id: eventId };
  }
  const parsedDate = new Date(raw.occurredAt);
  if (Number.isNaN(parsedDate.getTime())) {
    return { ok: false, id: eventId };
  }
  const occurredAt = parsedDate.toISOString();
  const day = occurredAt.slice(0, 10);
  const type = typeof raw.type === 'string' ? raw.type : '';
  const version = optToken(raw.appVersion || raw.version, 64) || 'unknown';
  const channel = inferChannel(version, raw.channel);
  const surface = inferSurface(raw.operation, raw.surface);

  if (type === 'heartbeat') {
    return { ok: true, id: eventId, event: { eventId, type, occurredAt, day, version, channel, surface } };
  }

  if (type === 'session_start') {
    return {
      ok: true,
      id: eventId,
      event: {
        eventId, type, occurredAt, day, version, channel, surface,
        os: optText(raw.os, 64),
        osBuild: optToken(raw.osBuild, 32),
        arch: optToken(raw.arch, 16),
        distribution: optToken(raw.distribution, 32),
        gpuVendor: optToken(raw.gpuVendor, 32),
        gpuModel: optText(raw.gpuModel, 96),
        hwEncodersMask: raw.hwEncodersMask != null ? nonNegInt(raw.hwEncodersMask, 0, 0xFFFFFFFF) : null,
        locale: optToken(raw.locale, 24),
        ramBucket: optToken(raw.ramBucket, 24),
        cpuBucket: optToken(raw.cpuBucket, 24),
        settingsJson: sanitizeJsonObject(raw.settingsSnapshot, 16, 1024),
      },
    };
  }

  if (type === 'task_completed') {
    const taskId = typeof raw.taskId === 'string' && RE_GUID.test(raw.taskId)
      ? raw.taskId.toLowerCase()
      : eventId;
    const operation = normalizeOperation(raw.operation);
    const routes = Array.isArray(raw.routes) ? raw.routes.slice(0, 128).map(r => ({
      operation: normalizeOperation(r?.operation || operation),
      sourceProtocol: optToken(r?.sourceProtocol ?? r?.source, 48),
      targetProtocol: optToken(r?.targetProtocol ?? r?.target, 48),
      requestedFormat: optToken(r?.requestedFormat ?? r?.format, 48),
      actualFormat: optToken(r?.actualFormat, 48),
      cameraModel: optCamera(r?.cameraModel ?? r?.camera),
      selectedEncoder: optText(r?.selectedEncoder, 64),
      liveCount: nonNegInt(r?.liveCount ?? r?.exported),
      imageCount: nonNegInt(r?.imageCount ?? r?.images),
      videoCount: nonNegInt(r?.videoCount ?? r?.videos),
      failedCount: nonNegInt(r?.failedCount ?? r?.failed),
      cancelledCount: nonNegInt(r?.cancelledCount ?? r?.cancelled),
      skippedCount: nonNegInt(r?.skippedCount ?? r?.skipped),
      unsupportedCount: nonNegInt(r?.unsupportedCount ?? r?.unsupported),
      notNeededCount: nonNegInt(r?.notNeededCount ?? r?.notNeeded),
      avgDurationMs: nonNegInt(r?.avgDurationMs),
    })) : [];
    const scanIssuesJson = sanitizeJsonObject(raw.scanIssues, 32, 2048);
    return {
      ok: true,
      id: eventId,
      event: {
        eventId, taskId, type, occurredAt, day, version, channel, surface, operation,
        selection: optToken(raw.selection, 32) || 'Unknown',
        taskStatus: optToken(raw.taskStatus, 32) || 'Completed',
        durationMs: nonNegInt(raw.durationMs),
        totalItems: nonNegInt(raw.totalItems),
        liveCount: nonNegInt(raw.liveCount),
        imageCount: nonNegInt(raw.imageCount),
        videoCount: nonNegInt(raw.videoCount),
        failedCount: nonNegInt(raw.failedCount),
        cancelledCount: nonNegInt(raw.cancelledCount),
        skippedCount: nonNegInt(raw.skippedCount),
        unsupportedCount: nonNegInt(raw.unsupportedCount),
        notNeededCount: nonNegInt(raw.notNeededCount),
        remuxCount: nonNegInt(raw.remuxCount),
        reencodeCount: nonNegInt(raw.reencodeCount),
        hdrDegradedCount: nonNegInt(raw.hdrDegradedCount),
        hwFallbackCount: nonNegInt(raw.hwFallbackCount),
        scanIssuesJson,
        routes,
      },
    };
  }

  if (type === 'error_occurred') {
    const operation = normalizeOperation(raw.operation);
    const stage = optToken(raw.stage, 48) || 'Unknown';
    const subStage = optToken(raw.subStage, 48);
    const category = optToken(raw.category, 48) || 'Unknown';
    const exceptionType = optToken(raw.exceptionType, 64);
    const errorCode = optToken(raw.errorCode, 64) || category;
    const nativeCode = optToken(raw.nativeCode, 64);
    const hresult = optToken(raw.hresult, 24);
    const stackSummary = optStack(raw.stackSummary);
    const fp = optToken(raw.fingerprint, 32)
      || fingerprintOf(operation, stage, exceptionType || '', errorCode, nativeCode || '', (stackSummary || '').split('\n')[0] || '');
    const taskId = typeof raw.taskId === 'string' && RE_GUID.test(raw.taskId)
      ? raw.taskId.toLowerCase()
      : null;
    return {
      ok: true,
      id: eventId,
      event: {
        eventId, taskId, type, occurredAt, day, version, channel, surface,
        operation, stage, subStage, category, exceptionType, errorCode, nativeCode, hresult,
        fingerprint: fp,
        stackSummary,
        sourceProtocol: optToken(raw.sourceProtocol, 48),
        targetProtocol: optToken(raw.targetProtocol, 48),
        requestedFormat: optToken(raw.requestedFormat, 48),
        selectedEncoder: optText(raw.selectedEncoder, 64),
        fallbackReason: optText(raw.fallbackReason, 128),
        cameraModel: optCamera(raw.cameraModel),
        mediaProfileJson: sanitizeJsonObject(raw.mediaProfile, 24, 2048),
        occurrences: Math.max(1, nonNegInt(raw.occurrences, 1)),
      },
    };
  }

  if (type === 'crash_reported') {
    const crashSource = optToken(raw.crashSource, 48) || 'Runtime';
    const exceptionType = optToken(raw.exceptionType, 64) || 'Exception';
    const hresult = optToken(raw.hresult, 24);
    const stackSummary = optStack(raw.stackSummary);
    const fp = optToken(raw.fingerprint, 32)
      || fingerprintOf('Crash', crashSource, exceptionType, hresult || '', (stackSummary || '').split('\n')[0] || '');
    return {
      ok: true,
      id: eventId,
      event: {
        eventId, type, occurredAt, day, version, channel, surface,
        crashSource, exceptionType, hresult,
        fingerprint: fp,
        stackSummary,
        activeOperation: optToken(raw.activeOperation, 48),
        uptimeSec: raw.uptimeSec != null ? nonNegInt(raw.uptimeSec) : null,
      },
    };
  }

  return { ok: false, id: eventId };
}

function handleV2Events(request, response, hash, body) {
  if (typeof body?.installation !== 'string' || !RE_INSTALL.test(body.installation) ||
      !Array.isArray(body.events) || body.events.length < 1 || body.events.length > 64) {
    return json(response, 400);
  }
  const installId = body.installation.toLowerCase();
  const now = new Date().toISOString();
  const region = lookupRegion(request);

  const valid = [];
  const rejected = [];
  for (const raw of body.events) {
    const parsed = sanitizeEvent(raw);
    if (parsed.ok) valid.push(parsed.event);
    else if (parsed.id) rejected.push(parsed.id);
  }

  if (valid.length === 0) {
    return json(response, 200, { accepted: [], rejected });
  }

  const first = valid[0];
  const accepted = transaction(db, () => {
    if (!verifyOwner(installId, hash, now, first.version, first.channel, first.surface)) {
      return null;
    }
    if (region) {
      stmts.updateInstallRegion.run(region.country, region.subdivision, installId);
    }

    const ack = [];
    for (const ev of valid) {
      stmts.touchInstall.run(ev.occurredAt, ev.occurredAt, ev.occurredAt, ev.occurredAt, ev.version, ev.channel, ev.surface, installId);
      stmts.upsertDailyActive.run(ev.day, installId, ev.version, ev.channel, ev.surface);

      if (ev.type === 'session_start') {
        stmts.updateInstallEnv.run(
          ev.os, ev.osBuild, ev.arch, ev.distribution, ev.gpuVendor, ev.gpuModel,
          ev.hwEncodersMask, ev.locale, ev.ramBucket, ev.cpuBucket, ev.settingsJson, installId
        );
      } else if (ev.type === 'task_completed') {
        const res = stmts.insertTask.run(
          ev.taskId, installId, ev.occurredAt, now, ev.day, ev.version, ev.channel, ev.surface,
          ev.operation, ev.selection, ev.taskStatus, ev.durationMs, ev.totalItems,
          ev.liveCount, ev.imageCount, ev.videoCount, ev.failedCount, ev.cancelledCount,
          ev.skippedCount, ev.unsupportedCount, ev.notNeededCount,
          ev.remuxCount, ev.reencodeCount, ev.hdrDegradedCount, ev.hwFallbackCount, ev.scanIssuesJson
        );
        if (res.changes > 0) {
          for (const r of ev.routes) {
            stmts.insertRoute.run(
              ev.taskId, ev.day, ev.version, ev.channel, r.operation,
              r.sourceProtocol, r.targetProtocol, r.requestedFormat, r.actualFormat,
              r.cameraModel, r.selectedEncoder,
              r.liveCount, r.imageCount, r.videoCount, r.failedCount, r.cancelledCount,
              r.skippedCount, r.unsupportedCount, r.notNeededCount, r.avgDurationMs
            );
          }
          stmts.incInstallTasks.run(installId);
        }
      } else if (ev.type === 'error_occurred') {
        const res = stmts.insertError.run(
          ev.eventId, ev.taskId, installId, ev.occurredAt, now, ev.day, ev.version, ev.channel, ev.surface,
          ev.operation, ev.stage, ev.subStage, ev.category, ev.exceptionType, ev.errorCode, ev.nativeCode, ev.hresult,
          ev.fingerprint, ev.stackSummary, ev.sourceProtocol, ev.targetProtocol, ev.requestedFormat,
          ev.selectedEncoder, ev.fallbackReason, ev.cameraModel, ev.mediaProfileJson, ev.occurrences
        );
        if (res.changes > 0) {
          stmts.incInstallErrors.run(ev.occurrences, installId);
        }
      } else if (ev.type === 'crash_reported') {
        const res = stmts.insertCrash.run(
          ev.eventId, installId, ev.occurredAt, now, ev.day, ev.version, ev.channel, ev.surface,
          ev.crashSource, ev.exceptionType, ev.hresult, ev.fingerprint, ev.stackSummary,
          ev.activeOperation, ev.uptimeSec
        );
        if (res.changes > 0) {
          stmts.incInstallCrashes.run(installId);
        }
      }
      ack.push(ev.eventId);
    }
    return ack;
  });

  if (!accepted) return json(response, 403);
  return json(response, 200, { accepted, rejected });
}

// Backward-compatible bridge for 3.0.0-beta.1 clients posting to /v1/batches
function handleV1Batches(request, response, hash, body) {
  if (typeof body?.installation !== 'string' || !RE_INSTALL.test(body.installation) ||
      !Array.isArray(body.records) || body.records.length < 1 || body.records.length > 16) {
    return json(response, 400);
  }
  const installId = body.installation.toLowerCase();
  const now = new Date().toISOString();
  const region = body.region === true ? lookupRegion(request) : null;

  const valid = [];
  for (const r of body.records) {
    if (!r || typeof r.id !== 'string' || !RE_GUID.test(r.id) || typeof r.created !== 'string' || !RE_ISO_DATE.test(r.created)) {
      return json(response, 400);
    }
    const version = optToken(r.version, 64) || 'unknown';
    const operation = typeof r.operation === 'string' && r.operation.length <= 64 ? r.operation : 'Unknown';
    if (!['active', 'task', 'error'].includes(r.kind)) return json(response, 400);
    valid.push({
      id: r.id.toLowerCase(),
      created: new Date(r.created).toISOString(),
      received: now,
      kind: r.kind,
      version,
      operation,
      payload: r,
    });
  }

  const first = valid[0];
  const acknowledged = transaction(db, () => {
    const ch = inferChannel(first.version);
    const sf = inferSurface(first.operation);
    if (!verifyOwner(installId, hash, now, first.version, ch, sf)) return null;
    if (region) stmts.updateInstallRegion.run(region.country, region.subdivision, installId);

    for (const row of valid) {
      const channel = inferChannel(row.version);
      const surface = inferSurface(row.operation);
      const day = row.created.slice(0, 10);
      stmts.touchInstall.run(row.created, row.created, row.created, row.created, row.version, channel, surface, installId);
      stmts.upsertDailyActive.run(day, installId, row.version, channel, surface);
      if (row.kind === 'task') {
        insertLegacyTask(stmts, { ...row, installation: installId }, row.payload, channel, surface);
      } else if (row.kind === 'error') {
        insertLegacyErrors(stmts, { ...row, installation: installId }, row.payload, channel, surface);
      }
    }
    return valid.map(r => r.id);
  });

  if (!acknowledged) return json(response, 403);
  return json(response, 200, { acknowledged });
}

const publicServer = createServer(
  { requestTimeout: 10_000, headersTimeout: 6000, connectionsCheckingInterval: 1000 },
  async (request, response) => {
    if (request.url === '/health' && request.method === 'GET') {
      return json(response, 200, { ok: true, schemaVersion: 3 });
    }
    if (request.url !== '/v2/events' && request.url !== '/v1/batches') {
      return json(response, 404);
    }
    if (request.method !== 'POST') return json(response, 405);
    const hash = tokenHash(request);
    if (!hash) return json(response, 401);
    if (!rateAllowed(hash)) {
      response.setHeader('retry-after', '30');
      return json(response, 429);
    }
    try {
      if (Number(request.headers['content-length']) > 256 * 1024) {
        response.setHeader('connection', 'close');
        return json(response, 413);
      }
      const body = await readJson(request);
      if (request.url === '/v2/events') return handleV2Events(request, response, hash, body);
      return handleV1Batches(request, response, hash, body);
    } catch (error) {
      if (error instanceof RangeError && error.message === 'body limit') {
        response.setHeader('connection', 'close');
        return json(response, 413);
      }
      if (error instanceof SyntaxError || error instanceof TypeError || error instanceof RangeError) {
        return json(response, 400);
      }
      console.error('Insights request failed:', error.code || error.name, error.message);
      return json(response, 503);
    }
  }
);

const adminServer = createServer((request, response) => {
  if (request.method !== 'GET') return json(response, 405);
  const url = new URL(request.url, 'http://localhost');
  try {
    if (url.pathname === '/') return adminPage(response);
    if (url.pathname === '/dashboard') return json(response, 200, getDashboard(db, url.searchParams));
    if (url.pathname === '/archive') {
      return json(response, 200, {
        kpi: db.prepare('SELECT * FROM daily_kpi ORDER BY day DESC LIMIT 1000').all(),
        routes: db.prepare('SELECT * FROM daily_routes ORDER BY day DESC LIMIT 1000').all(),
        errors: db.prepare('SELECT * FROM daily_errors ORDER BY day DESC LIMIT 1000').all(),
      });
    }
    const issueMatch = /^\/issue\/([a-f0-9]{8,32})$/i.exec(url.pathname);
    if (issueMatch) return json(response, 200, getIssueDetail(db, issueMatch[1].toLowerCase()));

    const taskMatch = /^\/task\/([0-9a-f-]{36})$/i.exec(url.pathname);
    if (taskMatch) return json(response, 200, getTaskDetail(db, taskMatch[1].toLowerCase()));

    const instMatch = /^\/installation\/([a-f0-9]{32})$/i.exec(url.pathname);
    if (instMatch) return json(response, 200, getInstallationDetail(db, instMatch[1].toLowerCase()));

    return json(response, 404);
  } catch (error) {
    if (error instanceof RangeError) return json(response, 400, { error: error.message });
    console.error('Insights admin request failed:', error.code || error.name, error.message);
    return json(response, 503);
  }
});

// Run daily retention rollup once at startup and every 12 hours
runRetentionAndRollup(db);
setInterval(() => {
  try { runRetentionAndRollup(db); }
  catch (err) { console.error('Insights retention failed:', err.message); }
}, 12 * 60 * 60 * 1000).unref();

publicServer.listen(port, process.env.INSIGHTS_BIND || '127.0.0.1');
const adminSocket = process.env.INSIGHTS_ADMIN_SOCKET;
if (adminSocket) {
  try { unlinkSync(adminSocket); }
  catch (error) { if (error.code !== 'ENOENT') throw error; }
  adminServer.listen(adminSocket, () => chmodSync(adminSocket, 0o600));
} else {
  adminServer.listen(Number(process.env.INSIGHTS_ADMIN_PORT || 8081), '127.0.0.1');
}
