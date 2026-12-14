import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { createHash, randomBytes, randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { copyFile, mkdtemp, rm } from 'node:fs/promises';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { query } from './dashboard/stats.mjs';

const root = await mkdtemp(join(tmpdir(), 'lpb-insights-v2-verify-'));
const dbPath = join(root, 'v2.db');
const day = new Date().toISOString().slice(0, 10);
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
  // 1. Fresh v2 ingestion + poison-pill isolation + admin drill-down
  const live = await start(dbPath);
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
        eventId: sessionId, type: 'session_start', occurredAt: now, appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
        os: 'Windows 11 24H2', osBuild: '26100', arch: 'x64', distribution: 'Portable',
        gpuVendor: 'NVIDIA', gpuModel: 'RTX 4070', hwEncodersMask: 3, locale: 'zh-CN',
        ramBucket: '<=8GB', cpuBucket: '<=4c', settingsSnapshot: { hwMode: 'Auto', theme: 'Dark' },
        unknownFutureField: 123,
      },
      {
        eventId: taskId, taskId, type: 'task_completed', occurredAt: now, appVersion: '3.0.0-beta.2', channel: 'Beta', surface: 'Gui',
        operation: 'Merge', selection: 'Explicit', taskStatus: 'PartialFailed', durationMs: 4200,
        totalItems: 10, liveCount: 8, failedCount: 2, remuxCount: 6, reencodeCount: 2, hdrDegradedCount: 1, hwFallbackCount: 1,
        scanIssues: { UnmatchedPhoto: 3 },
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

  // Check dashboard + drill-downs
  const dash = await (await fetch(`${live.admin}/dashboard?from=${day}&to=${day}&channel=NonDev`)).json();
  assert.equal(dash.kpi.activeInstallations, 1);
  assert.equal(dash.kpi.tasks, 1);
  assert.equal(dash.kpi.products, 8);
  assert.equal(dash.kpi.failedItems, 2);
  assert.equal(dash.kpi.itemFailRate, 20);
  assert.equal(dash.kpi.crashes, 1);
  assert.equal(dash.kpi.uniqueBugs, 1);
  assert.equal(dash.cameras[0].camera, 'Xiaomi 15 Ultra');
  assert.equal(dash.environments[0].gpuVendor, 'NVIDIA');
  assert.equal(dash.environments[0].ramBucket, '<=8GB');
  assert.equal(dash.environments[0].cpuBucket, '<=4c');
  assert.equal(dash.scanIssues[0].code, 'UnmatchedPhoto');
  assert.equal(dash.versionComparison[0].version, '3.0.0-beta.2');

  const fp = dash.issues[0].fingerprint;
  const reader = new DatabaseSync(dbPath, { readOnly: true });
  try {
    const filters = new URLSearchParams({ from: day, to: day, surface: 'Gui', compare: '1' });
    for (const page of ['overview', 'acquisition', 'retention', 'usage', 'compatibility',
      'performance', 'issues', 'releases', 'audience']) {
      const result = query(reader, page, filters);
      assert.equal(result.current.daily[0].products, 8);
      assert.equal(result.previous.users, 0);
      assert.doesNotMatch(JSON.stringify(result), /token_hash/);
    }
    assert.equal(query(reader, 'issues', filters).current.issues[0].hits, 2);
    assert.equal(query(reader, 'tasks/' + taskId, filters).routes[0].failed_count, 2);
    assert.equal(query(reader, 'issues/' + fp, filters).errors.length, 1);
    assert.doesNotMatch(JSON.stringify(query(reader, 'installations/' + installId, filters)), /token_hash/);
    filters.set('surface', 'Cli');
    assert.equal(query(reader, 'compatibility', filters).current.routes.length, 0);
    filters.set('from', '2026-02-30');
    assert.throws(() => query(reader, 'usage', filters), RangeError);
  } finally {
    reader.close();
  }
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
  assert.equal(dashAfterV1.kpi.tasks, 2);
  console.log('PASS /v1/batches backward compatibility');

  // 3. Backup verification
  const backupRun = spawnSync(process.execPath, ['backup.mjs'], {
    cwd: directory, env: { ...process.env, INSIGHTS_DB: dbPath }, stdio: 'inherit',
  });
  assert.equal(backupRun.status, 0);
  const copyPath = join(root, 'backup-check.db');
  await copyFile(join(root, 'backups', `insights-${day}.db`), copyPath);
  const checkDb = new DatabaseSync(copyPath, { readOnly: true });
  assert.equal(checkDb.prepare('SELECT count(*) AS c FROM tasks').get().c, 2);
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
  console.log('PASS automatic legacy v1 -> v2 schema & data migration');

  // 5. Retention rollup test
  const retDb = new DatabaseSync(dbPath);
  retDb.exec("UPDATE tasks SET received_at = '2020-01-01T00:00:00.000Z'");
  retDb.exec("UPDATE errors SET received_at = '2020-01-01T00:00:00.000Z'");
  retDb.exec("UPDATE crashes SET received_at = '2020-01-01T00:00:00.000Z'");
  retDb.close();
  const rolled = await start(dbPath);
  const arch = await (await fetch(`${rolled.admin}/archive`)).json();
  assert.ok(arch.kpi.length >= 1);
  assert.ok(arch.routes.length >= 1);
  assert.ok(arch.errors.length >= 1);
  await stop(rolled.child);
  console.log('PASS retention rollup into permanent daily_kpi / daily_routes / daily_errors');
} finally {
  await Promise.all([...processes].map(stop));
  await rm(root, { recursive: true, force: true, maxRetries: 4, retryDelay: 100 });
}
