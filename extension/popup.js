'use strict';

VesperTheme.install();
const $ = id => document.getElementById(id);
const status = $('settings-status');
function settingsStatus(message = '') {
  status.textContent = message;
  status.hidden = !message;
}

const pause = $('pause-vesper');
let savingPause = false;
let pauseState = { ready: false, paused: true };
function showPause() {
  pause.checked = pauseState.paused;
  pause.disabled = savingPause || !pauseState.ready;
  $('header-sub').textContent = pauseState.paused ? 'Paused' : 'Active';
}
VesperBrowserPreferences.watchPause(state => { pauseState = state; showPause(); });
pause.onchange = async () => {
  const paused = pause.checked;
  savingPause = pause.disabled = true;
  settingsStatus();
  try {
    await chrome.storage.local.set({ vesperPaused: paused });
    pauseState = await VesperBrowserPreferences.readPause();
    if (!pauseState.ready) settingsStatus('Couldn’t load settings. Reopen this popup.');
  } catch {
    settingsStatus('Couldn’t save this setting.');
  } finally {
    savingPause = false;
    showPause();
  }
};

async function init() {
  const prefs = await chrome.storage.sync.get({ theme: 'system', motion: 'animate', downloadAction: 'download' });
  $('theme').value = prefs.theme;
  $('motion').value = prefs.motion === 'still' ? 'still' : 'animate';
  prefs.downloadAction = VesperBrowserPreferences.downloadAction(prefs.downloadAction);
  $('downloadAction').value = prefs.downloadAction;

  const smartAudio = $('smart-audio');
  let audioEnabled = (await chrome.storage.local.get('vesperSmartAudio')).vesperSmartAudio === true;
  smartAudio.checked = audioEnabled;
  smartAudio.disabled = false;
  smartAudio.onchange = async () => {
    smartAudio.disabled = true;
    settingsStatus();
    try {
      await chrome.storage.local.set({ vesperSmartAudio: smartAudio.checked });
      audioEnabled = smartAudio.checked;
    } catch {
      smartAudio.checked = audioEnabled;
      settingsStatus('Couldn’t save this setting.');
    } finally { smartAudio.disabled = false; }
  };

  async function readHiddenHosts() {
    const { vesperHiddenButterflyHosts: hosts } = await chrome.storage.local.get('vesperHiddenButterflyHosts');
    return new Set(Array.isArray(hosts) ? hosts.filter(host => typeof host === 'string').map(host => host.toLowerCase()).slice(0, 100) : []);
  }

  const [siteTab] = await chrome.tabs.query({ active: true, currentWindow: true }).catch(() => []);
  let butterflyHost = '';
  try {
    const site = new URL(siteTab?.url || '');
    if (site.protocol === 'http:' || site.protocol === 'https:')
      butterflyHost = site.hostname.toLowerCase();
  } catch {}

  const siteButterfly = $('site-butterfly');
  let hiddenHosts = await readHiddenHosts();
  function showSiteButterfly() {
    const full = hiddenHosts.size >= 100 && !hiddenHosts.has(butterflyHost);
    siteButterfly.disabled = !butterflyHost || full;
    siteButterfly.checked = !!butterflyHost && !hiddenHosts.has(butterflyHost);
    $('site-butterfly-host').textContent = butterflyHost;
  }
  showSiteButterfly();

  for (const key of ['theme', 'motion', 'downloadAction']) {
    const control = $(key);
    control.onchange = async () => {
      control.disabled = true;
      settingsStatus();
      try {
        await chrome.storage.sync.set({ [key]: control.value });
        prefs[key] = control.value;
      } catch {
        control.value = prefs[key];
        settingsStatus('Couldn’t save this setting.');
      } finally { control.disabled = false; }
    };
  }

  siteButterfly.onchange = async () => {
    if (!butterflyHost || (hiddenHosts.size >= 100 && !hiddenHosts.has(butterflyHost))) return;
    siteButterfly.disabled = true;
    settingsStatus();
    const hide = !siteButterfly.checked;
    try {
      const current = await readHiddenHosts();
      if (hide && !current.has(butterflyHost) && current.size >= 100) { hiddenHosts = current; return; }
      if (hide) current.add(butterflyHost);
      else current.delete(butterflyHost);
      await chrome.storage.local.set({ vesperHiddenButterflyHosts: [...current] });
      hiddenHosts = current;
    } catch {
      settingsStatus('Couldn’t save this setting.');
    } finally { showSiteButterfly(); }
  };


}
void init().catch(() => settingsStatus('Couldn’t load settings. Reopen this popup.'));
