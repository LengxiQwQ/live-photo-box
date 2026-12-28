const pages = 'overview acquisition retention usage compatibility performance issues releases audience'.split(
  ' ',
);
const day = (d, n = 0) => new Date(Date.parse(d) + 86400000 * n).toISOString().slice(0, 10);
const workCond = "task_status NOT IN ('ScanBlocked','NoWork','PreparationFailed','CancelledBeforeWork')";
const fatalCond = "crash_source NOT IN ('UnobservedTask','Cleanup','Layout')";
const installFields =
  'id,first_seen,last_seen,last_version,os,os_build,arch,distribution,cli_distribution,gpu_vendor,gpu_model,gpu_driver,hw_encoders_mask,locale,app_language,ram_bucket,cpu_bucket,settings_json,country,subdivision,total_tasks,total_errors,total_crashes';
const taskFields =
  'task_id,installation_id,occurred_at,operation,version,surface,task_status,total_items,succeeded_items,live_count,image_count,video_count,failed_count,duration_ms,edit_features_mask,media_sample_json';
const errorFields =
  'fingerprint,task_id,installation_id,occurred_at,operation,stage,sub_stage,error_code,native_code,hresult,exception_type,version,occurrences,stack_summary,media_profile_json,camera_model,source_protocol,target_protocol,selected_encoder,fallback_reason';
const crashFields =
  'fingerprint,installation_id,occurred_at,version,exception_type,hresult,crash_source,active_operation,stack_summary,uptime_sec';
const camCleanSql = (col) =>
  `CASE WHEN lower(trim(coalesce(${col},''))) IN ('','unknown','n/a','none','null','default','generic','-') THEN NULL ELSE ${col} END`;
const hasTable = (db, name) =>
  Boolean(db.prepare("SELECT 1 FROM sqlite_master WHERE type='table' AND name=?").get(name));
const hasCol = (db, table, col) =>
  hasTable(db, table) && db.prepare(`PRAGMA table_info(${table})`).all().some((r) => r.name === col);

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
    const x = a[i],
      y = b[i];
    const xNum = /^\d+$/.test(x),
      yNum = /^\d+$/.test(y);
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

const chanCond = (alias = '') => {
  const c = alias ? alias + '.channel' : 'channel';
  return `($channel='All' OR ($channel='NonDev' AND ${c}!='Dev') OR ${c}=$channel)`;
};

const filterCond = (alias = '') => {
  const p = alias ? alias + '.' : '';
  return `${chanCond(alias)} AND ($surface='' OR ${p}surface=$surface) AND ($version='' OR ${p}version=$version)`;
};

function buildIssueSummary(db, id, channel) {
  const dp = { id, channel };
  const cCond = chanCond();
  const errAgg = db
    .prepare(
      `SELECT coalesce(sum(occurrences),0) occ, min(occurred_at) firstSeen, max(occurred_at) lastSeen FROM errors WHERE fingerprint=$id AND ${cCond}`,
    )
    .get(dp);
  const crashAgg = db
    .prepare(
      `SELECT count(*) occ, min(occurred_at) firstSeen, max(occurred_at) lastSeen FROM crashes WHERE fingerprint=$id AND ${cCond}`,
    )
    .get(dp);
  const totalOccurrences = (errAgg?.occ || 0) + (crashAgg?.occ || 0);
  if (totalOccurrences === 0) return null;

  const affectedInstallations = db
    .prepare(
      `SELECT count(DISTINCT installation_id) n FROM (
        SELECT installation_id FROM errors WHERE fingerprint=$id AND ${cCond}
        UNION
        SELECT installation_id FROM crashes WHERE fingerprint=$id AND ${cCond}
      )`,
    )
    .get(dp).n;

  const firstCandidates = [errAgg?.firstSeen, crashAgg?.firstSeen].filter(Boolean).sort();
  const lastCandidates = [errAgg?.lastSeen, crashAgg?.lastSeen].filter(Boolean).sort();
  const firstSeen = firstCandidates[0] || null;
  const lastSeen = lastCandidates.at(-1) || null;

  const verRows = db
    .prepare(
      `SELECT version, sum(occ) value FROM (
        SELECT version, sum(occurrences) occ FROM errors WHERE fingerprint=$id AND ${cCond} GROUP BY version
        UNION ALL
        SELECT version, count(*) occ FROM crashes WHERE fingerprint=$id AND ${cCond} GROUP BY version
      ) GROUP BY version ORDER BY value DESC`,
    )
    .all(dp);
  const versions = verRows.map((r) => r.version).sort(compareVersions);

  const dimQuery = (col) =>
    db
      .prepare(
        `SELECT ${col} name, sum(occurrences) value FROM errors WHERE fingerprint=$id AND ${cCond} AND ${col} IS NOT NULL AND ${col}!='' GROUP BY ${col} ORDER BY value DESC LIMIT 5`,
      )
      .all(dp);

  const topNativeCode =
    db
      .prepare(
        `SELECT native_code v FROM errors WHERE fingerprint=$id AND ${cCond} AND native_code IS NOT NULL AND native_code!='' GROUP BY native_code ORDER BY sum(occurrences) DESC LIMIT 1`,
      )
      .get(dp)?.v || null;
  const topHresult =
    db
      .prepare(
        `SELECT v FROM (
          SELECT hresult v, sum(occurrences) w FROM errors WHERE fingerprint=$id AND ${cCond} AND hresult IS NOT NULL AND hresult!='' GROUP BY hresult
          UNION ALL
          SELECT hresult v, count(*) w FROM crashes WHERE fingerprint=$id AND ${cCond} AND hresult IS NOT NULL AND hresult!='' GROUP BY hresult
        ) GROUP BY v ORDER BY sum(w) DESC LIMIT 1`,
      )
      .get(dp)?.v || null;
  const topFallbackReason =
    db
      .prepare(
        `SELECT fallback_reason v FROM errors WHERE fingerprint=$id AND ${cCond} AND fallback_reason IS NOT NULL AND fallback_reason!='' GROUP BY fallback_reason ORDER BY sum(occurrences) DESC LIMIT 1`,
      )
      .get(dp)?.v || null;
  const gpuDriverRows = hasCol(db, 'installations', 'gpu_driver')
    ? db
        .prepare(
          `SELECT drv name, sum(w) value FROM (
            SELECT i.gpu_driver drv, sum(e.occurrences) w FROM errors e JOIN installations i ON i.id=e.installation_id WHERE e.fingerprint=$id AND ${chanCond('e')} AND i.gpu_driver IS NOT NULL AND i.gpu_driver!='' GROUP BY i.gpu_driver
            UNION ALL
            SELECT i.gpu_driver drv, count(*) w FROM crashes c JOIN installations i ON i.id=c.installation_id WHERE c.fingerprint=$id AND ${chanCond('c')} AND i.gpu_driver IS NOT NULL AND i.gpu_driver!='' GROUP BY i.gpu_driver
          ) GROUP BY drv ORDER BY value DESC LIMIT 5`,
        )
        .all(dp)
    : [];

  const dims = {
    version: verRows.slice(0, 5).map((r) => ({ name: r.version, value: r.value })),
    camera_model: dimQuery('camera_model'),
    target_protocol: dimQuery('target_protocol'),
    selected_encoder: dimQuery('selected_encoder'),
    gpu_driver: gpuDriverRows,
  };

  const mpMap = new Map();
  for (const row of db
    .prepare(
      `SELECT media_profile_json, occurrences FROM errors WHERE fingerprint=$id AND ${cCond} AND media_profile_json IS NOT NULL`,
    )
    .all(dp)) {
    try {
      const parsed = JSON.parse(row.media_profile_json);
      const w = row.occurrences || 1;
      for (const [k, v] of Object.entries(parsed)) {
        const key = `${k}=${v}`;
        mpMap.set(key, (mpMap.get(key) || 0) + w);
      }
    } catch {
      /* ignore malformed json */
    }
  }
  const mediaProfile = [...mpMap.entries()]
    .map(([name, value]) => ({ name, value }))
    .sort((a, b) => b.value - a.value)
    .slice(0, 12);

  let daily = [];
  if (lastSeen) {
    const endDay = lastSeen.slice(0, 10);
    const startDay = day(endDay, -13);
    const byDay = new Map(
      db
        .prepare(
          `SELECT day, sum(occ) occ FROM (
            SELECT day, sum(occurrences) occ FROM errors WHERE fingerprint=$id AND ${cCond} AND day BETWEEN $start AND $end GROUP BY day
            UNION ALL
            SELECT day, count(*) occ FROM crashes WHERE fingerprint=$id AND ${cCond} AND day BETWEEN $start AND $end GROUP BY day
          ) GROUP BY day`,
        )
        .all({ id, channel, start: startDay, end: endDay })
        .map((r) => [r.day, r.occ]),
    );
    daily = Array.from({ length: 14 }, (_, k) => {
      const d0 = day(startDay, k);
      return { day: d0, occ: byDay.get(d0) || 0 };
    });
  }

  return {
    totalOccurrences,
    affectedInstallations,
    firstSeen,
    lastSeen,
    versions,
    nativeCode: topNativeCode,
    hresult: topHresult,
    fallbackReason: topFallbackReason,
    gpuDriver: gpuDriverRows[0]?.name || null,
    dims,
    mediaProfile,
    daily,
  };
}

function searchRecords(db, rawQuery, channel = 'NonDev') {
  const q = String(rawQuery || '').trim().toLowerCase();
  if (q.length < 2 || q.length > 64) return { installations: [], tasks: [], issues: [] };
  if (!['NonDev', 'All', 'Beta', 'Stable', 'Dev'].includes(channel)) throw new RangeError();
  const prefix = q.replace(/[\\%_]/g, '\\$&') + '%';
  const cCond = chanCond();
  const params = { prefix, channel };
  const installations = db
    .prepare(
      `SELECT id,last_version,os,country,last_seen,total_tasks,total_errors,total_crashes FROM installations WHERE lower(id) LIKE $prefix ESCAPE '\\' AND ${cCond} ORDER BY last_seen DESC LIMIT 10`,
    )
    .all(params);
  const tasks = db
    .prepare(
      `SELECT task_id,installation_id,operation,version,surface,task_status,failed_count,occurred_at FROM tasks WHERE lower(task_id) LIKE $prefix ESCAPE '\\' AND ${cCond} ORDER BY occurred_at DESC LIMIT 10`,
    )
    .all(params);
  const issues = db
    .prepare(
      `SELECT fingerprint, kind, max(operation) operation, max(stage) stage,
        max(error_code) error_code, max(exception_type) exception_type,
        sum(hits) hits, max(last_seen) last_seen
      FROM (
        SELECT fingerprint, 'error' kind, operation, stage, error_code, exception_type,
          sum(occurrences) hits, max(occurred_at) last_seen
        FROM errors
        WHERE ${cCond} AND (
          lower(fingerprint) LIKE $prefix ESCAPE '\\'
          OR lower(error_code) LIKE $prefix ESCAPE '\\'
          OR lower(coalesce(exception_type,'')) LIKE $prefix ESCAPE '\\'
        )
        GROUP BY fingerprint
        UNION ALL
        SELECT fingerprint, 'crash' kind, coalesce(active_operation,'Crash') operation, crash_source stage,
          coalesce(hresult,'') error_code, exception_type,
          count(*) hits, max(occurred_at) last_seen
        FROM crashes
        WHERE ${cCond} AND (
          lower(fingerprint) LIKE $prefix ESCAPE '\\'
          OR lower(exception_type) LIKE $prefix ESCAPE '\\'
          OR lower(coalesce(hresult,'')) LIKE $prefix ESCAPE '\\'
        )
        GROUP BY fingerprint
      )
      GROUP BY fingerprint, kind
      ORDER BY hits DESC, last_seen DESC
      LIMIT 12`,
    )
    .all(params);
  return { installations, tasks, issues };
}

export function query(db, page, p) {
  const all = (sql, ...args) => db.prepare(sql).all(...args);
  if (page === 'search') return searchRecords(db, p?.get('q'), p?.get('channel') || 'NonDev');
  const [type, id] = page.split('/');
  if (id && /^[a-f0-9-]{8,36}$/i.test(id)) {
    const detailChannel = p?.get('channel') || 'All';
    if (!['NonDev', 'All', 'Beta', 'Stable', 'Dev'].includes(detailChannel)) {
      throw new RangeError();
    }
    const dp = { id, channel: detailChannel };
    const cCond = chanCond();
    const by = (fields, table, key) =>
      db
        .prepare(
          'SELECT ' +
            fields +
            ' FROM ' +
            table +
            ' WHERE ' +
            key +
            '=$id AND ' +
            cCond +
            ' ORDER BY occurred_at DESC LIMIT 100',
        )
        .all(dp);
    const errors = (k) => by(errorFields, 'errors', k);
    const crashes = (k) => by(crashFields, 'crashes', k);
    if (type === 'issues') {
      return {
        errors: errors('fingerprint'),
        crashes: crashes('fingerprint'),
        summary: buildIssueSummary(db, id, detailChannel),
      };
    }
    if (type === 'tasks')
      return {
        task: by(taskFields, 'tasks', 'task_id'),
        routes: db
          .prepare(
            `SELECT source_protocol,target_protocol,requested_format,actual_format,camera_model,selected_encoder,succeeded_items,live_count,image_count,video_count,failed_count,unsupported_count FROM task_routes WHERE task_id=$id AND ${cCond}`,
          )
          .all(dp),
        errors: errors('task_id'),
      };
    if (type === 'installations')
      return {
        installation: all('SELECT ' + installFields + ' FROM installations WHERE id=?', id),
        tasks: by(taskFields, 'tasks', 'installation_id'),
        errors: errors('installation_id'),
        crashes: crashes('installation_id'),
      };
  }
  if (!pages.includes(page)) return null;
  const today = new Date().toISOString().slice(0, 10);
  const maxTo = day(today, 1);
  const to = p.get('to') || today,
    from = p.get('from') || day(today, -29);
  const n = (Date.parse(to) - Date.parse(from)) / 86400000 + 1;
  if (![from, to].every((v) => /^\d{4}-\d\d-\d\d$/.test(v) && day(v) === v) || n < 1 || n > 366 || to > maxTo)
    throw new RangeError();
  const channel = p.get('channel') || 'NonDev',
    surface = p.get('surface') || '',
    version = p.get('version') || '';
  if (
    !['NonDev', 'All', 'Beta', 'Stable', 'Dev'].includes(channel) ||
    !['Gui', 'Cli', ''].includes(surface)
  )
    throw new RangeError();
  const fCond = filterCond();
  const result = {
    versions: all(
      'SELECT DISTINCT version FROM daily_active UNION SELECT DISTINCT version FROM tasks UNION SELECT DISTINCT version FROM daily_kpi',
    )
      .map((x) => x.version)
      .sort(compareVersions),
  };

  function windowData(a, b) {
    const read = (select, tail = '', start = a, end = b) =>
      db
        .prepare('SELECT ' + select + ' WHERE day BETWEEN $a AND $b AND ' + fCond + ' ' + tail)
        .all({ a: start, b: end, channel, surface, version });
    const run = (sql, start = a, end = b) =>
      db.prepare(sql).all({ a: start, b: end, channel, surface, version });

    const d = { from: a, to: b, archived: a < day(today, -90) };
    d.daily = read(
      'day,count(*) tasks,sum(succeeded_items) succeeded,sum(live_count+image_count+video_count) products,sum(failed_count) failed FROM tasks',
      `AND ${workCond} GROUP BY day`,
    );
    d.archive = read(
      'day,sum(tasks) tasks,sum(succeeded_items) succeeded,sum(live_count+image_count+video_count) products,sum(failed_count) failed,sum(crashes) crashes,sum(dau) dau,sum(hdr_degraded_count) hdr_degraded,sum(remux_count) remux,sum(reencode_count) reencode,sum(hw_fallback_count) hw_fallback' +
        (hasCol(db, 'daily_kpi', 'sessions') ? ',sum(sessions) sessions' : ',0 sessions') +
        ' FROM daily_kpi',
      'GROUP BY day',
    );
    d.active = run(
      `SELECT a.day,
        count(DISTINCT a.installation_id) dau,
        count(DISTINCT CASE WHEN a.day=substr(i.first_seen,1,10) THEN a.installation_id END) fresh
      FROM daily_active a
      JOIN (SELECT id,first_seen FROM installations) i ON i.id=a.installation_id
      WHERE a.day BETWEEN $a AND $b AND ${filterCond('a')}
      GROUP BY a.day`,
    );
    d.crashes = read('day,count(*) crashes FROM crashes', `AND ${fatalCond} GROUP BY day`);
    d.users = read('count(distinct installation_id) users FROM daily_active')[0].users;
    d.archivedDau = d.archive.reduce((acc, r) => acc + (r.dau || 0), 0);
    d.affected = read('count(distinct installation_id) affected FROM crashes', `AND ${fatalCond}`)[0].affected;

    if (['overview', 'usage'].includes(page)) {
      d.ops = read(
        'day,operation,count(*) tasks,sum(succeeded_items) succeeded,sum(live_count) live,sum(image_count) images,sum(video_count) videos,sum(failed_count) failed,sum(cancelled_count) cancelled,sum(skipped_count) skipped,sum(unsupported_count) unsupported,sum(not_needed_count) unchanged FROM tasks',
        `AND ${workCond} GROUP BY day,operation`,
      );
      d.people = read(
        'operation,count(distinct installation_id) users FROM tasks',
        `AND ${workCond} GROUP BY operation`,
      );
    }

    if (['overview', 'releases'].includes(page)) {
      d.versions = read(
        'day,version,count(DISTINCT installation_id) users FROM daily_active',
        'GROUP BY day,version',
      );
      if (page === 'releases')
        d.durations = read('version,duration_ms FROM tasks', `AND ${workCond} AND duration_ms>0`);
      d.quality = read(
        'version,channel,count(*) tasks,sum(failed_count) failed,sum(succeeded_items) succeeded,sum(live_count+image_count+video_count) products FROM tasks',
        `AND ${workCond} GROUP BY version,channel`,
      );
      d.byVersion = read(
        'version,max(channel) channel,count(distinct installation_id) users FROM daily_active',
        'GROUP BY version',
      );
      d.broken = read(
        'version,count(distinct installation_id) users FROM crashes',
        `AND ${fatalCond} GROUP BY version`,
      );
    }

    if (['overview', 'issues'].includes(page)) {
      const outcomeRow = read(
        'count(*) totalTasks, sum(CASE WHEN failed_count=0 THEN 1 ELSE 0 END) cleanTasks FROM tasks',
        `AND ${workCond}`,
      )[0];
      d.taskOutcome = {
        totalTasks: outcomeRow?.totalTasks || 0,
        cleanTasks: outcomeRow?.cleanTasks || 0,
      };
      const rateRow = run(`
        SELECT count(*) installs,
          round(avg(100.0 * s / (s + f)), 2) avgSuccessRate
        FROM (
          SELECT installation_id, sum(succeeded_items) s, sum(failed_count) f
          FROM tasks
          WHERE day BETWEEN $a AND $b AND ${fCond} AND ${workCond}
          GROUP BY installation_id
          HAVING (s + f) > 0
        )
      `)[0];
      d.installRates = {
        installs: rateRow?.installs || 0,
        avgSuccessRate: rateRow?.avgSuccessRate ?? null,
      };
    }

    if (['overview', 'releases', 'retention'].includes(page)) {
      if (hasTable(db, 'sessions')) {
        d.sessions = read(
          'day,version,count(*) sessions,count(DISTINCT installation_id) users,sum(unclean_prev_exit) unclean FROM sessions',
          'GROUP BY day,version',
        );
        d.startupMs = read('version,startup_ms FROM sessions', 'AND startup_ms IS NOT NULL AND startup_ms>0');
        d.migrations = read(
          'prev_version src,version dst,count(DISTINCT installation_id) n FROM sessions',
          "AND prev_version IS NOT NULL AND prev_version!='' AND prev_version!=version GROUP BY src,dst ORDER BY n DESC LIMIT 30",
        );
      } else {
        d.sessions = [];
        d.startupMs = [];
        d.migrations = [];
      }
    }

    if (['releases', 'acquisition'].includes(page)) {
      d.updates = hasTable(db, 'update_events')
        ? read(
            'action,target_version,error_code,count(*) n,count(DISTINCT installation_id) users FROM update_events',
            'GROUP BY action,target_version,error_code ORDER BY n DESC',
          )
        : [];
    }

    if (['overview', 'compatibility'].includes(page)) {
      const liveRouteSql = `
        SELECT NULLIF(r.source_protocol,'') src, NULLIF(r.target_protocol,'') dst,
          NULLIF(r.requested_format,'') requested, NULLIF(r.actual_format,'') actual,
          ${camCleanSql('r.camera_model')} model,
          r.succeeded_items succeeded,
          (r.live_count+r.image_count+r.video_count) products,
          r.failed_count failed, r.unsupported_count unsupported
        FROM task_routes r
        JOIN tasks t ON t.task_id=r.task_id
        WHERE r.day BETWEEN $a AND $b AND ${chanCond('r')}
          AND ($surface='' OR t.surface=$surface)
          AND ($version='' OR r.version=$version)
          AND t.${workCond}`;
      const archRouteSql = d.archived
        ? `
        UNION ALL
        SELECT NULLIF(source_protocol,'') src, NULLIF(target_protocol,'') dst,
          NULLIF(requested_format,'') requested, NULLIF(actual_format,'') actual,
          ${camCleanSql('camera_model')} model,
          succeeded_items succeeded,
          (live_count+image_count+video_count) products,
          failed_count failed, unsupported_count unsupported
        FROM daily_routes
        WHERE day BETWEEN $a AND $b AND ${fCond}`
        : '';
      d.routes = run(`
        WITH all_routes AS (${liveRouteSql}${archRouteSql})
        SELECT src, dst, requested, actual, model,
          CASE WHEN model IS NULL THEN NULL ELSE NULLIF(min(
            COALESCE((SELECT min(other.day) FROM task_routes other WHERE other.camera_model=all_routes.model AND ${chanCond('other')}), '9999-99-99'),
            COALESCE((SELECT min(dr.day) FROM daily_routes dr WHERE dr.camera_model=all_routes.model AND ${chanCond('dr')}), '9999-99-99')
          ), '9999-99-99') END first,
          sum(succeeded) succeeded, sum(products) products,
          sum(failed) failed, sum(unsupported) unsupported
        FROM all_routes
        GROUP BY src, dst, requested, actual, model
      `);
    }

    if (['issues', 'overview', 'releases'].includes(page)) {
      const liveIssueSql = `
        SELECT fingerprint, operation, stage, exception_type, error_code, version,
          sum(occurrences) hits, count(DISTINCT installation_id) users,
          min(day) first, max(day) last
        FROM errors
        WHERE day BETWEEN $a AND $b AND ${fCond}
        GROUP BY fingerprint, version`;
      const archIssueSql = d.archived
        ? `
        UNION ALL
        SELECT fingerprint, operation, stage, NULLIF(exception_type,'') exception_type,
          NULLIF(error_code,'') error_code, version,
          sum(occurrences) hits, max(installations) users,
          min(day) first, max(day) last
        FROM daily_errors
        WHERE day BETWEEN $a AND $b AND ${fCond}
        GROUP BY fingerprint, version`
        : '';
      d.issues = run(`
        WITH combined AS (${liveIssueSql}${archIssueSql})
        SELECT c.fingerprint,
          max(c.operation) operation, max(c.stage) stage,
          max(c.exception_type) exception_type, max(c.error_code) error_code,
          c.version,
          sum(c.hits) hits,
          max(c.users) users,
          max(
            COALESCE((SELECT count(DISTINCT e2.installation_id) FROM errors e2 WHERE e2.fingerprint=c.fingerprint AND e2.day BETWEEN $a AND $b AND ${filterCond('e2')}), 0),
            ${d.archived ? `COALESCE((SELECT max(de2.installations) FROM daily_errors de2 WHERE de2.fingerprint=c.fingerprint AND de2.day BETWEEN $a AND $b AND ${filterCond('de2')}), 0)` : '0'}
          ) totalUsers,
          min(c.first) first, max(c.last) last,
          NULLIF(min(
            COALESCE((SELECT min(e.day) FROM errors e WHERE e.fingerprint=c.fingerprint AND ${chanCond('e')}), '9999-99-99'),
            COALESCE((SELECT min(de.day) FROM daily_errors de WHERE de.fingerprint=c.fingerprint AND ${chanCond('de')}), '9999-99-99')
          ), '9999-99-99') firstKnown,
          NULLIF(max(
            COALESCE((SELECT max(e.day) FROM errors e WHERE e.fingerprint=c.fingerprint AND e.day < $a AND ${chanCond('e')}), ''),
            COALESCE((SELECT max(de.day) FROM daily_errors de WHERE de.fingerprint=c.fingerprint AND de.day < $a AND ${chanCond('de')}), '')
          ), '') prevDay,
          NULLIF(trim(
            COALESCE((SELECT group_concat(DISTINCT e.version) FROM errors e WHERE e.fingerprint=c.fingerprint AND e.day < $a AND ${chanCond('e')}), '') || ',' ||
            COALESCE((SELECT group_concat(DISTINCT de.version) FROM daily_errors de WHERE de.fingerprint=c.fingerprint AND de.day < $a AND ${chanCond('de')}), ''),
            ','
          ), '') prevVersions
        FROM combined c
        GROUP BY c.fingerprint, c.version
        ORDER BY totalUsers DESC, users DESC, hits DESC
      `);
      d.failures = read(
        taskFields + ' FROM tasks',
        `AND ${workCond} AND failed_count>0 ORDER BY occurred_at DESC LIMIT 100`,
      );
    }

    if (page === 'issues') {
      if (d.archived) {
        d.trend = run(`
          SELECT day, stage, fingerprint, version, sum(hits) hits FROM (
            SELECT day, stage, fingerprint, version, sum(occurrences) hits
            FROM errors WHERE day BETWEEN $a AND $b AND ${fCond}
            GROUP BY day, stage, fingerprint, version
            UNION ALL
            SELECT day, stage, fingerprint, version, sum(occurrences) hits
            FROM daily_errors WHERE day BETWEEN $a AND $b AND ${fCond}
            GROUP BY day, stage, fingerprint, version
          ) GROUP BY day, stage, fingerprint, version
        `);
      } else {
        d.trend = read(
          'day,stage,fingerprint,version,sum(occurrences) hits FROM errors',
          'GROUP BY day,stage,fingerprint,version',
        );
      }
      d.impacted = run(`
        SELECT count(DISTINCT installation_id) n FROM (
          SELECT installation_id FROM errors WHERE day BETWEEN $a AND $b AND ${fCond}
          UNION
          SELECT installation_id FROM crashes WHERE day BETWEEN $a AND $b AND ${fCond} AND ${fatalCond}
        )
      `)[0].n;
      d.impactedAll = run(`
        SELECT count(DISTINCT installation_id) n FROM (
          SELECT installation_id FROM errors WHERE day BETWEEN $a AND $b AND ${fCond}
          UNION
          SELECT installation_id FROM crashes WHERE day BETWEEN $a AND $b AND ${fCond}
        )
      `)[0].n;
      d.fatal = read(
        'fingerprint,crash_source,exception_type,hresult,uptime_sec,active_operation,installation_id FROM crashes',
      );
    }

    if (page === 'usage') {
      d.usage = read(
        'selection,surface,total_items,count(*) n FROM tasks',
        `AND ${workCond} GROUP BY selection,surface,total_items`,
      );
      d.scans = read(
        'scan_issues_json,count(*) n FROM tasks',
        'AND scan_issues_json IS NOT NULL GROUP BY scan_issues_json',
      );
      d.editFeatures = hasCol(db, 'tasks', 'edit_features_mask')
        ? read(
            'edit_features_mask,count(*) n FROM tasks',
            `AND ${workCond} AND edit_features_mask IS NOT NULL AND edit_features_mask>0 GROUP BY edit_features_mask`,
          )
        : [];
    }

    if (page === 'performance') {
      d.perf = run(`
        SELECT t.day, t.operation, t.total_items, t.succeeded_items succeeded,
          t.duration_ms, t.remux_count, t.reencode_count,
          t.hw_fallback_count, t.hdr_degraded_count, i.gpu_vendor
        FROM tasks t
        LEFT JOIN (SELECT id, gpu_vendor FROM installations) i ON i.id=t.installation_id
        WHERE t.day BETWEEN $a AND $b AND ${filterCond('t')} AND t.${workCond}
      `);
      d.perfArchive = d.archived
        ? read(
            'day,sum(tasks) tasks,sum(succeeded_items) succeeded,sum(total_items) total_items,sum(total_duration_ms) total_duration_ms,sum(remux_count) remux_count,sum(reencode_count) reencode_count,sum(hw_fallback_count) hw_fallback_count,sum(hdr_degraded_count) hdr_degraded_count FROM daily_kpi',
            'GROUP BY day',
          )
        : [];
      d.fallbackReasons = read(
        'fallback_reason,count(*) n,sum(occurrences) occ FROM errors',
        "AND fallback_reason IS NOT NULL AND fallback_reason!='' GROUP BY fallback_reason ORDER BY occ DESC LIMIT 10",
      );
      d.routeTiming = run(`
        SELECT r.operation, r.avg_duration_ms
        FROM task_routes r
        JOIN tasks t ON t.task_id=r.task_id
        WHERE r.day BETWEEN $a AND $b AND ${chanCond('r')}
          AND ($surface='' OR t.surface=$surface)
          AND ($version='' OR r.version=$version)
          AND t.${workCond}
          AND r.avg_duration_ms > 0
      `);
      d.mediaSamples = hasCol(db, 'tasks', 'media_sample_json')
        ? read(
            'media_sample_json,count(*) n FROM tasks',
            `AND ${workCond} AND media_sample_json IS NOT NULL AND media_sample_json!='' GROUP BY media_sample_json`,
          )
        : [];
      const liveEncSql = `
        SELECT r.selected_encoder, count(DISTINCT r.task_id) n
        FROM task_routes r
        JOIN tasks t ON t.task_id=r.task_id
        WHERE r.day BETWEEN $a AND $b AND ${chanCond('r')}
          AND ($surface='' OR t.surface=$surface)
          AND ($version='' OR r.version=$version)
          AND t.${workCond}
          AND r.selected_encoder IS NOT NULL AND r.selected_encoder!=''
          AND r.selected_encoder!='ProjectIsoBmffStreamRemux'
        GROUP BY r.selected_encoder`;
      const archEncSql = d.archived
        ? `
        UNION ALL
        SELECT selected_encoder, sum(tasks) n
        FROM daily_routes
        WHERE day BETWEEN $a AND $b AND ${fCond}
          AND selected_encoder!=''
          AND selected_encoder!='ProjectIsoBmffStreamRemux'
        GROUP BY selected_encoder`
        : '';
      d.enc = run(`
        SELECT selected_encoder, sum(n) n FROM (${liveEncSql}${archEncSql})
        GROUP BY selected_encoder
      `);
    }

    if (['retention', 'acquisition'].includes(page)) {
      const actStart = day(b, -364);
      d.activity = run(
        `WITH act AS (
          SELECT a.day, a.installation_id id, substr(i.first_seen,1,10) first, max(a.version) version
          FROM daily_active a
          JOIN (SELECT id,first_seen FROM installations) i ON i.id=a.installation_id
          WHERE a.day BETWEEN $a AND $b AND ${filterCond('a')}
          GROUP BY a.day, a.installation_id
        )
        SELECT day, id, first, version, min(day) OVER (PARTITION BY id) firstFilter
        FROM act
        ORDER BY day`,
        actStart,
        b,
      );
      d.activated = read(
        'installation_id id,min(day) firstTask FROM tasks',
        `AND ${workCond} AND succeeded_items > 0 GROUP BY installation_id`,
        actStart,
        b,
      );
    }

    if (page === 'retention')
      d.hours = read(
        "substr(occurred_at,12,2) hour,strftime('%w',day) weekday,count(*) n FROM tasks",
        `AND ${workCond} GROUP BY hour,weekday`,
      );

    if (['audience', 'retention', 'acquisition'].includes(page)) {
      const fields =
        page === 'audience'
          ? installFields
          : 'id,first_seen,last_seen,last_version,distribution,total_tasks,total_errors,total_crashes';
      d.installs = run(
        'SELECT ' +
          fields +
          ' FROM installations WHERE id IN (SELECT installation_id FROM daily_active WHERE day BETWEEN $a AND $b AND ' +
          fCond +
          ') ORDER BY last_seen DESC',
      );
    }
    if (page === 'audience') {
      d.ingest = hasTable(db, 'ingest_metrics')
        ? db
            .prepare(
              'SELECT status_code, sum(requests) req, sum(accepted) acc, sum(rejected) rej FROM ingest_metrics WHERE substr(hour,1,10) BETWEEN $a AND $b GROUP BY status_code ORDER BY status_code',
            )
            .all({ a, b })
        : [];
    }
    return d;
  }

  result.current = windowData(from, to);
  if (p.get('compare') === '1') result.previous = windowData(day(from, -n), day(from, -1));
  return result;
}
