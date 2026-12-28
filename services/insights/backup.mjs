import { copyFile, mkdir, readdir, rename, rm, stat } from 'node:fs/promises';
import { basename, dirname, join } from 'node:path';
import { backup, DatabaseSync } from 'node:sqlite';

const source = process.env.INSIGHTS_DB || 'insights.db';
const directory = join(dirname(source), 'backups');
await mkdir(directory, { recursive: true, mode: 0o700 });
const today = new Date().toISOString().slice(0, 10);
const name = `insights-${today}.db`;
const target = join(directory, name);
const temporary = `${target}.${process.pid}.tmp`;

// Best-effort passive WAL checkpoint on writable handle so WAL stays bounded
try {
  const rw = new DatabaseSync(source);
  try {
    rw.exec('PRAGMA busy_timeout = 3000; PRAGMA wal_checkpoint(PASSIVE);');
  } finally {
    rw.close();
  }
} catch { /* ignore if source is mounted read-only or temporarily locked */ }

const db = new DatabaseSync(source, { readOnly: true });
try {
  await backup(db, temporary);
  const copy = new DatabaseSync(temporary);
  try {
    copy.exec('PRAGMA journal_mode = DELETE');
    const result = copy.prepare('PRAGMA integrity_check').get();
    if (result.integrity_check !== 'ok') throw new Error('Insights backup failed integrity check');
  } finally { copy.close(); }
  await rename(temporary, target);

  // Optional extra files to back up alongside insights.db (e.g. /dashboard-state/admin.json,/dashboard-state/triage.db)
  const extraFiles = (process.env.INSIGHTS_BACKUP_EXTRA_FILES || '')
    .split(',')
    .map(s => s.trim())
    .filter(Boolean);
  for (const extra of extraFiles) {
    try {
      const dest = join(directory, `extra-${today}-${basename(extra)}`);
      await copyFile(extra, dest);
    } catch (err) {
      console.error(`Insights extra backup skipped (${extra}):`, err.code || err.message);
    }
  }

  for (const file of await readdir(directory, { withFileTypes: true })) {
    if (!file.isFile()) continue;
    if (!/^insights-\d{4}-\d{2}-\d{2}\.db$/.test(file.name) && !/^extra-\d{4}-\d{2}-\d{2}-/.test(file.name)) continue;
    const path = join(directory, file.name);
    if ((await stat(path)).mtimeMs < Date.now() - 14 * 86_400_000) await rm(path);
  }
} finally {
  db.close();
  await rm(temporary, { force: true });
  await rm(temporary + '-wal', { force: true });
  await rm(temporary + '-shm', { force: true });
}
