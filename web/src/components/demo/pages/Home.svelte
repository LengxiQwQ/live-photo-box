<script lang="ts">
import { asset } from '../data';
import type { IconName } from '../icons';
import { type Page, useDemo } from '../state.svelte';
import Icon from '../ui/Icon.svelte';
import Select from '../ui/Select.svelte';

const demo = useDemo();
const t = demo.t;

const features: Array<{ page: Page; icon: IconName; title: string; desc: string }> = [
  { page: 'edit', icon: 'edit', title: 'Nav_KeyPhoto', desc: 'AboutPage_FeatureEditDesc' },
  { page: 'merge', icon: 'arrowShuffle', title: 'Nav_Merge', desc: 'AboutPage_FeatureMergeDesc' },
  { page: 'split', icon: 'cut', title: 'Nav_Split', desc: 'AboutPage_FeatureSplitDesc' },
  { page: 'repair', icon: 'wrench', title: 'Nav_Repair', desc: 'AboutPage_FeatureRepairDesc' },
];

const paras = $derived(
  [t('HomePage_Intro1'), t('HomePage_Intro2')]
    .join('\n\n')
    .split(/\n\s*\n/)
    .map((p) => p.trim())
    .filter(Boolean),
);

let range = $state('week');
const week = [4, 7, 3, 9, 6, 2, 6];
const month = [3, 5, 2, 6, 4, 8, 5, 7, 2, 4, 9, 6, 3, 5, 7, 4, 6, 2, 8, 5, 3, 6, 4, 7, 9, 5, 3, 6, 8, 6];
const bars = $derived(range === 'week' ? week : month);
const max = $derived(Math.max(...bars));
const exported = $derived(bars.reduce((a, b) => a + b, 0));
</script>

<div class="home" data-lenis-prevent>
  <div class="inner">
    <section class="banner">
      <img src={asset('/app/banner_01.jpg')} alt="" />
      <div class="shade"></div>
      <div class="hero-t sr-only">{t('HomePage_HeroTitle')}</div>
      <div class="hero-s sr-only">{t('HomePage_HeroSubtitle').replace(/^[—\s]+/, '')}</div>
      <div class="welcome">{t('HomePage_WelcomeTitle')}</div>
    </section>

    <div class="feats">
      {#each features as f (f.page)}
        <button type="button" class="feat card" onclick={() => demo.navigate(f.page)}>
          <span class="fi"><Icon name={f.icon} size={18} /></span>
          <span class="chev"><Icon name="chevronRight" size={14} /></span>
          <span class="ft">{t(f.title)}</span>
          <span class="fd">{t(f.desc)}</span>
        </button>
      {/each}
    </div>

    <section class="intro card">
      {#each paras as p, i (i)}<p>{p}</p>{/each}
    </section>

    <div class="st-head">
      <span class="st-t">{t('HomeStats_Title')}</span>
      <span class="demo-badge">{t('Demo_DataBadge')}</span>
      <span class="grow"></span>
      <Select
        value={range}
        options={[
          { value: 'week', label: t('HomeStats_Week') },
          { value: 'month', label: t('HomeStats_Month') },
        ]}
        label={t('HomeStats_Title')}
        width="120px"
        onchange={(v) => (range = v)}
      />
    </div>
    <section class="stats card">
      <div class="nums">
        <div><span class="nl">{t('HomeStats_Exported')}</span><span class="nv">{exported}</span></div>
        <div><span class="nl">{t('HomeStats_Failed')}</span><span class="nv">1</span></div>
        <div><span class="nl">{t('HomeStats_Tasks')}</span><span class="nv">{exported + 1}</span></div>
      </div>
      <div class="chart" aria-label={t('Demo_Trend')}>
        <div class="ch-t">{t('Demo_Trend')}</div>
        <div class="bars">
          {#each bars as b, i (i)}<span class="b" style:transform="scaleY({b / max})"></span>{/each}
        </div>
      </div>
      <div class="note">{t('Demo_StatsNote')}</div>
    </section>
  </div>
</div>

<style>
  .home {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
  }
  .inner {
    display: flex;
    flex-direction: column;
    gap: 16px;
    padding: 14px 20px 24px 16px;
    max-width: 1280px;
  }
  .banner {
    position: relative;
    height: clamp(200px, 30vh, 300px);
    border-radius: 8px;
    overflow: hidden;
    box-shadow: var(--shadow);
  }
  .banner img {
    width: 100%;
    height: 100%;
    object-fit: cover;
    object-position: center 35%;
  }
  .shade {
    position: absolute;
    inset: 0;
    background: linear-gradient(to top, rgba(0, 0, 0, 0.45), transparent 45%);
  }
  .hero-t {
    position: absolute;
    left: 0;
    right: 0;
    top: 28%;
    text-align: center;
    color: rgba(255, 255, 255, 0.92);
    font-size: clamp(32px, 5vw, 52px);
    font-weight: 600;
    letter-spacing: 0.04em;
    text-shadow: 0 2px 18px rgba(0, 0, 0, 0.35);
  }
  .hero-s {
    position: absolute;
    left: 0;
    right: 0;
    top: calc(28% + clamp(46px, 7vw, 70px));
    text-align: center;
    color: rgba(255, 255, 255, 0.88);
    font-size: 14px;
    text-shadow: 0 1px 8px rgba(0, 0, 0, 0.4);
  }
  .welcome {
    position: absolute;
    left: 24px;
    bottom: 18px;
    color: #fff;
    font-size: 19px;
    font-weight: 700;
    text-shadow: 0 1px 8px rgba(0, 0, 0, 0.45);
  }
  .feats {
    display: grid;
    grid-template-columns: repeat(4, minmax(0, 1fr));
    gap: 12px;
  }
  .feat {
    position: relative;
    display: flex;
    flex-direction: column;
    gap: 4px;
    padding: 14px 14px 12px;
    text-align: left;
    cursor: pointer;
    transition:
      transform 0.15s ease,
      box-shadow 0.15s ease;
  }
  .feat:hover {
    transform: translateY(-2px);
    box-shadow: var(--shadow-lg);
  }
  .fi {
    display: grid;
    place-items: center;
    width: 32px;
    height: 32px;
    margin-bottom: 10px;
    border-radius: 6px;
    background: var(--surface-3);
  }
  .chev {
    position: absolute;
    right: 14px;
    top: 22px;
    color: var(--text-2);
  }
  .ft {
    font-weight: 700;
    font-size: 13.5px;
  }
  .fd {
    font-size: 12.5px;
    color: var(--text-2);
    line-height: 1.5;
    display: -webkit-box;
    -webkit-line-clamp: 2;
    line-clamp: 2;
    -webkit-box-orient: vertical;
    overflow: hidden;
  }
  .intro {
    padding: 18px 22px;
  }
  .intro p {
    margin: 0 0 14px;
    font-size: 14px;
    line-height: 1.85;
  }
  .intro p:last-child {
    margin-bottom: 0;
  }
  .st-head {
    display: flex;
    align-items: center;
    gap: 10px;
    margin-top: 4px;
  }
  .st-t {
    font-weight: 700;
    font-size: 15px;
  }
  .demo-badge {
    padding: 1px 8px;
    border-radius: 10px;
    background: var(--warning-bg);
    border: 1px solid var(--warning-border);
    color: var(--warning);
    font-size: 11.5px;
  }
  .grow {
    flex: 1;
  }
  .stats {
    display: grid;
    grid-template-columns: auto 1fr;
    gap: 18px 40px;
    padding: 18px 20px;
  }
  .nums {
    display: flex;
    gap: 48px;
  }
  .nums > div {
    display: flex;
    flex-direction: column;
    gap: 4px;
  }
  .nl {
    font-size: 12.5px;
    color: var(--text-2);
  }
  .nv {
    font-size: 26px;
    font-weight: 700;
    font-variant-numeric: tabular-nums;
  }
  .chart {
    display: flex;
    flex-direction: column;
    gap: 8px;
    min-width: 0;
  }
  .ch-t {
    font-size: 12.5px;
    color: var(--text-2);
  }
  .bars {
    display: flex;
    align-items: flex-end;
    gap: 4px;
    height: 54px;
  }
  .b {
    flex: 1;
    height: 100%;
    border-radius: 2px 2px 0 0;
    background: var(--wave);
    transform-origin: bottom;
    transition: transform 0.3s ease;
  }
  .note {
    grid-column: 1 / -1;
    font-size: 12px;
    color: var(--text-3);
  }
  @container lpb (max-width: 1100px) {
    .feats {
      grid-template-columns: repeat(2, minmax(0, 1fr));
    }
  }
</style>
