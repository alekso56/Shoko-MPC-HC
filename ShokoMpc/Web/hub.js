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
  const stop = byId("stop");
  const position = nowPlaying.querySelector(".position");
  const state = nowPlaying.querySelector(".state");
  const previousViews = [];
  let view;
  let viewRevision = 0;
  let token = null;
  let rememberedTarget = null;
  let stopPolling = null;
  let startingCast = false;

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
      const control = button(label + " · " + episode.title, "episode", () => openPicker(episode));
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

  async function openPicker(episode) {
    const revision = ++viewRevision;
    const availableTargets = await (await request("targets")).json();
    if (revision !== viewRevision) return;

    targets.replaceChildren(...availableTargets.map(target => {
      const label = target.name + (target.available ? "" : " (asleep)");
      const control = button(label, "target", () => castEpisode(episode, target));
      control.dataset.targetId = target.id;
      control.classList.toggle("selected", target.id === rememberedTarget);
      return control;
    }));
    if (!availableTargets.length) targets.textContent = "No TVs were found.";
    visit(picker);
  }

  async function castEpisode(episode, target) {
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

      const reply = await request("cast", { method: "POST", payload: { episodeId: episode.id, targetId: target.id } });
      if (reply.status !== 202) throw new Error("Shoko couldn't start the cast.");
      if (revision !== viewRevision) return;
      nowPlaying.querySelector(".title").textContent = episode.title;
      nowPlaying.querySelector(".target-name").textContent = target.name;
      position.textContent = formatTime(episode.positionSeconds || 0);
      state.textContent = "Connecting…";
      stop.disabled = false;
      visit(nowPlaying);
      pollCast();
    } finally {
      startingCast = false;
    }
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
        if (Number.isFinite(status.positionSeconds) && status.positionSeconds >= 0) {
          position.textContent = formatTime(status.positionSeconds);
        }
        if (status.state === "idle" || status.state === "error") {
          state.textContent = status.error || "The cast has ended.";
          stop.disabled = true;
          stopPolling();
          return;
        }
        state.textContent = { connecting: "Connecting…", playing: "Playing", stopping: "Stopping…" }[status.state];
      } catch (error) {
        if (active || !token) message.textContent = error.message;
      }
      if (active) timer = window.setTimeout(poll, window.HUB_POLL_MS || 5000);
    }

    void poll();
  }

  stop.addEventListener("click", () => void run(async () => {
    message.textContent = "";
    const revision = viewRevision;
    stop.disabled = true;
    stopPolling?.();
    try {
      await request("cast", { method: "DELETE" });
      if (revision === viewRevision) state.textContent = "Stopped.";
    } catch (error) {
      if (revision === viewRevision && token) {
        stop.disabled = false;
        pollCast();
      }
      throw error;
    }
  }));

  async function loadPoster(image) {
    const reply = await request("poster/" + image.dataset.seriesId);
    const url = URL.createObjectURL(await reply.blob());
    image.addEventListener("load", () => URL.revokeObjectURL(url), { once: true });
    image.addEventListener("error", () => URL.revokeObjectURL(url), { once: true });
    image.src = url;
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
      const control = button(item.seriesTitle, "episode", () => openPicker(episode));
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
