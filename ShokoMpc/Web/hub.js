(() => {
  "use strict";

  const base = "/api/plugin/ShokoMpc/hub/";
  const expired = 'This link has expired. Say "Hey Google, anime" again.';
  const targetKey = "shoko-hub-target";
  const byId = id => document.getElementById(id);
  const message = byId("message");
  const home = byId("home");
  const series = byId("series");
  const seriesView = byId("series-view");
  const picker = byId("picker");
  const targets = byId("targets");
  const nowPlaying = byId("now-playing");
  const back = byId("back");
  const header = back.parentElement;
  const backdrop = nowPlaying.querySelector(".backdrop");
  const prev = byId("prev");
  const rewind = byId("rewind");
  const playPause = byId("play-pause");
  const forward = byId("forward");
  const next = byId("next");
  const stop = byId("stop");
  const progress = nowPlaying.querySelector(".progress");
  const progressFill = nowPlaying.querySelector(".progress-fill");
  const position = nowPlaying.querySelector(".position");
  const total = nowPlaying.querySelector(".total");
  const state = nowPlaying.querySelector(".state");
  const previousViews = [];
  const posters = new Map();
  let view;
  let viewRevision = 0;
  let token = null;
  let rememberedTarget = null;
  let stopPolling = null;
  let startingCast = false;
  let playback;
  let playbackBusy = false;

  async function request(path, { method = "GET", payload } = {}) {
    const headers = {};
    if (path !== "session") {
      if (!token) throw new Error(expired);
      headers["X-Hub-Token"] = token;
    }
    if (payload !== undefined) headers["Content-Type"] = "application/json";

    let response;
    try {
      response = await fetch(base + path, {
        method, headers, credentials: "omit",
        body: payload === undefined ? undefined : JSON.stringify(payload)
      });
    } catch {
      throw new Error("Couldn't connect to Shoko.");
    }

    if (response.status === 401) {
      token = null;
      stopPolling?.();
      throw new Error(expired);
    }
    if (!response.ok) {
      let reply;
      try {
        reply = await response.json();
      } catch {
        throw new Error("Shoko couldn't complete the request.");
      }
      throw new Error(reply?.error || "Shoko couldn't complete the request.");
    }
    return response;
  }

  async function run(action) {
    try {
      await action();
    } catch (error) {
      message.textContent = error.message;
    }
  }

  function button(text, className, action) {
    const control = document.createElement("button");
    control.type = "button";
    control.textContent = text;
    control.className = className;
    control.addEventListener("click", () => {
      message.textContent = "";
      void run(action);
    });
    return control;
  }

  function activate(next) {
    stopPolling?.();
    if (view) view.hidden = true;
    view = next;
    view.hidden = false;
    ++viewRevision;
    const showingNowPlaying = view === nowPlaying;
    byId("hub").classList.toggle("showing-now-playing", showingNowPlaying);
    (showingNowPlaying ? stop.parentElement : header).append(back);
    back.hidden = previousViews.length === 0;
  }

  function visit(next) {
    previousViews.push(view);
    activate(next);
    next.scrollTop = 0;
  }

  back.addEventListener("click", () => {
    if (previousViews.length) {
      message.textContent = "";
      activate(previousViews.pop());
    }
  });

  function formatTime(seconds) {
    const total = Math.floor(seconds);
    const hours = Math.floor(total / 3600);
    const minutes = Math.floor(total / 60);
    const remainder = String(total % 60).padStart(2, "0");
    if (!hours) return `${minutes}:${remainder}`;
    return `${hours}:${String(minutes % 60).padStart(2, "0")}:${remainder}`;
  }

  function mark(control, text) {
    const label = document.createElement("span");
    label.className = "mark";
    label.textContent = text;
    control.append(label);
  }

  async function openSeries(id) {
    const revision = ++viewRevision;
    const detail = await (await request("series/" + id)).json();
    if (revision !== viewRevision) return;

    seriesView.querySelector("h1").textContent = detail.title;
    const controls = detail.episodes.map(episode => {
      const label = episode.type === "episode" ? episode.number : episode.type + " " + episode.number;
      const control = button(label + " · " + episode.title, "episode", () => openPicker(episode, detail.id, detail));
      control.disabled = !episode.playable;
      if (episode.watched) {
        control.classList.add("watched");
        mark(control, "Watched");
      }
      if (episode.id === detail.nextEpisodeId) {
        control.classList.add("next");
        mark(control, "Up next");
      }
      if (!episode.playable) mark(control, "No file");
      return control;
    });
    const episodes = byId("episodes");
    episodes.replaceChildren(...controls);
    if (!controls.length) episodes.textContent = "No episodes are available.";
    visit(seriesView);
  }

  async function openPicker(episode, seriesId, detail) {
    const revision = ++viewRevision;
    const availableTargets = await (await request("targets")).json();
    if (revision !== viewRevision) return;

    targets.replaceChildren(...availableTargets.map(target => {
      const label = target.name + (target.available ? "" : " (asleep)");
      const control = button(label, "target", () => castEpisode(episode, target, seriesId, detail));
      control.dataset.targetId = target.id;
      control.classList.toggle("selected", target.id === rememberedTarget);
      return control;
    }));
    if (!availableTargets.length) targets.textContent = "No TVs were found.";
    visit(picker);
  }

  async function postCast(episode, target) {
    const reply = await request("cast", { method: "POST", payload: { episodeId: episode.id, targetId: target.id } });
    if (reply.status !== 202) throw new Error("Shoko couldn't start the cast.");
  }

  async function castEpisode(episode, target, seriesId, detail) {
    if (startingCast) return;
    startingCast = true;
    const revision = viewRevision;
    try {
      rememberedTarget = target.id;
      for (const control of targets.querySelectorAll(".target")) {
        control.classList.toggle("selected", control.dataset.targetId === target.id);
      }
      try {
        localStorage.setItem(targetKey, target.id);
      } catch {
        message.textContent = "Couldn't remember this TV after closing the page.";
      }

      detail ??= await (await request("series/" + seriesId)).json();
      if (revision !== viewRevision) return;
      await postCast(episode, target);
      if (revision !== viewRevision) return;

      backdrop.hidden = true;
      backdrop.removeAttribute("src");
      showCast(episode, target, detail);
      visit(nowPlaying);
      pollCast();
      if (detail.poster) {
        const castView = viewRevision;
        void run(async () => {
          const url = await posterUrl(seriesId);
          if (castView !== viewRevision) return;
          backdrop.src = url;
          backdrop.hidden = false;
        });
      }
    } finally {
      startingCast = false;
    }
  }

  function showCast(episode, target, detail) {
    const playable = detail.episodes.filter(item => item.playable);
    const index = playable.findIndex(item => item.id === episode.id);
    playback = {
      target, detail, positionSeconds: episode.positionSeconds || 0,
      previous: playable[index - 1],
      next: index >= 0 ? playable[index + 1] : undefined
    };
    nowPlaying.querySelector(".title").textContent = episode.title;
    nowPlaying.querySelector(".series-name").textContent = detail.title;
    nowPlaying.querySelector(".target-name").textContent = target.name;
    renderStatus({ state: "connecting" });
  }

  function updatePlaybackControls() {
    const canControl = playback.state === "playing" && !playbackBusy;
    prev.disabled = playbackBusy || !playback.previous;
    next.disabled = playbackBusy || !playback.next;
    playPause.disabled = rewind.disabled = forward.disabled = !canControl;
    stop.disabled = playbackBusy || !["playing", "connecting"].includes(playback.state);
    back.disabled = playbackBusy;
  }

  function renderStatus(status) {
    playback.state = status.state;
    playback.paused = status.state === "playing" && status.paused === true;
    if (Number.isFinite(status.positionSeconds) && status.positionSeconds >= 0) {
      playback.positionSeconds = status.positionSeconds;
    }
    const elapsed = Math.floor(playback.positionSeconds);
    const duration = Number.isFinite(status.durationSeconds) ? Math.floor(status.durationSeconds) : 0;
    position.textContent = formatTime(elapsed);
    total.textContent = duration > 0 ? formatTime(duration) : "—";
    if (duration > 0) {
      progress.setAttribute("aria-valuenow", Math.min(elapsed, duration));
      progress.setAttribute("aria-valuemax", duration);
      progress.setAttribute("aria-valuetext", position.textContent + " of " + total.textContent);
    } else {
      progress.removeAttribute("aria-valuenow");
      progress.removeAttribute("aria-valuemax");
      progress.removeAttribute("aria-valuetext");
    }
    progressFill.style.width = duration > 0 ? Math.min(100, elapsed * 100 / duration) + "%" : "0";

    nowPlaying.classList.toggle("paused", playback.paused);
    playPause.setAttribute("aria-label", playback.paused ? "Resume" : "Pause");
    const stateText = {
      idle: playback.stopped ? "Stopped." : status.error || "The cast has ended.",
      error: status.error || "The cast has ended.",
      connecting: "Connecting…",
      playing: playback.paused ? "Paused" : "Playing",
      stopping: "Stopping…"
    };
    const label = stateText[status.state];
    if (state.textContent !== label) state.textContent = label;
    updatePlaybackControls();
  }

  function pollCast() {
    let timer;
    let active = true;
    stopPolling = () => {
      active = false;
      window.clearTimeout(timer);
      stopPolling = null;
    };

    async function poll() {
      try {
        const status = await (await request("cast")).json();
        if (!active) return;
        renderStatus(status);
        if (status.state === "idle" || status.state === "error") {
          stopPolling();
          return;
        }
      } catch (error) {
        if (active || !token) message.textContent = error.message;
      }
      if (active) timer = window.setTimeout(poll, window.HUB_POLL_MS || 5000);
    }

    void poll();
  }

  function playbackAction(control, action) {
    control.addEventListener("click", () => void run(async () => {
      message.textContent = "";
      playbackBusy = true;
      control.setAttribute("aria-busy", "true");
      updatePlaybackControls();
      stopPolling?.();
      try {
        await action();
      } finally {
        playbackBusy = false;
        control.removeAttribute("aria-busy");
        updatePlaybackControls();
        if (token) pollCast();
      }
    }));
  }

  async function sendControl(payload) {
    const reply = await request("cast/control", { method: "POST", payload });
    renderStatus(await reply.json());
  }

  async function castNeighbour(episode) {
    const { target, detail } = playback;
    await postCast(episode, target);
    showCast(episode, target, detail);
  }

  playbackAction(prev, () => castNeighbour(playback.previous));
  playbackAction(next, () => castNeighbour(playback.next));
  playbackAction(rewind, () => sendControl({ action: "skip", seconds: -10 }));
  playbackAction(forward, () => sendControl({ action: "skip", seconds: 30 }));
  playbackAction(playPause, () => sendControl({ action: playback.paused ? "resume" : "pause" }));
  playbackAction(stop, async () => {
    await request("cast", { method: "DELETE" });
    playback.stopped = true;
    renderStatus({ state: "idle" });
  });

  function posterUrl(id) {
    if (!posters.has(id)) {
      // The grid and backdrop can both use this URL for the lifetime of the page.
      const pending = request("poster/" + id)
        .then(reply => reply.blob())
        .then(blob => URL.createObjectURL(blob))
        .catch(error => {
          posters.delete(id);
          throw error;
        });
      posters.set(id, pending);
    }
    return posters.get(id);
  }

  async function loadPoster(image) {
    image.src = await posterUrl(Number(image.dataset.seriesId));
  }

  const posterObserver = typeof IntersectionObserver === "function"
    ? new IntersectionObserver(entries => {
        for (const entry of entries) {
          if (!entry.isIntersecting) continue;
          posterObserver.unobserve(entry.target);
          void run(() => loadPoster(entry.target));
        }
      }, { root: home, rootMargin: "240px" })
    : null;

  function seriesButton(item) {
    const control = button(item.title, "series", () => openSeries(item.id));
    control.dataset.title = item.title;
    if (item.poster) {
      const image = document.createElement("img");
      image.alt = "";
      image.dataset.seriesId = item.id;
      control.prepend(image);
      if (posterObserver) posterObserver.observe(image);
      else void run(() => loadPoster(image));
    }
    return control;
  }

  async function loadHome() {
    const items = await (await request("continue")).json();
    const list = byId("continue");
    for (const item of items) {
      const episode = { id: item.episodeId, title: item.episodeTitle, positionSeconds: item.positionSeconds };
      const control = button(item.seriesTitle, "episode", () => openPicker(episode, item.seriesId));
      mark(control, item.episodeTitle + " · " + formatTime(item.positionSeconds));
      list.append(control);
    }
    if (!items.length) list.textContent = "No episodes in progress.";

    activate(home);
    const letters = byId("letters");
    for (const letter of "ABCDEFGHIJKLMNOPQRSTUVWXYZ") {
      letters.append(button(letter, "", () => {
        const match = Array.from(series.children).find(control => control.dataset.title.toUpperCase().startsWith(letter));
        match?.scrollIntoView({ block: "start" });
      }));
    }

    let offset = 0;
    while (token) {
      const page = await (await request("series?offset=" + offset + "&limit=100")).json();
      series.append(...page.items.map(seriesButton));
      offset += page.items.length;
      if (offset >= page.total || page.items.length === 0) break;
    }
    if (!series.children.length) series.textContent = "No series are available.";
  }

  void run(async () => {
    const code = new URLSearchParams(window.location.search).get("code");
    if (!code || code.length !== 32 || /[^0-9a-f]/.test(code)) throw new Error(expired);

    try {
      const reply = await request("session", { method: "POST", payload: { code } });
      token = (await reply.json()).token;
    } finally {
      window.history.replaceState(null, "", window.location.pathname);
    }

    try {
      rememberedTarget = localStorage.getItem(targetKey);
    } catch {
      message.textContent = "Couldn't read the last TV used on this Hub.";
    }
    await loadHome();
  });
})();
