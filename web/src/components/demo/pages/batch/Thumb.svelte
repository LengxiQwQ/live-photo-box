<script lang="ts">
import { MOSAIC_TILES, mediaUrl, type Thumb } from '../../data';

let { thumb, live = true, size = 50 }: { thumb: Thumb; live?: boolean; size?: number } = $props();
</script>

<span
  class="th thumb-mosaic"
  style:width="{size}px"
  style:height="{size}px"
  style:background-image="url({mediaUrl.mosaic(thumb.sample)})"
  style:background-position-x="{(thumb.tile / (MOSAIC_TILES - 1)) * 100}%"
>
  {#if live}<span class="live">LIVE</span>{/if}
</span>

<style>
  .th {
    position: relative;
    display: block;
    flex: none;
    border-radius: 3px;
    overflow: hidden;
    box-shadow: 0 0 0 1px var(--border);
  }
  .live {
    position: absolute;
    right: 3px;
    bottom: 2px;
    padding: 0 3px;
    border-radius: 2px;
    background: var(--live-badge);
    color: #fff;
    font-size: 9px;
    font-weight: 700;
    letter-spacing: 0.04em;
    line-height: 13px;
  }
</style>
