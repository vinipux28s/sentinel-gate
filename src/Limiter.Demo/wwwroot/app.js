import { createChart } from "./chart.js";

const $ = selector => document.querySelector(selector);
const policy = $("#policy");
const breakerForm = $("#breaker-form");
const chart = createChart($("#graph"));
const defaults = { algorithm: "Gcra", rate: 5, burst: 5, errorPercent: 50, slowPercent: 50,
  slowMs: 800, minimumCalls: 4, openSeconds: 4 };
const patterns = {
  Steady: "8 requests per second from one client",
  Burst: "32 requests at once every second from four clients",
  Spike: "100 req/s for one second, then 8 req/s for four seconds"
};
let stream, lastConfig, breaker, currentChaos = "Healthy";
let connected = false, busy = false, running = false, onlineTimer;
const text = (selector, value) => {
  const element = $(selector);
  if (element.textContent !== String(value)) element.textContent = value;
};
const selected = name => $('input[name="' + name + '"]:checked').value;
const choose = (name, value) => { $('input[name="' + name + '"][value="' + value + '"]').checked = true; };

function controls() {
  const locked = !connected || busy;
  $("#reset").disabled = locked;
  $("#policy-fields").disabled = locked || running;
  $("#presets").disabled = locked || running;
  $("#chaos").disabled = locked;
  $("#run").disabled = locked;
  for (const button of policy.querySelectorAll("button[type=submit]")) button.disabled = locked;
  policy.elements.burst.disabled = selected("algorithm") === "SlidingWindow";
}

function notice(message = "", reconnect = false) {
  text("#notice span", message);
  $("#notice").hidden = !message;
  $("#reconnect").hidden = !reconnect;
}

function status(state, message) {
  connected = state === "live";
  $("#connection").dataset.state = state;
  text("#connection span", message);
  controls();
}

function disconnect(message) {
  clearTimeout(onlineTimer);
  stream?.close();
  status("offline", "Offline");
  notice(message, true);
}

function loadConfig(config) {
  const { algorithm, rate, burst, ...thresholds } = config;
  choose("algorithm", algorithm);
  policy.elements.rate.value = rate;
  policy.elements.burst.value = burst;
  breaker = thresholds;
  text("#thresholds", breaker.errorPercent + "% · " + breaker.slowMs + " ms");
  lastConfig = config;
}

function render(snapshot) {
  const m = snapshot.metrics;
  for (const key of ["allowed", "dropped", "circuitOpen", "failed", "activeKeys"])
    text("#" + key, m[key].toLocaleString("en-US"));
  for (const key of ["p50", "p95", "p99"])
    text("#" + key, m[key] ? (m[key] < 10 ? m[key].toFixed(1) : Math.round(m[key])) + " ms" : "—");
  text("#heapMb", snapshot.heapMb.toFixed(1) + " MB");
  text("#circuit", m.circuitState === "HalfOpen" ? "Half-open" : m.circuitState);
  $("#circuit").dataset.state = m.circuitState;
  chart.update(m);
  if (running !== snapshot.running) {
    running = snapshot.running;
    $("#run").classList.toggle("running", running);
    $("#run use").setAttribute("href", "/icons.svg#" + (running ? "stop" : "play"));
    text("#run span", running ? "Stop simulation" : "Start simulation");
    text("#feedback", running ? "Simulation running" : "Simulation stopped");
    controls();
  }
  text("#timer", running ? Math.ceil((30000 - snapshot.runMs) / 1000) + "s left"
    : snapshot.runMs === 30000 ? "30s complete" : "30s max");
}

async function post(path, body) {
  const headers = { "X-Sandbox": "1" };
  if (body) headers["Content-Type"] = "application/json";
  const response = await fetch("/api/" + path, { method: "POST", headers, body: JSON.stringify(body) });
  if (response.status === 410) {
    disconnect("Your session expired. Reconnect for a fresh sandbox.");
    throw new Error("Session expired");
  }
  if (response.status === 429) throw new Error(path === "session"
    ? "All five sandboxes are busy. Try reconnecting in a minute."
    : "The sandbox safety limit was reached. Try again in a second.");
  if (response.status === 409) throw new Error("Finish the current run or probe before changing the policy.");
  if (!response.ok) throw new Error("Request failed with HTTP " + response.status + ".");
  return response;
}

async function connect() {
  stream?.close();
  clearTimeout(onlineTimer);
  notice();
  status("connecting", "Connecting");
  try {
    const { config, snapshot } = await (await post("session")).json();
    loadConfig(config);
    currentChaos = snapshot.chaos;
    choose("chaos", currentChaos);
    choose("preset", snapshot.preset);
    text("#preset-description", patterns[snapshot.preset]);
    chart.reset();
    clearLog();
    render(snapshot);
    stream = new EventSource("/api/events");
    stream.onopen = () => { clearTimeout(onlineTimer); status("live", "Live"); notice(); };
    stream.onmessage = event => render(JSON.parse(event.data));
    stream.addEventListener("expired", () => disconnect("Idle session released. Reconnect to keep experimenting."));
    stream.onerror = () => {
      status("connecting", "Reconnecting");
      if (stream.readyState === EventSource.CLOSED)
        disconnect("Telemetry unavailable. Close other sandbox tabs and reconnect.");
      else {
        clearTimeout(onlineTimer);
        onlineTimer = setTimeout(() => disconnect("Could not reconnect to the telemetry stream."), 12000);
      }
    };
  } catch (error) { disconnect(error.message); }
}

async function action(callback) {
  if (busy || !connected) return;
  busy = true;
  notice();
  controls();
  try { await callback(); }
  catch (error) { if (connected) notice(error.message); }
  finally { busy = false; controls(); }
}

async function applyPolicy(force = false) {
  const config = { algorithm: selected("algorithm"), rate: policy.elements.rate.valueAsNumber,
    burst: policy.elements.burst.valueAsNumber || lastConfig.burst, ...breaker };
  if (force || Object.keys(config).some(k => config[k] !== lastConfig[k])) {
    await post("config", config);
    window.umami?.track("policy_applied");
    lastConfig = config;
    chart.reset();
    render({ metrics: { allowed: 0, dropped: 0, failed: 0, circuitOpen: 0, activeKeys: 0, circuitState: "Closed" },
      heapMb: Number.parseFloat($("#heapMb").textContent) || 0, running: false, runMs: 0 });
  }
}

function clearLog() {
  $(".jump").hidden = true;
  $("#rows").replaceChildren();
  $("#empty").hidden = false;
  $("#clear").disabled = true;
  text("#log-count", "0");
}

function logResponse(response, time, duration, body) {
  const headers = response.headers;
  const get = name => headers.get(name) ?? "—";
  const remaining = get("X-RateLimit-Remaining");
  const cap = headers.has("X-Demo-Cap");
  const reason = { 200: "OK", 429: cap ? "Cap" : "Limit", 500: "Error", 503: "Open" }[response.status] || "";
  const row = document.createElement("button");
  row.className = "row";
  row.setAttribute("aria-haspopup", "dialog");
  for (const value of [time, response.status + " " + reason, duration + " ms",
    remaining === "—" ? "—" : remaining + " / " + get("X-RateLimit-Limit"),
    headers.has("Retry-After") ? get("Retry-After") + "s" : "—"]) {
    const cell = document.createElement("span");
    cell.textContent = value;
    row.append(cell);
  }
  row.children[1].className = "status";
  row.children[1].dataset.code = response.status;
  row.append($(".circuit-settings .icon:last-child").cloneNode(true));
  row.addEventListener("click", () => {
    text("#response-status", "POST /api/probe · " + response.status + " " + response.statusText);
    const lines = ["X-RateLimit-Limit", "X-RateLimit-Remaining", "X-RateLimit-Reset", "Retry-After",
      "X-Circuit-State", "X-Demo-Cap", "Content-Type"].filter(h => headers.has(h)).map(h => h + ": " + get(h));
    text("#response-details", lines.join("\n") + (body ? "\n\n" + body : ""));
    $("#response-dialog").showModal();
  });
  const rows = $("#rows");
  rows.prepend(row);
  if (rows.children.length > 100) rows.lastElementChild.remove();
  text("#log-count", rows.children.length);
  $("#empty").hidden = true;
  $("#clear").disabled = false;
  if (cap) notice("Probe safety cap reached. Wait a second before trying again.");
}

async function probe() {
  const time = new Date().toTimeString().slice(0, 8);
  const start = performance.now();
  const response = await fetch("/api/probe", { method: "POST", headers: { "X-Sandbox": "1" } });
  if (response.status === 410) return disconnect("Session expired. Reconnect for a fresh sandbox.");
  const body = await response.text();
  logResponse(response, time, Math.round(performance.now() - start), body);
  return response.status;
}

policy.addEventListener("submit", event => {
  event.preventDefault();
  const count = Number(event.submitter?.value ?? 1);
  action(async () => {
    if (!running) await applyPolicy();
    const results = await Promise.allSettled(Array.from({ length: count }, probe));
    const summary = new Map();
    for (const { value } of results)
      if (value) summary.set(value, (summary.get(value) ?? 0) + 1);
    text(".jump span", [...summary].map(([code, n]) => n + " × " + code).join(" · "));
    $(".jump").hidden = !summary.size;
    $(".records").scrollTop = 0;
    const failed = results.filter(r => r.status === "rejected").length;
    if (failed) throw new Error(failed + " requests could not reach the proxy.");
    text("#feedback", count + (count === 1 ? " response" : " responses") + " in request log.");
  });
});
policy.addEventListener("change", controls);
$("#run").addEventListener("click", () => {
  if (!running && !policy.reportValidity()) return;
  action(async () => {
    if (running) {
      await post("stop");
      window.umami?.track("demo_stopped");
    } else {
      await applyPolicy();
      await post("start/" + selected("preset"));
      window.umami?.track("demo_started");
    }
  });
});
$("#presets").addEventListener("change", () => text("#preset-description", patterns[selected("preset")]));
$("#chaos").addEventListener("change", () => action(async () => {
  const mode = selected("chaos");
  try { await post("chaos/" + mode); currentChaos = mode; window.umami?.track("chaos_changed"); }
  finally { choose("chaos", currentChaos); }
}));
$("#tune").addEventListener("click", () => {
  for (const [key, value] of Object.entries(breaker)) breakerForm.elements[key].value = value;
  $("#settings").showModal();
});
breakerForm.addEventListener("submit", event => {
  event.preventDefault();
  breaker = Object.fromEntries([...new FormData(breakerForm)].map(([key, value]) => [key, Number(value)]));
  text("#thresholds", breaker.errorPercent + "% · " + breaker.slowMs + " ms");
  $("#settings").close();
});
$("#guide").addEventListener("click", () => {
  $("#guide-dialog").showModal();
  window.umami?.track("guide_opened");
});
for (const close of document.querySelectorAll(".close"))
  close.addEventListener("click", () => close.closest("dialog").close());
$("#clear").addEventListener("click", clearLog);
$("#reset").addEventListener("click", () => action(async () => {
  if (running) await post("stop");
  await post("chaos/Healthy");
  currentChaos = "Healthy";
  choose("chaos", currentChaos);
  choose("preset", "Steady");
  text("#preset-description", patterns.Steady);
  loadConfig(defaults);
  await applyPolicy(true);
  clearLog();
  text("#feedback", "Sandbox reset.");
}));
$("#reconnect").addEventListener("click", connect);
window.addEventListener("pagehide", () => stream?.close());
window.addEventListener("pageshow", e => { if (e.persisted) connect(); });
connect();
