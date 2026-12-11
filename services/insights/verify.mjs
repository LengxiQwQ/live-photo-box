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

const root = await mkdtemp(join(tmpdir(), 'lpb-insights-verify-'));
const dbPath = join(root, 'test.db');
const day = new Date().toISOString().slice(0, 10);
const directory = fileURLToPath(new URL('.', import.meta.url));
const processes = new Set();
const privateSample = 'PRIVATE-FILE-IDENTIFIER';

async function freePort() {
  const server = createServer().listen(0, '127.0.0.1');
  await once(server, 'listening');
  const { port } = server.address();
  await new Promise(resolve => server.close(resolve));
  return port;
}

async function start(database = dbPath, deletionLog = dbPath + '.deletions', restore = false) {
  const port = await freePort();
  const adminPort = await freePort();
  const env = { ...process.env, INSIGHTS_DB: database, INSIGHTS_DELETIONS_DB: deletionLog,
    INSIGHTS_RESTORE: restore ? '1' : '0',
    INSIGHTS_BIND: '127.0.0.1', INSIGHTS_PORT: String(port), INSIGHTS_ADMIN_PORT: String(adminPort),
    INSIGHTS_GEOLITE_CITY: '', INSIGHTS_TRUST_CADDY: '0' };
  const child = spawn(process.execPath, ['server.mjs'], { cwd: directory, env, stdio: 'inherit' });
  processes.add(child);
  const endpoint = 'http://127.0.0.1:' + port;
  for (let attempts = 0; attempts < 80; attempts++) {
    if (child.exitCode !== null) throw new Error('Collector failed to start');
    try { if ((await fetch(endpoint + '/health')).ok) return { endpoint, admin: 'http://127.0.0.1:' + adminPort, child }; }
    catch { /* The loopback listener may still be starting. */ }
    await delay(50);
  }
  throw new Error('Collector did not become ready');
}

async function stop(child) {
  if (child.exitCode !== null || child.signalCode !== null) return;
  const exit = once(child, 'exit');
  child.kill();
  await exit;
}

const installation = randomBytes(16).toString('hex');
const authorization = 'Bearer ' + randomBytes(32).toString('hex');
const headers = { authorization, 'content-type': 'application/json' };
const task = { id: randomUUID(), created: new Date().toISOString(), version: '3.0.0-beta.1',
  kind: 'task', operation: 'split', routes: [{ operation: 'Split', source: 'Oppo', target: 'Apple',
    selection: 'Explicit', format: 'JpegMov', actualFormat: 'Jpeg-Mov', camera: 'iPhone17', exported: 1,
    failed: 0, cancelled: 0, path: 'C:/Private/' + privateSample }], fullExif: { gps: privateSample } };
const fault = { id: randomUUID(), created: task.created, version: task.version, kind: 'error', operation: 'split',
  errors: [{ count: 2, error: { stage: 'Cleanup', code: 'CleanupFailed', evidence: 'WorkspaceCleanup',
    confidence: 'confirmed', cleanupState: 'Incomplete', rawError: privateSample }, exportCompleted: true }] };
const active = { id: randomUUID(), created: task.created, version: task.version, kind: 'active', operation: 'Active' };
const noWork = { id: randomUUID(), created: task.created, version: task.version, kind: 'task', operation: 'split',
  taskStatus: 'NoWork', routes: [] };
const counted = { id: randomUUID(), created: task.created, version: task.version, kind: 'task', operation: 'repair',
  routes: [{ operation: 'Repair', exported: 0, failed: 0, cancelled: 0, skipped: 1,
    unsupported: 2, notNeeded: 3, unstarted: 4 }] };
const batch = { installation, records: [task, fault, active, noWork, counted], usage: true, diagnostics: true, region: false, camera: true };
const removal = '/v1/installations/' + installation;
const post = (server, body, requestHeaders = headers) =>
  fetch(server.endpoint + '/v1/batches', { method: 'POST', headers: requestHeaders, body: JSON.stringify(body) });

try {
  const live = await start();
  assert.equal((await fetch(live.endpoint + '/dashboard')).status, 404);
  assert.equal((await post(live, batch, { 'content-type': 'application/json' })).status, 401);
  assert.equal((await post(live, { ...batch, diagnostics: false })).status, 400);
  assert.equal((await post(live, { ...batch, camera: false })).status, 400);
  assert.equal((await post(live, { ...batch, records: [{ ...task, routes: [{ ...task.routes[0], camera: privateSample }] }] })).status, 400);
  assert.equal((await post(live, { ...batch, records: [{ ...noWork, taskStatus: undefined }] })).status, 400);
  assert.equal((await post(live, { ...batch, records: [{ ...counted, routes: [{ ...counted.routes[0], skipped: -1 }] }] })).status, 400);
  assert.equal((await post(live, { ...batch, records: [{ ...counted, routes: [{ ...counted.routes[0], unstarted: '0' }] }] })).status, 400);
  assert.equal((await post(live, { ...batch, ignored: 'x'.repeat(128 * 1024) })).status, 413);
  console.log('PASS isolated loopback: private routes, credentials, consent, camera allowlist and size cap');

  // The first client leaves the reply unread. The same IDs are retried.
  const abandonedReceipt = await post(live, batch);
  assert.equal(abandonedReceipt.status, 200);
  await abandonedReceipt.body.cancel();
  assert.deepEqual(await (await post(live, batch)).json(), { acknowledged: [task.id, fault.id, active.id, noWork.id, counted.id] });
  const details = await (await fetch(live.admin + '/installation/' + installation)).json();
  assert.equal(details.records.length, 5);
  assert.equal(details.region, null);
  assert.ok(!JSON.stringify(details).includes(privateSample));
  assert.ok(!JSON.stringify(details).includes(authorization));
  assert.match(details.records.find(row => row.kind === 'error').copyReport, /WorkspaceCleanup.*|Incomplete/s);
  const storedOld = details.records.find(row => row.id === task.id.toLowerCase()).payload.routes[0];
  const storedNew = details.records.find(row => row.id === counted.id.toLowerCase()).payload.routes[0];
  assert.equal(storedOld.skipped, null);
  assert.deepEqual([storedNew.skipped, storedNew.unsupported, storedNew.notNeeded, storedNew.unstarted], [1, 2, 3, 4]);
  assert.equal(details.records.find(row => row.id === noWork.id.toLowerCase()).payload.taskStatus, 'NoWork');
  assert.equal((await fetch(live.endpoint + removal, { method: 'DELETE', headers })).status, 404);
  assert.equal((await (await fetch(live.admin + '/installation/' + installation)).json()).records.length, 5);
  const taskSummary = (await (await fetch(live.admin + '/dashboard?from=' + day + '&to=' + day)).json()).taskSummary[0];
  assert.equal(taskSummary.noWork, 1);
  assert.deepEqual([taskSummary.skipped, taskSummary.unsupported, taskSummary.notNeeded, taskSummary.unstarted], [1, 2, 3, 4]);
  const overview = await (await fetch(live.admin + '/dashboard?from=' + day + '&to=' + day)).json();
  assert.equal(overview.routes[0].tasks, 1);
  assert.equal(overview.routes[0].livePhotos, 1);
  assert.equal(overview.trend[0].active, 1);
  assert.equal(overview.issues[0].occurrences, 2);
  assert.equal(overview.cameras[0].camera, 'iPhone17');
  assert.equal(overview.regions[0].country, null);
  const html = await (await fetch(live.admin)).text();
  assert.match(html, /安装详情/);
  new Function(html.match(/<script>([\s\S]+)<\/script>/)[1]);
  console.log('PASS isolated loopback: replay makes three stored records, safe fields only, reports and dashboard queries');

  const backup = spawnSync(process.execPath, ['backup.mjs'], { cwd: directory,
    env: { ...process.env, INSIGHTS_DB: dbPath }, stdio: 'inherit' });
  assert.equal(backup.status, 0);
  const restoredPath = join(root, 'restored.db');
  await copyFile(join(root, 'backups', 'insights-' + day + '.db'), restoredPath);
  const restoredBeforeLegacyLedger = new DatabaseSync(restoredPath, { readOnly: true });
  assert.equal(restoredBeforeLegacyLedger.prepare('SELECT count(*) AS count FROM records').get().count, 5);
  restoredBeforeLegacyLedger.close();
  const legacyLedger = new DatabaseSync(dbPath + '.deletions');
  legacyLedger.prepare('INSERT INTO removed VALUES (?,?)').run(installation,
    createHash('sha256').update(authorization.slice('Bearer '.length)).digest('hex'));
  legacyLedger.close();
  await stop(live.child);
  const refusedRestore = spawnSync(process.execPath, ['server.mjs'], { cwd: directory, encoding: 'utf8', timeout: 5000,
    env: { ...process.env, INSIGHTS_RESTORE: '1', INSIGHTS_DB: restoredPath,
      INSIGHTS_DELETIONS_DB: restoredPath + '.missing-deletions' } });
  assert.equal(refusedRestore.status, 1);
  assert.match(refusedRestore.stderr, /requires the current deletion ledger/);
  const restored = await start(restoredPath, dbPath + '.deletions', true);
  assert.equal((await (await fetch(restored.admin + '/installation/' + installation)).json()).records.length, 0);
  assert.equal((await post(restored, batch)).status, 403);
  console.log('PASS isolated loopback: online backup opens and restore applies a legacy deletion ledger');

  const archivedPath = join(root, 'archive.db');
  const archiveSource = await start(archivedPath, archivedPath + '.deletions');
  assert.equal((await post(archiveSource, batch)).status, 200);
  await stop(archiveSource.child);
  const expired = new DatabaseSync(archivedPath);
  expired.exec("UPDATE records SET received = '2000-01-01T00:00:00.000Z'");
  expired.close();
  const archiveRestart = await start(archivedPath, archivedPath + '.deletions');
  const archived = await (await fetch(archiveRestart.admin + '/archive')).json();
  assert.equal(archived.reduce((sum, row) => sum + row.records, 0), 5);
  assert.ok(!JSON.stringify(archived).includes(installation));
  assert.equal((await (await fetch(archiveRestart.admin + '/installations')).json()).length, 0);
  console.log('PASS isolated loopback: retention archives expired details without an installation ID');
} finally {
  await Promise.all([...processes].map(stop));
  await rm(root, { recursive: true, force: true, maxRetries: 4, retryDelay: 100 });
}
