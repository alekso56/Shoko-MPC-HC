// TVCAST-001 contract v2.3 (CR-12 stage 2, R34-R36): the touch page on the Nest Hub. Implementation agents must not edit this file.
// The page is ShokoMpc/Web/hub.html with ShokoMpc/Web/hub.js, opened by DashCast at .../hub/?code=<one-time code>.
// window.HUB_POLL_MS (default 5000) sets the Now playing poll interval; the fixture shortens it.
// Requests use root-relative paths under /api/plugin/ShokoMpc/hub/ and pass headers as a plain object (jsdom has no Headers).
const { JSDOM } = require('jsdom');
const fs = require('fs');
const path = require('path');
const assert = require('node:assert/strict');
const html = fs.readFileSync(path.join(__dirname, '../ShokoMpc/Web/hub.html'), 'utf8');
const source = fs.readFileSync(path.join(__dirname, '../ShokoMpc/Web/hub.js'), 'utf8');
const BASE = '/api/plugin/ShokoMpc/hub/';
const CODE = 'c'.repeat(32);
const TOKEN = 'f'.repeat(64);
const KONTOR = 'cast:uuid:00000000-0000-4000-8000-000000000001';
const SAMSUNG = 'dlna:uuid:0f4c3a2e-1b2c-4d5e-8f90-aabbccddeeff';
const EXPIRED = 'This link has expired. Say "Hey Google, anime" again.';
const TARGETS = [
  { id: 'miracast', name: 'Wi-Fi Direct display', kind: 'miracast', available: true },
  { id: KONTOR, name: 'Office streamer', kind: 'cast', available: true },
  { id: SAMSUNG, name: 'Living room TV', kind: 'dlna', available: false },
];
const CONTINUE = [{ episodeId: 102, seriesId: 216, seriesTitle: 'Alpha Show', episodeTitle: 'Second Step', number: 2, positionSeconds: 300 }];
const ALL_SERIES = Array.from({ length: 130 }, (_, i) => ({ id: 1000 + i, title: 'Filler ' + String(i).padStart(3, '0'), poster: false }));
ALL_SERIES.unshift({ id: 216, title: 'Alpha Show', poster: true }, { id: 300, title: 'beta Story', poster: false });
ALL_SERIES.push({ id: 301, title: 'Kappa', poster: false });
const DETAIL = { id: 216, title: 'Alpha Show', poster: true, nextEpisodeId: 102, episodes: [
  { id: 101, title: 'Beginnings', number: 1, type: 'episode', watched: true, positionSeconds: 0, playable: true },
  { id: 102, title: 'Second Step', number: 2, type: 'episode', watched: false, positionSeconds: 300, playable: true },
  { id: 103, title: 'Not Downloaded', number: 3, type: 'episode', watched: false, positionSeconds: 0, playable: false },
  { id: 150, title: 'Two Part Special', number: 1, type: 'special', watched: false, positionSeconds: 0, playable: true },
] };

const windows = [];
function page({ sessionReply, remembered, castReply, code = CODE } = {}) {
  const dom = new JSDOM(html.replace(/<script[^>]*src="[^"]*hub\.js"[^>]*>\s*<\/script>/, ''), {
    url: 'http://shoko-lan.test:8111' + BASE + (code === null ? '' : '?code=' + code), runScripts: 'dangerously', pretendToBeVisual: true,
  });
  const w = dom.window;
  windows.push(w);
  w.HUB_POLL_MS = 40;
  w.HTMLElement.prototype.scrollIntoView = function () { scrolled.push(this); };
  const scrolled = [];
  let blobs = 0;
  w.URL.createObjectURL = () => 'blob:poster-' + (++blobs);
  if (remembered !== undefined) w.localStorage.setItem('shoko-hub-target', remembered);
  const requests = [];
  let agent = { state: 'idle' };
  w.fetch = async (url, options = {}) => {
    const method = (options.method || 'GET').toUpperCase();
    const headers = new Headers(options.headers || {}); // Node's Headers: the page passes a plain object
    requests.push({ url, method, body: options.body, token: headers.get('X-Hub-Token') });
    const reply = (status, body) => ({ ok: status >= 200 && status < 300, status, json: async () => body,
      blob: async () => new w.Blob(['img']) });
    if (url === BASE + 'session' && method === 'POST') return sessionReply ? reply(...sessionReply) : reply(200, { token: TOKEN });
    if (headers.get('X-Hub-Token') !== TOKEN) return reply(401, { error: EXPIRED });
    if (url === BASE + 'continue') return reply(200, CONTINUE);
    const paged = /^\/api\/plugin\/ShokoMpc\/hub\/series\?offset=(\d+)&limit=(\d+)$/.exec(url);
    if (paged) {
      const offset = +paged[1], limit = +paged[2];
      return reply(200, { total: ALL_SERIES.length, offset, items: ALL_SERIES.slice(offset, offset + limit) });
    }
    if (url === BASE + 'series/216') return reply(200, DETAIL);
    if (url === BASE + 'poster/216') return reply(200, null);
    if (url === BASE + 'targets') return reply(200, TARGETS);
    if (url === BASE + 'cast' && method === 'POST') {
      if (castReply) return reply(...castReply);
      agent = { state: 'connecting', title: 'Second Step', target: JSON.parse(options.body).targetId };
      return reply(202, { state: 'connecting' });
    }
    if (url === BASE + 'cast' && method === 'GET') return reply(200, agent);
    if (url === BASE + 'cast' && method === 'DELETE') { agent = { state: 'idle' }; return reply(202, { state: 'stopping' }); }
    return reply(404, { error: 'unexpected request ' + method + ' ' + url });
  };
  w.eval(source);
  const d = w.document;
  const visible = el => !!el && !el.hidden && !el.closest('[hidden]');
  return {
    w, d, requests, scrolled,
    setAgent: value => { agent = value; },
    message: () => (d.querySelector('#message')?.textContent || '').trim(),
    visible,
    calls: (url, method = 'GET') => requests.filter(r => r.url === url && r.method === method),
    seriesButtons: () => [...d.querySelectorAll('#series .series')],
    episodeButtons: () => [...d.querySelectorAll('#series-view .episode')],
    targetButtons: () => [...d.querySelectorAll('#picker .target')],
  };
}
const wait = (ms = 120) => new Promise(resolve => setTimeout(resolve, ms));
let passed = 0;
function check(label, fn) { fn(); console.log('PASS: ' + label); passed++; }

(async () => {
  try {
    check('page-has-a-hub-root-and-loads-hub-js', () => {
      assert.match(html, /id="hub"/);
      assert.match(html, /<script[^>]*src="hub\.js"/);
      assert.match(html, /<meta[^>]+name="viewport"/);
    });
    check('tap-targets-at-least-48px', () => {
      const css = (html.match(/<style>([\s\S]*?)<\/style>/) || [])[1] || '';
      assert.match(css, /button[^{]*\{[^}]*min-height:\s*(4[89]|[5-9]\d|\d{3,})px/);
    });

    let p = page();
    await wait(250);
    check('swaps-the-code-for-a-session-token', () => {
      const session = p.calls(BASE + 'session', 'POST');
      assert.equal(session.length, 1);
      assert.deepEqual(JSON.parse(session[0].body), { code: CODE });
      assert.equal(p.w.location.search, '', 'the one-time code is removed from the address');
    });
    check('token-only-in-memory-and-sent-as-header', () => {
      const data = p.requests.filter(r => r.url !== BASE + 'session');
      assert.ok(data.length >= 3);
      assert.ok(data.every(r => r.token === TOKEN), 'every data request carries X-Hub-Token');
      assert.ok(data.every(r => !r.url.includes(TOKEN)), 'the token is never in a URL');
      for (const store of [p.w.localStorage, p.w.sessionStorage]) {
        for (let i = 0; i < store.length; i++) assert.ok(!store.getItem(store.key(i)).includes(TOKEN));
      }
    });
    check('home-shows-continue-watching', () => {
      const items = [...p.d.querySelectorAll('#continue .episode')];
      assert.equal(items.length, 1);
      assert.match(items[0].textContent, /Alpha Show/);
      assert.match(items[0].textContent, /Second Step/);
      assert.equal(items[0].tagName, 'BUTTON');
    });
    check('home-loads-every-series-page-in-order', () => {
      const pages = p.requests.filter(r => r.url.startsWith(BASE + 'series?')).map(r => r.url);
      assert.deepEqual(pages, [BASE + 'series?offset=0&limit=100', BASE + 'series?offset=100&limit=100']);
      const titles = p.seriesButtons().map(b => b.textContent.trim());
      assert.equal(titles.length, 133);
      assert.equal(titles[0], 'Alpha Show');
      assert.equal(titles[132], 'Kappa');
      assert.ok(p.seriesButtons().every(b => b.tagName === 'BUTTON'));
    });
    check('posters-fetched-with-the-token', () => {
      const poster = p.calls(BASE + 'poster/216');
      assert.equal(poster.length, 1);
      assert.equal(poster[0].token, TOKEN);
      const img = p.seriesButtons()[0].querySelector('img');
      assert.ok(img && img.src.startsWith('blob:poster-'));
      assert.equal(p.calls(BASE + 'poster/300').length, 0, 'series without a poster are not fetched');
    });
    check('letter-bar-jumps-to-the-first-matching-series', () => {
      const letters = [...p.d.querySelectorAll('#letters button')];
      assert.ok(letters.length >= 26);
      letters.find(b => b.textContent.trim() === 'K').click();
      assert.equal(p.scrolled.at(-1).textContent.trim(), 'Kappa');
      letters.find(b => b.textContent.trim() === 'B').click();
      assert.equal(p.scrolled.at(-1).textContent.trim(), 'beta Story', 'letters ignore case');
    });

    p.seriesButtons()[0].click(); await wait();
    check('series-view-lists-episodes-with-marks', () => {
      assert.ok(p.visible(p.d.querySelector('#series-view')));
      assert.ok(!p.visible(p.d.querySelector('#home')));
      assert.match(p.d.querySelector('#series-view h1').textContent, /Alpha Show/);
      const eps = p.episodeButtons();
      assert.equal(eps.length, 4);
      assert.match(eps[1].textContent, /Second Step/);
      assert.ok(eps[0].classList.contains('watched') && !eps[1].classList.contains('watched'));
      assert.ok(eps[1].classList.contains('next') && !eps[0].classList.contains('next'));
      assert.ok(eps[2].disabled, 'episodes without a file cannot be chosen');
      assert.ok(p.visible(p.d.querySelector('#back')));
    });
    p.d.querySelector('#back').click(); await wait(40);
    check('back-returns-home', () => {
      assert.ok(p.visible(p.d.querySelector('#home')) && !p.visible(p.d.querySelector('#series-view')));
    });
    p.seriesButtons()[0].click(); await wait();
    p.episodeButtons()[1].click(); await wait();
    check('episode-opens-the-target-picker', () => {
      assert.ok(p.visible(p.d.querySelector('#picker')));
      const targets = p.targetButtons();
      assert.deepEqual(targets.map(b => b.dataset.targetId), ['miracast', KONTOR, SAMSUNG]);
      assert.match(targets[1].textContent, /Office streamer/);
      assert.match(targets[2].textContent, /asleep/);
      assert.ok(!targets[2].disabled, 'asleep TVs can still be chosen');
      assert.ok(!targets.some(b => b.classList.contains('selected')), 'nothing preselected the first time');
      assert.equal(p.calls(BASE + 'targets').length, 1);
    });
    p.targetButtons()[1].click(); await wait();
    check('choosing-a-target-casts-the-episode', () => {
      const cast = p.calls(BASE + 'cast', 'POST');
      assert.equal(cast.length, 1);
      assert.deepEqual(JSON.parse(cast[0].body), { episodeId: 102, targetId: KONTOR });
      assert.equal(p.w.localStorage.getItem('shoko-hub-target'), KONTOR);
      const now = p.d.querySelector('#now-playing');
      assert.ok(p.visible(now));
      assert.match(now.querySelector('.title').textContent, /Second Step/);
      assert.match(now.querySelector('.target-name').textContent, /Office streamer/);
    });
    p.setAgent({ state: 'playing', title: 'Show - 02.mkv', positionSeconds: 61, target: KONTOR });
    await wait(200);
    check('now-playing-polls-the-position', () => {
      assert.ok(p.calls(BASE + 'cast', 'GET').length >= 2);
      assert.match(p.d.querySelector('#now-playing .position').textContent, /1:01/);
    });
    p.d.querySelector('#stop').click(); await wait();
    check('stop-ends-the-cast', () => {
      assert.equal(p.calls(BASE + 'cast', 'DELETE').length, 1);
      assert.match(p.d.querySelector('#now-playing .state').textContent, /stopped|ended/i);
    });
    p.d.querySelector('#back').click(); await wait(40);
    const pollsAfterBack = p.calls(BASE + 'cast', 'GET').length;
    await wait(200);
    check('leaving-now-playing-stops-polling', () => {
      assert.ok(!p.visible(p.d.querySelector('#now-playing')));
      assert.equal(p.calls(BASE + 'cast', 'GET').length, pollsAfterBack);
    });

    p = page({ remembered: KONTOR });
    await wait(250);
    p.d.querySelector('#continue .episode').click(); await wait();
    check('continue-watching-goes-straight-to-the-picker-with-last-target', () => {
      assert.ok(p.visible(p.d.querySelector('#picker')));
      const selected = p.targetButtons().filter(b => b.classList.contains('selected'));
      assert.deepEqual(selected.map(b => b.dataset.targetId), [KONTOR]);
    });
    p.targetButtons()[1].click(); await wait(150);
    p.setAgent({ state: 'idle' });
    await wait(200);
    check('now-playing-says-when-the-cast-ends', () => {
      assert.match(p.d.querySelector('#now-playing .state').textContent, /ended/i);
    });

    p = page({ castReply: [400, { error: "This TV type isn't supported yet." }] });
    await wait(250);
    p.d.querySelector('#continue .episode').click(); await wait();
    p.targetButtons()[2].click(); await wait();
    check('cast-errors-are-shown-on-the-picker', () => {
      assert.equal(p.message(), "This TV type isn't supported yet.");
      assert.ok(p.visible(p.d.querySelector('#picker')));
      assert.ok(!p.visible(p.d.querySelector('#now-playing')));
    });

    p = page({ sessionReply: [410, { error: EXPIRED }] });
    await wait(200);
    check('expired-code-shows-the-voice-hint', () => {
      assert.equal(p.message(), EXPIRED);
      assert.equal(p.requests.length, 1, 'nothing else is requested');
    });
    p = page({ code: null });
    await wait(200);
    check('missing-code-shows-the-voice-hint', () => {
      assert.equal(p.message(), EXPIRED);
      assert.equal(p.requests.length, 0);
    });
    p = page({ code: '../../x' });
    await wait(200);
    check('malformed-code-is-not-sent', () => {
      assert.equal(p.message(), EXPIRED);
      assert.equal(p.requests.length, 0);
    });
    console.log(passed + ' hub page checks passed.');
  } finally {
    for (const w of windows) w.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
