// The Overview, at /, charts what the network asked for over a range the URL names (`range`: 1h, 24h, 7d, 30d,
// 1y; 24h unless given): queries let in stacked above a line and queries turned away hanging below it, the answer
// codes beside the span before, the names turned away most, the busiest devices, and the queries arriving now. The
// same counts show as a table (`view=table`). Allowing a name from the list needs blocking: modify, and the feed of
// new queries needs logs: view.

import { api, ApiError, apiUrl, errorText } from "./api.js";
import { esc } from "./dom.js";
import { navigate, param, withParam } from "./router.js";
import { toast, undoToast } from "./toast.js";

const MINUTE = 60000;
const HOUR = 60 * MINUTE;
const DAY = 24 * HOUR;

/** Each range, its span or the server's days it covers, the bucket it is charted in, and what to call it. */
const RANGES = {
    "1h": { span: HOUR, bucket: "15m", step: 15 * MINUTE, title: "Last hour" },
    "24h": { span: DAY, bucket: "15m", step: 15 * MINUTE, title: "Last 24 hours" },
    "7d": { span: 7 * DAY, bucket: "1h", step: HOUR, title: "Last 7 days" },
    "30d": { days: 30, bucket: "1d", step: DAY, title: "Last 30 days" },
    "1y": { days: 365, bucket: "1d", step: DAY, title: "Last year" },
};

const SERIES = ["local", "cached", "resolved", "blocked"];
const NAMES = { local: "Local", cached: "Cached", resolved: "Resolved", blocked: "Blocked" };
const RCODES = [["noError", "Answered"], ["nxDomain", "Name doesn't exist"], ["serverFailure", "Server failure"], ["refused", "Refused"], ["dropped", "Dropped"]];

const TOP = 8;
const FEED_ROWS = 12;

/** How often the counts are read again while the page shows. */
const REFRESH_MS = 60000;

let view = null;

function holds(me, section, flag) {
    return me.permissions[section]?.[flag] === true;
}

function fmt(n) {
    return n.toLocaleString();
}

function pct(part, whole) {
    return whole > 0 ? Math.round((part / whole) * 100) + "%" : "0%";
}

function rangeOf() {
    const name = param("range");
    return name in RANGES ? name : "24h";
}

/**
 * The span to chart, as /stats parameters. Hours end at the next bucket boundary after now, so the newest bucket is
 * the one still filling. Days are the server's days with today the last, since only the server knows where its
 * midnights fall.
 */
function spanOf(range) {
    const { span, step, days } = RANGES[range];
    if (days) return `days=${days}`;
    const to = Math.ceil(Date.now() / step) * step;
    return `from=${encodeURIComponent(new Date(to - span).toISOString())}&to=${encodeURIComponent(new Date(to).toISOString())}`;
}

/** Draws the page for the URL. Called on every change of URL while the page is showing. */
export function renderOverview(main, { me }) {
    if (view === null || !main.contains(view.root)) {
        stop();
        main.innerHTML = `<div class="overview-page"></div>`;
        view = { root: main.querySelector(".overview-page"), me, gen: 0, range: null, data: null, feed: [], stream: null, timer: null, paused: false };
        skeleton(view);
        view.timer = setInterval(() => {
            if (view !== null && document.body.contains(view.root)) load(view, true);
            else stop();
        }, REFRESH_MS);
        follow(view);
    }
    view.me = me;

    const range = rangeOf();
    for (const button of view.root.querySelectorAll("#ov-range button")) {
        button.setAttribute("aria-pressed", String(button.dataset.range === range));
    }
    const asTable = param("view") === "table";
    view.root.querySelector("#ov-door-panel").classList.toggle("as-table", asTable);
    const toggle = view.root.querySelector("#ov-as-table");
    toggle.setAttribute("aria-pressed", String(asTable));
    toggle.textContent = asTable ? "Show as chart" : "Show as table";

    if (view.range !== range) {
        view.range = range;
        view.root.querySelector("#ov-title").textContent = RANGES[range].title;
        load(view, false);
    }
}

function stop() {
    if (view === null) return;
    clearInterval(view.timer);
    view.stream?.close();
    view.resize?.disconnect();
    view = null;
}

function skeleton(v) {
    v.root.innerHTML = `
        <div class="page-head">
            <div><h1 tabindex="-1" id="ov-title"></h1><p id="ov-summary">Loading…</p></div>
            <div class="actions">
                <div class="seg" role="group" aria-label="Time range" id="ov-range">
                    ${Object.keys(RANGES).map(range => `<button type="button" data-range="${range}">${range}</button>`).join("")}
                </div>
            </div>
        </div>
        <section class="panel door-panel" id="ov-door-panel" aria-labelledby="ov-door-title">
            <h2 class="sr-only" id="ov-door-title">Queries answered and turned away</h2>
            <div class="door-legend" id="ov-legend"></div>
            <div class="door-wrap"><div class="door-chart" id="ov-door"></div><div class="door-tip" id="ov-tip" hidden></div></div>
            <div class="door-table" id="ov-table"></div>
            <div class="door-tools"><button class="btn small" type="button" id="ov-as-table" aria-pressed="false">Show as table</button></div>
        </section>
        <section class="health" id="ov-health" aria-label="Answer codes"></section>
        <div class="below">
            <section class="panel">
                <h2 class="section-title">Turned away most${holds(v.me, "logs", "view") ? `<a class="link" href="/queries?result=blocked">All blocked queries</a>` : ""}</h2>
                <div id="ov-blocked"><div class="empty">Loading…</div></div>
            </section>
            <section class="panel">
                <h2 class="section-title">Busiest devices${holds(v.me, "devices", "view") ? `<a class="link" href="/clients">All devices</a>` : ""}</h2>
                <div id="ov-devices"><div class="empty">Loading…</div></div>
            </section>
            <section class="panel">
                <h2 class="section-title">Happening now<button class="btn small quiet" id="ov-feed-toggle" type="button">Pause feed</button></h2>
                <ul class="feed" id="ov-feed"></ul>
            </section>
        </div>`;

    v.root.querySelector("#ov-range").addEventListener("click", event => {
        const button = event.target.closest("button[data-range]");
        if (button) navigate(withParam("range", button.dataset.range === "24h" ? "" : button.dataset.range), { replace: true });
    });
    v.root.querySelector("#ov-as-table").addEventListener("click", () => {
        navigate(withParam("view", param("view") === "table" ? "" : "table"), { replace: true });
    });
    v.root.querySelector("#ov-blocked").addEventListener("click", event => {
        const button = event.target.closest("[data-allow]");
        if (button) allow(v, button);
    });
    v.root.querySelector("#ov-feed-toggle").addEventListener("click", event => {
        v.paused = !v.paused;
        event.currentTarget.textContent = v.paused ? "Resume feed" : "Pause feed";
    });

    const door = v.root.querySelector("#ov-door");
    let width = door.clientWidth;
    v.resize = new ResizeObserver(() => {
        if (door.clientWidth !== width) {
            width = door.clientWidth;
            if (v.data) drawDoor(v);
        }
    });
    v.resize.observe(door);
    drawFeed(v);
}

/** Reads the counts and the two lists for the range. A quiet read, on the timer, leaves the page as it is on failure. */
async function load(v, quiet) {
    const gen = ++v.gen;
    const range = v.range;

    let stats;
    try {
        stats = await api.get(`/stats?bucket=${RANGES[range].bucket}&${spanOf(range)}`);
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        if (gen !== v.gen || quiet) return;
        v.data = null;
        v.root.querySelector("#ov-summary").textContent = errorText(error);
        return;
    }
    if (gen !== v.gen) return;
    v.data = { stats };
    drawSummary(v);
    drawDoor(v);
    drawTable(v);
    drawHealth(v);

    // The lists cover the span the counts did, which the server worked out for a range of days.
    const span = `from=${encodeURIComponent(stats.from)}&to=${encodeURIComponent(stats.to)}`;
    const lists = await Promise.allSettled([
        api.get(`/stats/top?kind=blockedDomains&limit=${TOP}&${span}`),
        api.get(`/stats/top?kind=devices&limit=${TOP}&${span}`),
    ]);
    if (gen !== v.gen) return;
    drawBlocked(v, lists[0]);
    drawDevices(v, lists[1]);
}

function drawSummary(v) {
    const { totals } = v.data.stats;
    const letIn = totals.queries - totals.blocked;
    v.root.querySelector("#ov-summary").textContent = totals.queries === 0
        ? "No queries in this span yet."
        : `${fmt(totals.queries)} ${totals.queries === 1 ? "query" : "queries"}${totals.devices > 0 ? ` from ${fmt(totals.devices)} ${totals.devices === 1 ? "device" : "devices"}` : ""}. ${fmt(totals.blocked)} ${totals.blocked === 1 ? "was" : "were"} turned away, and the cache answered ${pct(totals.cached, letIn)} of the rest.`;

    v.root.querySelector("#ov-legend").innerHTML = SERIES.map(key => `
        <div class="item">
            <span class="label"><span class="swatch ${key}"></span>${NAMES[key]}</span>
            <span class="value">${fmt(totals[key])}</span>
            <span class="share">${pct(totals[key], totals.queries)} of queries</span>
        </div>`).join("");
}

/** A bucket's name: a day bucket by the server's date it covers, a shorter one by its start in this browser. */
function bucketLabel(v, bucket) {
    const step = RANGES[v.range].step;
    // Read as this browser's noon on that date, so formatting it shows the same date.
    if (step === DAY) return new Date(bucket.date + "T12:00:00").toLocaleDateString(undefined, { month: "short", day: "numeric" });
    const start = new Date(bucket.start);
    const time = start.toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" });
    return step === HOUR ? start.toLocaleDateString(undefined, { weekday: "short" }) + " " + time : time;
}

/** A nice step for the count axis: 1, 2, or 5 times a power of ten, giving about four lines. */
function axisStep(max) {
    const rough = max / 4;
    const power = 10 ** Math.floor(Math.log10(Math.max(rough, 1)));
    const lead = rough / power;
    return (lead > 5 ? 10 : lead > 2 ? 5 : lead > 1 ? 2 : 1) * power;
}

/**
 * The chart: each bucket's local, cached, and resolved queries stack up from the line, and its blocked queries hang
 * below it. Drawn at the real pixel width so the labels stay legible on a phone.
 */
function drawDoor(v) {
    const host = v.root.querySelector("#ov-door");
    const buckets = v.data.stats.buckets;
    const width = Math.max(320, host.clientWidth);
    const narrow = width < 700;
    const padLeft = narrow ? 40 : 64;
    const padRight = 8;
    const padTop = 10;
    const padBottom = 26;
    const plot = narrow ? 200 : 250;
    const maxUp = Math.max(1, ...buckets.map(b => b.local + b.cached + b.resolved));
    const maxDown = Math.max(...buckets.map(b => b.blocked));
    const scale = plot / (maxUp + maxDown);
    const base = padTop + maxUp * scale;
    const height = padTop + plot + padBottom;
    const slot = (width - padLeft - padRight) / Math.max(1, buckets.length);
    const bar = Math.max(1, slot - (slot > 6 ? 2 : 0.5));
    const everyNth = Math.max(1, Math.ceil(buckets.length / (narrow ? 4 : 8)));

    let bars = "";
    let hits = "";
    let ticks = "";
    buckets.forEach((bucket, i) => {
        const x = padLeft + i * slot + (slot - bar) / 2;
        let y = base;
        for (const key of ["local", "cached", "resolved"]) {
            const h = bucket[key] * scale;
            y -= h;
            if (h > 0) bars += `<rect class="bar ${key}" x="${x.toFixed(2)}" y="${y.toFixed(2)}" width="${bar.toFixed(2)}" height="${h.toFixed(2)}"/>`;
        }
        const down = bucket.blocked * scale;
        if (down > 0) bars += `<rect class="bar blocked" x="${x.toFixed(2)}" y="${(base + 1).toFixed(2)}" width="${bar.toFixed(2)}" height="${down.toFixed(2)}"/>`;
        hits += `<rect class="hit" data-i="${i}" x="${(padLeft + i * slot).toFixed(2)}" y="${padTop}" width="${slot.toFixed(2)}" height="${plot}"/>`;
        if (i % everyNth === 0) {
            ticks += `<text class="axis-label" x="${(x + bar / 2).toFixed(2)}" y="${height - 6}" text-anchor="middle">${esc(bucketLabel(v, bucket))}</text>`;
        }
    });

    let grid = "";
    const step = axisStep(maxUp);
    for (let value = step; value < maxUp; value += step) {
        const y = (base - value * scale).toFixed(2);
        grid += `<line class="grid" x1="${padLeft}" x2="${width - padRight}" y1="${y}" y2="${y}"/><text class="axis-label" x="${padLeft - 8}" y="${Number(y) + 4}" text-anchor="end">${fmt(value)}</text>`;
    }

    host.innerHTML = `
        <svg viewBox="0 0 ${width} ${height}" role="img" aria-label="Queries per ${RANGES[v.range].bucket} bucket. Answered queries stack above the line, and blocked queries hang below it. The same counts are in the table.">
            ${grid}${bars}
            <line class="baseline" x1="${padLeft}" x2="${width - padRight}" y1="${base.toFixed(2)}" y2="${base.toFixed(2)}"/>
            ${ticks}${hits}
        </svg>`;

    const tip = v.root.querySelector("#ov-tip");
    for (const hit of host.querySelectorAll(".hit")) {
        const i = Number(hit.dataset.i);
        const bucket = buckets[i];
        // A bucket runs to the next one's start, since a server day can be 23 or 25 hours.
        const end = i + 1 < buckets.length ? buckets[i + 1].start : v.data.stats.to;
        hit.addEventListener("pointerenter", () => {
            const total = SERIES.reduce((sum, key) => sum + bucket[key], 0);
            tip.innerHTML = `
                <div class="when">${esc(bucketLabel(v, bucket))}</div>
                ${["resolved", "cached", "local"].map(key => `<div class="row"><span class="swatch ${key}"></span>${NAMES[key]}<b>${fmt(bucket[key])}</b></div>`).join("")}
                <div class="row split"><span class="swatch blocked"></span>Blocked<b>${fmt(bucket.blocked)} (${pct(bucket.blocked, total)})</b></div>`;
            tip.hidden = false;
            const box = host.getBoundingClientRect();
            const at = (Number(hit.getAttribute("x")) + slot / 2) * (box.width / width);
            tip.style.left = Math.min(Math.max(0, box.width - 200), Math.max(0, at + 14)) + "px";
        });
        hit.addEventListener("pointerleave", () => {
            tip.hidden = true;
        });
        if (holds(v.me, "logs", "view")) {
            hit.classList.add("opens");
            hit.addEventListener("click", () => {
                navigate(`/queries?from=${encodeURIComponent(bucket.start)}&to=${encodeURIComponent(end)}&live=off`);
            });
        }
    }
}

/** The chart's counts as a table, newest first, leaving out the buckets nothing was asked in. */
function drawTable(v) {
    const rows = v.data.stats.buckets
        .filter(bucket => SERIES.some(key => bucket[key] > 0))
        .reverse()
        .map(bucket => `<tr><th scope="row">${esc(bucketLabel(v, bucket))}</th>${SERIES.map(key => `<td class="num">${fmt(bucket[key])}</td>`).join("")}</tr>`)
        .join("");
    v.root.querySelector("#ov-table").innerHTML = rows === ""
        ? `<div class="empty">Nothing was asked in this span.</div>`
        : `<table class="table"><thead><tr><th>Starting</th>${SERIES.map(key => `<th class="num">${NAMES[key]}</th>`).join("")}</tr></thead><tbody>${rows}</tbody></table>`;
}

/** The answer codes, each beside its count in the equal span before. */
function drawHealth(v) {
    const { rcodes, previous } = v.data.stats;
    v.root.querySelector("#ov-health").innerHTML = RCODES.map(([key, label]) => {
        const now = rcodes[key];
        const before = previous.rcodes[key];
        const change = before === 0
            ? (now === 0 ? "None before either" : "None in the span before")
            : `${now >= before ? "Up" : "Down"} ${pct(Math.abs(now - before), before)} from ${fmt(before)}`;
        // A name that doesn't exist is an ordinary answer. A failure or a dropped query is worth a look.
        const worry = (key === "serverFailure" || key === "dropped") && now > 0;
        return `<div class="health-item${worry ? " warn" : ""}"><span class="label">${label}</span><span class="value">${fmt(now)}</span><span class="share">${change}</span></div>`;
    }).join("");
}

function listFailed(result) {
    const error = result.reason;
    if (!(error instanceof ApiError)) throw error;
    return `<div class="empty">${esc(errorText(error))}</div>`;
}

function drawBlocked(v, result) {
    const target = v.root.querySelector("#ov-blocked");
    if (result.status !== "fulfilled") {
        target.innerHTML = listFailed(result);
        return;
    }
    const items = result.value.items;
    if (items.length === 0) {
        target.innerHTML = `<div class="empty">Nothing was turned away in this span, or query history is off.</div>`;
        return;
    }
    const canAllow = holds(v.me, "blocking", "modify");
    target.innerHTML = `
        <table class="table">
            <thead><tr><th>Domain and what matched</th><th class="num">Hits</th><th><span class="sr-only">Actions</span></th></tr></thead>
            <tbody>${items.map(item => {
                const by = item.blockedBy;
                const what = !by ? "" : by.source === "upstream" ? "Upstream resolver" : by.source === "list" ? (by.listName ?? "A list since removed") : "Your rule";
                return `<tr>
                    <td><a class="mono" href="/queries?domain=${encodeURIComponent(item.name)}&result=blocked">${esc(item.name)}</a><div class="client-ip">${esc(what)}</div></td>
                    <td class="num">${fmt(item.queries)}</td>
                    <td>${canAllow ? `<button class="btn small quiet" type="button" data-allow="${esc(item.name)}">Allow</button>` : ""}</td>
                </tr>`;
            }).join("")}</tbody>
        </table>`;
}

function drawDevices(v, result) {
    const target = v.root.querySelector("#ov-devices");
    if (result.status !== "fulfilled") {
        target.innerHTML = listFailed(result);
        return;
    }
    const items = result.value.items;
    if (items.length === 0) {
        target.innerHTML = `<div class="empty">No known device asked anything in this span.</div>`;
        return;
    }
    const linked = holds(v.me, "devices", "view");
    target.innerHTML = `
        <table class="table">
            <thead><tr><th>Device</th><th class="num">Queries</th><th class="num">Turned away</th></tr></thead>
            <tbody>${items.map(item => {
                const name = esc(item.device.name || "Unnamed device");
                return `<tr>
                    <td>${linked ? `<a class="client-name" href="/clients/${encodeURIComponent(item.device.id)}">${name}</a>` : name}</td>
                    <td class="num">${fmt(item.queries)}</td>
                    <td class="num">${fmt(item.blocked)} <span class="muted">${pct(item.blocked, item.queries)}</span></td>
                </tr>`;
            }).join("")}</tbody>
        </table>`;
}

/** Allows a name for everyone, with an Undo that takes the rule out again. */
async function allow(v, button) {
    const name = button.dataset.allow;
    button.disabled = true;
    try {
        const rule = await api.post("/blocking/rules", { action: "allow", kind: "domain", value: name, scope: { type: "everyone", id: null }, comment: "From the Overview" });
        undoToast(`Allowed ${name} for everyone. It applies from the next query.`, () => api.delete("/blocking/rules/" + rule.id));
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        toast(error.code === "conflict" ? `${name} is already allowed for everyone.` : errorText(error), { level: "error" });
    } finally {
        button.disabled = false;
    }
}

/** Listens for queries as they are answered, for the feed. Needs logs: view. */
function follow(v) {
    if (!holds(v.me, "logs", "view")) return;
    const stream = new EventSource(apiUrl("/events?topics=queries"));
    v.stream = stream;
    stream.addEventListener("query", event => {
        if (view !== v || !document.body.contains(v.root)) {
            stream.close();
            return;
        }
        if (v.paused) return;
        try {
            v.feed.unshift(JSON.parse(event.data));
        } catch {
            return;
        }
        if (v.feed.length > FEED_ROWS) v.feed.length = FEED_ROWS;
        if (v.feedDrawing) return;
        v.feedDrawing = true;
        requestAnimationFrame(() => {
            v.feedDrawing = false;
            if (view === v) drawFeed(v);
        });
    });
}

function drawFeed(v) {
    const feed = v.root.querySelector("#ov-feed");
    if (!holds(v.me, "logs", "view")) {
        feed.innerHTML = `<li class="empty">Needs the View permission on Logs.</li>`;
        v.root.querySelector("#ov-feed-toggle").hidden = true;
        return;
    }
    if (v.feed.length === 0) {
        feed.innerHTML = `<li class="empty">Waiting for the next query.</li>`;
        return;
    }
    feed.innerHTML = v.feed.map(query => {
        const who = query.device ? (query.device.name || query.clientAddress || "Unnamed device") : (query.clientAddress ?? "Hidden");
        const time = new Date(query.at).toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit", second: "2-digit" });
        return `<li><span class="swatch ${esc(query.result)}"></span><span class="mono cut">${esc(query.name || ".")}</span><span class="who cut">${esc(who)}</span><span class="time">${esc(time)}</span></li>`;
    }).join("");
}

export function overviewCommands() {
    return Object.entries(RANGES).map(([range, { title }]) => ({
        group: "Overview", label: `Show the ${title.toLowerCase()}`, kind: "Range", run: () => navigate("/" + (range === "24h" ? "" : "?range=" + range)),
    }));
}
