document.querySelectorAll("[data-copy-target]").forEach((button) => {
  button.addEventListener("click", async () => {
    const source = document.getElementById(button.dataset.copyTarget);
    if (!source) return;
    const original = button.textContent;
    try {
      await navigator.clipboard.writeText(source.textContent.trim());
      button.textContent = "Copied";
    } catch {
      const selection = window.getSelection();
      selection?.removeAllRanges();
      const range = document.createRange();
      range.selectNodeContents(source);
      selection?.addRange(range);
      button.textContent = "Selected";
    }
    window.setTimeout(() => { button.textContent = original; }, 1800);
  });
});

const comparisonCharts = document.querySelectorAll("[data-comparison-chart]");
if (comparisonCharts.length) {
  const dataRequest = fetch("assets/package-comparison.json?v=2.4.0").then((response) => {
    if (!response.ok) throw new Error("Comparison data unavailable");
    return response.json();
  });
  comparisonCharts.forEach((chart) => {
    const fixtureSelect = chart.querySelector("[data-fixture-select]");
    dataRequest.catch(() => { fixtureSelect.disabled = true; });
    fixtureSelect.addEventListener("change", async () => {
      try {
        const data = await dataRequest;
        const workload = data.workloads.find((item) => item.name === fixtureSelect.value && item.inputGroup === chart.dataset.comparisonChart);
        const bestByLibrary = new Map();
        data.matching.filter((item) => item.workload === workload.name &&
          (!item.library.startsWith("Tedd") || item.library === "TeddDirectReused")).forEach((row) => {
          if (!bestByLibrary.has(row.library) || row.meanNs < bestByLibrary.get(row.library).meanNs) {
            bestByLibrary.set(row.library, row);
          }
        });
        const rows = [...bestByLibrary.values()].sort((a, b) => a.meanNs - b.meanNs);
        const peak = 1000 / rows[0].meanNs;
        const direct = rows.find((row) => row.library === "TeddDirectReused");
        const competitor = rows.find((row) => !row.library.startsWith("Tedd"));
        chart.querySelector("[data-direct-speedup]").textContent = `${(competitor.meanNs / direct.meanNs).toFixed(2)}×`;
        chart.querySelector("[data-chart-workload]").textContent = workload.label;
        chart.querySelector("[data-chart-pattern]").textContent = workload.pattern;
        chart.querySelector("[data-chart-rows]").replaceChildren(...rows.map((row) => {
          const own = row.library.startsWith("Tedd");
          const rate = 1000 / row.meanNs;
          const element = document.createElement("div");
          element.className = `bar-row${own ? " comparison-ours" : ""}`;
          const name = document.createElement("span");
          name.textContent = data.libraries[row.library].label + (row.mode === "managed" ? "" : ` · ${row.mode}`);
          const track = document.createElement("div");
          track.className = "bar-track";
          const bar = document.createElement("i");
          bar.className = `bar ${own ? "ours" : "other"}`;
          bar.style.width = `${rate / peak * 100}%`;
          track.append(bar);
          const value = document.createElement("b");
          value.textContent = rate.toFixed(2);
          element.append(name, track, value);
          return element;
        }));
      } catch {
        fixtureSelect.disabled = true;
      }
    });
  });
}

(() => {
  const SVG_NS = "http://www.w3.org/2000/svg";
  const PALETTE = ["#087f78", "#b65e28", "#2c6b9e", "#7b4b94", "#3d8b40", "#c24c5c"];

  function svgEl(tag, attrs = {}) {
    const el = document.createElementNS(SVG_NS, tag);
    for (const [k, v] of Object.entries(attrs)) {
      el.setAttribute(k, String(v));
    }
    return el;
  }

  function parseNum(text) {
    return Number.parseFloat(String(text).replace(/,/g, "").trim());
  }

  function formatNs(value) {
    if (value >= 1000) return `${Math.round(value).toLocaleString("en-US")} ns`;
    if (value >= 100) return `${value.toFixed(1)} ns`;
    if (value >= 10) return `${value.toFixed(2)} ns`;
    return `${value.toFixed(3)} ns`;
  }

  function formatTick(value) {
    if (value >= 1000) {
      const k = value / 1000;
      return Number.isInteger(k) ? `${k}k` : `${k.toFixed(1)}k`;
    }
    return Number.isInteger(value) ? String(value) : value.toFixed(1);
  }

  function extractTableRows(panel) {
    return [...panel.querySelectorAll("table tbody tr")].map((tr) => ({
      isOurs: tr.classList.contains("comparison-ours"),
      cells: [...tr.children].map((cell) => cell.textContent.trim()),
    }));
  }

  function buildPanelModel(panelType, rows) {
    if (panelType === "matching") {
      const parsed = rows.map((r) => ({
        category: r.cells[0],
        impl: r.cells[1],
        mode: r.cells[2],
        meanNs: parseNum(r.cells[3]),
        errorNs: parseNum(r.cells[4]),
        alloc: r.cells[5],
        isOurs: r.isOurs || r.cells[1].startsWith("Tedd"),
      }));

      const categories = [...new Set(parsed.map((r) => r.category))];

      const buildDataset = (modeView) => {
        const xMap = new Map();
        if (modeView === "best") {
          for (const row of parsed) {
            const key = row.impl;
            if (!xMap.has(key)) {
              xMap.set(key, { key, label: row.impl, isOurs: row.isOurs, byCategory: new Map() });
            }
            const entry = xMap.get(key);
            const prev = entry.byCategory.get(row.category);
            if (!prev || row.meanNs < prev.meanNs) {
              entry.byCategory.set(row.category, row);
            }
          }
        } else {
          for (const row of parsed) {
            const label = row.mode === "managed" ? row.impl : `${row.impl} · ${row.mode}`;
            if (!xMap.has(label)) {
              xMap.set(label, { key: label, label, isOurs: row.isOurs, byCategory: new Map() });
            }
            xMap.get(label).byCategory.set(row.category, row);
          }
        }

        const xItems = [...xMap.values()].sort((a, b) => {
          const score = (item) => {
            const vals = [...item.byCategory.values()].map((v) => Math.log(v.meanNs));
            return vals.reduce((s, v) => s + v, 0) / vals.length;
          };
          return score(a) - score(b);
        });

        const series = categories.map((cat, idx) => ({
          name: cat,
          color: PALETTE[idx % PALETTE.length],
          points: xItems.map((x, xIdx) => {
            const datum = x.byCategory.get(cat);
            if (!datum) return null;
            return {
              xIndex: xIdx,
              xLabel: x.label,
              value: datum.meanNs,
              details: [
                ["Mean", formatNs(datum.meanNs)],
                ["Error", `± ${formatNs(datum.errorNs)}`],
                ["Mode", datum.mode],
                ["Alloc", `${datum.alloc} B/match`],
              ],
            };
          }),
        }));

        return {
          xItems,
          series,
          minWidth: modeView === "all" ? Math.max(1320, xItems.length * 48) : 820,
          rotateLabels: true,
          extraLeftMargin: modeView === "all" ? 140 : 76,
          extraBottomMargin: modeView === "all" ? 162 : 122,
          chartHeight: modeView === "all" ? 450 : 405,
          showValueLabels: false,
          note: modeView === "best"
            ? "Showing the fastest call/storage mode per library across each workload category. Lower time is better."
            : "Showing every managed and native call/storage mode. Scroll horizontally to inspect all 28 library/mode columns.",
        };
      };

      return {
        defaultScale: "log",
        allowScaleToggle: true,
        allowModeToggle: true,
        getDataset: buildDataset,
      };
    }

    if (panelType === "construction") {
      const parsed = rows.map((r) => ({
        category: r.cells[0],
        impl: r.cells[1],
        meanNs: parseNum(r.cells[2]),
        errorNs: parseNum(r.cells[3]),
        alloc: r.cells[4],
        isOurs: r.cells[1].startsWith("Tedd"),
      }));

      const categories = [...new Set(parsed.map((r) => r.category))];
      const xMap = new Map();
      for (const row of parsed) {
        if (!xMap.has(row.impl)) {
          xMap.set(row.impl, { key: row.impl, label: row.impl, isOurs: row.isOurs, byCategory: new Map() });
        }
        xMap.get(row.impl).byCategory.set(row.category, row);
      }

      const xItems = [...xMap.values()].sort((a, b) => {
        const avg = (item) => {
          const vals = [...item.byCategory.values()].map((v) => v.meanNs);
          return vals.reduce((s, v) => s + v, 0) / vals.length;
        };
        return avg(a) - avg(b);
      });

      const series = categories.map((cat, idx) => ({
        name: cat,
        color: PALETTE[idx % PALETTE.length],
        points: xItems.map((x, xIdx) => {
          const datum = x.byCategory.get(cat);
          if (!datum) return null;
          return {
            xIndex: xIdx,
            xLabel: x.label,
            value: datum.meanNs,
            details: [
              ["Mean", formatNs(datum.meanNs)],
              ["Error", `± ${formatNs(datum.errorNs)}`],
              ["Alloc", `${datum.alloc} B/construction`],
            ],
          };
        }),
      }));

      return {
        defaultScale: "log",
        allowScaleToggle: true,
        allowModeToggle: false,
        getDataset: () => ({
          xItems,
          series,
          minWidth: 680,
          rotateLabels: false,
          showValueLabels: true,
          note: "Pattern construction time per matcher implementation. Lower time is better.",
        }),
      };
    }

    // Transition control
    const parsed = rows.map((r) => ({
      mode: r.cells[0],
      meanNs: parseNum(r.cells[1]),
      errorNs: parseNum(r.cells[2]),
    }));
    const xItems = parsed.map((r) => ({ key: r.mode, label: r.mode, isOurs: false }));
    const series = [{
      name: "Trivial native call",
      color: PALETTE[0],
      points: parsed.map((r, idx) => ({
        xIndex: idx,
        xLabel: r.mode,
        value: r.meanNs,
        details: [
          ["Mean", formatNs(r.meanNs)],
          ["Error", `± ${formatNs(r.errorNs)}`],
        ],
      })),
    }];

    return {
      defaultScale: "linear",
      allowScaleToggle: false,
      allowModeToggle: false,
      getDataset: () => ({
        xItems,
        series,
        minWidth: 520,
        rotateLabels: false,
        showValueLabels: true,
        note: "Trivial P/Invoke transition overhead comparing Normal vs Suppressed GC transition. Lower time is better.",
      }),
    };
  }

  function computeTicks(minVal, maxVal, scale) {
    if (scale === "log") {
      const minExp = Math.floor(Math.log10(Math.max(minVal, 0.1)));
      const maxExp = Math.ceil(Math.log10(Math.max(maxVal, 1)));
      const ticks = [];
      for (let e = minExp; e <= maxExp; e++) {
        const base = Math.pow(10, e);
        for (const mult of [1, 2, 5]) {
          const val = base * mult;
          if (val >= Math.pow(10, minExp) * 0.99 && val <= Math.pow(10, maxExp) * 1.01) {
            ticks.push(val);
          }
        }
      }
      const filtered = ticks.filter((t) => t >= minVal * 0.65 && t <= maxVal * 1.6);
      const result = filtered.length >= 3 ? filtered : ticks;
      return {
        min: Math.min(result[0], minVal * 0.85),
        max: Math.max(result[result.length - 1], maxVal * 1.15),
        ticks: result,
      };
    }

    const paddedMax = maxVal * 1.15;
    const rawStep = paddedMax / 5;
    const mag = Math.pow(10, Math.floor(Math.log10(Math.max(rawStep, 1e-6))));
    const norm = rawStep / mag;
    const niceNorm = norm <= 1 ? 1 : norm <= 2 ? 2 : norm <= 5 ? 5 : 10;
    const step = niceNorm * mag;
    const top = Math.ceil(paddedMax / step) * step;
    const ticks = [];
    for (let v = 0; v <= top + step * 0.001; v += step) {
      ticks.push(Number(v.toFixed(6)));
    }
    return { min: 0, max: top, ticks };
  }

  function renderPanelGraph(panel) {
    const panelType = panel.dataset.resultsPanel;
    const container = panel.querySelector('[data-tab-panel="graph"]');
    if (!panelType || !container) return;

    const rows = extractTableRows(panel);
    if (!rows.length) return;

    const model = buildPanelModel(panelType, rows);
    const state = {
      scale: model.defaultScale,
      modeView: "best",
      hiddenSeries: new Set(),
    };

    const toolbar = document.createElement("div");
    toolbar.className = "line-chart-toolbar";

    const legend = document.createElement("div");
    legend.className = "line-chart-legend";

    const controls = document.createElement("div");
    controls.className = "line-chart-controls";

    toolbar.append(legend, controls);

    const scrollWrap = document.createElement("div");
    scrollWrap.className = "line-chart-scroll";

    const tooltip = document.createElement("div");
    tooltip.className = "line-chart-tooltip";
    tooltip.hidden = true;

    const note = document.createElement("p");
    note.className = "line-chart-note";

    container.replaceChildren(toolbar, scrollWrap, tooltip, note);

    function makeSegmented(labelText, options, getVal, setVal) {
      const wrap = document.createElement("span");
      wrap.textContent = labelText;
      const group = document.createElement("div");
      group.className = "segmented-control";
      group.setAttribute("role", "group");
      group.setAttribute("aria-label", labelText);
      const buttons = options.map(([val, text]) => {
        const btn = document.createElement("button");
        btn.type = "button";
        btn.textContent = text;
        btn.setAttribute("aria-pressed", String(getVal() === val));
        btn.addEventListener("click", () => {
          if (getVal() === val) return;
          setVal(val);
          buttons.forEach(([b, v]) => b.setAttribute("aria-pressed", String(v === val)));
          draw();
        });
        group.append(btn);
        return [btn, val];
      });
      controls.append(wrap, group);
    }

    if (model.allowModeToggle) {
      makeSegmented("Modes", [["best", "Best per library"], ["all", "All modes"]], () => state.modeView, (v) => { state.modeView = v; });
    }
    if (model.allowScaleToggle) {
      makeSegmented("Y-axis", [["log", "Log"], ["linear", "Linear"]], () => state.scale, (v) => { state.scale = v; });
    }

    function showTooltip(event, seriesItem, point) {
      tooltip.innerHTML = "";
      const cat = document.createElement("div");
      cat.className = "tt-cat";
      const dot = document.createElement("i");
      dot.style.background = seriesItem.color;
      cat.append(dot, document.createTextNode(seriesItem.name));

      const title = document.createElement("strong");
      title.textContent = point.xLabel;

      const dl = document.createElement("dl");
      for (const [k, v] of point.details) {
        const dt = document.createElement("dt");
        dt.textContent = k;
        const dd = document.createElement("dd");
        dd.textContent = v;
        dl.append(dt, dd);
      }

      tooltip.append(cat, title, dl);
      tooltip.hidden = false;

      const hostRect = container.getBoundingClientRect();
      const targetRect = event.currentTarget.getBoundingClientRect();
      const ttRect = tooltip.getBoundingClientRect();
      let left = targetRect.left - hostRect.left + targetRect.width / 2 - ttRect.width / 2;
      let top = targetRect.top - hostRect.top - ttRect.height - 10;
      left = Math.max(8, Math.min(left, hostRect.width - ttRect.width - 8));
      if (top < 8) {
        top = targetRect.bottom - hostRect.top + 10;
      }
      tooltip.style.left = `${left}px`;
      tooltip.style.top = `${top}px`;
    }

    function hideTooltip() {
      tooltip.hidden = true;
    }

    function draw() {
      const dataset = model.getDataset(state.modeView);
      note.textContent = dataset.note;

      // Legend
      legend.replaceChildren(...dataset.series.map((s) => {
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "legend-item-btn";
        const visible = !state.hiddenSeries.has(s.name);
        btn.setAttribute("aria-pressed", String(visible));
        const swatch = document.createElement("span");
        swatch.className = "legend-swatch";
        swatch.style.background = s.color;
        btn.append(swatch, document.createTextNode(s.name));
        if (dataset.series.length > 1) {
          btn.addEventListener("click", () => {
            if (state.hiddenSeries.has(s.name)) {
              state.hiddenSeries.delete(s.name);
            } else if (state.hiddenSeries.size < dataset.series.length - 1) {
              state.hiddenSeries.add(s.name);
            }
            draw();
          });
        } else {
          btn.style.cursor = "default";
        }
        return btn;
      }));

      const activeSeries = dataset.series.filter((s) => !state.hiddenSeries.has(s.name));
      const allValues = activeSeries.flatMap((s) => s.points.filter(Boolean).map((p) => p.value));
      const minVal = Math.min(...allValues);
      const maxVal = Math.max(...allValues);
      const axis = computeTicks(minVal, maxVal, state.scale);

      const width = Math.max(dataset.minWidth, scrollWrap.clientWidth || dataset.minWidth);
      const margin = {
        top: 26,
        right: 32,
        bottom: dataset.extraBottomMargin || (dataset.rotateLabels ? 122 : 48),
        left: dataset.extraLeftMargin || 68,
      };
      const height = dataset.chartHeight || (dataset.rotateLabels ? 405 : 320);
      const plotW = width - margin.left - margin.right;
      const plotH = height - margin.top - margin.bottom;

      const xCount = dataset.xItems.length;
      const xPos = (idx) => xCount === 1
        ? margin.left + plotW / 2
        : margin.left + (idx + 0.5) * (plotW / xCount);

      const yPos = (val) => {
        if (state.scale === "log") {
          const logMin = Math.log10(axis.min);
          const logMax = Math.log10(axis.max);
          const ratio = (Math.log10(val) - logMin) / (logMax - logMin || 1);
          return margin.top + plotH - ratio * plotH;
        }
        const ratio = (val - axis.min) / (axis.max - axis.min || 1);
        return margin.top + plotH - ratio * plotH;
      };

      const svg = svgEl("svg", {
        class: "line-chart-svg",
        viewBox: `0 0 ${width} ${height}`,
        width,
        height,
        role: "img",
        "aria-label": `${panel.querySelector("h3")?.textContent || "Benchmark"} line graph`,
      });
      svg.style.minWidth = `${dataset.minWidth}px`;

      // Horizontal gridlines & Y ticks
      for (const tick of axis.ticks) {
        const y = yPos(tick);
        if (y < margin.top - 2 || y > margin.top + plotH + 2) continue;
        svg.append(svgEl("line", {
          class: "line-chart-grid",
          x1: margin.left,
          x2: margin.left + plotW,
          y1: y,
          y2: y,
        }));
        const label = svgEl("text", {
          class: "line-chart-tick",
          x: margin.left - 10,
          y: y + 4,
          "text-anchor": "end",
        });
        label.textContent = formatTick(tick);
        svg.append(label);
      }

      // Y-axis title
      const yTitle = svgEl("text", {
        class: "line-chart-axis-title",
        x: 16,
        y: margin.top + plotH / 2,
        "text-anchor": "middle",
        transform: `rotate(-90 16 ${margin.top + plotH / 2})`,
      });
      yTitle.textContent = state.scale === "log" ? "Mean ns (log scale)" : "Mean ns";
      svg.append(yTitle);

      // Axes
      svg.append(svgEl("line", {
        class: "line-chart-axis",
        x1: margin.left,
        x2: margin.left,
        y1: margin.top,
        y2: margin.top + plotH,
      }));
      svg.append(svgEl("line", {
        class: "line-chart-axis",
        x1: margin.left,
        x2: margin.left + plotW,
        y1: margin.top + plotH,
        y2: margin.top + plotH,
      }));

      // Vertical subtle guides and X labels
      dataset.xItems.forEach((item, idx) => {
        const x = xPos(idx);
        svg.append(svgEl("line", {
          class: "line-chart-grid",
          x1: x,
          x2: x,
          y1: margin.top,
          y2: margin.top + plotH,
          "stroke-dasharray": "2 4",
        }));
        const xText = svgEl("text", {
          class: `line-chart-xlabel${item.isOurs ? " is-ours" : ""}`,
          x: dataset.rotateLabels ? x + 4 : x,
          y: margin.top + plotH + (dataset.rotateLabels ? 14 : 24),
          "text-anchor": dataset.rotateLabels ? "end" : "middle",
          ...(dataset.rotateLabels ? { transform: `rotate(-36 ${x + 4} ${margin.top + plotH + 14})` } : {}),
        });
        xText.textContent = item.label;
        svg.append(xText);
      });

      // Lines and points per category
      for (const s of activeSeries) {
        const present = s.points.filter(Boolean);
        if (!present.length) continue;

        const pathData = present.map((p, i) => `${i === 0 ? "M" : "L"}${xPos(p.xIndex).toFixed(1)},${yPos(p.value).toFixed(1)}`).join(" ");
        svg.append(svgEl("path", {
          class: "line-chart-series",
          d: pathData,
          stroke: s.color,
        }));

        for (const p of present) {
          const cx = xPos(p.xIndex);
          const cy = yPos(p.value);
          const circle = svgEl("circle", {
            class: "line-chart-point",
            cx,
            cy,
            r: 4.8,
            fill: s.color,
            tabindex: 0,
            role: "button",
            "aria-label": `${s.name}, ${p.xLabel}: ${formatNs(p.value)}`,
          });
          circle.addEventListener("mouseenter", (e) => {
            circle.setAttribute("r", "6.8");
            showTooltip(e, s, p);
          });
          circle.addEventListener("mouseleave", () => {
            circle.setAttribute("r", "4.8");
            hideTooltip();
          });
          circle.addEventListener("focus", (e) => {
            circle.setAttribute("r", "6.8");
            showTooltip(e, s, p);
          });
          circle.addEventListener("blur", () => {
            circle.setAttribute("r", "4.8");
            hideTooltip();
          });
          svg.append(circle);

          if (dataset.showValueLabels) {
            const peersAtX = activeSeries
              .map((other) => other.points[p.xIndex])
              .filter(Boolean);
            const isLowestPeer = peersAtX.length > 1 && p.value === Math.min(...peersAtX.map((pt) => pt.value));
            const valLabel = svgEl("text", {
              class: "line-chart-value",
              x: cx,
              y: isLowestPeer ? cy + 18 : cy - 11,
              "text-anchor": "middle",
            });
            valLabel.textContent = formatNs(p.value);
            svg.append(valLabel);
          }
        }
      }

      scrollWrap.replaceChildren(svg);
    }

    draw();
  }

  document.querySelectorAll("[data-results-panel]").forEach((panel) => {
    const tabs = [...panel.querySelectorAll('[role="tab"]')];
    const panels = [...panel.querySelectorAll('[role="tabpanel"]')];

    function selectTab(targetName, focusTab = false) {
      tabs.forEach((tab) => {
        const selected = tab.dataset.tabTarget === targetName;
        tab.setAttribute("aria-selected", String(selected));
        tab.tabIndex = selected ? 0 : -1;
        if (selected && focusTab) tab.focus();
      });
      panels.forEach((tabPanel) => {
        tabPanel.hidden = tabPanel.dataset.tabPanel !== targetName;
      });
    }

    tabs.forEach((tab, idx) => {
      tab.addEventListener("click", () => selectTab(tab.dataset.tabTarget));
      tab.addEventListener("keydown", (event) => {
        if (event.key === "ArrowRight" || event.key === "ArrowLeft") {
          event.preventDefault();
          const next = tabs[(idx + (event.key === "ArrowRight" ? 1 : -1) + tabs.length) % tabs.length];
          selectTab(next.dataset.tabTarget, true);
        }
      });
    });

    renderPanelGraph(panel);
  });
})();
