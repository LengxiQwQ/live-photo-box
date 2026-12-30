<script lang="ts">
import { active, layout, nav, scroll, ui } from '~/lib/progress';

let { lang = 'zh' }: { lang?: 'zh' | 'en' } = $props();
const current = $derived(
  Math.max(
    0,
    $layout.findIndex((c) => c.id === $active),
  ),
);
const percent = $derived((100 * $scroll.y) / Math.max(1, $scroll.max));
const label = $derived(lang === 'en' ? 'Chapters' : '章节');
let open = $state(false);
let shell: HTMLElement;
let toggle: HTMLButtonElement;
function jump(i: number) {
  if (open) toggle.focus({ preventScroll: true });
  open = false;
  const clip = $layout[i];
  if (clip) nav.scrollTo(`#${clip.id}`);
}
let scrubbing = $state(false);
let atTop = $state(false);
const compact = $derived($ui.calm || $ui.immersive || $active === 'fidelity');
function scrub(start: boolean) {
  if (scrubbing === start) return;
  if (start) atTop = compact;
  scrubbing = start;
  window.dispatchEvent(new CustomEvent('lpb:scrub', { detail: start }));
}
</script>

<svelte:window onpointerdown={e=>{if(!shell?.contains(e.target as Node))open=false}}
  onkeydown={e=>{if(e.key==='Escape' && open){open=false;toggle.focus({preventScroll:true})}}}
  onpointerup={()=>scrub(false)} onpointercancel={()=>scrub(false)} />
<nav bind:this={shell} class="tl" class:compact={scrubbing?atTop:compact} aria-label={label} hidden={!$ui.timeline && !scrubbing}
  onfocusout={e=>{if(!shell.contains(e.relatedTarget as Node))open=false}}>
  <div class="quick">
    <button disabled={!current} aria-label={lang==='en'?'Previous chapter':'上一章'} onclick={()=>jump(current-1)}>
      <svg viewBox="0 0 20 20" aria-hidden="true"><path d="M12 4 6 10l6 6"/></svg>
    </button>
    <button bind:this={toggle} class="menu" aria-expanded={open} aria-controls="chapters" onclick={()=>open=!open}>
      <span>{current+1} / {$layout.length}</span>
      <strong class="name">{$layout[current]?.label}</strong>
      <svg viewBox="0 0 20 20" aria-hidden="true"><path d="M3 5h14M3 10h14M3 15h14"/></svg>
    </button>
    <button disabled={current===$layout.length-1} aria-label={lang==='en'?'Next chapter':'下一章'} onclick={()=>jump(current+1)}>
      <svg viewBox="0 0 20 20" aria-hidden="true"><path d="m8 4 6 6-6 6"/></svg>
    </button>
  </div>
  <div class="track" id="chapters" class:open>
    {#each $layout as c,i (c.id)}
      <button class="clip" data-clip-id={c.id} aria-current={i===current?'step':undefined} onclick={()=>jump(i)}>{c.label}</button>
    {/each}
  </div>
  <input type="range" min="0" max="100" step=".01" value={percent} style:--progress={percent+'%'}
    aria-label={lang==='en'?'Story progress':'网页阅读进度'} aria-valuetext={$layout[current]?.label}
    onpointerdown={()=>scrub(true)} oninput={e=>nav.scrollTo(+e.currentTarget.value*$scroll.max/100,true)}
    onkeydown={e=>{
      const i=({ArrowLeft:current-1,ArrowDown:current-1,ArrowRight:current+1,ArrowUp:current+1,Home:0,End:$layout.length-1} as Record<string,number>)[e.key];
      if(i!==undefined){e.preventDefault();jump(i)}
    }}/>
</nav>
<style>
  .tl {
    position:fixed; z-index:84; bottom:max(14px, env(safe-area-inset-bottom));
    left:50%;transform:translateX(-50%);border-radius:14px;
    background:#1b222bf5;box-shadow:0 6px 25px #1019222b,inset 0 0 0 1px #ffffff29;
    padding:3px 10px 10px;color:#edf2f6;
  }
  .track,.quick {display:flex;align-items:center}
  .quick {display:none}
  button {font-size:13px;line-height:1.25;font-weight:500;cursor:pointer;white-space:nowrap;
    padding:0 clamp(9px,1.08vw,18px);height:36px;display:flex;align-items:center;justify-content:center;gap:12px;
    color:#dce2e8;border-radius:9px;transition:background .18s}
  button:hover:not(:disabled),button:focus-visible {background:#ffffff1f;color:white}
  button[aria-current] {color:#ffad90;font-weight:700}
  button:disabled {opacity:.36;cursor:default}
  .menu span{font-variant-numeric:tabular-nums;color:#c0c9d5;font-size:12px}
  svg{width:17px;height:17px;stroke:currentColor;fill:none;stroke-width:1.6;stroke-linecap:round;stroke-linejoin:round}
  input{position:absolute;left:20px;bottom:-2px;width:calc(100% - 40px);height:21px;cursor:ew-resize;
    appearance:none;margin:0;background:linear-gradient(to right,#ff8968 var(--progress),#56606d var(--progress)) center/100% 2px no-repeat}
  input::-webkit-slider-thumb{appearance:none;width:8px;height:8px;border-radius:50%;background:#ff8968}
  input::-moz-range-thumb{width:8px;height:8px;border:0;border-radius:50%;background:#ff8968}
  .compact {top:8px;bottom:auto;z-index:88}
  .compact .quick {display:flex}
  .compact .track.open {bottom:auto;top:calc(100% + 8px)}
  .compact .quick button {padding-inline:10px}
  .compact .track {display:none}
  .compact .track.open {display:grid}
  .track.open {position:absolute;bottom:calc(100% + 8px);left:50%;transform:translateX(-50%);
    width:min(320px,94vw);max-height:65dvh;overflow:auto;overscroll-behavior:contain;
    background:#202832;border-radius:14px;grid-template-columns:1fr 1fr;padding:8px;box-shadow:0 10px 32px #121c283d}
  .track.open button {height:42px;justify-content:flex-start}
  @media(max-width:960px),(pointer:coarse) {
    .tl {top:4px;bottom:auto;z-index:88;padding:0 3px 8px;border-radius:10px}
    .tl .track.open {bottom:auto;top:calc(100% + 8px)}
    .tl .quick button {height:37px;gap:6px;padding-inline:8px}
    .tl .quick .menu {min-width:90px;}
    .tl .quick span {display:none}
    .tl input {bottom:-4px;left:12px;width:calc(100% - 24px)}
    .quick {display:flex}
    .track {display:none}
    .track.open {display:grid}
    button {height:40px;padding-inline:12px}
  }
  @media(max-width:560px) {
    .tl {left:50px;transform:none;}
    .tl .track.open {transform:none;left:-40px}
    .tl .quick button {padding-inline:4px}
    .tl .quick .menu {min-width:68px}
  }
  @media(max-width:359px) {
    .tl .quick button:not(.menu){display:none}
    .tl .quick .menu {min-width:78px}
  }
</style>
