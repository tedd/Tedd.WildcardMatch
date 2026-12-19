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
  const PALETTE = [
    "#087f78",
    "#b65e28",
    "#2c6b9e",
    "#7b4b94",
    "#3d8b40",
    "#c24c5c",
    "#c4821c",
    "#1c8fa6",
    "#8c4a32",
    "#5258a6",
    "#6f8a2b",
    "#a63f7b",
  ];
  const MODE_DASHES = ["", "7 4", "3 3", "10 3 2 3", "5 2 2 2", "2 4"];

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

  function geomMean(values) {
    const logs = values.map((v) => Math.log(Math.max(v, 1e-6)));
    return Math.exp(logs.reduce((s, v) => s + v, 0) / logs.length);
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
      const xItems = categories.map((cat) => ({ key: cat, label: cat, isOurs: false }));

      // Assign stable base colors per library ordered by fastest geometric mean
      const baseLibMap = new Map();
      for (const row of parsed) {
        if (!baseLibMap.has(row.impl)) {
          baseLibMap.set(row.impl, { impl: row.impl, byCategory: new Map() });
        }
        const entry = baseLibMap.get(row.impl);
        const prev = entry.byCategory.get(row.category);
        if (!prev || row.meanNs < prev.meanNs) {
          entry.byCategory.set(row.category, row);
        }
      }
      const sortedBaseLibs = [...baseLibMap.values()].sort(
        (a, b) => geomMean([...a.byCategory.values()].map((v) => v.meanNs))
          - geomMean([...b.byCategory.values()].map((v) => v.meanNs)),
      );
      const colorByImpl = new Map(sortedBaseLibs.map((lib, idx) => [lib.impl, PALETTE[idx % PALETTE.length]]));

      const buildDataset = (modeView) => {
        const seriesMap = new Map();
        if (modeView === "best") {
          for (const row of parsed) {
            const key = row.impl;
            if (!seriesMap.has(key)) {
              seriesMap.set(key, {
                name: row.impl,
                impl: row.impl,
                isOurs: row.isOurs,
                byCategory: new Map(),
              });
            }
            const entry = seriesMap.get(key);
            const prev = entry.byCategory.get(row.category);
            if (!prev || row.meanNs < prev.meanNs) {
              entry.byCategory.set(row.category, row);
            }
          }
        } else {
          for (const row of parsed) {
            const label = row.mode === "managed" ? row.impl : `${row.impl} · ${row.mode}`;
            if (!seriesMap.has(label)) {
              seriesMap.set(label, {
                name: label,
                impl: row.impl,
                isOurs: row.isOurs,
                byCategory: new Map(),
              });
            }
            seriesMap.get(label).byCategory.set(row.category, row);
          }
        }

        const sortedSeries = [...seriesMap.values()].sort(
          (a, b) => geomMean([...a.byCategory.values()].map((v) => v.meanNs))
            - geomMean([...b.byCategory.values()].map((v) => v.meanNs)),
        );

        const modeIndexByImpl = new Map();
        const series = sortedSeries.map((entry) => {
          const modeIdx = modeIndexByImpl.get(entry.impl) || 0;
          modeIndexByImpl.set(entry.impl, modeIdx + 1);
          return {
            name: entry.name,
            isOurs: entry.isOurs,
            color: colorByImpl.get(entry.impl) || PALETTE[0],
            dash: modeView === "all" ? MODE_DASHES[modeIdx % MODE_DASHES.length] : "",
            points: categories.map((cat, xIdx) => {
              const datum = entry.byCategory.get(cat);
              if (!datum) return null;
              return {
                xIndex: xIdx,
                xLabel: cat,
                value: datum.meanNs,
                details: [
                  ["Mean", formatNs(datum.meanNs)],
                  ["Error", `± ${formatNs(datum.errorNs)}`],
                  ["Mode", datum.mode],
                  ["Alloc", `${datum.alloc} B/match`],
                ],
              };
            }),
          };
        });

        return {
          xItems,
          series,
          minWidth: 640,
          rotateLabels: false,
          extraLeftMargin: 68,
          extraBottomMargin: 48,
          chartHeight: 400,
          showValueLabels: false,
          note: modeView === "best"
            ? "Each line represents one library using its fastest call/storage mode per workload. Click legend items to toggle libraries. Lower time is better."
            : "Each line represents one managed or native call/storage mode across workloads. Click legend items to toggle series. Lower time is better.",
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
        isOurs: r.isOurs || r.cells[1].startsWith("Tedd"),
      }));

      const categories = [...new Set(parsed.map((r) => r.category))];
      const xItems = categories.map((cat) => ({ key: cat, label: cat, isOurs: false }));

      const seriesMap = new Map();
      for (const row of parsed) {
        if (!seriesMap.has(row.impl)) {
          seriesMap.set(row.impl, {
            name: row.impl,
            isOurs: row.isOurs,
            byCategory: new Map(),
          });
        }
        seriesMap.get(row.impl).byCategory.set(row.category, row);
      }

      const sortedSeries = [...seriesMap.values()].sort(
        (a, b) => geomMean([...a.byCategory.values()].map((v) => v.meanNs))
          - geomMean([...b.byCategory.values()].map((v) => v.meanNs)),
      );

      const series = sortedSeries.map((entry, idx) => ({
        name: entry.name,
        isOurs: entry.isOurs,
        color: PALETTE[idx % PALETTE.length],
        dash: "",
        points: categories.map((cat, xIdx) => {
          const datum = entry.byCategory.get(cat);
          if (!datum) return null;
          return {
            xIndex: xIdx,
            xLabel: cat,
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
          minWidth: 560,
          rotateLabels: false,
          chartHeight: 340,
          showValueLabels: true,
          note: "Each line represents one matcher implementation across tested patterns. Click legend items to toggle. Lower time is better.",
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
      isOurs: false,
      color: PALETTE[0],
      dash: "",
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
      makeSegmented("Modes", [["best", "Best per library"], ["all", "All modes"]], () => state.modeView, (v) => {
        state.modeView = v;
        state.hiddenSeries.clear();
      });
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
      cat.append(dot, document.createTextNode(point.xLabel));

      const title = document.createElement("strong");
      title.textContent = seriesItem.name;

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

      let activeSvg = null;
      const setHighlight = (seriesName) => {
        if (!activeSvg) return;
        const groups = activeSvg.querySelectorAll(".line-chart-series-group");
        groups.forEach((g) => {
          const match = seriesName && g.dataset.series === seriesName;
          g.classList.toggle("is-dimmed", Boolean(seriesName && !match));
          g.classList.toggle("is-highlighted", Boolean(match));
        });
      };

      // Legend
      legend.replaceChildren(...dataset.series.map((s) => {
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = `legend-item-btn${s.isOurs ? " is-ours" : ""}`;
        const visible = !state.hiddenSeries.has(s.name);
        btn.setAttribute("aria-pressed", String(visible));
        const swatch = document.createElement("span");
        swatch.className = "legend-swatch";
        if (s.dash) {
          swatch.style.borderTop = `2.5px dashed ${s.color}`;
          swatch.style.background = "transparent";
        } else {
          swatch.style.background = s.color;
        }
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
          btn.addEventListener("mouseenter", () => {
            if (!state.hiddenSeries.has(s.name)) setHighlight(s.name);
          });
          btn.addEventListener("mouseleave", () => setHighlight(null));
          btn.addEventListener("focus", () => {
            if (!state.hiddenSeries.has(s.name)) setHighlight(s.name);
          });
          btn.addEventListener("blur", () => setHighlight(null));
        } else {
          btn.style.cursor = "default";
        }
        return btn;
      }));

      const activeSeries = dataset.series.filter((s) => !state.hiddenSeries.has(s.name));
      const allValues = activeSeries.flatMap((s) => s.points.filter(Boolean).map((p) => p.value));
      if (!allValues.length) return;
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
      activeSvg = svg;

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

      // Compute non-overlapping value label Y positions per X index when enabled
      const labelYByKey = new Map();
      if (dataset.showValueLabels) {
        const minGap = 14;
        for (let xIdx = 0; xIdx < xCount; xIdx++) {
          const itemsAtX = activeSeries
            .map((s) => {
              const p = s.points[xIdx];
              if (!p) return null;
              return { key: `${s.name}\0${xIdx}`, y: yPos(p.value) - 10 };
            })
            .filter(Boolean)
            .sort((a, b) => a.y - b.y);
          for (let i = 1; i < itemsAtX.length; i++) {
            if (itemsAtX[i].y - itemsAtX[i - 1].y < minGap) {
              itemsAtX[i].y = itemsAtX[i - 1].y + minGap;
            }
          }
          // Pull up from bottom if pushed past plot floor
          const maxLabelY = margin.top + plotH - 4;
          for (let i = itemsAtX.length - 1; i >= 0; i--) {
            if (itemsAtX[i].y > maxLabelY) {
              itemsAtX[i].y = maxLabelY;
            }
            if (i > 0 && itemsAtX[i].y - itemsAtX[i - 1].y < minGap) {
              itemsAtX[i - 1].y = itemsAtX[i].y - minGap;
            }
          }
          for (const item of itemsAtX) {
            labelYByKey.set(item.key, item.y);
          }
        }
      }

      // Draw slower/other series first so our primary series render cleanly on top
      const drawOrder = [...activeSeries].reverse();

      for (const s of drawOrder) {
        const present = s.points.filter(Boolean);
        if (!present.length) continue;

        const group = svgEl("g", {
          class: `line-chart-series-group${s.isOurs ? " is-ours" : ""}`,
        });
        group.dataset.series = s.name;

        const pathData = present.map((p, i) => `${i === 0 ? "M" : "L"}${xPos(p.xIndex).toFixed(1)},${yPos(p.value).toFixed(1)}`).join(" ");
        const pathAttrs = {
          class: "line-chart-series",
          d: pathData,
          stroke: s.color,
        };
        if (s.dash) {
          pathAttrs["stroke-dasharray"] = s.dash;
        }
        const path = svgEl("path", pathAttrs);
        if (dataset.series.length > 1) {
          path.addEventListener("mouseenter", () => setHighlight(s.name));
          path.addEventListener("mouseleave", () => setHighlight(null));
        }
        group.append(path);

        for (const p of present) {
          const cx = xPos(p.xIndex);
          const cy = yPos(p.value);
          const circle = svgEl("circle", {
            class: "line-chart-point",
            cx,
            cy,
            r: s.isOurs ? 5.2 : 4.5,
            fill: s.color,
            tabindex: 0,
            role: "button",
            "aria-label": `${s.name}, ${p.xLabel}: ${formatNs(p.value)}`,
          });
          circle.addEventListener("mouseenter", (e) => {
            circle.setAttribute("r", "6.8");
            if (dataset.series.length > 1) setHighlight(s.name);
            showTooltip(e, s, p);
          });
          circle.addEventListener("mouseleave", () => {
            circle.setAttribute("r", s.isOurs ? "5.2" : "4.5");
            if (dataset.series.length > 1) setHighlight(null);
            hideTooltip();
          });
          circle.addEventListener("focus", (e) => {
            circle.setAttribute("r", "6.8");
            if (dataset.series.length > 1) setHighlight(s.name);
            showTooltip(e, s, p);
          });
          circle.addEventListener("blur", () => {
            circle.setAttribute("r", s.isOurs ? "5.2" : "4.5");
            if (dataset.series.length > 1) setHighlight(null);
            hideTooltip();
          });
          group.append(circle);

          if (dataset.showValueLabels) {
            const labelY = labelYByKey.get(`${s.name}\0${p.xIndex}`) ?? (cy - 10);
            const valLabel = svgEl("text", {
              class: "line-chart-value",
              x: cx,
              y: labelY,
              "text-anchor": "middle",
            });
            valLabel.textContent = formatNs(p.value);
            group.append(valLabel);
          }
        }

        svg.append(group);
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
