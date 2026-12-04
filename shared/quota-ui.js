/* AI Quota — shared rendering (Windows app + Chrome extension).
 *
 * Data model of one account:
 * {
 *   id, provider: 'claude' | 'codex' | 'antigravity', name, detail, plan, source: 'PC' | 'Web',
 *   active: bool, hidden: bool, updatedAt: ms, error: string|null, tip: string|null,
 *   windows: [{ key, label, usedPct: 0-100, resetsAt: ms|null, weekly: bool }],
 *   actions: [{ id, label, primary? }]
 * }
 */
(function (global) {
  /* Company logos as inline SVG (white symbol on the coloured tile).
   * NOTE: these are simplified drawings of the symbols, not the official files. For the official ones,
   * replace the SVGs below with the files from each company's brand guidelines. */
  const svg = (inner) => `<svg viewBox="0 0 24 24" width="16" height="16" aria-hidden="true" focusable="false">${inner}</svg>`;
  const LOGOS = {
    // Claude: a spark with rays of different lengths.
    claude: () => {
      const rays = Array.from({ length: 12 }, (_, i) => {
        const a = (i * 30 - 90) * Math.PI / 180, len = i % 2 ? 6.4 : 9.6;
        const f = (r) => [(12 + Math.cos(a) * r).toFixed(2), (12 + Math.sin(a) * r).toFixed(2)];
        const [x1, y1] = f(2.4), [x2, y2] = f(len);
        return `<line x1="${x1}" y1="${y1}" x2="${x2}" y2="${y2}"/>`;
      }).join('');
      return svg(`<g stroke="currentColor" stroke-width="2.3" stroke-linecap="round">${rays}</g>`);
    },
    // OpenAI / ChatGPT: a rosette of six interlaced ellipses.
    codex: () => svg(`<g fill="none" stroke="currentColor" stroke-width="1.5">${[0, 60, 120, 180, 240, 300].map((r) => `<ellipse cx="12" cy="6.6" rx="3.3" ry="5.6" transform="rotate(${r} 12 12)"/>`).join('')}</g>`),
    // Antigravity: an "A" shaped like a peak.
    antigravity: () => svg('<path fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round" d="M3.5 19.5 12 4l8.5 15.5M8.2 14.6h7.6"/>'),
  };

  const PROVIDERS = {
    claude: { label: 'Claude', color: 'var(--claude)', logo: LOGOS.claude() },
    codex: { label: 'ChatGPT · Codex', color: 'var(--codex)', logo: LOGOS.codex() },
    antigravity: { label: 'Antigravity', color: 'var(--antigravity)', logo: LOGOS.antigravity() },
  };

  const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

  function fmtDur(ms) {
    if (ms == null) return '';
    if (ms <= 0) return 'now';
    const m = Math.round(ms / 60000);
    const d = Math.floor(m / 1440), h = Math.floor((m % 1440) / 60), mm = m % 60;
    if (d) return `${d}d ${h}h`;
    if (h) return `${h}h ${mm}m`;
    return `${mm}m`;
  }

  const dayFmt = new Intl.DateTimeFormat('en-GB', { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
  const timeFmt = new Intl.DateTimeFormat('en-GB', { hour: '2-digit', minute: '2-digit' });
  function fmtWhen(ts) {
    if (!ts) return '';
    const d = new Date(ts);
    const same = new Date().toDateString() === d.toDateString();
    return same ? `today ${timeFmt.format(d)}` : dayFmt.format(d);
  }
  function ago(ts) {
    if (!ts) return '';
    const s = Math.round((Date.now() - ts) / 1000);
    if (s < 60) return 'just now';
    if (s < 3600) return `${Math.round(s / 60)}m ago`;
    return `${Math.round(s / 3600)}h ago`;
  }

  /* The UI shows how much you have USED. "left" is kept for the calculations (notifications, recommendation). */
  const used = (w) => Math.max(0, Math.min(100, w.usedPct ?? 0));
  const left = (w) => 100 - used(w);
  /* Green = low use, amber = 50–80%, red = above 80%. */
  const barColor = (u) => (u < 50 ? 'var(--ok)' : u < 80 ? 'var(--warn)' : 'var(--bad)');

  /* A window past its reset time counts as refilled. */
  function normalize(w) {
    if (w.resetsAt && w.resetsAt < Date.now()) return { ...w, usedPct: 0, resetsAt: null, refilled: true };
    return w;
  }

  /* "Don't waste your tokens" rule: a weekly limit resetting within 6 hours (<75% used) or 3 hours (<85% used).
   * (The Windows app has the same numbers in Models.cs, Logic.) */
  const WASTE_6H_MS = 6 * 3600e3;
  const WASTE_6H_BELOW_USED = 75;
  const WASTE_3H_MS = 3 * 3600e3;
  const WASTE_3H_BELOW_USED = 85;
  function isWasting(w, ms) {
    if (!w.weekly || ms == null || ms <= 0) return false;
    const u = used(w);
    return (ms < WASTE_3H_MS && u < WASTE_3H_BELOW_USED) || (ms < WASTE_6H_MS && u < WASTE_6H_BELOW_USED);
  }
  function wasteStage(ms) {
    if (ms < 3600e3) return 'last-hour';
    if (ms < WASTE_3H_MS) return '3h';
    return '6h';
  }

  function wasteAlerts(accounts) {
    const out = [];
    const now = Date.now();
    for (const a of accounts) {
      if (a.hidden || a.error) continue;
      for (const w0 of a.windows || []) {
        const w = normalize(w0);
        if (!w.weekly || !w.resetsAt) continue;
        const ms = w.resetsAt - now;
        const l = left(w);
        if (isWasting(w, ms)) out.push({ acc: a, w, l, ms });
      }
    }
    return out.sort((x, y) => x.ms - y.ms);
  }

  function mainWindows(a) {
    const norm = (a.windows || []).map(normalize);
    const main = norm.filter((w) => !w.key || !w.key.startsWith('seven_day_'));
    return main.length ? main : norm;
  }

  function soonestWeeklyReset(wins) {
    let best = Infinity;
    for (const w of wins) if (w.weekly && w.resetsAt && w.resetsAt < best) best = w.resetsAt;
    return best;
  }

  /* Recommendation: prioritize burning soon-to-expire weekly quota when short-term headroom exists, else most headroom. */
  function recommendBest(accounts) {
    const valid = (accounts || []).filter((a) => !a.hidden && !a.error && a.windows?.length);
    if (!valid.length) return null;
    const claudes = valid.filter((a) => a.provider === 'claude');
    const claudeOnly = claudes.length > 1;
    const pool = claudeOnly ? claudes : valid;

    const now = Date.now();
    let urgent = null;
    let normal = null;

    for (const a of pool) {
      const wins = mainWindows(a);
      const score = Math.min(...wins.map(left));
      const soonest = soonestWeeklyReset(wins);

      const shortOk = wins.filter((w) => !w.weekly).every((w) => left(w) >= 15);
      if (shortOk) {
        let urgentWin = null;
        let urgentMs = Infinity;
        for (const w of wins) {
          if (!w.weekly || !w.resetsAt) continue;
          const ms = w.resetsAt - now;
          if (isWasting(w, ms) && ms < urgentMs) { urgentMs = ms; urgentWin = w; }
        }
        if (urgentWin) {
          const cand = {
            acc: a, score, used: 100 - score,
            urgent: true, urgentMs, urgentLeft: left(urgentWin), claudeOnly,
          };
          if (!urgent || cand.urgentMs < urgent.urgentMs || (cand.urgentMs === urgent.urgentMs && cand.score > urgent.score)) {
            urgent = cand;
          }
        }
      }

      const normCand = { acc: a, score, used: 100 - score, urgent: false, claudeOnly, soonest };
      if (!normal || normCand.score > normal.score || (Math.abs(normCand.score - normal.score) < 0.01 && normCand.soonest < normal.soonest)) {
        normal = normCand;
      }
    }
    return urgent || normal;
  }
  const recommend = recommendBest;

  function renderWindow(w0) {
    const w = normalize(w0);
    const u = Math.round(used(w));
    const ms = w.resetsAt ? w.resetsAt - Date.now() : null;
    const soon = isWasting(w, ms);
    const resetTxt = w.refilled
      ? 'Refilled — updating…'
      : ms != null
        ? `Resets in <span class="${soon ? 'soon' : ''}">${fmtDur(ms)}</span>`
        : 'Not started yet';
    return `
      <div class="qa-win">
        <div class="row">
          <span class="lbl">${esc(w.label)}</span>
          <span class="pct"><b>${u}<small>%</small></b>used</span>
        </div>
        <div class="qa-bar" role="progressbar" aria-valuemin="0" aria-valuemax="100" aria-valuenow="${u}" aria-label="${esc(w.label)}: ${u}% used"><i style="width:${u}%; --bc:${barColor(u)}"></i></div>
        <div class="reset"><span>${resetTxt}</span><span>${w.resetsAt && !w.refilled ? esc(fmtWhen(w.resetsAt)) : ''}</span></div>
      </div>`;
  }

  function renderCard(a, opts) {
    const p = PROVIDERS[a.provider] || PROVIDERS.claude;
    // Chips (active, plan, source, updated) go on their own line so the name
    // and email get the full width and don't wrap onto two lines.
    const chips = [
      a.active ? '<span class="qa-badge">Active</span>' : '',
      a.plan ? `<span class="qa-src">${esc(a.plan)}</span>` : '',
      a.source ? `<span class="qa-src">${esc(a.source)}</span>` : '',
      a.updatedAt ? `<span class="qa-upd">updated ${esc(ago(a.updatedAt))}</span>` : '',
    ].filter(Boolean).join('');
    // Free resets (OpenAI: reset credits) and bonus-reset detection (Claude).
    const rc = a.resetCredits;
    const usageAct = (a.actions || []).find((x) => /codex/.test(x.id));
    const giftHtml = [
      // Click to open details (<details>, no JS). The open/closed state is kept across refreshes.
      rc && rc.available > 0
        ? `<details class="qa-gift-d" data-gid="${esc(a.id)}" ${openGifts.has(a.id) ? 'open' : ''}>
            <summary class="qa-gift ${rc.applicable > 0 ? 'ready' : ''}"><span class="ic">🎁</span><span><b>${rc.available}</b> ${rc.available === 1 ? 'free reset available' : 'free resets available'}${rc.applicable > 0 ? ` · <b>${rc.applicable}</b> can be applied now` : ''}</span><span class="chev">›</span></summary>
            <div class="qa-gift-more">
              <div><span>Available</span><b>${rc.available}</b></div>
              <div><span>Applicable now</span><b>${rc.applicable}</b></div>
              ${rc.since ? `<div><span>First seen</span><b>${esc(fmtWhen(rc.since))}</b></div>` : ''}
              <p>${rc.applicable > 0 ? 'You can apply a reset now from the usage page.' : 'They apply once the limit is full.'} <b>Expiry date:</b> OpenAI does not include it in the data this widget reads; check it on the usage page.</p>
              ${usageAct ? `<button class="qa-btn" data-acc="${esc(a.id)}" data-act="${esc(usageAct.id)}">Open usage page</button>` : ''}
            </div>
          </details>`
        : '',
      a.resetNotice ? `<div class="qa-gift ready"><span class="ic">🎁</span><span>${esc(a.resetNotice)}</span></div>` : '',
    ].join('');
    const actions = (a.actions || [])
      .map((x) => `<button class="qa-btn ${x.primary ? 'primary' : ''}" data-acc="${esc(a.id)}" data-act="${esc(x.id)}">${esc(x.label)}</button>`)
      .join('');
    const hideBtn = opts.allowHide
      ? `<button class="qa-btn ghost" data-acc="${esc(a.id)}" data-act="${a.hidden ? 'unhide' : 'hide'}" title="${a.hidden ? 'Show card' : 'Hide card'}" style="margin-left:auto">${a.hidden ? 'Show' : '✕'}</button>`
      : '';
    const reorderable = !!(opts.onReorder && !a.hidden);
    const gripHtml = reorderable
      ? `<span class="qa-grip" title="Drag to reorder" aria-hidden="true"><svg viewBox="0 0 24 24" width="14" height="14" fill="currentColor"><circle cx="9" cy="6" r="1.5"/><circle cx="15" cy="6" r="1.5"/><circle cx="9" cy="12" r="1.5"/><circle cx="15" cy="12" r="1.5"/><circle cx="9" cy="18" r="1.5"/><circle cx="15" cy="18" r="1.5"/></svg></span>`
      : '';
    return `
      <div class="qa-card ${a.active ? 'active' : ''} ${a.hidden ? 'hiddenacc' : ''} ${reorderable ? 'reorderable' : ''}" data-card-id="${esc(a.id)}" style="--c:${p.color}">
        <div class="qa-head">
          <div class="qa-logo">${p.logo}</div>
          <div class="qa-title">
            <div class="qa-name">${esc(a.name || p.label)}</div>
            ${a.detail ? `<div class="qa-sub">${esc(a.detail)}</div>` : ''}
            ${chips ? `<div class="qa-chips">${chips}</div>` : ''}
          </div>
          ${gripHtml}
        </div>
        ${a.hidden ? '' : giftHtml}
        ${a.hidden ? '' : `<div class="qa-wins">${(a.windows || []).map(renderWindow).join('')}</div>`}
        ${a.error ? `<div class="qa-err">${esc(a.error)}</div>` : ''}
        ${a.tip ? `<div class="qa-tip">${esc(a.tip)}</div>` : ''}
        ${actions || hideBtn ? `<div class="qa-actions">${actions}${hideBtn}</div>` : ''}
      </div>`;
  }

  /* Which "free resets" panels and hidden-accounts drawer are open (kept across refreshes). */
  const openGifts = new Set();
  const openHidden = new WeakSet();
  const sessOpenState = new WeakMap();

  /* Remember which "free resets" panels are open (one listener per container, never duplicated).
   * The cursor-following light spot was removed: it repainted cards on every mouse move. */
  function trackLight(container) {
    if (container.__qaLight) return;
    container.__qaLight = true;
    // The "toggle" event does not bubble, so we catch it in the capture phase.
    container.addEventListener('toggle', (e) => {
      const id = e.target?.dataset?.gid;
      if (id) e.target.open ? openGifts.add(id) : openGifts.delete(id);
    }, true);
  }

  function renderHiddenSection(hidden, isOpen) {
    const label = `${hidden.length} hidden ${hidden.length === 1 ? 'account' : 'accounts'}`;
    const rows = isOpen
      ? `<div class="qa-hidden-list">${hidden
          .map(
            (a) => `<div class="qa-hidden-row"><span class="nm">${esc(a.name || (PROVIDERS[a.provider] || {}).label || a.id)}</span><button class="qa-btn ghost" data-acc="${esc(a.id)}" data-act="unhide">Show</button></div>`
          )
          .join('')}</div>`
      : '';
    return `
      <div class="qa-hidden-wrap">
        <button class="qa-hidden-toggle ${isOpen ? 'open' : ''}" data-hidden-toggle="1" aria-expanded="${isOpen}">
          <span>${label}</span><span class="chev">›</span>
        </button>
        ${rows}
      </div>`;
  }

  function applyOrder(accounts, ids) {
    if (!ids?.length || !accounts?.length) return accounts || [];
    const rank = new Map();
    ids.forEach((id, i) => { if (id && !rank.has(id)) rank.set(id, i); });
    return accounts
      .map((a, i) => ({ a, r: rank.has(a.id) ? rank.get(a.id) : ids.length + i }))
      .sort((x, y) => x.r - y.r)
      .map((x) => x.a);
  }

  /* Smooth pointer-based drag-and-drop with FLIP sibling animations. */
  function enableReorder(container) {
    if (container.__qaDragBound) return;
    container.__qaDragBound = true;

    container.addEventListener('pointerdown', (e) => {
      if (e.button !== 0 || !container.__qaOnReorder || container.__qaDragging) return;
      const head = e.target.closest('.qa-head');
      const card = head?.closest('.qa-card.reorderable[data-card-id]');
      if (!card || e.target.closest('button, a, input, summary, details, [data-act]')) return;
      const list = card.closest('.qa-list');
      if (!list) return;
      const allCards = [...list.querySelectorAll('.qa-card.reorderable[data-card-id]')];
      if (allCards.length < 2) return;

      const pointerId = e.pointerId;
      const startY = e.clientY;
      let lastY = e.clientY;
      let started = false;
      let startRect = null;
      let placeholder = null;
      let scrollEl = null;
      let initialIds = null;
      let rafScroll = 0;

      const clearSiblingTransforms = () => {
        list.querySelectorAll('.qa-card.reorderable[data-card-id]').forEach((el) => {
          if (el !== card) { el.style.transition = ''; el.style.transform = ''; }
        });
      };

      const updatePosition = (clientY) => {
        const dy = clientY - startY;
        card.style.transform = `translate3d(0, ${dy}px, 0) scale(1.02)`;
        const midY = startRect.top + dy + startRect.height / 2;
        const siblings = [...list.querySelectorAll('.qa-card.reorderable[data-card-id]')].filter((el) => el !== card);
        if (!siblings.length) return;

        let insertBeforeEl = null;
        for (const sib of siblings) {
          const r = sib.getBoundingClientRect();
          if (midY < r.top + r.height / 2) { insertBeforeEl = sib; break; }
        }
        const lastSib = siblings[siblings.length - 1];
        const alreadyAtTarget = insertBeforeEl
          ? placeholder.nextElementSibling === insertBeforeEl
          : lastSib.nextElementSibling === placeholder;
        if (alreadyAtTarget) return;

        // FLIP: snapshot visual positions before DOM move, clear inline transforms, measure new positions, animate delta.
        const oldTop = new Map(siblings.map((el) => [el, el.getBoundingClientRect().top]));
        for (const el of siblings) { el.style.transition = 'none'; el.style.transform = ''; }
        if (insertBeforeEl) list.insertBefore(placeholder, insertBeforeEl);
        else lastSib.after(placeholder);

        const moved = [];
        for (const el of siblings) {
          const delta = oldTop.get(el) - el.getBoundingClientRect().top;
          if (Math.abs(delta) > 0.5) {
            el.style.transform = `translate3d(0, ${delta}px, 0)`;
            moved.push(el);
          } else {
            el.style.transition = '';
          }
        }
        if (moved.length) {
          void list.offsetHeight;
          for (const el of moved) {
            el.style.transition = 'transform 190ms cubic-bezier(0.2, 0.9, 0.2, 1)';
            el.style.transform = 'translate3d(0, 0, 0)';
          }
        }
      };

      const stepAutoScroll = () => {
        rafScroll = 0;
        if (!started || !scrollEl || scrollEl.scrollHeight <= scrollEl.clientHeight) return;
        const sr = scrollEl === document.scrollingElement
          ? { top: 0, bottom: window.innerHeight }
          : scrollEl.getBoundingClientRect();
        const edge = 36;
        let step = 0;
        if (lastY < sr.top + edge) step = -Math.ceil(((sr.top + edge - lastY) / edge) * 7);
        else if (lastY > sr.bottom - edge) step = Math.ceil(((lastY - (sr.bottom - edge)) / edge) * 7);
        if (step !== 0) {
          const prev = scrollEl.scrollTop;
          scrollEl.scrollTop += step;
          if (scrollEl.scrollTop !== prev) updatePosition(lastY);
          rafScroll = requestAnimationFrame(stepAutoScroll);
        }
      };

      const startDrag = () => {
        started = true;
        container.__qaDragging = true;
        initialIds = allCards.map((el) => el.dataset.cardId);
        startRect = card.getBoundingClientRect();
        scrollEl = container.closest('.scroll') || document.scrollingElement;

        try { window.getSelection()?.removeAllRanges(); } catch { }
        document.body.classList.add('qa-dragging');

        placeholder = document.createElement('div');
        placeholder.className = 'qa-placeholder';
        placeholder.style.height = `${startRect.height}px`;
        card.parentNode.insertBefore(placeholder, card.nextSibling);

        card.classList.add('qa-dragging-card');
        card.style.position = 'fixed';
        card.style.left = `${startRect.left}px`;
        card.style.top = `${startRect.top}px`;
        card.style.width = `${startRect.width}px`;
        card.style.margin = '0';
        card.style.zIndex = '100';
        card.style.transition = 'none';
        card.style.transform = 'translate3d(0, 0, 0) scale(1.02)';
      };

      const onMove = (ev) => {
        if (ev.pointerId !== pointerId) return;
        lastY = ev.clientY;
        if (!started) {
          if (Math.abs(ev.clientY - startY) < 4) return;
          startDrag();
        }
        ev.preventDefault();
        updatePosition(ev.clientY);
        if (!rafScroll) rafScroll = requestAnimationFrame(stepAutoScroll);
      };

      const onEnd = (ev) => {
        if (ev.pointerId !== pointerId) return;
        window.removeEventListener('pointermove', onMove);
        window.removeEventListener('pointerup', onEnd);
        window.removeEventListener('pointercancel', onEnd);
        if (rafScroll) { cancelAnimationFrame(rafScroll); rafScroll = 0; }
        if (!started) return;

        let settled = false;
        const settle = () => {
          if (settled) return;
          settled = true;
          card.removeEventListener('transitionend', onSettleEnd);
          card.classList.remove('qa-dragging-card');
          card.style.position = '';
          card.style.left = '';
          card.style.top = '';
          card.style.width = '';
          card.style.margin = '';
          card.style.zIndex = '';
          card.style.transition = '';
          card.style.transform = '';
          clearSiblingTransforms();
          if (placeholder.parentNode) placeholder.parentNode.replaceChild(card, placeholder);
          document.body.classList.remove('qa-dragging');
          container.__qaDragging = false;

          const ids = [...list.querySelectorAll('.qa-card.reorderable[data-card-id]')].map((el) => el.dataset.cardId);
          const changed = ids.length === initialIds.length && ids.some((id, i) => id !== initialIds[i]);
          const pending = container.__qaPendingRender;
          container.__qaPendingRender = null;
          if (pending) {
            const ordered = changed ? applyOrder(pending.accounts, ids) : pending.accounts;
            render(container, ordered, pending.opts);
          }
          if (changed) container.__qaOnReorder?.(ids);
        };
        const onSettleEnd = (te) => { if (te.target === card && te.propertyName === 'transform') settle(); };

        const phRect = placeholder.getBoundingClientRect();
        card.addEventListener('transitionend', onSettleEnd);
        card.style.transition = 'transform 180ms cubic-bezier(0.2, 0.9, 0.2, 1), box-shadow 180ms ease';
        card.style.transform = `translate3d(0, ${phRect.top - startRect.top}px, 0) scale(1)`;
        setTimeout(settle, 210);
      };

      window.addEventListener('pointermove', onMove, { passive: false });
      window.addEventListener('pointerup', onEnd);
      window.addEventListener('pointercancel', onEnd);
    });
  }

  function render(container, accounts, opts = {}) {
    accounts = accounts || [];
    container.__qaOnReorder = opts.onReorder || null;
    if (container.__qaDragging) {
      container.__qaPendingRender = { accounts, opts };
      return;
    }
    const visible = accounts.filter((a) => !a.hidden);
    const hidden = opts.allowHide ? accounts.filter((a) => a.hidden) : [];
    if (!visible.length && !hidden.length) {
      container.innerHTML = `<div class="qa-empty"><b>${esc(opts.emptyTitle || 'No accounts found')}</b>${esc(opts.emptyText || '')}</div>`;
      return;
    }
    const best = recommendBest(accounts);
    const heroK = best?.claudeOnly ? 'Best Claude account now' : 'Use now';
    const heroSub = best
      ? best.urgent
        ? `Weekly resets in ${fmtDur(best.urgentMs)} — burn before reset (${Math.round(best.urgentLeft)}% left)`
        : `Used ${Math.round(best.used)}% on its busiest limit`
      : '';
    const alerts = wasteAlerts(accounts);
    const hero = best
      ? `<div class="qa-hero ${best.urgent ? 'urgent' : ''}" style="--hc:${(PROVIDERS[best.acc.provider] || {}).color}">
           <div class="k">${heroK}</div>
           <div class="v"><span class="pill"></span>${esc(best.acc.name)}</div>
           <div class="s">${esc(heroSub)}</div>
         </div>`
      : '';
    const alertHtml = alerts.length
      ? `<div class="qa-alerts">${alerts
          .map(
            (x) => `<div class="qa-alert"><span class="ic">⚡</span><div><b>${esc(x.acc.name)}</b>: you've used only <b>${Math.round(100 - x.l)}%</b> of the weekly limit and the rest is <b>lost in ${fmtDur(x.ms)}</b>. Use it!</div></div>`
          )
          .join('')}</div>`
      : '';
    const emptyVisible = !visible.length
      ? `<div class="qa-empty"><b>${esc(opts.emptyTitle || 'All accounts hidden')}</b>${esc(opts.emptyText || 'Unhide an account below to see it.')}</div>`
      : '';
    const hiddenHtml = hidden.length ? renderHiddenSection(hidden, openHidden.has(container)) : '';
    container.innerHTML = `<div class="qa-list">${hero}${alertHtml}${visible.map((a) => renderCard(a, opts)).join('')}${emptyVisible}${hiddenHtml}</div>`;
    trackLight(container);
    enableReorder(container);
    const hidToggle = container.querySelector('[data-hidden-toggle]');
    if (hidToggle) {
      hidToggle.addEventListener('click', () => {
        if (openHidden.has(container)) openHidden.delete(container);
        else openHidden.add(container);
        render(container, accounts, opts);
      });
    }
    if (opts.onAction) {
      container.querySelectorAll('[data-act]').forEach((b) =>
        b.addEventListener('click', () => opts.onAction(b.dataset.acc, b.dataset.act, b))
      );
    }
  }

  /* AI sessions (fed by Claude Code hooks): shared across Windows widget and Chrome extension popup. */
  function renderSessions(el, sessions, opts = {}) {
    const list = sessions || [];
    if (!list.length) { el.classList.add('hidden'); el.innerHTML = ''; return; }
    el.classList.remove('hidden');
    if (!sessOpenState.has(el)) sessOpenState.set(el, localStorage.getItem('aq.sessOpen') !== '0');
    const isOpen = sessOpenState.get(el);

    const count = (s) => list.filter((x) => x.state === s).length;
    const need = count('attention'), work = count('working'), idle = count('idle');
    const pill = (cls, n, label) => (n ? `<span class="qa-pill ${cls}"><i></i>${n} ${label}</span>` : '');
    const now = Date.now();
    const stateText = (s) =>
      s.state === 'working' ? `Working · ${fmtDur(now - s.since)}`
      : s.state === 'attention' ? esc(s.message || 'Needs you')
      : `Idle · ${fmtDur(now - s.since)}`;
    const row = (s) => `
      <div class="qa-sess-row ${esc(s.state)}" title="${esc(s.cwd || '')}">
        <span class="dot"></span>
        <div class="tx clickable" data-focus-sid="${esc(s.id)}" title="Click to focus window${s.cwd ? ' — ' + esc(s.cwd) : ''}">
          <div class="nm">${esc(s.account)}${s.project ? ' — ' + esc(s.project) : ''}</div>
          <div class="st">${stateText(s)}</div>
        </div>
        <div class="bt">
          ${s.state === 'attention' ? `<button class="qa-mini" data-sid="${esc(s.id)}" data-do="dismiss-session">Got it</button>` : ''}
          <button class="qa-mini" data-sid="${esc(s.id)}" data-do="forget-session" title="Remove from the list" aria-label="Remove from the list">✕</button>
        </div>
      </div>`;
    const shown = isOpen ? list : list.filter((x) => x.state === 'attention');
    el.innerHTML = `
      <button class="qa-sesshead ${need ? 'need' : ''} ${isOpen ? 'open' : ''}" data-sess-toggle="1" aria-expanded="${isOpen}">
        <span class="t">${need ? '🔔 ' : ''}Sessions</span>
        ${pill('attention', need, 'need you')}${pill('working', work, 'working')}${pill('idle', idle, 'idle')}
        <span class="chev">›</span>
      </button>
      ${shown.length ? `<div class="qa-sesslist">${shown.map(row).join('')}</div>` : ''}`;
    el.querySelector('[data-sess-toggle]').onclick = () => {
      const next = !sessOpenState.get(el);
      sessOpenState.set(el, next);
      try { localStorage.setItem('aq.sessOpen', next ? '1' : '0'); } catch { }
      renderSessions(el, list, opts);
    };
    if (opts.onAction) {
      el.querySelectorAll('[data-focus-sid]').forEach((tx) => {
        tx.onclick = () => opts.onAction(tx.dataset.focusSid, 'focus-session', tx);
      });
      el.querySelectorAll('[data-do]').forEach((b) => {
        b.onclick = (e) => {
          e.stopPropagation();
          b.disabled = true;
          Promise.resolve(opts.onAction(b.dataset.sid, b.dataset.do, b)).finally(() => { b.disabled = false; });
        };
      });
    }
  }

  global.QuotaUI = { render, renderSessions, applyOrder, fmtDur, fmtWhen, ago, wasteAlerts, wasteStage, recommend, recommendBest, left, used, normalize };
})(typeof window !== 'undefined' ? window : globalThis);
