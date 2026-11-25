// The System page. The path picks the tab: /system/access (also reached as /tokens and /sessions), /log, and
// /about. On the log tab the query holds the rest, after the day in the path: the text filter (`q`) and the page of
// older lines (`cursor`).

import { api, ApiError, apiUrl, errorText } from "./api.js";
import { confirmDialog, esc, formatAgo, setError, sheet, showModal, wireCopy } from "./dom.js";
import { LOGIN, currentLocation, navigate, param, parseRoute, withParam } from "./router.js";
import { closeSheet, closeSheetOffPage } from "./sheets.js";
import { toast } from "./toast.js";
import { SECTIONS, sectionLabel } from "./users.js";

const ROOT = "/system";
const SHEET_ID = "system-sheet";
const LOG_PAGE = 200;
const FLAGS = ["view", "modify", "delete"];

closeSheetOffPage(SHEET_ID, "system");

const TABS = [
    { id: "access", label: "Access", can: () => true },
    { id: "log", label: "Server log", can: me => me.permissions.logs?.view === true },
    { id: "about", label: "About", can: () => true },
];

// Paths that open a tab at one of its sections; the shell's account menu links to these.
const ALIASES = { tokens: ["access", "tokens"], sessions: ["access", "sessions"] };

function can(me, section, flag) {
    return me.permissions[section]?.[flag] === true;
}

function tabUrl(id, rest = "", query = {}) {
    const search = new URLSearchParams();
    for (const [key, value] of Object.entries(query)) if (value) search.set(key, value);
    const qs = search.toString();
    return `${ROOT}/${id}${rest ? "/" + encodeURIComponent(rest) : ""}${qs ? "?" + qs : ""}`;
}

function fail(error) {
    toast(errorText(error), { level: "error" });
}

let view = null;

/** Draws the page for the URL. Called on every change of URL while the page is showing. */
export function renderSystem(main, { page, route, me }) {
    const tabs = TABS.filter(t => t.can(me));
    if (view === null || !main.contains(view.root)) {
        main.innerHTML = `
            <div class="system-page">
                <div class="page-head"><div><h1 tabindex="-1">${esc(page.title)}</h1><p>${esc(page.blurb)}</p></div></div>
                <nav class="tabs" aria-label="System">${tabs.map(t => `<a href="${tabUrl(t.id)}" data-tab="${t.id}">${esc(t.label)}</a>`).join("")}</nav>
                <div id="system-body"></div>
            </div>`;
        view = { main, root: main.querySelector(".system-page"), me, tab: null, data: null, gen: 0 };
        // Switching tabs replaces the history entry, like a filter.
        view.root.querySelector(".tabs").addEventListener("click", event => {
            const link = event.target instanceof Element ? event.target.closest("a[data-tab]") : null;
            if (link === null || event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return;
            event.preventDefault();
            navigate(link.getAttribute("href"), { replace: true });
        });
    }

    view.me = me;
    const first = route.rest[0] ?? "";
    const [tabId, anchor] = first === "" ? [tabs[0].id, null] : (ALIASES[first] ?? [first, null]);
    const tab = tabs.find(t => t.id === tabId);
    const extra = tabId === "log" ? route.rest.length > 2 : route.rest.length > 1;

    for (const link of view.root.querySelectorAll(".tabs a")) {
        if (tab !== undefined && link.dataset.tab === tab.id) link.setAttribute("aria-current", "true");
        else link.removeAttribute("aria-current");
    }

    const body = view.root.querySelector("#system-body");
    if (tab === undefined || extra) {
        view.tab = null;
        closeSheet(SHEET_ID);
        const hidden = TABS.some(t => t.id === tabId);
        body.innerHTML = `<div class="panel"><div class="empty"><strong>${hidden ? "No access" : "Nothing is here"}</strong>${hidden ? "Your account doesn't have access to this tab." : "There's no tab at this address."}<br><a class="btn" href="${ROOT}">Go to System</a></div></div>`;
        return;
    }

    if (view.tab !== tab.id) {
        view.tab = tab.id;
        view.data = null;
        closeSheet(SHEET_ID);
        body.innerHTML = VIEWS[tab.id].skeleton(view);
        VIEWS[tab.id].wire(view, body);
    }

    show(view, route, anchor);
}

/** Loads the tab's data again and redraws it. */
function refresh() {
    if (view === null || !view.main.contains(view.root) || view.tab === null) return;
    view.data = null;
    show(view, parseRoute(location.pathname) ?? { page: "system", rest: [] }, null);
}

async function show(v, route, anchor) {
    const gen = ++v.gen;
    const tab = VIEWS[v.tab];
    try {
        if (v.data === null) {
            const data = await tab.load(v);
            if (gen !== v.gen) return;
            v.data = data;
        }
        await tab.draw(v, route, gen);
        if (gen !== v.gen) return;
        if (anchor) v.root.querySelector("#" + anchor)?.scrollIntoView();
    } catch (error) {
        if (gen !== v.gen) return;
        if (!(error instanceof ApiError)) throw error;
        const target = v.root.querySelector("#system-content");
        target.innerHTML = `<div class="empty"><strong>${error.code === "forbidden" ? "No access" : "This didn't load"}</strong>${esc(errorText(error))}<br><button class="btn" type="button" id="system-retry">Try again</button></div>`;
        target.querySelector("#system-retry").addEventListener("click", () => refresh());
    }
}

// Access: API tokens and signed-in sessions

const accessView = {
    skeleton: v => `
        <div id="system-content">
            <h2 class="section-title" id="tokens">API tokens<span class="meta">For scripts and Grafana. A token can do only what it was given and what its maker can still do.</span><button class="btn small" type="button" id="new-token">Create token</button></h2>
            <div class="panel table-panel section-gap" id="token-table"><div class="empty">Loading…</div></div>
            <h2 class="section-title" id="sessions">Signed-in sessions<span class="meta">${can(v.me, "administration", "view") ? "Everyone's web UI sessions, and when each token was last used." : "Your web UI sessions, and when your tokens were last used."}</span></h2>
            <div class="panel table-panel section-gap" id="session-table"><div class="empty">Loading…</div></div>
        </div>`,

    wire(v, body) {
        body.querySelector("#new-token").addEventListener("click", () => openTokenSheet(v));
        body.querySelector("#token-table").addEventListener("click", event => {
            const button = event.target instanceof Element ? event.target.closest("button[data-revoke]") : null;
            if (button !== null) revokeToken(v, button.dataset.revoke);
        });
        body.querySelector("#session-table").addEventListener("click", event => {
            const button = event.target instanceof Element ? event.target.closest("button[data-sign-out]") : null;
            if (button !== null) signOutSession(v, button.dataset.signOut);
        });
    },

    async load() {
        const [tokens, sessions] = await Promise.all([api.get("/tokens"), api.get("/sessions")]);
        return { tokens: tokens.items, sessions: sessions.items };
    },

    async draw(v) {
        const me = v.me;
        const everyone = can(me, "administration", "view");
        const adminDelete = can(me, "administration", "delete");
        const own = name => name.toLowerCase() === me.username.toLowerCase();

        const tokens = v.root.querySelector("#token-table");
        if (v.data.tokens.length === 0) {
            tokens.innerHTML = `<div class="empty"><strong>No API tokens</strong>Create one for a script or a metrics scraper.</div>`;
        } else {
            tokens.innerHTML = `
                <table class="table">
                    <thead><tr><th>Name</th>${everyone ? "<th>Made by</th>" : ""}<th>Can do</th><th class="hide-narrow">Created</th><th>Last used</th><th class="hide-narrow">Expires</th><th><span class="sr-only">Actions</span></th></tr></thead>
                    <tbody>${v.data.tokens.map(t => `<tr>
                        <td><b>${esc(t.name)}</b></td>
                        ${everyone ? `<td>${esc(t.createdBy)}${own(t.createdBy) ? ` <span class="chip brass">You</span>` : ""}</td>` : ""}
                        <td>${grantsHtml(t.permissions)}</td>
                        <td class="muted hide-narrow">${esc(formatAgo(t.createdAt))}</td>
                        <td>${t.lastUsedAt ? `${esc(formatAgo(t.lastUsedAt))}${t.lastUsedFrom ? `<div class="client-ip">from ${esc(t.lastUsedFrom)}</div>` : ""}` : `<span class="muted">Never</span>`}</td>
                        <td class="muted hide-narrow">${t.expiresAt ? esc(new Date(t.expiresAt).toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" })) : "Never"}</td>
                        <td><div class="row-actions">${own(t.createdBy) || adminDelete ? `<button class="btn small quiet bad" type="button" data-revoke="${esc(t.id)}">Revoke</button>` : ""}</div></td>
                    </tr>`).join("")}</tbody>
                </table>`;
        }

        const rows = [
            ...v.data.sessions.map(s => ({
                kind: "session", id: s.id, who: s.user, how: s.method === "keycloak" ? "Keycloak" : "Password",
                seen: s.lastSeenAt, from: s.address, agent: s.userAgent, current: s.current,
            })),
            ...v.data.tokens.filter(t => t.lastUsedAt).map(t => ({
                kind: "token", id: t.id, who: t.createdBy, how: `API token “${t.name}”`,
                seen: t.lastUsedAt, from: t.lastUsedFrom, agent: null, current: false,
            })),
        ].sort((a, b) => Date.parse(b.seen) - Date.parse(a.seen));

        const sessions = v.root.querySelector("#session-table");
        sessions.innerHTML = `
            <table class="table">
                <thead><tr><th>Who</th><th>How</th><th>Last seen</th><th class="hide-narrow">From</th><th class="hide-narrow">Browser</th><th><span class="sr-only">Actions</span></th></tr></thead>
                <tbody>${rows.map(r => `<tr${r.current ? ` class="current"` : ""}>
                    <td><b>${esc(r.who)}</b>${r.current ? ` <span class="chip good">This browser</span>` : ""}</td>
                    <td>${esc(r.how)}</td>
                    <td>${r.current ? "Now" : esc(formatAgo(r.seen))}</td>
                    <td class="muted hide-narrow">${esc(r.from ?? "")}</td>
                    <td class="muted hide-narrow"${r.agent ? ` title="${esc(r.agent)}"` : ""}>${esc(browserName(r.agent))}</td>
                    <td><div class="row-actions">${r.kind === "session" && (own(r.who) || adminDelete) ? `<button class="btn small quiet bad" type="button" data-sign-out="${esc(r.id)}">Sign out</button>` : ""}</div></td>
                </tr>`).join("")}</tbody>
            </table>`;
    },
};

/** A token's flags as a short list: "Dashboard: view · Zones: view, modify", or "Nothing" when it has none. */
function grantsHtml(permissions) {
    const parts = Object.entries(permissions)
        .map(([section, flags]) => [section, FLAGS.filter(f => flags[f])])
        .filter(([, flags]) => flags.length > 0)
        .map(([section, flags]) => `${esc(sectionLabel(section))}: ${flags.join(", ")}`);
    return parts.length ? parts.join(`<span class="muted"> · </span>`) : `<span class="muted">Nothing</span>`;
}

/** "Firefox on Linux" from a user agent, or "" when there's none. */
function browserName(agent) {
    if (!agent) return "";
    const browser = /Edg\//.test(agent) ? "Edge"
        : /Firefox\//.test(agent) ? "Firefox"
            : /(Chrome|Chromium|HeadlessChrome)\//.test(agent) ? "Chrome"
                : /Safari\//.test(agent) ? "Safari"
                    : null;
    const os = /Android/.test(agent) ? "Android"
        : /iPhone|iPad/.test(agent) ? "iOS"
            : /Mac OS X/.test(agent) ? "macOS"
                : /Windows/.test(agent) ? "Windows"
                    : /Linux/.test(agent) ? "Linux"
                        : null;
    if (browser && os) return `${browser} on ${os}`;
    return browser ?? (agent.length > 40 ? agent.slice(0, 40) + "…" : agent);
}

function openTokenSheet(v) {
    closeSheet(SHEET_ID);
    const me = v.me;
    const sections = Object.keys(me.permissions);
    const rows = sections.map(section => `
        <tr>
            <th scope="row"><span class="name">${esc(sectionLabel(section))}</span>${section in SECTIONS ? `<span class="sub">${esc(SECTIONS[section][1])}</span>` : ""}</th>
            ${FLAGS.map(flag => {
                const held = me.permissions[section][flag] === true;
                return `<td class="c"><input type="checkbox" data-section="${esc(section)}" data-flag="${flag}" aria-label="${esc(sectionLabel(section))}: ${flag}${held ? "" : " (you don't hold this)"}" ${held ? "" : "disabled"}></td>`;
            }).join("")}
        </tr>`).join("");

    const dialog = sheet(
        SHEET_ID,
        "Create an API token",
        `
        <div class="field">
            <label for="token-name">Name</label>
            <input class="input" id="token-name" maxlength="255" autocomplete="off" placeholder="What will use it, like grafana-scrape" aria-describedby="token-name-error">
            <p class="err" id="token-name-error"></p>
        </div>
        <div class="field">
            <label for="token-expires">Expires</label>
            <input class="input" id="token-expires" type="date" aria-describedby="token-expires-hint token-expires-error">
            <span class="hint" id="token-expires-hint">At the end of that day. Leave it empty for a token that doesn't expire.</span>
            <p class="err" id="token-expires-error"></p>
        </div>
        <fieldset class="field">
            <legend>What it can do</legend>
            <p class="hint">Never more than you can do yourself, and it loses anything you lose later. A token can't manage users, access, or other tokens.</p>
            <table class="table compact matrix"><thead><tr><th>Section</th><th class="c">View</th><th class="c">Modify</th><th class="c">Delete</th></tr></thead><tbody>${rows}</tbody></table>
            <p class="err" id="token-permissions-error"></p>
        </fieldset>
        <p class="err" id="token-error" role="alert"></p>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn primary" type="submit">Create token</button>`
    );

    const name = dialog.querySelector("#token-name");
    const expires = dialog.querySelector("#token-expires");

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        if (dialog.dataset.done === "true") {
            dialog.close();
            return;
        }
        for (const id of ["token-name-error", "token-expires-error", "token-permissions-error", "token-error"]) setError(dialog, id, null);
        if (name.value.trim() === "") {
            setError(dialog, "token-name-error", "Enter a name.");
            name.focus();
            return;
        }

        const permissions = {};
        for (const box of dialog.querySelectorAll("input[data-section]")) {
            const flags = permissions[box.dataset.section] ?? (permissions[box.dataset.section] = { view: false, modify: false, delete: false });
            flags[box.dataset.flag] = box.checked;
        }
        const expiresAt = expires.value ? new Date(expires.value + "T23:59:59.999").toISOString() : null;

        const submit = dialog.querySelector("button[type=submit]");
        submit.disabled = true;
        try {
            const created = await api.post("/tokens", { name: name.value.trim(), permissions, expiresAt });
            showSecret(dialog, created);
            refresh();
        } catch (error) {
            submit.disabled = false;
            let shown = false;
            if (error instanceof ApiError && error.errors) {
                for (const [field, messages] of Object.entries(error.errors)) {
                    const id = field === "name" ? "token-name-error" : field === "expiresAt" ? "token-expires-error" : field.startsWith("permissions") ? "token-permissions-error" : null;
                    if (id !== null && Array.isArray(messages) && messages.length) {
                        const section = field.startsWith("permissions.") ? sectionLabel(field.slice("permissions.".length)) + ": " : "";
                        setError(dialog, id, section + messages[0]);
                        shown = true;
                    }
                }
            }
            if (!shown) setError(dialog, "token-error", errorText(error));
        }
    });

    showModal(dialog);
    name.focus();
}

/** Turns the create sheet into the one view of the new token's secret. */
function showSecret(dialog, created) {
    dialog.dataset.done = "true";
    dialog.querySelector(".sheet-body").innerHTML = `
        <p><b>${esc(created.name)}</b> is ready. Copy it now: it won't be shown again.</p>
        <div class="field">
            <label for="token-secret">Token</label>
            <div class="copy-row">
                <input class="input secret" id="token-secret" readonly value="${esc(created.token)}">
                <button class="btn" type="button" id="token-copy">Copy</button>
            </div>
            <span class="hint">Send it as <code>Authorization: Bearer</code> followed by the token.</span>
        </div>`;
    const footer = dialog.querySelector("footer");
    footer.innerHTML = `<button class="btn primary" type="submit">Done</button>`;
    const input = dialog.querySelector("#token-secret");
    wireCopy(dialog.querySelector("#token-copy"), input);
    input.focus();
    input.select();
}

async function revokeToken(v, id) {
    const token = v.data.tokens.find(t => t.id === id);
    if (token === undefined) return;
    const confirmed = await confirmDialog({
        title: `Revoke ${token.name}?`,
        text: "Anything using it stops working on its next request. A revoked token can't be brought back; make a new one instead.",
        confirmLabel: "Revoke",
    });
    if (!confirmed) return;
    try {
        await api.delete(`/tokens/${encodeURIComponent(id)}`);
        toast(`Revoked ${token.name}.`);
    } catch (error) {
        fail(error);
    }
    refresh();
}

async function signOutSession(v, id) {
    const session = v.data.sessions.find(s => s.id === id);
    if (session === undefined) return;
    try {
        await api.delete(`/sessions/${encodeURIComponent(id)}`);
    } catch (error) {
        fail(error);
        refresh();
        return;
    }
    if (session.current) {
        location.replace(LOGIN);
        return;
    }
    toast(`Signed out ${session.user}'s session from ${session.address ?? "an unknown address"}.`);
    refresh();
}

// Server log

const logView = {
    skeleton: v => `
        <div class="panel logs">
            <nav class="log-days" id="log-days" aria-label="Log files"></nav>
            <div class="log-main">
                <div class="log-tools">
                    <label class="sr-only" for="log-filter">Filter the log</label>
                    <input class="input" id="log-filter" type="search" placeholder="Filter lines" autocomplete="off">
                    <span class="muted" id="log-status" aria-live="polite"></span>
                    <span class="log-actions">
                        <a class="btn small quiet" id="log-download" download>Download</a>
                        ${can(v.me, "logs", "delete") ? `<button class="btn small quiet bad" type="button" id="log-delete">Delete</button>` : ""}
                    </span>
                </div>
                <div id="system-content"><pre class="log-body">Loading…</pre></div>
                <div class="log-pager" id="log-pager"></div>
            </div>
        </div>`,

    wire(v, body) {
        const filter = body.querySelector("#log-filter");
        let timer;
        filter.addEventListener("input", () => {
            clearTimeout(timer);
            timer = setTimeout(() => {
                const route = parseRoute(location.pathname);
                const date = route?.rest[1] ?? "";
                navigate(tabUrl("log", date, { q: filter.value.trim() }), { replace: true });
            }, 250);
        });
        body.querySelector("#log-delete")?.addEventListener("click", () => deleteLog(v));
    },

    async load() {
        const [logs, system] = await Promise.all([api.get("/logs"), api.get("/system")]);
        return { files: logs.items, today: system.today };
    },

    async draw(v, route, gen) {
        const files = v.data.files;
        const date = route.rest[1] ?? files[0]?.date ?? null;
        const q = param("q");
        const cursor = param("cursor");

        const filter = v.root.querySelector("#log-filter");
        if (document.activeElement !== filter && filter.value !== q) filter.value = q;

        v.root.querySelector("#log-days").innerHTML = files.length
            ? files.map(f => `<a href="${esc(tabUrl("log", f.date, { q }))}"${f.date === date ? ` aria-current="true"` : ""}>${esc(dayLabel(f.date, v.data.today))}<span>${esc(formatSize(f.sizeBytes))}</span></a>`).join("")
            : `<p class="muted">No files.</p>`;

        const content = v.root.querySelector("#system-content");
        const pager = v.root.querySelector("#log-pager");
        const download = v.root.querySelector("#log-download");
        const remove = v.root.querySelector("#log-delete");
        const status = v.root.querySelector("#log-status");
        v.date = date;

        const known = date !== null && files.some(f => f.date === date);
        download.hidden = !known;
        if (known) download.setAttribute("href", apiUrl(`/logs/${encodeURIComponent(date)}/file`));
        if (remove !== null) remove.hidden = !known;
        pager.innerHTML = "";

        if (date === null) {
            status.textContent = "";
            content.innerHTML = `<div class="empty"><strong>No log files</strong>The server writes one a day while logging to a file is on.</div>`;
            return;
        }
        if (!known) {
            status.textContent = "";
            content.innerHTML = `<div class="empty"><strong>No log for ${esc(date)}</strong>It may have been deleted.<br><a class="btn" href="${tabUrl("log")}">Go to the newest log</a></div>`;
            return;
        }

        const query = new URLSearchParams({ limit: String(LOG_PAGE) });
        if (q) query.set("q", q);
        if (cursor) query.set("cursor", cursor);
        const page = await api.get(`/logs/${encodeURIComponent(date)}?${query}`);
        if (gen !== v.gen) return;

        if (page.items.length === 0) {
            content.innerHTML = `<div class="empty"><strong>${q ? "No lines match" : "This log is empty"}</strong>${q ? `Nothing in ${esc(dayLabel(date, v.data.today))}'s log holds “${esc(q)}”.` : ""}</div>`;
        } else {
            content.innerHTML = `<pre class="log-body" tabindex="0" aria-label="Log lines">${page.items.map(lineHtml).join("\n")}</pre>`;
        }
        status.textContent = `${page.items.length} ${page.items.length === 1 ? "entry" : "entries"}${cursor ? ", older" : page.nextCursor ? ", newest" : ""}`;

        const older = page.nextCursor ? `<a class="btn small" href="${esc(withParam("cursor", page.nextCursor))}">Older lines</a>` : "";
        const newest = cursor ? `<a class="btn small quiet" href="${esc(withParam("cursor", ""))}">Newest lines</a>` : "";
        pager.innerHTML = older + newest;

        // The newest lines are at the bottom, as in a terminal.
        const body = content.querySelector(".log-body");
        if (body !== null && !cursor) body.scrollTop = body.scrollHeight;
    },
};

function lineHtml(entry) {
    const time = entry.at ? new Date(entry.at).toLocaleTimeString(undefined, { hour12: false }) : "";
    return `<span class="t">${esc(time.padEnd(8))}</span> ${esc(entry.text)}`;
}

/** A log file's date, called Today when it is the server's date, `today`. */
function dayLabel(date, today) {
    if (date === today) return "Today";
    const parsed = new Date(date + "T12:00:00");
    if (Number.isNaN(parsed.getTime())) return date;
    return parsed.toLocaleDateString(undefined, { month: "short", day: "numeric", year: date.slice(0, 4) === today.slice(0, 4) ? undefined : "numeric" });
}

function formatSize(bytes) {
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`;
    return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

async function deleteLog(v) {
    const date = v.date;
    if (!date) return;
    const label = dayLabel(date, v.data.today);
    const confirmed = await confirmDialog({
        title: `Delete the log for ${label}?`,
        text: "The file is deleted from the server. Download it first to keep a copy.",
        confirmLabel: "Delete log",
    });
    if (!confirmed) return;
    try {
        await api.delete(`/logs/${encodeURIComponent(date)}`);
        toast(`Deleted the log for ${label}.`);
    } catch (error) {
        fail(error);
    }
    v.data = null;
    const target = tabUrl("log");
    if (currentLocation() === target) refresh();
    else navigate(target, { replace: true });
}

// About

const aboutView = {
    skeleton: () => `<div class="panel about" id="system-content"><div class="empty">Loading…</div></div>`,

    wire() {},

    async load() {
        return api.get("/system");
    },

    async draw(v) {
        const s = v.data;
        const since = new Date(s.startedAt);
        const commit = s.commit ? ` (commit ${esc(s.commit.slice(0, 8))})` : "";
        v.root.querySelector("#system-content").innerHTML = `
            <dl>
                <dt>Server</dt><dd>${esc(s.serverName)}</dd>
                <dt>Version</dt><dd>PorterDNS ${esc(s.version)}${commit}</dd>
                <dt>Based on</dt><dd>Technitium DNS Server ${esc(s.upstreamVersion)}, security fixes checked through ${esc(s.securityCheckedThrough)}</dd>
                <dt>Runtime</dt><dd>${esc(s.runtime)} on ${esc(s.os)} ${esc(s.architecture)}${s.container ? ", in a container" : ""}</dd>
                <dt>Running since</dt><dd>${esc(since.toLocaleString(undefined, { month: "long", day: "numeric", hour: "numeric", minute: "2-digit" }))}, ${esc(formatAgo(s.startedAt))}</dd>
                <dt>Config folder</dt><dd><code>${esc(s.configFolder)}</code></dd>
                <dt>License</dt><dd>GPL-3.0, from Technitium</dd>
            </dl>`;
    },
};

const VIEWS = { access: accessView, log: logView, about: aboutView };

/** The page's command palette items. */
export function systemCommands(me) {
    const hint = "System";
    const items = [];
    const allowed = id => TABS.some(t => t.id === id && t.can(me));
    if (allowed("log")) items.push({ group: "Go to", label: "Server log", hint, kind: "Page", run: () => navigate(tabUrl("log")) });
    items.push({ group: "Go to", label: "About Porter", hint, kind: "Page", run: () => navigate(tabUrl("about")) });
    items.push({ group: "Actions", label: "Create an API token", hint, kind: "Access", run: () => {
        navigate(tabUrl("access"));
        if (view !== null) openTokenSheet(view);
    } });
    return items;
}
