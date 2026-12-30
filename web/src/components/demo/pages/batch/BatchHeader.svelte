<script lang="ts">
import type { Snippet } from 'svelte';
import type { IconName } from '../../icons';
import Icon from '../../ui/Icon.svelte';

let { icon, title, subtitle, children }: { icon: IconName; title: string; subtitle: string; children?: Snippet } = $props();
</script>

<header class="bh card">
  <span class="ib"><Icon name={icon} size={20} /></span>
  <div class="tx">
    <h2>{title}</h2>
    <p>{subtitle}</p>
  </div>
  <div class="acts">{@render children?.()}</div>
</header>

<style>
  .bh {
    display: flex;
    align-items: center;
    gap: 12px;
    min-height: 64px;
    padding: 10px 12px 10px 12px;
    flex: none;
  }
  .ib {
    display: grid;
    place-items: center;
    width: 36px;
    height: 36px;
    flex: none;
    border-radius: 6px;
    background: var(--surface-3);
    border: 1px solid var(--border);
  }
  .tx {
    flex: 1;
    min-width: 0;
  }
  h2 {
    margin: 0;
    font-size: 15px;
    font-weight: 700;
    line-height: 1.3;
  }
  p {
    margin: 1px 0 0;
    font-size: 12.5px;
    color: var(--text-2);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }
  .acts {
    display: flex;
    align-items: center;
    gap: 8px;
    flex: none;
  }
  @container lpb (max-width: 760px) {
    .bh {
      flex-wrap: wrap;
      gap: 8px;
    }
    .acts {
      flex-wrap: wrap;
      width: 100%;
      justify-content: flex-end;
      gap: 6px;
    }
  }
</style>
