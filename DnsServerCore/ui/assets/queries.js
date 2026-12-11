// The Queries page. /queries lists the query log, newest first. The URL holds every filter (`domain`,
// `device`, `result`, `type`, `rcode`, `protocol`, `from`, `to`), `open`, the query whose detail is showing, and
// `live=off` when the list isn't following new queries. While it is following and no end time is set, the page
// listens to the stream's queries topic with the same filters and puts each new query on top. Allowing or blocking a
// name from a query's detail needs blocking: modify.
//
// `view=domains` shows the same filtered queries as one row per name, most asked first, which doesn't follow new
// queries. A name links to the list filtered to it, as a new history entry so Back returns to the names.
//
// Keys, outside a text field: J and K move focus down and up the rows, Enter opens or closes the selected row's
// detail, A allows a blocked row's name for its device (or everyone, without one), B blocks any other row's name for
// everyone, F goes to the domain filter, and Escape closes the open row or leaves the domain filter. Among names,
// Enter goes to the selected name's queries, and A and B do nothing. The selected row isn't in the URL, since it is
// where focus is, not a place to come back to; it starts at the open row.

import { api, ApiError, apiUrl, errorText } from "./api.js";
import { esc } from "./dom.js";
import { navigate, onNavigate, param } from "./router.js";
import { toast, undoToast } from "./toast.js";

const ROOT = "/queries";
const PAGE_SIZE = 100;

/** The `view` that lists one row per name. */
const DOMAINS = "domains";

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

/** The page's URL for a set of filters, keeping the view and whether the list is live unless `extra` sets them. */
function urlFor(filters, extra = {}) {
    const search = new URLSearchParams();
    for (const name of FILTERS) if (filters[name]) search.set(name, filters[name]);
    const shown = "view" in extra ? extra.view : param("view");
    if (shown) search.set("view", shown);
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

function rowHtml(query, open, fresh, selected) {
    const device = query.device
        ? `<a class="client-name" href="/clients/${encodeURIComponent(query.device.id)}">${esc(deviceLabel(query))}</a>`
        : esc(deviceLabel(query));
    return `
        <tr class="q${fresh ? " fresh" : ""}${selected ? " selected" : ""}" data-id="${query.id}">
            <td class="time col-time">${esc(clock(query.at))}</td>
            <td class="cut">${device}</td>
            <td class="cut"><button class="link-button mono" type="button" data-open="${query.id}" aria-expanded="${open}">${esc(query.name || ".")}</button></td>
            <td class="col-type">${esc(query.type)}</td>
            <td><div class="result">${resultHtml(query)}</div></td>
        </tr>${open ? whyHtml(query) : ""}`;
}

/** A name's counts by result, as a swatch and a number for each result it had. */
function mixHtml(byResult) {
    return Object.keys(RESULT_NAMES)
        .filter(result => byResult[result] > 0)
        .map(result => {
            const count = byResult[result].toLocaleString();
            const said = RESULT_NAMES[result].toLowerCase();
            return `<span class="mix" title="${esc(`${count} ${said}`)}"><span class="swatch ${result}" aria-hidden="true"></span>${count}<span class="sr-only"> ${esc(said)}</span></span>`;
        })
        .join("");
}

/** The list's URL for one name, with the other filters as they are. */
function nameUrl(name) {
    return urlFor({ ...filtersOf(), domain: name }, { view: "" });
}

function domainRowHtml(domain, selected) {
    return `
        <tr class="q${selected ? " selected" : ""}" data-name="${esc(domain.name)}">
            <td class="cut"><a class="link-button mono" href="${esc(nameUrl(domain.name))}" data-domain="${esc(domain.name)}">${esc(domain.name || ".")}</a></td>
            <td class="col-num">${domain.queries.toLocaleString()}</td>
            <td class="col-num col-devices">${domain.devices.toLocaleString()}</td>
            <td class="time col-time">${esc(clock(domain.lastAt))}</td>
            <td><div class="result">${mixHtml(domain.byResult)}</div></td>
            <td class="cut blocked-by">${esc(blockedBy(domain.blocked))}</td>
        </tr>`;
}

/**
 * The rules a query's detail offers to add: allowing a blocked name, or blocking any other, for its device and for
 * everyone. `key` is the letter that adds the rule from the row. None without blocking: modify.
 */
function ruleActions(query, me) {
    if (!holds(me, "blocking", "modify")) return [];
    const action = query.result === "blocked" ? "allow" : "block";
    const verb = action === "allow" ? "Allow" : "Block";
    const rules = [];
    if (query.device) rules.push({ action, scope: "device", label: `${verb} for ${deviceLabel(query)}` });
    rules.push({ action, scope: "everyone", label: `${verb} for everyone` });
    // As in the mockup, A allows for the device when there is one, and B blocks for everyone.
    if (action === "allow") Object.assign(rules[0], { primary: true, key: "A" });
    else rules[rules.length - 1].key = "B";
    return rules;
}

/** The detail under an open row: why the query ended as it did, what can be done about it, and its facts. */
function whyHtml(query) {
    const me = view.me;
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
    } else {
        title = query.result === "dropped" ? "Why it got no answer" : "How it was answered";
        const via = !query.via ? ""
            : query.via.source === "root" ? " from the root servers"
            : ` through ${esc(query.via.forwarder ?? "")}`;
        text = query.result === "dropped" ? "Porter sent no answer, so the device timed out or asked again. Porter drops a query it can't take on, such as one that arrives while the resolver is too busy, or a packet that was an answer rather than a question."
            : query.result === "cached" ? `Answered from the cache${via ? `, which was filled${via}` : ""}.`
            : query.result === "local" ? `Answered by your ${query.zone ? `<a href="/zones/${encodeURIComponent(query.zone)}">${esc(query.zone)}</a> zone` : "own zones"}.`
            : `Resolved${via} in ${esc(duration(query.durationMs))}. Nothing blocked it.`;
    }

    const answer = query.answer.length === 0
        ? (query.result === "dropped" ? "None sent" : "No records")
        : query.answer.map(record => `${esc(record.type)} ${esc(record.data)}`).join("<br>");
    const buttons = ruleActions(query, me).map(rule => `
        <button class="btn small${rule.primary ? " primary" : ""}" type="button" data-rule="${rule.action}" data-scope="${rule.scope}"
            data-id="${query.id}"${rule.key ? ` aria-keyshortcuts="${rule.key}"` : ""}>${esc(rule.label)}</button>`).join("");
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
        // `mode` is the view `items` were loaded for, "" or DOMAINS: queries by id, or names.
        view = {
            root: main.querySelector(".queries-page"), me, gen: 0, key: null, mode: null, items: [], next: null,
            devices: [], fresh: new Set(), stream: null, streamKey: null, selected: param("open"), selectedName: null,
        };
        skeleton(view, page);
        loadDevices(view);
        listenForKeys(view);
    }
    view.me = me;
    show(view);
}

function skeleton(v, page) {
    const options = list => list.map(([value, label]) => `<option value="${esc(value)}">${esc(label)}</option>`).join("");
    v.root.innerHTML = `
        <div class="page-head"><div><h1 tabindex="-1">${esc(page.title)}</h1><p>${esc(page.blurb)}</p></div>
            <div class="actions">
                <div class="seg" role="group" aria-label="Show" id="q-view">
                    <button type="button" data-view="" aria-pressed="true">List</button><button type="button" data-view="${DOMAINS}" aria-pressed="false">By domain</button>
                </div>
                <a class="btn" id="q-export" download href="#">Export CSV</a></div></div>
        <div class="toolbar query-filters">
            <label class="sr-only" for="q-domain">Filter by domain</label>
            <input class="input" type="search" id="q-domain" placeholder="Filter by domain, like doubleclick.net" autocomplete="off" spellcheck="false" aria-keyshortcuts="F">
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
            <div class="log-head"><span id="q-status" role="status"></span><span class="keys-slot" id="q-keys"></span></div>
            <table class="table">
                <thead id="q-head"></thead>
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
    // Escape leaves the filter as typed, rather than clearing it as a search field does, so J and K work again.
    domain.addEventListener("keydown", event => {
        if (event.key !== "Escape") return;
        event.preventDefault();
        domain.blur();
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
    v.root.querySelector("#q-view").addEventListener("click", event => {
        const button = event.target.closest("button[data-view]");
        if (button) navigate(urlFor(filtersOf(), { view: button.dataset.view }), { replace: true });
    });
    v.root.querySelector("#q-clear").addEventListener("click", () => navigate(urlFor({}), { replace: true }));
    v.root.querySelector("#q-live").addEventListener("change", event => {
        navigate(urlFor(filtersOf(), { live: event.target.checked ? "" : "off" }), { replace: true });
    });

    const rows = v.root.querySelector("#q-rows");
    rows.addEventListener("click", event => {
        const opener = event.target.closest("[data-open]");
        if (opener) {
            v.selected = opener.dataset.open;
            toggleOpen(v.selected);
            return;
        }
        const button = event.target.closest("[data-rule]");
        const query = button && v.items.find(item => String(item.id) === button.dataset.id);
        if (query) addRule(v, query, button.dataset.rule, button.dataset.scope, button);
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

    const mode = modeOf();
    for (const button of v.root.querySelectorAll("#q-view button")) {
        button.setAttribute("aria-pressed", String(button.dataset.view === mode));
    }
    const live = param("live") !== "off";
    v.root.querySelector("#q-live").checked = live;
    v.root.querySelector(".live-toggle").classList.toggle("off", !live || Boolean(filters.to));
    v.root.querySelector(".live-toggle").hidden = mode === DOMAINS;
    const query = apiQuery(filters);
    v.root.querySelector("#q-export").href = apiUrl(listPath(mode) + "/export" + (query ? "?" + query : ""));

    const key = mode + "?" + query;
    if (v.key !== key) {
        v.key = key;
        load(v, mode, filters);
    } else {
        draw(v);
    }
    follow(v, mode === "" && live && !filters.to ? query : null);
}

/** The view the URL asks for: "" for the list of queries, or DOMAINS. */
function modeOf() {
    return param("view") === DOMAINS ? DOMAINS : "";
}

/** The API path that lists a view's rows. */
function listPath(mode) {
    return mode === DOMAINS ? "/queries/domains" : "/queries";
}

async function load(v, mode, filters) {
    const gen = ++v.gen;
    const query = apiQuery(filters);
    v.counts = null;
    try {
        const page = await api.get(`${listPath(mode)}?limit=${PAGE_SIZE}${query ? "&" + query : ""}`);
        if (gen !== v.gen) return;
        v.mode = mode;
        v.items = page.items;
        v.next = page.nextCursor;
        v.error = null;
    } catch (error) {
        if (gen !== v.gen) return;
        if (!(error instanceof ApiError)) throw error;
        v.mode = mode;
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
    const query = apiQuery(filtersOf());
    try {
        const page = await api.get(`${listPath(v.mode)}?limit=${PAGE_SIZE}&cursor=${encodeURIComponent(v.next)}${query ? "&" + query : ""}`);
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
    if (v.mode === DOMAINS) {
        // The counts are of queries, so they don't say how many names there are.
        status.textContent = `Showing ${shown} ${v.items.length === 1 ? "name" : "names"}`;
        return;
    }
    const result = param("result");
    const total = v.counts ? (result ? v.counts.byResult[result] : v.counts.total) : null;
    status.textContent = total === null || total === undefined
        ? `Showing ${shown}`
        : `Showing ${shown} of ${Math.max(total, v.items.length).toLocaleString()}`;
}

const HEADS = {
    "": `<tr><th class="col-time">Time</th><th>Device</th><th>Domain</th><th class="col-type">Type</th><th>Result</th></tr>`,
    [DOMAINS]: `<tr><th>Domain</th><th class="col-num">Queries</th><th class="col-num col-devices">Devices</th><th class="col-time">Last seen</th><th>Results</th><th>Blocked by</th></tr>`,
};

function draw(v) {
    drawChips(v);
    drawStatus(v);
    const rows = v.root.querySelector("#q-rows");
    const foot = v.root.querySelector("#q-foot");
    const open = param("open");
    const names = v.mode === DOMAINS;
    const columns = names ? 6 : 5;

    const head = v.root.querySelector("#q-head");
    if (v.mode !== null && head.dataset.mode !== v.mode) {
        head.dataset.mode = v.mode;
        head.innerHTML = HEADS[v.mode];
        v.root.querySelector("#q-keys").innerHTML = keysHtml(v.me, v.mode);
        v.root.querySelector(".query-log").classList.toggle("by-name", names);
    }

    if (v.error) {
        rows.innerHTML = `<tr><td colspan="${columns}"><div class="empty"><strong>${v.error.code === "forbidden" ? "No access" : "This didn't load"}</strong>${esc(errorText(v.error))}</div></td></tr>`;
        foot.innerHTML = "";
        return;
    }
    if (v.items.length === 0) {
        const filtered = Object.keys(filtersOf()).length > 0;
        rows.innerHTML = `<tr><td colspan="${columns}"><div class="empty"><strong>${filtered ? "No queries match these filters" : "No queries yet"}</strong>${filtered ? "Clear a filter to see more." : "A query shows here as soon as a device asks one, unless query history is turned off in Settings."}</div></td></tr>`;
        foot.innerHTML = "";
        return;
    }

    // Redrawing replaces the rows, so focus in them goes back to the selected row rather than to the page.
    const focused = rows.contains(document.activeElement);
    if (names) {
        rows.innerHTML = v.items.map(domain => domainRowHtml(domain, domain.name === v.selectedName)).join("");
        if (focused && v.selectedName !== null) rows.querySelector(`[data-domain="${CSS.escape(v.selectedName)}"]`)?.focus({ preventScroll: true });
        foot.innerHTML = v.next === null ? "" : `<button class="btn" type="button" id="q-load-more">Show more names</button>`;
        return;
    }
    rows.innerHTML = v.items.map(query => {
        const id = String(query.id);
        return rowHtml(query, id === open, v.fresh.has(query.id), id === v.selected);
    }).join("");
    v.fresh.clear();
    if (focused) rows.querySelector(`[data-open="${CSS.escape(v.selected)}"]`)?.focus({ preventScroll: true });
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

/**
 * Adds an allow or block rule for a query's name, for its device or for everyone. `button`, when the detail's button
 * asked, is disabled until the server answers.
 */
async function addRule(v, query, action, scopeName, button = null) {
    const forDevice = scopeName === "device" && query.device;
    const scope = forDevice ? { type: "device", id: query.device.id } : { type: "everyone", id: null };
    const whom = forDevice ? deviceLabel(query) : "everyone";
    if (button) button.disabled = true;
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
        if (button) button.disabled = false;
    }
}

/** The key hints over the list, as the mockup shows them, with a sentence for screen readers in their place. */
function keysHtml(me, mode) {
    if (mode === DOMAINS) {
        const shown = [["<kbd>J</kbd> <kbd>K</kbd>", "move"], ["<kbd>↵</kbd>", "queries"], ["<kbd>F</kbd>", "filter"]]
            .map(([keys, what]) => `<span>${keys} ${what}</span>`).join("");
        const said = "Keys: J and K move between names, Enter lists the name's queries, and F goes to the domain filter.";
        return `<span class="keys" aria-hidden="true">${shown}</span><span class="sr-only">${said}</span>`;
    }
    const canRule = holds(me, "blocking", "modify");
    const hints = [["<kbd>J</kbd> <kbd>K</kbd>", "move"], ["<kbd>↵</kbd>", "why"]]
        .concat(canRule ? [["<kbd>A</kbd>", "allow"], ["<kbd>B</kbd>", "block"]] : [], [["<kbd>F</kbd>", "filter"]]);
    const said = "Keys: J and K move between rows, Enter opens or closes one"
        + (canRule ? ", A allows its name, B blocks it" : "") + ", and F goes to the domain filter.";
    const shown = hints.map(([keys, what]) => `<span>${keys} ${what}</span>`).join("");
    return `<span class="keys" aria-hidden="true">${shown}</span><span class="sr-only">${said}</span>`;
}

function toggleOpen(id) {
    navigate(urlFor(filtersOf(), { open: param("open") === id ? "" : id }), { replace: true });
}

/** Listens for the page's keys until the page is left. */
function listenForKeys(v) {
    const listening = new AbortController();
    document.addEventListener("keydown", event => onKey(v, event), { signal: listening.signal });
    // The shell draws the next page before this runs, since its handler was added first.
    const stop = onNavigate(() => {
        if (document.body.contains(v.root)) return;
        listening.abort();
        stop();
    });
}

const PAGE_KEYS = new Set(["j", "k", "Enter", "a", "b", "f", "Escape"]);

function onKey(v, event) {
    const key = event.key;
    if (!PAGE_KEYS.has(key) || event.defaultPrevented) return;
    if (event.shiftKey || event.ctrlKey || event.altKey || event.metaKey) return;
    if (document.querySelector("dialog[open]")) return;
    // The keys belong to the page: not to a field being typed in, nor to the rail, a menu, or a toast.
    const target = event.target;
    if (!(target instanceof HTMLElement)) return;
    if (target !== document.body && target !== v.root.parentElement && !v.root.contains(target)) return;
    if (target.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(target.tagName)) return;
    if (event.repeat && key !== "j" && key !== "k") return;
    if (v.mode === DOMAINS) {
        if (!onNameKey(v, key, target)) return;
        event.preventDefault();
        return;
    }

    const index = v.items.findIndex(item => String(item.id) === v.selected);
    const query = index < 0 ? null : v.items[index];
    if (key === "j" || key === "k") {
        if (v.items.length === 0 || v.error) return;
        const next = index < 0 ? 0 : Math.max(0, Math.min(v.items.length - 1, index + (key === "j" ? 1 : -1)));
        select(v, String(v.items[next].id));
    } else if (key === "Enter") {
        // Enter on a button or link is that control's own.
        if (query === null || target.closest("button, a[href], summary")) return;
        toggleOpen(v.selected);
    } else if (key === "a" || key === "b") {
        const rule = query && ruleActions(query, v.me).find(r => r.key === key.toUpperCase());
        if (!rule) return;
        const button = v.root.querySelector(`[data-rule][data-id="${query.id}"][aria-keyshortcuts="${rule.key}"]`);
        addRule(v, query, rule.action, rule.scope, button);
    } else if (key === "f") {
        v.root.querySelector("#q-domain").focus();
    } else if (param("open")) {
        toggleOpen(param("open"));
    } else {
        return;
    }
    event.preventDefault();
}

/** Handles a page key among names, saying whether it was the page's. */
function onNameKey(v, key, target) {
    const index = v.items.findIndex(item => item.name === v.selectedName);
    if (key === "j" || key === "k") {
        if (v.items.length === 0 || v.error) return false;
        const next = index < 0 ? 0 : Math.max(0, Math.min(v.items.length - 1, index + (key === "j" ? 1 : -1)));
        selectName(v, v.items[next].name);
    } else if (key === "Enter") {
        // Enter on a button or link is that control's own, so the selected name's own link follows itself.
        if (index < 0 || target.closest("button, a[href], summary")) return false;
        navigate(nameUrl(v.selectedName));
    } else if (key === "f") {
        v.root.querySelector("#q-domain").focus();
    } else {
        return false;
    }
    return true;
}

/** Moves the selection to a name's row, with focus on its link, and scrolls it into view. */
function selectName(v, name) {
    v.selectedName = name;
    for (const row of v.root.querySelectorAll("#q-rows tr.q")) row.classList.toggle("selected", row.dataset.name === name);
    const link = v.root.querySelector(`#q-rows [data-domain="${CSS.escape(name)}"]`);
    if (link === null) return;
    link.focus({ preventScroll: true });
    link.closest("tr").scrollIntoView({ block: "nearest" });
}

/** Moves the selection to a row, with focus on its domain, and scrolls it into view. */
function select(v, id) {
    v.selected = id;
    for (const row of v.root.querySelectorAll("#q-rows tr.q")) row.classList.toggle("selected", row.dataset.id === id);
    const opener = v.root.querySelector(`#q-rows [data-open="${CSS.escape(id)}"]`);
    if (opener === null) return;
    opener.focus({ preventScroll: true });
    opener.closest("tr").scrollIntoView({ block: "nearest" });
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
        if (view === v) load(v, modeOf(), filtersOf());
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
