import { createHash, timingSafeEqual } from 'node:crypto';
import { chmodSync, unlinkSync } from 'node:fs';
import { createServer } from 'node:http';
import {
  CURRENT_SCHEMA_VERSION,
  NON_FATAL_CRASH_SOURCES,
  NON_WORK_STATUSES,
  computeSucceededItems,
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

function recordIngest(statusCode, acceptedCount = 0, rejectedCount = 0) {
  try {
    const hour = new Date().toISOString().slice(0, 13);
    stmts.recordIngestMetric.run(hour, statusCode, acceptedCount, rejectedCount);
  } catch { /* best-effort telemetry */ }
}

function ingestJson(response, status, value, acceptedCount = 0, rejectedCount = 0) {
  recordIngest(status, acceptedCount, rejectedCount);
  return json(response, status, value);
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

const PLACEHOLDER_CAMERAS = new Set(['unknown', 'n/a', 'none', 'null', 'default', 'generic', '-']);
const UPDATE_ACTIONS = new Set([
  'check_failed',
  'prompted',
  'skipped',
  'download_started',
  'download_failed',
  'download_cancelled',
  'install_launched',
  'install_deferred',
  'install_failed',
  'updated',
]);

function optCamera(value) {
  if (value == null || value === '') return null;
  if (typeof value !== 'string') return null;
  const trimmed = value.trim().slice(0, 48);
  if (!trimmed || PLACEHOLDER_CAMERAS.has(trimmed.toLowerCase())) return null;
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

const RE_NOISE_FALLBACK = /no fallback|remux selected|No backend selected|conversion owner not selected/i;
const SKIP_EMPTY_TASK_STATUSES = new Set(['NoWork', 'PreparationFailed', 'CancelledBeforeWork']);

function clampEventDate(rawIso) {
  let parsedDate = new Date(rawIso);
  if (Number.isNaN(parsedDate.getTime())) return null;
  const nowMs = Date.now();
  if (parsedDate.getTime() > nowMs + 10 * 60_000 || parsedDate.getTime() < nowMs - 365 * 86_400_000) {
    parsedDate = new Date(nowMs);
  }
  return parsedDate;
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
  const parsedDate = clampEventDate(raw.occurredAt);
  if (!parsedDate) {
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
    const sessionId = typeof raw.sessionId === 'string' && RE_GUID.test(raw.sessionId)
      ? raw.sessionId.toLowerCase()
      : eventId;
    return {
      ok: true,
      id: eventId,
      event: {
        eventId, sessionId, type, occurredAt, day, version, channel, surface,
        prevVersion: optToken(raw.prevVersion, 64),
        startupMs: raw.startupMs != null ? nonNegInt(raw.startupMs, 0, 600_000) : null,
        uncleanPrevExit: raw.uncleanPrevExit === true ? 1 : 0,
        os: optText(raw.os, 64),
        osBuild: optToken(raw.osBuild, 32),
        arch: optToken(raw.arch, 16),
        distribution: optToken(raw.distribution, 32),
        gpuVendor: optToken(raw.gpuVendor, 32),
        gpuModel: optText(raw.gpuModel, 96),
        gpuDriver: optToken(raw.gpuDriver, 48),
        hwEncodersMask: raw.hwEncodersMask != null ? nonNegInt(raw.hwEncodersMask, 0, 0xFFFFFFFF) : null,
        locale: optToken(raw.locale, 24),
        appLanguage: optToken(raw.appLanguage, 24),
        ramBucket: optToken(raw.ramBucket, 24),
        cpuBucket: optToken(raw.cpuBucket, 24),
        settingsJson: surface === 'Cli' ? null : sanitizeJsonObject(raw.settingsSnapshot, 16, 1024),
      },
    };
  }

  if (type === 'task_completed') {
    const taskId = typeof raw.taskId === 'string' && RE_GUID.test(raw.taskId)
      ? raw.taskId.toLowerCase()
      : eventId;
    const operation = normalizeOperation(raw.operation);
    let routes = Array.isArray(raw.routes) ? raw.routes.slice(0, 128).map(r => {
      const rOp = normalizeOperation(r?.operation || operation);
      const rLive = nonNegInt(r?.liveCount ?? r?.exported);
      const rImg = nonNegInt(r?.imageCount ?? r?.images);
      const rVid = nonNegInt(r?.videoCount ?? r?.videos);
      const rSucceeded = r?.succeededItems != null
        ? nonNegInt(r.succeededItems)
        : computeSucceededItems(rOp, rLive, rImg, rVid);
      return {
        operation: rOp,
        sourceProtocol: optToken(r?.sourceProtocol ?? r?.source, 48),
        targetProtocol: optToken(r?.targetProtocol ?? r?.target, 48),
        requestedFormat: optToken(r?.requestedFormat ?? r?.format, 48),
        actualFormat: optToken(r?.actualFormat, 48),
        cameraModel: optCamera(r?.cameraModel ?? r?.camera),
        selectedEncoder: optText(r?.selectedEncoder, 64),
        succeededItems: rSucceeded,
        liveCount: rLive,
        imageCount: rImg,
        videoCount: rVid,
        failedCount: nonNegInt(r?.failedCount ?? r?.failed),
        cancelledCount: nonNegInt(r?.cancelledCount ?? r?.cancelled),
        skippedCount: nonNegInt(r?.skippedCount ?? r?.skipped),
        unsupportedCount: nonNegInt(r?.unsupportedCount ?? r?.unsupported),
        notNeededCount: nonNegInt(r?.notNeededCount ?? r?.notNeeded),
        avgDurationMs: nonNegInt(r?.avgDurationMs),
      };
    }) : [];

    let totalItems = nonNegInt(raw.totalItems);
    let liveCount = nonNegInt(raw.liveCount);
    let imageCount = nonNegInt(raw.imageCount);
    let videoCount = nonNegInt(raw.videoCount);
    let failedCount = nonNegInt(raw.failedCount);
    let cancelledCount = nonNegInt(raw.cancelledCount);
    let skippedCount = nonNegInt(raw.skippedCount);
    let unsupportedCount = nonNegInt(raw.unsupportedCount);
    let notNeededCount = nonNegInt(raw.notNeededCount);
    let succeededItems;

    // Self-heal older 3.0.0-beta.2 EditSave tasks that emitted both an EditSave route and an inner Merge route
    if (operation === 'EditSave' && routes.length === 2) {
      const editRoute = routes.find(r => r.operation === 'EditSave');
      const mergeRoute = routes.find(r => r.operation === 'Merge');
      if (editRoute && mergeRoute) {
        editRoute.sourceProtocol = editRoute.sourceProtocol || mergeRoute.sourceProtocol;
        editRoute.targetProtocol = editRoute.targetProtocol || mergeRoute.targetProtocol;
        editRoute.requestedFormat = editRoute.requestedFormat || mergeRoute.requestedFormat;
        editRoute.actualFormat = editRoute.actualFormat || mergeRoute.actualFormat;
        editRoute.cameraModel = editRoute.cameraModel || mergeRoute.cameraModel;
        editRoute.selectedEncoder = editRoute.selectedEncoder || mergeRoute.selectedEncoder;
        if (!editRoute.avgDurationMs && mergeRoute.avgDurationMs) {
          editRoute.avgDurationMs = mergeRoute.avgDurationMs;
        }
        const editTotal = editRoute.succeededItems + editRoute.failedCount + editRoute.cancelledCount +
          editRoute.skippedCount + editRoute.unsupportedCount + editRoute.notNeededCount;
        if (editTotal === 0) {
          editRoute.succeededItems = mergeRoute.succeededItems;
          editRoute.liveCount = mergeRoute.liveCount;
          editRoute.imageCount = mergeRoute.imageCount;
          editRoute.videoCount = mergeRoute.videoCount;
          editRoute.failedCount = mergeRoute.failedCount;
          editRoute.cancelledCount = mergeRoute.cancelledCount;
          editRoute.skippedCount = mergeRoute.skippedCount;
          editRoute.unsupportedCount = mergeRoute.unsupportedCount;
          editRoute.notNeededCount = mergeRoute.notNeededCount;
        }
        routes = [editRoute];
        liveCount = editRoute.liveCount;
        imageCount = editRoute.imageCount;
        videoCount = editRoute.videoCount;
        failedCount = editRoute.failedCount;
        cancelledCount = editRoute.cancelledCount;
        skippedCount = editRoute.skippedCount;
        unsupportedCount = editRoute.unsupportedCount;
        notNeededCount = editRoute.notNeededCount;
        succeededItems = editRoute.succeededItems;
        totalItems = succeededItems + failedCount + cancelledCount + skippedCount + unsupportedCount + notNeededCount;
      }
    }

    if (succeededItems === undefined) {
      if (raw.succeededItems != null) {
        succeededItems = nonNegInt(raw.succeededItems);
      } else if (routes.length > 0) {
        succeededItems = routes.reduce((acc, r) => acc + r.succeededItems, 0);
      } else {
        succeededItems = computeSucceededItems(operation, liveCount, imageCount, videoCount);
      }
    }

    // Self-heal older 3.0.0-beta.2 Split tasks whose totalItems summed imageCount + videoCount
    if (raw.succeededItems == null && operation === 'Split' && liveCount === 0 && imageCount > 0 && videoCount > 0) {
      const sumWithOutputs = imageCount + videoCount + failedCount + cancelledCount;
      const sumWithAll = sumWithOutputs + skippedCount + unsupportedCount + notNeededCount;
      if (totalItems === sumWithOutputs || totalItems === sumWithAll) {
        totalItems = Math.max(imageCount, videoCount) + failedCount + cancelledCount + skippedCount + unsupportedCount + notNeededCount;
      }
    }

    const scanIssuesJson = sanitizeJsonObject(raw.scanIssues, 32, 2048);
    const editFeaturesMask = raw.editFeaturesMask != null ? nonNegInt(raw.editFeaturesMask, 0, 0xFFFF) : null;
    const mediaSampleJson = sanitizeJsonObject(raw.mediaSample, 16, 1024);
    return {
      ok: true,
      id: eventId,
      event: {
        eventId, taskId, type, occurredAt, day, version, channel, surface, operation,
        selection: optToken(raw.selection, 32) || 'Unknown',
        taskStatus: optToken(raw.taskStatus, 32) || 'Completed',
        durationMs: nonNegInt(raw.durationMs),
        totalItems,
        succeededItems,
        liveCount,
        imageCount,
        videoCount,
        failedCount,
        cancelledCount,
        skippedCount,
        unsupportedCount,
        notNeededCount,
        remuxCount: nonNegInt(raw.remuxCount),
        reencodeCount: nonNegInt(raw.reencodeCount),
        hdrDegradedCount: nonNegInt(raw.hdrDegradedCount),
        hwFallbackCount: nonNegInt(raw.hwFallbackCount),
        scanIssuesJson,
        editFeaturesMask,
        mediaSampleJson,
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
    const rawFallback = optText(raw.fallbackReason, 128);
    const fallbackReason = rawFallback && !RE_NOISE_FALLBACK.test(rawFallback) ? rawFallback : null;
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
        fallbackReason,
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

  if (type === 'update_event') {
    const action = optToken(raw.action, 32);
    if (!action || !UPDATE_ACTIONS.has(action)) return { ok: false, id: eventId };
    return {
      ok: true,
      id: eventId,
      event: {
        eventId, type, occurredAt, day, version, channel, surface,
        action,
        targetVersion: optToken(raw.targetVersion, 64),
        errorCode: optToken(raw.errorCode, 64),
        nativeCode: optToken(raw.nativeCode, 64),
      },
    };
  }

  return { ok: false, id: eventId };
}

function handleV2Events(request, response, hash, body) {
  if (typeof body?.installation !== 'string' || !RE_INSTALL.test(body.installation) ||
      !Array.isArray(body.events) || body.events.length < 1 || body.events.length > 64) {
    return ingestJson(response, 400);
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
    return ingestJson(response, 200, { accepted: [], rejected }, 0, rejected.length);
  }

  const first = valid[0];
  const accepted = transaction(db, () => {
    if (!verifyOwner(installId, hash, first.occurredAt, first.version, first.channel, first.surface)) {
      return null;
    }
    if (region) {
      stmts.updateInstallRegion.run(region.country, region.subdivision, installId);
    }

    const ack = [];
    for (const ev of valid) {
      stmts.touchInstall.run(ev.occurredAt, ev.version, ev.channel, ev.surface, installId);
      stmts.upsertDailyActive.run(ev.day, installId, ev.version, ev.channel, ev.surface);

      if (ev.type === 'session_start') {
        stmts.insertSession.run(
          ev.sessionId, installId, ev.occurredAt, now, ev.day, ev.version, ev.prevVersion,
          ev.channel, ev.surface, ev.startupMs, ev.uncleanPrevExit
        );
        stmts.updateInstallEnv.run({
          os: ev.os,
          osBuild: ev.osBuild,
          arch: ev.arch,
          surface: ev.surface,
          distribution: ev.distribution,
          gpuVendor: ev.gpuVendor,
          gpuModel: ev.gpuModel,
          gpuDriver: ev.gpuDriver,
          hwEncodersMask: ev.hwEncodersMask,
          locale: ev.locale,
          appLanguage: ev.appLanguage,
          ramBucket: ev.ramBucket,
          cpuBucket: ev.cpuBucket,
          settingsJson: ev.settingsJson,
          occurredAt: ev.occurredAt,
          id: installId,
        });
      } else if (ev.type === 'task_completed') {
        const skipEmptyNonWork = SKIP_EMPTY_TASK_STATUSES.has(ev.taskStatus) &&
          ev.totalItems === 0 && ev.routes.length === 0 && !ev.scanIssuesJson;
        if (!skipEmptyNonWork) {
          const res = stmts.insertTask.run(
            ev.taskId, installId, ev.occurredAt, now, ev.day, ev.version, ev.channel, ev.surface,
            ev.operation, ev.selection, ev.taskStatus, ev.durationMs, ev.totalItems, ev.succeededItems,
            ev.liveCount, ev.imageCount, ev.videoCount, ev.failedCount, ev.cancelledCount,
            ev.skippedCount, ev.unsupportedCount, ev.notNeededCount,
            ev.remuxCount, ev.reencodeCount, ev.hdrDegradedCount, ev.hwFallbackCount,
            ev.scanIssuesJson, ev.editFeaturesMask, ev.mediaSampleJson
          );
          if (res.changes > 0) {
            for (const r of ev.routes) {
              stmts.insertRoute.run(
                ev.taskId, ev.day, ev.version, ev.channel, r.operation,
                r.sourceProtocol, r.targetProtocol, r.requestedFormat, r.actualFormat,
                r.cameraModel, r.selectedEncoder,
                r.succeededItems, r.liveCount, r.imageCount, r.videoCount, r.failedCount, r.cancelledCount,
                r.skippedCount, r.unsupportedCount, r.notNeededCount, r.avgDurationMs
              );
            }
            if (!NON_WORK_STATUSES.includes(ev.taskStatus)) {
              stmts.incInstallTasks.run(installId);
            }
          }
        }
      } else if (ev.type === 'error_occurred') {
        if (ev.errorCode !== 'HardwareFallback') {
          const res = stmts.insertError.run(
            ev.eventId, ev.taskId, installId, ev.occurredAt, now, ev.day, ev.version, ev.channel, ev.surface,
            ev.operation, ev.stage, ev.subStage, ev.category, ev.exceptionType, ev.errorCode, ev.nativeCode, ev.hresult,
            ev.fingerprint, ev.stackSummary, ev.sourceProtocol, ev.targetProtocol, ev.requestedFormat,
            ev.selectedEncoder, ev.fallbackReason, ev.cameraModel, ev.mediaProfileJson, ev.occurrences
          );
          if (res.changes > 0) {
            stmts.incInstallErrors.run(ev.occurrences, installId);
          }
        }
      } else if (ev.type === 'crash_reported') {
        const res = stmts.insertCrash.run(
          ev.eventId, installId, ev.occurredAt, now, ev.day, ev.version, ev.channel, ev.surface,
          ev.crashSource, ev.exceptionType, ev.hresult, ev.fingerprint, ev.stackSummary,
          ev.activeOperation, ev.uptimeSec
        );
        if (res.changes > 0 && !NON_FATAL_CRASH_SOURCES.has(ev.crashSource)) {
          stmts.incInstallCrashes.run(installId);
        }
      } else if (ev.type === 'update_event') {
        stmts.insertUpdateEvent.run(
          ev.eventId, installId, ev.occurredAt, now, ev.day, ev.version, ev.targetVersion,
          ev.channel, ev.surface, ev.action, ev.errorCode, ev.nativeCode
        );
      }
      ack.push(ev.eventId);
    }
    return ack;
  });

  if (!accepted) return ingestJson(response, 403);
  return ingestJson(response, 200, { accepted, rejected }, accepted.length, rejected.length);
}

// Backward-compatible bridge for 3.0.0-beta.1 clients posting to /v1/batches
function handleV1Batches(request, response, hash, body) {
  if (typeof body?.installation !== 'string' || !RE_INSTALL.test(body.installation) ||
      !Array.isArray(body.records) || body.records.length < 1 || body.records.length > 16) {
    return ingestJson(response, 400);
  }
  const installId = body.installation.toLowerCase();
  const now = new Date().toISOString();
  const region = body.region === true ? lookupRegion(request) : null;

  const valid = [];
  for (const r of body.records) {
    if (!r || typeof r.id !== 'string' || !RE_GUID.test(r.id) || typeof r.created !== 'string' || !RE_ISO_DATE.test(r.created)) {
      return ingestJson(response, 400);
    }
    const version = optToken(r.version, 64) || 'unknown';
    const operation = typeof r.operation === 'string' && r.operation.length <= 64 ? r.operation : 'Unknown';
    if (!['active', 'task', 'error'].includes(r.kind)) return ingestJson(response, 400);
    const clampedCreated = clampEventDate(r.created);
    if (!clampedCreated) return ingestJson(response, 400);
    valid.push({
      id: r.id.toLowerCase(),
      created: clampedCreated.toISOString(),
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
    if (!verifyOwner(installId, hash, first.created, first.version, ch, sf)) return null;
    if (region) stmts.updateInstallRegion.run(region.country, region.subdivision, installId);

    for (const row of valid) {
      const channel = inferChannel(row.version);
      const surface = inferSurface(row.operation);
      const day = row.created.slice(0, 10);
      stmts.touchInstall.run(row.created, row.version, channel, surface, installId);
      stmts.upsertDailyActive.run(day, installId, row.version, channel, surface);
      if (row.kind === 'task') {
        insertLegacyTask(stmts, { ...row, installation: installId }, row.payload, channel, surface);
      } else if (row.kind === 'error') {
        insertLegacyErrors(stmts, { ...row, installation: installId }, row.payload, channel, surface);
      }
    }
    return valid.map(r => r.id);
  });

  if (!acknowledged) return ingestJson(response, 403);
  return ingestJson(response, 200, { acknowledged }, acknowledged.length, 0);
}

const publicServer = createServer(
  { requestTimeout: 10_000, headersTimeout: 6000, connectionsCheckingInterval: 1000 },
  async (request, response) => {
    if (request.url === '/health' && request.method === 'GET') {
      return json(response, 200, { ok: true, schemaVersion: CURRENT_SCHEMA_VERSION });
    }
    if (request.url !== '/v2/events' && request.url !== '/v1/batches') {
      return json(response, 404);
    }
    if (request.method !== 'POST') return json(response, 405);
    const hash = tokenHash(request);
    if (!hash) return ingestJson(response, 401);
    if (!rateAllowed(hash)) {
      response.setHeader('retry-after', '30');
      return ingestJson(response, 429);
    }
    try {
      if (Number(request.headers['content-length']) > 256 * 1024) {
        response.setHeader('connection', 'close');
        return ingestJson(response, 413);
      }
      const body = await readJson(request);
      if (request.url === '/v2/events') return handleV2Events(request, response, hash, body);
      return handleV1Batches(request, response, hash, body);
    } catch (error) {
      if (error instanceof RangeError && error.message === 'body limit') {
        response.setHeader('connection', 'close');
        return ingestJson(response, 413);
      }
      if (error instanceof SyntaxError || error instanceof TypeError || error instanceof RangeError) {
        return ingestJson(response, 400);
      }
      console.error('Insights request failed:', error.code || error.name, error.message);
      return ingestJson(response, 503);
    }
  }
);

const adminServer = createServer((request, response) => {
  if (request.method !== 'GET') return json(response, 405);
  const url = new URL(request.url, 'http://localhost');
  try {
    if (url.pathname === '/') return adminPage(response);
    if (url.pathname === '/dashboard') return json(response, 200, getDashboard(db, url.searchParams));
    if (url.pathname === '/ingest-health') {
      const cutoff24h = new Date(Date.now() - 24 * 3600_000).toISOString().slice(0, 13);
      const byStatus = db.prepare(`
        SELECT status_code AS statusCode, sum(requests) AS requests, sum(accepted) AS accepted, sum(rejected) AS rejected
        FROM ingest_metrics WHERE hour >= ? GROUP BY status_code ORDER BY status_code
      `).all(cutoff24h);
      const hourly = db.prepare(`
        SELECT hour, sum(requests) AS requests, sum(accepted) AS accepted, sum(rejected) AS rejected,
          sum(CASE WHEN status_code >= 400 THEN requests ELSE 0 END) AS errors
        FROM ingest_metrics WHERE hour >= ? GROUP BY hour ORDER BY hour DESC
      `).all(cutoff24h);
      const lastReceived = db.prepare(`
        SELECT max(ts) AS lastReceived FROM (
          SELECT max(received_at) AS ts FROM tasks
          UNION ALL SELECT max(received_at) AS ts FROM errors
          UNION ALL SELECT max(received_at) AS ts FROM crashes
          UNION ALL SELECT max(received_at) AS ts FROM sessions
          UNION ALL SELECT max(received_at) AS ts FROM update_events
        )
      `).get()?.lastReceived || null;
      return json(response, 200, { ok: true, schemaVersion: CURRENT_SCHEMA_VERSION, lastReceived, byStatus, hourly });
    }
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
