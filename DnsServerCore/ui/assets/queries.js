// The Queries page. /queries lists the query log, newest first. The URL holds every filter (`domain`,
// `device`, `result`, `type`, `rcode`, `protocol`, `from`, `to`), `open`, the query whose detail is showing, and
// `live=off` when the list isn't following new queries. While it is following and no end time is set, the page
// listens to the stream's queries topic with the same filters and puts each new query on top. Allowing or blocking a
// name from a query's detail needs blocking: modify.

import { api, ApiError, apiUrl, errorText } from "./api.js";
import { esc } from "./dom.js";
import { navigate, param } from "./router.js";
import { toast, undoToast } from "./toast.js";

const ROOT = "/queries";
const PAGE_SIZE = 100;

/** How many rows the page keeps while new queries arrive, so a busy network can't grow it without end. */
const MAX_LIVE_ROWS = 500;

/** How long after the last keystroke the domain filter is applied. */
const FILTER_DELAY_MS = 300;

const FILTERS = ["domain", "device", "result", "type", "rcode", "protocol", "from", "to"];
const MORE_FILTERS = ["type", "rcode", "protocol", "from", "to"];

const RESULTS = [["", "All"], ["blocked", "Blocked"], ["resolved", "Resolved"], ["cached", "Cached"], ["local", "Local"], ["dropped", "Dropped"]];
const RESULT_NAMES = { blocked: "Blocked", resolved: "Resolved", cached: "Cached", local: "Local", dropped: "Dropped" };
const TYPES = ["A", "AAAA", "HTTPS", "CNAME", "MX", "TXT", "PTR", "SRV", "NS", "SOA"];
const RCODES = [["noError", "No error"], ["nxDomain", "Name doesn't exist"], ["serverFailure", "Server failure"], ["refused", "Refused"]];
const PROTOCOLS = [["udp", "UDP"], ["tcp", "TCP"], ["tls", "DNS over TLS"], ["https", "DNS over HTTPS"], ["quic", "DNS over QUIC"]];
const PROTOCOL_NAMES = Object.fromEntries(PROTOCOLS);

let view = null;

function holds(me, section, flag) {
    return me.permissions[section]?.[flag] === true;
}

/** The filters the URL holds, by name; a filter that isn't set is absent. */
function filtersOf() {
    const filters = {};
    for (const name of FILTERS) {
        const value = param(name);
        if (value !== "") filters[name] = value;
    }
    return filters;
}

/** The page's URL for a set of filters, keeping whether the list is live. */
function urlFor(filters, extra = {}) {
    const search = new URLSearchParams();
    for (const name of FILTERS) if (filters[name]) search.set(name, filters[name]);
    const live = "live" in extra ? extra.live : param("live");
    if (live) search.set("live", live);
    if (extra.open) search.set("open", extra.open);
    const qs = search.toString();
    return ROOT + (qs ? "?" + qs : "");
}

/** The filters as an API query string, without a leading question mark. */
function apiQuery(filters) {
    const search = new URLSearchParams();
    for (const name of FILTERS) if (filters[name]) search.set(name, filters[name]);
    return search.toString();
}

function deviceLabel(query) {
    if (query.device) return query.device.name || query.clientAddress || "Unnamed device";
    return query.clientAddress ?? "Hidden";
}

function clock(iso) {
    const at = new Date(iso);
    const today = new Date().toDateString() === at.toDateString();
    const time = at.toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit", second: "2-digit" });
    return today ? time : at.toLocaleDateString(undefined, { month: "short", day: "numeric" }) + " " + time;
}

function duration(ms) {
    return ms < 1 ? "under 1 ms" : `${ms < 10 ? ms.toFixed(1) : Math.round(ms)} ms`;
}

/** What blocked a query, in a few words, for the row. */
function blockedBy(blocked) {
    if (!blocked) return "";
    if (blocked.source === "upstream") return "by the upstream resolver";
    if (blocked.source === "list") return blocked.listName ?? "a list since removed";
    return blocked.source === "pattern" ? "your pattern" : "your rule";
}

function resultHtml(query) {
    if (query.result === "blocked") {
        return `<span class="chip blocked">Blocked</span><span class="detail">${esc(blockedBy(query.blocked))}</span>`;
    }
    const detail = query.result === "resolved" ? duration(query.durationMs)
        : query.result === "local" ? (query.zone ?? "")
        : query.result === "dropped" ? "no answer sent" : "";
    // A dropped query has no answer code.
    const failed = query.rcode && query.rcode !== "noError" ? ` <span class="chip">${esc(query.rcode)}</span>` : "";
    return `<span class="swatch ${esc(query.result)}"></span>${esc(RESULT_NAMES[query.result] ?? query.result)}${failed}<span class="detail">${esc(detail)}</span>`;
}

function rowHtml(query, open, fresh) {
    const device = query.device
        ? `<a class="client-name" href="/clients/${encodeURIComponent(query.device.id)}">${esc(deviceLabel(query))}</a>`
        : esc(deviceLabel(query));
    return `
        <tr class="q${fresh ? " fresh" : ""}" data-id="${query.id}">
            <td class="time col-time">${esc(clock(query.at))}</td>
            <td class="cut">${device}</td>
            <td class="cut"><button class="link-button mono" type="button" data-open="${query.id}" aria-expanded="${open}">${esc(query.name || ".")}</button></td>
            <td class="col-type">${esc(query.type)}</td>
            <td><div class="result">${resultHtml(query)}</div></td>
        </tr>${open ? whyHtml(query) : ""}`;
}

/** The detail under an open row: why the query ended as it did, what can be done about it, and its facts. */
function whyHtml(query) {
    const me = view.me;
    const canRule = holds(me, "blocking", "modify");
    const who = query.device ? deviceLabel(query) : null;
    const actions = [];
    let title;
    let text;

    if (query.result === "blocked") {
        title = "Why it was blocked";
        const by = query.blocked;
        if (!by) {
            text = "Something other than Porter's own blocking turned this away, such as an app.";
        } else if (by.source === "upstream") {
            text = "The resolver Porter forwards to answered that this name is blocked.";
        } else if (by.source === "list") {
            text = `<span class="rule">${esc(by.rule ?? "")}</span> in ${by.listName ? `<a href="/blocking">${esc(by.listName)}</a>` : "a list since removed"} matched this name.`;
        } else {
            const scope = by.scope ? (by.scope.type === "everyone" ? "everyone" : by.scope.name ?? `this ${by.scope.type}`) : null;
            text = `Your ${by.source === "pattern" ? "pattern" : "rule"} <span class="rule">${esc(by.rule ?? "")}</span>${scope ? `, which applies to ${esc(scope)},` : ""} matched this name.`;
        }
        if (canRule) {
            if (who) actions.push(["allow", "device", `Allow for ${who}`, "primary"]);
            actions.push(["allow", "everyone", "Allow for everyone", who ? "" : "primary"]);
        }
    } else {
        title = query.result === "dropped" ? "Why it got no answer" : "How it was answered";
        const via = !query.via ? ""
            : query.via.source === "root" ? " from the root servers"
            : ` through ${esc(query.via.forwarder ?? "")}`;
        text = query.result === "dropped" ? "Porter sent no answer, so the device timed out or asked again. Porter drops a query it can't take on, such as one that arrives while the resolver is too busy, or a packet that was an answer rather than a question."
            : query.result === "cached" ? `Answered from the cache${via ? `, which was filled${via}` : ""}.`
            : query.result === "local" ? `Answered by your ${query.zone ? `<a href="/zones/${encodeURIComponent(query.zone)}">${esc(query.zone)}</a> zone` : "own zones"}.`
            : `Resolved${via} in ${esc(duration(query.durationMs))}. Nothing blocked it.`;
        if (canRule) {
            if (who) actions.push(["block", "device", `Block for ${who}`, ""]);
            actions.push(["block", "everyone", "Block for everyone", ""]);
        }
    }

    const answer = query.answer.length === 0
        ? (query.result === "dropped" ? "None sent" : "No records")
        : query.answer.map(record => `${esc(record.type)} ${esc(record.data)}`).join("<br>");
    const buttons = actions.map(([action, scope, label, cls]) =>
        `<button class="btn small ${cls}" type="button" data-rule="${action}" data-scope="${scope}" data-id="${query.id}">${esc(label)}</button>`).join("");
    const check = holds(me, "blocking", "view")
        ? `<a class="btn small quiet" href="/blocking?check=${encodeURIComponent(query.name)}">Check against lists</a>` : "";
    const same = `<a class="btn small quiet" href="${esc(urlFor({ domain: query.name }))}">Queries for this name</a>`;

    return `
        <tr class="q-why" data-why="${query.id}"><td colspan="5"><div class="why-body">
            <div>
                <h3>${title}</h3>
                <p>${text}</p>
                <div class="why-actions">${buttons}${check}${same}</div>
            </div>
            <dl class="facts">
                <dt>Answer</dt><dd class="mono">${answer}</dd>
                <dt>Answer code</dt><dd>${esc(query.rcode ?? "None")}</dd>
                <dt>Asked over</dt><dd>${esc(PROTOCOL_NAMES[query.protocol] ?? query.protocol)}</dd>
                <dt>Asked by</dt><dd>${esc(deviceLabel(query))}${query.device && query.clientAddress ? ` <span class="muted">${esc(query.clientAddress)}</span>` : ""}</dd>
                <dt>Time</dt><dd>${esc(new Date(query.at).toLocaleString())}, in ${esc(duration(query.durationMs))}</dd>
                <dt>Seen</dt><dd data-seen="${query.id}">${holds(me, "dashboard", "view") ? "Counting…" : "Needs the Dashboard view permission"}</dd>
            </dl>
        </div></td></tr>`;
}

/** Draws the page for the URL. Called on every change of URL while the page is showing. */
export function renderQueries(main, { page, me }) {
    if (view === null || !main.contains(view.root)) {
        stopStream();
        main.innerHTML = `<div class="queries-page"></div>`;
        view = { root: main.querySelector(".queries-page"), me, gen: 0, key: null, items: [], next: null, devices: [], fresh: new Set(), stream: null, streamKey: null };
        skeleton(view, page);
        loadDevices(view);
    }
    view.me = me;
    show(view);
}

function skeleton(v, page) {
    const options = list => list.map(([value, label]) => `<option value="${esc(value)}">${esc(label)}</option>`).join("");
    v.root.innerHTML = `
        <div class="page-head"><div><h1 tabindex="-1">${esc(page.title)}</h1><p>${esc(page.blurb)}</p></div>
            <div class="actions"><a class="btn" id="q-export" download href="#">Export CSV</a></div></div>
        <div class="toolbar query-filters">
            <label class="sr-only" for="q-domain">Filter by domain</label>
            <input class="input" type="search" id="q-domain" placeholder="Filter by domain, like doubleclick.net" autocomplete="off" spellcheck="false">
            <label class="sr-only" for="q-device">Device</label>
            <select class="input" id="q-device"><option value="">All devices</option></select>
            <div class="filter-chips" id="q-chips" role="group" aria-label="Result"></div>
            <button class="btn" type="button" id="q-more-toggle" aria-expanded="false" aria-controls="q-more">More filters</button>
            <label class="live-toggle" for="q-live"><span class="live-dot"></span><input type="checkbox" class="switch" id="q-live"> Live</label>
        </div>
        <div class="toolbar more-filters" id="q-more" hidden>
            <div class="field"><label for="q-from">From</label><input class="input" id="q-from" type="datetime-local"></div>
            <div class="field"><label for="q-to">To</label><input class="input" id="q-to" type="datetime-local"></div>
            <div class="field"><label for="q-type">Type</label><select class="input" id="q-type"><option value="">Any</option>${options(TYPES.map(t => [t, t]))}</select></div>
            <div class="field"><label for="q-rcode">Answer code</label><select class="input" id="q-rcode"><option value="">Any</option>${options(RCODES)}</select></div>
            <div class="field"><label for="q-protocol">Protocol</label><select class="input" id="q-protocol"><option value="">Any</option>${options(PROTOCOLS)}</select></div>
            <button class="btn quiet" type="button" id="q-clear">Clear all filters</button>
        </div>
        <section class="panel query-log">
            <div class="log-head"><span id="q-status" role="status"></span></div>
            <table class="table">
                <thead><tr><th class="col-time">Time</th><th>Device</th><th>Domain</th><th class="col-type">Type</th><th>Result</th></tr></thead>
                <tbody id="q-rows"><tr><td colspan="5"><div class="empty">Loading…</div></td></tr></tbody>
            </table>
            <div class="log-foot" id="q-foot"></div>
        </section>`;

    const set = (name, value) => navigate(urlFor({ ...filtersOf(), [name]: value }), { replace: true });

    const domain = v.root.querySelector("#q-domain");
    let typing = null;
    domain.addEventListener("input", () => {
        clearTimeout(typing);
        typing = setTimeout(() => set("domain", domain.value.trim().toLowerCase()), FILTER_DELAY_MS);
    });
    v.root.querySelector("#q-device").addEventListener("change", event => set("device", event.target.value));
    for (const name of ["type", "rcode", "protocol"]) {
        v.root.querySelector("#q-" + name).addEventListener("change", event => set(name, event.target.value));
    }
    for (const name of ["from", "to"]) {
        v.root.querySelector("#q-" + name).addEventListener("change", event => {
            const at = event.target.value ? new Date(event.target.value) : null;
            set(name, at && !Number.isNaN(at.getTime()) ? at.toISOString() : "");
        });
    }
    v.root.querySelector("#q-chips").addEventListener("click", event => {
        const chip = event.target.closest("button[data-result]");
        if (chip) set("result", chip.dataset.result);
    });
    const more = v.root.querySelector("#q-more");
    const moreToggle = v.root.querySelector("#q-more-toggle");
    moreToggle.addEventListener("click", () => {
        more.hidden = !more.hidden;
        moreToggle.setAttribute("aria-expanded", String(!more.hidden));
    });
    v.root.querySelector("#q-clear").addEventListener("click", () => navigate(urlFor({}), { replace: true }));
    v.root.querySelector("#q-live").addEventListener("change", event => {
        navigate(urlFor(filtersOf(), { live: event.target.checked ? "" : "off" }), { replace: true });
    });

    const rows = v.root.querySelector("#q-rows");
    rows.addEventListener("click", event => {
        const opener = event.target.closest("[data-open]");
        if (opener) {
            const id = opener.dataset.open;
            navigate(urlFor(filtersOf(), { open: param("open") === id ? "" : id }), { replace: true });
            return;
        }
        const rule = event.target.closest("[data-rule]");
        if (rule) addRule(v, rule);
    });
    v.root.querySelector("#q-foot").addEventListener("click", event => {
        if (event.target.closest("#q-load-more")) loadMore(v);
    });
}

async function loadDevices(v) {
    if (!holds(v.me, "devices", "view")) return;
    try {
        v.devices = (await api.get("/devices")).items;
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        return;
    }
    if (view !== v) return;
    const select = v.root.querySelector("#q-device");
    const label = device => device.name || device.mac || device.addresses[0] || "Unnamed device";
    select.innerHTML = `<option value="">All devices</option>` + v.devices
        .map(device => [label(device), device.id])
        .sort((a, b) => a[0].localeCompare(b[0]))
        .map(([name, id]) => `<option value="${esc(id)}">${esc(name)}</option>`).join("");
    select.value = param("device");
}

/** A UTC time as the value a datetime-local input shows, in the browser's zone. */
function localInput(iso) {
    const at = new Date(iso);
    if (Number.isNaN(at.getTime())) return "";
    const shifted = new Date(at.getTime() - at.getTimezoneOffset() * 60000);
    return shifted.toISOString().slice(0, 16);
}

/** Brings the controls in line with the URL, loads the list when a filter changed, and draws it. */
function show(v) {
    const filters = filtersOf();
    const put = (id, value) => {
        const control = v.root.querySelector(id);
        if (document.activeElement !== control && control.value !== value) control.value = value;
    };
    put("#q-domain", filters.domain ?? "");
    put("#q-device", filters.device ?? "");
    put("#q-type", filters.type ?? "");
    put("#q-rcode", filters.rcode ?? "");
    put("#q-protocol", filters.protocol ?? "");
    put("#q-from", filters.from ? localInput(filters.from) : "");
    put("#q-to", filters.to ? localInput(filters.to) : "");
    if (MORE_FILTERS.some(name => filters[name])) {
        v.root.querySelector("#q-more").hidden = false;
        v.root.querySelector("#q-more-toggle").setAttribute("aria-expanded", "true");
    }

    const live = param("live") !== "off";
    v.root.querySelector("#q-live").checked = live;
    v.root.querySelector(".live-toggle").classList.toggle("off", !live || Boolean(filters.to));
    const query = apiQuery(filters);
    v.root.querySelector("#q-export").href = apiUrl("/queries/export" + (query ? "?" + query : ""));

    if (v.key !== query) {
        v.key = query;
        load(v, filters);
    } else {
        draw(v);
    }
    follow(v, live && !filters.to ? query : null);
}

async function load(v, filters) {
    const gen = ++v.gen;
    const query = apiQuery(filters);
    v.counts = null;
    try {
        const page = await api.get(`/queries?limit=${PAGE_SIZE}${query ? "&" + query : ""}`);
        if (gen !== v.gen) return;
        v.items = page.items;
        v.next = page.nextCursor;
        v.error = null;
    } catch (error) {
        if (gen !== v.gen) return;
        if (!(error instanceof ApiError)) throw error;
        v.items = [];
        v.next = null;
        v.error = error;
    }
    draw(v);

    // The counts read every row in the time range, so they come after the list.
    try {
        const counts = await api.get("/queries/counts" + (query ? "?" + query : ""));
        if (gen !== v.gen) return;
        v.counts = counts;
        drawChips(v);
        drawStatus(v);
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
    }
}

async function loadMore(v) {
    if (v.next === null) return;
    const gen = v.gen;
    const query = v.key;
    try {
        const page = await api.get(`/queries?limit=${PAGE_SIZE}&cursor=${encodeURIComponent(v.next)}${query ? "&" + query : ""}`);
        if (gen !== v.gen) return;
        v.items = v.items.concat(page.items);
        v.next = page.nextCursor;
        draw(v);
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        toast(errorText(error), { level: "error" });
    }
}

function drawChips(v) {
    const result = param("result");
    const counts = v.counts;
    v.root.querySelector("#q-chips").innerHTML = RESULTS.map(([value, label]) => {
        const count = counts === null || counts === undefined ? "" : (value === "" ? counts.total : counts.byResult[value]).toLocaleString();
        return `<button type="button" data-result="${value}" aria-pressed="${result === value}">${value ? `<span class="swatch ${value}"></span>` : ""}${label} <span class="count">${count}</span></button>`;
    }).join("");
}

function drawStatus(v) {
    const status = v.root.querySelector("#q-status");
    if (v.error) {
        status.textContent = "";
        return;
    }
    const shown = v.items.length.toLocaleString();
    const result = param("result");
    const total = v.counts ? (result ? v.counts.byResult[result] : v.counts.total) : null;
    status.textContent = total === null || total === undefined
        ? `Showing ${shown}`
        : `Showing ${shown} of ${Math.max(total, v.items.length).toLocaleString()}`;
}

function draw(v) {
    drawChips(v);
    drawStatus(v);
    const rows = v.root.querySelector("#q-rows");
    const foot = v.root.querySelector("#q-foot");
    const open = param("open");

    if (v.error) {
        rows.innerHTML = `<tr><td colspan="5"><div class="empty"><strong>${v.error.code === "forbidden" ? "No access" : "This didn't load"}</strong>${esc(errorText(v.error))}</div></td></tr>`;
        foot.innerHTML = "";
        return;
    }
    if (v.items.length === 0) {
        const filtered = Object.keys(filtersOf()).length > 0;
        rows.innerHTML = `<tr><td colspan="5"><div class="empty"><strong>${filtered ? "No queries match these filters" : "No queries yet"}</strong>${filtered ? "Clear a filter to see more." : "A query shows here as soon as a device asks one, unless query history is turned off in Settings."}</div></td></tr>`;
        foot.innerHTML = "";
        return;
    }

    rows.innerHTML = v.items.map(query => rowHtml(query, String(query.id) === open, v.fresh.has(query.id))).join("");
    v.fresh.clear();
    foot.innerHTML = v.next === null ? "" : `<button class="btn" type="button" id="q-load-more">Show older queries</button>`;

    const opened = v.items.find(query => String(query.id) === open);
    if (opened) countSeen(v, opened);
}

/** Fills in how often the open query's name was asked for today, the server's day, and by how many devices. */
async function countSeen(v, query) {
    if (!holds(v.me, "dashboard", "view")) return;
    try {
        const seen = await api.get(`/stats/domains/${encodeURIComponent(query.name || ".")}?days=1`);
        const cell = v.root.querySelector(`[data-seen="${query.id}"]`);
        if (cell === null) return;
        const times = `${seen.queries.toLocaleString()} ${seen.queries === 1 ? "time" : "times"} today`;
        const from = `${seen.devices.toLocaleString()} ${seen.devices === 1 ? "device" : "devices"}`;
        cell.textContent = seen.blocked > 0 ? `${times}, from ${from}, blocked ${seen.blocked.toLocaleString()}` : `${times}, from ${from}`;
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        const cell = v.root.querySelector(`[data-seen="${query.id}"]`);
        if (cell !== null) cell.textContent = "Couldn't be counted";
    }
}

/** Adds an allow or block rule for an open query's name, for its device or for everyone. */
async function addRule(v, button) {
    const query = v.items.find(item => String(item.id) === button.dataset.id);
    if (!query) return;
    const action = button.dataset.rule;
    const forDevice = button.dataset.scope === "device" && query.device;
    const scope = forDevice ? { type: "device", id: query.device.id } : { type: "everyone", id: null };
    const whom = forDevice ? deviceLabel(query) : "everyone";
    button.disabled = true;
    try {
        const rule = await api.post("/blocking/rules", { action, kind: "domain", value: query.name, scope, comment: "From the Queries page" });
        undoToast(
            `${action === "allow" ? "Allowed" : "Blocked"} ${query.name} for ${whom}. It applies from the next query.`,
            () => api.delete("/blocking/rules/" + rule.id)
        );
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        toast(error.code === "conflict" ? `That rule is already there for ${whom}.` : errorText(error), { level: "error" });
    } finally {
        button.disabled = false;
    }
}

function stopStream() {
    if (view?.stream) view.stream.close();
    if (view) {
        view.stream = null;
        view.streamKey = null;
    }
}

/**
 * Listens for new queries that pass the filters, or stops when `query` is null. The stream is reopened only when
 * the filters change. A page that is no longer showing closes its stream at the next event.
 */
function follow(v, query) {
    if (query === v.streamKey && (query === null || v.stream !== null)) return;
    if (v.stream) v.stream.close();
    v.stream = null;
    v.streamKey = query;
    if (query === null) return;

    const stream = new EventSource(apiUrl("/events?topics=queries" + (query ? "&" + query : "")));
    v.stream = stream;
    stream.addEventListener("query", event => {
        if (view !== v || !document.body.contains(v.root)) {
            stream.close();
            return;
        }
        let item;
        try {
            item = JSON.parse(event.data);
        } catch {
            return;
        }
        if (v.items.some(existing => existing.id === item.id)) return;
        v.items.unshift(item);
        if (v.items.length > MAX_LIVE_ROWS) v.items.length = MAX_LIVE_ROWS;
        if (v.counts) {
            v.counts.total++;
            if (item.result in v.counts.byResult) v.counts.byResult[item.result]++;
        }
        v.fresh.add(item.id);
        scheduleDraw(v);
    });
    // The server dropped events for this tab, so the list is read again.
    stream.addEventListener("gap", () => {
        if (view === v) load(v, filtersOf());
    });
}

/** Draws at most once a frame, however many queries arrive in it. */
function scheduleDraw(v) {
    if (v.drawing) return;
    v.drawing = true;
    requestAnimationFrame(() => {
        v.drawing = false;
        if (view === v && document.body.contains(v.root)) draw(v);
    });
}

export function queriesCommands() {
    return [
        { group: "Queries", label: "Show blocked queries", kind: "Filter", run: () => navigate(urlFor({ result: "blocked" })) },
        { group: "Queries", label: "Show failed lookups", kind: "Filter", run: () => navigate(urlFor({ rcode: "serverFailure" })) },
    ];
}
