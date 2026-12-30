<script lang="ts">
import type { Snippet } from 'svelte';
import type { IconName } from '../icons';
import { type ThemePref, useDemo } from '../state.svelte';
import type { Lang } from '../strings';
import Icon from '../ui/Icon.svelte';
import Select from '../ui/Select.svelte';
import Toggle from '../ui/Toggle.svelte';

const demo = useDemo();
const t = demo.t;
let opacity = $state(100);
let concurrency = $state('auto');
</script>

{#snippet row(icon: IconName, title: string, desc: string, control: Snippet)}
  <div class="row card">
    <span class="ri"><Icon name={icon} size={18} /></span>
    <div class="rt">
      <div class="r-t">{title}</div>
      <div class="r-d">{desc}</div>
    </div>
    <div class="rc">{@render control()}</div>
  </div>
{/snippet}

<div class="settings">
  <div class="inner">
    <h1>{t('SettingsPage_Title')}</h1>

    <h2><Icon name="paintBrush" size={18} />{t('SettingsPage_Appearance_Header')}</h2>
    {#snippet langCtl()}
      <Select
        value={demo.lang}
        options={[
          { value: 'zh', label: t('Demo_LangZh') },
          { value: 'en', label: t('Demo_LangEn') },
        ]}
        label={t('SettingsPage_Language')}
        width="210px"
        onchange={(v) => demo.setLang(v as Lang)}
      />
    {/snippet}
    {@render row('localLanguage', t('SettingsPage_Language'), t('SettingsPage_Language_Desc'), langCtl)}

    {#snippet themeCtl()}
      <Select
        value={demo.themePref}
        options={[
          { value: 'light', label: t('SettingsPage_Theme_Light') },
          { value: 'dark', label: t('SettingsPage_Theme_Dark') },
          { value: 'system', label: t('SettingsPage_Theme_System') },
        ]}
        label={t('SettingsPage_Theme_Header')}
        width="210px"
        onchange={(v) => (demo.themePref = v as ThemePref)}
      />
    {/snippet}
    {@render row('weatherMoon', t('SettingsPage_Theme_Header'), t('SettingsPage_Theme_Desc'), themeCtl)}

    {#snippet backdropCtl()}
      <Select
        value={demo.settings.backdrop}
        options={[
          { value: 'mica', label: t('SettingsPage_Backdrop_Mica') },
          { value: 'micaAlt', label: t('SettingsPage_Backdrop_MicaAlt') },
          { value: 'acrylic', label: t('SettingsPage_Backdrop_Acrylic') },
          { value: 'none', label: t('SettingsPage_Backdrop_None') },
        ]}
        label={t('SettingsPage_Backdrop_Header')}
        width="210px"
        onchange={(v) => (demo.settings.backdrop = v)}
      />
    {/snippet}
    {@render row('layer', t('SettingsPage_Backdrop_Header'), t('SettingsPage_Backdrop_Desc'), backdropCtl)}

    {#snippet opacityCtl()}
      <div class="slider">
        <input
          type="range"
          name="windowOpacity"
          min="50"
          max="100"
          bind:value={opacity}
          aria-label={t('SettingsPage_WindowOpacity_Header')}
          style:--p="{((opacity - 50) / 50) * 100}%"
        />
        <span class="val">{opacity}%</span>
      </div>
    {/snippet}
    {@render row('eye', t('SettingsPage_WindowOpacity_Header'), t('SettingsPage_WindowOpacity_Desc'), opacityCtl)}

    {#snippet layoutCtl()}
      <div class="inline">
        <button type="button" class="btn sm" onclick={() => demo.toast(t('Status_DoneSimple'), { kind: 'success' })}>{t('EditPage_ResetTransformBtn')}</button>
        <Toggle
          checked={demo.settings.rememberLayout}
          label={t('SettingsPage_RememberLayout_Header')}
          onText={t('Toggle_OnOff.OnContent')}
          offText={t('Toggle_OnOff.OffContent')}
          onchange={(v) => (demo.settings.rememberLayout = v)}
        />
      </div>
    {/snippet}
    {@render row('windowIcon', t('SettingsPage_RememberLayout_Header'), t('SettingsPage_RememberLayout_Desc'), layoutCtl)}

    {#snippet labelsCtl()}
      <Toggle
        checked={demo.settings.timelineLabels}
        label={t('SettingsPage_TimelineLabels_Header')}
        onText={t('Toggle_OnOff.OnContent')}
        offText={t('Toggle_OnOff.OffContent')}
        onchange={(v) => (demo.settings.timelineLabels = v)}
      />
    {/snippet}
    {@render row('timeline', t('SettingsPage_TimelineLabels_Header'), t('SettingsPage_TimelineLabels_Desc'), labelsCtl)}

    <h2><Icon name="settings" size={18} />{t('SettingsPage_General_Header')}</h2>
    {#snippet recCtl()}
      <Toggle
        checked={demo.settings.recursive}
        label={t('SettingsPage_General_RecursiveScan')}
        onText={t('Toggle_OnOff.OnContent')}
        offText={t('Toggle_OnOff.OffContent')}
        onchange={(v) => (demo.settings.recursive = v)}
      />
    {/snippet}
    {@render row('folder', t('SettingsPage_General_RecursiveScan'), t('SettingsPage_General_RecursiveScan_Desc'), recCtl)}

    {#snippet subCtl()}
      <Toggle
        checked={demo.settings.preserveSub}
        label={t('SettingsPage_General_OutputPreserveSubfolder')}
        onText={t('Toggle_OnOff.OnContent')}
        offText={t('Toggle_OnOff.OffContent')}
        onchange={(v) => (demo.settings.preserveSub = v)}
      />
    {/snippet}
    {@render row('folderOpen', t('SettingsPage_General_OutputPreserveSubfolder'), t('SettingsPage_General_OutputPreserveSubfolder_Desc'), subCtl)}

    {#snippet concCtl()}
      <Select
        value={concurrency}
        options={[
          { value: 'auto', label: t('SettingsPage_BatchConcurrency_Auto') },
          { value: '2', label: '2' },
          { value: '4', label: '4' },
          { value: '8', label: '8' },
        ]}
        label={t('SettingsPage_BatchConcurrency_Header')}
        width="210px"
        onchange={(v) => (concurrency = v)}
      />
    {/snippet}
    {@render row('topSpeed', t('SettingsPage_BatchConcurrency_Header'), t('SettingsPage_BatchConcurrency_Desc'), concCtl)}
  </div>
</div>

<style>
  .settings {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
  }
  .inner {
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 12px 20px 28px 16px;
    max-width: 1100px;
  }
  h1 {
    margin: 4px 0 6px;
    font-size: 20px;
    font-weight: 700;
  }
  h2 {
    display: flex;
    align-items: center;
    gap: 8px;
    margin: 14px 0 6px;
    font-size: 15px;
    font-weight: 700;
  }
  h1 + h2 {
    margin-top: 0;
  }
  .row {
    display: flex;
    align-items: center;
    gap: 16px;
    min-height: 70px;
    padding: 12px 18px;
  }
  .ri {
    display: inline-flex;
    color: var(--text);
  }
  .rt {
    flex: 1;
    min-width: 0;
  }
  .r-t {
    font-size: 14px;
  }
  .r-d {
    margin-top: 2px;
    font-size: 12.5px;
    color: var(--text-2);
  }
  .rc {
    flex: none;
  }
  .inline {
    display: flex;
    align-items: center;
    gap: 12px;
  }
  .slider {
    display: flex;
    align-items: center;
    gap: 12px;
  }
  .slider input {
    appearance: none;
    width: 170px;
    height: 18px;
    background: transparent;
  }
  .slider input::-webkit-slider-runnable-track {
    height: 4px;
    border-radius: 2px;
    background: linear-gradient(to right, var(--text) var(--p), var(--border-strong) var(--p));
  }
  .slider input::-webkit-slider-thumb {
    appearance: none;
    width: 18px;
    height: 18px;
    margin-top: -7px;
    border-radius: 50%;
    background: var(--text);
    border: 4px solid var(--surface);
    box-shadow: 0 0 0 1px var(--border-strong);
  }
  .val {
    min-width: 54px;
    padding: 4px 10px;
    border-radius: 4px;
    background: var(--surface-3);
    font-size: 12.5px;
    text-align: center;
    font-variant-numeric: tabular-nums;
  }
</style>
