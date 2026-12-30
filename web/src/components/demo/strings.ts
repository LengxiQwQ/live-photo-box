export type Lang = 'zh' | 'en';
export type Dict = Record<string, string>;

const loaders = import.meta.glob<Dict>('../../generated/app-strings.*.json', { import: 'default' });
const cache: Partial<Record<Lang, Dict>> = {};

export async function loadAppStrings(lang: Lang): Promise<Dict> {
  const hit = cache[lang];
  if (hit) return hit;
  const key = Object.keys(loaders).find((k) => k.endsWith(`app-strings.${lang}.json`));
  let dict: Dict = {};
  try {
    dict = key ? await loaders[key]() : {};
  } catch {
    dict = {};
  }
  cache[lang] = dict;
  return dict;
}

/** Strings that only exist in the web demo (everything else comes from the real app resources). */
export const DEMO: Record<Lang, Dict> = {
  zh: {
    Demo_GetApp: '下载完整版',
    Demo_DataBadge: '演示数据',
    Demo_Loading: '正在载入演示…',
    Demo_Unselected: '未选用项目',
    Demo_Expand: '展开',
    Demo_Collapse: '收起',
    Demo_Minimize: '最小化',
    Demo_Maximize: '全屏',
    Demo_RestoreWindow: '退出全屏',
    Demo_Close: '关闭',
    Demo_ReturnToPage: '返回网页 (Esc)',
    Demo_BackToHome: '返回主页',
    Demo_ToggleNav: '展开或折叠导航',
    Demo_PickerTitle: '打开',
    Demo_PickerCrumbPc: '此电脑',
    Demo_PickerCrumbPics: '图片',
    Demo_PickerCrumbFolder: '实况样本',
    Demo_PickerSearch: '在 实况样本 中搜索',
    Demo_PickerQuick: '快速访问',
    Demo_PickerDesktop: '桌面',
    Demo_PickerDownloads: '下载',
    Demo_PickerPictures: '图片',
    Demo_PickerThisPc: '此电脑',
    Demo_PickerName: '名称',
    Demo_PickerDate: '修改日期',
    Demo_PickerType: '类型',
    Demo_PickerSize: '大小',
    Demo_PickerFileName: '文件名(N):',
    Demo_PickerOpen: '打开(O)',
    Demo_PickerCancel: '取消',
    Demo_PickerItems: '{0} 个项目',
    Demo_PickerSelected: '已选择 1 个项目',
    Demo_PickerTypeDual: '实况照片（双文件）',
    Demo_PickerTypeSingle: '实况照片（单文件）',
    Demo_Coach1: '拖动播放头，逐帧查看动态画面',
    Demo_Coach2: '按住 C 键，随时对比原始封面照片',
    Demo_Coach3: '点 ⭐ 或拖动时间轴上的星标，把喜欢的一帧设为封面',
    Demo_Next: '下一步',
    Demo_Done: '知道了',
    Demo_Skip: '跳过',
    Demo_GpsYes: '包含定位信息（演示不显示坐标）',
    Demo_SplitBoundary: '播放头位于片段边界，换个位置再分割',
    Demo_ProtocolAll: '全部协议',
    Demo_LangZh: '中文(简体) (zh-Hans)',
    Demo_LangEn: 'English (en-US)',
    Demo_DiagDetails: '诊断详情',
    Demo_PlannedActions: '计划修复项',
    Demo_StatsNote: '以下数字为网页演示数据',
    Demo_Trend: '每日实况导出',
    Demo_FileDate: '2025/12/18 08:23',
    Demo_SelectSample: '选择一个样本后点击“打开”',
    Demo_ExitMax: '还原预览（Esc）',
    Demo_Lossless: '无损直通',
    Demo_FpsAvg: '平均 {0} FPS',
    Demo_SavedCopy: '已完成演示保存：{0}',
    Demo_ExportedItem: '已完成演示导出：{0}',
    Demo_QuickRepaired: '已完成兼容性修复并更新预览',
    Demo_FreezeInserted: '已在第 {0} 帧处插入定格片段',
    Demo_SpeedChangedFmt: '预览播放倍速已切换为 {0}×',
    Demo_VirtualFolderFmt: '预设演示路径：{0}',
    Demo_QueueRefreshed: '已载入内置演示队列（{0} 项）',
    Demo_BatchCompleted: '已完成批量演示处理（成功 {0} 项）',
    Demo_LatestVersion: '当前已是最新版本（v3.0.0）',
    Demo_PreviewLoadedFmt: '已在编辑器中打开预览：{0}',
  },
  en: {
    Demo_GetApp: 'Get the app',
    Demo_DataBadge: 'Demo data',
    Demo_Loading: 'Loading demo…',
    Demo_Unselected: 'Unselected items',
    Demo_Expand: 'Expand',
    Demo_Collapse: 'Collapse',
    Demo_Minimize: 'Minimize',
    Demo_Maximize: 'Full screen',
    Demo_RestoreWindow: 'Exit full screen',
    Demo_Close: 'Close',
    Demo_ReturnToPage: 'Exit Fullscreen (Esc)',
    Demo_BackToHome: 'Back to Home',
    Demo_ToggleNav: 'Expand or collapse navigation',
    Demo_PickerTitle: 'Open',
    Demo_PickerCrumbPc: 'This PC',
    Demo_PickerCrumbPics: 'Pictures',
    Demo_PickerCrumbFolder: 'Live samples',
    Demo_PickerSearch: 'Search Live samples',
    Demo_PickerQuick: 'Quick access',
    Demo_PickerDesktop: 'Desktop',
    Demo_PickerDownloads: 'Downloads',
    Demo_PickerPictures: 'Pictures',
    Demo_PickerThisPc: 'This PC',
    Demo_PickerName: 'Name',
    Demo_PickerDate: 'Date modified',
    Demo_PickerType: 'Type',
    Demo_PickerSize: 'Size',
    Demo_PickerFileName: 'File name:',
    Demo_PickerOpen: 'Open',
    Demo_PickerCancel: 'Cancel',
    Demo_PickerItems: '{0} items',
    Demo_PickerSelected: '1 item selected',
    Demo_PickerTypeDual: 'Live Photo (dual file)',
    Demo_PickerTypeSingle: 'Live Photo (single file)',
    Demo_Coach1: 'Drag the playhead to scrub through every frame',
    Demo_Coach2: 'Hold C to compare with the original cover photo',
    Demo_Coach3: 'Tap ⭐ or drag the star on the timeline to make this frame the cover',
    Demo_Next: 'Next',
    Demo_Done: 'Got it',
    Demo_Skip: 'Skip',
    Demo_GpsYes: 'Location recorded (coordinates hidden in the demo)',
    Demo_SplitBoundary: 'The playhead is on a clip edge. Move it and split again.',
    Demo_ProtocolAll: 'All protocols',
    Demo_LangZh: '中文(简体) (zh-Hans)',
    Demo_LangEn: 'English (en-US)',
    Demo_DiagDetails: 'Diagnostic details',
    Demo_PlannedActions: 'Planned fixes',
    Demo_StatsNote: 'Numbers below are demo data',
    Demo_Trend: 'Daily Live Photo exports',
    Demo_FileDate: '12/18/2025 8:23 AM',
    Demo_SelectSample: 'Pick a sample, then click Open',
    Demo_ExitMax: 'Restore preview (Esc)',
    Demo_Lossless: 'Lossless passthrough',
    Demo_FpsAvg: 'Avg {0} FPS',
    Demo_SavedCopy: 'Saved demo copy: {0}',
    Demo_ExportedItem: 'Exported demo preview: {0}',
    Demo_QuickRepaired: 'Compatibility issue repaired and preview updated',
    Demo_FreezeInserted: 'Inserted freeze-frame clip at frame #{0}',
    Demo_SpeedChangedFmt: 'Preview speed set to {0}×',
    Demo_VirtualFolderFmt: 'Preset demo path: {0}',
    Demo_QueueRefreshed: 'Loaded built-in demo queue ({0} items)',
    Demo_BatchCompleted: 'Batch demo completed ({0} succeeded)',
    Demo_LatestVersion: 'Live Photo Box is up to date (v3.0.0)',
    Demo_PreviewLoadedFmt: 'Opened preview in editor: {0}',
  },
};

const SUFFIXES = ['', '.Text', '.Content', '.Label', '.Header', '.PlaceholderText', '.ToolTipService.ToolTip', '.ToolTip'];

export function lookup(dict: Dict, lang: Lang, key: string): string | undefined {
  const demo = DEMO[lang];
  if (key in demo) return demo[key];
  for (const s of SUFFIXES) {
    const v = dict[key + s];
    if (v !== undefined) return v;
  }
  return undefined;
}

function fmtArg(v: unknown, spec: string | undefined): string {
  if (v === undefined || v === null) return '';
  if (!spec || typeof v !== 'number') return String(v);
  const f = /^F(\d)$/i.exec(spec);
  if (f) return v.toFixed(Number(f[1]));
  if (/^X$/i.test(spec)) return Math.round(v).toString(16).toUpperCase();
  const hash = /^0\.(#+)$/.exec(spec);
  if (hash) return String(Number(v.toFixed(hash[1].length)));
  const zeros = /^0\.(0+)$/.exec(spec);
  if (zeros) return v.toFixed(zeros[1].length);
  return String(v);
}

export function format(s: string, args: unknown[]): string {
  if (!args.length) return s;
  return s.replace(/\{(\d+)(?::([^}]*))?\}/g, (m, i, spec) => {
    const idx = Number(i);
    return idx < args.length ? fmtArg(args[idx], spec) : m;
  });
}
