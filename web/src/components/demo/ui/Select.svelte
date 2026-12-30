<script lang="ts">
import Icon from './Icon.svelte';
import type { Option } from './types';

let {
  value,
  options,
  onchange,
  label,
  name,
  width,
}: { value: string; options: Option[]; onchange?: (v: string) => void; label?: string; name?: string; width?: string } = $props();
</script>

<div class="sel" class:fill={width === '100%'} style:width>
  <select name={name ?? label ?? 'select'} {value} aria-label={label} onchange={(e) => onchange?.((e.currentTarget as HTMLSelectElement).value)}>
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
    flex: none;
    min-width: 0;
  }
  .sel.fill {
    flex: 1 1 0%;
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
