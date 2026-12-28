import { createHash } from 'node:crypto';
import { DatabaseSync } from 'node:sqlite';

export const CURRENT_SCHEMA_VERSION = 6;

export const NON_WORK_STATUSES = ['ScanBlocked', 'NoWork', 'PreparationFailed', 'CancelledBeforeWork'];
const NON_WORK_SQL = NON_WORK_STATUSES.map(s => `'${s}'`).join(',');

export const NON_FATAL_CRASH_SOURCES = new Set(['UnobservedTask', 'Cleanup', 'Layout']);
export const FATAL_CRASH_SQL = "crash_source NOT IN ('UnobservedTask','Cleanup','Layout')";

function parseSemVer(raw) {
  const s = String(raw ?? '').trim();
  if (!s || s.toLowerCase() === 'unknown') return { tier: -1, nums: [], pre: null, raw: s };
  const m = /^v?(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$/.exec(s);
  if (!m) return { tier: 0, nums: [], pre: null, raw: s.toLowerCase() };
  if (m[4] !== undefined) {
    return { tier: 1, nums: [+m[1], +m[2], +m[3], +m[4]], pre: m[5] ? m[5].split('.') : null, raw: s };
  }
  return { tier: 2, nums: [+m[1], +m[2], +m[3]], pre: m[5] ? m[5].split('.') : null, raw: s };
}

function comparePre(a, b) {
  if (!a && !b) return 0;
  if (!a) return 1;
  if (!b) return -1;
  const len = Math.max(a.length, b.length);
  for (let i = 0; i < len; i++) {
    if (i >= a.length) return -1;
    if (i >= b.length) return 1;
    const x = a[i], y = b[i];
    const xNum = /^\d+$/.test(x), yNum = /^\d+$/.test(y);
    if (xNum && yNum) {
      if (+x !== +y) return +x - +y;
    } else if (xNum !== yNum) {
      return xNum ? -1 : 1;
    } else {
      const cmp = x.toLowerCase().localeCompare(y.toLowerCase(), 'en');
      if (cmp !== 0) return cmp;
    }
  }
  return 0;
}

export function compareVersions(a, b) {
  const pa = parseSemVer(a);
  const pb = parseSemVer(b);
  if (pa.tier !== pb.tier) return pb.tier - pa.tier;
  if (pa.tier <= 0) return pb.raw.localeCompare(pa.raw, 'en');
  const len = Math.max(pa.nums.length, pb.nums.length);
  for (let i = 0; i < len; i++) {
    const diff = (pb.nums[i] || 0) - (pa.nums[i] || 0);
    if (diff !== 0) return diff;
  }
  const preCmp = comparePre(pa.pre, pb.pre);
  if (preCmp !== 0) return -preCmp;
  return pb.raw.localeCompare(pa.raw, 'en');
}

export function computeSucceededItems(operation, liveCount, imageCount, videoCount) {
  if (operation === 'Split' && liveCount === 0 && imageCount > 0 && videoCount > 0) {
    return Math.max(imageCount, videoCount);
  }
  return liveCount + imageCount + videoCount;
}

export function normalizeOperation(raw) {
  if (typeof raw !== 'string' || !raw.trim()) return 'Unknown';
  const key = raw.trim().toLowerCase();
  const map = {
    merge: 'Merge',
    split: 'Split',
    repair: 'Repair',
    quickrepair: 'QuickRepair',
    editsave: 'EditSave',
    cover: 'Cover',
    convert: 'Convert',
    exportframe: 'ExportFrame',
    exportframes: 'ExportFrames',
    exportvideo: 'ExportVideo',
    exportgif: 'ExportGif',
    update: 'Update',
    editor: 'Editor',
    startup: 'Startup',
    shutdown: 'Shutdown',
    crash: 'Crash',
    cli: 'Cli',
    active: 'Active',
  };
  return map[key] || raw.trim().slice(0, 64);
}

export function inferChannel(version, explicit) {
  if (explicit && ['Beta', 'Stable', 'Dev'].includes(explicit)) return explicit;
  if (typeof version === 'string') {
    if (/-beta\b/i.test(version) || /-rc\b/i.test(version) || /-alpha\b/i.test(version)) return 'Beta';
    if (/^\d+\.\d+\.\d+\.\d+$/.test(version) || version === 'dev' || version === 'unknown') return 'Dev';
  }
  return 'Stable';
}

export function inferSurface(rawOp, explicit) {
  if (explicit && ['Gui', 'Cli'].includes(explicit)) return explicit;
  if (typeof rawOp === 'string' && rawOp.length > 0 && rawOp === rawOp.toLowerCase()) return 'Cli';
  return 'Gui';
}

export function fingerprintOf(...parts) {
  return createHash('sha256').update(parts.map(p => String(p ?? '')).join('|')).digest('hex').slice(0, 16);
}

export function transaction(db, work) {
  db.exec('BEGIN IMMEDIATE');
  try {
    const result = work();
    db.exec('COMMIT');
    return result;
  } catch (error) {
    try { db.exec('ROLLBACK'); } catch { /* ignore */ }
    throw error;
  }
}

function tableExists(db, name) {
  return Boolean(db.prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name=?").get(name));
}

function hasColumn(db, table, col) {
  if (!tableExists(db, table)) return false;
  return db.prepare(`PRAGMA table_info(${table})`).all().some(r => r.name === col);
}

function createV2Schema(db) {
  db.exec(`
    CREATE TABLE IF NOT EXISTS installations (
      id TEXT PRIMARY KEY,
      token_hash TEXT NOT NULL,
      first_seen TEXT NOT NULL,
      last_seen TEXT NOT NULL,
      last_version TEXT NOT NULL DEFAULT 'unknown',
      channel TEXT NOT NULL DEFAULT 'Stable',
      surface TEXT NOT NULL DEFAULT 'Gui',
      os TEXT,
      os_build TEXT,
      arch TEXT,
      distribution TEXT,
      cli_distribution TEXT,
      gpu_vendor TEXT,
      gpu_model TEXT,
      gpu_driver TEXT,
      hw_encoders_mask INTEGER,
      locale TEXT,
      app_language TEXT,
      ram_bucket TEXT,
      cpu_bucket TEXT,
      settings_json TEXT,
      session_seen TEXT,
      country TEXT,
      subdivision TEXT,
      total_tasks INTEGER NOT NULL DEFAULT 0,
      total_errors INTEGER NOT NULL DEFAULT 0,
      total_crashes INTEGER NOT NULL DEFAULT 0
    );

    CREATE TABLE IF NOT EXISTS daily_active (
      day TEXT NOT NULL,
      installation_id TEXT NOT NULL REFERENCES installations(id),
      version TEXT NOT NULL,
      channel TEXT NOT NULL,
      surface TEXT NOT NULL,
      PRIMARY KEY (day, installation_id, surface, version)
    );
    CREATE INDEX IF NOT EXISTS idx_daily_active_day_ver ON daily_active(day, version, channel);

    CREATE TABLE IF NOT EXISTS sessions (
      session_id TEXT PRIMARY KEY,
      installation_id TEXT NOT NULL REFERENCES installations(id),
      occurred_at TEXT NOT NULL,
      received_at TEXT NOT NULL,
      day TEXT NOT NULL,
      version TEXT NOT NULL,
      prev_version TEXT,
      channel TEXT NOT NULL,
      surface TEXT NOT NULL,
      startup_ms INTEGER,
      unclean_prev_exit INTEGER NOT NULL DEFAULT 0
    );
    CREATE INDEX IF NOT EXISTS idx_sessions_day_ver ON sessions(day, version, channel);
    CREATE INDEX IF NOT EXISTS idx_sessions_install ON sessions(installation_id, occurred_at DESC);

    CREATE TABLE IF NOT EXISTS update_events (
      event_id TEXT PRIMARY KEY,
      installation_id TEXT NOT NULL REFERENCES installations(id),
      occurred_at TEXT NOT NULL,
      received_at TEXT NOT NULL,
      day TEXT NOT NULL,
      version TEXT NOT NULL,
      target_version TEXT,
      channel TEXT NOT NULL,
      surface TEXT NOT NULL,
      action TEXT NOT NULL,
      error_code TEXT,
      native_code TEXT
    );
    CREATE INDEX IF NOT EXISTS idx_updates_day_ver ON update_events(day, version, channel, action);

    CREATE TABLE IF NOT EXISTS ingest_metrics (
      hour TEXT NOT NULL,
      status_code INTEGER NOT NULL,
      requests INTEGER NOT NULL DEFAULT 0,
      accepted INTEGER NOT NULL DEFAULT 0,
      rejected INTEGER NOT NULL DEFAULT 0,
      PRIMARY KEY (hour, status_code)
    );

    CREATE TABLE IF NOT EXISTS tasks (
      task_id TEXT PRIMARY KEY,
      installation_id TEXT NOT NULL REFERENCES installations(id),
      occurred_at TEXT NOT NULL,
      received_at TEXT NOT NULL,
      day TEXT NOT NULL,
      version TEXT NOT NULL,
      channel TEXT NOT NULL,
      surface TEXT NOT NULL,
      operation TEXT NOT NULL,
      selection TEXT NOT NULL DEFAULT 'Unknown',
      task_status TEXT NOT NULL DEFAULT 'Completed',
      duration_ms INTEGER NOT NULL DEFAULT 0,
      total_items INTEGER NOT NULL DEFAULT 0,
      succeeded_items INTEGER NOT NULL DEFAULT 0,
      live_count INTEGER NOT NULL DEFAULT 0,
      image_count INTEGER NOT NULL DEFAULT 0,
      video_count INTEGER NOT NULL DEFAULT 0,
      failed_count INTEGER NOT NULL DEFAULT 0,
      cancelled_count INTEGER NOT NULL DEFAULT 0,
      skipped_count INTEGER NOT NULL DEFAULT 0,
      unsupported_count INTEGER NOT NULL DEFAULT 0,
      not_needed_count INTEGER NOT NULL DEFAULT 0,
      remux_count INTEGER NOT NULL DEFAULT 0,
      reencode_count INTEGER NOT NULL DEFAULT 0,
      hdr_degraded_count INTEGER NOT NULL DEFAULT 0,
      hw_fallback_count INTEGER NOT NULL DEFAULT 0,
      scan_issues_json TEXT,
      edit_features_mask INTEGER,
      media_sample_json TEXT
    );
    CREATE INDEX IF NOT EXISTS idx_tasks_day_ver ON tasks(day, version, channel);
    CREATE INDEX IF NOT EXISTS idx_tasks_install ON tasks(installation_id, occurred_at DESC);
    CREATE INDEX IF NOT EXISTS idx_tasks_failed ON tasks(failed_count DESC, occurred_at DESC);

    CREATE TABLE IF NOT EXISTS task_routes (
      id INTEGER PRIMARY KEY AUTOINCREMENT,
      task_id TEXT NOT NULL REFERENCES tasks(task_id) ON DELETE CASCADE,
      day TEXT NOT NULL,
      version TEXT NOT NULL,
      channel TEXT NOT NULL,
      operation TEXT NOT NULL,
      source_protocol TEXT,
      target_protocol TEXT,
      requested_format TEXT,
      actual_format TEXT,
      camera_model TEXT,
      selected_encoder TEXT,
      succeeded_items INTEGER NOT NULL DEFAULT 0,
      live_count INTEGER NOT NULL DEFAULT 0,
      image_count INTEGER NOT NULL DEFAULT 0,
      video_count INTEGER NOT NULL DEFAULT 0,
      failed_count INTEGER NOT NULL DEFAULT 0,
      cancelled_count INTEGER NOT NULL DEFAULT 0,
      skipped_count INTEGER NOT NULL DEFAULT 0,
      unsupported_count INTEGER NOT NULL DEFAULT 0,
      not_needed_count INTEGER NOT NULL DEFAULT 0,
      avg_duration_ms INTEGER NOT NULL DEFAULT 0
    );
    CREATE INDEX IF NOT EXISTS idx_routes_task ON task_routes(task_id);
    CREATE INDEX IF NOT EXISTS idx_routes_day_ver ON task_routes(day, version, channel, operation);
    CREATE INDEX IF NOT EXISTS idx_routes_camera ON task_routes(camera_model, day);

    CREATE TABLE IF NOT EXISTS errors (
      event_id TEXT PRIMARY KEY,
      task_id TEXT,
      installation_id TEXT NOT NULL REFERENCES installations(id),
      occurred_at TEXT NOT NULL,
      received_at TEXT NOT NULL,
      day TEXT NOT NULL,
      version TEXT NOT NULL,
      channel TEXT NOT NULL,
      surface TEXT NOT NULL,
      operation TEXT NOT NULL,
      stage TEXT NOT NULL,
      sub_stage TEXT,
      category TEXT NOT NULL,
      exception_type TEXT,
      error_code TEXT NOT NULL,
      native_code TEXT,
      hresult TEXT,
      fingerprint TEXT NOT NULL,
      stack_summary TEXT,
      source_protocol TEXT,
      target_protocol TEXT,
      requested_format TEXT,
      selected_encoder TEXT,
      fallback_reason TEXT,
      camera_model TEXT,
      media_profile_json TEXT,
      occurrences INTEGER NOT NULL DEFAULT 1
    );
    CREATE INDEX IF NOT EXISTS idx_errors_task ON errors(task_id);
    CREATE INDEX IF NOT EXISTS idx_errors_fp ON errors(fingerprint, version, channel);
    CREATE INDEX IF NOT EXISTS idx_errors_day_ver ON errors(day, version, channel);

    CREATE TABLE IF NOT EXISTS crashes (
      event_id TEXT PRIMARY KEY,
      installation_id TEXT NOT NULL REFERENCES installations(id),
      occurred_at TEXT NOT NULL,
      received_at TEXT NOT NULL,
      day TEXT NOT NULL,
      version TEXT NOT NULL,
      channel TEXT NOT NULL,
      surface TEXT NOT NULL,
      crash_source TEXT NOT NULL,
      exception_type TEXT NOT NULL,
      hresult TEXT,
      fingerprint TEXT NOT NULL,
      stack_summary TEXT,
      active_operation TEXT,
      uptime_sec INTEGER
    );
    CREATE INDEX IF NOT EXISTS idx_crashes_fp ON crashes(fingerprint, version, channel);
    CREATE INDEX IF NOT EXISTS idx_crashes_day_ver ON crashes(day, version, channel);

    CREATE TABLE IF NOT EXISTS daily_kpi (
      day TEXT NOT NULL,
      version TEXT NOT NULL,
      channel TEXT NOT NULL,
      surface TEXT NOT NULL,
      dau INTEGER NOT NULL DEFAULT 0,
      tasks INTEGER NOT NULL DEFAULT 0,
      succeeded_items INTEGER NOT NULL DEFAULT 0,
      total_items INTEGER NOT NULL DEFAULT 0,
      live_count INTEGER NOT NULL DEFAULT 0,
      image_count INTEGER NOT NULL DEFAULT 0,
      video_count INTEGER NOT NULL DEFAULT 0,
      failed_count INTEGER NOT NULL DEFAULT 0,
      unsupported_count INTEGER NOT NULL DEFAULT 0,
      crashes INTEGER NOT NULL DEFAULT 0,
      total_duration_ms INTEGER NOT NULL DEFAULT 0,
      remux_count INTEGER NOT NULL DEFAULT 0,
      reencode_count INTEGER NOT NULL DEFAULT 0,
      hdr_degraded_count INTEGER NOT NULL DEFAULT 0,
      hw_fallback_count INTEGER NOT NULL DEFAULT 0,
      sessions INTEGER NOT NULL DEFAULT 0,
      PRIMARY KEY (day, version, channel, surface)
    );

    CREATE TABLE IF NOT EXISTS daily_routes (
      day TEXT NOT NULL,
      version TEXT NOT NULL,
      channel TEXT NOT NULL,
      surface TEXT NOT NULL DEFAULT '',
      operation TEXT NOT NULL,
      source_protocol TEXT NOT NULL DEFAULT '',
      target_protocol TEXT NOT NULL DEFAULT '',
      requested_format TEXT NOT NULL DEFAULT '',
      actual_format TEXT NOT NULL DEFAULT '',
      camera_model TEXT NOT NULL DEFAULT '',
      selected_encoder TEXT NOT NULL DEFAULT '',
      tasks INTEGER NOT NULL DEFAULT 0,
      succeeded_items INTEGER NOT NULL DEFAULT 0,
      live_count INTEGER NOT NULL DEFAULT 0,
      image_count INTEGER NOT NULL DEFAULT 0,
      video_count INTEGER NOT NULL DEFAULT 0,
      failed_count INTEGER NOT NULL DEFAULT 0,
      unsupported_count INTEGER NOT NULL DEFAULT 0,
      PRIMARY KEY (day, version, channel, surface, operation, source_protocol, target_protocol, requested_format, actual_format, camera_model, selected_encoder)
    );

    CREATE TABLE IF NOT EXISTS daily_errors (
      day TEXT NOT NULL,
      version TEXT NOT NULL,
      channel TEXT NOT NULL,
      surface TEXT NOT NULL DEFAULT '',
      fingerprint TEXT NOT NULL,
      operation TEXT NOT NULL,
      stage TEXT NOT NULL,
      exception_type TEXT NOT NULL DEFAULT '',
      error_code TEXT NOT NULL DEFAULT '',
      native_code TEXT NOT NULL DEFAULT '',
      occurrences INTEGER NOT NULL DEFAULT 0,
      installations INTEGER NOT NULL DEFAULT 0,
      PRIMARY KEY (day, version, channel, surface, fingerprint)
    );
  `);
}

function migrateLegacyV1Data(db) {
  const hasLegacyInstalls = tableExists(db, 'installations') && hasColumn(db, 'installations', 'token');
  const hasLegacyRecords = tableExists(db, 'records') && hasColumn(db, 'records', 'payload');
  if (!hasLegacyInstalls && !hasLegacyRecords) {
    createV2Schema(db);
    return;
  }

  db.exec('PRAGMA foreign_keys = OFF');
  try {
    if (hasLegacyInstalls && !tableExists(db, 'legacy_installations_v1')) {
      db.exec('ALTER TABLE installations RENAME TO legacy_installations_v1');
    }
    if (hasLegacyRecords && !tableExists(db, 'legacy_records_v1')) {
      db.exec('ALTER TABLE records RENAME TO legacy_records_v1');
    }
    if (tableExists(db, 'regions') && !tableExists(db, 'legacy_regions_v1')) {
      db.exec('ALTER TABLE regions RENAME TO legacy_regions_v1');
    }
    if (tableExists(db, 'daily_totals') && !tableExists(db, 'legacy_daily_totals_v1')) {
      db.exec('ALTER TABLE daily_totals RENAME TO legacy_daily_totals_v1');
    }

    createV2Schema(db);

    const now = new Date().toISOString();
    const insertInst = db.prepare(`
      INSERT OR IGNORE INTO installations (id, token_hash, first_seen, last_seen, last_version, channel, surface)
      VALUES (?, ?, ?, ?, 'unknown', 'Beta', 'Gui')
    `);
    if (tableExists(db, 'legacy_installations_v1')) {
      for (const row of db.prepare('SELECT id, token, deleted FROM legacy_installations_v1 WHERE deleted = 0').all()) {
        insertInst.run(row.id, row.token, now, now);
      }
    }

    if (tableExists(db, 'legacy_regions_v1')) {
      const updateRegion = db.prepare('UPDATE installations SET country = ?, subdivision = ? WHERE id = ?');
      for (const row of db.prepare(`
        SELECT installation, country, subdivision FROM legacy_regions_v1
        GROUP BY installation HAVING day = max(day)
      `).all()) {
        updateRegion.run(row.country, row.subdivision ?? null, row.installation);
      }
    }

    const stmts = prepareStatements(db);
    if (tableExists(db, 'legacy_records_v1')) {
      const rows = db.prepare(`
        SELECT r.id, r.installation, r.received, r.created, r.kind, r.version, r.operation, r.payload
        FROM legacy_records_v1 r
        INNER JOIN installations i ON i.id = r.installation
        ORDER BY r.created ASC
      `).all();
      const updateLegacyProfile = db.prepare('UPDATE installations SET last_version=?,channel=?,surface=? WHERE id=?');
      for (const row of rows) {
        let payload;
        try { payload = JSON.parse(row.payload); } catch { continue; }
        const channel = inferChannel(row.version);
        const surface = inferSurface(row.operation);
        const day = row.created.slice(0, 10);

        // Ensure installation row exists
        updateLegacyProfile.run(row.version, channel, surface, row.installation);
        stmts.upsertDailyActive.run(day, row.installation, row.version, channel, surface);

        if (row.kind === 'task') {
          insertLegacyTask(stmts, row, payload, channel, surface);
        } else if (row.kind === 'error') {
          insertLegacyErrors(stmts, row, payload, channel, surface);
        }
      }
    }

    // Recompute installation stats accurately from migrated tables
    db.exec(`
      UPDATE installations SET
        first_seen = COALESCE((SELECT min(occurred_at) FROM (
          SELECT occurred_at FROM tasks WHERE installation_id = installations.id
          UNION ALL SELECT occurred_at FROM errors WHERE installation_id = installations.id
          UNION ALL SELECT day || 'T00:00:00.000Z' FROM daily_active WHERE installation_id = installations.id
        )), first_seen),
        last_seen = COALESCE((SELECT max(occurred_at) FROM (
          SELECT occurred_at FROM tasks WHERE installation_id = installations.id
          UNION ALL SELECT occurred_at FROM errors WHERE installation_id = installations.id
          UNION ALL SELECT day || 'T00:00:00.000Z' FROM daily_active WHERE installation_id = installations.id
        )), last_seen),
        total_tasks = (SELECT count(*) FROM tasks WHERE installation_id = installations.id AND task_status NOT IN (${NON_WORK_SQL})),
        total_errors = (SELECT coalesce(sum(occurrences), 0) FROM errors WHERE installation_id = installations.id),
        total_crashes = (SELECT count(*) FROM crashes WHERE installation_id = installations.id AND ${FATAL_CRASH_SQL})
    `);
  } finally {
    db.exec('PRAGMA foreign_keys = ON');
  }
}

export function insertLegacyTask(stmts, row, payload, channel, surface) {
  const routes = Array.isArray(payload.routes) ? payload.routes : [];
  const op = normalizeOperation(row.operation);
  const day = row.created.slice(0, 10);
  let live = 0, img = 0, vid = 0, fail = 0, cancel = 0, skip = 0, unsup = 0, notNeed = 0;
  let selection = 'Unknown';
  const preparedRoutes = routes.map(r => {
    const rOp = normalizeOperation(r.operation || op);
    const rLive = r.exported || 0;
    const rImg = r.images || 0;
    const rVid = r.videos || 0;
    const rFail = r.failed || 0;
    const rCancel = r.cancelled || 0;
    const rSkip = r.skipped || 0;
    const rUnsup = r.unsupported || 0;
    const rNotNeed = r.notNeeded || 0;
    const rSucceeded = computeSucceededItems(rOp, rLive, rImg, rVid);
    live += rLive;
    img += rImg;
    vid += rVid;
    fail += rFail;
    cancel += rCancel;
    skip += rSkip;
    unsup += rUnsup;
    notNeed += rNotNeed;
    if (r.selection && selection === 'Unknown') selection = r.selection;
    return {
      rOp,
      source: r.source ?? null,
      target: r.target ?? null,
      format: r.format ?? null,
      actualFormat: r.actualFormat ?? null,
      camera: r.camera ?? null,
      rSucceeded, rLive, rImg, rVid, rFail, rCancel, rSkip, rUnsup, rNotNeed,
    };
  });
  const succeededItems = preparedRoutes.length > 0
    ? preparedRoutes.reduce((acc, r) => acc + r.rSucceeded, 0)
    : computeSucceededItems(op, live, img, vid);
  const totalItems = succeededItems + fail + cancel + skip + unsup + notNeed;
  const taskStatus = payload.taskStatus || (fail > 0 ? (succeededItems > 0 ? 'PartialFailed' : 'Failed') : 'Completed');
  const inserted = stmts.insertTask.run(
    row.id.toLowerCase(), row.installation, row.created, row.received, day,
    row.version, channel, surface, op, selection, taskStatus,
    0, totalItems, succeededItems, live, img, vid, fail, cancel, skip, unsup, notNeed, 0, 0, 0, 0, null, null, null
  );
  if (inserted.changes > 0) {
    for (const r of preparedRoutes) {
      stmts.insertRoute.run(
        row.id.toLowerCase(), day, row.version, channel, r.rOp,
        r.source, r.target, r.format, r.actualFormat,
        r.camera, null,
        r.rSucceeded, r.rLive, r.rImg, r.rVid, r.rFail, r.rCancel,
        r.rSkip, r.rUnsup, r.rNotNeed, 0
      );
    }
    if (!NON_WORK_STATUSES.includes(taskStatus)) {
      stmts.incInstallTasks.run(row.installation);
    }
  }
}

export function insertLegacyErrors(stmts, row, payload, channel, surface) {
  const errors = Array.isArray(payload.errors) ? payload.errors : [];
  const op = normalizeOperation(row.operation);
  const day = row.created.slice(0, 10);
  errors.forEach((item, idx) => {
    const err = item.error || {};
    const eventId = `${row.id.toLowerCase()}:${idx}`;
    const stage = String(err.stage || 'Unknown');
    const code = String(err.code || 'Internal');
    const evidence = String(err.evidence || code);
    const count = Math.max(1, Number(item.count) || 1);
    const fp = fingerprintOf(op, stage, code, evidence);
    const inserted = stmts.insertError.run(
      eventId, null, row.installation, row.created, row.received, day,
      row.version, channel, surface, op, stage, null, code,
      null, code, evidence !== code ? evidence : null, null, fp, null,
      item.source ?? null, item.target ?? null, null, null, null, null, null, count
    );
    if (inserted.changes > 0) {
      stmts.incInstallErrors.run(count, row.installation);
    }
  });
}

export function prepareStatements(db) {
  return {
    getInstall: db.prepare('SELECT id, token_hash FROM installations WHERE id = ?'),
    insertInstall: db.prepare(`
      INSERT OR IGNORE INTO installations (id, token_hash, first_seen, last_seen, last_version, channel, surface)
      VALUES (?, ?, ?, ?, ?, ?, ?)
    `),
    touchInstall: db.prepare(`
      UPDATE installations SET
        first_seen = min(first_seen, incoming.at), last_seen = max(last_seen, incoming.at),
        last_version = CASE WHEN incoming.at >= last_seen THEN incoming.ver ELSE last_version END,
        channel = CASE WHEN incoming.at >= last_seen THEN incoming.ch ELSE channel END,
        surface = CASE WHEN incoming.at >= last_seen THEN incoming.sf ELSE surface END
      FROM (SELECT ? AS at, ? AS ver, ? AS ch, ? AS sf) AS incoming
      WHERE id = ?
    `),
    updateInstallEnv: db.prepare(`
      UPDATE installations SET
        os = COALESCE($os, os),
        os_build = COALESCE($osBuild, os_build),
        arch = COALESCE($arch, arch),
        distribution = CASE
          WHEN $surface = 'Cli' THEN COALESCE(distribution, $distribution)
          ELSE COALESCE($distribution, distribution)
        END,
        cli_distribution = CASE
          WHEN $surface = 'Cli' THEN COALESCE($distribution, cli_distribution)
          ELSE cli_distribution
        END,
        gpu_vendor = COALESCE($gpuVendor, gpu_vendor),
        gpu_model = COALESCE($gpuModel, gpu_model),
        gpu_driver = COALESCE($gpuDriver, gpu_driver),
        hw_encoders_mask = COALESCE($hwEncodersMask, hw_encoders_mask),
        locale = COALESCE($locale, locale),
        app_language = CASE
          WHEN $surface = 'Cli' THEN COALESCE(app_language, $appLanguage)
          ELSE COALESCE($appLanguage, app_language)
        END,
        ram_bucket = COALESCE($ramBucket, ram_bucket),
        cpu_bucket = COALESCE($cpuBucket, cpu_bucket),
        settings_json = CASE
          WHEN $surface = 'Cli' THEN settings_json
          ELSE COALESCE($settingsJson, settings_json)
        END,
        session_seen = $occurredAt
      WHERE id = $id AND (session_seen IS NULL OR session_seen <= $occurredAt)
    `),
    updateInstallRegion: db.prepare(`
      UPDATE installations SET country = ?, subdivision = ? WHERE id = ?
    `),
    incInstallTasks: db.prepare('UPDATE installations SET total_tasks = total_tasks + 1 WHERE id = ?'),
    incInstallErrors: db.prepare('UPDATE installations SET total_errors = total_errors + ? WHERE id = ?'),
    incInstallCrashes: db.prepare('UPDATE installations SET total_crashes = total_crashes + 1 WHERE id = ?'),
    upsertDailyActive: db.prepare(`
      INSERT INTO daily_active (day, installation_id, version, channel, surface)
      VALUES (?, ?, ?, ?, ?)
      ON CONFLICT(day, installation_id, surface, version) DO UPDATE SET
        channel = excluded.channel
    `),
    insertSession: db.prepare(`
      INSERT OR IGNORE INTO sessions (
        session_id, installation_id, occurred_at, received_at, day, version, prev_version,
        channel, surface, startup_ms, unclean_prev_exit
      ) VALUES (?,?,?,?,?,?,?,?,?,?,?)
    `),
    insertUpdateEvent: db.prepare(`
      INSERT OR IGNORE INTO update_events (
        event_id, installation_id, occurred_at, received_at, day, version, target_version,
        channel, surface, action, error_code, native_code
      ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?)
    `),
    recordIngestMetric: db.prepare(`
      INSERT INTO ingest_metrics (hour, status_code, requests, accepted, rejected)
      VALUES (?, ?, 1, ?, ?)
      ON CONFLICT(hour, status_code) DO UPDATE SET
        requests = ingest_metrics.requests + 1,
        accepted = ingest_metrics.accepted + excluded.accepted,
        rejected = ingest_metrics.rejected + excluded.rejected
    `),
    insertTask: db.prepare(`
      INSERT OR IGNORE INTO tasks (
        task_id, installation_id, occurred_at, received_at, day, version, channel, surface,
        operation, selection, task_status, duration_ms, total_items, succeeded_items,
        live_count, image_count, video_count, failed_count, cancelled_count,
        skipped_count, unsupported_count, not_needed_count,
        remux_count, reencode_count, hdr_degraded_count, hw_fallback_count,
        scan_issues_json, edit_features_mask, media_sample_json
      ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
    `),
    insertRoute: db.prepare(`
      INSERT INTO task_routes (
        task_id, day, version, channel, operation, source_protocol, target_protocol,
        requested_format, actual_format, camera_model, selected_encoder,
        succeeded_items, live_count, image_count, video_count, failed_count, cancelled_count,
        skipped_count, unsupported_count, not_needed_count, avg_duration_ms
      ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
    `),
    insertError: db.prepare(`
      INSERT OR IGNORE INTO errors (
        event_id, task_id, installation_id, occurred_at, received_at, day, version, channel, surface,
        operation, stage, sub_stage, category, exception_type, error_code, native_code, hresult,
        fingerprint, stack_summary, source_protocol, target_protocol, requested_format,
        selected_encoder, fallback_reason, camera_model, media_profile_json, occurrences
      ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
    `),
    insertCrash: db.prepare(`
      INSERT OR IGNORE INTO crashes (
        event_id, installation_id, occurred_at, received_at, day, version, channel, surface,
        crash_source, exception_type, hresult, fingerprint, stack_summary, active_operation, uptime_sec
      ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
    `),
  };
}

export function openDatabase(path) {
  const db = new DatabaseSync(path);
  db.exec('PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;');
  const version = db.prepare('PRAGMA user_version').get().user_version;
  if (version < CURRENT_SCHEMA_VERSION) {
    // PRAGMA foreign_keys must be toggled OUTSIDE a transaction in SQLite
    db.exec('PRAGMA foreign_keys = OFF');
    try {
      transaction(db, () => {
        if (version < 2) {
          migrateLegacyV1Data(db);
        }
        if (version < 3) {
          if (!hasColumn(db, 'installations', 'ram_bucket')) db.exec('ALTER TABLE installations ADD COLUMN ram_bucket TEXT');
          if (!hasColumn(db, 'installations', 'cpu_bucket')) db.exec('ALTER TABLE installations ADD COLUMN cpu_bucket TEXT');
          if (!hasColumn(db, 'installations', 'settings_json')) db.exec('ALTER TABLE installations ADD COLUMN settings_json TEXT');
        }
        if (version < 4) {
          if (!hasColumn(db, 'installations', 'session_seen')) db.exec('ALTER TABLE installations ADD COLUMN session_seen TEXT');
          if (tableExists(db, 'legacy_records_v1')) {
            // Older migrations populated the counts but left profiles as "unknown".
            db.exec(`UPDATE installations SET (last_version,channel,surface) = (
                SELECT version,channel,surface FROM daily_active a
                WHERE a.installation_id=installations.id ORDER BY day DESC LIMIT 1)
              WHERE last_version='unknown' AND EXISTS (
                SELECT 1 FROM daily_active a WHERE a.installation_id=installations.id)`);
          }
        }
        if (version < 5) {
          if (!hasColumn(db, 'tasks', 'succeeded_items')) {
            db.exec('ALTER TABLE tasks ADD COLUMN succeeded_items INTEGER NOT NULL DEFAULT 0');
          }
          db.exec(`
            UPDATE tasks
            SET succeeded_items = CASE
              WHEN operation = 'Split' AND live_count = 0 AND image_count > 0 AND video_count > 0
                THEN max(image_count, video_count)
              ELSE live_count + image_count + video_count
            END
            WHERE succeeded_items = 0 AND (live_count + image_count + video_count) > 0
          `);

          if (!hasColumn(db, 'task_routes', 'succeeded_items')) {
            db.exec('ALTER TABLE task_routes ADD COLUMN succeeded_items INTEGER NOT NULL DEFAULT 0');
          }
          db.exec(`
            UPDATE task_routes
            SET succeeded_items = CASE
              WHEN operation = 'Split' AND live_count = 0 AND image_count > 0 AND video_count > 0
                THEN max(image_count, video_count)
              ELSE live_count + image_count + video_count
            END
            WHERE succeeded_items = 0 AND (live_count + image_count + video_count) > 0
          `);

          const daPkCols = db.prepare('PRAGMA table_info(daily_active)').all().filter(r => r.pk > 0).length;
          if (daPkCols < 3) {
            db.exec(`
              CREATE TABLE daily_active_v5 (
                day TEXT NOT NULL,
                installation_id TEXT NOT NULL REFERENCES installations(id),
                version TEXT NOT NULL,
                channel TEXT NOT NULL,
                surface TEXT NOT NULL,
                PRIMARY KEY (day, installation_id, surface)
              );
              INSERT OR IGNORE INTO daily_active_v5 (day, installation_id, version, channel, surface)
              SELECT day, installation_id, version, channel, surface FROM daily_active;
              DROP TABLE daily_active;
              ALTER TABLE daily_active_v5 RENAME TO daily_active;
              CREATE INDEX IF NOT EXISTS idx_daily_active_day_ver ON daily_active(day, version, channel);
            `);
          }

          if (!hasColumn(db, 'daily_kpi', 'succeeded_items')) {
            db.exec('ALTER TABLE daily_kpi ADD COLUMN succeeded_items INTEGER NOT NULL DEFAULT 0');
            db.exec('UPDATE daily_kpi SET succeeded_items = live_count + image_count + video_count WHERE succeeded_items = 0 AND (live_count + image_count + video_count) > 0');
          }
          if (!hasColumn(db, 'daily_kpi', 'total_items')) {
            db.exec('ALTER TABLE daily_kpi ADD COLUMN total_items INTEGER NOT NULL DEFAULT 0');
          }
          if (!hasColumn(db, 'daily_kpi', 'hdr_degraded_count')) {
            db.exec('ALTER TABLE daily_kpi ADD COLUMN hdr_degraded_count INTEGER NOT NULL DEFAULT 0');
          }
          if (!hasColumn(db, 'daily_kpi', 'unsupported_count')) {
            db.exec('ALTER TABLE daily_kpi ADD COLUMN unsupported_count INTEGER NOT NULL DEFAULT 0');
          }

          if (!hasColumn(db, 'daily_routes', 'surface')) {
            db.exec(`
              CREATE TABLE daily_routes_v5 (
                day TEXT NOT NULL,
                version TEXT NOT NULL,
                channel TEXT NOT NULL,
                surface TEXT NOT NULL DEFAULT '',
                operation TEXT NOT NULL,
                source_protocol TEXT NOT NULL DEFAULT '',
                target_protocol TEXT NOT NULL DEFAULT '',
                requested_format TEXT NOT NULL DEFAULT '',
                actual_format TEXT NOT NULL DEFAULT '',
                camera_model TEXT NOT NULL DEFAULT '',
                selected_encoder TEXT NOT NULL DEFAULT '',
                tasks INTEGER NOT NULL DEFAULT 0,
                succeeded_items INTEGER NOT NULL DEFAULT 0,
                live_count INTEGER NOT NULL DEFAULT 0,
                image_count INTEGER NOT NULL DEFAULT 0,
                video_count INTEGER NOT NULL DEFAULT 0,
                failed_count INTEGER NOT NULL DEFAULT 0,
                unsupported_count INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (day, version, channel, surface, operation, source_protocol, target_protocol, requested_format, actual_format, camera_model, selected_encoder)
              );
              INSERT OR IGNORE INTO daily_routes_v5 (
                day, version, channel, surface, operation, source_protocol, target_protocol,
                requested_format, actual_format, camera_model, selected_encoder,
                tasks, succeeded_items, live_count, image_count, video_count, failed_count, unsupported_count
              )
              SELECT day, version, channel, '', operation, source_protocol, target_protocol,
                '', '', camera_model, selected_encoder,
                tasks,
                CASE
                  WHEN operation = 'Split' AND live_count = 0 AND image_count > 0 AND video_count > 0
                    THEN max(image_count, video_count)
                  ELSE live_count + image_count + video_count
                END,
                live_count, image_count, video_count, failed_count, 0
              FROM daily_routes;
              DROP TABLE daily_routes;
              ALTER TABLE daily_routes_v5 RENAME TO daily_routes;
            `);
          }

          if (!hasColumn(db, 'daily_errors', 'surface')) {
            db.exec(`
              CREATE TABLE daily_errors_v5 (
                day TEXT NOT NULL,
                version TEXT NOT NULL,
                channel TEXT NOT NULL,
                surface TEXT NOT NULL DEFAULT '',
                fingerprint TEXT NOT NULL,
                operation TEXT NOT NULL,
                stage TEXT NOT NULL,
                exception_type TEXT NOT NULL DEFAULT '',
                error_code TEXT NOT NULL DEFAULT '',
                native_code TEXT NOT NULL DEFAULT '',
                occurrences INTEGER NOT NULL DEFAULT 0,
                installations INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (day, version, channel, surface, fingerprint)
              );
              INSERT OR IGNORE INTO daily_errors_v5 (
                day, version, channel, surface, fingerprint, operation, stage,
                exception_type, error_code, native_code, occurrences, installations
              )
              SELECT day, version, channel, '', fingerprint, operation, stage,
                exception_type, error_code, native_code, occurrences, installations
              FROM daily_errors;
              DROP TABLE daily_errors;
              ALTER TABLE daily_errors_v5 RENAME TO daily_errors;
            `);
          }
        }
        if (version < 6) {
          if (!hasColumn(db, 'installations', 'gpu_driver')) db.exec('ALTER TABLE installations ADD COLUMN gpu_driver TEXT');
          if (!hasColumn(db, 'installations', 'app_language')) db.exec('ALTER TABLE installations ADD COLUMN app_language TEXT');
          if (!hasColumn(db, 'installations', 'cli_distribution')) db.exec('ALTER TABLE installations ADD COLUMN cli_distribution TEXT');
          if (!hasColumn(db, 'tasks', 'edit_features_mask')) db.exec('ALTER TABLE tasks ADD COLUMN edit_features_mask INTEGER');
          if (!hasColumn(db, 'tasks', 'media_sample_json')) db.exec('ALTER TABLE tasks ADD COLUMN media_sample_json TEXT');
          if (!hasColumn(db, 'daily_kpi', 'sessions')) db.exec('ALTER TABLE daily_kpi ADD COLUMN sessions INTEGER NOT NULL DEFAULT 0');

          db.exec(`
            CREATE TABLE IF NOT EXISTS sessions (
              session_id TEXT PRIMARY KEY,
              installation_id TEXT NOT NULL REFERENCES installations(id),
              occurred_at TEXT NOT NULL,
              received_at TEXT NOT NULL,
              day TEXT NOT NULL,
              version TEXT NOT NULL,
              prev_version TEXT,
              channel TEXT NOT NULL,
              surface TEXT NOT NULL,
              startup_ms INTEGER,
              unclean_prev_exit INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_sessions_day_ver ON sessions(day, version, channel);
            CREATE INDEX IF NOT EXISTS idx_sessions_install ON sessions(installation_id, occurred_at DESC);

            CREATE TABLE IF NOT EXISTS update_events (
              event_id TEXT PRIMARY KEY,
              installation_id TEXT NOT NULL REFERENCES installations(id),
              occurred_at TEXT NOT NULL,
              received_at TEXT NOT NULL,
              day TEXT NOT NULL,
              version TEXT NOT NULL,
              target_version TEXT,
              channel TEXT NOT NULL,
              surface TEXT NOT NULL,
              action TEXT NOT NULL,
              error_code TEXT,
              native_code TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_updates_day_ver ON update_events(day, version, channel, action);

            CREATE TABLE IF NOT EXISTS ingest_metrics (
              hour TEXT NOT NULL,
              status_code INTEGER NOT NULL,
              requests INTEGER NOT NULL DEFAULT 0,
              accepted INTEGER NOT NULL DEFAULT 0,
              rejected INTEGER NOT NULL DEFAULT 0,
              PRIMARY KEY (hour, status_code)
            );
          `);

          const daPkColsV6 = db.prepare('PRAGMA table_info(daily_active)').all().filter(r => r.pk > 0).length;
          if (daPkColsV6 < 4) {
            db.exec(`
              CREATE TABLE daily_active_v6 (
                day TEXT NOT NULL,
                installation_id TEXT NOT NULL REFERENCES installations(id),
                version TEXT NOT NULL,
                channel TEXT NOT NULL,
                surface TEXT NOT NULL,
                PRIMARY KEY (day, installation_id, surface, version)
              );
              INSERT OR IGNORE INTO daily_active_v6 (day, installation_id, version, channel, surface)
              SELECT day, installation_id, version, channel, surface FROM daily_active;
              DROP TABLE daily_active;
              ALTER TABLE daily_active_v6 RENAME TO daily_active;
              CREATE INDEX IF NOT EXISTS idx_daily_active_day_ver ON daily_active(day, version, channel);
            `);
          }

          db.exec(`
            UPDATE installations SET total_crashes = (
              SELECT count(*) FROM crashes WHERE installation_id = installations.id AND ${FATAL_CRASH_SQL}
            )
          `);
        }
        db.exec(`PRAGMA user_version = ${CURRENT_SCHEMA_VERSION}`);
      });
    } finally {
      db.exec('PRAGMA foreign_keys = ON');
    }
  } else {
    db.exec('PRAGMA foreign_keys = ON');
  }
  return { db, stmts: prepareStatements(db) };
}

export function runRetentionAndRollup(db, { taskDays = 90, crashDays = 180, activeDays = 365 } = {}) {
  const cutoffTask = new Date(Date.now() - taskDays * 86_400_000).toISOString();
  const cutoffCrash = new Date(Date.now() - crashDays * 86_400_000).toISOString();
  const cutoffActiveDay = new Date(Date.now() - activeDays * 86_400_000).toISOString().slice(0, 10);

  return transaction(db, () => {
    // 1. Roll up expired tasks into daily_kpi
    db.prepare(`
      INSERT INTO daily_kpi (
        day, version, channel, surface, dau, tasks, succeeded_items, total_items,
        live_count, image_count, video_count, failed_count, unsupported_count,
        crashes, total_duration_ms, remux_count, reencode_count, hdr_degraded_count, hw_fallback_count
      )
      SELECT day, version, channel, surface,
        0, count(*), sum(succeeded_items), sum(total_items),
        sum(live_count), sum(image_count), sum(video_count), sum(failed_count), sum(unsupported_count),
        0, sum(duration_ms), sum(remux_count), sum(reencode_count), sum(hdr_degraded_count), sum(hw_fallback_count)
      FROM tasks
      WHERE received_at < ? AND task_status NOT IN (${NON_WORK_SQL})
      GROUP BY day, version, channel, surface
      ON CONFLICT(day, version, channel, surface) DO UPDATE SET
        tasks = daily_kpi.tasks + excluded.tasks,
        succeeded_items = daily_kpi.succeeded_items + excluded.succeeded_items,
        total_items = daily_kpi.total_items + excluded.total_items,
        live_count = daily_kpi.live_count + excluded.live_count,
        image_count = daily_kpi.image_count + excluded.image_count,
        video_count = daily_kpi.video_count + excluded.video_count,
        failed_count = daily_kpi.failed_count + excluded.failed_count,
        unsupported_count = daily_kpi.unsupported_count + excluded.unsupported_count,
        total_duration_ms = daily_kpi.total_duration_ms + excluded.total_duration_ms,
        remux_count = daily_kpi.remux_count + excluded.remux_count,
        reencode_count = daily_kpi.reencode_count + excluded.reencode_count,
        hdr_degraded_count = daily_kpi.hdr_degraded_count + excluded.hdr_degraded_count,
        hw_fallback_count = daily_kpi.hw_fallback_count + excluded.hw_fallback_count
    `).run(cutoffTask);

    // 2. Roll up expired routes into daily_routes
    db.prepare(`
      INSERT INTO daily_routes (
        day, version, channel, surface, operation, source_protocol, target_protocol,
        requested_format, actual_format, camera_model, selected_encoder,
        tasks, succeeded_items, live_count, image_count, video_count, failed_count, unsupported_count
      )
      SELECT r.day, r.version, r.channel, t.surface, r.operation,
        coalesce(r.source_protocol, ''), coalesce(r.target_protocol, ''),
        coalesce(r.requested_format, ''), coalesce(r.actual_format, ''),
        coalesce(r.camera_model, ''), coalesce(r.selected_encoder, ''),
        count(DISTINCT r.task_id), sum(r.succeeded_items),
        sum(r.live_count), sum(r.image_count), sum(r.video_count), sum(r.failed_count), sum(r.unsupported_count)
      FROM task_routes r
      JOIN tasks t ON t.task_id = r.task_id
      WHERE t.received_at < ? AND t.task_status NOT IN (${NON_WORK_SQL})
      GROUP BY r.day, r.version, r.channel, t.surface, r.operation,
        coalesce(r.source_protocol, ''), coalesce(r.target_protocol, ''),
        coalesce(r.requested_format, ''), coalesce(r.actual_format, ''),
        coalesce(r.camera_model, ''), coalesce(r.selected_encoder, '')
      ON CONFLICT(day, version, channel, surface, operation, source_protocol, target_protocol, requested_format, actual_format, camera_model, selected_encoder)
      DO UPDATE SET
        tasks = daily_routes.tasks + excluded.tasks,
        succeeded_items = daily_routes.succeeded_items + excluded.succeeded_items,
        live_count = daily_routes.live_count + excluded.live_count,
        image_count = daily_routes.image_count + excluded.image_count,
        video_count = daily_routes.video_count + excluded.video_count,
        failed_count = daily_routes.failed_count + excluded.failed_count,
        unsupported_count = daily_routes.unsupported_count + excluded.unsupported_count
    `).run(cutoffTask);

    // 3. Roll up expired errors into daily_errors
    db.prepare(`
      INSERT INTO daily_errors (
        day, version, channel, surface, fingerprint, operation, stage, exception_type, error_code, native_code,
        occurrences, installations
      )
      SELECT day, version, channel, surface, fingerprint, operation, stage,
        coalesce(exception_type, ''), coalesce(error_code, ''), coalesce(native_code, ''),
        sum(occurrences), count(DISTINCT installation_id)
      FROM errors WHERE received_at < ?
      GROUP BY day, version, channel, surface, fingerprint
      ON CONFLICT(day, version, channel, surface, fingerprint) DO UPDATE SET
        occurrences = daily_errors.occurrences + excluded.occurrences,
        installations = MAX(daily_errors.installations, excluded.installations)
    `).run(cutoffTask);

    // 4. Roll up expired fatal crashes into daily_kpi
    db.prepare(`
      INSERT INTO daily_kpi (day, version, channel, surface, crashes)
      SELECT day, version, channel, surface, count(*)
      FROM crashes WHERE received_at < ? AND ${FATAL_CRASH_SQL}
      GROUP BY day, version, channel, surface
      ON CONFLICT(day, version, channel, surface) DO UPDATE SET
        crashes = daily_kpi.crashes + excluded.crashes
    `).run(cutoffCrash);

    // 4b. Roll up expired sessions into daily_kpi
    db.prepare(`
      INSERT INTO daily_kpi (day, version, channel, surface, sessions)
      SELECT day, version, channel, surface, count(*)
      FROM sessions WHERE received_at < ?
      GROUP BY day, version, channel, surface
      ON CONFLICT(day, version, channel, surface) DO UPDATE SET
        sessions = daily_kpi.sessions + excluded.sessions
    `).run(cutoffCrash);

    // 5. Roll up expired daily_active into daily_kpi
    db.prepare(`
      INSERT INTO daily_kpi (day, version, channel, surface, dau)
      SELECT day, version, channel, surface, count(DISTINCT installation_id)
      FROM daily_active WHERE day < ?
      GROUP BY day, version, channel, surface
      ON CONFLICT(day, version, channel, surface) DO UPDATE SET
        dau = daily_kpi.dau + excluded.dau
    `).run(cutoffActiveDay);

    // 6. Delete expired detail rows (task_routes cascades from tasks)
    if (tableExists(db, 'legacy_records_v1')) {
      db.prepare('DELETE FROM legacy_records_v1 WHERE received < ?').run(cutoffTask);
    }
    const deletedTasks = db.prepare('DELETE FROM tasks WHERE received_at < ?').run(cutoffTask).changes;
    const deletedErrors = db.prepare('DELETE FROM errors WHERE received_at < ?').run(cutoffTask).changes;
    const deletedCrashes = db.prepare('DELETE FROM crashes WHERE received_at < ?').run(cutoffCrash).changes;
    const deletedSessions = db.prepare('DELETE FROM sessions WHERE received_at < ?').run(cutoffCrash).changes;
    const deletedUpdates = db.prepare('DELETE FROM update_events WHERE received_at < ?').run(cutoffCrash).changes;
    const deletedMetrics = db.prepare('DELETE FROM ingest_metrics WHERE hour < ?').run(cutoffTask.slice(0, 13)).changes;
    const deletedActive = db.prepare('DELETE FROM daily_active WHERE day < ?').run(cutoffActiveDay).changes;

    db.exec('PRAGMA optimize');
    return {
      deletedTasks,
      deletedErrors,
      deletedCrashes,
      deletedSessions,
      deletedUpdates,
      deletedMetrics,
      deletedActive,
    };
  });
}
