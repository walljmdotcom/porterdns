// The Look up page. The query holds the question (`name`, `type`, `class`, `server`, `protocol`, `dnssec`, `ecs`),
// which is asked again on load so a lookup can be bookmarked, and the cache browser's place: `cache`, the name it
// shows ("." for the root, absent to follow the name looked up), and `cursor`, the page of names below it.

import { api, ApiError, errorText } from "./api.js";
import { confirmDialog, esc, setError } from "./dom.js";
import { currentLocation, navigate, param } from "./router.js";
import { toast } from "./toast.js";

const ROOT = "/console/lookup";
const TYPES = ["A", "AAAA", "CNAME", "MX", "TXT", "NS", "SOA", "PTR", "SRV", "CAA", "HTTPS", "SVCB", "DS", "DNSKEY", "ANY"];
const CLASSES = ["IN", "CH", "HS", "ANY"];
const PROTOCOLS = [["udp", "UDP"], ["tcp", "TCP"], ["tls", "TLS"], ["https", "HTTPS"], ["quic", "QUIC"]];
const THIS = "this";
const THIS_UNBLOCKED = "thisUnblocked";
const OTHER = "other";
const PRESETS = [
    { value: THIS, label: "This server, as a LAN device" },
    { value: THIS_UNBLOCKED, label: "This server, bypassing blocking" },
    { value: "1.1.1.1", label: "Cloudflare (1.1.1.1)", other: true },
    { value: "9.9.9.9", label: "Quad9 (9.9.9.9)", other: true },
];
const QUESTION = ["name", "type", "class", "server", "protocol", "dnssec", "ecs"];
const FIELD_ERRORS = { name: "lk-name-error", type: "lk-type-error", class: "lk-class-error", server: "lk-server-error", protocol: "lk-protocol-error", dnssec: "lk-dnssec-error", ecs: "lk-ecs-error" };
const CHILD_PAGE = 100;
const DNSSEC_HINT = "Ask for signatures. Porter validates another server's answer; this server validates its own when its DNSSEC setting is on.";
const DNSSEC_OFF_HINT = "Porter can't validate DNSSEC over HTTPS. Pick another protocol to validate.";

const RCODE_TEXT = {
    noError: "No error", nxDomain: "No such name", serverFailure: "Server failure", refused: "Refused",
    formatError: "Format error", notImplemented: "Not implemented",
};

function can(me, section, flag) {
    return me.permissions[section]?.[flag] === true;
}

/** The current URL with some query parameters set, and those given as "" or null removed. */
function urlWith(changes) {
    const search = new URLSearchParams(location.search);
    for (const [key, value] of Object.entries(changes)) {
        if (value === null || value === "") search.delete(key);
        else search.set(key, value);
    }
    const qs = search.toString();
    return ROOT + (qs ? "?" + qs : "");
}

function questionKey() {
    const search = new URLSearchParams(location.search);
    return QUESTION.map(k => k + "=" + (search.get(k) ?? "")).join("&");
}

/** A typed name as the API writes it: lowercase, without the trailing dot. */
function plainName(text) {
    return text.trim().toLowerCase().replace(/\.$/, "");
}

let view = null;

/** Draws the page for the URL. Called on every change of URL while the page is showing. */
export function renderLookup(main, { page, me }) {
    if (view === null || !main.contains(view.root)) {
        main.innerHTML = `
            <div class="lookup-page">
                <div class="page-head"><div><h1 tabindex="-1">${esc(page.title)}</h1><p>${esc(page.blurb)}</p></div></div>
                ${can(me, "dnsClient", "view") ? askHtml(me) : ""}
                ${can(me, "cache", "view") ? cacheHtml(me) : ""}
            </div>`;
        view = {
            main, root: main.querySelector(".lookup-page"), me,
            questionKey: null, cacheKey: null, answerName: null, lookupGen: 0, cacheGen: 0,
        };
        wireAsk(view);
        wireCache(view);
    }

    view.me = me;
    syncForm(view);
    const key = questionKey();
    if (key !== view.questionKey) {
        view.questionKey = key;
        view.answerName = null;
        if (param("name") && view.root.querySelector("#lk-ask") !== null) runLookup(view);
        else clearAnswer(view);
    }

    if (cacheKeyNow(view) !== view.cacheKey) loadCache(view);
}

// The question

function askHtml(me) {
    const others = can(me, "dnsClient", "modify");
    const presets = PRESETS.filter(p => others || !p.other);
    return `
        <form class="panel ask" id="lk-ask" novalidate>
            <div class="ask-row">
                <div class="field ask-name">
                    <label for="lk-name">Name</label>
                    <input class="input" id="lk-name" spellcheck="false" autocomplete="off" placeholder="example.com" aria-describedby="lk-name-error">
                    <p class="err" id="lk-name-error" role="alert"></p>
                </div>
                <div class="field">
                    <label for="lk-type">Type</label>
                    <input class="input" id="lk-type" list="lk-types" spellcheck="false" autocomplete="off" aria-describedby="lk-type-error">
                    <datalist id="lk-types">${TYPES.map(t => `<option value="${t}"></option>`).join("")}</datalist>
                    <p class="err" id="lk-type-error" role="alert"></p>
                </div>
                <div class="field">
                    <label for="lk-server">Ask</label>
                    <select class="input" id="lk-server" aria-describedby="lk-server-error">
                        ${presets.map(p => `<option value="${esc(p.value)}">${esc(p.label)}</option>`).join("")}
                        ${others ? `<option value="${OTHER}">Another server…</option>` : ""}
                    </select>
                </div>
                <div class="field">
                    <label for="lk-protocol">Over</label>
                    <select class="input" id="lk-protocol" aria-describedby="lk-protocol-error">
                        ${PROTOCOLS.map(([value, label]) => `<option value="${value}">${label}</option>`).join("")}
                    </select>
                    <p class="err" id="lk-protocol-error" role="alert"></p>
                </div>
                <button class="btn primary" type="submit">Look up</button>
            </div>
            <div class="field" id="lk-other" hidden>
                <label for="lk-other-server">Other server</label>
                <input class="input" id="lk-other-server" spellcheck="false" autocomplete="off" placeholder="Address, host name, or DoH URL" aria-describedby="lk-server-error lk-other-hint">
                <span class="hint" id="lk-other-hint">An address with an optional port, such as 192.168.1.1 or dns.quad9.net:853, or an https:// URL.</span>
            </div>
            <p class="err" id="lk-server-error" role="alert"></p>
            <details class="more" id="lk-options">
                <summary>Options</summary>
                <div class="kv-grid">
                    <div class="field">
                        <label for="lk-class">Class</label>
                        <select class="input" id="lk-class" aria-describedby="lk-class-error">${CLASSES.map(c => `<option>${c}</option>`).join("")}</select>
                        <p class="err" id="lk-class-error" role="alert"></p>
                    </div>
                    <div class="field">
                        <label for="lk-ecs">Client subnet (EDNS)</label>
                        <input class="input" id="lk-ecs" spellcheck="false" autocomplete="off" placeholder="192.168.1.0/24" aria-describedby="lk-ecs-error">
                        <p class="err" id="lk-ecs-error" role="alert"></p>
                    </div>
                    <div class="field">
                        <label class="check"><input type="checkbox" id="lk-dnssec" aria-describedby="lk-dnssec-error lk-dnssec-hint"><span><b>DNSSEC</b><small id="lk-dnssec-hint">${DNSSEC_HINT}</small></span></label>
                        <p class="err" id="lk-dnssec-error" role="alert"></p>
                    </div>
                </div>
            </details>
        </form>
        <section class="panel answer" id="lk-answer" aria-live="polite"></section>`;
}

function wireAsk(v) {
    const form = v.root.querySelector("#lk-ask");
    if (form === null) return;
    const server = form.querySelector("#lk-server");
    const protocol = form.querySelector("#lk-protocol");
    server.addEventListener("change", () => fitOptions(form));
    protocol.addEventListener("change", () => fitOptions(form));

    form.addEventListener("submit", event => {
        event.preventDefault();
        clearFieldErrors(v);
        if (server.value === OTHER && form.querySelector("#lk-other-server").value.trim() === "") {
            setError(v.root, FIELD_ERRORS.server, "Enter the server to ask.");
            form.querySelector("#lk-other-server").focus();
            return;
        }
        const url = formUrl(form);
        if (url === currentLocation()) runLookup(v);
        else navigate(url);
    });
}

/** The URL that asks the form's question, with the cache browser following the name again. */
function formUrl(form) {
    const value = id => form.querySelector("#" + id).value.trim();
    const serverChoice = form.querySelector("#lk-server").value;
    const server = serverChoice === OTHER ? value("lk-other-server") : serverChoice;
    const dnssec = form.querySelector("#lk-dnssec");
    const search = new URLSearchParams();
    const set = (key, text, fallback) => {
        if (text !== "" && text !== fallback) search.set(key, text);
    };
    search.set("name", value("lk-name"));
    set("type", value("lk-type").toUpperCase(), "A");
    set("class", value("lk-class"), "IN");
    set("server", server, THIS);
    set("protocol", value("lk-protocol"), "udp");
    if (dnssec.checked && !dnssec.disabled) search.set("dnssec", "true");
    set("ecs", value("lk-ecs"), "");
    return ROOT + "?" + search;
}

/** Turns off what the chosen server can't do: this server is asked over UDP or TCP, and DoH isn't validated. */
function fitOptions(form) {
    const serverChoice = form.querySelector("#lk-server").value;
    const self = serverChoice === THIS || serverChoice === THIS_UNBLOCKED;
    const protocol = form.querySelector("#lk-protocol");
    for (const option of protocol.options) option.disabled = self && option.value !== "udp" && option.value !== "tcp";
    if (protocol.selectedOptions[0]?.disabled) protocol.value = "udp";

    form.querySelector("#lk-other").hidden = serverChoice !== OTHER;
    const dnssec = form.querySelector("#lk-dnssec");
    dnssec.disabled = !self && protocol.value === "https";
    form.querySelector("#lk-dnssec-hint").textContent = dnssec.disabled ? DNSSEC_OFF_HINT : DNSSEC_HINT;
}

/** Puts the URL's question in the form, unless the user is typing in that field. */
function syncForm(v) {
    const form = v.root.querySelector("#lk-ask");
    if (form === null) return;
    const put = (id, value) => {
        const input = form.querySelector("#" + id);
        if (document.activeElement !== input) input.value = value;
    };
    put("lk-name", param("name"));
    put("lk-type", (param("type") || "A").toUpperCase());

    const klass = (param("class") || "IN").toUpperCase();
    put("lk-class", CLASSES.includes(klass) ? klass : "IN");

    const server = param("server").trim() || THIS;
    const select = form.querySelector("#lk-server");
    const preset = [...select.options].find(o => o.value === server && o.value !== OTHER);
    const canAskOthers = [...select.options].some(o => o.value === OTHER);
    select.value = preset !== undefined ? server : canAskOthers ? OTHER : THIS;
    put("lk-other-server", preset === undefined ? server : "");

    const protocol = param("protocol") || "udp";
    put("lk-protocol", PROTOCOLS.some(([value]) => value === protocol) ? protocol : "udp");
    form.querySelector("#lk-dnssec").checked = param("dnssec") === "true";
    put("lk-ecs", param("ecs"));
    if (param("class") || param("ecs") || param("dnssec")) form.querySelector("#lk-options").open = true;
    fitOptions(form);
}

function clearAnswer(v) {
    const answer = v.root.querySelector("#lk-answer");
    if (answer === null) return;
    answer.innerHTML = `<div class="empty"><strong>Ask about a name</strong>Pick a server and a record type, then look up a name to see the full answer.</div>`;
    clearFieldErrors(v);
}

function clearFieldErrors(v) {
    for (const id of Object.values(FIELD_ERRORS)) setError(v.root, id, null);
}

async function runLookup(v) {
    const gen = ++v.lookupGen;
    const answer = v.root.querySelector("#lk-answer");
    const search = new URLSearchParams();
    for (const key of QUESTION) if (param(key)) search.set(key, param(key));

    clearFieldErrors(v);
    answer.innerHTML = `<div class="empty">Asking…</div>`;
    answer.setAttribute("aria-busy", "true");

    try {
        const result = await api.get("/lookup?" + search);
        if (gen !== v.lookupGen) return;
        v.answerName = result.name;
        drawAnswer(v, result);
    } catch (error) {
        if (gen !== v.lookupGen) return;
        if (!(error instanceof ApiError)) throw error;
        drawFailure(v, error);
    } finally {
        if (gen === v.lookupGen) answer.removeAttribute("aria-busy");
    }

    if (!param("cache") && v.root.querySelector("#lk-cache") !== null) loadCache(v, { force: true });
}

function drawFailure(v, error) {
    const answer = v.root.querySelector("#lk-answer");
    if (error.code === "validation-failed" && error.errors) {
        for (const [field, messages] of Object.entries(error.errors)) {
            if (field in FIELD_ERRORS) setError(v.root, FIELD_ERRORS[field], messages[0]);
        }
        if (error.errors.class || error.errors.ecs || error.errors.dnssec) v.root.querySelector("#lk-options").open = true;
        answer.innerHTML = `<div class="empty"><strong>Check the question</strong>${esc(Object.values(error.errors).flat()[0] ?? error.title)}</div>`;
        return;
    }

    const heading = error.code === "lookup-failed" ? "No answer" : error.code === "forbidden" ? "No access" : "The lookup didn't run";
    const text = error.code === "forbidden" ? "Asking a server other than this one needs the Modify permission on the DNS client." : errorText(error);
    answer.innerHTML = `<div class="empty"><strong>${esc(heading)}</strong>${esc(text)}</div>`;
}

function serverLabel(server) {
    if (server === THIS) return "this server";
    if (server === THIS_UNBLOCKED) return "this server, bypassing blocking";
    return server;
}

function howText(how) {
    if (how === null) return "Answered";
    const text = {
        blocked: "Blocked", local: "Answered by a zone on this server", cache: "Answered from the cache",
        forwarder: "Resolved through a forwarder", root: "Resolved from the root servers",
    }[how.source] ?? "Answered";
    return how.detail ? `${text}: ${how.detail}` : text;
}

function chipsHtml(result) {
    const chips = [];
    const how = result.how?.source;
    if (how === "blocked") chips.push(`<span class="chip blocked">Blocked</span>`);
    else if (how === "local") chips.push(`<span class="chip">Local</span>`);
    else if (how === "cache") chips.push(`<span class="chip">Cached</span>`);
    const dnssec = { secure: ["good", "DNSSEC secure"], insecure: ["", "Not signed"], bogus: ["blocked", "DNSSEC failed"], indeterminate: ["", "DNSSEC unknown"] }[result.dnssecStatus];
    if (dnssec) chips.push(`<span class="chip ${dnssec[0]}">${dnssec[1]}</span>`);
    return chips.join("");
}

function rcodeText(result) {
    if (result.rcode === "noError" && result.answer.length === 0) return "No records";
    return RCODE_TEXT[result.rcode] ?? result.rcode;
}

function recordsTable(records, caption, empty) {
    return `
        <table class="table compact records">
            <caption class="sr-only">${esc(caption)}</caption>
            <thead><tr><th>Name</th><th class="c-type">Type</th><th class="num c-ttl">TTL</th><th>Data</th></tr></thead>
            <tbody>${records.length
                ? records.map(r => `<tr><td class="data">${esc(r.name || ".")}</td><td>${esc(r.type)}${r.class !== "IN" ? ` <span class="muted">${esc(r.class)}</span>` : ""}</td><td class="num muted">${r.ttl}</td><td class="data">${esc(r.data)}</td></tr>`).join("")
                : `<tr><td colspan="4" class="muted">${esc(empty)}</td></tr>`}</tbody>
        </table>`;
}

function drawAnswer(v, result) {
    const answer = v.root.querySelector("#lk-answer");
    const proto = result.protocol.toUpperCase();
    const showCache = can(v.me, "cache", "view")
        ? `<a class="btn small quiet" href="${esc(urlWith({ cache: result.name || ".", cursor: null }))}">Show in the cache</a>`
        : "";
    const name = encodeURIComponent(result.name || "");
    const seeQueries = can(v.me, "logs", "view") && name
        ? `<a class="btn small quiet" href="/console/queries?domain=${name}">Queries for this name</a>`
        : "";
    const checkLists = can(v.me, "blocking", "view") && name
        ? `<a class="btn small quiet" href="/console/blocking?check=${name}">Check block lists</a>`
        : "";
    answer.innerHTML = `
        <div class="answer-head">
            <span class="rcode">${esc(rcodeText(result))}</span>
            ${chipsHtml(result)}
            <span class="meta">${esc(howText(result.how))}. ${result.elapsedMs} ms from ${esc(serverLabel(result.server))} over ${esc(proto)}.</span>
            <div class="actions">${showCache}${seeQueries}${checkLists}</div>
        </div>
        <div class="section-label">Answer</div>
        ${recordsTable(result.answer, "Answer", `The server answered, but has no ${result.type} records for ${result.name || "the root"}.`)}
        <details class="more raw-more">
            <summary>Authority, additional, and the raw response</summary>
            ${result.authority.length ? `<div class="section-label">Authority</div>${recordsTable(result.authority, "Authority", "")}` : ""}
            ${result.additional.length ? `<div class="section-label">Additional</div>${recordsTable(result.additional, "Additional", "")}` : ""}
            <pre class="raw" tabindex="0" aria-label="Raw response">${esc(result.text)}</pre>
        </details>`;
}

// The cache

function cacheHtml(me) {
    return `
        <section class="panel cache" id="lk-cache" aria-labelledby="lk-cache-title">
            <h2 class="section-title" id="lk-cache-title">Cache<span class="meta" id="lk-cache-total"></span>${can(me, "cache", "delete") ? `<button class="btn small" type="button" id="lk-flush">Flush the whole cache</button>` : ""}</h2>
            <nav class="crumbs" id="lk-crumbs" aria-label="Cache path"></nav>
            <div class="cache-grid">
                <nav class="subs" id="lk-subs" aria-label="Cached names below this one"></nav>
                <div id="lk-cached"></div>
            </div>
        </section>`;
}

function wireCache(v) {
    const cache = v.root.querySelector("#lk-cache");
    if (cache === null) return;
    cache.querySelector("#lk-flush")?.addEventListener("click", () => flushCache());
    cache.addEventListener("click", event => {
        const button = event.target instanceof Element ? event.target.closest("button[data-remove]") : null;
        if (button !== null) removeName(v, button.dataset.remove);
    });
    // Paging below a name replaces the history entry, like a filter.
    cache.addEventListener("click", event => {
        const link = event.target instanceof Element ? event.target.closest("a[data-replace]") : null;
        if (link === null || event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return;
        event.preventDefault();
        navigate(link.getAttribute("href"), { replace: true });
    });
}

/** The name the cache browser shows: the URL's, or the name looked up, or the root. */
function cacheName(v) {
    const chosen = param("cache");
    if (chosen === ".") return "";
    if (chosen) return plainName(chosen);
    return v.answerName ?? plainName(param("name"));
}

function cacheKeyNow(v) {
    return cacheName(v) + "|" + param("cursor");
}

async function loadCache(v, { force = false } = {}) {
    const section = v.root.querySelector("#lk-cache");
    if (section === null) return;
    const key = cacheKeyNow(v);
    if (!force && key === v.cacheKey) return;
    v.cacheKey = key;
    const gen = ++v.cacheGen;
    const name = cacheName(v);
    const search = new URLSearchParams({ name, limit: String(CHILD_PAGE) });
    if (param("cursor")) search.set("cursor", param("cursor"));

    section.setAttribute("aria-busy", "true");
    try {
        const page = await api.get("/cache?" + search);
        if (gen !== v.cacheGen) return;
        drawCache(v, page);
    } catch (error) {
        if (gen !== v.cacheGen) return;
        if (!(error instanceof ApiError)) throw error;
        section.querySelector("#lk-subs").innerHTML = "";
        section.querySelector("#lk-cached").innerHTML = `<div class="empty"><strong>The cache didn't load</strong>${esc(errorText(error))}</div>`;
    } finally {
        if (gen === v.cacheGen) section.removeAttribute("aria-busy");
    }
}

function cacheUrl(name) {
    return urlWith({ cache: name === "" ? "." : name, cursor: null });
}

function drawCache(v, page) {
    const section = v.root.querySelector("#lk-cache");
    const name = page.name;
    section.querySelector("#lk-cache-total").textContent = `${page.totalEntries.toLocaleString()} ${page.totalEntries === 1 ? "entry" : "entries"}`;

    const labels = name === "" ? [] : name.split(".");
    const crumbs = labels.map((_, i) => labels.slice(i).join(".")).reverse();
    section.querySelector("#lk-crumbs").innerHTML =
        `<a href="${esc(cacheUrl(""))}"${name === "" ? ` aria-current="page"` : ""}>Root</a>`
        + crumbs.map(c => `<span class="sep" aria-hidden="true">/</span><a href="${esc(cacheUrl(c))}"${c === name ? ` aria-current="page"` : ""}>${esc(c.split(".")[0])}</a>`).join("");

    const more = page.nextCursor ? `<a class="more-link" data-replace href="${esc(urlWith({ cursor: page.nextCursor }))}">More names</a>` : "";
    const first = param("cursor") ? `<a class="more-link" data-replace href="${esc(urlWith({ cursor: null }))}">Back to the first names</a>` : "";
    section.querySelector("#lk-subs").innerHTML = page.children.length
        ? first + page.children.map(c => `<a href="${esc(cacheUrl(c.name))}">${esc(name === "" ? c.name : c.name.slice(0, c.name.length - name.length - 1))}<span>${c.recordCount ? `${c.recordCount} ${c.recordCount === 1 ? "record" : "records"}` : "below"}</span></a>`).join("") + more
        : first + `<p class="muted">Nothing cached below ${esc(name || "the root")}.</p>`;

    const shown = name || "the root";
    const remove = can(v.me, "cache", "delete") && name !== "" && (page.records.length > 0 || page.children.length > 0)
        ? `<div class="cache-actions"><button class="btn small" type="button" data-remove="${esc(name)}">Remove ${esc(name)} from the cache</button></div>`
        : "";
    section.querySelector("#lk-cached").innerHTML = `
        <table class="table compact">
            <caption class="sr-only">Cached for ${esc(shown)}</caption>
            <thead><tr><th>Cached for ${esc(shown)}</th><th class="c-type">Type</th><th class="num c-ttl">Expires in</th></tr></thead>
            <tbody>${page.records.length
                ? page.records.map(r => `<tr><td class="data${r.negative ? " muted" : ""}">${r.negative ? esc(negativeText(r.rcode)) : esc(r.data)}</td><td>${esc(r.type)}</td><td class="num muted">${r.stale ? `<span class="chip">Stale</span> ` : ""}${esc(formatSeconds(r.ttlRemaining))}</td></tr>`).join("")
                : `<tr><td colspan="3" class="muted">Nothing is cached at ${esc(shown)} itself.</td></tr>`}</tbody>
        </table>
        ${remove}`;
}

/** What a cached negative answer says, by the answer code it gives back. */
function negativeText(rcode) {
    if (rcode === "noError") return "No records of this type (a cached negative answer)";
    if (rcode === "nxDomain") return "No such name (a cached negative answer)";
    return `${RCODE_TEXT[rcode] ?? rcode} (a cached failure)`;
}

/** A TTL as people read it: "42 s", "5 min", "3 h", "2 d". */
function formatSeconds(seconds) {
    if (seconds < 120) return `${seconds} s`;
    if (seconds < 7200) return `${Math.round(seconds / 60)} min`;
    if (seconds < 172800) return `${Math.round(seconds / 3600)} h`;
    return `${Math.round(seconds / 86400)} d`;
}

async function removeName(v, name) {
    try {
        await api.delete("/cache?name=" + encodeURIComponent(name));
        toast(`Removed ${name} and everything below it from the cache.`);
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        if (error.code !== "not-found") {
            toast(errorText(error), { level: "error" });
            return;
        }
        toast(`Nothing was cached at or below ${name}.`, { level: "warning" });
    }

    const parent = name.includes(".") ? name.slice(name.indexOf(".") + 1) : "";
    const target = cacheUrl(parent);
    if (target === currentLocation()) loadCache(v, { force: true });
    else navigate(target, { replace: true });
}

/** Empties the cache after a confirm, since it can't be undone. Also run from the command palette. */
async function flushCache() {
    let total = null;
    try {
        total = (await api.get("/cache?limit=1")).totalEntries;
    } catch {
        // The count is only for the question.
    }
    const ok = await confirmDialog({
        title: "Flush the whole cache?",
        text: `${total === null ? "Every entry" : `All ${total.toLocaleString()} ${total === 1 ? "entry" : "entries"}`} will be removed. Each name is fetched again the next time a device asks for it.`,
        confirmLabel: "Flush the cache",
    });
    if (!ok) return;

    try {
        const result = await api.post("/cache/flush");
        toast(`Cache flushed, ${result.removed.toLocaleString()} ${result.removed === 1 ? "entry" : "entries"} removed.`);
    } catch (error) {
        toast(errorText(error), { level: "error" });
        return;
    }

    if (view !== null && view.main.contains(view.root)) loadCache(view, { force: true });
}

/** The page's command palette items. */
export function lookupCommands(me) {
    if (!can(me, "cache", "delete")) return [];
    return [{ group: "Actions", label: "Flush the cache", hint: "Look up", kind: "Cache", run: () => flushCache() }];
}
