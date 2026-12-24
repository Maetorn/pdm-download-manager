// Fetches for PDM what PDM's own connection cannot get but this browser can, because of its VPN or proxy.
// Loaded by background.js in Opera/Chrome/Edge (not in Firefox).
//
// PDM cannot call the browser. It says in an answer that it may need it ("relay": true); then this side opens a connection
// through native messaging and keeps it until PDM says goodbye. In between nothing runs and nothing listens.
//
// A request carries what PDM gives and nothing of the browser's own: no cookies, no logins, nothing from or for its cache.
'use strict';

const relay = (() => {
  const WINDOW = 1024 * 1024; // bytes of one answer that PDM has not confirmed yet (the same number as in RelaySession.cs)
  const PIECE = 192 * 1024; // bytes per message
  const MARK = 'x-pdm-request'; // tells webRequest which request this is; removed before it is sent
  const RETRY_MINUTES = [0.5, 0.5, 1, 1, 2, 5, 10, 15, 30];

  // ---------------- which browser this is ----------------

  // PDM uses the browser a link came from: another one may have another way into the internet.
  let id = null;
  const client = () => (id ||= loadClient());

  async function loadClient() {
    const { relayClient } = await chrome.storage.local.get('relayClient');
    if (relayClient) return relayClient;
    const made = kind() + '-' + crypto.randomUUID();
    await chrome.storage.local.set({ relayClient: made });
    return made;
  }

  function kind() {
    const brands = ((navigator.userAgentData || {}).brands || []).map((b) => b.brand).join('|');
    if (/\bOPR\//.test(navigator.userAgent) || /Opera/.test(brands)) return 'opera';
    if (/\bEdg\//.test(navigator.userAgent)) return 'edge';
    if (/Brave/.test(brands)) return 'brave';
    if (/Vivaldi/.test(brands + navigator.userAgent)) return 'vivaldi';
    return /Google Chrome/.test(brands) ? 'chrome' : 'browser';
  }

  // ---------------- when to connect ----------------

  let current = null; // the open connection

  // Every answer of PDM to a message with our id ends up here.
  async function answered(resp) {
    if (!resp || resp.ok !== true) return;
    if (resp.relay !== true) return void chrome.alarms.clearAll();
    const me = await client();
    if (!current) current = connect(me, (wanted) => { current = null; if (wanted) askLater(0); });
  }

  // PDM went away without a goodbye (closed, updated): it may be back soon and still need this browser.
  function askLater(times) {
    if (times < RETRY_MINUTES.length) chrome.alarms.create('relay:' + times, { delayInMinutes: RETRY_MINUTES[times] });
  }

  chrome.alarms.onAlarm.addListener(async (alarm) => {
    const times = /^relay:(\d+)$/.exec(alarm.name);
    if (!times || current) return;
    const resp = await askPdm({ type: 'ping' }, 5000).catch(() => null);
    if (!resp || resp.ok !== true) askLater(Number(times[1]) + 1);
  });

  // ---------------- requests ----------------

  // fetch() refuses to set these; a rule does it. (What else it refuses is about the connection: Host, Content-Length …)
  const BY_RULE = /^(accept-charset|accept-encoding|cookie|dnt|origin|referer|user-agent|via|sec-.*)$/;
  // What the browser would add by itself. (Two it adds last, where no rule reaches: Cache-Control and Pragma "no-cache".)
  const ADDED = ['accept', 'accept-encoding', 'accept-language', 'origin', 'referer', 'user-agent', 'sec-fetch-dest', 'sec-fetch-mode',
    'sec-fetch-site', 'sec-fetch-storage-access', 'sec-ch-ua', 'sec-ch-ua-mobile', 'sec-ch-ua-platform'];

  /** Sorts PDM's headers: those fetch() can set, and changes for a rule that sets the others. */
  function sortHeaders(headers) {
    const all = new Map();
    for (const [name, value] of headers) {
      const n = name.toLowerCase();
      all.set(n, all.has(n) ? all.get(n) + (n === 'cookie' ? '; ' : ', ') + value : value);
    }
    const own = {};
    const changes = [{ header: MARK, operation: 'remove' }];
    for (const [name, value] of all) {
      if (BY_RULE.test(name)) changes.push({ header: name, operation: 'set', value });
      else own[name] = /[^\x00-\xff]/.test(value) ? unescape(encodeURIComponent(value)) : value;
    }
    for (const header of ADDED) if (!all.has(header)) changes.push({ header, operation: 'remove' });
    return { own, changes };
  }

  const bytesToText = (bytes) => {
    let text = '';
    for (let i = 0; i < bytes.length; i += 0x8000) text += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
    return text;
  };
  const toBase64 = Uint8Array.prototype.toBase64 ? (bytes) => bytes.toBase64() : (bytes) => btoa(bytesToText(bytes));
  const fromBase64 = (text) => Uint8Array.from(atob(text), (c) => c.charCodeAt(0));

  const within = (ms, promise, otherwise) => Promise.race([promise, new Promise((resolve) => { setTimeout(() => resolve(otherwise), ms); })]);
  const answerHeaders = (headers) => (headers || []).map((h) => [h.name, h.value !== undefined ? h.value : bytesToText(Uint8Array.from(h.binaryValue || []))]);

  /** One connection to PDM. onEnd(wanted): it is over; wanted = PDM did not say that it is done with us. */
  function connect(client, onEnd) {
    const calls = new Map(); // PDM's number -> request
    const byRequest = new Map(); // webRequest's number -> request
    const port = chrome.runtime.connectNative(HOST);
    const post = (message) => { try { port.postMessage(message); } catch { /* closed meanwhile */ } };

    // fetch() hides redirects and cookies, webRequest shows them. Its listeners exist only while there is a connection.
    const filter = { urls: ['http://*/*', 'https://*/*'], types: ['xmlhttprequest'], tabId: -1 };
    const listeners = [
      [chrome.webRequest.onBeforeSendHeaders, (d) => {
        const mark = (d.requestHeaders || []).find((h) => h.name.toLowerCase() === MARK);
        const call = mark && calls.get(Number(mark.value));
        if (call) byRequest.set(d.requestId, call);
      }, ['requestHeaders']],
      [chrome.webRequest.onHeadersReceived, (d) => {
        const call = byRequest.get(d.requestId);
        if (call) call.gotHead({ status: d.statusCode, headers: answerHeaders(d.responseHeaders) });
      }, ['responseHeaders', 'extraHeaders']],
      // Redirects the browser makes itself (http → https for sites that demand it) have only this event.
      [chrome.webRequest.onBeforeRedirect, (d) => {
        const call = byRequest.get(d.requestId) || (d.initiator === location.origin && [...calls.values()].find((c) => c.url === d.url && !c.head));
        if (call) call.gotHead({ status: d.statusCode, headers: [['Location', d.redirectUrl]] });
      }, []],
      [chrome.webRequest.onErrorOccurred, (d) => {
        const call = byRequest.get(d.requestId);
        if (call) call.gotError(d.error);
        byRequest.delete(d.requestId);
      }, []],
      [chrome.webRequest.onCompleted, (d) => { byRequest.delete(d.requestId); }, []],
    ];
    for (const [event, listener, extra] of listeners) event.addListener(listener, filter, extra);

    // A rule sets the headers for one address. Requests for the same address with the same headers (parts of a file) share
    // it; one with other headers waits until the servers have answered the others.
    const rules = new Map(); // address -> { id, key, users, ready, gone }
    let lastRule = 0;
    const clean = chrome.declarativeNetRequest.getSessionRules() // left over when the browser stopped this script
      .then((old) => chrome.declarativeNetRequest.updateSessionRules({ removeRuleIds: old.map((r) => r.id) }));

    async function takeRule(url, changes) {
      const key = JSON.stringify(changes);
      for (let rule; (rule = rules.get(url));) {
        if (rule.key === key) {
          rule.users++;
          await rule.ready;
          return rule;
        }
        await rule.gone;
      }
      const rule = { id: ++lastRule, key, users: 1 };
      rule.gone = new Promise((resolve) => { rule.isGone = resolve; });
      rules.set(url, rule);
      rule.ready = clean.then(() => chrome.declarativeNetRequest.updateSessionRules({
        addRules: [{
          id: rule.id,
          action: { type: 'modifyHeaders', requestHeaders: changes },
          condition: { urlFilter: '|' + url + '|', isUrlFilterCaseSensitive: true, initiatorDomains: [chrome.runtime.id], resourceTypes: ['xmlhttprequest'], tabIds: [-1] },
        }],
      }));
      try { await rule.ready; } catch (e) { giveRule(url, rule); throw e; }
      return rule;
    }

    async function giveRule(url, rule) {
      if (--rule.users > 0) return;
      rule.key = null; // nobody can join any more
      try { await chrome.declarativeNetRequest.updateSessionRules({ removeRuleIds: [rule.id] }); } catch { /* was never added */ }
      rules.delete(url);
      rule.isGone();
    }

    async function get(m) {
      const call = { stop: new AbortController(), waiting: 0, resume: null };
      const head = new Promise((resolve) => { call.gotHead = (h) => { if (!call.head) resolve(call.head = h); }; });
      const error = new Promise((resolve) => { call.gotError = resolve; });
      calls.set(m.id, call);
      try {
        const url = new URL(m.url);
        if (url.protocol !== 'http:' && url.protocol !== 'https:') throw new Error('address');
        url.hash = '';
        call.url = url.href;
        const { own, changes } = sortHeaders(m.headers);
        const rule = await takeRule(call.url, changes);
        let resp;
        try {
          resp = await fetch(call.url, {
            method: m.method, headers: { ...own, [MARK]: String(m.id) }, body: m.body ? fromBase64(m.body) : undefined, signal: call.stop.signal,
            redirect: 'manual', credentials: 'omit', cache: 'no-store', priority: 'low', // the user's own pages come first
          });
        } finally { giveRule(call.url, rule); }
        const { status, headers } = await within(2000, head, { status: resp.status, headers: [...resp.headers] });
        if (!status) throw new Error('no answer');
        post({ t: 'head', id: m.id, status, headers });
        if (resp.body) await pass(m.id, call, resp.body.getReader());
        post({ t: 'end', id: m.id });
      } catch (e) {
        if (call.stop.signal.aborted) return;
        const reason = await within(300, error, (e && e.message) || 'failed'); // "net::ERR_…" comes a moment later
        post({ t: 'fail', id: m.id, error: String(reason).slice(0, 150) });
      } finally { calls.delete(m.id); }
    }

    /** The content, as fast as PDM takes it: while it does not, the browser stops reading and the server stops sending. */
    async function pass(callId, call, reader) {
      for (;;) {
        while (call.waiting >= WINDOW) {
          await new Promise((resolve) => { call.resume = resolve; });
          call.stop.signal.throwIfAborted();
        }
        const { done, value } = await reader.read();
        if (done) return;
        for (let i = 0; i < value.length; i += PIECE) {
          const piece = value.subarray(i, i + PIECE);
          call.waiting += piece.length;
          post({ t: 'data', id: callId, d: toBase64(piece) });
        }
      }
    }

    function stop(call) {
      call.stop.abort();
      if (call.resume) call.resume();
    }

    let ended = false;
    function end(wanted) {
      if (ended) return;
      ended = true;
      for (const [event, listener] of listeners) event.removeListener(listener);
      for (const call of calls.values()) stop(call);
      onEnd(wanted);
    }

    port.onMessage.addListener((m) => {
      const call = m && calls.get(m.id);
      if (m && m.t === 'get') get(m);
      else if (m && m.t === 'ack') {
        if (!call) return;
        call.waiting -= m.n;
        if (call.resume && call.waiting < WINDOW) { call.resume(); call.resume = null; }
      } else if (m && m.t === 'cancel') {
        if (call) stop(call);
      } else { // goodbye, or PDM does not want this (the user's setting)
        port.disconnect();
        end(false);
      }
    });
    port.onDisconnect.addListener(() => { void chrome.runtime.lastError; end(true); });
    port.postMessage({ type: 'relay', client });
    return port;
  }

  return { client, answered };
})();
