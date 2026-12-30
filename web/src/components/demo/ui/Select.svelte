<script lang="ts">
import Icon from './Icon.svelte';
import type { Option } from './types';

let {
  value,
  options,
  onchange,
  label,
  width,
}: { value: string; options: Option[]; onchange?: (v: string) => void; label?: string; width?: string } = $props();
</script>

<div class="sel" style:width>
  <select {value} aria-label={label} onchange={(e) => onchange?.((e.currentTarget as HTMLSelectElement).value)}>
    {#each options as o (o.value)}
      <option value={o.value}>{o.label}</option>
    {/each}
  </select>
  <span class="chev"><Icon name="chevronDown" size={14} /></span>
</div>

<style>
  .sel {
    position: relative;
    display: inline-flex;
    min-width: 0;
  }
  select {
    appearance: none;
    width: 100%;
    height: 32px;
    padding: 0 30px 0 11px;
    border-radius: 4px;
    border: 1px solid var(--control-border);
    border-bottom-color: var(--control-border-bottom);
    background: var(--control);
    color: var(--text);
    font: inherit;
    font-size: 13px;
    text-overflow: ellipsis;
    cursor: pointer;
  }
  select:hover {
    background: var(--control-hover);
  }
  select:focus-visible {
    outline: 2px solid var(--focus);
    outline-offset: 1px;
  }
  option {
    background: var(--flyout);
    color: var(--text);
  }
  .chev {
    position: absolute;
    right: 10px;
    top: 50%;
    transform: translateY(-50%);
    color: var(--text-2);
    pointer-events: none;
  }
</style>
