// TVCAST-001 contract v2.7 (CR-16 stage 2, R48-R50): timeline seek, skip the opening, Back stops.
// Implementation agents must not edit this file.
// - .progress is a touch target (min-height >= 48 px). A click on it seeks to
//   (clientX - rect.left) / rect.width of the duration, clamped to 0 ... duration, rounded to 0.1 s:
//   POST hub/cast/control {action: "seek", positionSeconds}. Nothing happens while durationSeconds is unknown.
//   (Drag support may use pointer events; a plain tap must send exactly one seek.)
// - #middle is the tap area in the middle of Now playing (it contains no control buttons). While status.opening is
//   set and positionSeconds < opening.endSeconds - 2, #skip-opening (inside #middle) is visible with
//   "Skip opening", and a click anywhere in #middle seeks to opening.endSeconds. Otherwise #skip-opening is hidden
//   and a click in #middle sends nothing.
// - On Now playing, #back stops the cast (DELETE hub/cast) and returns to the view before the TV picker (the
//   episode list, or home for a Continue watching item). #stop keeps Now playing as today.
const { JSDOM } = require('jsdom');
const fs = require('fs');
const path = require('path');
const assert = require('node:assert/strict');
const html = fs.readFileSync(path.join(__dirname, '../ShokoMpc/Web/hub.html'), 'utf8');
const source = fs.readFileSync(path.join(__dirname, '../ShokoMpc/Web/hub.js'), 'utf8');
const BASE = '/api/plugin/ShokoMpc/hub/';
const TOKEN = 'f'.repeat(64);
const KONTOR = 'cast:uuid:00000000-0000-4000-8000-000000000001';
const TARGETS = [{ id: KONTOR, name: 'Office streamer', kind: 'cast', available: true }];
const CONTINUE = [{ episodeId: 102, seriesId: 216, seriesTitle: 'Alpha Show', episodeTitle: 'Second Step', number: 2, positionSeconds: 61 }];
const DETAIL = { id: 216, title: 'Alpha Show', poster: false, nextEpisodeId: 102, episodes: [
  { id: 101, title: 'Beginnings', number: 1, type: 'episode', watched: true, positionSeconds: 0, playable: true },
  { id: 102, title: 'Second Step', number: 2, type: 'episode', watched: false, positionSeconds: 61, playable: true },
] };

const windows = [];
function page(initial) {
  const dom = new JSDOM(html.replace(/<script[^>]*src="[^"]*hub\.js"[^>]*>\s*<\/script>/, ''), {
    url: 'http://shoko-lan.test:8111' + BASE + '?code=' + 'c'.repeat(32), runScripts: 'dangerously', pretendToBeVisual: true,
  });
  const w = dom.window;
  windows.push(w);
  w.HUB_POLL_MS = 10000;
  w.HTMLElement.prototype.scrollIntoView = () => {};
  w.URL.createObjectURL = () => 'blob:x';
  const requests = [];
  let agent = { state: 'idle' };
  w.fetch = async (url, options = {}) => {
    const method = (options.method || 'GET').toUpperCase();
    const headers = new Headers(options.headers || {});
    requests.push({ url, method, body: options.body });
    const reply = (status, body) => ({ ok: status >= 200 && status < 300, status, json: async () => body, blob: async () => new w.Blob(['x']) });
    if (url === BASE + 'session') return reply(200, { token: TOKEN });
    if (headers.get('X-Hub-Token') !== TOKEN) return reply(401, { error: 'expired' });
    if (url === BASE + 'continue') return reply(200, CONTINUE);
    if (url.startsWith(BASE + 'series?')) return reply(200, { total: 1, offset: 0, items: [{ id: 216, title: 'Alpha Show', poster: false }] });
    if (url === BASE + 'series/216') return reply(200, DETAIL);
    if (url === BASE + 'targets') return reply(200, TARGETS);
    if (url === BASE + 'cast' && method === 'POST') { agent = { ...initial, target: KONTOR }; return reply(202, { state: 'connecting' }); }
    if (url === BASE + 'cast' && method === 'GET') return reply(200, agent);
    if (url === BASE + 'cast' && method === 'DELETE') { agent = { state: 'idle' }; return reply(202, { state: 'stopping' }); }
    if (url === BASE + 'cast/control' && method === 'POST') {
      const body = JSON.parse(options.body);
      if (body.action === 'seek') agent = { ...agent, positionSeconds: body.positionSeconds };
      return reply(202, agent);
    }
    return reply(404, { error: 'unexpected ' + method + ' ' + url });
  };
  w.eval(source);
  const d = w.document;
  return {
    w, d,
    seeks: () => requests.filter(r => r.url === BASE + 'cast/control').map(r => JSON.parse(r.body)),
    deletes: () => requests.filter(r => r.url === BASE + 'cast' && r.method === 'DELETE').length,
    visible: el => !!el && !el.hidden && !el.closest('[hidden]'),
    setAgent: value => { agent = value; },
  };
}
const wait = (ms = 150) => new Promise(resolve => setTimeout(resolve, ms));
let passed = 0;
function check(label, fn) { fn(); console.log('PASS: ' + label); passed++; }

async function play(p, fromContinue = false) {
  await wait(250);
  if (fromContinue) {
    p.d.querySelector('#continue .episode').click();
  } else {
    p.d.querySelector('#series .series').click(); await wait();
    [...p.d.querySelectorAll('#series-view .episode')][1].click();
  }
  await wait();
  p.d.querySelector('#picker .target').click(); await wait(250);
}

function tapProgress(p, clientX) {
  const bar = p.d.querySelector('#now-playing .progress');
  bar.getBoundingClientRect = () => ({ left: 100, right: 900, width: 800, top: 300, bottom: 348, height: 48, x: 100, y: 300 });
  bar.dispatchEvent(new p.w.MouseEvent('click', { bubbles: true, clientX, clientY: 320 }));
}

(async () => {
  try {
    const playing = { state: 'playing', title: 'Second Step', positionSeconds: 61, durationSeconds: 1420, paused: false,
                      opening: { startSeconds: 144, endSeconds: 234 } };
    let p = page(playing);
    await play(p);
    check('progress-bar-is-a-big-touch-target', () => {
      const style = p.w.getComputedStyle(p.d.querySelector('#now-playing .progress'));
      assert.ok((parseFloat(style.minHeight) || 0) >= 48, 'min-height >= 48 px');
    });
    tapProgress(p, 700);
    await wait();
    check('tapping-the-timeline-seeks-there', () => {
      assert.deepEqual(p.seeks(), [{ action: 'seek', positionSeconds: 1065 }]);
    });
    tapProgress(p, 40);
    await wait();
    tapProgress(p, 2000);
    await wait();
    check('timeline-taps-are-clamped', () => {
      assert.deepEqual(p.seeks().slice(-2), [{ action: 'seek', positionSeconds: 0 }, { action: 'seek', positionSeconds: 1420 }]);
    });

    p = page(playing);
    await play(p);
    check('skip-opening-hint-before-the-opening-ends', () => {
      const hint = p.d.querySelector('#middle #skip-opening');
      assert.ok(hint, '#skip-opening inside #middle');
      assert.ok(p.visible(hint));
      assert.match(hint.textContent, /Skip opening/);
      assert.equal(p.d.querySelector('#middle').querySelector('button#play-pause, button#prev, button#next, button#stop'), null);
    });
    p.d.querySelector('#middle').click(); await wait();
    check('tapping-the-middle-skips-to-the-end-of-the-opening', () => {
      assert.deepEqual(p.seeks(), [{ action: 'seek', positionSeconds: 234 }]);
      assert.ok(!p.visible(p.d.querySelector('#skip-opening')), 'the hint goes away after the skip');
    });
    p.d.querySelector('#middle').click(); await wait();
    check('after-the-opening-the-middle-does-nothing', () => {
      assert.equal(p.seeks().length, 1);
    });
    const seeksBeforeButton = p.seeks().length;
    p.d.querySelector('#play-pause').click(); await wait();
    check('buttons-do-not-trigger-the-skip', () => {
      assert.ok(!p.seeks().slice(seeksBeforeButton).some(s => s.action === 'seek'));
    });

    p = page({ ...playing, opening: null });
    await play(p);
    p.d.querySelector('#middle').click(); await wait();
    check('no-opening-no-hint-no-skip', () => {
      assert.ok(!p.visible(p.d.querySelector('#skip-opening')));
      assert.deepEqual(p.seeks(), []);
    });

    p = page({ ...playing, durationSeconds: undefined });
    await play(p);
    tapProgress(p, 500); await wait();
    check('no-timeline-seek-without-a-duration', () => {
      assert.deepEqual(p.seeks().filter(s => s.action === 'seek' && s.positionSeconds !== 234), []);
    });

    p = page(playing);
    await play(p);
    p.d.querySelector('#back').click(); await wait();
    check('back-stops-and-returns-to-the-episode-list', () => {
      assert.equal(p.deletes(), 1);
      assert.ok(p.visible(p.d.querySelector('#series-view')));
      assert.ok(!p.visible(p.d.querySelector('#now-playing')));
    });

    p = page(playing);
    await play(p, true);
    p.d.querySelector('#back').click(); await wait();
    check('back-from-continue-watching-stops-and-goes-home', () => {
      assert.equal(p.deletes(), 1);
      assert.ok(p.visible(p.d.querySelector('#home')));
    });

    p = page(playing);
    await play(p);
    p.d.querySelector('#stop').click(); await wait();
    check('stop-keeps-now-playing', () => {
      assert.equal(p.deletes(), 1);
      assert.ok(p.visible(p.d.querySelector('#now-playing')));
    });
    console.log(passed + ' hub seek checks passed.');
  } finally {
    for (const w of windows) w.close();
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
