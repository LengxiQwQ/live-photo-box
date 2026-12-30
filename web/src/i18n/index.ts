import en from './en';
import zh, { type Dict } from './zh';

export type Lang = 'zh' | 'en';
export const dicts: Record<Lang, Dict> = { zh, en };
export const useDict = (lang: Lang) => dicts[lang];

export const LINKS = {
  store: 'https://apps.microsoft.com/detail/9n3d1qnrtvch?referrer=appbadge&mode=full',
  github: 'https://github.com/lengxiqwq/live-photo-box',
  releases: 'https://github.com/lengxiqwq/live-photo-box/releases',
  issues: 'https://github.com/lengxiqwq/live-photo-box/issues',
  changelog: 'https://github.com/lengxiqwq/live-photo-box/blob/master/changelogs/CHANGELOG.md',
  cliZh: 'https://github.com/lengxiqwq/live-photo-box/blob/master/docs/CLI-User-Guide.zh-CN.md',
  cliEn: 'https://github.com/lengxiqwq/live-photo-box/blob/master/docs/CLI-User-Guide.en.md',
  blog: 'https://lengxiqwq.com',
  winget: 'winget install LengxiQwQ.LivePhotoBox',
};

/** Latest release tag, fetched at build time. Null when offline or rate-limited. */
export async function latestRelease(): Promise<string | null> {
  try {
    const ctrl = new AbortController();
    const timer = setTimeout(() => ctrl.abort(), 3000);
    const res = await fetch('https://api.github.com/repos/lengxiqwq/live-photo-box/releases/latest', {
      signal: ctrl.signal,
      headers: { Accept: 'application/vnd.github+json' },
    });
    clearTimeout(timer);
    if (!res.ok) return null;
    const data = (await res.json()) as { tag_name?: string };
    return data.tag_name ?? null;
  } catch {
    return null;
  }
}
