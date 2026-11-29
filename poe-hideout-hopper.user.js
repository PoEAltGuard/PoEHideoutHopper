// ==UserScript==
// @name         PoE Trade Hideout Hopper
// @namespace    poe-hideout-hopper
// @version      1.1.0
// @author       AltGuard Dev
// @homepageURL  https://github.com/PoEAltGuard/PoEHideoutHopper
// @downloadURL  https://raw.githubusercontent.com/PoEAltGuard/PoEHideoutHopper/main/poe-hideout-hopper.user.js
// @updateURL    https://raw.githubusercontent.com/PoEAltGuard/PoEHideoutHopper/main/poe-hideout-hopper.user.js
// @description  Press a (global) hotkey to "Travel to Hideout" on the next listing of the open PoE trade search, one listing per key press.
// @match        https://www.pathofexile.com/trade/*
// @match        https://www.pathofexile.com/trade2/*
// @match        https://pathofexile.com/trade/*
// @match        https://pathofexile.com/trade2/*
// @run-at       document-start
// @grant        GM_xmlhttpRequest
// @grant        GM_addElement
// @grant        GM_getValue
// @grant        GM_setValue
// @connect      127.0.0.1
// @connect      localhost
// @noframes
// ==/UserScript==

/*
 * HOW IT WORKS
 * ------------
 * 1. HOTKEYS
 *    Global hotkeys (working in game) come from HideoutHopper.exe (tray app) or
 *    hotkey_helper.py - same protocol - which runs on
 *    this PC and exposes key presses at http://127.0.0.1:47321/poll. This script
 *    long-polls that endpoint (GM_xmlhttpRequest, so the site's CSP does not
 *    interfere). If the helper is not running, the same hotkeys work while the
 *    trade tab itself has focus (in-page fallback).
 *
 * 2. FINDING LISTINGS (DOM inspection, no screen coordinates)
 *    - A listing is a result row:   .resultset > .row[data-id]   (data-id = item id)
 *    - Its action is the <button> inside that row whose text is
 *      "Travel to Hideout" (or "Teleport to Hideout"). Only that exact
 *      label is ever clicked - never Whisper / Ignore Player / Pin.
 *    - Listings are tracked by data-id, not position, so live-search inserts,
 *      re-renders and lazy loading do not cause double processing.
 *
 * 3. ONE KEY PRESS = AT MOST ONE CLICK
 *    - each helper event has a unique seq number and is handled once
 *    - a "busy" lock blocks new actions until the current one finishes
 *    - only one trade tab (the one you used last) reacts to the hotkeys
 *
 * 4. RESULT DETECTION
 *    A small page-context hook watches the site's own XHR/fetch calls. After a
 *    click we wait for the site's POST to its /api/trade endpoint and read its status: 2xx =
 *    success, otherwise failure (e.g. item already sold). If no request is
 *    seen the click is reported as "clicked (unconfirmed)".
 *
 * 5. STATE
 *    Processed ids are stored per search (URL path) in sessionStorage, so a page
 *    refresh keeps progress. Reset (F7) clears it. Pause (F8) makes the script
 *    ignore everything except the toggle key.
 */

(function () {
  'use strict';

  // ==========================================================================
  // CONFIG - edit here
  // ==========================================================================
  const CONFIG = {
    helperUrl: 'http://127.0.0.1:47321',

    // Used for the in-page fallback (when the helper isn't running).
    // Global hotkeys are set in hotkey_config.json for the helper.
    localHotkeys: { next: 'F6', reset: 'F7', toggle: 'F8' },
    localHotkeysOnlyWhenHelperOffline: true,

    // Exact label(s) of the action button. Anything else is never clicked.
    actionLabel: /^(travel|teleport) to hideout$/i,

    // Selectors, most specific first. The first one that matches anything wins.
    rowSelectors: ['.resultset > .row[data-id]', '.results .row[data-id]', 'div.row[data-id]'],

    // Row classes that mean "this listing is gone".
    unavailableRowSelector: '.unavailable, .gone, .removed, .sold, .disabled',

    // URL of the site's request triggered by the button (used to confirm success).
    actionRequestPattern: /\/api\/trade2?\/(whisper|hideout|travel|direct)/i,

    resultTimeoutMs: 6000,   // wait this long for the site's response after a click
    loadWaitMs: 4000,        // wait this long for lazily loaded rows
    scrollToListing: true,   // scroll the processed listing into view
    sendFeedbackToHelper: true, // lets the helper beep (handy while in game)
  };

  // ==========================================================================
  // Small utilities
  // ==========================================================================
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
  const TAB_ID = Math.random().toString(36).slice(2);
  const log = (...a) => console.log('[HideoutHopper]', ...a);

  function normalizeKey(e) {
    const parts = [];
    if (e.ctrlKey) parts.push('ctrl');
    if (e.altKey) parts.push('alt');
    if (e.shiftKey) parts.push('shift');
    if (e.metaKey) parts.push('win');
    parts.push(e.key.toLowerCase());
    return parts.join('+');
  }
  const normalizeCombo = (c) => c.split('+').map((p) => p.trim().toLowerCase()).join('+');

  // ==========================================================================
  // Page-context hook: reports the site's own XHR/fetch results to us.
  // Injected at document-start so it wraps fetch before the site grabs it.
  // ==========================================================================
  const HOOK_SRC = `(() => {
    if (window.__hhHook) return; window.__hhHook = true;
    const post = (url, method, status, body) => {
      try { window.postMessage({ __hh: 1, url: String(url), method, status, body: String(body || '').slice(0, 500), t: Date.now() }, location.origin); } catch (e) {}
    };
    const open = XMLHttpRequest.prototype.open, send = XMLHttpRequest.prototype.send;
    XMLHttpRequest.prototype.open = function (m, u) { this.__hh = { m, u }; return open.apply(this, arguments); };
    XMLHttpRequest.prototype.send = function () {
      const info = this.__hh;
      if (info && /\\/api\\/trade/i.test(info.u)) {
        this.addEventListener('loadend', () => post(info.u, info.m, this.status, this.responseText));
      }
      return send.apply(this, arguments);
    };
    const f = window.fetch;
    if (f) window.fetch = function (input, init) {
      const u = typeof input === 'string' ? input : (input && input.url) || '';
      const m = (init && init.method) || (input && input.method) || 'GET';
      const p = f.apply(this, arguments);
      if (/\\/api\\/trade/i.test(u)) p.then((r) => r.clone().text().then((t) => post(u, m, r.status, t)), () => post(u, m, 0, 'network error'));
      return p;
    };
  })();`;

  function injectHook() {
    try {
      if (typeof GM_addElement === 'function') {
        GM_addElement('script', { textContent: HOOK_SRC }); // bypasses page CSP in Tampermonkey
        return;
      }
    } catch (e) { /* fall through */ }
    const s = document.createElement('script');
    s.textContent = HOOK_SRC;
    (document.head || document.documentElement).appendChild(s);
    s.remove();
  }
  injectHook();

  // Collect API responses from the hook.
  const apiEvents = [];
  window.addEventListener('message', (ev) => {
    if (ev.source !== window || !ev.data || ev.data.__hh !== 1) return;
    apiEvents.push(ev.data);
    if (apiEvents.length > 50) apiEvents.shift();
  });

  // ==========================================================================
  // State (per search, persisted in sessionStorage)
  // ==========================================================================
  const State = {
    key: null,
    processed: new Set(),   // item ids already handled (success or fail)
    lastId: null,           // last processed item id
    enabled: true,
    busy: false,
    lastResult: { kind: 'idle', text: 'Ready' },

    storageKey() { return 'hh:' + this.key; },
    load() {
      this.key = location.pathname;
      this.processed = new Set();
      this.lastId = null;
      try {
        const raw = sessionStorage.getItem(this.storageKey());
        if (raw) {
          const d = JSON.parse(raw);
          this.processed = new Set(d.processed || []);
          this.lastId = d.lastId || null;
        }
      } catch (e) { /* storage unavailable - start fresh */ }
    },
    save() {
      try {
        sessionStorage.setItem(this.storageKey(), JSON.stringify({ processed: [...this.processed], lastId: this.lastId }));
      } catch (e) { /* ignore */ }
    },
    reset() {
      this.processed.clear();
      this.lastId = null;
      this.save();
      DomScanner.clearMarks();
    },
  };

  // ==========================================================================
  // DOM scanning: rows and their "Travel to Hideout" button
  // ==========================================================================
  const DomScanner = {
    getRows() {
      for (const sel of CONFIG.rowSelectors) {
        const rows = document.querySelectorAll(sel);
        if (rows.length) return [...rows];
      }
      // Fallback if the site's markup changed: derive rows from the action buttons.
      // The listing container is the largest ancestor that holds exactly one action button.
      const isAction = (b) => CONFIG.actionLabel.test(b.textContent.replace(/[^\w\s]/g, ' ').replace(/\s+/g, ' ').trim());
      const countActions = (el) => [...el.querySelectorAll('button')].filter(isAction).length;
      const set = new Set();
      for (const b of document.querySelectorAll('button')) {
        if (!isAction(b)) continue;
        let row = b.closest('[data-id]') || b.closest('.row');
        if (!row) {
          row = b;
          while (row.parentElement && row.parentElement !== document.body && countActions(row.parentElement) === 1) row = row.parentElement;
        }
        set.add(row);
      }
      return [...set];
    },

    // Item id from data-id; otherwise a stable hash of the row's text.
    rowId(row) {
      const id = row.getAttribute('data-id');
      if (id) return id;
      if (!row.__hhId) {
        let h = 0;
        for (const c of row.textContent) h = (h * 31 + c.charCodeAt(0)) | 0;
        row.__hhId = 'h' + (h >>> 0).toString(36);
      }
      return row.__hhId;
    },

    // Returns the action button of a row, or null. Only exact label matches.
    findActionButton(row) {
      for (const b of row.querySelectorAll('button, a.btn, [role="button"]')) {
        const label = b.textContent.replace(/[^\w\s]/g, ' ').replace(/\s+/g, ' ').trim();
        if (CONFIG.actionLabel.test(label)) return b;
      }
      return null;
    },

    isButtonUsable(btn) {
      if (!btn || !btn.isConnected) return false;
      if (btn.disabled || btn.getAttribute('aria-disabled') === 'true') return false;
      if (btn.classList.contains('disabled')) return false;
      const st = getComputedStyle(btn);
      return st.display !== 'none' && st.visibility !== 'hidden' && st.pointerEvents !== 'none';
    },

    isRowUnavailable(row) {
      return row.matches(CONFIG.unavailableRowSelector);
    },

    // A row that has been created but whose item data hasn't been fetched yet
    // (the site lazy-loads details while you scroll).
    isRowLoaded(row) {
      return row.querySelectorAll('button').length > 0;
    },

    // Total shown in the header, e.g. "Showing 100 results (804 matched)".
    totals() {
      const m = document.body && document.body.innerText.match(/Showing\s+([\d,]+)\s+results?(?:\s*\(([\d,]+)\s+matched\))?/i);
      if (!m) return null;
      return { shown: +m[1].replace(/,/g, ''), matched: m[2] ? +m[2].replace(/,/g, '') : null };
    },

    mark(row, kind) {
      row.classList.remove('hh-ok', 'hh-fail', 'hh-skip', 'hh-current');
      row.classList.add('hh-' + kind);
    },
    clearMarks() {
      document.querySelectorAll('.hh-ok, .hh-fail, .hh-skip, .hh-current')
        .forEach((r) => r.classList.remove('hh-ok', 'hh-fail', 'hh-skip', 'hh-current'));
    },
  };

  // Waits until predicate() is truthy (checked on every DOM mutation) or timeout.
  function waitForDom(predicate, timeoutMs) {
    return new Promise((resolve) => {
      const first = predicate();
      if (first) return resolve(first);
      const obs = new MutationObserver(() => {
        const v = predicate();
        if (v) { obs.disconnect(); clearTimeout(t); resolve(v); }
      });
      obs.observe(document.body, { childList: true, subtree: true, attributes: true });
      const t = setTimeout(() => { obs.disconnect(); resolve(predicate() || null); }, timeoutMs);
    });
  }

  // ==========================================================================
  // Core: process the next listing
  // ==========================================================================
  const Processor = {
    /**
     * Finds the first listing (in page order) that has not been processed yet
     * and has a usable action button. Unloaded rows are scrolled into view and
     * waited for. Rows without the action are marked skipped.
     * Returns { row, btn } or null if nothing is left.
     */
    async findNext() {
      for (let guard = 0; guard < 500; guard++) {
        const rows = DomScanner.getRows();
        let unloaded = null;
        for (const row of rows) {
          const id = DomScanner.rowId(row);
          if (!id || State.processed.has(id)) continue;
          if (DomScanner.isRowUnavailable(row)) { DomScanner.mark(row, 'skip'); continue; }
          if (!DomScanner.isRowLoaded(row)) { unloaded = row; break; }
          const btn = DomScanner.findActionButton(row);
          if (btn && DomScanner.isButtonUsable(btn)) return { row, btn, id };
          DomScanner.mark(row, 'skip'); // action missing/disabled - skip silently
        }

        if (unloaded) {
          // Make the site fetch this row's details, then re-scan.
          unloaded.scrollIntoView({ block: 'center' });
          const ok = await waitForDom(() => unloaded.isConnected && DomScanner.isRowLoaded(unloaded), CONFIG.loadWaitMs);
          if (!ok) return null;
          continue;
        }

        // Every loaded row is done. Try to load more by scrolling to the end.
        const before = rows.length;
        const tot = DomScanner.totals();
        if (!before || (tot && before >= tot.shown)) return null;
        rows[rows.length - 1].scrollIntoView({ block: 'end' });
        window.scrollBy(0, 400);
        const grew = await waitForDom(() => DomScanner.getRows().length > before, CONFIG.loadWaitMs);
        if (!grew) return null;
      }
      return null;
    },

    // Clicks the button and waits for the site's API response.
    async trigger(btn) {
      const since = Date.now();
      btn.click();
      const seen = await new Promise((resolve) => {
        const start = Date.now();
        const tick = () => {
          const ev = apiEvents.find((e) => e.t >= since - 50 && e.method && e.method.toUpperCase() !== 'GET'
            && (CONFIG.actionRequestPattern.test(e.url) || !/\/api\/trade2?\/(search|fetch|data|exchange)/i.test(e.url)));
          if (ev) return resolve(ev);
          if (Date.now() - start > CONFIG.resultTimeoutMs) return resolve(null);
          setTimeout(tick, 50);
        };
        tick();
      });
      if (!seen) return { kind: 'unconfirmed', text: 'Clicked (no response seen)' };
      if (seen.status >= 200 && seen.status < 300) {
        // Some APIs return 200 with an error body.
        try {
          const j = JSON.parse(seen.body);
          if (j && j.error) return { kind: 'fail', text: j.error.message || 'Error' };
        } catch (e) { /* non-JSON body */ }
        return { kind: 'ok', text: 'Travelling to hideout' };
      }
      let msg = 'HTTP ' + seen.status;
      try { const j = JSON.parse(seen.body); if (j && j.error && j.error.message) msg = j.error.message; } catch (e) { /* ignore */ }
      return { kind: 'fail', text: msg };
    },

    async next() {
      if (State.busy) { UI.flash('Busy - wait for the current action'); Helper.feedback('busy', 'busy'); return; }
      State.busy = true;
      UI.render();
      try {
        const target = await this.findNext();
        if (!target) {
          State.lastResult = { kind: 'empty', text: 'No listings remaining' };
          Helper.feedback('empty', 'no listings remaining');
          return;
        }
        const { row, btn, id } = target;
        DomScanner.mark(row, 'current');
        if (CONFIG.scrollToListing) row.scrollIntoView({ block: 'center' });

        // Mark processed BEFORE clicking so a crash/refresh can never repeat it.
        State.processed.add(id);
        State.lastId = id;
        State.save();

        const res = await this.trigger(btn);
        DomScanner.mark(row, res.kind === 'fail' ? 'fail' : 'ok');
        State.lastResult = res;
        Helper.feedback(res.kind === 'fail' ? 'failed' : 'ok', res.text + ' (' + Progress.position() + ')');
        log(res.kind, res.text, id);
      } catch (e) {
        State.lastResult = { kind: 'fail', text: 'Script error: ' + e.message };
        console.error(e);
      } finally {
        State.busy = false;
        UI.render();
      }
    },
  };

  // ==========================================================================
  // Progress numbers for the indicator
  // ==========================================================================
  const Progress = {
    position() {
      const rows = DomScanner.getRows();
      const idx = State.lastId ? rows.findIndex((r) => DomScanner.rowId(r) === State.lastId) : -1;
      const tot = DomScanner.totals();
      const total = Math.max(rows.length, tot ? tot.shown : 0);
      return (idx >= 0 ? idx + 1 : 0) + '/' + total;
    },
    remaining() {
      const rows = DomScanner.getRows();
      let n = 0;
      for (const r of rows) {
        const id = DomScanner.rowId(r);
        if (!id || State.processed.has(id) || DomScanner.isRowUnavailable(r)) continue;
        if (!DomScanner.isRowLoaded(r)) { n++; continue; } // probably actionable once loaded
        const b = DomScanner.findActionButton(r);
        if (b && DomScanner.isButtonUsable(b)) n++;
      }
      const tot = DomScanner.totals();
      if (tot && tot.shown > rows.length) n += tot.shown - rows.length; // not rendered yet
      return n;
    },
  };

  // ==========================================================================
  // Tab ownership: only the most recently used trade tab reacts to hotkeys
  // ==========================================================================
  const Owner = {
    claim() { try { GM_setValue('hh-owner', TAB_ID); } catch (e) { /* ignore */ } },
    isMine() {
      try { return GM_getValue('hh-owner', TAB_ID) === TAB_ID; } catch (e) { return true; }
    },
  };

  // ==========================================================================
  // Helper connection (global hotkeys)
  // ==========================================================================
  const Helper = {
    connected: false,
    lastSeq: -1,
    hotkeys: null,

    request(method, path, data, timeout) {
      return new Promise((resolve, reject) => {
        GM_xmlhttpRequest({
          method,
          url: CONFIG.helperUrl + path,
          data: data ? JSON.stringify(data) : undefined,
          headers: data ? { 'Content-Type': 'application/json' } : undefined,
          timeout,
          onload: (r) => { try { resolve(JSON.parse(r.responseText)); } catch (e) { reject(e); } },
          onerror: reject,
          ontimeout: () => reject(new Error('timeout')),
        });
      });
    },

    async loop() {
      for (;;) {
        try {
          const res = await this.request('GET', '/poll?after=' + this.lastSeq, null, 30000);
          const firstContact = this.lastSeq < 0;
          if (!this.connected) { this.connected = true; UI.render(); }
          this.hotkeys = res.hotkeys || null;
          for (const ev of res.events || []) {
            if (ev.seq <= this.lastSeq) continue; // already handled
            this.lastSeq = ev.seq;
            if (!firstContact) Actions.dispatch(ev.action);
          }
          this.lastSeq = Math.max(this.lastSeq, res.seq);
        } catch (e) {
          if (this.connected) { this.connected = false; UI.render(); }
          await sleep(3000); // helper not running - retry quietly
        }
      }
    },

    feedback(result, message) {
      if (!CONFIG.sendFeedbackToHelper || !this.connected || !Owner.isMine()) return;
      this.request('POST', '/feedback', { result, message }, 3000).catch(() => {});
    },
  };

  // ==========================================================================
  // Actions + in-page fallback hotkeys
  // ==========================================================================
  const Actions = {
    dispatch(action) {
      if (!Owner.isMine()) return; // another trade tab is in charge
      if (location.pathname !== State.key) State.load(); // search changed
      switch (action) {
        case 'toggle':
          State.enabled = !State.enabled;
          State.lastResult = { kind: 'idle', text: State.enabled ? 'Resumed' : 'Paused' };
          Helper.feedback(State.enabled ? 'ok' : 'busy', State.lastResult.text);
          break;
        case 'reset':
          if (!State.enabled) return;
          State.reset();
          State.lastResult = { kind: 'idle', text: 'Reset - starting from the top' };
          Helper.feedback('ok', 'reset');
          break;
        case 'next':
          if (!State.enabled) return;
          Processor.next();
          break;
        default:
          return;
      }
      UI.render();
    },
  };

  function onKeyDown(e) {
    if (CONFIG.localHotkeysOnlyWhenHelperOffline && Helper.connected) return;
    if (e.repeat) return; // holding a key never fires twice
    const t = e.target;
    if (t && (t.isContentEditable || /^(input|textarea|select)$/i.test(t.tagName))) return;
    const pressed = normalizeKey(e);
    for (const [action, combo] of Object.entries(CONFIG.localHotkeys)) {
      if (!combo || normalizeCombo(combo) !== pressed) continue;
      // When paused, only the toggle key is intercepted - all other keys behave normally.
      if (!State.enabled && action !== 'toggle') return;
      e.preventDefault();
      e.stopPropagation();
      Owner.claim();
      Actions.dispatch(action);
      return;
    }
  }

  // ==========================================================================
  // UI: small indicator panel
  // ==========================================================================
  const UI = {
    el: null,
    flashTimer: null,

    init() {
      const css = `
        #hh-panel{position:fixed;right:12px;bottom:12px;z-index:2147483647;width:230px;
          font:12px/1.4 Arial,sans-serif;color:#ddd;background:rgba(12,12,14,.92);
          border:1px solid #6b5a3a;border-radius:6px;padding:8px 10px;box-shadow:0 2px 10px #000}
        #hh-panel .hh-top{display:flex;justify-content:space-between;align-items:center;font-weight:bold;color:#e2c48b}
        #hh-panel .hh-pos{font-size:20px;color:#fff;margin:2px 0}
        #hh-panel .hh-dot{display:inline-block;width:8px;height:8px;border-radius:50%;margin-right:4px}
        #hh-panel .hh-msg{min-height:16px}
        #hh-panel .hh-ok{color:#7fdc7f}#hh-panel .hh-fail{color:#ff7a7a}
        #hh-panel .hh-empty{color:#ffb35c}#hh-panel .hh-unconfirmed{color:#e8e07a}
        #hh-panel .hh-sub{color:#999;font-size:11px}
        #hh-panel button{background:#222;color:#ddd;border:1px solid #555;border-radius:3px;
          padding:1px 6px;margin:4px 4px 0 0;cursor:pointer;font-size:11px}
        .row.hh-current{outline:2px solid #e2c48b !important}
        .row.hh-ok{box-shadow:inset 4px 0 0 #3fae3f !important;opacity:.55}
        .row.hh-fail{box-shadow:inset 4px 0 0 #c33 !important;opacity:.55}
        .row.hh-skip{box-shadow:inset 4px 0 0 #777 !important}`;
      const style = document.createElement('style');
      style.textContent = css;
      document.head.appendChild(style);

      this.el = document.createElement('div');
      this.el.id = 'hh-panel';
      this.el.innerHTML = `
        <div class="hh-top"><span>Hideout Hopper</span><span class="hh-conn"></span></div>
        <div class="hh-pos">0/0</div>
        <div class="hh-msg"></div>
        <div class="hh-sub hh-rem"></div>
        <div class="hh-sub hh-keys"></div>
        <div><button data-a="next">Next</button><button data-a="reset">Reset</button><button data-a="toggle">Pause</button></div>`;
      this.el.addEventListener('click', (e) => {
        const a = e.target && e.target.getAttribute && e.target.getAttribute('data-a');
        if (a) { Owner.claim(); Actions.dispatch(a); }
      });
      document.body.appendChild(this.el);
      this.render();
    },

    render() {
      if (!this.el) return;
      const $ = (s) => this.el.querySelector(s);
      $('.hh-conn').innerHTML = Helper.connected
        ? '<span class="hh-dot" style="background:#3fae3f"></span><span class="hh-sub">global keys</span>'
        : '<span class="hh-dot" style="background:#c33"></span><span class="hh-sub">app not running</span>';
      $('.hh-pos').textContent = Progress.position();
      const r = State.busy ? { kind: 'unconfirmed', text: 'Working…' } : State.lastResult;
      $('.hh-msg').className = 'hh-msg hh-' + r.kind;
      $('.hh-msg').textContent = (State.enabled ? '' : '[PAUSED] ') + r.text;
      const rem = Progress.remaining();
      $('.hh-rem').textContent = rem > 0 ? rem + ' listing(s) remaining' : 'No listings remaining';
      const k = Helper.connected && Helper.hotkeys ? Helper.hotkeys : CONFIG.localHotkeys;
      $('.hh-keys').textContent = `${k.next || '-'} next · ${k.reset || '-'} reset · ${k.toggle || '-'} pause`;
      $('[data-a="toggle"]').textContent = State.enabled ? 'Pause' : 'Resume';
      this.el.style.opacity = Owner.isMine() ? '1' : '0.5';
    },

    flash(text) {
      const m = this.el && this.el.querySelector('.hh-msg');
      if (!m) return;
      m.textContent = text;
      clearTimeout(this.flashTimer);
      this.flashTimer = setTimeout(() => this.render(), 1200);
    },
  };

  // ==========================================================================
  // Boot
  // ==========================================================================
  function boot() {
    State.load();
    Owner.claim(); // newest trade tab takes the hotkeys
    window.addEventListener('focus', () => { Owner.claim(); UI.render(); });
    document.addEventListener('visibilitychange', () => { if (!document.hidden) { Owner.claim(); UI.render(); } });
    window.addEventListener('keydown', onKeyDown, true);
    UI.init();

    // Re-render on DOM changes (results loading, new search) - throttled.
    let pending = false;
    new MutationObserver((muts) => {
      // Ignore our own panel updates, otherwise rendering would retrigger itself.
      if (muts.every((m) => UI.el && UI.el.contains(m.target))) return;
      if (pending) return;
      pending = true;
      setTimeout(() => {
        pending = false;
        if (location.pathname !== State.key) { State.load(); DomScanner.clearMarks(); }
        if (!State.busy) UI.render();
      }, 300);
    }).observe(document.body, { childList: true, subtree: true });

    Helper.loop();
    log('ready; tab', TAB_ID);
  }

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot);
  else boot();
})();
