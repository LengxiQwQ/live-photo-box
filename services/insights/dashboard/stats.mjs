const pages = 'overview acquisition retention usage compatibility performance issues releases audience'.split(
  ' ',
);
const day = (d, n = 0) => new Date(Date.parse(d) + 86400000 * n).toISOString().slice(0, 10);
const installFields =
  'id,first_seen,last_seen,last_version,os,os_build,arch,distribution,gpu_vendor,gpu_model,hw_encoders_mask,locale,ram_bucket,cpu_bucket,settings_json,country,subdivision,total_tasks,total_errors,total_crashes';
const taskFields =
  'task_id,installation_id,occurred_at,operation,version,surface,task_status,total_items,live_count,image_count,video_count,failed_count,duration_ms';
const errorFields =
  'fingerprint,task_id,installation_id,occurred_at,operation,stage,sub_stage,error_code,exception_type,version,occurrences,stack_summary,media_profile_json,camera_model,source_protocol,target_protocol,selected_encoder';
const crashFields =
  'fingerprint,installation_id,occurred_at,version,exception_type,crash_source,active_operation,stack_summary,uptime_sec';
export function query(db, page, p) {
  const all = (sql, ...args) => db.prepare(sql).all(...args);
  const [type, id] = page.split('/');
  if (id && /^[a-f0-9-]{8,36}$/i.test(id)) {
    const by = (fields, table, key) =>
      all(
        'SELECT ' + fields + ' FROM ' + table + ' WHERE ' + key + '=? ORDER BY occurred_at DESC LIMIT 100',
        id,
      );
    const errors = (k) => by(errorFields, 'errors', k);
    const crashes = (k) => by(crashFields, 'crashes', k);
    if (type === 'issues') return { errors: errors('fingerprint'), crashes: crashes('fingerprint') };
    if (type === 'tasks')
      return {
        task: by(taskFields, 'tasks', 'task_id'),
        routes: all(
          'SELECT source_protocol,target_protocol,requested_format,actual_format,camera_model,selected_encoder,live_count,image_count,video_count,failed_count,unsupported_count FROM task_routes WHERE task_id=?',
          id,
        ),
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
  const to = p.get('to') || today,
    from = p.get('from') || day(today, -29);
  const n = (Date.parse(to) - Date.parse(from)) / 86400000 + 1;
  if (![from, to].every((v) => /^\d{4}-\d\d-\d\d$/.test(v) && day(v) === v) || n < 1 || n > 366 || to > today)
    throw new RangeError();
  const channel = p.get('channel') || 'NonDev',
    surface = p.get('surface'),
    version = p.get('version');
  if (
    !['NonDev', 'All', 'Beta', 'Stable', 'Dev'].includes(channel) ||
    !['Gui', 'Cli', null, ''].includes(surface)
  )
    throw new RangeError();
  const args = [],
    where = ['1'];
  if (channel === 'NonDev') where.push("channel!='Dev'");
  else if (channel !== 'All') {
    where.push('channel=?');
    args.push(channel);
  }
  if (surface) {
    where.push('surface=?');
    args.push(surface);
  }
  if (version) {
    where.push('version=?');
    args.push(version);
  }
  const filter = where.join(' AND ');
  const result = {
    versions: all(
      'SELECT DISTINCT version FROM daily_active UNION SELECT version FROM daily_kpi ORDER BY version DESC',
    ).map((x) => x.version),
  };
  function windowData(a, b) {
    const read = (select, tail = '', start = a, end = b) =>
      all('SELECT ' + select + ' WHERE day BETWEEN ? AND ? AND ' + filter + ' ' + tail, start, end, ...args);
    const d = { from: a, to: b, archived: a < day(today, -90) };
    d.daily = read(
      'day,count(*) tasks,sum(live_count+image_count+video_count) products,sum(failed_count) failed FROM tasks',
      'GROUP BY day',
    );
    d.archive = read(
      'day,sum(tasks) tasks,sum(live_count+image_count+video_count) products,sum(failed_count) failed,sum(crashes) crashes,sum(dau) dau FROM daily_kpi',
      'GROUP BY day',
    );
    d.active = read(
      'day,count(*) dau,sum(day=substr(first_seen,1,10)) fresh FROM daily_active JOIN (SELECT id,first_seen FROM installations) ON id=installation_id',
      'GROUP BY day',
    );
    d.crashes = read('day,count(*) crashes FROM crashes', 'GROUP BY day');
    d.users = read('count(distinct installation_id) users FROM daily_active')[0].users;
    d.affected = read('count(distinct installation_id) affected FROM crashes')[0].affected;
    if (['overview', 'usage'].includes(page)) {
      d.ops = read(
        'day,operation,count(*) tasks,sum(live_count) live,sum(image_count) images,sum(video_count) videos,sum(failed_count) failed,sum(cancelled_count) cancelled,sum(skipped_count) skipped,sum(unsupported_count) unsupported,sum(not_needed_count) unchanged FROM tasks',
        'GROUP BY day,operation',
      );
      d.people = read('operation,count(distinct installation_id) users FROM tasks', 'GROUP BY operation');
    }
    if (['overview', 'releases'].includes(page)) {
      d.versions = read('day,version,count(*) users FROM daily_active', 'GROUP BY day,version');
      if (page === 'releases') d.durations = read('version,duration_ms FROM tasks', 'AND duration_ms>0');
      d.quality = read(
        'version,channel,count(*) tasks,sum(failed_count) failed,sum(live_count+image_count+video_count) products FROM tasks',
        'GROUP BY version,channel',
      );
      d.byVersion = read(
        'version,count(distinct installation_id) users FROM daily_active',
        'GROUP BY version',
      );
      d.broken = read('version,count(distinct installation_id) users FROM crashes', 'GROUP BY version');
    }
    if (['overview', 'compatibility'].includes(page)) {
      d.routes = read(
        'source_protocol src,target_protocol dst,requested_format requested,actual_format actual,camera_model model,(SELECT min(other.day) FROM task_routes other WHERE other.camera_model=task_routes.camera_model) first,sum(live_count+image_count+video_count) products,sum(failed_count) failed,sum(unsupported_count) unsupported FROM task_routes JOIN (SELECT task_id,surface FROM tasks) USING(task_id)',
        'GROUP BY src,dst,requested,actual,model',
      );
    }
    if (['issues', 'overview', 'releases'].includes(page)) {
      d.issues = read(
        'fingerprint,operation,stage,exception_type,error_code,version,sum(occurrences) hits,count(distinct installation_id) users,min(day) first,max(day) last,(SELECT min(e.day) FROM errors e WHERE e.fingerprint=errors.fingerprint) firstKnown FROM errors',
        'GROUP BY fingerprint,version ORDER BY users DESC',
      );
      d.failures = read(taskFields + ' FROM tasks', 'AND failed_count>0 ORDER BY occurred_at DESC LIMIT 100');
    }
    if (page === 'issues') {
      d.trend = read(
        'day,stage,fingerprint,version,sum(occurrences) hits FROM errors',
        'GROUP BY day,stage,fingerprint,version',
      );
      d.impacted = read('count(distinct installation_id) n FROM errors')[0].n;
      d.fatal = read(
        'fingerprint,crash_source,exception_type,uptime_sec,active_operation,installation_id FROM crashes',
      );
    }
    if (page === 'usage')
      d.usage = read(
        'selection,surface,total_items,scan_issues_json,count(*) n FROM tasks',
        'GROUP BY selection,surface,total_items,scan_issues_json',
      );
    if (page === 'performance') {
      d.perf = read(
        'day,operation,total_items,duration_ms,remux_count,reencode_count,hw_fallback_count,hdr_degraded_count,gpu_vendor FROM tasks LEFT JOIN (SELECT id,gpu_vendor FROM installations) ON id=installation_id',
      );
      d.enc = read(
        'selected_encoder,count(distinct task_id) n FROM task_routes JOIN (SELECT task_id,surface FROM tasks) USING(task_id)',
        'AND selected_encoder IS NOT NULL GROUP BY selected_encoder',
      );
    }
    if (['retention', 'acquisition'].includes(page)) {
      d.activity = read(
        'day,installation_id id,substr(first_seen,1,10) first,version FROM daily_active JOIN (SELECT id,first_seen FROM installations) ON id=installation_id',
        'ORDER BY day',
        page === 'retention' ? day(b, -364) : a,
        b,
      );
      d.activated = read(
        'installation_id id,min(day) firstTask FROM tasks',
        "AND task_status IN ('Completed','PartialFailed') GROUP BY installation_id",
      );
    }
    if (page === 'retention')
      d.hours = read(
        "substr(occurred_at,12,2) hour,strftime('%w',day) weekday,count(*) n FROM tasks",
        'GROUP BY hour,weekday',
      );
    if (['audience', 'retention', 'acquisition'].includes(page)) {
      const fields =
        page === 'audience'
          ? installFields
          : 'id,first_seen,last_seen,last_version,distribution,total_tasks,total_errors,total_crashes';
      d.installs = all(
        'SELECT ' +
          fields +
          ' FROM installations WHERE id IN (SELECT installation_id FROM daily_active WHERE day BETWEEN ? AND ? AND ' +
          filter +
          ') ORDER BY last_seen DESC',
        a,
        b,
        ...args,
      );
    }
    return d;
  }
  result.current = windowData(from, to);
  if (p.get('compare') === '1') result.previous = windowData(day(from, -n), day(from, -1));
  return result;
}
