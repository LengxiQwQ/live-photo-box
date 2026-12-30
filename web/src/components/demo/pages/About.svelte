<script lang="ts">
import { asset } from '../data';
import type { IconName } from '../icons';
import { useDemo } from '../state.svelte';
import Icon from '../ui/Icon.svelte';

const demo = useDemo();
const t = demo.t;
const REPO = 'https://github.com/LengxiQwQ/live-photo-box';
const STORE = 'https://apps.microsoft.com/detail/9N3D1QNRTVCH';

const links: Array<{ icon: IconName; key: string; href?: string; action?: () => void }> = [
  { icon: 'github', key: 'AboutPage_GitHubButton', href: REPO },
  { icon: 'storeMicrosoft', key: 'AboutPage_StoreButton', href: STORE },
  {
    icon: 'arrowSync',
    key: 'AboutPage_CheckUpdateButton',
    action: async () => {
      if (demo.progress) return;
      await demo.runProgress(t('AboutPage_CheckUpdateButton'), 650);
      demo.toast(t('Demo_LatestVersion'), { kind: 'success' });
    },
  },
  { icon: 'history', key: 'AboutPage_ChangelogButton', href: `${REPO}/releases` },
  { icon: 'bug', key: 'AboutPage_IssueButton', href: `${REPO}/issues` },
  { icon: 'star', key: 'AboutPage_RateButton', href: STORE },
];
const feats: Array<{ icon: IconName; title: string; desc: string }> = [
  { icon: 'edit', title: 'AboutPage_FeatureEditTitle', desc: 'AboutPage_FeatureEditDesc' },
  { icon: 'arrowShuffle', title: 'AboutPage_FeatureMergeTitle', desc: 'AboutPage_FeatureMergeDesc' },
  { icon: 'cut', title: 'AboutPage_FeatureSplitTitle', desc: 'AboutPage_FeatureSplitDesc' },
  { icon: 'wrench', title: 'AboutPage_FeatureRepairTitle', desc: 'AboutPage_FeatureRepairDesc' },
];
</script>

<div class="about">
  <div class="inner">
    <section class="top card">
      <img class="logo" src={asset('/app/icon.png')} alt="" width="132" height="132" />
      <div class="tx">
        <h1>{t('AboutPage_Title')}</h1>
        <div class="ver">{t('AboutPage_Version_Format', '3.0.0')}</div>
        <p>{t('AboutPage_Description')}</p>
        <div class="links">
          {#each links as l (l.key)}
            {#if l.href}
              <a class="btn sm" href={l.href} target="_blank" rel="noopener"><Icon name={l.icon} size={15} />{t(l.key)}</a>
            {:else}
              <button type="button" class="btn sm" onclick={l.action}><Icon name={l.icon} size={15} />{t(l.key)}</button>
            {/if}
          {/each}
        </div>
      </div>
    </section>

    <h2><Icon name="grid" size={18} />{t('AboutPage_FeaturesTitle')}</h2>
    <div class="feats">
      {#each feats as f (f.title)}
        <div class="feat card">
          <Icon name={f.icon} size={24} />
          <div>
            <div class="ft">{t(f.title)}</div>
            <div class="fd">{t(f.desc)}</div>
          </div>
        </div>
      {/each}
    </div>

    <h2><Icon name="info" size={18} />{t('AboutPage_DeveloperTitle')}</h2>
    <section class="dev card">
      <div>
        <div class="ft">{t('AboutPage_DeveloperName')}</div>
        <div class="fd">{t('AboutPage_DeveloperBio')}</div>
      </div>
      <a class="btn sm" href="https://github.com/LengxiQwQ" target="_blank" rel="noopener"><Icon name="github" size={15} />{t('AboutPage_DeveloperGitHub')}</a>
    </section>

    <h2><Icon name="shield" size={18} />{t('AboutPage_LicenseTitle')}</h2>
    <section class="dev card">
      <div>
        <div class="ft">{t('AboutPage_LicenseValue')}</div>
        <div class="fd">{t('AboutPage_LicenseDesc')}</div>
      </div>
    </section>
  </div>
</div>

<style>
  .about {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
  }
  .inner {
    display: flex;
    flex-direction: column;
    gap: 10px;
    padding: 14px 20px 28px 16px;
    max-width: 1100px;
  }
  .top {
    display: flex;
    gap: 36px;
    align-items: center;
    padding: 28px 36px;
  }
  .logo {
    width: 132px;
    height: 132px;
    flex: none;
  }
  .tx {
    min-width: 0;
  }
  h1 {
    margin: 0;
    font-size: 22px;
    font-weight: 700;
  }
  .ver {
    margin-top: 6px;
    font-size: 12.5px;
    color: var(--text-2);
  }
  p {
    margin: 10px 0 14px;
    font-size: 14px;
    line-height: 1.75;
  }
  .links {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }
  .links a {
    text-decoration: none;
  }
  h2 {
    display: flex;
    align-items: center;
    gap: 8px;
    margin: 12px 0 2px;
    font-size: 15px;
    font-weight: 700;
  }
  .feats {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: 10px;
  }
  .feat {
    display: flex;
    gap: 16px;
    align-items: center;
    padding: 20px 18px;
  }
  .ft {
    font-weight: 700;
    font-size: 13.5px;
  }
  .fd {
    margin-top: 3px;
    font-size: 12.5px;
    color: var(--text-2);
    line-height: 1.55;
  }
  .dev {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 16px;
    padding: 18px 20px;
  }
  .dev a {
    text-decoration: none;
  }
</style>
