import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { createHash, randomBytes, randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { copyFile, mkdir, mkdtemp, readFile, rm, utimes, writeFile } from 'node:fs/promises';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { CURRENT_SCHEMA_VERSION, compareVersions as dbCompareVersions, normalizeOperation } from './db.mjs';
import { buildWebhookPayload, evaluateAlerts } from './alerts.mjs';
import { getInstallationDetail } from './admin.mjs';
import { compareVersions as statsCompareVersions, query } from './dashboard/stats.mjs';

const root = await mkdtemp(join(tmpdir(), 'lpb-insights-v2-verify-'));
const dbPath = join(root, 'v2.db');
const day = new Date().toISOString().slice(0, 10);
const shiftDay = (d, n) => new Date(Date.parse(d) + n * 86_400_000).toISOString().slice(0, 10);
const directory = fileURLToPath(new URL('.', import.meta.url));
const processes = new Set();

async function freePort() {
  const server = createServer().listen(0, '127.0.0.1');
  await once(server, 'listening');
  const { port } = server.address();
  await new Promise(resolve => server.close(resolve));
  return port;
}

async function start(database = dbPath) {
  const port = await freePort();
  const adminPort = await freePort();
  const env = {
    ...process.env,
    INSIGHTS_DB: database,
    INSIGHTS_BIND: '127.0.0.1',
    INSIGHTS_PORT: String(port),
    INSIGHTS_ADMIN_PORT: String(adminPort),
    INSIGHTS_GEOLITE_CITY: '',
    INSIGHTS_TRUST_CADDY: '0',
  };
  const child = spawn(process.execPath, ['server.mjs'], { cwd: directory, env, stdio: 'inherit' });
  processes.add(child);
  const endpoint = 'http://127.0.0.1:' + port;
  for (let i = 0; i < 80; i++) {
    if (child.exitCode !== null) throw new Error('Collector exited prematurely');
    try {
      const r = await fetch(endpoint + '/health');
      if (r.ok) return { endpoint, admin: 'http://127.0.0.1:' + adminPort, child };
    } catch { /* starting */ }
    await delay(50);
  }
  throw new Error('Collector startup timed out');
}

async function stop(child) {
  if (child.exitCode !== null || child.signalCode !== null) return;
  const exit = once(child, 'exit');
  child.kill();
  await exit;
}

try {
  // 0. Unit checks: SemVer comparator, ExportGif normalization, regression logic, and dashboard pure helpers
  assert.equal(CURRENT_SCHEMA_VERSION, 6);
  assert.equal(normalizeOperation('exportgif'), 'ExportGif');
  const unsortedVersions = [
    'unknown', '2.2.1', '3.0.0.0', '3.0.0-beta.1', '3.0.0-alpha.9',
    '3.0.0-beta.10', '3.0.0-beta.2', '3.0.0-rc.1', '3.0.0',
  ];
  const expectedVersions = [
    '3.0.0', '3.0.0-rc.1', '3.0.0-beta.10', '3.0.0-beta.2', '3.0.0-beta.1',
    '3.0.0-alpha.9', '2.2.1', '3.0.0.0', 'unknown',
  ];
  assert.deepEqual([...unsortedVersions].sort(dbCompareVersions), expectedVersions);
  assert.deepEqual([...unsortedVersions].sort(statsCompareVersions), expectedVersions);

  // Verify pure helpers inside dashboard/pages.js
  const pagesSource = await readFile(join(directory, 'dashboard', 'pages.js'), 'utf8');
  const helpers = new Function(
    pagesSource + '\nreturn { cmpVer, isFormatMismatch, isDiscreteGpu, osBucket, opname, classifyIssueState };',
  )();
  assert.deepEqual([...unsortedVersions].sort(helpers.cmpVer), expectedVersions);
  assert.equal(helpers.opname('ExportGif'), '导出 GIF');
  assert.equal(helpers.opname('ExportVideo'), '导出视频');
  assert.equal(helpers.opname('Cover'), '更换封面');
  assert.equal(helpers.isFormatMismatch('JpegMp4', 'Jpeg'), false);
  assert.equal(helpers.isFormatMismatch('JpegMp4', 'Jpeg-Mp4'), false);
  assert.equal(helpers.isFormatMismatch('AppleJpegMov', 'Jpeg-Mov'), false);
  assert.equal(helpers.isFormatMismatch('AppleJpegMov', 'Jpeg'), false);
  assert.equal(helpers.isFormatMismatch('HeicMp4H265', 'Heic'), false);
  assert.equal(helpers.isFormatMismatch('HeicMp4H265', 'Heic-Mp4'), false);
  assert.equal(helpers.isFormatMismatch('AppleHeicMov', 'Heic-Mov'), false);
  assert.equal(helpers.isFormatMismatch('VivoJpegMp4', 'Jpeg-Mp4'), false);
  assert.equal(helpers.isFormatMismatch('KeepSource', 'Jpeg'), false);
  assert.equal(helpers.isFormatMismatch('HeicMp4', 'Jpeg'), true);
  assert.equal(helpers.isFormatMismatch('JpegMp4', 'Jpeg-Mov'), true);
  assert.equal(helpers.isDiscreteGpu({ gpu_vendor: 'NVIDIA', gpu_model: 'RTX 4070' }), true);
  assert.equal(helpers.isDiscreteGpu({ gpu_vendor: 'AMD', gpu_model: 'AMD Radeon(TM) Graphics' }), false);
  assert.equal(helpers.isDiscreteGpu({ gpu_vendor: 'AMD', gpu_model: 'AMD Radeon RX 7800 XT' }), true);
  assert.equal(helpers.isDiscreteGpu({ gpu_vendor: 'Intel', gpu_model: 'Intel Arc A770' }), true);
  assert.equal(helpers.isDiscreteGpu({ gpu_vendor: 'Intel', gpu_model: 'Intel UHD Graphics 770' }), false);
  assert.equal(helpers.isDiscreteGpu({ gpu_vendor: 'Software', gpu_model: 'Microsoft Basic Render Driver' }), false);
  assert.equal(helpers.osBucket({ os_build: '26100' }), 'Windows 11 24H2+');
  assert.equal(helpers.osBucket({ os_build: '22631' }), 'Windows 11 22H2/23H2');
  assert.equal(helpers.osBucket({ os_build: '22000' }), 'Windows 11 21H2');
  assert.equal(helpers.osBucket({ os_build: '19045' }), 'Windows 10');

  // Fix A2: verRegression direction & triage regression unit checks
  const verChain = ['3.0.1', '3.0.0', '3.0.0-beta.2', '3.0.0-beta.1'];
  // Continuous v1 -> v2 (1 day gap) even when newer v3 exists MUST NOT be reg
  assert.deepEqual(
    helpers.classifyIssueState({
      first: day, firstKnown: shiftDay(day, -2), prevDay: shiftDay(day, -1),
      prevVersions: ['3.0.0-beta.1'], curVersions: ['3.0.0-beta.2'],
      from: day, allVersions: verChain, triage: null,
    }),
    { stKey: 'on', confirmedReg: false },
  );
  // Skipped clean intermediate version (beta.1 -> 3.0.0 skipping beta.2) MUST be reg
  assert.deepEqual(
    helpers.classifyIssueState({
      first: day, firstKnown: shiftDay(day, -2), prevDay: shiftDay(day, -1),
      prevVersions: ['3.0.0-beta.1'], curVersions: ['3.0.0'],
      from: day, allVersions: verChain, triage: null,
    }),
    { stKey: 'reg', confirmedReg: false },
  );
  // Triage marked fixed in 3.0.0, reappearing in 3.0.1 -> confirmed regression
  assert.deepEqual(
    helpers.classifyIssueState({
      first: day, firstKnown: shiftDay(day, -2), prevDay: shiftDay(day, -1),
      prevVersions: ['3.0.0-beta.2'], curVersions: ['3.0.1'],
      from: day, allVersions: verChain, triage: { status: 'fixed', fixed_version: '3.0.0' },
    }),
    { stKey: 'reg', confirmedReg: true },
  );
  console.log('PASS SemVer comparator, A2 regression direction & dashboard helper unit checks');

  // 1. Fresh v6 ingestion + poison-pill isolation + admin drill-down
  const live = await start(dbPath);
  const health = await (await fetch(live.endpoint + '/health')).json();
  assert.deepEqual(health, { ok: true, schemaVersion: 6 });
  const installId = randomBytes(16).toString('hex');
  const token = randomBytes(32).toString('hex');
  const headers = { authorization: `Bearer ${token}`, 'content-type': 'application/json' };
  const now = new Date().toISOString();
  const taskId = randomUUID();
  const heartbeatId = randomUUID();
  const sessionId = randomUUID();
  const errorId = randomUUID();
  const crashId = randomUUID();
  const badId = randomUUID();

  assert.equal((await fetch(live.endpoint + '/dashboard')).status, 404);
  assert.equal((await fetch(live.endpoint + '/v2/events', { method: 'POST', headers: { 'content-type': 'application/json' }, body: '{}' })).status, 401);

  const payload = {
    installation: installId,
    events: [
      { eventId: heartbeatId, type: 'heartbeat', occurredAt: now, appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui' },
      {
        eventId: sessionId, sessionId, type: 'session_start', occurredAt: now, appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
        prevVersion: '3.0.0-beta.1', startupMs: 640, uncleanPrevExit: false,
        os: 'Windows 11 24H2', osBuild: '26100', arch: 'x64', distribution: 'InnoSetup',
        gpuVendor: 'NVIDIA', gpuModel: 'RTX 4070', gpuDriver: '560.94', hwEncodersMask: 3, locale: 'zh-CN', appLanguage: 'zh-Hans',
        ramBucket: '<=8GB', cpuBucket: '<=4c', settingsSnapshot: { hwMode: 'Auto', theme: 'Dark' },
        unknownFutureField: 123,
      },
      {
        eventId: taskId, taskId, type: 'task_completed', occurredAt: now, appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
        operation: 'Merge', selection: 'Explicit', taskStatus: 'PartialFailed', durationMs: 4200,
        totalItems: 10, liveCount: 8, failedCount: 2, remuxCount: 6, reencodeCount: 2, hdrDegradedCount: 1, hwFallbackCount: 1,
        scanIssues: { UnmatchedPhoto: 3 },
        mediaSample: { videoHdr: 'HLG', videoBitDepth: 10, videoCodec: 'Hevc', imageFormat: 'Heic' },
        routes: [{
          operation: 'Merge', sourceProtocol: 'NonLive', targetProtocol: 'GoogleMotionPhotoV2',
          requestedFormat: 'JpegMp4', actualFormat: 'Jpeg', cameraModel: 'Xiaomi 15 Ultra',
          selectedEncoder: 'h264_nvenc', liveCount: 8, failedCount: 2, avgDurationMs: 420,
        }],
      },
      {
        eventId: errorId, taskId, type: 'error_occurred', occurredAt: now, appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
        operation: 'Merge', stage: 'VideoConversion', subStage: 'Encode', category: 'Conversion',
        exceptionType: 'InvalidDataException', errorCode: 'NvencInitFailed', nativeCode: 'LPB_ERR_ENC_42', hresult: '0x80070057',
        stackSummary: 'LivePhotoBox.Media.Video.VideoConverter.ConvertAsync+IL_4a\nLivePhotoBox.Services.LivePhotoMergeRunnerService.Run+IL_12',
        sourceProtocol: 'NonLive', targetProtocol: 'GoogleMotionPhotoV2', requestedFormat: 'JpegMp4',
        selectedEncoder: 'h264_nvenc', fallbackReason: 'NVENC_SESSION_LIMIT', cameraModel: 'Xiaomi 15 Ultra',
        mediaProfile: { imageFormat: 'Heic', videoCodec: 'Hevc', videoBitDepth: 10, videoHdr: 'HLG', videoDurationBucket: '<1.5s', inputSizeBucket: '<2MB' },
        occurrences: 2,
      },
      {
        eventId: crashId, type: 'crash_reported', occurredAt: now, appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
        crashSource: 'UnobservedTask', exceptionType: 'NullReferenceException', hresult: '0x80004003',
        stackSummary: 'LivePhotoBox.ViewModels.EditViewModel.Load+IL_99', activeOperation: 'Editor', uptimeSec: 120,
      },
      { eventId: badId, type: 'heartbeat', occurredAt: '2026-99-99T00:00:00.000Z' },
    ],
  };

  const res = await fetch(live.endpoint + '/v2/events', { method: 'POST', headers, body: JSON.stringify(payload) });
  assert.equal(res.status, 200);
  const receipt = await res.json();
  assert.deepEqual(receipt.accepted, [heartbeatId, sessionId, taskId, errorId, crashId]);
  assert.deepEqual(receipt.rejected, [badId]);

  // Replay is idempotent
  const replay = await (await fetch(live.endpoint + '/v2/events', { method: 'POST', headers, body: JSON.stringify(payload) })).json();
  assert.equal(replay.accepted.length, 5);

  // Check dashboard + drill-downs (Fix A7: UnobservedTask is non-fatal, so kpi.crashes === 0!)
  const dash = await (await fetch(`${live.admin}/dashboard?from=${day}&to=${day}&channel=NonDev`)).json();
  assert.equal(dash.kpi.activeInstallations, 1);
  assert.equal(dash.kpi.tasks, 1);
  assert.equal(dash.kpi.products, 8);
  assert.equal(dash.kpi.failedItems, 2);
  assert.equal(dash.kpi.itemFailRate, 20);
  assert.equal(dash.kpi.crashes, 0);
  assert.equal(dash.kpi.uniqueBugs, 1);
  assert.equal(dash.cameras[0].camera, 'Xiaomi 15 Ultra');
  assert.equal(dash.environments[0].gpuVendor, 'NVIDIA');
  assert.equal(dash.environments[0].ramBucket, '<=8GB');
  assert.equal(dash.environments[0].cpuBucket, '<=4c');
  assert.equal(dash.scanIssues[0].code, 'UnmatchedPhoto');
  assert.equal(dash.versionComparison[0].version, '3.0.0-beta.2');

  const cliOnly = await (await fetch(`${live.admin}/dashboard?from=${day}&to=${day}&channel=NonDev&surface=Cli`)).json();
  assert.equal(cliOnly.cameras.length, 0); // the only task with this phone was GUI
  const older = new Date(Date.parse(now) - 60 * 60_000).toISOString();
  const delayed = { ...payload.events[1], eventId: randomUUID(), sessionId: randomUUID(), occurredAt: older,
    appVersion: '2.9.0', surface: 'Cli', channel: 'Stable', gpuVendor: 'Intel' };
  const delayedReceipt = await (await fetch(live.endpoint + '/v2/events', {
    method: 'POST', headers, body: JSON.stringify({ installation: installId, events: [delayed] }),
  })).json();
  assert.deepEqual(delayedReceipt.accepted, [delayed.eventId]);

  // Newer CLI session_start MUST NOT clobber GUI distribution ('InnoSetup') or settings_json!
  const newerCliTs = new Date(Date.parse(now) + 5_000).toISOString();
  const cliNewer = {
    eventId: randomUUID(), type: 'session_start', occurredAt: newerCliTs,
    appVersion: '3.0.0', channel: 'Stable', surface: 'Cli',
    prevVersion: '3.0.0-beta.2', startupMs: 120, uncleanPrevExit: false,
    distribution: 'CliPortable', appLanguage: 'en-US', settingsSnapshot: { hwMode: 'CpuOnly' },
  };
  const cliNewerRes = await (await fetch(live.endpoint + '/v2/events', {
    method: 'POST', headers, body: JSON.stringify({ installation: installId, events: [cliNewer] }),
  })).json();
  assert.deepEqual(cliNewerRes.accepted, [cliNewer.eventId]);

  const lateReader = new DatabaseSync(dbPath, { readOnly: true });
  try {
    const obs = lateReader.prepare(
      'SELECT first_seen,last_seen,last_version,surface,distribution,cli_distribution,gpu_vendor,gpu_driver,app_language,settings_json,total_crashes FROM installations WHERE id=?',
    ).get(installId);
    assert.equal(obs.first_seen, older);
    assert.equal(obs.last_seen, newerCliTs);
    assert.equal(obs.distribution, 'InnoSetup'); // GUI distribution protected!
    assert.equal(obs.cli_distribution, 'CliPortable'); // CLI distribution stored separately!
    assert.match(obs.settings_json, /"hwMode":"Auto"/); // GUI settings protected!
    assert.equal(obs.gpu_vendor, 'NVIDIA');
    assert.equal(obs.gpu_driver, '560.94');
    assert.equal(obs.app_language, 'zh-Hans');
    assert.equal(obs.total_crashes, 0); // UnobservedTask is non-fatal!
    // Fix A6: Multi-surface AND multi-version daily_active coexist on same day
    const activeRows = lateReader.prepare('SELECT surface, version FROM daily_active WHERE day=? AND installation_id=? ORDER BY surface, version').all(day, installId);
    assert.ok(activeRows.some(r => r.surface === 'Gui' && r.version === '3.0.0-beta.2'));
    assert.ok(activeRows.some(r => r.surface === 'Cli' && r.version === '2.9.0'));
    assert.ok(activeRows.some(r => r.surface === 'Cli' && r.version === '3.0.0'));
  } finally { lateReader.close(); }

  // 1b. Self-healing & schema v6 behaviors: Split succeeded_items, ExportGif, EditSave 2-route dedupe + editFeaturesMask,
  //     HardwareFallback suppression, noisy fallbackReason cleanup, Unknown camera filter, clock skew clamping,
  //     non-work filtering, update_event, same-day GUI upgrade (v1->v2) daily_active preservation, ingest_metrics
  const splitTaskId = randomUUID();
  const editSaveTaskId = randomUUID();
  const gifTaskId = randomUUID();
  const noWorkTaskId = randomUUID();
  const scanBlockedTaskId = randomUUID();
  const hwFallbackErrId = randomUUID();
  const noisyFallbackErrId = randomUUID();
  const futureHbId = randomUUID();
  const fatalCrashId = randomUUID();
  const updatePromptId = randomUUID();
  const updateDoneId = randomUUID();
  const badUpdateId = randomUUID();
  const upgradeSessionId = randomUUID();
  const futureIso = new Date(Date.now() + 30 * 86_400_000).toISOString();

  const v5BatchRes = await fetch(live.endpoint + '/v2/events', {
    method: 'POST',
    headers,
    body: JSON.stringify({
      installation: installId,
      events: [
        // Old-client Split task omitting succeededItems with double-counted totalItems (5+5+1=11)
        {
          eventId: splitTaskId, taskId: splitTaskId, type: 'task_completed', occurredAt: now,
          appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
          operation: 'Split', selection: 'Explicit', taskStatus: 'PartialFailed', durationMs: 1200,
          totalItems: 11, liveCount: 0, imageCount: 5, videoCount: 5, failedCount: 1,
          routes: [{
            operation: 'Split', sourceProtocol: 'AppleLivePhoto', targetProtocol: null,
            cameraModel: 'iPhone 16 Pro', liveCount: 0, imageCount: 5, videoCount: 5, failedCount: 1, avgDurationMs: 200,
          }],
        },
        // Old-client EditSave task emitting 2 duplicate routes + editFeaturesMask
        {
          eventId: editSaveTaskId, taskId: editSaveTaskId, type: 'task_completed', occurredAt: now,
          appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
          operation: 'EditSave', selection: 'Explicit', taskStatus: 'Completed', durationMs: 800,
          totalItems: 2, liveCount: 2, failedCount: 0, remuxCount: 0, reencodeCount: 1,
          editFeaturesMask: 0b00010011, // CoverChange (bit 0) | Trim (bit 1) | FrameEdits (bit 4)
          routes: [
            {
              operation: 'Merge', sourceProtocol: 'GoogleMotionPhotoV2', targetProtocol: 'GoogleMotionPhotoV2',
              requestedFormat: 'JpegMp4', actualFormat: 'Jpeg', cameraModel: 'Pixel 9 Pro',
              selectedEncoder: 'h264_nvenc', liveCount: 1, failedCount: 0, avgDurationMs: 500,
            },
            {
              operation: 'EditSave', sourceProtocol: null, targetProtocol: 'GoogleMotionPhotoV2',
              requestedFormat: null, actualFormat: null, cameraModel: null,
              selectedEncoder: null, liveCount: 1, failedCount: 0, avgDurationMs: 0,
            },
          ],
        },
        // ExportGif task with placeholder "Unknown" camera -> must be filtered to null!
        {
          eventId: gifTaskId, taskId: gifTaskId, type: 'task_completed', occurredAt: now,
          appVersion: '3.0.0', channel: 'Stable', surface: 'Cli',
          operation: 'exportgif', selection: 'Explicit', taskStatus: 'Completed', durationMs: 600,
          totalItems: 2, succeededItems: 2, imageCount: 2,
          routes: [{ operation: 'exportgif', cameraModel: 'Unknown', selectedEncoder: 'ProjectIsoBmffStreamRemux', succeededItems: 2, imageCount: 2, avgDurationMs: 300 }],
        },
        // Empty NoWork task -> acked, NOT inserted
        {
          eventId: noWorkTaskId, taskId: noWorkTaskId, type: 'task_completed', occurredAt: now,
          appVersion: '3.0.0', channel: 'Stable', surface: 'Gui',
          operation: 'Merge', taskStatus: 'NoWork', totalItems: 0,
        },
        // ScanBlocked with scanIssues -> inserted for scanIssues, excluded from work KPIs
        {
          eventId: scanBlockedTaskId, taskId: scanBlockedTaskId, type: 'task_completed', occurredAt: now,
          appVersion: '3.0.0', channel: 'Stable', surface: 'Gui',
          operation: 'Merge', taskStatus: 'ScanBlocked', totalItems: 0,
          scanIssues: { DuplicateFile: 4 },
        },
        // Old-client HardwareFallback error -> acked, NOT inserted
        {
          eventId: hwFallbackErrId, type: 'error_occurred', occurredAt: now,
          appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
          operation: 'Merge', stage: 'VideoConversion', category: 'Conversion',
          errorCode: 'HardwareFallback', occurrences: 3,
        },
        // Error with noisy fallbackReason -> fallback_reason stripped to null
        {
          eventId: noisyFallbackErrId, type: 'error_occurred', occurredAt: now,
          appVersion: '3.0.0', channel: 'Stable', surface: 'Gui',
          operation: 'Merge', stage: 'Mux', category: 'Mux',
          errorCode: 'MuxFailed', fallbackReason: 'No fallback: remux selected', cameraModel: 'N/A', occurrences: 1,
        },
        // Future clock-skewed heartbeat -> clamped to today
        {
          eventId: futureHbId, type: 'heartbeat', occurredAt: futureIso,
          appVersion: '3.0.0', channel: 'Stable', surface: 'Gui',
        },
        // Same-day GUI upgrade session_start 3.0.0-beta.2 -> 3.0.0
        {
          eventId: upgradeSessionId, sessionId: upgradeSessionId, type: 'session_start', occurredAt: now,
          appVersion: '3.0.0', channel: 'Stable', surface: 'Gui',
          prevVersion: '3.0.0-beta.2', startupMs: 480, uncleanPrevExit: true,
        },
        // Fatal crash (Dispatcher) on 3.0.0 to verify fatal vs non-fatal separation
        {
          eventId: fatalCrashId, type: 'crash_reported', occurredAt: now,
          appVersion: '3.0.0', channel: 'Stable', surface: 'Gui',
          crashSource: 'Dispatcher', exceptionType: 'InvalidOperationException', hresult: '0x80131509', uptimeSec: 45,
        },
        // Update events (valid + invalid action rejected cleanly)
        {
          eventId: updatePromptId, type: 'update_event', occurredAt: now,
          appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
          action: 'prompted', targetVersion: '3.0.0',
        },
        {
          eventId: updateDoneId, type: 'update_event', occurredAt: now,
          appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
          action: 'updated', targetVersion: '3.0.0',
        },
        {
          eventId: badUpdateId, type: 'update_event', occurredAt: now,
          appVersion: '3.0.0', channel: 'Stable', surface: 'Gui',
          action: 'bogus_action', targetVersion: '3.0.1',
        },
      ],
    }),
  });
  assert.equal(v5BatchRes.status, 200);
  const v5Receipt = await v5BatchRes.json();
  assert.equal(v5Receipt.accepted.length, 12);
  assert.deepEqual(v5Receipt.rejected, [badUpdateId]);

  const v5Check = new DatabaseSync(dbPath, { readOnly: true });
  try {
    const splitRow = v5Check.prepare('SELECT total_items, succeeded_items, image_count, video_count FROM tasks WHERE task_id=?').get(splitTaskId);
    assert.deepEqual({ ...splitRow }, { total_items: 6, succeeded_items: 5, image_count: 5, video_count: 5 });
    const splitRouteRow = v5Check.prepare('SELECT succeeded_items FROM task_routes WHERE task_id=?').get(splitTaskId);
    assert.equal(splitRouteRow.succeeded_items, 5);

    const editRow = v5Check.prepare('SELECT total_items, succeeded_items, live_count, edit_features_mask FROM tasks WHERE task_id=?').get(editSaveTaskId);
    assert.deepEqual({ ...editRow }, { total_items: 1, succeeded_items: 1, live_count: 1, edit_features_mask: 0b00010011 });
    const editRoutes = v5Check.prepare('SELECT operation, source_protocol, camera_model, selected_encoder, avg_duration_ms, succeeded_items FROM task_routes WHERE task_id=?').all(editSaveTaskId);
    assert.equal(editRoutes.length, 1);
    assert.equal(editRoutes[0].operation, 'EditSave');
    assert.equal(editRoutes[0].source_protocol, 'GoogleMotionPhotoV2');
    assert.equal(editRoutes[0].camera_model, 'Pixel 9 Pro');
    assert.equal(editRoutes[0].selected_encoder, 'h264_nvenc');
    assert.equal(editRoutes[0].avg_duration_ms, 500);
    assert.equal(editRoutes[0].succeeded_items, 1);

    const gifRow = v5Check.prepare('SELECT operation, succeeded_items FROM tasks WHERE task_id=?').get(gifTaskId);
    assert.deepEqual({ ...gifRow }, { operation: 'ExportGif', succeeded_items: 2 });
    // Placeholder "Unknown" and "N/A" camera filtered to null
    assert.equal(v5Check.prepare('SELECT camera_model FROM task_routes WHERE task_id=?').get(gifTaskId).camera_model, null);
    assert.equal(v5Check.prepare('SELECT camera_model FROM errors WHERE event_id=?').get(noisyFallbackErrId).camera_model, null);

    assert.equal(v5Check.prepare('SELECT count(*) c FROM tasks WHERE task_id=?').get(noWorkTaskId).c, 0);
    assert.equal(v5Check.prepare('SELECT count(*) c FROM tasks WHERE task_id=?').get(scanBlockedTaskId).c, 1);
    assert.equal(v5Check.prepare("SELECT count(*) c FROM errors WHERE error_code='HardwareFallback'").get().c, 0);
    assert.equal(v5Check.prepare('SELECT fallback_reason FROM errors WHERE event_id=?').get(noisyFallbackErrId).fallback_reason, null);

    // Same-day GUI upgrade kept BOTH 3.0.0-beta.2 and 3.0.0 in daily_active
    const guiVersionsToday = v5Check.prepare("SELECT version FROM daily_active WHERE day=? AND installation_id=? AND surface='Gui' ORDER BY version").all(day, installId);
    assert.deepEqual(guiVersionsToday.map(r => r.version), ['3.0.0', '3.0.0-beta.2']);

    // Sessions, update_events, and ingest_metrics recorded
    assert.equal(v5Check.prepare('SELECT count(*) c FROM sessions WHERE installation_id=?').get(installId).c, 4);
    assert.equal(v5Check.prepare('SELECT count(*) c FROM update_events WHERE installation_id=?').get(installId).c, 2);
    assert.ok(v5Check.prepare('SELECT sum(requests) s FROM ingest_metrics WHERE status_code=200').get().s >= 4);
    assert.ok(v5Check.prepare('SELECT sum(requests) s FROM ingest_metrics WHERE status_code=401').get().s >= 1);

    // Clock skew clamped: last_seen is NOT in the future; fatal crash incremented total_crashes to 1
    const instAfterSkew = v5Check.prepare('SELECT last_seen, total_tasks, total_crashes FROM installations WHERE id=?').get(installId);
    assert.ok(Date.parse(instAfterSkew.last_seen) <= Date.now() + 60_000);
    assert.equal(instAfterSkew.total_tasks, 4);
    assert.equal(instAfterSkew.total_crashes, 1);
  } finally { v5Check.close(); }

  const ingestHealth = await (await fetch(`${live.admin}/ingest-health`)).json();
  assert.equal(ingestHealth.ok, true);
  assert.equal(ingestHealth.schemaVersion, 6);
  assert.ok(ingestHealth.byStatus.some(r => r.statusCode === 200 && r.accepted >= 15));
  console.log('PASS v6 ingestion (sessions, update_events, ingest_metrics, CLI env protection, Unknown camera filter, same-day upgrade)');

  const fp = dash.issues[0].fingerprint;
  // Insert a Dev error earlier and a 10-day-older NonDev error to test channel isolation & regression metadata
  const seedDb = new DatabaseSync(dbPath);
  const tenDaysAgo = shiftDay(day, -10);
  const twentyDaysAgo = shiftDay(day, -20);
  seedDb.prepare(`
    INSERT INTO errors (
      event_id, task_id, installation_id, occurred_at, received_at, day, version, channel, surface,
      operation, stage, category, error_code, fingerprint, occurrences
    ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
  `).run(
    randomUUID(), null, installId, twentyDaysAgo + 'T00:00:00.000Z', now, twentyDaysAgo,
    '3.0.0.0', 'Dev', 'Gui', 'Merge', 'VideoConversion', 'Conversion', 'NvencInitFailed', fp, 9,
  );
  seedDb.prepare(`
    INSERT INTO errors (
      event_id, task_id, installation_id, occurred_at, received_at, day, version, channel, surface,
      operation, stage, category, error_code, fingerprint, occurrences
    ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
  `).run(
    randomUUID(), null, installId, tenDaysAgo + 'T00:00:00.000Z', now, tenDaysAgo,
    '3.0.0-beta.1', 'Beta', 'Gui', 'Merge', 'VideoConversion', 'Conversion', 'NvencInitFailed', fp, 1,
  );
  seedDb.close();

  const reader = new DatabaseSync(dbPath, { readOnly: true });
  try {
    const filters = new URLSearchParams({ from: day, to: day, surface: 'Gui', compare: '1' });
    for (const page of ['overview', 'acquisition', 'retention', 'usage', 'compatibility',
      'performance', 'issues', 'releases', 'audience']) {
      const result = query(reader, page, filters);
      // Gui work tasks today: Merge (8 live, 8 succ) + Split (5 img + 5 vid = 10 prod, 5 succ) + EditSave (1 live, 1 succ) => products=19, succeeded=14
      assert.equal(result.current.daily[0].products, 19);
      assert.equal(result.current.daily[0].succeeded, 14);
      assert.equal(result.current.daily[0].tasks, 3); // ScanBlocked excluded!
      assert.equal(result.previous.users, 0);
      assert.doesNotMatch(JSON.stringify(result), /token_hash/);
    }
    // SemVer order in result.versions
    const verList = query(reader, 'overview', new URLSearchParams({ from: day, to: day })).versions;
    assert.ok(verList.indexOf('3.0.0') < verList.indexOf('3.0.0-beta.2'));

    // Multi-surface DAU deduplication
    const allSurf = query(reader, 'overview', new URLSearchParams({ from: day, to: day }));
    assert.equal(allSurf.current.users, 1);
    assert.equal(allSurf.current.active[0].dau, 1);
    assert.equal(query(reader, 'overview', new URLSearchParams({ from: day, to: day, surface: 'Cli' })).current.users, 1);
    assert.equal(query(reader, 'overview', new URLSearchParams({ from: day, to: day, surface: 'Gui' })).current.users, 1);

    // Fatal vs non-fatal crashes: Dispatcher is fatal (1), UnobservedTask is non-fatal (excluded from d.crashes/d.affected, included in d.fatal)
    const issuesRes = query(reader, 'issues', filters);
    assert.equal(issuesRes.current.crashes.length, 1);
    assert.equal(issuesRes.current.crashes[0].crashes, 1);
    assert.equal(issuesRes.current.affected, 1);
    assert.equal(issuesRes.current.fatal.length, 2); // Both UnobservedTask and Dispatcher

    // Channel isolation & regression metadata on fp
    const fpRow = issuesRes.current.issues.find(r => r.fingerprint === fp);
    assert.equal(fpRow.hits, 2);
    assert.equal(fpRow.firstKnown, tenDaysAgo); // Ignored 20-day-old Dev row!
    assert.equal(fpRow.prevDay, tenDaysAgo);
    assert.equal(fpRow.prevVersions, '3.0.0-beta.1');

    // Usage scans includes ScanBlocked even though usage work tasks exclude it; editFeatures decoded
    const usageRes = query(reader, 'usage', filters);
    assert.ok(usageRes.current.scans.some(s => s.scan_issues_json.includes('DuplicateFile')));
    assert.ok(usageRes.current.editFeatures.some(e => e.edit_features_mask === 0b00010011));

    // Overview anti-outlier metrics & sessions
    const ovRes = query(reader, 'overview', filters);
    assert.equal(ovRes.current.taskOutcome.totalTasks, 3);
    assert.equal(ovRes.current.taskOutcome.cleanTasks, 1);
    assert.equal(ovRes.current.installRates.installs, 1);
    assert.equal(ovRes.current.installRates.avgSuccessRate, 82.35);

    // Performance encoder list excludes ProjectIsoBmffStreamRemux; routeTiming, fallbackReasons, mediaSamples returned
    const perfCli = query(reader, 'performance', new URLSearchParams({ from: day, to: day, surface: 'Cli' }));
    assert.equal(perfCli.current.enc.some(e => e.selected_encoder === 'ProjectIsoBmffStreamRemux'), false);
    const perfGui = query(reader, 'performance', filters);
    assert.ok(perfGui.current.routeTiming.length >= 3);
    assert.ok(perfGui.current.fallbackReasons.some(f => f.fallback_reason === 'NVENC_SESSION_LIMIT'));
    assert.ok(perfGui.current.mediaSamples.some(m => m.media_sample_json.includes('HLG')));

    // Releases sessions, startupMs, migrations, updates
    const relRes = query(reader, 'releases', filters);
    assert.ok(relRes.current.sessions.length >= 2);
    assert.ok(relRes.current.startupMs.length >= 2);
    assert.ok(relRes.current.migrations.some(m => m.src === '3.0.0-beta.2' && m.dst === '3.0.0'));
    assert.ok(relRes.current.updates.some(u => u.action === 'updated'));

    // Audience ingest metrics & CN subdivision/language fields
    const audRes = query(reader, 'audience', new URLSearchParams({ from: day, to: day }));
    assert.ok(audRes.current.ingest.some(r => r.status_code === 200));
    assert.equal(audRes.current.installs[0].gpu_driver, '560.94');
    assert.equal(audRes.current.installs[0].app_language, 'zh-Hans');
    assert.equal(audRes.current.installs[0].cli_distribution, 'CliPortable');

    // Global search endpoint
    const searchInst = query(reader, 'search', new URLSearchParams({ q: installId.slice(0, 8) }));
    assert.equal(searchInst.installations.length, 1);
    const searchTask = query(reader, 'search', new URLSearchParams({ q: taskId.slice(0, 8) }));
    assert.equal(searchTask.tasks.length, 1);
    const searchIssue = query(reader, 'search', new URLSearchParams({ q: fp.slice(0, 6) }));
    assert.ok(searchIssue.issues.some(x => x.fingerprint === fp));

    // Issue detail summary respects channel filter & includes nativeCode, hresult, fallbackReason, gpuDriver
    const issueNonDev = query(reader, 'issues/' + fp, new URLSearchParams({ channel: 'NonDev' }));
    assert.equal(issueNonDev.summary.totalOccurrences, 3); // 2 today + 1 tenDaysAgo (excludes 9 Dev!)
    assert.deepEqual(issueNonDev.summary.versions, ['3.0.0-beta.2', '3.0.0-beta.1']);
    assert.equal(issueNonDev.summary.nativeCode, 'LPB_ERR_ENC_42');
    assert.equal(issueNonDev.summary.hresult, '0x80070057');
    assert.equal(issueNonDev.summary.fallbackReason, 'NVENC_SESSION_LIMIT');
    assert.equal(issueNonDev.summary.gpuDriver, '560.94');
    assert.equal(issueNonDev.errors[0].native_code, 'LPB_ERR_ENC_42');
    assert.equal(issueNonDev.errors[0].hresult, '0x80070057');
    assert.equal(issueNonDev.errors[0].fallback_reason, 'NVENC_SESSION_LIMIT');
    const issueAll = query(reader, 'issues/' + fp, new URLSearchParams());
    assert.equal(issueAll.summary.totalOccurrences, 12); // includes 9 Dev
    assert.equal(issueAll.errors.length, 3);

    // Crash detail includes hresult
    const crashDetail = query(reader, 'installations/' + installId, filters);
    assert.ok(crashDetail.crashes.some(c => c.hresult === '0x80131509'));
    assert.equal(query(reader, 'tasks/' + taskId, filters).routes[0].failed_count, 2);
    assert.doesNotMatch(JSON.stringify(crashDetail), /token_hash/);
    const adminInstallDetail = getInstallationDetail(reader, installId);
    assert.ok(adminInstallDetail && adminInstallDetail.installation.id === installId);
    assert.doesNotMatch(JSON.stringify(adminInstallDetail), /token_hash/);

    // UTC+8 tomorrow tolerance: day+1 accepted, day+2 rejected
    const tomorrow = shiftDay(day, 1);
    assert.equal(query(reader, 'overview', new URLSearchParams({ from: day, to: tomorrow })).current.to, tomorrow);
    assert.throws(() => query(reader, 'overview', new URLSearchParams({ from: day, to: shiftDay(day, 2) })), RangeError);

    // Runtime verification of dashboard/pages.js view(0..8) across all 9 pages
    const renderView = new Function(
      'C', 'CAT', 'params', 'appearance', 'esc', 'fmt', 'hexA', 'grid', 'tip', 'legend',
      'xCat', 'yVal', 'yCat', 'grad', 'area', 'donut', 'hbar', 'spark', 'P', 'PH', 'share', 'lgd',
      pagesSource + '\nreturn { view, summary };',
    )(
      { accent: '#F5A524', info: '#7FA7D9', ok: '#3DD68C', bad: '#FF6B6B', gray: '#666', faint: '#888', muted: '#aaa', text: '#fff', bg: '#000', panel: '#111', line: '#222' },
      ['#F5A524', '#7FA7D9', '#4FBFA8', '#A99BE0', '#E8836B', '#A3B86C', '#D49AB5', '#6B7785'],
      new URLSearchParams(),
      { matches: true },
      (x) => String(x ?? '—'),
      (x) => (x == null ? '—' : String(x)),
      (h, a) => `${h}/${a}`,
      () => ({}), () => ({}), () => ({}),
      (d, o) => ({ data: d, ...o }), (o) => ({ ...o }), (d, o) => ({ data: d, ...o }),
      (c) => c,
      (name, data, color, o) => ({ name, data, color, ...o }),
      (data, title) => ({ data, title }),
      (names, vals) => ({ names, vals }),
      (arr) => (arr && arr.length > 1 ? '<svg/>' : ''),
      (w, h, t, id, n) => `<P id="${id}" title="${t}" note="${n}"/>`,
      (w, t, inner, n) => `<PH title="${t}" note="${n}">${inner}</PH>`,
      (parts) => JSON.stringify(parts),
      (parts) => JSON.stringify(parts),
    );
    const sampleGithub = {
      updated_at: day + 'T00:00:00Z',
      views: { [day]: { count: 120, uniques: 80 } },
      clones: { [day]: { count: 20, uniques: 10 } },
      releases: [{ tag: 'v3.0.0', date: day }, { tag: 'v3.0.0-beta.2', date: shiftDay(day, -5) }],
      referrer_snapshots: [{ fetched_at: day + 'T00:00:00Z', referrers: [{ referrer: 'github.com', count: 50, uniques: 30 }] }],
      path_snapshots: [{
        fetched_at: day + 'T00:00:00Z',
        paths: [
          { path: '/LengxiQwQ/Live-Photo-Box/Releases', title: 'Releases', count: 60, uniques: 48 },
          { path: '/LengxiQwQ/Live-Photo-Box/releases', title: 'Releases', count: 35, uniques: 26 },
          { path: '/LengxiQwQ/Live-Photo-Box/releases/tag/v3.0.0', title: 'Release v3.0.0', count: 15, uniques: 10 },
        ],
      }],
      release_downloads: {
        fetched_at: day + 'T00:00:00Z',
        total: 321,
        by_release: { 'v3.0.0': { total: 321, assets: { 'LivePhotoBox-3.0.0-setup.exe': 200, 'LivePhotoBox-3.0.0-portable.zip': 121 } } },
      },
      repo_meta_snapshots: [
        { fetched_at: shiftDay(day, -1) + 'T23:00:00Z', stars: 100 },
        { fetched_at: day + 'T12:00:00Z', stars: 107 },
      ],
    };
    const sampleExtra = {
      triage: { [fp]: { status: 'investigating', fixed_version: '', note: 'Checking NVENC', issue_url: '' } },
      alerts: { updatedAt: now, active: [{ id: 'test:1', severity: 'critical', title: '测试告警', detail: '详情' }] },
      tzOffset: 8,
    };
    const pageNames = ['overview', 'acquisition', 'retention', 'usage', 'compatibility', 'performance', 'issues', 'releases', 'audience'];
    const rendered = pageNames.map((name, idx) => {
      const q = query(reader, name, new URLSearchParams({ from: day, to: day, surface: 'Gui', compare: '1' }));
      const out = renderView.view(idx, q.current, sampleGithub, q.previous, q.versions, sampleExtra);
      const serialized = JSON.stringify({ headline: out.headline, header: out.header, blocks: out.blocks, cards: out.cards });
      assert.doesNotMatch(serialized, /\bNaN\b|\bundefined\b|—%/, `Bad rendered text on page ${name}`);
      return out;
    });
    // Overview: succeeded=14, failed=3 -> 14/17 = 82.35%, alert banner rendered
    assert.equal(rendered[0].cards[4][1], 82.35);
    assert.match(rendered[0].header, /活跃告警/);
    assert.match(rendered[0].headline, /任务级成功率/);
    assert.match(rendered[0].headline, /按安装平均成功率/);
    // Acquisition: Releases visitors = 48 + 26 + 10 = 84; Star delta = 107 - 100 = 7; lowercase paths merged; downloads rendered
    assert.equal(rendered[1].cards[2][1], 84);
    assert.equal(rendered[1].cards[5][1], 7);
    assert.match(rendered[1].blocks.join('\n'), /Release 安装包下载量/);
    // Retention: DAU/MAU has '%' unit, UTC+8 timezone toggle present
    assert.equal(rendered[2].cards[3][2], '%');
    assert.match(rendered[2].blocks.join('\n'), /UTC\+8/);
    // Usage: c-batch starts with '1'; c-scan contains DuplicateFile; c-editFeat decoded bitmask
    const batchChart = rendered[3].dataCharts.find(([id]) => id === 'c-batch')[1];
    assert.equal(batchChart.xAxis.data[0], '1');
    const scanChart = rendered[3].dataCharts.find(([id]) => id === 'c-scan')[1];
    assert.ok(scanChart.names.includes('DuplicateFile'));
    const editFeatChart = rendered[3].dataCharts.find(([id]) => id === 'c-editFeat')[1];
    assert.ok(editFeatChart.names.includes('封面修改'));
    assert.ok(editFeatChart.names.includes('时长裁剪'));
    assert.ok(editFeatChart.names.includes('帧编辑'));
    // Compatibility: JpegMp4 -> Jpeg is NOT a format mismatch (0%); Sankey has no 0-value links
    assert.equal(rendered[4].cards[3][1], 0);
    const sankeyChart = rendered[4].dataCharts.find(([id]) => id === 'c-sankey')[1];
    assert.ok(sankeyChart.series[0].links.every(l => l.value > 0));
    // Performance: hw fallback rate = 1 / (2 + 1) = 33.33% (reencode_count only!); HDR rate <= 100; c-itemTime & c-fbReason & c-mediaSample populated
    assert.equal(rendered[5].cards[4][1], 33.33);
    assert.ok(rendered[5].cards[5][1] <= 100);
    const boxChart = rendered[5].dataCharts.find(([id]) => id === 'c-box')[1];
    assert.ok(boxChart.xAxis.data.includes('合并'));
    assert.ok(boxChart.xAxis.data.includes('拆分'));
    assert.ok(boxChart.xAxis.data.includes('编辑保存'));
    assert.ok(rendered[5].dataCharts.some(([id]) => id === 'c-itemTime'));
    assert.ok(rendered[5].dataCharts.some(([id]) => id === 'c-fbReason'));
    assert.ok(rendered[5].dataCharts.some(([id]) => id === 'c-mediaSample'));
    // Issues: regCount = 1 (fp dormant 10d >= 7d), triage pill rendered, crash table distinguishes 致命 and 非致命
    assert.equal(rendered[6].cards[3][1], 1);
    const issueHtml = rendered[6].blocks.join('\n');
    assert.match(issueHtml, /p-reg/);
    assert.match(issueHtml, /排查中/);
    assert.match(issueHtml, /致命/);
    assert.match(issueHtml, /非致命/);
    // Releases: 3.0.0 headline is latest over 3.0.0-beta.2, session CF & startup P50 & migrations & updates rendered, no negative crash-free rate
    assert.match(rendered[7].headline, /3\.0\.0/);
    assert.match(rendered[7].header, /无崩溃会话率/);
    assert.match(rendered[7].header, /冷启动 P50/);
    assert.doesNotMatch(rendered[7].header, /-\d+(\.\d+)?%/);
    assert.ok(rendered[7].dataCharts.some(([id]) => id === 'c-mig'));
    assert.ok(rendered[7].dataCharts.some(([id]) => id === 'c-upd'));
    // Audience: RTX 4070 => 100% discrete GPU, Windows 11 24H2+ OS bucket, language & ingest health rendered
    assert.equal(rendered[8].cards[2][1], 100);
    const osChart = rendered[8].dataCharts.find(([id]) => id === 'c-os')[1];
    assert.equal(osChart.data[0].name, 'Windows 11 24H2+');
    assert.ok(rendered[8].dataCharts.some(([id]) => id === 'c-lang'));
    assert.match(rendered[8].blocks.join('\n'), /采集服务健康/);
    console.log('PASS dashboard pages.js runtime view(0..8) verification (0 errors, no NaN/undefined/—%)');

    filters.set('from', '2026-02-30');
    assert.throws(() => query(reader, 'usage', filters), RangeError);
  } finally {
    reader.close();
  }
  console.log('PASS dashboard stats.mjs queries (multi-surface, fatal crashes, channel isolation, regressions, UTC+8)');
  const issueDetail = await (await fetch(`${live.admin}/issue/${fp}`)).json();
  assert.equal(issueDetail.summary.nativeCode, 'LPB_ERR_ENC_42');
  assert.match(issueDetail.markdown, /Xiaomi 15 Ultra/);
  assert.match(issueDetail.markdown, /videoDurationBucket=<1\.5s/);
  assert.match(issueDetail.markdown, /inputSizeBucket=<2MB/);

  const taskDetail = await (await fetch(`${live.admin}/task/${taskId}`)).json();
  assert.equal(taskDetail.errors.length, 1);
  assert.equal(taskDetail.errors[0].event_id, errorId);

  const html = await (await fetch(live.admin)).text();
  assert.match(html, /Insights v2/);
  new Function(html.match(/<script>([\s\S]+)<\/script>/)[1]);
  console.log('PASS v2 ingestion, poison-pill isolation, idempotent replay, dashboard & drill-down');

  // 2. Legacy /v1/batches compatibility
  const v1Install = randomBytes(16).toString('hex');
  const v1Token = randomBytes(32).toString('hex');
  const v1TaskId = randomUUID();
  const v1Res = await fetch(live.endpoint + '/v1/batches', {
    method: 'POST',
    headers: { authorization: `Bearer ${v1Token}`, 'content-type': 'application/json' },
    body: JSON.stringify({
      installation: v1Install, usage: true, diagnostics: false, camera: false, region: false,
      records: [{
        id: v1TaskId, created: now, kind: 'task', version: '3.0.0-beta.1', operation: 'merge',
        routes: [{ operation: 'Merge', source: 'NonLive', target: 'AppleLivePhoto', format: 'JpegMov', actualFormat: 'Jpeg-Mov', selection: 'Explicit', exported: 3, failed: 1, cancelled: 0 }],
      }],
    }),
  });
  assert.equal(v1Res.status, 200);
  assert.deepEqual(await v1Res.json(), { acknowledged: [v1TaskId] });
  const dashAfterV1 = await (await fetch(`${live.admin}/dashboard?from=${day}&to=${day}&channel=NonDev`)).json();
  assert.equal(dashAfterV1.kpi.activeInstallations, 2);
  assert.equal(dashAfterV1.kpi.tasks, 5); // 4 v2 work tasks + 1 v1 task (ScanBlocked & NoWork excluded)
  assert.ok(dashAfterV1.versions.indexOf('3.0.0') < dashAfterV1.versions.indexOf('3.0.0-beta.2'));
  assert.ok(dashAfterV1.versions.indexOf('3.0.0-beta.2') < dashAfterV1.versions.indexOf('3.0.0-beta.1'));
  console.log('PASS /v1/batches backward compatibility');

  // 3. Backup verification
  const backupRun = spawnSync(process.execPath, ['backup.mjs'], {
    cwd: directory, env: { ...process.env, INSIGHTS_DB: dbPath }, stdio: 'inherit',
  });
  assert.equal(backupRun.status, 0);
  const copyPath = join(root, 'backup-check.db');
  await copyFile(join(root, 'backups', `insights-${day}.db`), copyPath);
  const checkDb = new DatabaseSync(copyPath, { readOnly: true });
  assert.equal(checkDb.prepare('SELECT count(*) AS c FROM tasks').get().c, 6); // 5 work + 1 ScanBlocked
  checkDb.close();
  console.log('PASS online WAL backup & integrity check');

  await stop(live.child);

  // 4. Legacy v1 DB automatic migration test
  const legacyPath = join(root, 'legacy-v1.db');
  const legacyDb = new DatabaseSync(legacyPath);
  const legInst = randomBytes(16).toString('hex');
  const legHash = createHash('sha256').update(randomBytes(32).toString('hex')).digest('hex');
  const legTaskId = randomUUID();
  legacyDb.exec(`
    CREATE TABLE installations (id TEXT PRIMARY KEY, token TEXT NOT NULL, deleted INTEGER NOT NULL DEFAULT 0);
    CREATE TABLE records (id TEXT PRIMARY KEY, installation TEXT NOT NULL, received TEXT NOT NULL, created TEXT NOT NULL, kind TEXT NOT NULL, version TEXT NOT NULL, operation TEXT NOT NULL, payload TEXT NOT NULL);
  `);
  const deletedInst = randomBytes(16).toString('hex');
  legacyDb.prepare('INSERT INTO installations VALUES (?, ?, 0)').run(legInst, legHash);
  legacyDb.prepare('INSERT INTO installations VALUES (?, ?, 1)').run(deletedInst, legHash);
  legacyDb.prepare('INSERT INTO records VALUES (?,?,?,?,?,?,?,?)').run(
    legTaskId, legInst, now, now, 'task', '3.0.0-beta.1', 'merge',
    JSON.stringify({ id: legTaskId, kind: 'task', routes: [{ operation: 'Merge', target: 'AppleLivePhoto', exported: 5, failed: 2, cancelled: 0 }] })
  );
  // Orphan/deleted installation record must not crash v1 -> v3 migration
  legacyDb.prepare('INSERT INTO records VALUES (?,?,?,?,?,?,?,?)').run(
    randomUUID(), deletedInst, now, now, 'active', '3.0.0-beta.1', 'Active',
    JSON.stringify({ kind: 'active' })
  );
  legacyDb.close();

  const migrated = await start(legacyPath);
  const migDash = await (await fetch(`${migrated.admin}/dashboard?from=${day}&to=${day}&channel=NonDev`)).json();
  assert.equal(migDash.kpi.tasks, 1);
  assert.equal(migDash.kpi.products, 5);
  assert.equal(migDash.kpi.failedItems, 2);
  await stop(migrated.child);
  const checkLegacy = new DatabaseSync(legacyPath);
  const profile = checkLegacy.prepare('SELECT last_version, surface FROM installations WHERE id=?').get(legInst);
  assert.equal(profile.last_version, '3.0.0-beta.1');
  assert.equal(profile.surface, 'Cli');
  checkLegacy.prepare('UPDATE legacy_records_v1 SET received=? WHERE installation=?').run('2020-01-01T00:00:00.000Z', legInst);
  checkLegacy.close();
  const trimmed = await start(legacyPath);
  await stop(trimmed.child);
  const checkTrim = new DatabaseSync(legacyPath);
  assert.equal(checkTrim.prepare('SELECT count(*) n FROM legacy_records_v1 WHERE installation=?').get(legInst).n, 0);
  assert.equal(checkTrim.prepare('SELECT count(*) n FROM tasks WHERE installation_id=?').get(legInst).n, 1);
  checkTrim.close();
  console.log('PASS automatic legacy v1 -> v2 schema & data migration');

  // 5. Schema v4 -> v5 migration test
  const v4Path = join(root, 'schema-v4.db');
  const v4Db = new DatabaseSync(v4Path);
  const v4Inst = randomBytes(16).toString('hex');
  const v4Task = randomUUID();
  v4Db.exec(`
    CREATE TABLE installations (
      id TEXT PRIMARY KEY, token_hash TEXT NOT NULL, first_seen TEXT NOT NULL, last_seen TEXT NOT NULL,
      last_version TEXT NOT NULL DEFAULT 'unknown', channel TEXT NOT NULL DEFAULT 'Stable', surface TEXT NOT NULL DEFAULT 'Gui',
      os TEXT, os_build TEXT, arch TEXT, distribution TEXT, gpu_vendor TEXT, gpu_model TEXT, hw_encoders_mask INTEGER,
      locale TEXT, ram_bucket TEXT, cpu_bucket TEXT, settings_json TEXT, session_seen TEXT, country TEXT, subdivision TEXT,
      total_tasks INTEGER NOT NULL DEFAULT 0, total_errors INTEGER NOT NULL DEFAULT 0, total_crashes INTEGER NOT NULL DEFAULT 0
    );
    CREATE TABLE daily_active (
      day TEXT NOT NULL, installation_id TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL,
      PRIMARY KEY (day, installation_id)
    );
    CREATE TABLE tasks (
      task_id TEXT PRIMARY KEY, installation_id TEXT NOT NULL, occurred_at TEXT NOT NULL, received_at TEXT NOT NULL,
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL, operation TEXT NOT NULL,
      selection TEXT NOT NULL DEFAULT 'Unknown', task_status TEXT NOT NULL DEFAULT 'Completed', duration_ms INTEGER NOT NULL DEFAULT 0,
      total_items INTEGER NOT NULL DEFAULT 0, live_count INTEGER NOT NULL DEFAULT 0, image_count INTEGER NOT NULL DEFAULT 0,
      video_count INTEGER NOT NULL DEFAULT 0, failed_count INTEGER NOT NULL DEFAULT 0, cancelled_count INTEGER NOT NULL DEFAULT 0,
      skipped_count INTEGER NOT NULL DEFAULT 0, unsupported_count INTEGER NOT NULL DEFAULT 0, not_needed_count INTEGER NOT NULL DEFAULT 0,
      remux_count INTEGER NOT NULL DEFAULT 0, reencode_count INTEGER NOT NULL DEFAULT 0, hdr_degraded_count INTEGER NOT NULL DEFAULT 0,
      hw_fallback_count INTEGER NOT NULL DEFAULT 0, scan_issues_json TEXT
    );
    CREATE TABLE task_routes (
      id INTEGER PRIMARY KEY AUTOINCREMENT, task_id TEXT NOT NULL, day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL,
      operation TEXT NOT NULL, source_protocol TEXT, target_protocol TEXT, requested_format TEXT, actual_format TEXT,
      camera_model TEXT, selected_encoder TEXT, live_count INTEGER NOT NULL DEFAULT 0, image_count INTEGER NOT NULL DEFAULT 0,
      video_count INTEGER NOT NULL DEFAULT 0, failed_count INTEGER NOT NULL DEFAULT 0, cancelled_count INTEGER NOT NULL DEFAULT 0,
      skipped_count INTEGER NOT NULL DEFAULT 0, unsupported_count INTEGER NOT NULL DEFAULT 0, not_needed_count INTEGER NOT NULL DEFAULT 0,
      avg_duration_ms INTEGER NOT NULL DEFAULT 0
    );
    CREATE TABLE errors (
      event_id TEXT PRIMARY KEY, task_id TEXT, installation_id TEXT NOT NULL, occurred_at TEXT NOT NULL, received_at TEXT NOT NULL,
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL, operation TEXT NOT NULL,
      stage TEXT NOT NULL, sub_stage TEXT, category TEXT NOT NULL, exception_type TEXT, error_code TEXT NOT NULL,
      native_code TEXT, hresult TEXT, fingerprint TEXT NOT NULL, stack_summary TEXT, source_protocol TEXT, target_protocol TEXT,
      requested_format TEXT, selected_encoder TEXT, fallback_reason TEXT, camera_model TEXT, media_profile_json TEXT,
      occurrences INTEGER NOT NULL DEFAULT 1
    );
    CREATE TABLE crashes (
      event_id TEXT PRIMARY KEY, installation_id TEXT NOT NULL, occurred_at TEXT NOT NULL, received_at TEXT NOT NULL,
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL, crash_source TEXT NOT NULL,
      exception_type TEXT NOT NULL, hresult TEXT, fingerprint TEXT NOT NULL, stack_summary TEXT, active_operation TEXT, uptime_sec INTEGER
    );
    CREATE TABLE daily_kpi (
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL, dau INTEGER NOT NULL DEFAULT 0,
      tasks INTEGER NOT NULL DEFAULT 0, live_count INTEGER NOT NULL DEFAULT 0, image_count INTEGER NOT NULL DEFAULT 0,
      video_count INTEGER NOT NULL DEFAULT 0, failed_count INTEGER NOT NULL DEFAULT 0, crashes INTEGER NOT NULL DEFAULT 0,
      total_duration_ms INTEGER NOT NULL DEFAULT 0, remux_count INTEGER NOT NULL DEFAULT 0, reencode_count INTEGER NOT NULL DEFAULT 0,
      hw_fallback_count INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (day, version, channel, surface)
    );
    CREATE TABLE daily_routes (
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, operation TEXT NOT NULL,
      source_protocol TEXT NOT NULL DEFAULT '', target_protocol TEXT NOT NULL DEFAULT '',
      camera_model TEXT NOT NULL DEFAULT '', selected_encoder TEXT NOT NULL DEFAULT '',
      tasks INTEGER NOT NULL DEFAULT 0, live_count INTEGER NOT NULL DEFAULT 0, image_count INTEGER NOT NULL DEFAULT 0,
      video_count INTEGER NOT NULL DEFAULT 0, failed_count INTEGER NOT NULL DEFAULT 0,
      PRIMARY KEY (day, version, channel, operation, source_protocol, target_protocol, camera_model, selected_encoder)
    );
    CREATE TABLE daily_errors (
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, fingerprint TEXT NOT NULL,
      operation TEXT NOT NULL, stage TEXT NOT NULL, exception_type TEXT NOT NULL DEFAULT '',
      error_code TEXT NOT NULL DEFAULT '', native_code TEXT NOT NULL DEFAULT '',
      occurrences INTEGER NOT NULL DEFAULT 0, installations INTEGER NOT NULL DEFAULT 0,
      PRIMARY KEY (day, version, channel, fingerprint)
    );
    PRAGMA user_version = 4;
  `);
  v4Db.prepare('INSERT INTO installations (id, token_hash, first_seen, last_seen) VALUES (?,?,?,?)').run(v4Inst, legHash, now, now);
  v4Db.prepare('INSERT INTO daily_active VALUES (?,?,?,?,?)').run(day, v4Inst, '3.0.0-beta.2', 'Beta', 'Gui');
  v4Db.prepare('INSERT INTO tasks (task_id, installation_id, occurred_at, received_at, day, version, channel, surface, operation, total_items, image_count, video_count) VALUES (?,?,?,?,?,?,?,?,?,?,?,?)')
    .run(v4Task, v4Inst, now, now, day, '3.0.0-beta.2', 'Beta', 'Gui', 'Split', 8, 4, 4);
  v4Db.prepare('INSERT INTO task_routes (task_id, day, version, channel, operation, image_count, video_count) VALUES (?,?,?,?,?,?,?)')
    .run(v4Task, day, '3.0.0-beta.2', 'Beta', 'Split', 4, 4);
  v4Db.prepare('INSERT INTO daily_routes VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?)')
    .run('2025-10-01', '3.0.0-beta.1', 'Beta', 'Merge', 'NonLive', 'AppleLivePhoto', 'iPhone 15', 'h264_nvenc', 2, 5, 0, 0, 1);
  v4Db.prepare('INSERT INTO daily_errors VALUES (?,?,?,?,?,?,?,?,?,?,?)')
    .run('2025-10-01', '3.0.0-beta.1', 'Beta', 'deadbeef12345678', 'Merge', 'Mux', 'IOException', 'DiskFull', '', 4, 2);
  v4Db.close();

  const migV4 = await start(v4Path);
  await stop(migV4.child);
  const checkV6FromV4 = new DatabaseSync(v4Path);
  assert.equal(checkV6FromV4.prepare('PRAGMA user_version').get().user_version, 6);
  assert.equal(checkV6FromV4.prepare('SELECT succeeded_items FROM tasks WHERE task_id=?').get(v4Task).succeeded_items, 4);
  assert.equal(checkV6FromV4.prepare('SELECT succeeded_items FROM task_routes WHERE task_id=?').get(v4Task).succeeded_items, 4);
  // Insert Cli AND upgraded Gui version on same day alongside existing Gui row -> must succeed without conflict (4-col PK!)
  checkV6FromV4.prepare('INSERT INTO daily_active VALUES (?,?,?,?,?)').run(day, v4Inst, '3.0.0-beta.2', 'Beta', 'Cli');
  checkV6FromV4.prepare('INSERT INTO daily_active VALUES (?,?,?,?,?)').run(day, v4Inst, '3.0.0', 'Stable', 'Gui');
  assert.equal(checkV6FromV4.prepare('SELECT count(*) c FROM daily_active WHERE day=? AND installation_id=?').get(day, v4Inst).c, 3);
  const preservedRoute = checkV6FromV4.prepare('SELECT surface, succeeded_items FROM daily_routes WHERE day=?').get('2025-10-01');
  assert.deepEqual({ ...preservedRoute }, { surface: '', succeeded_items: 5 });
  const preservedErr = checkV6FromV4.prepare('SELECT surface, occurrences FROM daily_errors WHERE day=?').get('2025-10-01');
  assert.deepEqual({ ...preservedErr }, { surface: '', occurrences: 4 });
  checkV6FromV4.close();
  console.log('PASS schema v4 -> v6 migration & backfill');

  // 5b. Schema v5 -> v6 migration test (sessions, update_events, ingest_metrics, 4-col PK, fatal-only total_crashes backfill)
  const v5Path = join(root, 'schema-v5.db');
  const v5Db = new DatabaseSync(v5Path);
  const v5Inst = randomBytes(16).toString('hex');
  v5Db.exec(`
    CREATE TABLE installations (
      id TEXT PRIMARY KEY, token_hash TEXT NOT NULL, first_seen TEXT NOT NULL, last_seen TEXT NOT NULL,
      last_version TEXT NOT NULL DEFAULT 'unknown', channel TEXT NOT NULL DEFAULT 'Stable', surface TEXT NOT NULL DEFAULT 'Gui',
      os TEXT, os_build TEXT, arch TEXT, distribution TEXT, gpu_vendor TEXT, gpu_model TEXT, hw_encoders_mask INTEGER,
      locale TEXT, ram_bucket TEXT, cpu_bucket TEXT, settings_json TEXT, session_seen TEXT, country TEXT, subdivision TEXT,
      total_tasks INTEGER NOT NULL DEFAULT 0, total_errors INTEGER NOT NULL DEFAULT 0, total_crashes INTEGER NOT NULL DEFAULT 0
    );
    CREATE TABLE daily_active (
      day TEXT NOT NULL, installation_id TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL,
      PRIMARY KEY (day, installation_id, surface)
    );
    CREATE TABLE tasks (
      task_id TEXT PRIMARY KEY, installation_id TEXT NOT NULL, occurred_at TEXT NOT NULL, received_at TEXT NOT NULL,
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL, operation TEXT NOT NULL,
      selection TEXT NOT NULL DEFAULT 'Unknown', task_status TEXT NOT NULL DEFAULT 'Completed', duration_ms INTEGER NOT NULL DEFAULT 0,
      total_items INTEGER NOT NULL DEFAULT 0, succeeded_items INTEGER NOT NULL DEFAULT 0, live_count INTEGER NOT NULL DEFAULT 0,
      image_count INTEGER NOT NULL DEFAULT 0, video_count INTEGER NOT NULL DEFAULT 0, failed_count INTEGER NOT NULL DEFAULT 0,
      cancelled_count INTEGER NOT NULL DEFAULT 0, skipped_count INTEGER NOT NULL DEFAULT 0, unsupported_count INTEGER NOT NULL DEFAULT 0,
      not_needed_count INTEGER NOT NULL DEFAULT 0, remux_count INTEGER NOT NULL DEFAULT 0, reencode_count INTEGER NOT NULL DEFAULT 0,
      hdr_degraded_count INTEGER NOT NULL DEFAULT 0, hw_fallback_count INTEGER NOT NULL DEFAULT 0, scan_issues_json TEXT
    );
    CREATE TABLE task_routes (
      id INTEGER PRIMARY KEY AUTOINCREMENT, task_id TEXT NOT NULL, day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL,
      operation TEXT NOT NULL, source_protocol TEXT, target_protocol TEXT, requested_format TEXT, actual_format TEXT,
      camera_model TEXT, selected_encoder TEXT, succeeded_items INTEGER NOT NULL DEFAULT 0, live_count INTEGER NOT NULL DEFAULT 0,
      image_count INTEGER NOT NULL DEFAULT 0, video_count INTEGER NOT NULL DEFAULT 0, failed_count INTEGER NOT NULL DEFAULT 0,
      cancelled_count INTEGER NOT NULL DEFAULT 0, skipped_count INTEGER NOT NULL DEFAULT 0, unsupported_count INTEGER NOT NULL DEFAULT 0,
      not_needed_count INTEGER NOT NULL DEFAULT 0, avg_duration_ms INTEGER NOT NULL DEFAULT 0
    );
    CREATE TABLE errors (
      event_id TEXT PRIMARY KEY, task_id TEXT, installation_id TEXT NOT NULL, occurred_at TEXT NOT NULL, received_at TEXT NOT NULL,
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL, operation TEXT NOT NULL,
      stage TEXT NOT NULL, sub_stage TEXT, category TEXT NOT NULL, exception_type TEXT, error_code TEXT NOT NULL,
      native_code TEXT, hresult TEXT, fingerprint TEXT NOT NULL, stack_summary TEXT, source_protocol TEXT, target_protocol TEXT,
      requested_format TEXT, selected_encoder TEXT, fallback_reason TEXT, camera_model TEXT, media_profile_json TEXT,
      occurrences INTEGER NOT NULL DEFAULT 1
    );
    CREATE TABLE crashes (
      event_id TEXT PRIMARY KEY, installation_id TEXT NOT NULL, occurred_at TEXT NOT NULL, received_at TEXT NOT NULL,
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL, crash_source TEXT NOT NULL,
      exception_type TEXT NOT NULL, hresult TEXT, fingerprint TEXT NOT NULL, stack_summary TEXT, active_operation TEXT, uptime_sec INTEGER
    );
    CREATE TABLE daily_kpi (
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL, dau INTEGER NOT NULL DEFAULT 0,
      tasks INTEGER NOT NULL DEFAULT 0, succeeded_items INTEGER NOT NULL DEFAULT 0, total_items INTEGER NOT NULL DEFAULT 0,
      live_count INTEGER NOT NULL DEFAULT 0, image_count INTEGER NOT NULL DEFAULT 0, video_count INTEGER NOT NULL DEFAULT 0,
      failed_count INTEGER NOT NULL DEFAULT 0, unsupported_count INTEGER NOT NULL DEFAULT 0, crashes INTEGER NOT NULL DEFAULT 0,
      total_duration_ms INTEGER NOT NULL DEFAULT 0, remux_count INTEGER NOT NULL DEFAULT 0, reencode_count INTEGER NOT NULL DEFAULT 0,
      hdr_degraded_count INTEGER NOT NULL DEFAULT 0, hw_fallback_count INTEGER NOT NULL DEFAULT 0,
      PRIMARY KEY (day, version, channel, surface)
    );
    CREATE TABLE daily_routes (
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL DEFAULT '',
      operation TEXT NOT NULL, source_protocol TEXT NOT NULL DEFAULT '', target_protocol TEXT NOT NULL DEFAULT '',
      requested_format TEXT NOT NULL DEFAULT '', actual_format TEXT NOT NULL DEFAULT '',
      camera_model TEXT NOT NULL DEFAULT '', selected_encoder TEXT NOT NULL DEFAULT '',
      tasks INTEGER NOT NULL DEFAULT 0, succeeded_items INTEGER NOT NULL DEFAULT 0, live_count INTEGER NOT NULL DEFAULT 0,
      image_count INTEGER NOT NULL DEFAULT 0, video_count INTEGER NOT NULL DEFAULT 0, failed_count INTEGER NOT NULL DEFAULT 0,
      unsupported_count INTEGER NOT NULL DEFAULT 0,
      PRIMARY KEY (day, version, channel, surface, operation, source_protocol, target_protocol, requested_format, actual_format, camera_model, selected_encoder)
    );
    CREATE TABLE daily_errors (
      day TEXT NOT NULL, version TEXT NOT NULL, channel TEXT NOT NULL, surface TEXT NOT NULL DEFAULT '',
      fingerprint TEXT NOT NULL, operation TEXT NOT NULL, stage TEXT NOT NULL, exception_type TEXT NOT NULL DEFAULT '',
      error_code TEXT NOT NULL DEFAULT '', native_code TEXT NOT NULL DEFAULT '',
      occurrences INTEGER NOT NULL DEFAULT 0, installations INTEGER NOT NULL DEFAULT 0,
      PRIMARY KEY (day, version, channel, surface, fingerprint)
    );
    PRAGMA user_version = 5;
  `);
  // Seed installation with inflated total_crashes=2 (1 UnobservedTask + 1 Dispatcher)
  v5Db.prepare('INSERT INTO installations (id, token_hash, first_seen, last_seen, total_crashes) VALUES (?,?,?,?,2)').run(v5Inst, legHash, now, now);
  v5Db.prepare('INSERT INTO daily_active VALUES (?,?,?,?,?)').run(day, v5Inst, '3.0.0-beta.2', 'Beta', 'Gui');
  v5Db.prepare('INSERT INTO crashes (event_id, installation_id, occurred_at, received_at, day, version, channel, surface, crash_source, exception_type, fingerprint) VALUES (?,?,?,?,?,?,?,?,?,?,?)')
    .run(randomUUID(), v5Inst, now, now, day, '3.0.0-beta.2', 'Beta', 'Gui', 'UnobservedTask', 'TaskCanceledException', 'nonfatalfp123456');
  v5Db.prepare('INSERT INTO crashes (event_id, installation_id, occurred_at, received_at, day, version, channel, surface, crash_source, exception_type, fingerprint) VALUES (?,?,?,?,?,?,?,?,?,?,?)')
    .run(randomUUID(), v5Inst, now, now, day, '3.0.0-beta.2', 'Beta', 'Gui', 'Dispatcher', 'InvalidOperationException', 'fatalfp123456789');
  v5Db.close();

  const migV5 = await start(v5Path);
  await stop(migV5.child);
  const checkV6 = new DatabaseSync(v5Path);
  assert.equal(checkV6.prepare('PRAGMA user_version').get().user_version, 6);
  // Fatal-only total_crashes recalculated from 2 -> 1!
  assert.equal(checkV6.prepare('SELECT total_crashes FROM installations WHERE id=?').get(v5Inst).total_crashes, 1);
  // 4-col PK allows same-day version upgrade
  checkV6.prepare('INSERT INTO daily_active VALUES (?,?,?,?,?)').run(day, v5Inst, '3.0.0', 'Stable', 'Gui');
  assert.equal(checkV6.prepare('SELECT count(*) c FROM daily_active WHERE day=? AND installation_id=?').get(day, v5Inst).c, 2);
  // New v6 tables and columns exist
  for (const tbl of ['sessions', 'update_events', 'ingest_metrics']) {
    assert.ok(checkV6.prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name=?").get(tbl));
  }
  assert.ok(checkV6.prepare('PRAGMA table_info(installations)').all().some(c => c.name === 'gpu_driver'));
  assert.ok(checkV6.prepare('PRAGMA table_info(installations)').all().some(c => c.name === 'app_language'));
  assert.ok(checkV6.prepare('PRAGMA table_info(installations)').all().some(c => c.name === 'cli_distribution'));
  assert.ok(checkV6.prepare('PRAGMA table_info(tasks)').all().some(c => c.name === 'edit_features_mask'));
  assert.ok(checkV6.prepare('PRAGMA table_info(tasks)').all().some(c => c.name === 'media_sample_json'));
  assert.ok(checkV6.prepare('PRAGMA table_info(daily_kpi)').all().some(c => c.name === 'sessions'));
  checkV6.close();
  console.log('PASS schema v5 -> v6 migration (4-col PK, new tables, fatal-only total_crashes backfill)');

  // 5c. Proactive alerting engine (alerts.mjs) unit test
  const alertDbPath = join(root, 'alerts.db');
  const alertSrv = await start(alertDbPath);
  await stop(alertSrv.child);
  const alertDb = new DatabaseSync(alertDbPath);
  const alertNow = new Date();
  const alertIso = alertNow.toISOString();
  const alertDay = alertIso.slice(0, 10);
  const alertInsts = Array.from({ length: 5 }, () => randomBytes(16).toString('hex'));
  for (const aid of alertInsts) {
    alertDb.prepare('INSERT INTO installations (id, token_hash, first_seen, last_seen) VALUES (?,?,?,?)').run(aid, legHash, alertIso, alertIso);
    alertDb.prepare('INSERT INTO daily_active VALUES (?,?,?,?,?)').run(alertDay, aid, '3.0.1', 'Stable', 'Gui');
  }
  // Rule 1 & Rule 2: 1 fatal crash on 3.0.1 (4/5 = 80% < 99% with >= 5 installs) + 1 non-fatal (ignored)
  alertDb.prepare('INSERT INTO crashes (event_id, installation_id, occurred_at, received_at, day, version, channel, surface, crash_source, exception_type, fingerprint) VALUES (?,?,?,?,?,?,?,?,?,?,?)')
    .run(randomUUID(), alertInsts[0], alertIso, alertIso, alertDay, '3.0.1', 'Stable', 'Gui', 'Dispatcher', 'AccessViolationException', 'aaaa1111bbbb2222');
  alertDb.prepare('INSERT INTO crashes (event_id, installation_id, occurred_at, received_at, day, version, channel, surface, crash_source, exception_type, fingerprint) VALUES (?,?,?,?,?,?,?,?,?,?,?)')
    .run(randomUUID(), alertInsts[1], alertIso, alertIso, alertDay, '3.0.1', 'Stable', 'Gui', 'UnobservedTask', 'TaskCanceledException', 'cccc3333dddd4444');
  // Rule 3: Error impacting 3 installs in last 24h
  for (let k = 0; k < 3; k++) {
    alertDb.prepare('INSERT INTO errors (event_id, installation_id, occurred_at, received_at, day, version, channel, surface, operation, stage, category, error_code, fingerprint, occurrences) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?)')
      .run(randomUUID(), alertInsts[k], alertIso, alertIso, alertDay, '3.0.1', 'Stable', 'Gui', 'Merge', 'Encode', 'Conversion', 'EncFail', 'eeee5555ffff6666', 2);
  }
  // Rule 4: Version fail rate spike > 2x (3.0.0: 2/40 = 5%, 3.0.1: 12/40 = 30%)
  alertDb.prepare('INSERT INTO tasks (task_id, installation_id, occurred_at, received_at, day, version, channel, surface, operation, total_items, succeeded_items, failed_count) VALUES (?,?,?,?,?,?,?,?,?,?,?,?)')
    .run(randomUUID(), alertInsts[0], alertIso, alertIso, alertDay, '3.0.0', 'Stable', 'Gui', 'Merge', 40, 38, 2);
  alertDb.prepare('INSERT INTO tasks (task_id, installation_id, occurred_at, received_at, day, version, channel, surface, operation, total_items, succeeded_items, failed_count) VALUES (?,?,?,?,?,?,?,?,?,?,?,?)')
    .run(randomUUID(), alertInsts[0], alertIso, alertIso, alertDay, '3.0.1', 'Stable', 'Gui', 'Merge', 40, 28, 12);

  const alertEval = evaluateAlerts(alertDb, { now: alertNow });
  assert.ok(alertEval.active.some(a => a.rule === 'new_fatal_crash' && a.fingerprint === 'aaaa1111bbbb2222'));
  assert.equal(alertEval.active.some(a => a.fingerprint === 'cccc3333dddd4444'), false); // non-fatal ignored!
  assert.ok(alertEval.active.some(a => a.rule === 'low_crash_free_rate' && a.version === '3.0.1' && a.crashFreeRate === 80));
  assert.ok(alertEval.active.some(a => a.rule === 'error_impact' && a.fingerprint === 'eeee5555ffff6666' && a.kind === 'software'));
  assert.ok(alertEval.active.some(a => a.rule === 'version_fail_rate_spike' && a.version === '3.0.1' && a.prevVersion === '3.0.0'));
  // Webhook payload formatting
  assert.equal(buildWebhookPayload('https://open.feishu.cn/open-apis/bot/v2/hook/x', alertIso, alertEval.active).msg_type, 'text');
  assert.ok('content' in buildWebhookPayload('https://discord.com/api/webhooks/1/2', alertIso, alertEval.active));
  assert.ok('text' in buildWebhookPayload('https://api.telegram.org/bot1/sendMessage', alertIso, alertEval.active));

  // Rule 5: Collector silence (>24h) & stale backup (>36h) + CLI --dry-run
  const staleBackupsDir = join(root, 'stale-backups');
  await mkdir(staleBackupsDir, { recursive: true });
  const staleFile = join(staleBackupsDir, `insights-${alertDay}.db`);
  await writeFile(staleFile, 'stub');
  const oldDate = new Date(Date.now() - 48 * 3600_000);
  await utimes(staleFile, oldDate, oldDate);
  const oldRecv = new Date(Date.now() - 30 * 3600_000).toISOString();
  alertDb.prepare('UPDATE tasks SET received_at=?').run(oldRecv);
  alertDb.prepare('UPDATE errors SET received_at=?').run(oldRecv);
  alertDb.prepare('UPDATE crashes SET received_at=?').run(oldRecv);
  const silenceEval = evaluateAlerts(alertDb, { now: alertNow, backupsDir: staleBackupsDir });
  assert.ok(silenceEval.active.some(a => a.rule === 'collector_silence'));
  assert.ok(silenceEval.active.some(a => a.rule === 'stale_backup'));
  alertDb.close();
  const dryRunProc = spawnSync(process.execPath, ['alerts.mjs', '--dry-run'], {
    cwd: directory,
    env: { ...process.env, INSIGHTS_DB: alertDbPath, INSIGHTS_BACKUPS_DIR: staleBackupsDir },
    encoding: 'utf8',
  });
  assert.equal(dryRunProc.status, 0);
  const dryRunJson = JSON.parse(dryRunProc.stdout);
  assert.equal(dryRunJson.dryRun, true);
  assert.ok(dryRunJson.active.some(a => a.rule === 'collector_silence'));
  console.log('PASS alerts.mjs proactive alert rules (1-5), CLI --dry-run & webhook payloads');

  // 5d. Dashboard server live integration test (auth, POST /api/triage, GET /api/search, alerts + triage hydration)
  const dashStateDir = join(root, 'dash-state');
  await mkdir(dashStateDir, { recursive: true });
  const dashPort = await freePort();
  const dashOrigin = `http://127.0.0.1:${dashPort}`;
  const dashAlertsFile = join(root, 'alerts-state.json');
  await writeFile(dashAlertsFile, JSON.stringify({ updatedAt: alertIso, active: [{ id: 'demo:1', severity: 'critical', title: 'Test Alert', detail: 'Detail' }] }));
  const resetRun = spawnSync(process.execPath, ['server.mjs', 'reset'], {
    cwd: join(directory, 'dashboard'),
    env: { ...process.env, STATE: dashStateDir },
    input: 'TestAdminPassword!2026\n',
    encoding: 'utf8',
  });
  assert.equal(resetRun.status, 0);
  const dashChild = spawn(process.execPath, ['server.mjs'], {
    cwd: join(directory, 'dashboard'),
    env: {
      ...process.env,
      STATE: dashStateDir,
      PORT: String(dashPort),
      BIND: '127.0.0.1',
      ORIGIN: dashOrigin,
      INSIGHTS_DB: alertDbPath,
      INSIGHTS_ALERTS_STATE: dashAlertsFile,
    },
    stdio: 'inherit',
  });
  processes.add(dashChild);
  for (let k = 0; k < 60; k++) {
    try {
      const r = await fetch(`${dashOrigin}/dashboard/index.html`);
      if (r.ok) break;
    } catch { /* starting */ }
    await delay(50);
  }
  const loginRes = await fetch(`${dashOrigin}/dashboard/api/auth/login`, {
    method: 'POST',
    headers: { origin: dashOrigin, 'content-type': 'application/json' },
    body: JSON.stringify({ username: 'admin', password: 'TestAdminPassword!2026' }),
  });
  assert.equal(loginRes.status, 200);
  const rawCookie = loginRes.headers.get('set-cookie');
  const cookieHeader = rawCookie.split(';')[0];
  const triRes = await fetch(`${dashOrigin}/dashboard/api/triage`, {
    method: 'POST',
    headers: { origin: dashOrigin, 'content-type': 'application/json', cookie: cookieHeader },
    body: JSON.stringify({
      fingerprint: 'eeee5555ffff6666',
      status: 'fixed',
      fixed_version: '3.0.2',
      note: 'Fixed encoder fallback',
      issue_url: 'https://github.com/LengxiQwQ/live-photo-box/issues/99',
    }),
  });
  assert.equal(triRes.status, 200);
  const ovApi = await (await fetch(`${dashOrigin}/dashboard/api/overview?from=${alertDay}&to=${alertDay}`, {
    headers: { cookie: cookieHeader },
  })).json();
  assert.equal(ovApi.triage['eeee5555ffff6666'].status, 'fixed');
  assert.equal(ovApi.alerts.active.length, 1);
  const issueApi = await (await fetch(`${dashOrigin}/dashboard/api/issues/eeee5555ffff6666`, {
    headers: { cookie: cookieHeader },
  })).json();
  assert.equal(issueApi.triage['eeee5555ffff6666'].fixed_version, '3.0.2');
  const searchApi = await (await fetch(`${dashOrigin}/dashboard/api/search?q=eeee55&channel=NonDev`, {
    headers: { cookie: cookieHeader },
  })).json();
  assert.ok(searchApi.issues.some(x => x.fingerprint === 'eeee5555ffff6666'));
  const searchDevOnly = await (await fetch(`${dashOrigin}/dashboard/api/search?q=eeee55&channel=Dev`, {
    headers: { cookie: cookieHeader },
  })).json();
  assert.equal(searchDevOnly.issues.length, 0);
  await stop(dashChild);
  console.log('PASS dashboard/server.mjs live auth, triage.db persistence, alerts & /api/search');

  // 6. Retention rollup & archive table union queries in stats.mjs (fatal-only crashes + sessions rolled up)
  const oldDay = shiftDay(day, -120);
  const retDb = new DatabaseSync(dbPath);
  retDb.prepare("UPDATE tasks SET received_at = '2020-01-01T00:00:00.000Z', day = ?").run(oldDay);
  retDb.prepare('UPDATE task_routes SET day = ?').run(oldDay);
  retDb.prepare("UPDATE errors SET received_at = '2020-01-01T00:00:00.000Z', day = ?").run(oldDay);
  retDb.prepare("UPDATE crashes SET received_at = '2020-01-01T00:00:00.000Z', day = ?").run(oldDay);
  retDb.prepare("UPDATE sessions SET received_at = '2020-01-01T00:00:00.000Z', day = ?").run(oldDay);
  retDb.prepare("UPDATE update_events SET received_at = '2020-01-01T00:00:00.000Z', day = ?").run(oldDay);
  retDb.close();
  const rolled = await start(dbPath);
  const arch = await (await fetch(`${rolled.admin}/archive`)).json();
  assert.ok(arch.kpi.length >= 1);
  assert.ok(arch.routes.length >= 1);
  assert.ok(arch.errors.length >= 1);
  // ScanBlocked must NOT be rolled up into daily_kpi.tasks; only fatal crash (1) rolled up (not UnobservedTask!); sessions rolled up!
  const archGuiKpi = arch.kpi.filter(r => r.day === oldDay && r.surface === 'Gui');
  assert.equal(archGuiKpi.reduce((s, r) => s + r.tasks, 0), 3); // Merge, Split, EditSave (ScanBlocked excluded!)
  assert.equal(archGuiKpi.reduce((s, r) => s + r.succeeded_items, 0), 14);
  assert.equal(archGuiKpi.reduce((s, r) => s + r.hdr_degraded_count, 0), 1);
  assert.equal(archGuiKpi.reduce((s, r) => s + r.crashes, 0), 1); // Only Dispatcher (fatal), NOT UnobservedTask!
  assert.ok(archGuiKpi.reduce((s, r) => s + r.sessions, 0) >= 2);

  // Verify stats.mjs unions daily_routes, daily_errors, and daily_kpi (including perfArchive) for archived ranges
  const archReader = new DatabaseSync(dbPath, { readOnly: true });
  try {
    const archParams = new URLSearchParams({ from: oldDay, to: oldDay, surface: 'Gui' });
    const archCompat = query(archReader, 'compatibility', archParams);
    assert.equal(archCompat.current.archived, true);
    assert.ok(archCompat.current.routes.length >= 1);
    assert.ok(archCompat.current.routes.some(r => r.model === 'Xiaomi 15 Ultra' && r.requested === 'JpegMp4' && r.succeeded === 8));
    assert.equal(archCompat.current.archive[0].succeeded, 14);
    assert.equal(archCompat.current.archive[0].hdr_degraded, 1);

    const archIssues = query(archReader, 'issues', archParams);
    assert.ok(archIssues.current.issues.length >= 1);
    assert.ok(archIssues.current.trend.length >= 1);

    const archPerf = query(archReader, 'performance', archParams);
    assert.ok(archPerf.current.enc.some(e => e.selected_encoder === 'h264_nvenc'));
    assert.equal(archPerf.current.enc.some(e => e.selected_encoder === 'ProjectIsoBmffStreamRemux'), false);
    assert.ok(archPerf.current.perfArchive.length >= 1);
    assert.equal(archPerf.current.perfArchive[0].hdr_degraded_count, 1);
  } finally {
    archReader.close();
  }
  await stop(rolled.child);
  console.log('PASS retention rollup (fatal-only crashes, sessions, update_events) & archive union queries');
} finally {
  await Promise.all([...processes].map(stop));
  await rm(root, { recursive: true, force: true, maxRetries: 4, retryDelay: 100 });
}
