/* Widget UI. Talks to the native window (C#) through WebView2 messages. */
const $ = (s) => document.querySelector(s);

/* Bridge: request/response messages plus pushed state updates. */
const aq = (() => {
  const pending = new Map();
  const listeners = [];
  let seq = 0;
  window.chrome.webview.addEventListener('message', (e) => {
    const m = e.data;
    if (m && m.reply != null) {
      const done = pending.get(m.reply);
      if (done) { pending.delete(m.reply); done(m.value); }
    } else if (m && m.push === 'state') {
      listeners.forEach((f) => f(m.state));
    }
  });
  const call = (m, ...a) => new Promise((resolve) => {
    const id = ++seq;
    pending.set(id, resolve);
    window.chrome.webview.postMessage({ id, m, a });
  });
  return {
    getState: () => call('get-state'),
    refresh: () => call('refresh'),
    action: (id, act) => call('action', id, act),
    pin: (on) => call('pin', on),
    minimize: () => call('minimize'),
    close: () => call('close'),
    saveConfig: (c) => call('save-config', c),
    reorder: (ids) => call('reorder', ids),
    openFolder: (d) => call('open-folder', d),
    hooks: (op) => call('hooks', op),
    drag: () => window.chrome.webview.postMessage({ m: 'drag' }),
    theme: (light) => window.chrome.webview.postMessage({ m: 'theme', a: [!!light] }),   // the window frame follows the page
    onState: (fn) => listeners.push(fn),
  };
})();

let st = null;
let showSettings = false;

function draw() {
  if (!st) return;
  // config.json has the final say on the theme (not while the settings are open: the choice there is a live preview)
  if (!showSettings && st.cfg && QuotaUI.getTheme().pref !== (st.cfg.theme || 'auto')) QuotaUI.setTheme(st.cfg.theme || 'auto');
  const pinned = !!st.cfg?.alwaysOnTop;
  const closeToTray = st.cfg?.closeToTray !== false;
  $('#upd').textContent = st.loading ? 'updating…' : st.updatedAt ? QuotaUI.ago(st.updatedAt) : '';
  $('#btnRefresh').classList.toggle('spin', !!st.loading);
  $('#btnPin').classList.toggle('on', pinned);
  $('#btnPin').setAttribute('aria-pressed', String(pinned));
  $('#btnPin').title = pinned ? 'Always on top: ON (click to turn off)' : 'Always on top: off (click to turn on)';
  $('#btnClose').title = closeToTray ? 'Hide to tray' : 'Close AI Quota';
  $('#btnClose').setAttribute('aria-label', closeToTray ? 'Hide to tray' : 'Close AI Quota');
  $('#main').classList.toggle('hidden', showSettings);
  $('#settings').classList.toggle('hidden', !showSettings);
  QuotaUI.renderSessions($('#sessions'), showSettings ? [] : st.sessions, {
    onAction: (id, act) => aq.action(id, act),
  });
  if (showSettings) return;
  QuotaUI.render($('#main'), st.accounts, {
    allowHide: true,
    emptyTitle: st.loading ? 'Loading…' : 'No accounts found',
    emptyText: 'Open the settings to add accounts.',
    onReorder: (ids) => aq.reorder(ids),
    onAction: async (id, act, btn) => {
      btn.disabled = true;
      await aq.action(id, act);
      btn.disabled = false;
    },
  });
}

const esc = (s) => String(s ?? '').replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));



function drawSettings() {
  const c = structuredClone(st.cfg);
  const el = $('#settings');
  const profRow = (p, i) => `
    <div class="qa-prof" data-i="${i}">
      <div class="qa-field"><label>Name</label><input class="qa-input" data-k="name" value="${esc(p.name)}"></div>
      <div class="qa-field"><label>Claude Code folder for this account</label><input class="qa-input" data-k="dir" value="${esc(p.dir)}"></div>
      <div class="qa-actions">
        <button class="qa-btn" data-do="folder">Open folder</button>
        <button class="qa-btn" data-do="login">Sign in (login)</button>
        <button class="qa-btn ghost" data-do="remove">Remove</button>
      </div>
    </div>`;

  const collectAll = () => {
    el.querySelectorAll('.qa-prof').forEach((row) => {
      const p = c.claudeProfiles[+row.dataset.i];
      if (!p) return;
      row.querySelectorAll('[data-k]').forEach((inp) => (p[inp.dataset.k] = inp.value.trim()));
    });
    c.codex.enabled = $('#codexOn').checked;
    c.antigravity.enabled = $('#agyOn').checked;
    c.refreshMinutes = Math.max(1, +$('#every').value || 5);
    c.notify = $('#notify').checked;
    c.notifySessions = $('#notifySessions').checked;
    c.closeToTray = $('#closeToTray').checked;
    c.startWithWindows = $('#startup').checked;
    c.theme = $('#theme').value;
  };

  const renderForm = () => {
    el.innerHTML = `
      <h3>Claude accounts</h3>
      <div class="qa-note">Each account has its own folder. Log in once per folder, then switch accounts with one click.</div>
      <div id="profs">${c.claudeProfiles.map(profRow).join('')}</div>
      <button class="qa-btn" id="addProf">+ Add Claude account</button>

      <h3>ChatGPT · Codex</h3>
      <label class="qa-check"><input type="checkbox" id="codexOn" ${c.codex.enabled ? 'checked' : ''}> Show (needs the Codex CLI signed in with ChatGPT)</label>

      <h3>Antigravity</h3>
      <label class="qa-check"><input type="checkbox" id="agyOn" ${c.antigravity.enabled ? 'checked' : ''}> Show (reads from the Antigravity CLI / IDE; only shown while installed)</label>

      <h3>Sessions</h3>
      <label class="qa-check"><input type="checkbox" id="notifySessions" ${c.notifySessions !== false ? 'checked' : ''}> Alert me when a session needs me or finishes a long task</label>
      <div class="qa-note">Claude Code reports to this app through async hooks added to each account's settings.json (your other settings stay untouched). Restart running Claude sessions after installing.</div>
      <div id="hookState" class="qa-note">Checking…</div>
      <div class="qa-actions">
        <button class="qa-btn" id="hookOn">Install hooks</button>
        <button class="qa-btn ghost" id="hookOff">Remove hooks</button>
      </div>

      <h3>Appearance</h3>
      <div class="qa-field"><label for="theme">Theme</label>
        <select class="qa-input" id="theme">${[['auto', 'Automatic (follow Windows)'], ['light', 'Light'], ['dark', 'Dark']].map(([v, t]) => `<option value="${v}" ${(c.theme || 'auto') === v ? 'selected' : ''}>${t}</option>`).join('')}</select></div>

      <h3>General</h3>
      <div class="qa-field"><label>Refresh every (minutes)</label><input class="qa-input" id="every" type="number" min="1" value="${c.refreshMinutes}"></div>
      <label class="qa-check"><input type="checkbox" id="notify" ${c.notify ? 'checked' : ''}> Notify before weekly tokens are lost</label>
      <label class="qa-check"><input type="checkbox" id="closeToTray" ${c.closeToTray !== false ? 'checked' : ''}> Close button hides to tray (use tray menu to exit)</label>
      <label class="qa-check"><input type="checkbox" id="startup" ${c.startWithWindows ? 'checked' : ''}> Start with Windows</label>

      <div class="foot">
        <button class="qa-btn" id="cancel">Cancel</button>
        <button class="qa-btn primary" style="--c:var(--antigravity)" id="save">Save</button>
      </div>`;

    el.querySelectorAll('.qa-prof [data-do]').forEach((b) =>
      b.addEventListener('click', async () => {
        collectAll();
        const i = +b.closest('.qa-prof').dataset.i;
        const p = c.claudeProfiles[i];
        if (b.dataset.do === 'folder') aq.openFolder(p.dir);
        if (b.dataset.do === 'remove') { c.claudeProfiles.splice(i, 1); renderForm(); }
        if (b.dataset.do === 'login') { st.cfg = await aq.saveConfig(c); aq.action(p.id, 'login'); }
      })
    );
    $('#addProf').onclick = () => {
      collectAll();
      const n = c.claudeProfiles.length + 1;
      c.claudeProfiles.push({ id: `claude-${Date.now()}`, name: `Claude — Account ${n}`, dir: `%USERPROFILE%\\.claude-account${n}` });
      renderForm();
    };
    const showHooks = (r) => {
      const hs = $('#hookState');
      if (!hs) return;
      hs.innerHTML = (r?.profiles || []).map((p) =>
        `${esc(p.name)}: ` + (p.problem ? `⚠ ${esc(p.problem)}` : p.installed ? '✓ hooks installed' : p.exists ? 'not installed' : 'folder not created yet')).join('<br>') || 'No accounts.';
    };
    aq.hooks('status').then(showHooks);
    $('#hookOn').onclick = async () => { collectAll(); st.cfg = await aq.saveConfig(c); showHooks(await aq.hooks('install')); };
    $('#hookOff').onclick = async () => showHooks(await aq.hooks('remove'));
    $('#theme').onchange = (e) => { c.theme = e.target.value; QuotaUI.setTheme(c.theme); };   // live preview, kept on Save
    $('#cancel').onclick = () => { QuotaUI.setTheme(st.cfg?.theme || 'auto'); showSettings = false; draw(); };
    $('#save').onclick = async () => {
      collectAll();
      st.cfg = await aq.saveConfig(c);
      showSettings = false;
      draw();
    };
  };

  renderForm();
}

/* Title bar: drag the window by the empty part (buttons stay clickable). */
$('#titlebar').addEventListener('mousedown', (e) => {
  if (e.button === 0 && !e.target.closest('button')) aq.drag();
});
$('#btnRefresh').onclick = () => aq.refresh();
$('#btnPin').onclick = () => aq.pin(!st?.cfg?.alwaysOnTop);
$('#btnMin').onclick = () => aq.minimize();
$('#btnClose').onclick = () => aq.close();
$('#btnSettings').onclick = () => { showSettings = !showSettings; if (showSettings) drawSettings(); draw(); };

QuotaUI.onTheme((resolved) => aq.theme(resolved === 'light'));
aq.theme(QuotaUI.getTheme().resolved === 'light');
aq.onState((s) => { st = s; draw(); });
aq.getState().then((s) => { st = s; draw(); });
