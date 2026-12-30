<script lang="ts">
import { type IconName, icons } from '../icons';

let { name, size = 16, class: cls = '' }: { name: IconName; size?: number; class?: string } = $props();
</script>

<span class="ic {cls}" style:--ic-size="{size}px" aria-hidden="true">{@html icons[name]}</span>

<style>
  .ic {
    display: inline-flex;
    flex: none;
    width: var(--ic-size);
    height: var(--ic-size);
    line-height: 0;
  }
  .ic :global(svg) {
    width: 100%;
    height: 100%;
    fill: currentColor;
  }
</style>
