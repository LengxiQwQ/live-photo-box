<script lang="ts">
let {
  checked,
  onchange,
  label,
  onText,
  offText,
}: { checked: boolean; onchange: (v: boolean) => void; label: string; onText?: string; offText?: string } = $props();
</script>

<button type="button" class="tg" role="switch" aria-checked={checked} aria-label={label} onclick={() => onchange(!checked)}>
  <span class="track" class:on={checked}><span class="knob"></span></span>
  {#if onText || offText}<span class="txt">{checked ? onText : offText}</span>{/if}
</button>

<style>
  .tg {
    display: inline-flex;
    align-items: center;
    gap: 12px;
    padding: 0;
    border: 0;
    background: none;
    color: var(--text);
    font: inherit;
    font-size: 13px;
    cursor: pointer;
  }
  .track {
    position: relative;
    width: 40px;
    height: 20px;
    border-radius: 10px;
    border: 1px solid var(--text-2);
    background: transparent;
    transition: background-color 0.15s;
  }
  .knob {
    position: absolute;
    top: 3px;
    left: 3px;
    width: 12px;
    height: 12px;
    border-radius: 50%;
    background: var(--text-2);
    transition: transform 0.16s ease;
  }
  .track.on {
    background: var(--primary);
    border-color: var(--primary);
  }
  .track.on .knob {
    transform: translateX(20px);
    background: var(--on-primary);
  }
  .txt {
    min-width: 1.5em;
  }
  .tg:focus-visible {
    outline: none;
  }
  .tg:focus-visible .track {
    outline: 2px solid var(--focus);
    outline-offset: 2px;
  }
</style>
