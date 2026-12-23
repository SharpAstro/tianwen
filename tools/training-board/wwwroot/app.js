// The training board's page: its views over the board's API, no framework. Every name that came from a file goes into
// the page as text (textContent), never as markup. Nothing here starts or stops anything; the one thing it writes is a
// review's verdict on a truth (the review view).

const view = document.getElementById("view");
const tooltip = document.getElementById("tooltip");
const NUMBER = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 });
const INTEGER = new Intl.NumberFormat(undefined, { maximumFractionDigits: 0 });

// ---------------------------------------------------------------- small helpers

function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs)) {
    if (value === undefined || value === null || value === false) continue;
    if (key === "class") node.className = value;
    else if (key === "text") node.textContent = value;
    else if (key.startsWith("on")) node.addEventListener(key.slice(2), value);
    else node.setAttribute(key, value === true ? "" : value);
  }
  for (const child of children.flat(Infinity)) {
    if (child === undefined || child === null || child === false) continue;
    node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
  return node;
}

function svg(tag, attrs = {}, ...children) {
  const node = document.createElementNS("http://www.w3.org/2000/svg", tag);
  for (const [key, value] of Object.entries(attrs)) {
    if (value === undefined || value === null) continue;
    if (key === "text") node.textContent = value;
    else node.setAttribute(key, value);
  }
  for (const child of children.flat(Infinity)) if (child) node.append(child);
  return node;
}

async function api(path, signal) {
  const response = await fetch(path, { signal, cache: "no-store" });
  if (!response.ok) {
    let message = `${response.status} ${response.statusText}`;
    try { message = (await response.json()).error ?? message; } catch { /* not JSON */ }
    throw new Error(message);
  }
  return response.json();
}

// A value as the tables show it: small losses in exponent form, others with a few digits.
function fmt(value) {
  if (value === null || value === undefined || Number.isNaN(value)) return "–";
  const magnitude = Math.abs(value);
  if (magnitude !== 0 && (magnitude < 0.01 || magnitude >= 1e5)) return value.toExponential(2);
  if (magnitude < 1) return value.toPrecision(3);
  return NUMBER.format(value);
}

function fmtSteps(value) {
  if (value === null || value === undefined) return "–";
  return value >= 10000 ? `${NUMBER.format(value / 1000)}k` : INTEGER.format(value);
}

function fmtMinutes(minutes) {
  if (minutes === null || minutes === undefined) return "–";
  if (minutes < 1) return "under a minute";
  if (minutes < 90) return `${Math.round(minutes)} min`;
  const hours = Math.floor(minutes / 60);
  return `${hours} h ${Math.round(minutes - hours * 60)} min`;
}

const ZONE = Intl.DateTimeFormat().resolvedOptions().timeZone;
function fullTime(iso) {
  return `${new Date(iso).toLocaleString(undefined, { dateStyle: "full", timeStyle: "long" })} (${ZONE})`;
}

function sinceText(iso, now = Date.now()) {
  const minutes = (now - new Date(iso).getTime()) / 60000;
  if (minutes < 1) return "just now";
  if (minutes < 60) return `${Math.round(minutes)} min ago`;
  if (minutes < 48 * 60) return `${Math.round(minutes / 60)} h ago`;
  return new Date(iso).toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" });
}

function timeCell(iso) {
  return el("time", { datetime: iso, title: fullTime(iso) }, sinceText(iso));
}

// A long name or path as text that may break after its separators (_ - + / . | \\), never inside a word.
function breakable(text) {
  const fragment = document.createDocumentFragment();
  String(text).split(/(?<=[_\-+\/.|\\])/).forEach((part, i) => {
    if (i > 0) fragment.append(document.createElement("wbr"));
    fragment.append(part);
  });
  return fragment;
}

// The goal filter: one choice for Runs, Tiles and Arms, kept across visits. Each item's goal is what its own files say
// (TrainingGoals on the server); its reason is the goal's hover text.
const GOALS = [["all", "All goals"], ["star-removal", "Star removal"], ["denoise", "Denoise"], ["deconvolution", "Deconvolution"], ["unknown", "Goal unknown"]];
const GOAL_WORDS = { "star-removal": "star removal", denoise: "denoise", deconvolution: "deconvolution", unknown: "goal unknown" };

function currentGoal() {
  const stored = localStorage.getItem("board-goal");
  return GOALS.some(([value]) => value === stored) ? stored : "all";
}

function goalPasses(item) {
  const goal = currentGoal();
  return goal === "all" || item.goal === goal;
}

function goalSelect(onChange) {
  const select = el("select", { "aria-label": "Goal" }, GOALS.map(([value, text]) => el("option", { value, text })));
  select.value = currentGoal();
  select.addEventListener("change", () => { localStorage.setItem("board-goal", select.value); onChange(); });
  return select;
}

// An item's goal as a short tag, its reason on hover.
function goalTag(item) {
  return el("span", { class: `goal goal-${item.goal}`, title: item.goalWhy ?? "", text: GOAL_WORDS[item.goal] ?? item.goal });
}

function message(text, cls = "empty") {
  return el("p", { class: cls, text });
}

// ---------------------------------------------------------------- theme

const themeSelect = document.getElementById("theme");
function applyTheme(theme) {
  if (theme) document.documentElement.dataset.theme = theme;
  else delete document.documentElement.dataset.theme;
}
{
  const fromUrl = new URLSearchParams(location.search).get("theme");
  const theme = fromUrl === "light" || fromUrl === "dark" ? fromUrl : localStorage.getItem("board-theme") ?? "";
  themeSelect.value = theme;
  applyTheme(theme);
  themeSelect.addEventListener("change", () => {
    localStorage.setItem("board-theme", themeSelect.value);
    applyTheme(themeSelect.value);
    route();
  });
}

// ---------------------------------------------------------------- the index's state, in the header

const statusLine = document.getElementById("index-status");
const rootsNote = document.getElementById("roots-note");
async function pollStatus() {
  try {
    const status = await api("/api/status");
    if (status.walking) {
      statusLine.textContent = `Indexing: ${INTEGER.format(status.directoriesListed)} folders so far, ${status.runs} runs, ${status.sources} tile sources, ${status.arms} arms`;
      statusLine.title = status.current ?? "";
    } else if (status.lastWalkEnded) {
      const at = new Date(status.lastWalkEnded);
      statusLine.textContent = `Indexed at ${at.toLocaleTimeString()} in ${NUMBER.format(status.lastWalkSeconds)} s: ${status.runs} runs, ${status.sources} tile sources, ${status.arms} arms`;
      statusLine.title = `${fullTime(status.lastWalkEnded)}; the index walks the roots again every minute`;
    }
    const missing = status.roots.filter(r => !r.present);
    rootsNote.hidden = missing.length === 0;
    rootsNote.textContent = missing.map(r => r.path ? `The ${r.key} folder ${r.path} does not exist.` : r.whyAbsent).join(" ");
  } catch (error) {
    statusLine.textContent = `The board does not answer: ${error.message}`;
  }
}
pollStatus();
setInterval(pollStatus, 5000);

// ---------------------------------------------------------------- routing

let current = null; // { abort: AbortController, timers: [], observers: [] }

function leaveView() {
  if (!current) return;
  current.abort.abort();
  for (const timer of current.timers) clearInterval(timer);
  for (const observer of current.observers) observer.disconnect();
  hideTip();
  current = null;
}

function route() {
  leaveView();
  current = { abort: new AbortController(), timers: [], observers: [] };
  const ctx = current;
  const [path, query] = location.hash.replace(/^#\/?/, "").split("?");
  ctx.query = new URLSearchParams(query ?? "");
  // A link can carry the goal filter (#/runs?goal=denoise); it becomes the kept choice.
  const linkedGoal = ctx.query.get("goal");
  if (linkedGoal !== null) {
    // Applied once, then dropped from the hash: a later route() (the theme change) must not put it back over the select's choice.
    if (GOALS.some(([value]) => value === linkedGoal)) localStorage.setItem("board-goal", linkedGoal);
    const rest = new URLSearchParams(ctx.query);
    rest.delete("goal");
    const text = rest.toString();
    history.replaceState(null, "", `${location.pathname}${location.search}#/${path}${text ? "?" + text : ""}`);
  }
  const parts = path.split("/").filter(Boolean).map(decodeURIComponent);
  const name = parts[0] ?? "runs";
  for (const link of document.querySelectorAll("nav [data-view]")) {
    link.toggleAttribute("aria-current", link.dataset.view === name);
    if (link.dataset.view === name) link.setAttribute("aria-current", "page");
  }
  view.replaceChildren();
  const run = async () => {
    if (name === "runs" && parts[1]) return runView(ctx, parts[1]);
    if (name === "runs") return runsView(ctx);
    if (name === "tiles" && parts[2] !== undefined) return cellView(ctx, parts[1], Number(parts[2]));
    if (name === "tiles" && parts[1]) return sourceView(ctx, parts[1]);
    if (name === "tiles") return sourcesView(ctx);
    if (name === "review" && (parts[1] === "to-fix" || parts[1] === "rejected")) return toFixView(ctx);
    if (name === "review" && parts[1] === "exports") return reviewQueueView(ctx);
    if (name === "review" && parts[1]) return reviewView(ctx, parts[1]);
    if (name === "review") return reviewTilesView(ctx);
    if (name === "arms" && parts[1]) return armView(ctx, parts[1]);
    if (name === "arms") return armsView(ctx);
    view.append(message(`There is no view called "${name}".`));
  };
  run().catch(error => {
    if (error.name === "AbortError") return;
    view.append(message(`Could not load this view: ${error.message}`, "empty error"));
  });
}
window.addEventListener("hashchange", route);

function crumbs(...items) {
  const nav = el("nav", { class: "small muted", "aria-label": "Where you are" });
  items.forEach((item, i) => {
    if (i > 0) nav.append(" / ");
    nav.append(item.href ? el("a", { href: item.href, text: item.text }) : el("span", { text: item.text }));
  });
  return nav;
}

// Holds a list's updates while the pointer is over it, so a row never moves between aim and click.
function holdWhileHovered(region, note, apply) {
  let pending = null;
  let hovered = false;
  region.addEventListener("pointerenter", () => { hovered = true; });
  region.addEventListener("pointerleave", () => {
    hovered = false;
    if (pending) { const next = pending; pending = null; note.textContent = ""; apply(next); }
  });
  return next => {
    if (hovered) { pending = next; note.textContent = "New data arrived; it shows when the pointer leaves the list."; }
    else apply(next);
  };
}

// ---------------------------------------------------------------- runs

async function runsView(ctx) {
  const search = el("input", { type: "search", placeholder: "Filter by name or folder", "aria-label": "Filter runs" });
  let show = "all";
  const showButtons = ["all", "live", "ended"].map(value => el("button", {
    type: "button", "aria-pressed": String(value === show), text: value === "all" ? "All" : value === "live" ? "Live" : "Ended",
    onclick: () => { show = value; showButtons.forEach((b, i) => b.setAttribute("aria-pressed", String(["all", "live", "ended"][i] === value))); render(); },
  }));
  const count = el("span", { class: "muted small" });
  // The note shares the toolbar's row, so it costs no height and nothing moves when it shows.
  const note = el("span", { class: "held-note" });
  const body = el("div", { class: "table-wrap" });
  view.append(el("div", { class: "toolbar" }, search, goalSelect(() => render()), el("div", { class: "segmented", role: "group", "aria-label": "Which runs" }, showButtons), count, note),
    el("div", { class: "card" }, body));
  let runs = [];
  search.addEventListener("input", () => render());

  function render() {
    const text = search.value.trim().toLowerCase();
    const shown = runs.filter(r => (show === "all" || r.state === show) && goalPasses(r)
      && (!text || r.name.toLowerCase().includes(text) || r.folder.toLowerCase().includes(text) || r.root.includes(text)));
    count.textContent = `${shown.length} of ${runs.length} runs`;
    if (runs.length === 0) { body.replaceChildren(message("No trainer log found yet: the index is still walking, or the roots hold none.")); return; }
    const rows = shown.map(r => {
      const href = `#/runs/${r.id}`;
      const progress = r.step !== null && r.steps ? Math.min(1, r.step / r.steps) : 0;
      const stateClass = r.state === "live" ? "live" : /^failed/i.test(r.status ?? "") ? "failed" : "";
      const stateText = r.state === "live" ? "● live" : r.finished ? "✓ ended" : /^failed/i.test(r.status ?? "") ? "✗ failed" : "■ ended early";
      return el("tr", { class: "clickable", onclick: e => { if (e.target.tagName !== "A") location.hash = href; } },
        el("td", { class: "name-cell" }, el("a", { href }, breakable(r.name)), el("div", { class: "path" }, breakable(`${r.root}: ${r.folder || "(top)"}`), " · ", goalTag(r))),
        el("td", { class: `state ${stateClass}`, title: r.status ?? "" }, stateText),
        el("td", { class: "num" }, `${fmtSteps(r.step)} / ${fmtSteps(r.steps)}`, el("span", { class: "bar", "aria-hidden": "true" }, el("span", { style: `width:${(progress * 100).toFixed(1)}%` }))),
        el("td", { class: "num" }, fmt(r.loss)),
        el("td", { class: "num", title: r.bestHeldOutStep !== null ? `at step ${INTEGER.format(r.bestHeldOutStep)}` : "" }, fmt(r.bestHeldOut)),
        el("td", { class: "num" }, r.tilesPerSecond === null ? "–" : NUMBER.format(r.tilesPerSecond)),
        el("td", { class: "num" }, r.state === "live" ? fmtMinutes(r.minutesLeft) : "–"),
        el("td", { class: "num" }, timeCell(r.lastWrite)));
    });
    body.replaceChildren(el("table", {},
      el("thead", {}, el("tr", {},
        el("th", { scope: "col" }, "Run"), el("th", { scope: "col" }, "State"), el("th", { scope: "col", class: "num" }, "Step"),
        el("th", { scope: "col", class: "num" }, "Loss"), el("th", { scope: "col", class: "num" }, "Best held-out"),
        el("th", { scope: "col", class: "num" }, "Tiles/s"), el("th", { scope: "col", class: "num" }, "Time left"),
        el("th", { scope: "col", class: "num" }, "Last line"))),
      el("tbody", {}, rows)));
  }

  const update = holdWhileHovered(body, note, next => { runs = next; render(); });
  runs = await api("/api/runs", ctx.abort.signal);
  render();
  ctx.timers.push(setInterval(async () => {
    try { update(await api("/api/runs", ctx.abort.signal)); } catch { /* the next poll tries again */ }
  }, 15000));
}

async function runView(ctx, id) {
  const head = el("div", { class: "card" });
  const segmentRow = el("div", { class: "toolbar", hidden: true });
  const chartTitle = el("h2", { text: "Loss against step" });
  const legend = el("div", { class: "legend" });
  const mainChart = el("div");
  const tableToggle = el("button", { type: "button", class: "control", "aria-pressed": "false", text: "Show the numbers" });
  const tableArea = el("div", { class: "table-wrap", hidden: true });
  const heldNote = el("p", { class: "held-note" });
  const termGrid = el("div", { class: "chart-grid" });
  const scores = el("div", { class: "card" });
  view.append(crumbs({ href: "#/runs", text: "Runs" }, { text: "run" }), head, scores, segmentRow,
    el("div", { class: "card" },
      el("div", { class: "card-head" }, chartTitle, el("span", { class: "muted small", text: "log scale" }), el("div", { class: "spacer" }), tableToggle),
      legend, heldNote, mainChart, tableArea),
    el("div", { class: "card" }, el("div", { class: "card-head" }, el("h2", { text: "The other terms" }), el("span", { class: "muted small", text: "each on its own scale" })), termGrid));

  let steps = [];
  let held = [];
  let after = 0;
  let heldAfter = 0;
  let run = null;
  let segment = null; // null: the last of the log's runs of its own
  let offered = [];   // the log's runs of their own (all of them when it only copies others)
  let logSegments = 1;
  let links = [];
  let arms = [];
  let drawnArms = "";
  let drawnHead = "";
  let lastLine = null; // the head's "Last line" time element
  const linkLine = el("dl", { class: "kv links" });
  let hovering = false;
  let pendingDraw = false;
  let overScores = false;

  tableToggle.addEventListener("click", () => {
    const on = tableToggle.getAttribute("aria-pressed") !== "true";
    tableToggle.setAttribute("aria-pressed", String(on));
    tableToggle.textContent = on ? "Hide the numbers" : "Show the numbers";
    tableArea.hidden = !on;
    if (on) drawTable();
  });
  // The Scores card sits above the charts and grows when a score arrives, so a pointer on the card or on a chart holds it too.
  for (const region of [mainChart, termGrid, scores]) {
    region.addEventListener("pointerenter", () => { if (region !== scores) hovering = true; else overScores = true; });
    region.addEventListener("pointerleave", () => {
      if (region !== scores) hovering = false; else overScores = false;
      if (pendingDraw && !hovering) { pendingDraw = false; heldNote.textContent = ""; draw(); }
      drawScores();
    });
  }

  function chosenSegment() {
    const last = offered.length ? offered[offered.length - 1] : steps.length ? steps[steps.length - 1].segment : 0;
    return segment ?? last;
  }

  // Where else the chosen run's lines are: the logs that copy it, or the runs it copies.
  function drawLinks() {
    const own = links.find(l => l.segment === chosenSegment());
    const linkTo = l => el("a", { href: `#/runs/${l.id}` }, breakable(`${l.folder ? `${l.folder}/` : ""}${l.name}.log${l.segments > 1 ? ` (run ${l.segment + 1})` : ""}`));
    const list = items => items.flatMap((l, i) => i ? [", ", linkTo(l)] : [linkTo(l)]);
    linkLine.replaceChildren(...[
      own?.copies.length ? [el("dt", { text: "Also in" }), el("dd", {}, list(own.copies))] : [],
      own?.copyOf.length ? [el("dt", { text: "Copies the lines of" }), el("dd", {}, list(own.copyOf))] : [],
    ].flat());
    linkLine.hidden = !own || (own.copies.length === 0 && own.copyOf.length === 0);
  }

  // Drawn again only when what it shows changed, so an ended run's poll never closes an open dropdown or drops focus.
  function headKey() {
    return JSON.stringify([run, links, offered, logSegments, chosenSegment()]);
  }

  function drawHead() {
    const key = headKey();
    if (key === drawnHead) {
      // "Last line: N min ago" counts with the clock, not with the data: the key holds the run, so its time is the same and
      // only the words move. Set the text alone: replacing the element would drop its hover title under the pointer.
      if (lastLine) lastLine.textContent = sinceText(run.lastWrite);
      return;
    }
    drawnHead = key;
    const r = run;
    lastLine = timeCell(r.lastWrite);
    const live = r.state === "live";
    head.replaceChildren(
      el("div", { class: "card-head" }, el("h1", { class: "session-name", text: r.name }),
        el("span", { class: `state ${live ? "live" : ""}`, text: live ? "● live" : r.finished ? "✓ ended" : "■ ended early" })),
      el("p", { class: "path" }, breakable(r.path)),
      el("dl", { class: "kv" },
        el("dt", { text: "Step" }), el("dd", { text: `${fmtSteps(r.step)} of ${fmtSteps(r.steps)}` }),
        el("dt", { text: "Loss" }), el("dd", { text: fmt(r.loss) }),
        el("dt", { text: "Best held-out" }), el("dd", { text: r.bestHeldOut === null ? "none logged" : `${fmt(r.bestHeldOut)} at step ${INTEGER.format(r.bestHeldOutStep)}` }),
        el("dt", { text: "Tiles per second" }), el("dd", { text: r.tilesPerSecond === null ? "–" : NUMBER.format(r.tilesPerSecond) }),
        el("dt", { text: "Time left" }), el("dd", { text: live ? fmtMinutes(r.minutesLeft) : "–" }),
        el("dt", { text: "Last line" }), el("dd", {}, lastLine),
        el("dt", { text: "Goal" }), el("dd", {}, GOAL_WORDS[r.goal] ?? r.goal, el("span", { class: "muted small", text: ` (${r.goalWhy})` })),
        r.status ? [el("dt", { text: "Status file" }), el("dd", { text: r.status })] : null),
      linkLine);
    drawLinks();
    if (offered.length > 1) {
      const select = el("select", { "aria-label": "Which run in this log" },
        offered.map(i => el("option", { value: String(i), text: `Run ${i + 1} of ${logSegments} in this log${i === logSegments - 1 ? " (the last)" : ""}` })));
      select.value = String(chosenSegment());
      select.addEventListener("change", () => { segment = Number(select.value); drawnHead = headKey(); drawLinks(); draw(); });
      segmentRow.replaceChildren(el("label", {}, "This log holds several runs:"), select);
      segmentRow.hidden = false;
    } else {
      segmentRow.replaceChildren();
      segmentRow.hidden = true;
    }
  }

  // Where the run's scores are: the Arms view's entries of its model's name (a score step's folder, a full step's row).
  // Drawn again only when they change, so a poll never rebuilds what the pointer is on.
  function drawScores() {
    // The key holds the readings themselves, so a score rewritten under the same labels is drawn again.
    const key = JSON.stringify(arms);
    if (key === drawnArms || hovering || overScores) return;
    drawnArms = key;
    const model = run.name.replace(/\.train$/i, "");
    scores.replaceChildren(
      el("div", { class: "card-head" }, el("h2", { text: "Scores" }), el("span", { class: "muted small", text: `the Arms view's entries named ${model}` })),
      ...(arms.length === 0
        ? [message(`No score of ${model} yet. A scoring step adds one under Arms when it writes its first report.`)]
        : arms.map(scoreEntry)));
  }

  // One entry: a link to its page, and its row.txt's readings as that page shows them; score.json's numbers stay there.
  function scoreEntry(a) {
    const fields = Object.entries(a.fields);
    const leaves = Object.keys(a.leaves).length;
    const counts = [a.set, a.reports ? `${INTEGER.format(a.reports)} reports` : null, leaves ? `${INTEGER.format(leaves)} numbers in score.json` : null].filter(Boolean).join(" · ");
    return el("div", { class: "score-entry" },
      el("h3", {}, el("a", { href: `#/arms/${a.id}` }, breakable(a.folder.split(/[\\/]/).pop() || a.name)), el("span", { class: "muted small", text: ` ${counts}` })),
      fields.length
        ? el("dl", { class: "kv" }, fields.map(([label, f]) => [el("dt", { text: label }), el("dd", { title: f.text, text: f.values })]))
        : el("p", { class: "muted small", text: "No row.txt beside it: its reports are on its page." }));
  }

  function draw() {
    const seg = chosenSegment();
    const ownSteps = steps.filter(s => s.segment === seg);
    const ownHeld = held.filter(h => h.segment === seg && h.heldOut !== null);
    const series = [
      { name: "Loss", cls: "1", points: ownSteps.filter(s => s.loss !== null && s.loss > 0).map(s => [s.step, s.loss]) },
      // Dots mark each held-out reading while there are few enough to tell apart; past that they only crowd the line.
      { name: "Held-out", cls: "2", points: ownHeld.filter(h => h.heldOut > 0).map(h => [h.step, h.heldOut]), dots: ownHeld.length <= 60 },
    ].filter(s => s.points.length > 0);
    legend.replaceChildren(...(series.length > 1 ? series.map(s => el("span", {}, el("span", { class: "key", style: `background:var(--series-${s.cls})` }), s.name)) : []));
    legend.hidden = series.length < 2;
    chartTitle.textContent = series.length > 1 ? "Loss and held-out against step" : series[0]?.name === "Held-out" ? "Held-out against step" : "Loss against step";
    mainChart.replaceChildren(series.length
      ? lineChart({ series, logY: true, height: 280, xLabel: "step", width: mainChart.clientWidth || 800 })
      : message("No step line in this run yet."));
    const termNames = [...new Set(ownSteps.flatMap(s => Object.keys(s.terms)))];
    const cards = termNames.map(name => {
      const points = ownSteps.filter(s => s.terms[name] !== null && s.terms[name] !== undefined).map(s => [s.step, s.terms[name]]);
      return { name, points, logY: points.length > 0 && points.every(p => p[1] > 0) };
    });
    cards.push({ name: "tiles/s", points: ownSteps.filter(s => s.rate !== null).map(s => [s.step, s.rate]), logY: false });
    const holders = cards.map(() => el("div"));
    termGrid.replaceChildren(...holders);
    // Each chart is drawn at its cell's width once the grid has laid the cells out, so its text is never scaled.
    cards.forEach((card, i) => holders[i].append(el("h3", { text: card.name }), card.points.length
      ? lineChart({ series: [{ name: card.name, cls: "1", points: card.points }], logY: card.logY, height: 160, xLabel: "step", width: holders[i].clientWidth || 320 })
      : message("no values")));
    if (!tableArea.hidden) drawTable();
  }

  function drawTable() {
    const seg = chosenSegment();
    const ownSteps = steps.filter(s => s.segment === seg);
    const heldAt = new Map(held.filter(h => h.segment === seg).map(h => [h.step, h]));
    const termNames = [...new Set(ownSteps.flatMap(s => Object.keys(s.terms)))];
    tableArea.replaceChildren(el("table", {},
      el("thead", {}, el("tr", {}, el("th", { class: "num" }, "Step"), el("th", { class: "num" }, "Loss"), el("th", { class: "num" }, "Held-out"),
        termNames.map(n => el("th", { class: "num" }, n)), el("th", { class: "num" }, "Tiles/s"), el("th", { class: "num" }, "Elapsed min"))),
      el("tbody", {}, ownSteps.map(s => el("tr", {},
        el("td", { class: "num" }, INTEGER.format(s.step)), el("td", { class: "num" }, fmt(s.loss)), el("td", { class: "num" }, fmt(heldAt.get(s.step)?.heldOut)),
        termNames.map(n => el("td", { class: "num" }, fmt(s.terms[n]))), el("td", { class: "num" }, fmt(s.rate)), el("td", { class: "num" }, fmt(s.elapsed)))))));
  }

  async function load() {
    const detail = await api(`/api/runs/${encodeURIComponent(id)}?after=${after}&heldAfter=${heldAfter}`, ctx.abort.signal);
    // The server answers from the cursors it was given, or from the start when the log was read again from its start.
    if (detail.after - detail.steps.length !== after || detail.heldAfter - detail.heldOut.length !== heldAfter) {
      steps = []; held = [];
    }
    steps = steps.concat(detail.steps);
    held = held.concat(detail.heldOut);
    after = detail.after;
    heldAfter = detail.heldAfter;
    run = detail.run;
    offered = detail.segments;
    logSegments = detail.logSegments;
    links = detail.links;
    arms = detail.arms;
    // A run that stopped being offered (it turned out to copy another) gives way to the log's last run of its own.
    if (segment !== null && !offered.includes(segment)) segment = null;
    return detail.steps.length + detail.heldOut.length;
  }

  await load();
  view.querySelector("nav span:last-child").textContent = run.name;
  drawHead();
  drawScores();
  draw();
  let drawnWidth = mainChart.clientWidth;
  const resize = new ResizeObserver(() => {
    if (hovering || mainChart.clientWidth === drawnWidth) return;
    drawnWidth = mainChart.clientWidth;
    draw();
  });
  resize.observe(mainChart);
  ctx.observers.push(resize);
  ctx.timers.push(setInterval(async () => {
    try {
      // An ended run is still asked after: its scores arrive once its training is over, and a stalled run may write again.
      const added = await load();
      drawHead();
      drawScores();
      if (added === 0) return;
      if (hovering) { pendingDraw = true; heldNote.textContent = "New steps arrived; the charts redraw when the pointer leaves them."; }
      else draw();
    } catch { /* the next poll tries again */ }
  }, 10000));
}

// A line chart drawn by hand: thin lines, a recessive grid, one y axis (log when asked), a crosshair that snaps to the
// nearest step and a tooltip listing every series there. Arrow keys move the crosshair when the chart has focus.
function lineChart({ series, logY, height, width, xLabel }) {
  const margin = { left: 58, right: 14, top: 10, bottom: 30 };
  const w = Math.max(240, Math.floor(width));
  const plotW = w - margin.left - margin.right;
  const plotH = height - margin.top - margin.bottom;
  const xs = series.flatMap(s => s.points.map(p => p[0]));
  const ys = series.flatMap(s => s.points.map(p => p[1])).filter(v => Number.isFinite(v) && (!logY || v > 0));
  let x0 = Math.min(...xs), x1 = Math.max(...xs);
  // One step line (a chain's summary keeps only each run's last): the axis runs from step 0 to it.
  if (x0 === x1) { x0 = Math.min(0, x0); x1 = Math.max(x1, x0 + 1); }
  let y0 = Math.min(...ys), y1 = Math.max(...ys);
  let yTicks;
  if (logY) {
    const lo = Math.floor(Math.log10(y0)), hi = Math.ceil(Math.log10(y1));
    y0 = 10 ** lo; y1 = 10 ** Math.max(hi, lo + 1);
    yTicks = [];
    const decades = Math.log10(y1 / y0);
    for (let e = lo; e <= Math.log10(y1) + 1e-9; e++) {
      for (const m of decades <= 2 ? [1, 2, 5] : [1]) {
        const v = m * 10 ** e;
        if (v >= y0 * (1 - 1e-9) && v <= y1 * (1 + 1e-9)) yTicks.push(v);
      }
    }
  } else {
    if (y0 === y1) { y0 -= Math.abs(y0) * 0.1 || 1; y1 += Math.abs(y1) * 0.1 || 1; }
    // The axis runs out to the nice ticks just past the data, so its top and bottom are labelled.
    yTicks = niceTicks(y0, y1, 4);
    const step = yTicks.length > 1 ? yTicks[1] - yTicks[0] : 0;
    if (step > 0) {
      if (yTicks[0] > y0) yTicks.unshift(Number((yTicks[0] - step).toPrecision(12)));
      if (yTicks[yTicks.length - 1] < y1) yTicks.push(Number((yTicks[yTicks.length - 1] + step).toPrecision(12)));
    }
    y0 = Math.min(y0, yTicks[0]); y1 = Math.max(y1, yTicks[yTicks.length - 1]);
  }
  const sx = v => margin.left + (v - x0) / (x1 - x0) * plotW;
  const sy = logY
    ? v => margin.top + plotH - (Math.log10(v) - Math.log10(y0)) / (Math.log10(y1) - Math.log10(y0)) * plotH
    : v => margin.top + plotH - (v - y0) / (y1 - y0) * plotH;
  const xTicks = niceTicks(x0, x1, Math.max(2, Math.floor(plotW / 90)));

  const root = svg("svg", { class: "chart", width: w, height, viewBox: `0 0 ${w} ${height}`, role: "img", tabindex: "0",
    "aria-label": `${series.map(s => s.name).join(" and ")} against ${xLabel}${logY ? ", log scale" : ""}; arrow keys read the values` });
  const grid = svg("g", { class: "grid" });
  for (const t of yTicks) {
    grid.append(svg("line", { x1: margin.left, x2: margin.left + plotW, y1: sy(t), y2: sy(t) }));
    root.append(svg("text", { x: margin.left - 6, y: sy(t) + 4, "text-anchor": "end", text: tickLabel(t, logY) }));
  }
  for (const t of xTicks) {
    if (t < x0 || t > x1) continue;
    root.append(svg("text", { x: sx(t), y: margin.top + plotH + 18, "text-anchor": "middle", text: fmtSteps(t) }));
  }
  root.prepend(grid);
  root.append(svg("g", { class: "axis" }, svg("line", { x1: margin.left, x2: margin.left + plotW, y1: margin.top + plotH, y2: margin.top + plotH })));
  for (const s of series) {
    const d = s.points.filter(p => !logY || p[1] > 0).map((p, i) => `${i ? "L" : "M"}${sx(p[0]).toFixed(1)},${sy(p[1]).toFixed(1)}`).join("");
    root.append(svg("path", { class: `series s${s.cls}`, d }));
    // A series of one point has no line to draw, so it is shown by its dot.
    if (s.dots || s.points.length === 1) for (const p of s.points) root.append(svg("circle", { class: `dot${s.cls}`, cx: sx(p[0]), cy: sy(p[1]), r: 4 }));
  }
  const cross = svg("line", { class: "crosshair", y1: margin.top, y2: margin.top + plotH, visibility: "hidden" });
  const marks = series.map(s => svg("circle", { class: `dot${s.cls}`, r: 4, visibility: "hidden" }));
  root.append(cross, ...marks);
  const allX = [...new Set(xs)].sort((a, b) => a - b);
  let focusIndex = allX.length - 1;

  function show(index, clientX, clientY) {
    focusIndex = index;
    const x = allX[index];
    cross.setAttribute("x1", sx(x)); cross.setAttribute("x2", sx(x)); cross.setAttribute("visibility", "visible");
    const rows = [];
    series.forEach((s, i) => {
      const nearest = nearestPoint(s.points, x);
      if (!nearest) { marks[i].setAttribute("visibility", "hidden"); return; }
      marks[i].setAttribute("cx", sx(nearest[0])); marks[i].setAttribute("cy", sy(nearest[1])); marks[i].setAttribute("visibility", "visible");
      rows.push(el("div", { class: "tip-row" }, el("span", { class: "key", style: `background:var(--series-${s.cls})` }),
        el("strong", { text: fmt(nearest[1]) }), el("span", { class: "muted", text: `${s.name}${nearest[0] !== x ? ` at ${INTEGER.format(nearest[0])}` : ""}` })));
    });
    tooltip.replaceChildren(el("div", { class: "muted", text: `step ${INTEGER.format(x)}` }), ...rows);
    tooltip.hidden = false;
    const box = root.getBoundingClientRect();
    const px = clientX ?? box.left + sx(x);
    const py = clientY ?? box.top + margin.top;
    const tw = tooltip.offsetWidth;
    tooltip.style.left = `${Math.min(window.innerWidth - tw - 8, px + 14)}px`;
    tooltip.style.top = `${Math.max(8, py - 10)}px`;
  }
  function hide() {
    cross.setAttribute("visibility", "hidden");
    marks.forEach(m => m.setAttribute("visibility", "hidden"));
    hideTip();
  }
  root.addEventListener("pointermove", e => {
    const box = root.getBoundingClientRect();
    const x = x0 + (e.clientX - box.left - margin.left) / plotW * (x1 - x0);
    show(nearestIndex(allX, x), e.clientX, e.clientY);
  });
  root.addEventListener("pointerleave", hide);
  root.addEventListener("blur", hide);
  root.addEventListener("keydown", e => {
    if (e.key === "ArrowLeft" || e.key === "ArrowRight") {
      e.preventDefault();
      show(Math.max(0, Math.min(allX.length - 1, focusIndex + (e.key === "ArrowLeft" ? -1 : 1))));
    } else if (e.key === "Escape") hide();
  });
  return root;
}

function hideTip() { tooltip.hidden = true; }

function nearestIndex(sorted, x) {
  let lo = 0, hi = sorted.length - 1;
  while (hi - lo > 1) { const mid = (lo + hi) >> 1; if (sorted[mid] < x) lo = mid; else hi = mid; }
  return Math.abs(sorted[lo] - x) <= Math.abs(sorted[hi] - x) ? lo : hi;
}

function nearestPoint(points, x) {
  let best = null;
  for (const p of points) if (!best || Math.abs(p[0] - x) < Math.abs(best[0] - x)) best = p;
  return best;
}

function niceTicks(lo, hi, count) {
  const span = hi - lo;
  const step0 = span / Math.max(1, count);
  const power = 10 ** Math.floor(Math.log10(step0));
  const step = [1, 2, 2.5, 5, 10].map(m => m * power).find(s => span / s <= count) ?? 10 * power;
  const ticks = [];
  for (let t = Math.ceil(lo / step) * step; t <= hi + step * 1e-9; t += step) ticks.push(Number(t.toPrecision(12)));
  if (ticks.length === 0) ticks.push(lo, hi);
  return ticks;
}

function tickLabel(value, logY) {
  if (logY) {
    const e = Math.floor(Math.log10(value) + 1e-9);
    const m = Math.round(value / 10 ** e);
    return e >= -2 && e <= 3 ? String(Number(value.toPrecision(3))) : `${m === 1 ? "" : m + "×"}1e${e}`;
  }
  return fmt(value);
}

// ---------------------------------------------------------------- tiles

const KIND_NAMES = { cache: "Cache", export: "Export", eval: "Eval set" };

// What a source's truth is, as the server names it (SourceDto.truth): real sky (the photo, or the photo less its stars),
// a synthetic sky, or not recorded. One place for the words and the filter, so every view says it the same way.
// The badge says real or synthetic (the words of design TIA-DSN2); the words beside it say which real.
const TRUTH_NAMES = { photo: "Real", plate: "Real", synthetic: "Synthetic", "not-recorded": "Not recorded" };
const TRUTH_DETAIL = { photo: "photo", plate: "starless plate", synthetic: "sky", "not-recorded": "" };
const TRUTH_FILTERS = [["all", "All"], ["real", "Real"], ["synthetic", "Synthetic"], ["not-recorded", "Not recorded"]];
function truthPasses(item, filter) {
  if (filter === "all") return true;
  if (filter === "real") return item.truth === "photo" || item.truth === "plate";
  return item.truth === filter;
}
// The draws' part of a source's truth words ("drawn stars on the truth (synthetic)"), or null.
function drawWords(item) {
  const at = item.truthWords?.indexOf("; draws: ") ?? -1;
  return at < 0 ? null : item.truthWords.slice(at + "; draws: ".length);
}
function truthTag(item) {
  const detail = TRUTH_DETAIL[item.truth];
  return el("span", { class: "truth-tag", title: item.truthWords },
    badge(item.truthBadge ?? TRUTH_NAMES[item.truth] ?? item.truth),
    detail ? el("span", { class: "muted small", text: ` ${detail}` }) : null);
}

// A column header that sorts its table: one sort state ({ key, dir }) per table; a click on the active column turns it round.
function sortHeader(label, key, sort, { numeric = false, onSort }) {
  const active = sort.key === key;
  return el("th", { scope: "col", class: numeric ? "num" : "", "aria-sort": active ? (sort.dir > 0 ? "ascending" : "descending") : "none" },
    el("button", { type: "button", class: "sort", title: `Sort by ${label}`, onclick: () => onSort({ key, dir: active ? -sort.dir : (numeric || key === "made" ? -1 : 1) }) },
      label, active ? (sort.dir > 0 ? " \u25B2" : " \u25BC") : ""));
}
function sortRows(rows, sort, value) {
  return [...rows].sort((x, y) => {
    const a = value(x, sort.key), b = value(y, sort.key);
    if (a === null && b === null) return 0;
    if (a === null) return 1;
    if (b === null) return -1;
    return (typeof a === "number" ? a - b : String(a).localeCompare(String(b))) * sort.dir;
  });
}

async function sourcesView(ctx) {
  const search = el("input", { type: "search", placeholder: "Filter by folder", "aria-label": "Filter sources" });
  const kinds = ["all", "cache", "export", "eval"];
  let kind = "all";
  let truth = "all";
  let sort = { key: "made", dir: -1 };
  const kindButtons = kinds.map(k => el("button", { type: "button", "aria-pressed": String(k === kind), text: k === "all" ? "All" : `${KIND_NAMES[k]}s`,
    onclick: () => { kind = k; kindButtons.forEach((b, i) => b.setAttribute("aria-pressed", String(kinds[i] === k))); render(); } }));
  const truthButtons = TRUTH_FILTERS.map(([value, text]) => el("button", { type: "button", "aria-pressed": String(value === truth), text,
    onclick: () => { truth = value; truthButtons.forEach((b, i) => b.setAttribute("aria-pressed", String(TRUTH_FILTERS[i][0] === value))); render(); } }));
  const count = el("span", { class: "muted small" });
  const body = el("div", { class: "table-wrap" });
  // The banner stands from the start with its count still to come, on a line of its own, so nothing below it moves when it does.
  const bannerCount = el("div", { class: "queue-banner-count", text: "Counting the open tiles" });
  const banner = el("div", { class: "card queue-banner" },
    el("div", {}, bannerCount, el("div", { text: "Every tile trains; the review is for finding faults, each fixed at its source and the tile re-made." })),
    el("div", { class: "spacer" }), el("a", { class: "button-link", href: "#/review", text: "Open the review queue" }));
  view.append(el("div", { class: "toolbar" }, search, goalSelect(() => render()), el("div", { class: "segmented", role: "group", "aria-label": "Kind" }, kindButtons),
    el("div", { class: "segmented", role: "group", "aria-label": "Truth" }, truthButtons), count), banner, el("div", { class: "card" }, body));
  const sources = await api("/api/sources", ctx.abort.signal);
  // The review column fills in after the table is drawn: opening every export's manifest is slow, and its failure costs only that column.
  let progress = new Map();
  let progressState = "loading";
  const plateCells = new Map();
  search.addEventListener("input", render);
  render();
  api("/api/review-progress", ctx.abort.signal).then(rows => {
    progress = new Map(rows.map(p => [p.id, p]));
    progressState = "loaded";
    render();
  }).catch(() => {
    progressState = "failed";
    render();
  });
  // The banner's counts take the queue's walk, which may still be counting exports: it comes after the table.
  api("/api/review-tiles?take=1", ctx.abort.signal).then(page => {
    const t = page.totals;
    showOpenCount(t);
    bannerCount.textContent = `${countText(t, "open")} tiles in ${INTEGER.format(t.exports)} exports are open.`;
    bannerCount.title = countingNote(t);
  }).catch(() => { bannerCount.textContent = "The open tiles could not be counted."; });

  // How many of an export's tiles are still open: every cell where no review has begun.
  function left(s) {
    if (s.kind !== "export") return null;
    const p = progress.get(s.id);
    return p ? p.counts.notReviewed + p.counts.changed : s.cells;
  }

  function value(s, key) {
    if (key === "made") return new Date(s.made).getTime();
    if (key === "cells") return s.cells;
    if (key === "left") return left(s);
    if (key === "plates") return s.plates;
    return s.name;
  }

  // Every state of the cell takes the room of the fullest, a bar over one line of words, so a row keeps its height when they come.
  function reviewCell(s) {
    const cell = (attrs, ...children) => el("td", { class: "review-cell", ...attrs }, el("div", { class: "review-cell-room small" }, ...children));
    const note = text => el("div", { class: "muted", text });
    if (s.kind !== "export") return cell({ title: "A cache's or eval set's tiles are reviewed on the export they were cut from" }, note("\u2013"));
    const p = progress.get(s.id);
    if (!p) {
      if (progressState === "loading") return cell({}, note("reading"));
      if (progressState === "failed") return cell({ title: "The review progress could not be read" }, note("reviews unavailable"));
      return cell({}, note(s.cells === null ? "none reviewed" : `${INTEGER.format(s.cells)} open, none reviewed`));
    }
    const open = p.counts.notReviewed + p.counts.changed;
    const words = `${INTEGER.format(open)} open, ${INTEGER.format(p.counts.clean)} look clean, ${INTEGER.format(p.counts.unclean)} to fix`;
    const share = n => `${p.cells > 0 ? n / p.cells * 100 : 0}%`;
    return cell({}, el("div", { class: "review-bar", role: "img", "aria-label": words },
      el("span", { class: "review-bar-clean", style: `width:${share(p.counts.clean)}` }), el("span", { class: "review-bar-unclean", style: `width:${share(p.counts.unclean)}` })),
      el("div", { text: words }));
  }

  // The plates a source was cut from and their objects, on two lines of one width, so a cell filled in later moves no row;
  // objects that do not fit are cut with every one of them named on hover. The server reads them in the background.
  function platesCell(s) {
    const td = el("td", { class: "small plates-cell" });
    fillPlates(td, s);
    plateCells.set(s.id, td);
    return td;
  }
  function fillPlates(td, s) {
    if (s.platesPending) {
      td.title = "";
      td.replaceChildren(el("div", { class: "muted", text: "reading" }), el("div", { text: "\u00a0" }));
    } else if (s.plates === null || s.plates === undefined) {
      td.title = "Its files do not say which plates it was cut from";
      td.replaceChildren(el("div", { class: "muted", text: "\u2013" }), el("div", { text: "\u00a0" }));
    } else {
      td.title = s.plateObjects.join("\n");
      td.replaceChildren(el("div", { text: `${INTEGER.format(s.plates)} plate${s.plates === 1 ? "" : "s"}` }),
        el("div", { class: "muted plates-objects", text: s.plateObjects.join(", ") }));
    }
  }
  ctx.timers.push(setInterval(async () => {
    if (!sources.some(s => s.platesPending)) return;
    const fresh = await api("/api/sources", ctx.abort.signal).catch(() => null);
    if (!fresh) return;
    const byId = new Map(fresh.map(s => [s.id, s]));
    for (const s of sources) {
      const now = byId.get(s.id);
      if (!now || !s.platesPending || now.platesPending) continue;
      Object.assign(s, { plates: now.plates, plateObjects: now.plateObjects, platesPending: false });
      const td = plateCells.get(s.id);
      if (td) fillPlates(td, s);
    }
  }, 4000));

  function render() {
    const text = search.value.trim().toLowerCase();
    const shown = sortRows(sources.filter(s => (kind === "all" || s.kind === kind) && truthPasses(s, truth) && goalPasses(s) && (!text || s.folder.toLowerCase().includes(text))), sort, value);
    count.textContent = `${shown.length} of ${sources.length} sources`;
    if (sources.length === 0) { body.replaceChildren(message("No cache, export or eval set found yet.")); return; }
    const onSort = next => { sort = next; render(); };
    plateCells.clear();
    body.replaceChildren(el("table", {},
      el("thead", {}, el("tr", {}, sortHeader("Source", "name", sort, { onSort }), sortHeader("Made", "made", sort, { onSort }), el("th", {}, "Truth"), el("th", {}, "Kind"),
        sortHeader("Cells", "cells", sort, { numeric: true, onSort }), sortHeader("Review", "left", sort, { numeric: true, onSort }),
        sortHeader("Input plates", "plates", sort, { numeric: true, onSort }), el("th", { class: "num" }, "Channels"), el("th", {}, "About"))),
      el("tbody", {}, shown.map(s => {
        const href = `#/tiles/${s.id}`;
        return el("tr", { class: "clickable", onclick: e => { if (e.target.tagName !== "A") location.hash = href; } },
          el("td", { class: "name-cell" }, el("a", { href }, breakable(s.name)), el("div", { class: "path" }, breakable(s.folder), " · ", goalTag(s))),
          el("td", { class: "nowrap" }, timeCell(s.made)),
          el("td", {}, truthTag(s)),
          el("td", { text: KIND_NAMES[s.kind] ?? s.kind }),
          el("td", { class: "num", text: s.cells === null ? "on opening" : INTEGER.format(s.cells) }),
          reviewCell(s),
          platesCell(s),
          el("td", { class: "num", text: s.channels ?? "\u2013" }),
          el("td", { class: "small muted", style: "overflow-wrap:anywhere", text: s.detail ?? "" }));
      }))));
  }
}

// The review queue: every export with truths to review, newest first, with how far its review has come. A row opens that
// export's review (reviewView); counts are read only for exports a review or a vision screen has begun on.
async function reviewQueueView(ctx) {
  let sort = { key: "made", dir: -1 };
  let truth = "all";
  const truthButtons = TRUTH_FILTERS.map(([value, text]) => el("button", { type: "button", "aria-pressed": String(value === truth), text,
    onclick: () => { truth = value; truthButtons.forEach(b => b.setAttribute("aria-pressed", String(b.textContent === text))); render(); } }));
  const count = el("span", { class: "muted small" });
  const body = el("div", { class: "table-wrap" });
  view.append(el("div", { class: "card" },
      el("div", { class: "card-head" }, el("h1", { text: "Review by export" }), el("a", { class: "small", href: "#/review", text: "Back to the queue" })),
      el("p", { class: "small muted", style: "margin:0", text: "The review is for finding faults, in the queue or on an export's review: every tile trains, and an export's clean list is there for a run that asks for it. Looking clean means no fault was seen, not that none is there; a fault marked is fixed at its source and the tile re-made. Counts appear once a review or a vision screen has begun." })),
    el("div", { class: "toolbar" }, el("div", { class: "segmented", role: "group", "aria-label": "Truth" }, truthButtons), count),
    el("div", { class: "card" }, body));
  body.replaceChildren(message("Reading the exports' reviews", "empty"));
  const items = await api("/api/review", ctx.abort.signal);
  render();

  function value(item, key) {
    if (key === "made") return new Date(item.made).getTime();
    if (key === "name") return item.name;
    if (key === "cells") return item.cells;
    if (key === "screened") return item.screened;
    return item.counts ? item.counts[key] : null;
  }

  function number(value) {
    return el("td", { class: "num", text: value === null || value === undefined ? "\u2013" : INTEGER.format(value) });
  }

  function render() {
    const shown = sortRows(items.filter(item => truthPasses(item, truth)), sort, value);
    count.textContent = `${shown.length} of ${items.length} exports`;
    if (items.length === 0) { body.replaceChildren(message("No export with truths to review: none names its truth in degrade-commands.jsonl, and no review has begun.")); return; }
    const onSort = next => { sort = next; render(); };
    body.replaceChildren(el("table", {},
      el("thead", {}, el("tr", {}, sortHeader("Export", "name", sort, { onSort }), sortHeader("Made", "made", sort, { onSort }), el("th", {}, "Truth"),
        sortHeader("Cells", "cells", sort, { numeric: true, onSort }), sortHeader("Look clean", "clean", sort, { numeric: true, onSort }),
        sortHeader("To fix", "unclean", sort, { numeric: true, onSort }), sortHeader("Changed since", "changed", sort, { numeric: true, onSort }),
        sortHeader("Not reviewed", "notReviewed", sort, { numeric: true, onSort }), sortHeader("Screened", "screened", sort, { numeric: true, onSort }))),
      el("tbody", {}, shown.map(item => {
        const href = `#/review/${item.id}`;
        return el("tr", { class: "clickable", onclick: e => { if (e.target.tagName !== "A") location.hash = href; } },
          el("td", { class: "name-cell" }, el("a", { href }, breakable(item.name)), el("div", { class: "path" }, breakable(item.folder)),
            item.problem ? el("div", { class: "small warn", text: item.problem }) : null),
          el("td", { class: "nowrap" }, timeCell(item.made)),
          el("td", {}, truthTag(item)),
          number(item.cells),
          ...(item.started && item.counts
            ? [number(item.counts.clean), number(item.counts.unclean), number(item.counts.changed), number(item.counts.notReviewed), number(item.screened)]
            : [el("td", { class: "muted small", colspan: "5", text: "not started" })]));
      }))));
  }
}

// ---------------------------------------------------------------- the review that works (design TIA-DSN2, #2882)

// The queue: one list of tiles across every export with truths to review, newest export first, one tile shown at a time with
// its photo, its first draw against its truth, and where it sits on its plate. One key per verdict, each moving on to the next
// tile still to judge. Every verdict goes to the export's own review (TileReviews), checked against the truth it was given on.

const QUEUE_SHOWS = [["open", "Open"], ["unclean", "To fix"], ["clean", "Looks clean"]];
const QUEUE_ORDERS = [["newest", "Newest first"], ["oldest", "Oldest first"], ["plate", "Plate position"]];
const QUEUE_PAGE = 40;
// When an export was cut, short: "21 Dec, 05:12"; the whole time is on hover (fullTime).
const SHORT_TIME = new Intl.DateTimeFormat(undefined, { day: "numeric", month: "short", hour: "2-digit", minute: "2-digit" });
// One key per stored fault (TileFault on the server). H is the design's "halo or ring": the store keeps it as residue, whose
// words say so, so R and H give the same verdict.
const VERDICT_KEYS = [
  { keys: ["s"], fault: "speckles" },
  { keys: ["r", "h"], fault: "residue" },
  { keys: ["x"], fault: "other" },
];

// A picture's badge in the server's words (TruthFinding.SkyBadge, DrawBadge); synthetic stands apart from real sky.
function badge(text) {
  const kind = text === "synthetic" ? "truth-synthetic" : text === "not recorded" ? "truth-not-recorded" : "truth-real";
  return el("span", { class: `truth-badge ${kind}`, text });
}

// Where a state counts in the queue's totals: open is not reviewed, or changed since it was marked.
function totalKey(state) {
  return state === "clean" ? "clean" : state === "unclean" ? "unclean" : "open";
}

// A count that is a floor while exports are still being counted: "1,284+", and why on hover (countingNote).
function countText(totals, key) {
  const approximate = key === "open" && totals.exportsApproximate > 0 ? "~" : "";
  return `${approximate}${INTEGER.format(totals[key])}${key === "open" && totals.exportsCounting > 0 ? "+" : ""}`;
}

function countingNote(totals) {
  const approximate = totals.exportsApproximate > 0
    ? ` ${INTEGER.format(totals.exportsApproximate)} unstarted exports are counted by their manifest rows, up to about 2% above their cells, until each is opened.`
    : "";
  return (totals.exportsCounting > 0
    ? `${INTEGER.format(totals.exportsCounting)} of ${INTEGER.format(totals.exports)} exports are still being counted; the open count grows until they are.`
    : `Over the ${INTEGER.format(totals.exports)} exports with truths to review.`) + approximate;
}

// The header's Review link carries the open count, as the design's bar does.
function showOpenCount(totals) {
  const link = document.querySelector('nav [data-view="review"]');
  if (!link || !totals) return;
  link.textContent = `Review ${countText(totals, "open")}`;
  link.title = countingNote(totals);
}

// What a tile's verdict says, in words; when, short (the whole time is the caller's hover).
function verdictWords(state, faults, at) {
  const when = at ? `, ${SHORT_TIME.format(new Date(at))}` : "";
  if (state === "clean") return `Marked as looking clean${when}`;
  if (state === "unclean") return `Marked to fix${faults?.length ? `: ${faults.map(f => FAULT_WORDS[f] ?? f).join(", ").toLowerCase()}` : ""}${when}`;
  if (state === "changed") return "Changed since it was marked: open again, to be looked at";
  return "Open: not looked at yet";
}

// A verdict is on a truth the reviewer can see: both review pages hold where their tile's truth is ("loading", "shown" or
// "missing") and ask here first. Null when a verdict counts, else why it was not kept.
const STILL_LOADING = "Not marked: the truth is still loading.";
function whyNotJudged(truth) {
  return truth === "shown" ? null : truth === "missing" ? "Not marked: the truth is not on screen, so there is nothing to judge." : STILL_LOADING;
}

// Draw 1 and the truth in one view: the draw left of a line the reviewer drags (or moves with the arrow keys), the truth right
// of it, both as stored and on one scale, so what differs across the line is what the draw adds. A tile with no draw to set
// beside its truth shows the truth whole.
function halfHalf() {
  const truth = el("canvas", { width: "256", height: "256" });
  const draw = el("canvas", { width: "256", height: "256", class: "hh-draw" });
  const line = el("div", { class: "hh-line", role: "slider", tabindex: "0", "aria-label": "Where draw 1 ends and the truth begins",
    "aria-valuemin": "0", "aria-valuemax": "100" });
  const box = el("div", { class: "hh" }, truth, draw, line);
  let at = 50;
  let dragging = false;
  const set = percent => {
    at = Math.max(0, Math.min(100, percent));
    draw.style.clipPath = `inset(0 ${100 - at}% 0 0)`;
    line.style.left = `${at}%`;
    line.setAttribute("aria-valuenow", String(Math.round(at)));
    line.setAttribute("aria-valuetext", `draw 1 on the left ${Math.round(at)} %`);
  };
  const follow = e => {
    const r = box.getBoundingClientRect();
    set((e.clientX - r.left) / r.width * 100);
  };
  box.addEventListener("pointerdown", e => { dragging = true; box.setPointerCapture(e.pointerId); follow(e); e.preventDefault(); });
  box.addEventListener("pointermove", e => { if (dragging) follow(e); });
  box.addEventListener("pointerup", () => { dragging = false; });
  box.addEventListener("pointercancel", () => { dragging = false; });
  line.addEventListener("keydown", e => {
    const step = { ArrowLeft: -5, ArrowRight: 5 }[e.key];
    if (step !== undefined) { e.preventDefault(); e.stopPropagation(); set(at + step); }
    else if (e.key === "Home" || e.key === "End") { e.preventDefault(); e.stopPropagation(); set(e.key === "Home" ? 0 : 100); }
  });
  set(50);
  return { box, truth, draw, showWhole: on => { draw.hidden = line.hidden = on; } };
}

// A frame of the queue: its heading (name and badge), a view of one tile pixel to one screen pixel at 100 %, and a caption
// that wraps.
function queueFrame(className = "") {
  const head = el("div", { class: "frame-head" });
  const body = el("div", { class: `queue-view ${className}` });
  const note = el("div", { class: "loading", text: "Loading" });
  const caption = el("div", { class: "small muted frame-caption" });
  return { head, body, note, caption, figure: el("figure", { class: "card queue-frame" }, head, body, caption) };
}

// The plate thumbnail: the session's whole master, small, with the cell's square on it (the server's X-Plate-Box, in the
// thumbnail's pixels). Resolves to its label, or throws with why there is none. A plate can take seconds, so one that arrives
// after the reviewer has moved on (isCurrent) resolves to null and leaves the picture to the tile on screen.
async function loadPlate(exportId, cell, img, square, signal, isCurrent) {
  const response = await fetch(`/api/plate/${encodeURIComponent(exportId)}/${cell}`, { signal });
  if (!response.ok) throw new Error((await response.json().catch(() => ({}))).error ?? `${response.status} ${response.statusText}`);
  const [bx, by, bs] = (response.headers.get("X-Plate-Box") ?? "0,0,0").split(",").map(Number);
  const [w, h] = (response.headers.get("X-Plate-Size") ?? "1,1").split(",").map(Number);
  const picture = await response.blob();
  if (!isCurrent()) return null;
  const url = URL.createObjectURL(picture);
  if (img.dataset.url) URL.revokeObjectURL(img.dataset.url);
  img.dataset.url = url;
  img.src = url;
  img.style.aspectRatio = `${w} / ${h}`;
  Object.assign(square.style, { left: `${bx / w * 100}%`, top: `${by / h * 100}%`, width: `${bs / w * 100}%`, height: `${bs / h * 100}%` });
  square.hidden = false;
  return response.headers.get("X-Plate-Label") ?? "";
}

async function reviewTilesView(ctx) {
  let show = QUEUE_SHOWS.some(([v]) => v === ctx.query.get("show")) ? ctx.query.get("show") : "open";
  const stored = localStorage.getItem("board-queue-order");
  let order = QUEUE_ORDERS.some(([v]) => v === stored) ? stored : "newest";
  let items = [];
  let next = null;
  let totals = null;
  let at = -1;
  let detail = null;
  let unreadable = null;
  let busy = false;
  // The next page while it is read, so that all who need it wait for the one read: go() asks ahead, advance() runs into it.
  let reading = null;
  let generation = 0;
  // A link to one tile (#/review?tile=<export>/<cell>, the address the queue keeps as it moves): the first page opens at it.
  let linkedTile = (ctx.query.get("tile") ?? "").replace("/", ":") || null;
  // Whether this list began at a linked tile (a reload does too): the tiles before it are not in it, so its end is not the queue's.
  let beganAtLink = false;
  // Where the first page reload() asks for stands: "reading", "read" or "failed". Until it is read an empty list says nothing
  // about the queue. A failed read is asked for again by Space, at the same linked tile.
  let listed = "reading";
  let failedLink = null;
  let failedNote = "";
  const STILL_READING = "Still reading the queue.";
  const READING_NEXT = "Reading the next tiles";
  const NEXT_UNREAD = "The next tiles could not be read; Space tries again.";
  // Verdicts kept since the page loaded. A count read from the server is taken only when no verdict was given or in flight
  // while it was read: a verdict counts itself on the page, so a count that already holds it would count it twice.
  let marks = 0;
  function takeTotals(fresh, marksWhenAsked) {
    if (marksWhenAsked !== marks || busy) return;
    totals = fresh;
    showTotals();
  }

  // The filters, then the counts; the To fix chip leads to the tiles marked with a fault, grouped by what to fix.
  const folder = el("input", { type: "search", placeholder: "Filter by folder", "aria-label": "Filter by folder" });
  let folderTimer = 0;
  folder.addEventListener("input", () => { clearTimeout(folderTimer); folderTimer = setTimeout(reload, 300); });
  const showButtons = QUEUE_SHOWS.map(([value, text]) => el("button", { type: "button", "aria-pressed": String(value === show), text,
    onclick: () => { show = value; showButtons.forEach((b, i) => b.setAttribute("aria-pressed", String(QUEUE_SHOWS[i][0] === value))); reload(); } }));
  const orderSelect = el("select", { "aria-label": "Order" }, QUEUE_ORDERS.map(([value, text]) => el("option", { value, text })));
  orderSelect.value = order;
  orderSelect.addEventListener("change", () => { order = orderSelect.value; localStorage.setItem("board-queue-order", order); reload(); });
  const openChip = el("span", { class: "count-chip" });
  const cleanChip = el("span", { class: "count-chip good" });
  const toFixChip = el("a", { class: "count-chip bad", href: "#/review/to-fix", title: "The tiles marked with a fault: what to fix at its source, so the tile can be re-made" });
  view.append(el("div", { class: "toolbar" },
    el("label", {}, "Goal", goalSelect(() => reload())),
    el("span", { class: "toolbar-label", text: "Show" }), el("div", { class: "segmented", role: "group", "aria-label": "Show" }, showButtons),
    el("label", {}, "Order", orderSelect), folder,
    el("div", { class: "spacer" }), openChip, cleanChip, toFixChip,
    el("a", { class: "small", href: "#/review/exports", title: "Every export with its counts, and each one's clean list", text: "By export" })));

  // The list on the left: one row height; an export's name cut short shows whole on hover.
  const listHead = el("span", { class: "small muted" });
  const fromTop = el("a", { class: "small", hidden: true, text: "From the top", title: "The queue opened at a linked tile; this goes to the top of the queue" });
  const list = el("ol", { class: "queue-list", "aria-label": "Tiles" });
  const more = el("button", { type: "button", class: "control", text: "Show more", hidden: true, onclick: () => loadMore() });
  const listNote = el("p", { class: "small muted", style: "margin:6px 0 0" });
  const listPanel = el("div", { class: "card queue-panel" },
    el("div", { class: "card-head" }, el("h2", { text: "Queue" }), listHead, fromTop),
    list, el("div", { class: "pager" }, more), listNote,
    el("p", { class: "small muted", style: "margin:6px 0 0", text: "The review is for finding faults; every tile trains. Looks clean means no fault was seen, not that none is there. A fault marked is fixed at its source and the tile re-made, then judged again." }));

  // The tile: what it is, then its three frames, then the verdict.
  const goalBox = el("span");
  const stateLine = el("span", { class: "small" });
  const madeLine = el("span", { class: "small muted" });
  const title = el("h2", { class: "queue-title" });
  const sessionLine = el("p", { class: "small muted session-name", style: "margin:2px 0 0" });
  const position = el("span", { class: "small muted" });
  const progress = el("progress", { max: "1", value: "0", class: "queue-progress" });
  const progressText = el("span", { class: "small muted" });
  const head = el("div", { class: "card queue-head" },
    el("div", { class: "queue-head-main" }, el("div", { class: "row-tight" }, goalBox, stateLine, madeLine), title, sessionLine),
    el("div", { class: "queue-head-side" }, position, progress, progressText));

  const input = queueFrame();
  const inputCanvas = el("canvas", { width: "256", height: "256" });
  input.body.append(inputCanvas, input.note);
  const pair = queueFrame();
  const halves = halfHalf();
  pair.body.append(halves.box, pair.note);
  const plate = queueFrame("plate-view");
  const plateImg = el("img", { alt: "The whole plate, small, with the cell marked" });
  const plateSquare = el("div", { class: "plate-square", hidden: true });
  plate.body.append(el("div", { class: "plate-wrap" }, plateImg, plateSquare), plate.note);
  const plateLink = el("a", { class: "small" });
  const frames = el("div", { class: "queue-frames" }, input.figure, pair.figure, plate.figure);

  const cleanButton = el("button", { type: "button", class: "control verdict", onclick: () => mark(true, null),
    title: "No fault seen: key C. It does not say none is there, only that none showed at this stretch" }, "Looks clean", el("kbd", { text: "C" }));
  const faultButtons = VERDICT_KEYS.map(v => el("button", { type: "button", class: "control verdict", onclick: () => mark(false, v.fault),
    title: `To fix, ${FAULT_WORDS[v.fault].toLowerCase()}: key ${v.keys.map(k => k.toUpperCase()).join(" or ")}` },
    FAULT_WORDS[v.fault], el("kbd", { text: v.keys.map(k => k.toUpperCase()).join(" ") })));
  const skipButton = el("button", { type: "button", class: "control verdict", onclick: () => advance() }, "Skip", el("kbd", { text: "Space" }));
  const compare = el("a", { class: "button-link", text: "Compare in depth" });
  const status = el("p", { class: "review-status", role: "status" });
  const verdict = el("div", { class: "card queue-verdict" },
    el("div", { class: "review-row" }, el("span", { class: "verdict-ask", text: "Does the truth look clean?" }), cleanButton,
      el("span", { class: "muted", text: "To fix:" }), faultButtons, el("div", { class: "spacer" }), skipButton, compare),
    status,
    el("p", { class: "hint", text: "C marks the truth as looking clean; S, R (or H) and X mark it to fix with that fault; Space skips. Each moves on to the next tile still to judge. J and K, or the down and up arrows, move without marking; the left and right arrows move the line between draw 1 and the truth while it has the focus." }));
  const empty = el("div", { class: "card", hidden: true });
  const main = el("div", { class: "queue-main" }, head, frames, verdict, empty);
  view.append(el("div", { class: "queue-layout" }, listPanel, main));

  function showTotals() {
    if (!totals) return;
    openChip.textContent = `${countText(totals, "open")} open`;
    openChip.title = countingNote(totals);
    cleanChip.textContent = `${INTEGER.format(totals.clean)} look clean`;
    toFixChip.textContent = `${INTEGER.format(totals.unclean)} to fix`;
    const all = totals.open + totals.clean + totals.unclean;
    progress.max = String(Math.max(1, all));
    progress.value = String(totals.clean);
    progressText.textContent = `${INTEGER.format(totals.clean)} of ${countText({ ...totals, open: all }, "open")} tiles look clean`;
    progressText.title = countingNote(totals);
    showOpenCount(totals);
    positionText();
  }

  function positionText() {
    if (!totals || at < 0) { position.textContent = ""; return; }
    const label = QUEUE_SHOWS.find(([v]) => v === show)[1].toLowerCase();
    // A linked tile comes first whatever its state; one outside this Show is not counted in it.
    if (totalKey(items[at].listedState) !== show) { position.textContent = `From a link, not one of the ${countText(totals, show)} ${label}`; return; }
    const before = items.slice(0, at).filter(i => totalKey(i.listedState) === show).length;
    position.textContent = `${INTEGER.format(before + 1)} of ${countText(totals, show)} ${label}`;
  }

  function listHeadText() {
    const which = { open: "open tiles", unclean: "tiles to fix", clean: "tiles that look clean" }[show];
    listHead.textContent = `${which}, ${QUEUE_ORDERS.find(([v]) => v === order)[1].toLowerCase()}`;
  }

  // A row keeps its place when its tile is marked (nothing moves under the pointer); it says what it was marked.
  function rowOf(item, i) {
    const marked = item.state !== item.listedState;
    const button = el("button", { type: "button", class: "queue-row", "aria-current": i === at ? "true" : null, onclick: () => go(i) },
      el("img", { src: `/api/thumb/${encodeURIComponent(item.export)}/${item.cell}.png`, alt: "", width: "40", height: "40", loading: "lazy" }),
      el("span", { class: "queue-row-text" },
        el("span", { class: "queue-row-name" }, `cell ${item.cell}`,
          marked ? el("span", { class: `small ${item.state === "clean" ? "good" : "bad"}`, text: ` ${item.state === "clean" ? "looks clean" : item.state === "unclean" ? "to fix" : "open"}` }) : null),
        el("span", { class: "small muted queue-row-export", text: item.exportName, title: `${item.exportName}\n${item.session}` })),
      el("span", { class: "small queue-row-goal", text: GOAL_WORDS[item.goal] ?? item.goal }),
      el("time", { class: "small muted queue-row-age", datetime: item.made, title: fullTime(item.made), text: sinceText(item.made) }));
    return el("li", {}, button);
  }

  function listNoteText() {
    more.hidden = !next;
    listNote.textContent = items.length === 0 ? "" : next ? `${INTEGER.format(items.length)} tiles listed; more load as you go.`
      : beganAtLink ? `${INTEGER.format(items.length)} tiles; after them, those before the tile this page opened at.`
      : `${INTEGER.format(items.length)} tiles: the end of the list.`;
  }

  function renderRow(i) {
    const li = list.children[i];
    if (li) li.replaceWith(rowOf(items[i], i));
  }

  function select(i) {
    for (const old of list.querySelectorAll('[aria-current="true"]')) old.removeAttribute("aria-current");
    const row = list.children[i]?.firstChild;
    if (row) { row.setAttribute("aria-current", "true"); row.scrollIntoView({ block: "nearest" }); }
  }

  function query(take, cursor, linkAt) {
    const q = new URLSearchParams({ show, order, take: String(take) });
    const goal = currentGoal();
    if (goal !== "all") q.set("goal", goal);
    if (folder.value.trim()) q.set("folder", folder.value.trim());
    if (cursor) q.set("cursor", cursor);
    else if (linkAt) q.set("at", linkAt);
    return `/api/review-tiles?${q}`;
  }

  async function fetchPage(cursor, linkAt) {
    const page = await api(query(QUEUE_PAGE, cursor, linkAt), ctx.abort.signal);
    // The state each tile had when it was listed: a verdict changes its state, never its place in the list.
    for (const item of page.items) item.listedState = item.state;
    return page;
  }

  async function reload() {
    const gen = ++generation;
    items = []; next = null; at = -1; detail = null; reading = null; beganAtLink = false; listed = "reading";
    listHeadText();
    list.replaceChildren();
    more.hidden = true;
    listNote.textContent = "Reading the queue";
    // An empty card up from the last list says nothing about this one. It is reworded, not hidden, so nothing moves.
    if (!empty.hidden) empty.replaceChildren(message("Reading the queue"));
    // A link is used once: changing the show or a filter starts at the top.
    const linkAt = linkedTile;
    linkedTile = null;
    fromTop.hidden = !linkAt;
    fromTop.href = show === "open" ? "#/review" : `#/review?show=${show}`;
    let page;
    try {
      page = await fetchPage(null, linkAt);
    } catch (error) {
      if (error.name === "AbortError" || gen !== generation) return;
      listed = "failed";
      failedLink = linkAt;
      failedNote = `The queue could not be read (${error.message}); Space tries again.`;
      listNote.textContent = status.textContent = failedNote;
      // The status line is in the verdict card, which an empty list hides, so the empty card says it too.
      if (!empty.hidden) empty.replaceChildren(message(failedNote, "empty error"));
      return;
    }
    if (gen !== generation) return;
    listed = "read";
    if (status.textContent === STILL_READING || status.textContent === failedNote) status.textContent = "";
    ({ items, next, totals } = page);
    const stale = linkAt && !(items[0] && `${items[0].export}:${items[0].cell}` === linkAt);
    beganAtLink = Boolean(linkAt) && !stale;
    list.replaceChildren(...items.map(rowOf));
    listNoteText();
    showTotals();
    const staleText = "The linked tile is not on the board any more, so the queue starts at the top.";
    if (items.length > 0) {
      await go(0);
      // go() may have left "could not be read" in the status, and a newer reload may have started meanwhile: neither is overwritten.
      if (stale && !unreadable && gen === generation) status.textContent = staleText;
    } else {
      showEmpty();
      // The verdict card is hidden when the queue is empty, so the note goes where it still shows.
      if (stale) empty.append(" ", staleText);
    }
  }

  // Reads the next page, or waits for the read already under way. Resolves to whether the list grew.
  function loadMore() {
    if (!next) return Promise.resolve(false);
    if (!reading) {
      const mine = readMore().finally(() => { if (reading === mine) reading = null; });
      reading = mine;
    }
    return reading;
  }

  async function readMore() {
    const gen = generation;
    const marksWhenAsked = busy ? -1 : marks;
    try {
      const page = await fetchPage(next);
      if (gen !== generation) return false;
      const from = items.length;
      items.push(...page.items);
      next = page.next;
      list.append(...page.items.map((item, k) => rowOf(item, from + k)));
      listNoteText();
      takeTotals(page.totals, marksWhenAsked);
      return true;
    } catch (error) {
      if (error.name !== "AbortError" && gen === generation) listNote.textContent = `More tiles could not be read: ${error.message}`;
      return false;
    }
  }

  // The address follows the tile shown, so it can be copied, bookmarked or reloaded. replaceState fires no hashchange, so nothing
  // routes again; the theme's re-route reads it and opens at the same tile.
  function keepAddress(item) {
    const showPart = show === "open" ? "" : `show=${show}&`;
    history.replaceState(null, "", `${location.pathname}${location.search}#/review?${showPart}tile=${encodeURIComponent(item.export)}/${item.cell}`);
  }

  function showEmpty() {
    history.replaceState(null, "", `${location.pathname}${location.search}#/review${show === "open" ? "" : `?show=${show}`}`);
    head.hidden = frames.hidden = verdict.hidden = true;
    empty.hidden = false;
    empty.replaceChildren(message({ open: "Nothing left to review with these filters: every tile they keep has a verdict.",
      unclean: "No tile is marked to fix with these filters.", clean: "No tile has been marked as looking clean with these filters yet." }[show]));
  }

  async function go(i) {
    if (i < 0 || i >= items.length) return;
    at = i;
    select(i);
    positionText();
    head.hidden = frames.hidden = verdict.hidden = false;
    empty.hidden = true;
    const item = items[i];
    keepAddress(item);
    if (i >= items.length - 5) loadMore();
    let shown;
    try {
      shown = await api(`/api/review/${encodeURIComponent(item.export)}/${item.cell}`, ctx.abort.signal);
    } catch (error) {
      if (error.name === "AbortError" || items[at] !== item) return;
      unreadable = item;
      status.textContent = `This tile could not be read: ${error.message}`;
      return;
    }
    if (items[at] !== item) return;
    if (unreadable) status.textContent = "";
    unreadable = null;
    showTile(item, shown);
  }

  function showTile(item, shown) {
    // truth: where the picture a verdict is on stands (whyNotJudged). A read that ends after the reviewer has moved on is not
    // this tile's any more, and touches nothing.
    const mine = { item, cell: shown, truth: "loading" };
    detail = mine;
    const isCurrent = () => detail === mine;
    goalBox.replaceChildren(goalTag(item));
    stateLine.className = `small state-${shown.state}`;
    stateLine.textContent = verdictWords(shown.state, shown.verdict?.faults, shown.verdict?.at);
    stateLine.title = shown.verdict?.at ? `Marked ${fullTime(shown.verdict.at)}` : "";
    madeLine.textContent = `cut ${SHORT_TIME.format(new Date(item.made))}, ${sinceText(item.made)}`;
    madeLine.title = fullTime(item.made);
    title.replaceChildren(breakable(`${item.exportName}, cell ${item.cell}`));
    sessionLine.textContent = `${shown.cell.session} | origin x ${shown.cell.x}, y ${shown.cell.y}`;
    compare.href = `#/tiles/${item.export}/${item.cell}`;

    input.head.replaceChildren(el("span", { class: "frame-name", text: "Input" }), badge(item.photoBadge));
    // At most the four lines the caption reserves, the whole label on hover: a longer one would move the verdict's buttons where
    // the frames wrap.
    const photoWords = shown.photo ? (shown.photoLabel ?? "") : "";
    input.caption.replaceChildren(el("div", { class: "four-lines", text: photoWords, title: photoWords }));
    pair.head.replaceChildren(el("span", { class: "frame-name", text: "draw 1" }), badge(item.drawBadge),
      el("span", { class: "muted", text: "|" }), el("span", { class: "frame-name", text: "truth" }), badge(item.truthBadge));
    pair.caption.replaceChildren(el("div", { text: `Left of the line: ${shown.inputLabel ?? "draw 1"}, what the network sees.` }),
      el("div", { text: `Right: ${item.truthWords}, what it must give back.` }));
    plate.head.replaceChildren(el("span", { class: "frame-name", text: "On the plate" }), badge(item.photoBadge));
    plate.caption.replaceChildren(el("div", { text: "Reading the plate" }));
    plateLink.href = `#/tiles/${item.export}`;
    plateLink.textContent = `All ${INTEGER.format(item.exportCells)} tiles of this source`;

    const paint = (canvas, frame) => {
      canvas.getContext("2d").clearRect(0, 0, canvas.width, canvas.height);
      if (!frame) return Promise.resolve(false);
      return fetchTile(item.export, item.cell, frame, ctx.abort.signal).then(tile => {
        if (!isCurrent()) return false;
        canvas.width = tile.width;
        canvas.height = tile.height;
        canvas.getContext("2d").putImageData(tileImage(tile, false), 0, 0);
        return true;
      });
    };
    input.note.hidden = false;
    input.note.textContent = "Loading";
    paint(inputCanvas, shown.photo).then(painted => {
      if (!isCurrent()) return;
      if (painted) input.note.hidden = true;
      else input.note.textContent = "No photo: this export wrote none (dataset degrade --photo-tiles) and no bake the board indexes holds the session's master.";
    }).catch(error => {
      if (error.name !== "AbortError" && isCurrent()) input.note.textContent = `Could not read it: ${error.message}`;
    });

    // The truth is what is judged, so a draw that is missing or cannot be read takes only its own half with it.
    pair.note.hidden = false;
    pair.note.textContent = "Loading";
    halves.showWhole(false);
    const withoutDraw = paint(halves.draw, shown.input).then(painted => painted ? null : "This cell has no first draw",
      error => `Draw 1 could not be read (${error.message})`);
    Promise.all([paint(halves.truth, shown.truth), withoutDraw]).then(([painted, why]) => {
      if (!isCurrent()) return;
      if (!painted) {
        mine.truth = "missing";
        pair.note.textContent = "This cell has no truth tile";
        return;
      }
      if (why) {
        halves.showWhole(true);
        pair.head.replaceChildren(el("span", { class: "frame-name", text: "truth" }), badge(item.truthBadge));
        pair.caption.replaceChildren(el("div", { text: `${why}, so the truth is shown whole.` }), el("div", { text: `${item.truthWords}, what the network must give back.` }));
      }
      pair.note.hidden = true;
      mine.truth = "shown";
      if (status.textContent === STILL_LOADING) status.textContent = "";
    }).catch(error => {
      if (error.name === "AbortError" || !isCurrent()) return;
      mine.truth = "missing";
      pair.note.textContent = `Could not read the truth: ${error.message}`;
    });

    plateSquare.hidden = true;
    plateImg.removeAttribute("src");
    plate.note.hidden = false;
    plate.note.textContent = "Loading";
    loadPlate(item.export, item.cell, plateImg, plateSquare, ctx.abort.signal, isCurrent).then(label => {
      if (label === null || !isCurrent()) return;
      plate.note.hidden = true;
      // One line, the whole label on hover: the plate is the tallest frame of its row, so a caption that grew with the label's
      // words would move the verdict's buttons when the plate arrives.
      plate.caption.replaceChildren(el("div", { class: "one-line", text: label, title: label }),
        el("div", { class: "row-tight" }, el("span", { class: "plate-legend" }), el("span", { text: `cell ${item.cell}, x ${shown.cell.x}, y ${shown.cell.y}` })),
        plateLink);
    }).catch(error => {
      if (error.name === "AbortError" || !isCurrent()) return;
      plate.note.textContent = `No plate: ${error.message}`;
      plate.caption.replaceChildren(plateLink);
    });
  }

  // The next tile after the shown one still to judge under this Show; more are read when the list runs out. A list that began at
  // a linked tile goes on from the top at its end, where the tiles before that one are.
  async function advance() {
    if (busy) return;
    if (listed === "reading") { status.textContent = STILL_READING; return; }
    if (listed === "failed") {
      status.textContent = STILL_READING;
      linkedTile = failedLink;
      await reload();
      return;
    }
    const from = at;
    const gen = generation;
    const after = () => items.findIndex((item, k) => k > from && totalKey(item.state) === show);
    let j = after();
    if (j < 0 && next) {
      // What a read said of itself is not put back once it is over.
      const said = [READING_NEXT, NEXT_UNREAD].includes(status.textContent) ? "" : status.textContent;
      status.textContent = READING_NEXT;
      const grew = await loadMore();
      // The reviewer went elsewhere, or changed the filters, while they were read: the read is over all the same.
      if (status.textContent === READING_NEXT) status.textContent = said;
      if (gen !== generation || at !== from) return;
      if (!grew) { status.textContent = NEXT_UNREAD; return; }
      j = after();
    }
    if (j >= 0) { await go(j); return; }
    if (beganAtLink) {
      await reload();
      if (gen + 1 === generation && listed === "read" && items.length > 0 && !unreadable) status.textContent = "On from the top of the queue, for the tiles before the one this page opened at.";
      return;
    }
    status.textContent = items.some(item => totalKey(item.state) === show)
      ? "That was the last one in the list; some above it are still to judge."
      : "Nothing left to judge with these filters.";
  }

  // A verdict is on the tile on screen, only once it is the selected one and its truth is drawn: a key pressed after J, K, a click
  // or the last verdict, before the next tile has loaded, would otherwise land on the tile still showing, or on none.
  async function mark(clean, fault) {
    if (!detail || busy) return;
    if (detail.item !== items[at]) {
      status.textContent = unreadable === items[at]
        ? "Not marked: this tile could not be read, so there is nothing on screen to judge."
        : STILL_LOADING;
      return;
    }
    const why = whyNotJudged(detail.truth);
    if (why) { status.textContent = why; return; }
    const { item, cell } = detail;
    busy = true;
    for (const b of [cleanButton, ...faultButtons]) b.disabled = true;
    try {
      const response = await fetch(`/api/review/${encodeURIComponent(item.export)}/${item.cell}`, {
        method: "POST", headers: { "Content-Type": "application/json" }, signal: ctx.abort.signal,
        body: JSON.stringify({ clean, faults: clean ? [] : [fault], note: cell.verdict?.note ?? "",
          session: cell.cell.session, x: cell.cell.x, y: cell.cell.y, digest: cell.digest }),
      });
      if (response.status === 409) {
        // The truth or the cell moved since it was shown: nothing was kept. Show what is there now.
        const why = (await response.json().catch(() => ({}))).error ?? "this tile changed";
        busy = false;
        await go(items.indexOf(item));
        status.textContent = `Not marked: ${why}`;
        return;
      }
      if (!response.ok) throw new Error((await response.json().catch(() => ({}))).error ?? `${response.status} ${response.statusText}`);
      const marked = await response.json();
      marks++;
      totals[totalKey(item.state)]--;
      totals[totalKey(marked.state)]++;
      item.state = marked.state;
      item.faults = marked.verdict?.faults ?? [];
      item.at = marked.verdict?.at ?? null;
      renderRow(items.indexOf(item));
      showTotals();
      status.textContent = `Cell ${item.cell} of ${item.exportName}: ${verdictWords(marked.state, item.faults, null).toLowerCase()}.`;
      busy = false;
      // On to the next tile, unless the reviewer has moved elsewhere while the verdict was being kept.
      if (items[at] === item) await advance();
    } catch (error) {
      if (error.name !== "AbortError") status.textContent = `Could not mark it: ${error.message}`;
    } finally {
      busy = false;
      for (const b of [cleanButton, ...faultButtons]) b.disabled = false;
    }
  }

  const onKey = e => {
    if (e.target instanceof HTMLInputElement || e.target instanceof HTMLSelectElement || e.target instanceof HTMLTextAreaElement) {
      if (e.key === "Escape") e.target.blur();
      return;
    }
    if (e.ctrlKey || e.metaKey || e.altKey) return;
    const k = e.key.toLowerCase();
    const faultKey = VERDICT_KEYS.find(v => v.keys.includes(k));
    // A verdict is one press: a key held down repeats, and would run through the tiles.
    if (k === "c") { e.preventDefault(); if (!e.repeat) mark(true, null); }
    else if (faultKey) { e.preventDefault(); if (!e.repeat) mark(false, faultKey.fault); }
    else if (e.key === " ") { e.preventDefault(); advance(); }
    else if (k === "j" || e.key === "ArrowDown") { e.preventDefault(); go(at + 1); }
    else if (k === "k" || e.key === "ArrowUp") { e.preventDefault(); go(at - 1); }
  };
  document.addEventListener("keydown", onKey);
  ctx.abort.signal.addEventListener("abort", () => document.removeEventListener("keydown", onKey));
  // While exports are still being counted, the totals are read again now and then; the list stays as it is.
  ctx.timers.push(setInterval(async () => {
    if (!totals || totals.exportsCounting === 0 || busy) return;
    const marksWhenAsked = marks;
    const page = await api(query(1, null), ctx.abort.signal).catch(() => null);
    if (page) takeTotals(page.totals, marksWhenAsked);
  }, 5000));
  await reload();
}

// The tiles to fix (the design's home screen): the faults marked, per goal, then each tile with its faults, newest verdict
// first. A fault is work: it is fixed at its source (the stack, the plate builder or the exporter) and the tile re-made and
// judged again, never a reason to drop the tile (the owner, 2026-12-21). Reopen takes a mistaken verdict back.
async function toFixView(ctx) {
  let fault = "all";
  let order = "newest";
  let data = null;
  const heading = el("span", { class: "toolbar-title" });
  const reasonSelect = el("select", { "aria-label": "Reason" }, [["all", "All reasons"], ...FAULTS].map(([value, text]) => el("option", { value, text })));
  reasonSelect.addEventListener("change", () => { fault = reasonSelect.value; load(); });
  const orderSelect = el("select", { "aria-label": "Order" }, [["newest", "Newest first"], ["oldest", "Oldest first"]].map(([value, text]) => el("option", { value, text })));
  orderSelect.addEventListener("change", () => { order = orderSelect.value; load(); });
  view.append(el("div", { class: "toolbar" },
    el("a", { href: "#/review", text: "Queue" }), el("span", { class: "muted", text: "/" }), heading,
    el("label", {}, "Goal", goalSelect(() => load())), el("label", {}, "Reason", reasonSelect), el("label", {}, "Order", orderSelect),
    el("div", { class: "spacer" }), el("span", { class: "muted small", text: "Each fault is fixed at its source and the tile re-made, then judged again." })));
  const reasons = el("div", { class: "card tofix-reasons" });
  const body = el("div", { class: "card tofix-list" });
  view.append(el("div", { class: "queue-layout" }, reasons, body));
  body.replaceChildren(message("Reading the reviews", "empty"));
  await load();

  async function load() {
    const q = new URLSearchParams({ order });
    const goal = currentGoal();
    if (goal !== "all") q.set("goal", goal);
    if (fault !== "all") q.set("fault", fault);
    data = await api(`/api/review-to-fix?${q}`, ctx.abort.signal);
    showOpenCount(data.totals);
    render();
  }

  function render() {
    heading.textContent = `To fix ${INTEGER.format(data.totals.unclean)}`;
    renderReasons();
    if (data.items.length === 0) {
      body.replaceChildren(message(data.totals.unclean === 0 ? "No tile is marked with a fault yet." : "No tile to fix with these filters."));
      return;
    }
    // Each row's photo is read when the row comes into view: a photo is a whole tile of floats.
    const photos = new IntersectionObserver(entries => {
      for (const entry of entries) {
        if (!entry.isIntersecting) continue;
        photos.unobserve(entry.target);
        paintPhoto(entry.target);
      }
    });
    ctx.observers.push(photos);
    const rows = data.items.map(item => {
      const canvas = el("canvas", { width: "64", height: "64", class: "tofix-photo", title: "The photo, cropped to the cell" });
      canvas.item = item;
      photos.observe(canvas);
      const reopen = el("button", { type: "button", class: "control", text: "Reopen", title: "Take the verdict back: the tile is open in the queue again" });
      const tr = el("tr", { class: "clickable", onclick: e => { if (e.target.closest("button, a")) return; location.hash = `#/tiles/${item.export}/${item.cell}`; } },
        el("td", {}, el("div", { class: "row-tight" }, canvas,
          el("img", { src: `/api/thumb/${encodeURIComponent(item.export)}/${item.cell}.png`, alt: "", width: "64", height: "64", loading: "lazy", class: "tofix-thumb", title: "draw 1 | truth" }),
          el("div", {}, el("div", { text: `cell ${item.cell}` }), el("div", { class: "path" }, breakable(item.exportName))))),
        el("td", {}, goalTag(item)),
        el("td", { class: "small" }, item.faults.map(f => FAULT_WORDS[f] ?? f).join(", "), item.note ? el("div", { class: "muted", text: item.note }) : null),
        el("td", { class: "nowrap small" }, item.at ? timeCell(item.at) : "\u2013"),
        el("td", { class: "nowrap" }, reopen, " ", el("a", { class: "small", href: `#/tiles/${item.export}/${item.cell}`, text: "Compare in depth" })));
      reopen.addEventListener("click", () => reopenTile(item, tr, reopen));
      return tr;
    });
    body.replaceChildren(...[
      el("div", { class: "table-wrap" }, el("table", {},
        el("thead", {}, el("tr", {}, el("th", {}, "Tile"), el("th", {}, "Goal"), el("th", {}, "Reasons"), el("th", {}, "Marked"), el("th", {}, el("span", { class: "visually-hidden", text: "Actions" })))),
        el("tbody", {}, rows))),
      data.shown > data.items.length ? el("p", { class: "small muted", text: `The ${INTEGER.format(data.items.length)} ${order === "newest" ? "newest" : "oldest"} of ${INTEGER.format(data.shown)}; narrow the goal or the reason to see the rest.` }) : null,
      el("p", { class: "small muted", text: "Each row: the photo cropped to the cell, then draw 1 | truth. Click a row to compare it in depth; Reopen puts it back in the queue." }),
    ].filter(Boolean));
  }

  function renderReasons() {
    const byGoal = new Map(data.reasons.map(r => [r.goal, r]));
    const goals = GOALS.filter(([value]) => value !== "all" && (value !== "unknown" || byGoal.has("unknown")));
    reasons.replaceChildren(el("h2", { text: "What to fix, by fault" }), ...goals.flatMap(([value, text]) => {
      const r = byGoal.get(value);
      if (!r || r.toFix === 0) return [el("p", { class: "reason-goal", text: `${text}: none` })];
      return [el("p", { class: "reason-goal", text: `${text}: ${INTEGER.format(r.toFix)}` }),
        ...r.reasons.map(f => el("div", { class: "reason-row" },
          el("span", { class: "reason-name", text: FAULT_WORDS[f.fault] ?? f.fault }),
          el("span", { class: "bar bad", role: "img", "aria-label": `${f.count} of ${r.toFix}` }, el("span", { style: `width:${f.count / r.toFix * 100}%` })),
          el("span", { class: "muted small num", text: INTEGER.format(f.count) })))];
    }), el("p", { class: "small muted", text: "A tile can have more than one fault. The counts are over every tile to fix, whatever the filters." }));
  }

  async function paintPhoto(canvas) {
    const item = canvas.item;
    try {
      const shown = await api(`/api/review/${encodeURIComponent(item.export)}/${item.cell}`, ctx.abort.signal);
      if (!shown.photo) { canvas.title = "No photo for this cell"; return; }
      const tile = await fetchTile(item.export, item.cell, shown.photo, ctx.abort.signal);
      const full = el("canvas", { width: String(tile.width), height: String(tile.height) });
      full.getContext("2d").putImageData(tileImage(tile, false), 0, 0);
      canvas.getContext("2d").drawImage(full, 0, 0, canvas.width, canvas.height);
    } catch (error) {
      if (error.name !== "AbortError") canvas.title = `The photo could not be read: ${error.message}`;
    }
  }

  async function reopenTile(item, tr, button) {
    button.disabled = true;
    try {
      const response = await fetch(`/api/review/${encodeURIComponent(item.export)}/${item.cell}/reopen`, {
        method: "POST", headers: { "Content-Type": "application/json" }, signal: ctx.abort.signal,
        body: JSON.stringify({ session: item.session, x: item.x, y: item.y }),
      });
      if (!response.ok) throw new Error((await response.json().catch(() => ({}))).error ?? `${response.status} ${response.statusText}`);
      // The row stays where it is, so nothing moves under the pointer, and says what happened.
      button.replaceWith(el("span", { class: "small good", text: "Reopened: in the queue again" }));
      tr.classList.add("reopened");
      data.totals.unclean--;
      data.totals.open++;
      const r = data.reasons.find(g => g.goal === item.goal);
      if (r) {
        r.toFix--;
        for (const f of item.faults) {
          const c = r.reasons.find(x => x.fault === f);
          if (c) c.count--;
        }
        r.reasons = r.reasons.filter(c => c.count > 0);
      }
      heading.textContent = `To fix ${INTEGER.format(data.totals.unclean)}`;
      renderReasons();
      showOpenCount(data.totals);
    } catch (error) {
      if (error.name === "AbortError") return;
      button.disabled = false;
      status(tr, `Could not reopen it: ${error.message}`);
    }
  }

  function status(tr, text) {
    const cell = tr.lastElementChild;
    cell.querySelector(".error")?.remove();
    cell.append(el("div", { class: "small error", text }));
  }
}

const PAGE = 120;

async function sourceView(ctx, id) {
  const sources = await api("/api/sources", ctx.abort.signal);
  const source = sources.find(s => s.id === id);
  const skip = Math.max(0, Number(ctx.query.get("skip") ?? 0) || 0);
  const grid = el("div", { class: "cell-grid" });
  const pagerTop = el("div", { class: "pager" });
  const pagerBottom = el("div", { class: "pager" });
  view.append(crumbs({ href: "#/tiles", text: "Tiles" }, { text: source?.name ?? id }),
    el("div", { class: "card" }, el("h1", { class: "session-name", text: source?.name ?? id }), el("p", { class: "path", text: source ? `${KIND_NAMES[source.kind]}, ${source.folder}` : "" }),
      source?.detail ? el("p", { class: "small muted", style: "margin:0", text: source.detail }) : null,
      source ? el("p", { class: "small", style: "margin:4px 0 0" }, GOAL_WORDS[source.goal] ?? source.goal, el("span", { class: "muted", text: ` (${source.goalWhy})` })) : null,
      source?.kind === "export" ? el("div", { class: "toolbar", style: "margin:8px 0 0" }, el("a", { class: "button-link", href: `#/review/${id}`, text: "Review the truths" })) : null),
    pagerTop, grid, pagerBottom);
  grid.replaceChildren(message(source?.kind === "export" ? "Reading the export's manifest; a bake's can take a while." : "Loading cells"));

  async function load() {
    const page = await api(`/api/sources/${encodeURIComponent(id)}/cells?skip=${skip}&take=${PAGE}`, ctx.abort.signal);
    const pager = () => el("div", { class: "pager" },
      el("button", { type: "button", class: "control", text: "Previous", disabled: page.skip === 0, onclick: () => { location.hash = `#/tiles/${id}?skip=${Math.max(0, skip - PAGE)}`; } }),
      el("span", { class: "muted small", text: page.total === 0 ? "No cells" : `Cells ${INTEGER.format(page.skip + 1)} to ${INTEGER.format(page.skip + page.cells.length)} of ${INTEGER.format(page.total)}` }),
      el("button", { type: "button", class: "control", text: "Next", disabled: page.skip + page.cells.length >= page.total, onclick: () => { location.hash = `#/tiles/${id}?skip=${skip + PAGE}`; } }));
    pagerTop.replaceChildren(...pager().childNodes);
    pagerBottom.replaceChildren(...pager().childNodes);
    // Each thumbnail: the input's middle columns on the left, the same columns of what it is compared with on the right.
    const split = Boolean(page.thumbLeft);
    const labels = () => el("span", { class: "thumb-labels" }, split ? [el("span", { text: page.thumbLeft }), el("span", { text: page.thumbRight })] : el("span", { text: page.thumbRight ?? "" }));
    grid.replaceChildren(...page.cells.map(cell => el("a", { class: "cell-tile", href: `#/tiles/${id}/${cell.index}`, title: `${cell.session}\nx ${cell.x}, y ${cell.y}${cell.label ? `\n${cell.label}` : ""}` },
      el("span", { class: `thumb${split ? " split" : ""}` },
        el("img", { src: `/api/thumb/${id}/${cell.index}.png`, alt: split ? `${page.thumbLeft} beside ${page.thumbRight}` : "", loading: "lazy", width: 128, height: 128 })),
      labels(),
      el("span", { class: "cap", text: shortSession(cell.session) }),
      el("span", { class: "cap sub", text: `x ${cell.x}, y ${cell.y}${cell.label ? ` · ${cell.label}` : ""}` }))));
  }
  await load();
}

// A session id as a grid caption: its target and date, from the archive's "camera/filter/target/date|..." form or its
// slug ("camera_filter_target_date_..."); anything else as it is. The whole id is the tile's hover text.
function shortSession(session) {
  const path = session.split("|")[0];
  const parts = path.split("/");
  if (parts.length >= 2) return parts.slice(-2).join(" ");
  const slug = path.split("_");
  const date = slug.findIndex(p => /^\d{4}-\d{2}-\d{2}$/.test(p));
  return date >= 1 ? `${slug[date - 1]} ${slug[date]}` : path;
}

async function cellView(ctx, id, cellIndex) {
  const sources = await api("/api/sources", ctx.abort.signal);
  const source = sources.find(s => s.id === id);
  const detail = await api(`/api/sources/${encodeURIComponent(id)}/cells/${cellIndex}`, ctx.abort.signal);
  const frames = detail.frames;
  const cell = detail.cell;
  // diffAuto: the difference's gain follows its own spread until the slider is moved; a new A or B sets it again.
  const state = { zoom: 1, panX: 0, panY: 0, gain: 1, diffGain: 8, diffAuto: true, diffSigma: null, show: new Set(), a: null, b: null, flip: "a" };
  const imageFrames = frames.filter(f => f.group === "frames" || f.group === "teacher");
  if (frames[0]) state.show.add(frames[0].id);
  if (imageFrames[1]) state.show.add(imageFrames[1].id);
  for (const f of frames) if (f.group === "teacher" && state.show.size < 3) state.show.add(f.id);
  state.a = imageFrames[0]?.id ?? null;
  state.b = imageFrames[1]?.id ?? imageFrames[0]?.id ?? null;
  const data = new Map(); // frame id -> Promise<{values, channels, width, height}>
  const views = []; // { canvas, frameId | "ab" | "diff" }

  const prev = cellIndex > 0 ? `#/tiles/${id}/${cellIndex - 1}` : null;
  const next = source?.cells === null || source?.cells === undefined || cellIndex + 1 < source.cells ? `#/tiles/${id}/${cellIndex + 1}` : null;
  const page = Math.floor(cellIndex / PAGE) * PAGE;
  view.append(crumbs({ href: "#/tiles", text: "Tiles" }, { href: `#/tiles/${id}${page ? `?skip=${page}` : ""}`, text: source?.name ?? id }, { text: `cell ${cellIndex}` }),
    el("div", { class: "card" },
      el("div", { class: "card-head" }, el("h1", { class: "session-name" }, breakable(cell.session))),
      el("p", { class: "small muted", style: "margin:0", text: `Origin x ${cell.x}, y ${cell.y}${cell.label ? ` · ${cell.label}` : ""} · cell ${cellIndex}` }),
      source ? el("p", { class: "small", style: "margin:4px 0 0" }, "Truth: ", truthTag(source), drawWords(source) ? el("span", { class: "muted", text: ` \u00b7 draws: ${drawWords(source)}` }) : null) : null));

  const zoomButtons = [1, 2, 4].map(z => el("button", { type: "button", "aria-pressed": String(z === state.zoom), text: `${z}:1`,
    onclick: () => setZoom(z) }));
  const gain = el("input", { type: "range", min: "0", max: "6", step: "0.5", value: "0", "aria-label": "Brightness of the frames" });
  const gainText = el("span", { class: "small", text: "×1" });
  gain.addEventListener("input", () => { state.gain = 2 ** Number(gain.value); gainText.textContent = `×${NUMBER.format(state.gain)}`; redrawAll(); });
  const option = f => el("option", { value: f.id, text: f.label });
  const selectA = el("select", { class: "frame-pick", "aria-label": "Frame A" }, imageFrames.map(option));
  const selectB = el("select", { class: "frame-pick", "aria-label": "Frame B" }, imageFrames.map(option));
  if (state.a) selectA.value = state.a;
  if (state.b) selectB.value = state.b;
  // A frame's label can be longer than its picker, which cuts it: the whole label is the picker's hover text.
  const showWhole = select => { select.title = select.selectedOptions[0]?.textContent ?? ""; };
  showWhole(selectA);
  showWhole(selectB);
  const flipButtons = ["a", "b"].map(which => el("button", { type: "button", "aria-pressed": String(which === state.flip), text: which.toUpperCase(),
    onclick: () => setFlip(which) }));
  const diffGain = el("input", { type: "range", min: "0", max: String(DIFF_GAIN_MAX_LOG2), step: "0.25", value: "3", "aria-label": "Gain of the difference" });
  const diffText = el("span", { class: "small diff-text", text: "×8" });
  const showDiffGain = () => {
    diffGain.value = String(Math.log2(state.diffGain));
    diffText.textContent = `×${NUMBER.format(state.diffGain)}${state.diffSigma === null ? "" : `, σ ${fmt(state.diffSigma)}`}${state.diffAuto ? " (±3σ)" : ""}`;
  };
  diffGain.addEventListener("input", () => { state.diffAuto = false; state.diffGain = 2 ** Number(diffGain.value); showDiffGain(); drawSpecial(); });
  selectA.addEventListener("change", () => { showWhole(selectA); state.a = selectA.value; state.diffAuto = true; drawSpecial(); });
  selectB.addEventListener("change", () => { showWhole(selectB); state.b = selectB.value; state.diffAuto = true; drawSpecial(); });

  view.append(el("div", { class: "toolbar" },
    prev ? el("a", { class: "button-link", href: prev, text: "Previous cell" }) : el("button", { type: "button", class: "control", disabled: true, text: "Previous cell" }),
    next ? el("a", { class: "button-link", href: next, text: "Next cell" }) : el("button", { type: "button", class: "control", disabled: true, text: "Next cell" }),
    el("label", {}, "Zoom", el("div", { class: "segmented", role: "group", "aria-label": "Zoom" }, zoomButtons)),
    el("label", {}, "Brightness", gain, gainText)),
    el("div", { class: "toolbar" },
      el("label", {}, "A", selectA), el("label", {}, "B", selectB),
      el("label", {}, "Flip", el("div", { class: "segmented", role: "group", "aria-label": "Show A or B" }, flipButtons)),
      el("label", {}, "Difference gain", diffGain, diffText),
      el("p", { class: "hint", text: "F flips A and B; drag a frame to pan them all." })));

  const chips = el("div", { class: "frame-chips", role: "group", "aria-label": "Frames to show" });
  const groups = [...new Set(frames.map(f => f.group))];
  const chipButtons = new Map();
  for (const group of groups) {
    const members = frames.filter(x => x.group === group);
    // A long group (the catalogue's planes, a cache's many masks) folds behind its count until it is opened; the frames
    // themselves, the first choice on the page, never do.
    let holder = chips;
    if (members.length > 8 && group !== "frames") {
      const fold = el("details", { class: "chip-fold" }, el("summary", { text: `${groupName(group)} (${members.length})` }));
      holder = el("div", { class: "frame-chips" });
      fold.append(holder);
      chips.append(fold);
    } else chips.append(el("span", { class: "group", text: groupName(group) }));
    for (const f of members) {
      const chip = el("button", { type: "button", class: "chip", "aria-pressed": String(state.show.has(f.id)), title: `${f.label} (${f.channels} channel${f.channels === 1 ? "" : "s"}, ${f.width} by ${f.height})`, text: f.label,
        onclick: e => {
          if (e.shiftKey || e.ctrlKey || e.metaKey) { if (state.show.has(f.id)) state.show.delete(f.id); else state.show.add(f.id); }
          else { state.show.clear(); state.show.add(f.id); }
          for (const [fid, button] of chipButtons) button.setAttribute("aria-pressed", String(state.show.has(fid)));
          buildFrames();
        } });
      chipButtons.set(f.id, chip);
      holder.append(chip);
    }
  }
  const frameArea = el("div", { class: "frames" });
  view.append(el("div", { class: "card" }, el("div", { class: "card-head" }, el("h2", { text: "Frames" }), el("p", { class: "hint", text: "A click shows one frame; Shift-click adds or removes one." })), chips),
    frameArea);

  function groupName(group) {
    return { frames: "Frames", teacher: "Teacher", masks: "Masks", catalogue: "Catalogue" }[group] ?? group;
  }

  function load(frameId) {
    if (!data.has(frameId)) {
      data.set(frameId, (async () => {
        const response = await fetch(`/api/tile/${id}/${cellIndex}/${encodeURIComponent(frameId)}`, { signal: ctx.abort.signal });
        if (!response.ok) throw new Error(`${response.status}: ${(await response.json().catch(() => ({}))).error ?? response.statusText}`);
        const values = new Float32Array(await response.arrayBuffer());
        return { values, channels: Number(response.headers.get("X-Tile-Channels")), width: Number(response.headers.get("X-Tile-Width")), height: Number(response.headers.get("X-Tile-Height")) };
      })());
    }
    return data.get(frameId);
  }

  function frameCard(labelText, title, kind) {
    const canvas = el("canvas");
    const viewport = el("div", { class: "viewport" }, canvas, el("div", { class: "loading", text: "Loading" }));
    attachPan(viewport);
    const card = el("figure", { class: "frame", style: "margin:0" }, el("figcaption", { class: "label", title, text: labelText }), viewport);
    const entry = { canvas, viewport, kind };
    views.push(entry);
    return { card, entry };
  }

  function buildFrames() {
    views.length = 0;
    frameArea.replaceChildren();
    for (const f of frames.filter(x => state.show.has(x.id))) {
      const { card, entry } = frameCard(f.label, `${f.label}: ${f.channels} channel${f.channels === 1 ? "" : "s"}, ${f.width} by ${f.height}`, "frame");
      entry.frame = f;
      frameArea.append(card);
      drawFrame(entry);
    }
    if (state.a) {
      const ab = frameCard("A or B: F flips", "The A/B flip: the chosen one of A and B in one place", "ab");
      frameArea.append(ab.card);
      const diff = frameCard("Difference (A − B) × gain + 0.5", "Mid grey is no difference; brighter is A above B", "diff");
      frameArea.append(diff.card);
      drawSpecial();
    }
    applyView();
  }

  async function drawFrame(entry) {
    try {
      const tile = await load(entry.frame.id);
      paint(entry, tile, entry.frame.display);
    } catch (error) {
      if (error.name !== "AbortError") entry.viewport.querySelector(".loading").textContent = `Could not read: ${error.message}`;
    }
  }

  async function drawSpecial() {
    const frameOf = fid => frames.find(f => f.id === fid);
    for (const entry of views.filter(v => v.kind === "ab" || v.kind === "diff")) {
      try {
        if (entry.kind === "ab") {
          const which = state.flip === "a" ? state.a : state.b;
          if (!which) continue;
          paint(entry, await load(which), frameOf(which)?.display ?? "image");
        } else {
          if (!state.a || !state.b) continue;
          const [a, b] = await Promise.all([load(state.a), load(state.b)]);
          if (a.width !== b.width || a.height !== b.height) { entry.viewport.querySelector(".loading").textContent = "A and B differ in size"; continue; }
          paintDifference(entry, a, b);
        }
      } catch (error) {
        if (error.name !== "AbortError") entry.viewport.querySelector(".loading").textContent = `Could not read: ${error.message}`;
      }
    }
  }

  function redrawAll() {
    for (const entry of views) if (entry.kind === "frame") drawFrame(entry);
    drawSpecial();
  }

  function paint(entry, tile, display) {
    const { width, height, channels, values } = tile;
    const plane = width * height;
    const image = new ImageData(width, height);
    let lo = 0, hi = 1;
    if (display === "plane") [lo, hi] = percentiles(values.subarray(0, plane), 0.01, 0.99);
    const scale = display === "image" ? state.gain : display === "plane" ? 1 / Math.max(1e-12, hi - lo) : 1;
    const offset = display === "plane" ? lo : 0;
    for (let i = 0; i < plane; i++) {
      for (let c = 0; c < 3; c++) {
        const v = values[(channels >= 3 ? c : 0) * plane + i];
        image.data[i * 4 + c] = Math.max(0, Math.min(255, Math.round((v - offset) * scale * 255)));
      }
      image.data[i * 4 + 3] = 255;
    }
    put(entry, image);
  }

  function paintDifference(entry, a, b) {
    const { width, height } = a;
    const plane = width * height;
    // The difference's robust spread: its gain follows it until the slider is moved, so +-3 sigma spans the panel.
    state.diffSigma = robustSigma(a, b);
    if (state.diffAuto) state.diffGain = Math.min(2 ** DIFF_GAIN_MAX_LOG2, Math.max(1, 1 / (6 * Math.max(state.diffSigma, 1e-9))));
    showDiffGain();
    const image = new ImageData(width, height);
    for (let i = 0; i < plane; i++) {
      for (let c = 0; c < 3; c++) {
        const va = a.values[(a.channels >= 3 ? c : 0) * plane + i];
        const vb = b.values[(b.channels >= 3 ? c : 0) * plane + i];
        image.data[i * 4 + c] = Math.max(0, Math.min(255, Math.round(((va - vb) * state.diffGain + 0.5) * 255)));
      }
      image.data[i * 4 + 3] = 255;
    }
    put(entry, image);
  }

  function put(entry, image) {
    entry.canvas.width = image.width;
    entry.canvas.height = image.height;
    entry.canvas.getContext("2d").putImageData(image, 0, 0);
    entry.viewport.querySelector(".loading")?.remove();
    entry.size = [image.width, image.height];
    applyView();
  }

  function clampPan() {
    const size = views.find(v => v.size)?.size ?? [256, 256];
    const visible = 256 / state.zoom;
    state.panX = Math.max(0, Math.min(size[0] - visible, state.panX));
    state.panY = Math.max(0, Math.min(size[1] - visible, state.panY));
  }

  function applyView() {
    clampPan();
    for (const entry of views) entry.canvas.style.transform = `scale(${state.zoom}) translate(${-state.panX}px, ${-state.panY}px)`;
  }

  function setZoom(z) {
    const center = [state.panX + 128 / state.zoom, state.panY + 128 / state.zoom];
    state.zoom = z;
    state.panX = center[0] - 128 / z;
    state.panY = center[1] - 128 / z;
    zoomButtons.forEach(b => b.setAttribute("aria-pressed", String(b.textContent === `${z}:1`)));
    applyView();
  }

  function setFlip(which) {
    state.flip = which;
    flipButtons.forEach((b, i) => b.setAttribute("aria-pressed", String(["a", "b"][i] === which)));
    drawSpecial();
  }

  function attachPan(viewport) {
    let start = null;
    viewport.addEventListener("pointerdown", e => {
      start = { x: e.clientX, y: e.clientY, panX: state.panX, panY: state.panY };
      viewport.setPointerCapture(e.pointerId);
      viewport.classList.add("dragging");
    });
    viewport.addEventListener("pointermove", e => {
      if (!start) return;
      state.panX = start.panX - (e.clientX - start.x) / state.zoom;
      state.panY = start.panY - (e.clientY - start.y) / state.zoom;
      applyView();
    });
    const end = () => { start = null; viewport.classList.remove("dragging"); };
    viewport.addEventListener("pointerup", end);
    viewport.addEventListener("pointercancel", end);
  }

  const onKey = e => {
    if (e.target instanceof HTMLInputElement || e.target instanceof HTMLSelectElement) return;
    if (e.key === "f" || e.key === "F") setFlip(state.flip === "a" ? "b" : "a");
  };
  document.addEventListener("keydown", onKey);
  ctx.abort.signal.addEventListener("abort", () => document.removeEventListener("keydown", onKey));
  buildFrames();
}

// The difference gain's slider, in powers of two (x1 to x4096).
const DIFF_GAIN_MAX_LOG2 = 12;

// 1.4826 times the median absolute deviation of A minus B over a sample of up to 16384 values of every channel.
function robustSigma(a, b) {
  const plane = a.width * a.height;
  const channels = Math.max(a.channels >= 3 ? 3 : 1, b.channels >= 3 ? 3 : 1);
  const total = plane * channels;
  const step = Math.max(1, Math.floor(total / 16384));
  const d = [];
  for (let k = 0; k < total; k += step) {
    const c = Math.floor(k / plane), i = k % plane;
    const v = a.values[(a.channels >= 3 ? c : 0) * plane + i] - b.values[(b.channels >= 3 ? c : 0) * plane + i];
    if (Number.isFinite(v)) d.push(v);
  }
  if (d.length === 0) return 0;
  d.sort((x, y) => x - y);
  const median = d[Math.floor(d.length / 2)];
  const deviations = d.map(v => Math.abs(v - median)).sort((x, y) => x - y);
  return 1.4826 * deviations[Math.floor(deviations.length / 2)];
}

// The p-th and q-th quantiles of a sample of up to 8192 values, for showing a plane between them.
function percentiles(values, p, q) {
  const step = Math.max(1, Math.floor(values.length / 8192));
  const sample = [];
  for (let i = 0; i < values.length; i += step) if (Number.isFinite(values[i])) sample.push(values[i]);
  sample.sort((x, y) => x - y);
  if (sample.length === 0) return [0, 1];
  const lo = sample[Math.floor(p * (sample.length - 1))];
  const hi = sample[Math.ceil(q * (sample.length - 1))];
  return hi > lo ? [lo, hi] : [lo, lo + 1];
}

// ---------------------------------------------------------------- review

// The faults a reviewer names, by their stored names (TileFault), in the order the page offers them and with their keys.
const FAULTS = [
  ["residue", "Star residue or ring"], ["speckles", "Black speckles"], ["colour", "Odd colour"],
  ["galaxy", "Drawn galaxy"], ["texture", "Painted texture"], ["other", "Other"],
];
const FAULT_WORDS = Object.fromEntries(FAULTS);
const REVIEW_STATE_WORDS = { clean: "Looks clean", unclean: "To fix", changed: "Changed since it was marked", "not-reviewed": "Not reviewed" };
const REVIEW_SHOWS = [["todo", "To review"], ["unclean", "To fix"], ["clean", "Looks clean"], ["all", "All"]];
const REVIEW_ORDERS = [["suspect", "Most suspect first"], ["clean", "Likely clean first"], ["export", "Export order"]];

async function fetchTile(id, cell, frame, signal) {
  const response = await fetch(`/api/tile/${id}/${cell}/${encodeURIComponent(frame)}`, { signal });
  if (!response.ok) throw new Error(`${response.status}: ${(await response.json().catch(() => ({}))).error ?? response.statusText}`);
  return { values: new Float32Array(await response.arrayBuffer()), channels: Number(response.headers.get("X-Tile-Channels")),
    width: Number(response.headers.get("X-Tile-Width")), height: Number(response.headers.get("X-Tile-Height")) };
}

// A tile as stored (the values the trainer sees, clipped to [0, 1]) or with its contrast raised: its 1st to 99.7th
// percentile over every channel spread over the whole range, under a gamma of 0.8, as the vision screen was shown it.
function tileImage(tile, raised) {
  const { width, height, channels, values } = tile;
  const plane = width * height;
  let lo = 0, hi = 1;
  if (raised) [lo, hi] = percentiles(values, 0.01, 0.997);
  const image = new ImageData(width, height);
  for (let i = 0; i < plane; i++) {
    for (let c = 0; c < 3; c++) {
      let v = (values[(channels >= 3 ? c : 0) * plane + i] - lo) / (hi - lo);
      v = Math.max(0, Math.min(1, v));
      if (raised) v = v ** 0.8;
      image.data[i * 4 + c] = Math.round(v * 255);
    }
    image.data[i * 4 + 3] = 255;
  }
  return image;
}

async function reviewView(ctx, id) {
  const sources = await api("/api/sources", ctx.abort.signal);
  const source = sources.find(s => s.id === id);
  let show = REVIEW_SHOWS.some(([v]) => v === ctx.query.get("show")) ? ctx.query.get("show") : "todo";
  let order = REVIEW_ORDERS.some(([v]) => v === ctx.query.get("order")) ? ctx.query.get("order") : (localStorage.getItem("board-review-order") ?? "suspect");
  let list = null;
  let at = 0;
  let cell = null;
  // Where the shown cell's truth stands (whyNotJudged).
  let truthState = "loading";
  const chosen = new Set();
  let busy = false;
  let loading = false;

  const counts = el("p", { class: "small", style: "margin:4px 0 0" });
  const screenLine = el("p", { class: "small muted", style: "margin:2px 0 0" });
  const cleanLink = el("a", { class: "button-link", href: `/api/review/${encodeURIComponent(id)}/clean.tsv`, download: "" }, "Download the clean list");
  const storeLine = el("span", { class: "path" });
  const problemLine = el("p", { class: "small warn", style: "margin:6px 0 0", hidden: true });
  view.append(crumbs({ href: "#/review", text: "Review" }, { href: "#/review/exports", text: "By export" }, { href: `#/tiles/${id}`, text: source?.name ?? id }, { text: "Review the truths" }),
    el("div", { class: "card" },
      el("h1", { text: "Review the truths" }),
      el("p", { class: "path", text: source?.folder ?? "" }),
      el("p", { class: "small muted", style: "margin:4px 0 0", text: "The review is for finding faults; every tile trains. Looking clean means no fault was seen, not that none is there; a fault marked is fixed at its source and the tile re-made." }),
      counts, screenLine, problemLine,
      el("div", { class: "toolbar", style: "margin:8px 0 0" }, cleanLink, storeLine)));

  const showButtons = REVIEW_SHOWS.map(([value, text]) => el("button", { type: "button", "aria-pressed": String(value === show), text,
    onclick: () => { show = value; showButtons.forEach((b, i) => b.setAttribute("aria-pressed", String(REVIEW_SHOWS[i][0] === value))); reload(null); } }));
  const orderSelect = el("select", { "aria-label": "Order" }, REVIEW_ORDERS.map(([value, text]) => el("option", { value, text })));
  orderSelect.value = order;
  orderSelect.addEventListener("change", () => { order = orderSelect.value; localStorage.setItem("board-review-order", order); reload(null); });
  const position = el("span", { class: "muted small", style: "min-width:9em" });
  const prevButton = el("button", { type: "button", class: "control", text: "Previous", onclick: () => go(at - 1) });
  const nextButton = el("button", { type: "button", class: "control", text: "Next", onclick: () => go(at + 1) });
  view.append(el("div", { class: "toolbar" },
    el("div", { class: "segmented", role: "group", "aria-label": "Show" }, showButtons),
    el("label", {}, "Order", orderSelect), prevButton, nextButton, position));

  // The cell: its name, its three frames, the verdict, then the screen. The verdict sits right under the frames, which keep
  // one size, so its buttons stay where they are from one cell to the next whatever the screen says.
  const title = el("h2", { class: "review-title" });
  const openLink = el("a", { class: "small", text: "Open the cell" });
  const frameBoxes = ["Truth as stored", "Truth, contrast raised", "First draw", "Photo: the stacked master, same stretch"].map(label => {
    const canvas = el("canvas", { width: 256, height: 256 });
    const note = el("div", { class: "loading", text: "Loading" });
    const caption = el("figcaption", { class: "label", text: label, title: label });
    return { canvas, note, caption, figure: el("figure", { class: "review-frame" }, caption, el("div", { class: "review-viewport" }, canvas, note)) };
  });
  const cleanButton = el("button", { type: "button", class: "control verdict clean", onclick: () => mark(true), title: "No fault seen: key C" }, "Looks clean", el("kbd", { text: "C" }));
  const uncleanButton = el("button", { type: "button", class: "control verdict unclean", onclick: () => mark(false), title: "A fault to fix at its source: key U" }, "To fix", el("kbd", { text: "U" }));
  const faultChips = FAULTS.map(([value, text], i) => el("button", { type: "button", class: "chip", "aria-pressed": "false", title: `${text} (key ${i + 1})`,
    onclick: () => toggle(value) }, `${i + 1}  ${text}`));
  const note = el("input", { type: "text", class: "review-note", placeholder: "Note (optional)", "aria-label": "Note", maxlength: "2000" });
  const status = el("p", { class: "review-status" });
  const screenBox = el("div", { class: "review-screen" });
  const reviewCard = el("div", { class: "card" },
    el("div", { class: "card-head review-head" }, title, openLink),
    el("div", { class: "review-frames" }, frameBoxes.map(f => f.figure)),
    el("div", { class: "review-verdict" },
      el("div", { class: "review-row" }, cleanButton, uncleanButton, el("div", { class: "frame-chips", role: "group", "aria-label": "Faults" }, faultChips)),
      el("div", { class: "review-row" }, note),
      status),
    screenBox,
    el("p", { class: "hint", text: "C marks the truth as looking clean and U marks it to fix with the faults chosen, each moving to the next cell; 1 to 6 choose faults; J and K or the arrow keys move without marking." }));
  const empty = el("div", { class: "card" });
  view.append(reviewCard, empty);

  function toggle(fault) {
    if (chosen.has(fault)) chosen.delete(fault); else chosen.add(fault);
    faultChips.forEach((chip, i) => chip.setAttribute("aria-pressed", String(chosen.has(FAULTS[i][0]))));
  }

  function showCounts() {
    const c = list.counts;
    counts.replaceChildren(
      el("span", { class: "good", text: `${INTEGER.format(c.clean)} look clean` }), " · ",
      el("span", { class: "bad", text: `${INTEGER.format(c.unclean)} to fix` }), " · ",
      `${INTEGER.format(c.changed)} changed since marked · ${INTEGER.format(c.notReviewed)} not reviewed, of ${INTEGER.format(list.cells)} cells`);
    screenLine.textContent = list.screened === 0
      ? "Not screened: the review keeps the export's order."
      : `Screened by ${list.screenModel ?? "a vision model"}: ${INTEGER.format(list.screened)} of ${INTEGER.format(list.cells)} cells. The screen only orders the review.`
        + (list.screenUnreadable ? ` ${INTEGER.format(list.screenUnreadable)} screen lines could not be read.` : "");
    cleanLink.textContent = `Download the clean list (${INTEGER.format(c.clean)} cell${c.clean === 1 ? "" : "s"})`;
    storeLine.textContent = `Verdicts kept in ${list.store}`;
    problemLine.hidden = !list.storeProblem;
    problemLine.textContent = list.storeProblem ?? "";
  }

  async function reload(keepCell) {
    list = await api(`/api/review/${encodeURIComponent(id)}?order=${order}&show=${show}`, ctx.abort.signal);
    showCounts();
    const found = keepCell === null ? -1 : list.items.findIndex(item => item.index === keepCell);
    await go(found >= 0 ? found : Math.min(at, Math.max(0, list.items.length - 1)), true);
  }

  async function go(position, force = false) {
    if (!list || busy) return;
    if (list.items.length === 0) {
      reviewCard.hidden = true;
      empty.hidden = false;
      empty.replaceChildren(message(show === "todo" ? "Nothing left to review in this export." : "No cell is in this state."));
      positionText();
      return;
    }
    reviewCard.hidden = false;
    empty.hidden = true;
    const next = Math.max(0, Math.min(list.items.length - 1, position));
    if (next === at && !force && cell) return;
    at = next;
    positionText();
    const item = list.items[at];
    loading = true;
    try {
      const detail = await api(`/api/review/${encodeURIComponent(id)}/${item.index}`, ctx.abort.signal);
      if (list.items[at]?.index !== item.index) return;
      showCell(detail);
    } finally {
      loading = false;
    }
  }

  function positionText() {
    const total = list?.items.length ?? 0;
    position.textContent = total === 0 ? "" : `Cell ${INTEGER.format(at + 1)} of ${INTEGER.format(total)}`;
    prevButton.disabled = at <= 0;
    nextButton.disabled = at >= total - 1;
  }

  function showCell(detail) {
    cell = detail;
    truthState = detail.truth ? "loading" : "missing";
    const name = `${shortSession(detail.cell.session)}, x ${detail.cell.x}, y ${detail.cell.y}`;
    title.textContent = name;
    title.title = `${detail.cell.session}\nx ${detail.cell.x}, y ${detail.cell.y} · cell ${detail.cell.index}`;
    openLink.href = `#/tiles/${id}/${detail.cell.index}`;
    chosen.clear();
    for (const fault of detail.verdict?.faults ?? []) chosen.add(fault);
    faultChips.forEach((chip, i) => chip.setAttribute("aria-pressed", String(chosen.has(FAULTS[i][0]))));
    note.value = detail.verdict?.note ?? "";
    showStatus(detail);
    showScreen(detail.screen);
    const frames = [detail.truth, detail.truth, detail.input, detail.photo];
    frameBoxes[2].caption.textContent = detail.inputLabel ?? "First draw";
    frameBoxes[2].caption.title = frameBoxes[2].caption.textContent;
    frameBoxes[3].caption.textContent = detail.photoLabel ?? "Photo: the stacked master";
    frameBoxes[3].caption.title = frameBoxes[3].caption.textContent;
    frameBoxes.forEach((box, i) => {
      box.note.hidden = false;
      box.note.textContent = frames[i] ? "Loading" : i === 3 ? "No photo: this export wrote none (dataset degrade --photo-tiles) and no bake the board indexes holds the session's master" : "This cell has no such frame";
      box.canvas.getContext("2d").clearRect(0, 0, box.canvas.width, box.canvas.height);
    });
    const truth = detail.truth ? fetchTile(id, detail.cell.index, detail.truth, ctx.abort.signal) : null;
    const input = detail.input ? fetchTile(id, detail.cell.index, detail.input, ctx.abort.signal) : null;
    const photo = detail.photo ? fetchTile(id, detail.cell.index, detail.photo, ctx.abort.signal) : null;
    [truth, truth, input, photo].forEach((pending, i) => {
      if (!pending) return;
      pending.then(tile => {
        if (cell !== detail) return;
        const box = frameBoxes[i];
        box.canvas.width = tile.width;
        box.canvas.height = tile.height;
        box.canvas.getContext("2d").putImageData(tileImage(tile, i === 1), 0, 0);
        box.note.hidden = true;
        if (i === 0) {
          truthState = "shown";
          if (status.textContent === STILL_LOADING) showStatus(detail);
        }
      }).catch(error => {
        if (error.name === "AbortError" || cell !== detail) return;
        frameBoxes[i].note.textContent = `Could not read: ${error.message}`;
        if (i === 0) truthState = "missing";
      });
    });
  }

  function showStatus(detail) {
    const v = detail.verdict;
    const when = v ? ` on ${fullTime(v.at)}` : "";
    const faults = v && v.faults.length ? ` (${v.faults.map(f => FAULT_WORDS[f] ?? f).join(", ").toLowerCase()})` : "";
    status.className = `review-status state-${detail.state}`;
    status.textContent = detail.state === "changed"
      ? `Marked ${v.clean ? "as looking clean" : "to fix"}${when}, but the truth has changed since: open again until it is looked at.`
      : detail.state === "not-reviewed" ? "Not reviewed yet."
      : `Marked ${detail.state === "clean" ? "as looking clean" : "to fix"}${faults}${when}.`;
  }

  function showScreen(screen) {
    if (!screen) {
      screenBox.replaceChildren(el("p", { class: "small muted", style: "margin:0", text: "Not screened." }));
      return;
    }
    const rows = Object.entries(screen.scores).sort((a, b) => b[1] - a[1]);
    screenBox.replaceChildren(...[
      el("h3", { text: `What ${screen.model || "the screen"} saw` }),
      screen.changed ? el("p", { class: "small warn", text: "Screened before the truth changed: these scores are of an earlier export." }) : null,
      el("dl", { class: "kv review-scores" }, rows.map(([fault, score]) => [
        el("dt", { text: `${FAULT_WORDS[fault] ?? fault} ${NUMBER.format(score * 100)} %` }),
        el("dd", { text: screen.where[fault] ?? "" }),
      ])),
      screen.summary ? el("p", { class: "small", style: "margin:6px 0 0", text: screen.summary }) : null,
    ].filter(Boolean));
  }

  // The counts each state adds to, and which states each "Show" choice lists: a verdict updates the list in place, never
  // fetches it again (on a bake of 60,675 cells that is 11.6 MB for every keypress).
  const COUNT_OF = { clean: "clean", unclean: "unclean", changed: "changed", "not-reviewed": "notReviewed" };
  const SHOWN = { todo: ["not-reviewed", "changed"], unclean: ["unclean"], clean: ["clean"], all: ["clean", "unclean", "changed", "not-reviewed"] };

  async function mark(clean) {
    if (!cell || busy) return;
    const why = loading ? STILL_LOADING : whyNotJudged(truthState);
    if (why) { status.textContent = why; return; }
    busy = true;
    cleanButton.disabled = uncleanButton.disabled = true;
    // What was shown, taken before any await: `at` and `cell` move while the next cell loads.
    const index = cell.cell.index;
    const was = cell.state;
    try {
      const response = await fetch(`/api/review/${encodeURIComponent(id)}/${index}`, {
        method: "POST", headers: { "Content-Type": "application/json" }, signal: ctx.abort.signal,
        body: JSON.stringify({ clean, faults: clean ? [] : [...chosen], note: note.value,
          session: cell.cell.session, x: cell.cell.x, y: cell.cell.y, digest: cell.digest }),
      });
      if (response.status === 409) {
        // The truth or the cell moved since this page loaded it: nothing was kept; show what is there now.
        const message = (await response.json().catch(() => ({}))).error ?? "this cell changed";
        busy = false;
        await reload(index);
        status.textContent = `Not marked: ${message}`;
        return;
      }
      if (!response.ok) throw new Error((await response.json().catch(() => ({}))).error ?? `${response.status} ${response.statusText}`);
      const marked = await response.json();
      const pos = list.items.findIndex(i => i.index === index);
      if (pos < 0) {
        // The list was replaced while the verdict was in flight: it is fresh, so take it again and stay on this cell.
        busy = false;
        await reload(index);
        return;
      }
      list.counts[COUNT_OF[was]]--;
      list.counts[COUNT_OF[marked.state]]++;
      list.items[pos].state = marked.state;
      showCounts();
      busy = false;
      if (SHOWN[show].includes(marked.state)) await go(pos + 1, true);
      else {
        list.items.splice(pos, 1);
        await go(Math.min(pos, list.items.length - 1), true);
      }
    } catch (error) {
      if (error.name !== "AbortError") status.textContent = `Could not mark it: ${error.message}`;
    } finally {
      busy = false;
      cleanButton.disabled = uncleanButton.disabled = false;
    }
  }

  const onKey = e => {
    if (e.target instanceof HTMLInputElement || e.target instanceof HTMLSelectElement || e.target instanceof HTMLTextAreaElement) {
      if (e.key === "Escape") e.target.blur();
      return;
    }
    if (e.ctrlKey || e.metaKey || e.altKey) return;
    const k = e.key.toLowerCase();
    // A verdict is one press: a key held down repeats, and would run through the cells.
    if (k === "c") { e.preventDefault(); if (!e.repeat) mark(true); }
    else if (k === "u") { e.preventDefault(); if (!e.repeat) mark(false); }
    else if (k === "j" || e.key === "ArrowRight") { e.preventDefault(); go(at + 1); }
    else if (k === "k" || e.key === "ArrowLeft") { e.preventDefault(); go(at - 1); }
    else if (/^[1-6]$/.test(e.key)) { e.preventDefault(); toggle(FAULTS[Number(e.key) - 1][0]); }
  };
  document.addEventListener("keydown", onKey);
  ctx.abort.signal.addEventListener("abort", () => document.removeEventListener("keydown", onKey));
  await reload(null);
}

// ---------------------------------------------------------------- arms

async function armsView(ctx) {
  const data = await api("/api/arms", ctx.abort.signal);
  const search = el("input", { type: "search", placeholder: "Filter by arm or set", "aria-label": "Filter arms" });
  const added = JSON.parse(localStorage.getItem("board-arm-columns") ?? "[]").filter(n => data.leafNames.includes(n));
  const picker = el("select", { "aria-label": "Add a score.json column" },
    el("option", { value: "", text: "Add a score.json column" }), data.leafNames.map(n => el("option", { value: n, text: n })));
  const count = el("span", { class: "muted small" });
  const body = el("div", { class: "table-wrap" });
  view.append(el("div", { class: "toolbar" }, search, goalSelect(() => render()), el("span", { class: "col-picker" }, picker), count), el("div", { class: "card" }, body));
  let sort = { key: "set", dir: 1 };
  search.addEventListener("input", render);
  picker.addEventListener("change", () => {
    if (picker.value && !added.includes(picker.value)) { added.push(picker.value); save(); render(); }
    picker.value = "";
  });
  const save = () => localStorage.setItem("board-arm-columns", JSON.stringify(added));
  render();

  function columns() {
    return [
      { key: "name", label: "Arm", value: a => a.name, sortValue: a => a.name },
      { key: "set", label: "Set", value: a => a.set, sortValue: a => `${a.set}\u0000${a.name}` },
      ...data.labels.map(label => ({ key: `f:${label}`, label, numeric: true, value: a => a.fields[label]?.values ?? "", sortValue: a => a.fields[label]?.sort ?? null, title: a => a.fields[label]?.text })),
      ...added.map(name => ({ key: `l:${name}`, label: name, numeric: true, removable: true, value: a => a.leaves[name] === undefined || a.leaves[name] === null ? "" : typeof a.leaves[name] === "number" ? fmt(a.leaves[name]) : a.leaves[name],
        sortValue: a => typeof a.leaves[name] === "number" ? a.leaves[name] : null })),
    ];
  }

  function render() {
    const cols = columns();
    const text = search.value.trim().toLowerCase();
    const shown = data.arms.filter(a => goalPasses(a) && (!text || a.name.toLowerCase().includes(text) || a.set.toLowerCase().includes(text)));
    const col = cols.find(c => c.key === sort.key) ?? cols[1];
    shown.sort((x, y) => {
      const a = col.sortValue(x), b = col.sortValue(y);
      if (a === null && b === null) return 0;
      if (a === null) return 1;
      if (b === null) return -1;
      return (typeof a === "number" ? a - b : String(a).localeCompare(String(b))) * sort.dir;
    });
    count.textContent = `${shown.length} of ${data.arms.length} arms`;
    if (data.arms.length === 0) { body.replaceChildren(message("No scored arm found yet: no row.txt, score.json, score folder or eval set in the roots.")); return; }
    body.replaceChildren(el("table", {},
      el("thead", {}, el("tr", {}, cols.map(c => {
        const active = sort.key === c.key;
        const th = el("th", { scope: "col", class: c.numeric ? "num" : c.key === "name" ? "sticky" : c.key === "set" ? "nowrap" : "", "aria-sort": active ? (sort.dir > 0 ? "ascending" : "descending") : "none" },
          el("button", { type: "button", class: "sort", title: `Sort by ${c.label}`, onclick: () => { sort = { key: c.key, dir: active ? -sort.dir : (c.numeric ? -1 : 1) }; render(); } },
            c.label, active ? (sort.dir > 0 ? " ▲" : " ▼") : ""));
        if (c.removable) th.append(el("button", { type: "button", class: "remove-col", title: `Remove the column ${c.label}`, "aria-label": `Remove the column ${c.label}`, text: " ×",
          onclick: () => { added.splice(added.indexOf(c.label), 1); save(); render(); } }));
        return th;
      }))),
      el("tbody", {}, shown.map(a => {
        const href = `#/arms/${a.id}`;
        return el("tr", { class: "clickable", onclick: e => { if (e.target.tagName !== "A") location.hash = href; } },
          cols.map((c, i) => i === 0
            ? el("th", { scope: "row", class: "name-cell sticky" }, el("a", { href }, breakable(a.name)), a.tag && a.tag !== a.name && a.tag !== `w-${a.name}` ? el("div", { class: "path" }, breakable(a.tag)) : null,
              el("div", { class: "path" }, goalTag(a)))
            : el("td", { class: c.numeric ? "num" : c.key === "set" ? "nowrap" : "", title: c.title?.(a) ?? "" }, c.value(a))));
      }))));
  }
}

async function armView(ctx, id) {
  const detail = await api(`/api/arms/${encodeURIComponent(id)}`, ctx.abort.signal);
  const arm = detail.arm;
  const fields = Object.entries(arm.fields);
  const leaves = Object.entries(arm.leaves);
  view.append(crumbs({ href: "#/arms", text: "Arms" }, { text: arm.name }),
    el("div", { class: "card" },
      el("div", { class: "card-head" }, el("h1", { class: "session-name", text: arm.name }), el("span", { class: "muted", text: arm.set })),
      el("p", { class: "small" }, GOAL_WORDS[arm.goal] ?? arm.goal, el("span", { class: "muted", text: ` (${arm.goalWhy})` })),
      el("p", { class: "path" }, breakable(arm.folder)),
      fields.length ? el("dl", { class: "kv" }, fields.map(([label, f]) => [el("dt", { text: label }), el("dd", { title: f.text, text: f.values })])) : message("This arm has no row.txt.")),
    el("div", { class: "card" }, el("h2", { text: "Eval sets" }),
      detail.evals.length ? el("ul", {}, detail.evals.map(e => el("li", {}, el("a", { href: `#/tiles/${e.id}`, text: e.name }), el("span", { class: "muted small", text: ` ${e.cells ?? "?"} tiles; ${e.detail ?? ""}` }))))
        : message("No eval set of this name in the roots.")),
    el("div", { class: "card" }, el("h2", { text: `Reports (${detail.reports.length})` }),
      detail.reports.length ? detail.reports.map(r => report(arm.id, r)) : message("No report beside this arm.")),
    leaves.length ? el("div", { class: "card" }, el("details", {}, el("summary", { text: `All ${leaves.length} numbers in score.json` }),
      el("dl", { class: "kv" }, leaves.map(([name, value]) => [el("dt", { text: name }), el("dd", { text: typeof value === "number" ? fmt(value) : String(value ?? "") })])))) : null);
}

function report(armId, r) {
  const details = el("details", { class: "report" },
    el("summary", {}, el("span", { text: r.name }), el("span", { class: "muted small", text: `${r.image ? "picture" : "text"}, ${INTEGER.format(Math.ceil(r.size / 1024))} KiB` })));
  let loaded = false;
  details.addEventListener("toggle", async () => {
    if (!details.open || loaded) return;
    loaded = true;
    const url = `/api/arms/${armId}/reports/${r.index}`;
    if (r.image) details.append(el("img", { src: url, alt: r.name }));
    else {
      const pre = el("pre", { text: "Loading" });
      details.append(pre);
      try { pre.textContent = await (await fetch(url)).text(); } catch (error) { pre.textContent = `Could not read: ${error.message}`; }
    }
  });
  return details;
}

// Started last, once every view and constant above exists.
if (!location.hash) history.replaceState(null, "", "#/runs");
route();
