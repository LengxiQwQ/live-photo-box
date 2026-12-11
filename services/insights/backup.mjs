import { mkdir, readdir, rename, rm, stat } from 'node:fs/promises';
import { dirname, join } from 'node:path';
import { backup, DatabaseSync } from 'node:sqlite';

const source = process.env.INSIGHTS_DB || 'insights.db';
const directory = join(dirname(source), 'backups');
await mkdir(directory, { recursive: true, mode: 0o700 });
const name = `insights-${new Date().toISOString().slice(0, 10)}.db`;
const target = join(directory, name);
const temporary = `${target}.${process.pid}.tmp`;
const db = new DatabaseSync(source, { readOnly: true });
try {
  await backup(db, temporary);
  const copy = new DatabaseSync(temporary);
  try {
    // The source uses WAL. A snapshot must be self-contained before we move
    // it into its dated filename.
    copy.exec('PRAGMA journal_mode = DELETE');
    const result = copy.prepare('PRAGMA integrity_check').get();
    if (result.integrity_check !== 'ok') throw new Error('Insights backup failed integrity check');
  } finally { copy.close(); }
  await rename(temporary, target);
  for (const file of await readdir(directory, { withFileTypes: true })) {
    if (!file.isFile() || !/^insights-\d{4}-\d{2}-\d{2}\.db$/.test(file.name)) continue;
    const path = join(directory, file.name);
    if ((await stat(path)).mtimeMs < Date.now() - 7 * 86_400_000) await rm(path);
  }
} finally {
  db.close();
  await rm(temporary, { force: true });
  await rm(temporary + '-wal', { force: true });
  await rm(temporary + '-shm', { force: true });
}
