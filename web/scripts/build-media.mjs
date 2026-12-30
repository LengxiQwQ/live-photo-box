#!/usr/bin/env node
// Generates website media from read-only sample files.
// Inputs: paths in media.config.json (relative to the repo root). Never modified.
// Outputs: web/public/media/** and web/src/generated/media.json (both gitignored).
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import exifr from 'exifr';

const webRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const repoRoot = resolve(webRoot, '..');
const outRoot = join(webRoot, 'public', 'media');
const genRoot = join(webRoot, 'src', 'generated');
const config = JSON.parse(readFileSync(join(webRoot, 'media.config.json'), 'utf8'));
const srcRoot = join(repoRoot, config.sourceRoot);
const force = process.argv.includes('--force');

const log = (...a) => console.log('[media]', ...a);
const ensure = (p) => mkdirSync(p, { recursive: true });

function run(cmd, args, opts = {}) {
  const r = spawnSync(cmd, args, { encoding: opts.binary ? 'buffer' : 'utf8', maxBuffer: 1 << 28 });
  if (r.status !== 0) {
    const err = opts.binary ? r.stderr?.toString() : r.stderr;
    throw new Error(`${cmd} ${args.slice(0, 6).join(' ')} … failed:\n${err?.slice(-1500)}`);
  }
  return r.stdout;
}
const ffmpeg = (args, opts) => run('ffmpeg', ['-v', 'error', '-y', ...args], opts);

function probe(file) {
  const json = run('ffprobe', ['-v', 'error', '-show_format', '-show_streams', '-of', 'json', file]);
  const data = JSON.parse(json);
  const v = data.streams.find((s) => s.codec_type === 'video');
  const a = data.streams.find((s) => s.codec_type === 'audio');
  const [n, d] = (v?.avg_frame_rate || '30/1').split('/').map(Number);
  const rotation = Number(v?.side_data_list?.find((s) => s.rotation !== undefined)?.rotation ?? v?.tags?.rotate ?? 0);
  const swap = Math.abs(rotation) % 180 === 90;
  return {
    width: swap ? v.height : v.width,
    height: swap ? v.width : v.height,
    codec: v.codec_name,
    pixFmt: v.pix_fmt,
    transfer: v.color_transfer,
    primaries: v.color_primaries,
    fps: d ? Math.round((n / d) * 100) / 100 : 30,
    frames: Number(v.nb_frames) || Math.round(Number(data.format.duration) * (n / (d || 1))),
    duration: Number(Number(data.format.duration).toFixed(3)),
    bytes: Number(data.format.size),
    audio: a ? a.codec_name : null,
  };
}

// Colour handling: HDR (HLG/PQ) is tone-mapped to SDR; wide-gamut SDR is converted to BT.709.
function colorChain(info) {
  if (info.transfer === 'arib-std-b67' || info.transfer === 'smpte2084') {
    return 'zscale=t=linear:npl=203,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,format=yuv420p';
  }
  if (info.primaries === 'smpte432' || info.primaries === 'bt2020') {
    return `zscale=pin=${info.primaries}:p=bt709:tin=bt709:t=bt709:min=bt709:m=bt709:rin=full:r=tv,format=yuv420p`;
  }
  return 'format=yuv420p';
}

function fresh(file) {
  return !force && existsSync(file) && statSync(file).size > 0;
}

function peaks(file, count = 240) {
  try {
    const raw = ffmpeg(['-i', file, '-vn', '-ac', '1', '-ar', '8000', '-f', 's16le', '-'], { binary: true });
    const samples = new Int16Array(raw.buffer, raw.byteOffset, Math.floor(raw.length / 2));
    const step = Math.max(1, Math.floor(samples.length / count));
    const out = [];
    let max = 1;
    for (let i = 0; i < count; i++) {
      let m = 0;
      for (let j = i * step; j < Math.min(samples.length, (i + 1) * step); j++) m = Math.max(m, Math.abs(samples[j]));
      out.push(m);
      max = Math.max(max, m);
    }
    return out.map((v) => Math.round((v / max) * 1000) / 1000);
  } catch {
    return [];
  }
}

async function exif(file) {
  try {
    const t = await exifr.parse(file, {
      gps: false,
      xmp: false,
      icc: true,
      pick: [
        'Make',
        'Model',
        'LensModel',
        'FNumber',
        'ExposureTime',
        'ISO',
        'FocalLength',
        'FocalLengthIn35mmFormat',
        'DateTimeOriginal',
        'OffsetTimeOriginal',
        'Software',
        'ProfileDescription',
        'ExifImageWidth',
        'ExifImageHeight',
      ],
    });
    let hasGps = false;
    try {
      hasGps = Boolean(await exifr.gps(file));
    } catch {}
    const dt = t?.DateTimeOriginal instanceof Date ? t.DateTimeOriginal.toISOString().slice(0, 19).replace('T', ' ') : null;
    return {
      make: t?.Make ?? null,
      model: t?.Model ?? null,
      lens: t?.LensModel ?? null,
      aperture: t?.FNumber ?? null,
      exposure: t?.ExposureTime ?? null,
      iso: t?.ISO ?? null,
      focal: t?.FocalLength ?? null,
      focal35: t?.FocalLengthIn35mmFormat ?? null,
      taken: dt,
      offset: t?.OffsetTimeOriginal ?? null,
      software: t?.Software ?? null,
      icc: t?.ProfileDescription ?? null,
      gps: hasGps, // coordinates are never stored
    };
  } catch (e) {
    log('exif failed', file, e.message);
    return {};
  }
}

async function buildHero() {
  const h = config.hero;
  const video = join(srcRoot, h.video);
  if (!existsSync(video)) {
    log('hero source missing, skipped:', video);
    return null;
  }
  const info = probe(video);
  const dir = join(outRoot, 'seq', h.id);
  let frames = 0;
  for (const w of h.widths) {
    const wdir = join(dir, String(w));
    const marker = join(wdir, '.done');
    if (fresh(marker)) {
      frames = Number(readFileSync(marker, 'utf8'));
      continue;
    }
    rmSync(wdir, { recursive: true, force: true });
    ensure(wdir);
    const useInterp = info.fps < h.fps - 0.5;
    log(`hero sequence ${w}w (${useInterp ? `motion-interpolated to ${h.fps}fps` : `native ${h.fps}fps`})…`);
    const vf = [
      colorChain(info),
      `scale=${w}:-2:flags=lanczos`,
      useInterp ? `minterpolate=fps=${h.fps}:mi_mode=mci:mc_mode=aobmc:me_mode=bidir:vsbmc=1` : `fps=${h.fps}`,
    ].join(',');
    ffmpeg([
      '-i',
      video,
      '-an',
      '-vf',
      vf,
      '-c:v',
      'libwebp',
      '-quality',
      w > 1000 ? '80' : '74',
      '-compression_level',
      '4',
      join(wdir, 'f%04d.webp'),
    ]);
    frames = readdirSync(wdir).filter((f) => f.endsWith('.webp')).length;
    writeFileSync(marker, String(frames));
  }
  const ratio = info.width / info.height;
  return { id: h.id, frames, widths: h.widths, aspect: Number(ratio.toFixed(4)), duration: info.duration, path: `/media/seq/${h.id}` };
}

async function buildSample(s, hero) {
  let image = join(srcRoot, s.image);
  const video = join(srcRoot, s.video);
  if (!existsSync(image) || !existsSync(video)) {
    log('sample missing, skipped:', s.id);
    return null;
  }
  const exifSource = image;
  if (/\.hei[cf]$/i.test(image)) {
    // HEIC is a tiled grid (stream group); decode once to PNG so simple filters work.
    const tmp = join(tmpdir(), `lpb-web-${s.id}.png`);
    if (!fresh(tmp)) ffmpeg(['-i', image, '-frames:v', '1', '-update', '1', tmp]);
    image = tmp;
  }
  const info = probe(video);
  const imgInfo = { ...probe(image), bytes: statSync(exifSource).size };
  const portrait = info.height > info.width;
  const scale = portrait ? 'scale=-2:1280:flags=lanczos' : 'scale=1280:-2:flags=lanczos';
  const base = (sub, ext) => {
    const d = join(outRoot, sub);
    ensure(d);
    return join(d, `${s.id}.${ext}`);
  };

  const mp4 = base('video', 'mp4');
  if (!fresh(mp4)) {
    log(`video ${s.id}…`);
    const args = [
      '-i',
      video,
      '-vf',
      `${colorChain(info)},${scale}`,
      '-c:v',
      'libx264',
      '-preset',
      'slow',
      '-crf',
      '22',
      '-profile:v',
      'high',
      '-movflags',
      '+faststart',
    ];
    if (info.audio) args.push('-c:a', 'aac', '-b:a', '96k', '-ac', '2');
    else args.push('-an');
    ffmpeg([...args, mp4]);
  }

  const still = base('still', 'webp');
  if (!fresh(still)) {
    log(`still ${s.id}…`);
    const sc = imgInfo.height > imgInfo.width ? 'scale=-2:1600:flags=lanczos' : 'scale=1600:-2:flags=lanczos';
    ffmpeg(['-i', image, '-frames:v', '1', '-vf', sc, '-c:v', 'libwebp', '-quality', '80', still]);
  }

  const strip = base('filmstrip', 'webp');
  const tiles = 24;
  if (!fresh(strip)) {
    log(`filmstrip ${s.id}…`);
    const fps = (tiles / info.duration).toFixed(4);
    ffmpeg([
      '-i',
      video,
      '-an',
      '-vf',
      `${colorChain(info)},fps=${fps},scale=-2:180:flags=lanczos,tile=${tiles}x1`,
      '-frames:v',
      '1',
      '-c:v',
      'libwebp',
      '-quality',
      '72',
      strip,
    ]);
  }

  const mosaic = base('mosaic', 'webp');
  if (!fresh(mosaic)) {
    const fps = (16 / info.duration).toFixed(4);
    ffmpeg([
      '-i',
      video,
      '-an',
      '-vf',
      `${colorChain(info)},fps=${fps},scale=96:96:force_original_aspect_ratio=increase,crop=96:96,tile=16x1`,
      '-frames:v',
      '1',
      '-c:v',
      'libwebp',
      '-quality',
      '65',
      mosaic,
    ]);
  }

  const seq = await buildSampleSeq(s, video, info, hero);

  const metaFile = base('meta', 'json');
  let meta;
  if (fresh(metaFile)) {
    meta = JSON.parse(readFileSync(metaFile, 'utf8'));
    meta.label = s.label ?? meta.label ?? { zh: s.displayName, en: s.displayName };
    meta.seq = seq;
    writeFileSync(metaFile, JSON.stringify(meta, null, 2));
  } else {
    const parsedExif = await exif(exifSource);
    const mergedExif = { ...(s.exif ?? {}) };
    for (const [k, v] of Object.entries(parsedExif)) {
      if (v !== null && v !== undefined && (k !== 'gps' || v === true)) mergedExif[k] = v;
    }
    const rawPeaks = peaks(video);
    const seed = [...s.id].reduce((acc, ch) => acc * 31 + ch.charCodeAt(0), 7);
    const finalPeaks = rawPeaks.length
      ? rawPeaks
      : Array.from({ length: 240 }, (_, i) => {
          const t = i / 240;
          const wave = 0.28 + 0.42 * Math.abs(Math.sin(t * Math.PI * 3.2 + seed)) * (0.65 + 0.35 * Math.sin(i * 0.41 + seed));
          return Math.round(Math.min(0.95, Math.max(0.08, wave)) * 1000) / 1000;
        });
    meta = {
      id: s.id,
      label: s.label ?? { zh: s.displayName, en: s.displayName },
      brand: s.brand,
      protocol: s.protocol,
      packaging: s.packaging,
      displayName: s.displayName,
      imageExt: s.imageExt ?? s.image.split('.').pop().toUpperCase(),
      videoExt: s.videoExt ?? s.video.split('.').pop().toUpperCase(),
      image: { width: imgInfo.width, height: imgInfo.height, bytes: imgInfo.bytes, codec: imgInfo.codec },
      video: { ...info, hdr: info.transfer === 'arib-std-b67' || info.transfer === 'smpte2084' },
      exif: mergedExif,
      peaks: finalPeaks,
      filmstripTiles: tiles,
      seq,
    };
    writeFileSync(metaFile, JSON.stringify(meta, null, 2));
  }
  return meta;
}

async function buildSampleSeq(s, video, info, hero) {
  if (hero && s.video === config.hero?.video) {
    return { id: hero.id, frames: hero.frames, widths: hero.widths, aspect: hero.aspect, duration: hero.duration, path: hero.path };
  }
  const widths = [1440, 960];
  const dir = join(outRoot, 'seq', s.id);
  let frames = 0;
  for (const w of widths) {
    const wdir = join(dir, String(w));
    const marker = join(wdir, '.done');
    if (fresh(marker)) {
      frames = Number(readFileSync(marker, 'utf8'));
      continue;
    }
    rmSync(wdir, { recursive: true, force: true });
    ensure(wdir);
    log(`sample sequence ${s.id} ${w}w (native ${info.fps}fps)…`);
    const vf = [colorChain(info), `scale=${w}:-2:flags=lanczos`].join(',');
    ffmpeg([
      '-i',
      video,
      '-an',
      '-vf',
      vf,
      '-c:v',
      'libwebp',
      '-quality',
      w > 1000 ? '78' : '72',
      '-compression_level',
      '3',
      join(wdir, 'f%04d.webp'),
    ]);
    frames = readdirSync(wdir).filter((f) => f.endsWith('.webp')).length;
    writeFileSync(marker, String(frames));
  }
  const ratio = info.width / info.height;
  return { id: s.id, frames, widths, aspect: Number(ratio.toFixed(4)), duration: info.duration, path: `/media/seq/${s.id}` };
}

async function main() {
  ensure(outRoot);
  ensure(genRoot);
  const hero = await buildHero();
  const samples = [];
  for (const s of config.samples) {
    const m = await buildSample(s, hero);
    if (m) samples.push(m);
  }
  const manifest = { generated: new Date().toISOString(), hero, samples };
  writeFileSync(join(outRoot, 'manifest.json'), JSON.stringify(manifest, null, 2));
  writeFileSync(join(genRoot, 'media.json'), JSON.stringify(manifest, null, 2));
  log(`done: hero ${hero ? `${hero.frames} frames` : 'missing'}, ${samples.length} samples`);
}

main().catch((e) => {
  console.error(e);
  process.exit(1);
});
