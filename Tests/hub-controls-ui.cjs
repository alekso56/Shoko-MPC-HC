// TVCAST-001 contract v2.5 (CR-14 stage 2, R44): the big Now playing screen with playback controls on the Hub.
// Implementation agents must not edit this file.
// Elements inside #now-playing: .backdrop (an <img>, the series poster), .title, .series-name, .target-name,
// .progress (role="progressbar" with aria-valuenow / aria-valuemax), .position (elapsed), .total, .state, and the
// buttons #prev, #rewind, #play-pause, #forward, #next, #stop; #back stays outside or inside, as today.
// Controls POST /api/plugin/ShokoMpc/hub/cast/control {action[, seconds]} with X-Hub-Token, then refresh the status
// at once (GET hub/cast) instead of waiting for the next poll.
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
const TARGETS = [
  { id: 'miracast', name: 'Wi-Fi Direct display', kind: 'miracast', available: true },
  { id: KONTOR, name: 'Office streamer', kind: 'cast', available: true },
];
const CONTINUE = [{ episodeId: 102, seriesId: 216, seriesTitle: 'Alpha Show', episodeTitle: 'Second Step', number: 2, positionSeconds: 300 }];
const SERIES = [{ id: 216, title: 'Alpha Show', poster: true }];
const DETAIL = { id: 216, title: 'Alpha Show', poster: true, nextEpisodeId: 102, episodes: [
  { id: 101, title: 'Beginnings', number: 1, type: 'episode', watched: true, positionSeconds: 0, playable: true },
  { id: 102, title: 'Second Step', number: 2, type: 'episode', watched: false, positionSeconds: 300, playable: true },
  { id: 103, title: 'Not Downloaded', number: 3, type: 'episode', watched: false, positionSeconds: 0, playable: false },
  { id: 150, title: 'Two Part Special', number: 1, type: 'special', watched: false, positionSeconds: 0, playable: true },
] };

const windows = [];
function page({ controlReply, pollMs = 10000 } = {}) {
  const dom = new JSDOM(html.replace(/<script[^>]*src="[^"]*hub\.js"[^>]*>\s*<\/script>/, ''), {
    url: 'http://shoko-lan.test:8111' + BASE + '?code=' + CODE, runScripts: 'dangerously', pretendToBeVisual: true,
  });
  const w = dom.window;
  windows.push(w);
  w.HUB_POLL_MS = pollMs;
  w.HTMLElement.prototype.scrollIntoView = () => {};
  w.URL.createObjectURL = () => 'blob:poster-216';
  const requests = [];
  let agent = { state: 'idle' };
  w.fetch = async (url, options = {}) => {
    const method = (options.method || 'GET').toUpperCase();
    const headers = new Headers(options.headers || {});
    requests.push({ url, method, body: options.body, token: headers.get('X-Hub-Token') });
    const reply = (status, body) => ({ ok: status >= 200 && status < 300, status, json: async () => body,
      blob: async () => new w.Blob(['img']) });
    if (url === BASE + 'session' && method === 'POST') return reply(200, { token: TOKEN });
    if (headers.get('X-Hub-Token') !== TOKEN) return reply(401, { error: 'expired' });
    if (url === BASE + 'continue') return reply(200, CONTINUE);
    if (url.startsWith(BASE + 'series?')) return reply(200, { total: 1, offset: 0, items: SERIES });
    if (url === BASE + 'series/216') return reply(200, DETAIL);
    if (url === BASE + 'poster/216') return reply(200, null);
    if (url === BASE + 'targets') return reply(200, TARGETS);
    if (url === BASE + 'cast' && method === 'POST') {
      const body = JSON.parse(options.body);
      const title = DETAIL.episodes.find(e => e.id === body.episodeId).title;
      agent = { state: 'playing', title, positionSeconds: 61, durationSeconds: 1420, paused: false, target: body.targetId };
      return reply(202, { state: 'connecting' });
    }
    if (url === BASE + 'cast' && method === 'GET') return reply(200, agent);
    if (url === BASE + 'cast' && method === 'DELETE') { agent = { state: 'idle' }; return reply(202, { state: 'stopping' }); }
    if (url === BASE + 'cast/control' && method === 'POST') {
      if (controlReply) return reply(...controlReply);
      const body = JSON.parse(options.body);
      if (body.action === 'pause') agent = { ...agent, paused: true };
      if (body.action === 'resume') agent = { ...agent, paused: false };
      if (body.action === 'skip') agent = { ...agent, positionSeconds: Math.max(0, agent.positionSeconds + body.seconds) };
      return reply(202, agent);
    }
    return reply(404, { error: 'unexpected request ' + method + ' ' + url });
  };
  w.eval(source);
  const d = w.document;
  const now = () => d.querySelector('#now-playing');
  return {
    w, d, requests, now,
    q: sel => now().querySelector(sel) || d.querySelector(sel),
    setAgent: value => { agent = value; },
    calls: (url, method = 'GET') => requests.filter(r => r.url === url && r.method === method),
    controls: () => requests.filter(r => r.url === BASE + 'cast/control').map(r => JSON.parse(r.body)),
    message: () => (d.querySelector('#message')?.textContent || '').trim(),
    visible: el => !!el && !el.hidden && !el.closest('[hidden]'),
  };
}
const wait = (ms = 120) => new Promise(resolve => setTimeout(resolve, ms));
let passed = 0;
function check(label, fn) { fn(); console.log('PASS: ' + label); passed++; }
const px = value => parseFloat(value) || 0;

async function playFromSeries(p, episodeIndex) {
  p.d.querySelector('#series .series').click(); await wait();
  [...p.d.querySelectorAll('#series-view .episode')][episodeIndex].click(); await wait();
  [...p.d.querySelectorAll('#picker .target')][1].click(); await wait(200);
}

(async () => {
  try {
    let p = page();
    await wait(250);
    await playFromSeries(p, 1);
    check('now-playing-shows-title-series-and-tv', () => {
      assert.ok(p.visible(p.now()));
      assert.match(p.q('.title').textContent, /Second Step/);
      assert.match(p.q('.series-name').textContent, /Alpha Show/);
      assert.match(p.q('.target-name').textContent, /Office streamer/);
    });
    check('poster-fills-the-background', () => {
      const backdrop = p.now().querySelector('.backdrop');
      assert.ok(backdrop, 'a .backdrop element');
      assert.equal(backdrop.tagName, 'IMG');
      assert.equal(backdrop.getAttribute('src'), 'blob:poster-216');
      assert.equal(backdrop.getAttribute('alt'), '');
    });
    check('progress-bar-and-times', () => {
      const bar = p.q('.progress');
      assert.equal(bar.getAttribute('role'), 'progressbar');
      assert.equal(bar.getAttribute('aria-valuenow'), '61');
      assert.equal(bar.getAttribute('aria-valuemax'), '1420');
      assert.match(p.q('.position').textContent, /1:01/);
      assert.match(p.q('.total').textContent, /23:40/);
    });
    check('controls-are-big', () => {
      const style = id => p.w.getComputedStyle(p.d.querySelector(id));
      for (const id of ['#prev', '#rewind', '#forward', '#next']) {
        assert.ok(px(style(id).minWidth) >= 96 && px(style(id).minHeight) >= 96, id + ' is at least 96 px');
      }
      assert.ok(px(style('#play-pause').minWidth) >= 120 && px(style('#play-pause').minHeight) >= 120, 'play/pause is at least 120 px');
      assert.ok(px(p.w.getComputedStyle(p.q('.title')).fontSize) >= 40, 'title at least 40 px');
      for (const id of ['#prev', '#rewind', '#play-pause', '#forward', '#next', '#stop']) {
        const button = p.d.querySelector(id);
        assert.equal(button.tagName, 'BUTTON');
        assert.ok(button.getAttribute('aria-label'), id + ' has an aria-label');
      }
    });

    p.d.querySelector('#play-pause').click();
    check('pause-shows-busy-at-once', () => {
      const button = p.d.querySelector('#play-pause');
      assert.ok(button.disabled || button.getAttribute('aria-busy') === 'true');
    });
    await wait();
    check('pause-sends-the-command-and-shows-paused', () => {
      assert.deepEqual(p.controls(), [{ action: 'pause' }]);
      assert.equal(p.calls(BASE + 'cast/control', 'POST')[0].token, '' + 'f'.repeat(64));
      const button = p.d.querySelector('#play-pause');
      assert.ok(!button.disabled && button.getAttribute('aria-busy') !== 'true');
      assert.equal(button.getAttribute('aria-label'), 'Resume');
      assert.ok(p.now().classList.contains('paused'));
      assert.match(p.q('.state').textContent, /Paused/);
    });
    check('status-refreshes-right-after-a-control', () => {
      const posts = p.requests.findIndex(r => r.url === BASE + 'cast/control');
      assert.ok(p.requests.slice(posts + 1).some(r => r.url === BASE + 'cast' && r.method === 'GET'));
    });
    p.d.querySelector('#play-pause').click(); await wait();
    check('resume-sends-resume', () => {
      assert.deepEqual(p.controls().at(-1), { action: 'resume' });
      assert.equal(p.d.querySelector('#play-pause').getAttribute('aria-label'), 'Pause');
      assert.ok(!p.now().classList.contains('paused'));
    });
    p.d.querySelector('#rewind').click(); await wait();
    p.d.querySelector('#forward').click(); await wait();
    check('rewind-10-and-forward-30', () => {
      assert.deepEqual(p.controls().slice(-2), [{ action: 'skip', seconds: -10 }, { action: 'skip', seconds: 30 }]);
      assert.match(p.q('.position').textContent, /1:21/);
    });

    check('previous-and-next-follow-the-playable-episodes', () => {
      assert.ok(!p.d.querySelector('#prev').disabled);
      assert.ok(!p.d.querySelector('#next').disabled);
    });
    p.d.querySelector('#next').click(); await wait(200);
    check('next-skips-unplayable-and-keeps-the-tv', () => {
      const casts = p.calls(BASE + 'cast', 'POST').map(r => JSON.parse(r.body));
      assert.deepEqual(casts.at(-1), { episodeId: 150, targetId: KONTOR });
      assert.match(p.q('.title').textContent, /Two Part Special/);
      assert.ok(p.d.querySelector('#next').disabled, 'no episode after the last one');
      assert.ok(!p.d.querySelector('#prev').disabled);
    });
    p.d.querySelector('#prev').click(); await wait(200);
    p.d.querySelector('#prev').click(); await wait(200);
    check('previous-goes-back-and-stops-at-the-first', () => {
      const casts = p.calls(BASE + 'cast', 'POST').map(r => JSON.parse(r.body)).slice(-2);
      assert.deepEqual(casts, [{ episodeId: 102, targetId: KONTOR }, { episodeId: 101, targetId: KONTOR }]);
      assert.ok(p.d.querySelector('#prev').disabled);
    });

    p = page();
    await wait(250);
    p.d.querySelector('#continue .episode').click(); await wait();
    [...p.d.querySelectorAll('#picker .target')][1].click(); await wait(250);
    check('continue-watching-also-gets-neighbours', () => {
      assert.ok(p.calls(BASE + 'series/216').length >= 1);
      assert.ok(!p.d.querySelector('#prev').disabled && !p.d.querySelector('#next').disabled);
      assert.match(p.q('.series-name').textContent, /Alpha Show/);
    });

    p = page({ controlReply: [409, { error: 'Nothing is playing.' }] });
    await wait(250);
    await playFromSeries(p, 0);
    p.d.querySelector('#play-pause').click(); await wait();
    check('control-errors-are-shown', () => {
      assert.equal(p.message(), 'Nothing is playing.');
      assert.ok(!p.d.querySelector('#play-pause').disabled);
    });
    p = page({ controlReply: [400, { error: "This TV can't do that." }] });
    await wait(250);
    await playFromSeries(p, 0);
    p.d.querySelector('#forward').click(); await wait();
    check('unsupported-control-is-shown', () => {
      assert.equal(p.message(), "This TV can't do that.");
    });
    console.log(passed + ' hub control checks passed.');
  } finally {
    for (const w of windows) w.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
