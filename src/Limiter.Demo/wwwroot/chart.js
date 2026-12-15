const series = [
  ["allowed", "Allowed", "#66e5c1"],
  ["dropped", "Rate limited", "#f4ba62"],
  ["circuitOpen", "Circuit open", "#fb818c"],
  ["failed", "Errors", "#b69af7"]
];
const rollingMs = 1000;
const windowMs = 30000;

export function createChart(container) {
  const canvas = container.querySelector("canvas");
  const ctx = canvas.getContext("2d");
  const tooltip = container.querySelector(".tooltip");
  const waiting = container.querySelector(".waiting");
  const history = [];
  let pointer = null;

  function update(metrics) {
    const time = performance.now();
    const counts = series.map(([key]) => metrics[key]);
    const last = history.at(-1);
    if (last && counts.some((n, i) => n < last.counts[i])) history.length = 0;
    while (history.length && history[0].time < time - windowMs - rollingMs) history.shift();
    const origin = history.findLast(item => item.time <= time - rollingMs + 20) ?? history[0];
    const rates = counts.map((n, i) => origin ? n - origin.counts[i] : 0);
    history.push({ time, counts, rates });
    draw();
  }

  function draw() {
    const width = canvas.clientWidth, height = canvas.clientHeight;
    if (!width || !height) return;
    const dpr = Math.min(3, window.devicePixelRatio || 1);
    if (canvas.width !== Math.round(width * dpr) || canvas.height !== Math.round(height * dpr)) {
      canvas.width = Math.round(width * dpr);
      canvas.height = Math.round(height * dpr);
    }
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, width, height);
    const left = 34, right = width - 14, top = 26, bottom = height - 27;
    const last = history.at(-1)?.time ?? 0;
    const points = history.filter(p => p.time >= last - windowMs);
    let peak = 0;
    for (const point of points) peak = Math.max(peak, ...point.rates);
    const step = [1, 2, 5, 10, 15, 20, 25, 30, 50, 100].find(s => s * 4 >= peak) ?? Math.ceil(peak / 4);
    const x = t => right - (last - t) / windowMs * (right - left);
    const y = n => bottom - n / (step * 4) * (bottom - top);
    const line = (x1, y1, x2, y2, color, weight = 1) => {
      ctx.lineWidth = weight;
      ctx.strokeStyle = color;
      ctx.beginPath();
      ctx.moveTo(x1, y1);
      ctx.lineTo(x2, y2);
      ctx.stroke();
    };
    ctx.fillStyle = "#99a2af";
    ctx.font = "11px 'Geist Mono', monospace";
    ctx.textAlign = "left";
    ctx.fillText("req/s", 0, 10);
    ctx.textAlign = "right";
    ctx.setLineDash([3, 5]);
    for (let i = 0; i <= 4; i++) {
      const row = Math.round(y(step * i)) + .5;
      line(left, row, right, row, "#303740");
      ctx.fillText(String(step * i), left - 11, row + 4);
    }
    ctx.textAlign = "center";
    for (let i = 0; i <= 30; i += width < 440 ? 10 : 5) {
      const column = Math.round(x(last - i * 1000)) + .5;
      line(column, top, column, bottom, "#282e36");
      ctx.fillText(i === 0 ? "now" : "-" + i + "s", column, height - 4);
    }
    ctx.setLineDash([]);
    waiting.hidden = peak > 0;
    tooltip.hidden = true;
    if (!peak) {
      line(left, bottom, right, bottom, "#3d7167", 1.5);
      return;
    }
    for (let index = series.length - 1; index >= 0; index--) {
      const color = series[index][2];
      if (!points.some(p => p.rates[index] > 0)) continue;
      ctx.beginPath();
      ctx.moveTo(x(points[0].time), y(points[0].rates[index]));
      let prev = points[0].rates[index];
      for (const p of points) {
        ctx.lineTo(x(p.time), y(prev));
        ctx.lineTo(x(p.time), y(p.rates[index]));
        prev = p.rates[index];
      }
      ctx.strokeStyle = color;
      ctx.lineWidth = 1.8;
      ctx.lineJoin = "round";
      ctx.stroke();
      ctx.lineTo(right, bottom);
      ctx.lineTo(x(points[0].time), bottom);
      ctx.closePath();
      const fade = ctx.createLinearGradient(0, top, 0, bottom);
      fade.addColorStop(0, color + "36");
      fade.addColorStop(1, color + "04");
      ctx.fillStyle = fade;
      ctx.fill();
    }
    if (pointer == null || pointer < x(points[0].time) || pointer > right) return;
    const point = points.reduce((a, b) => Math.abs(x(a.time) - pointer) < Math.abs(x(b.time) - pointer) ? a : b);
    const at = x(point.time);
    line(at, top, at, bottom, "#788796");
    tooltip.textContent = ((point.time - last) / 1000).toFixed(1) + "s · req/s\n" +
      series.map(([, label], i) => label.padEnd(14) + point.rates[i]).join("\n");
    tooltip.hidden = false;
    tooltip.style.left = (at > width / 2 ? Math.max(at - tooltip.offsetWidth - 10, 0) : at + 10) + "px";
  }

  new ResizeObserver(draw).observe(container);
  document.fonts.ready.then(draw);
  canvas.addEventListener("pointermove", e => {
    pointer = e.offsetX;
    draw();
  });
  canvas.addEventListener("pointerleave", () => {
    pointer = null;
    draw();
  });
  return { update, reset() { history.length = 0; draw(); } };
}
