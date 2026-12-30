<script lang="ts">
let {
  progress,
  text,
  stats,
  time,
}: {
  progress: number;
  text: string;
  stats: Array<{ label: string; value: number; tone?: 'neutral' | 'pending' | 'ok' | 'fail' }>;
  time: string;
} = $props();
</script>

<footer class="sf card">
  <div class="bar"><div class="fill" style:transform="scaleX({Math.max(0, Math.min(1, progress))})"></div></div>
  <div class="row">
    <span class="txt">{text}</span>
    <span class="stats">
      {#each stats as s (s.label)}
        <span class="st {s.tone ?? 'neutral'}"><span class="dot"></span>{s.label}<b>{s.value}</b></span>
      {/each}
      <span class="time">{time}</span>
    </span>
  </div>
</footer>

<style>
  .sf {
    flex: none;
    padding: 10px 14px 8px;
  }
  .bar {
    height: 4px;
    border-radius: 2px;
    background: var(--surface-3);
    overflow: hidden;
  }
  .fill {
    height: 100%;
    background: var(--primary);
    transform-origin: left;
    transition: transform 0.2s linear;
  }
  .row {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    margin-top: 8px;
    font-size: 12.5px;
  }
  .txt {
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
  }
  .stats {
    display: flex;
    align-items: center;
    gap: 14px;
    flex: none;
    color: var(--text-2);
    font-size: 12px;
  }
  .st {
    display: inline-flex;
    align-items: center;
    gap: 4px;
  }
  .st b {
    margin-left: 6px;
    font-weight: 500;
    color: var(--text);
    font-variant-numeric: tabular-nums;
  }
  .st .dot {
    width: 6px;
    height: 6px;
  }
  .st.neutral .dot {
    color: var(--text-2);
  }
  .st.pending .dot {
    color: var(--pending-dot);
  }
  .st.ok .dot {
    color: var(--success);
  }
  .st.fail .dot {
    color: var(--danger);
  }
  .time {
    font-variant-numeric: tabular-nums;
  }
</style>
