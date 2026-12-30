<script lang="ts">
import { onMount } from 'svelte';
import DemoApp from './DemoApp.svelte';
import type { Lang } from './strings';

let { lang: initialLang = 'zh', theme: initialTheme = 'light' }: { lang?: Lang; theme?: 'light' | 'dark' } = $props();

// svelte-ignore state_referenced_locally
let lang = $state<Lang>(initialLang);
// svelte-ignore state_referenced_locally
let theme = $state<'light' | 'dark'>(initialTheme);

onMount(() => {
  const q = new URLSearchParams(location.search);
  const l = q.get('lang');
  const th = q.get('theme');
  if (l === 'en' || l === 'zh') lang = l;
  if (th === 'dark' || th === 'light') theme = th;
});

const backHref = $derived(lang === 'en' ? '/en/#try' : '/#try');
const downloadHref = $derived(lang === 'en' ? '/en/#finale' : '/#finale');
</script>

<DemoApp {lang} {theme} standalone={true} {backHref} {downloadHref} />
