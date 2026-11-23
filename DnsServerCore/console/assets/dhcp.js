// The DHCP page. The path picks the tab (/console/dhcp for leases, /console/dhcp/scopes) and the query holds the
// rest: the lease filter, type, and sort, and the scope whose editor is open (`scope`) or the new scope being made
// (`new`, "1" or the name of the scope it copies). Changes need dhcp: modify on the server; removing a reservation,
// releasing a lease, and deleting a scope need dhcp: delete.

import { api, ApiError, errorText as message } from "./api.js";
import { confirmDialog, esc, sheet } from "./dom.js";
import { navigate, param } from "./router.js";
import { closeSheet, closeSheetOffPage, showSheet, syncSheet } from "./sheets.js";
import { toast, undoToast } from "./toast.js";

const ROOT = "/console/dhcp";
const SHEET_ID = "dhcp-sheet";

closeSheetOffPage(SHEET_ID, "dhcp");

const TABS = [
    { id: "leases", path: "", label: "Leases" },
    { id: "scopes", path: "scopes", label: "Scopes" },
];

const WHY = {
    modify: "Changing DHCP needs the Modify permission on DHCP.",
    remove: "This needs the Delete permission on DHCP.",
};

const ROUTER_WARNING = "Turn off DHCP on your router first. Two DHCP servers on one network give out conflicting addresses.";

/** The scope editor's lists of rows: each one's columns as [field, label], its grid class, and its add button. */
const ROW_SETS = {
    exclusions: { columns: [["firstAddress", "From"], ["lastAddress", "To"]], grid: "c2", add: "Add range" },
    reservations: {
        columns: [["mac", "MAC"], ["address", "Address"], ["hostname", "Hostname"], ["comment", "Comment"]],
        grid: "c4",
        add: "Add reservation",
    },
    staticRoutes: { columns: [["destination", "Destination"], ["router", "Router"]], grid: "c2", add: "Add route" },
    vendorInfo: { columns: [["identifier", "Vendor class"], ["information", "Value (hex)"]], grid: "c2", add: "Add vendor option" },
    customOptions: { columns: [["code", "Code"], ["value", "Value (hex)"]], grid: "opt", add: "Add option" },
};

/** What the editor calls each field of a scope, for the server's messages about one. */
const FIELD_LABELS = {
    name: "Name",
    firstAddress: "First address",
    lastAddress: "Last address",
    subnetMask: "Subnet mask",
    router: "Router",
    exclusions: "Excluded ranges",
    leaseSeconds: "Lease length",
    offerDelayMs: "Offer delay",
    pingCheck: "Ping before offering",
    dnsServers: "DNS servers",
    domainName: "Domain name",
    searchDomains: "Search domains",
    ntpServers: "Time servers",
    ntpServerNames: "Time server names",
    addToZoneTtl: "Record TTL",
    reservations: "Reserved addresses",
    staticRoutes: "Static routes",
    bootServerAddress: "Boot server address",
    bootServerName: "Boot server name",
    bootFile: "Boot file",
    tftpServers: "TFTP servers",
    winsServers: "WINS servers",
    capwapControllers: "CAPWAP controllers",
    vendorInfo: "Vendor information",
    customOptions: "Custom options",
};

function canModify(me) {
    return me.permissions.dhcp?.modify === true;
}

function canDelete(me) {
    return me.permissions.dhcp?.delete === true;
}

function tabUrl(id, query = {}) {
    const tab = TABS.find(t => t.id === id);
    const search = new URLSearchParams();
    for (const [key, value] of Object.entries(query)) if (value) search.set(key, value);
    const qs = search.toString();
    return ROOT + (tab.path ? "/" + tab.path : "") + (qs ? "?" + qs : "");
}

function scopePath(name) {
    return "/dhcp/scopes/" + encodeURIComponent(name);
}

/** Says why a call failed: the first field's own message when the server named a field, else the problem's title. */
function fail(error) {
    const first = error instanceof ApiError && error.errors ? Object.values(error.errors)[0]?.[0] : null;
    toast(first ?? message(error), { level: "error" });
}

/** An IPv4 address as a number, so addresses sort in order. Anything else sorts first. */
function addressNumber(address) {
    const parts = String(address).split(".");
    if (parts.length !== 4) return -1;
    return parts.reduce((sum, part) => sum * 256 + Number(part), 0);
}

/** How long until a time: "in 12 minutes", "in 17 hours", "in 3 days", or "expired". */
function formatUntil(iso, now = Date.now()) {
    const at = Date.parse(iso);
    if (Number.isNaN(at)) return "";
    const seconds = Math.round((at - now) / 1000);
    const unit = (n, word) => `in ${n} ${word}${n === 1 ? "" : "s"}`;
    if (seconds <= 0) return "expired";
    if (seconds < 3600) return unit(Math.max(1, Math.floor(seconds / 60)), "minute");
    if (seconds < 2 * 86400) return unit(Math.floor(seconds / 3600), "hour");
    return unit(Math.floor(seconds / 86400), "day");
}

/** A lease length in words: "1 day", "12 hours 30 minutes". */
function formatLength(seconds) {
    const parts = [];
    const take = (size, word) => {
        const n = Math.floor(seconds / size);
        seconds -= n * size;
        if (n > 0) parts.push(`${n} ${word}${n === 1 ? "" : "s"}`);
    };
    take(86400, "day");
    take(3600, "hour");
    take(60, "minute");
    return parts.join(" ") || "under a minute";
}

let view = null;

/** Draws the page for the URL. Called on every change of URL while the page is showing. */
export function renderDhcp(main, { page, route, me }) {
    if (view === null || !main.contains(view.root)) {
        main.innerHTML = `
            <div class="dhcp-page">
                <div class="page-head"><div><h1 tabindex="-1">${esc(page.title)}</h1><p>${esc(page.blurb)}</p></div>
                    <div class="actions"><a class="btn" href="/console/clients">Clients</a>${canModify(me) ? `<a class="btn primary" href="${tabUrl("scopes", { new: "1" })}">Add scope</a>` : ""}</div></div>
                ${canModify(me) ? "" : `<p class="notice">${esc(WHY.modify)}</p>`}
                <nav class="tabs" aria-label="DHCP">${TABS.map(t => `<a href="${tabUrl(t.id)}" data-tab="${t.id}">${esc(t.label)}</a>`).join("")}</nav>
                <div id="dhcp-body"></div>
            </div>`;
        view = { main, root: main.querySelector(".dhcp-page"), me, tab: null, data: null, gen: 0 };
        // Switching tabs replaces the history entry, like a filter.
        view.root.querySelector(".tabs").addEventListener("click", event => {
            const link = event.target instanceof Element ? event.target.closest("a[data-tab]") : null;
            if (link === null || event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return;
            event.preventDefault();
            navigate(link.getAttribute("href"), { replace: true });
        });
    }

    view.me = me;
    const tab = route.rest.length <= 1 ? TABS.find(t => t.path === (route.rest[0] ?? "")) : undefined;
    for (const link of view.root.querySelectorAll(".tabs a")) {
        if (tab !== undefined && link.dataset.tab === tab.id) link.setAttribute("aria-current", "true");
        else link.removeAttribute("aria-current");
    }

    const body = view.root.querySelector("#dhcp-body");
    if (tab === undefined) {
        view.tab = null;
        closeSheet(SHEET_ID);
        body.innerHTML = `<div class="panel"><div class="empty"><strong>Nothing is here</strong>There's no tab at this address.<br><a class="btn" href="${ROOT}">Go to leases</a></div></div>`;
        return;
    }

    if (view.tab !== tab.id) {
        view.tab = tab.id;
        // Leases come and go on their own, so each visit to a tab reads them again.
        view.data = null;
        if (tab.id !== "scopes") closeSheet(SHEET_ID);
        body.innerHTML = VIEWS[tab.id].skeleton();
        VIEWS[tab.id].wire(view, body);
    }

    show(view);
}

/** Loads the data again and redraws. */
function refresh() {
    if (view === null || !view.main.contains(view.root) || view.tab === null) return;
    view.data = null;
    show(view);
}

async function load(me) {
    // Device names are a nicety, so a user without the devices section still sees the leases.
    const devices = me.permissions.devices?.view === false
        ? Promise.resolve({ items: [] })
        : api.get("/devices").catch(error => {
            if (error instanceof ApiError) return { items: [] };
            throw error;
        });
    const [scopes, leases, known] = await Promise.all([api.get("/dhcp/scopes"), api.get("/dhcp/leases"), devices]);
    return { scopes: scopes.items, leases: leases.items, devices: new Map(known.items.map(d => [d.id, d])) };
}

async function show(v) {
    const gen = ++v.gen;
    const target = v.root.querySelector("#dhcp-content");
    try {
        if (v.data === null) {
            const data = await load(v.me);
            if (gen !== v.gen) return;
            v.data = data;
        }
        VIEWS[v.tab].draw(v);
    } catch (error) {
        if (gen !== v.gen) return;
        if (!(error instanceof ApiError)) throw error;
        target.innerHTML = `<div class="empty"><strong>${error.code === "forbidden" ? "No access" : "This didn't load"}</strong>${esc(message(error))}<br><button class="btn" type="button" id="dhcp-retry">Try again</button></div>`;
        target.querySelector("#dhcp-retry").addEventListener("click", () => refresh());
    }
}

const SORTS = {
    name: (a, b) => a.label.localeCompare(b.label),
    address: (a, b) => addressNumber(a.address) - addressNumber(b.address),
    expires: (a, b) => Date.parse(a.expiresAt) - Date.parse(b.expiresAt),
};

/** The lease sort the URL names: a key of SORTS, with a leading "-" for descending. */
function leaseSort() {
    const value = param("sort");
    const key = value.replace(/^-/, "");
    return key in SORTS ? { key, descending: value.startsWith("-") } : { key: "address", descending: false };
}

function leasesUrl(changes) {
    const query = { q: param("q"), type: param("type"), sort: param("sort"), ...changes };
    if (query.sort === "address") query.sort = "";
    return tabUrl("leases", query);
}

const leasesView = {
    skeleton: () => `
        <div class="toolbar">
            <label class="sr-only" for="lease-filter">Filter leases</label>
            <input class="input" type="search" id="lease-filter" placeholder="Filter by name, address, or MAC" autocomplete="off">
            <div class="filter-chips" id="lease-types" role="group" aria-label="Lease type"></div>
        </div>
        <div class="panel table-panel" id="dhcp-content"><div class="empty">Loading…</div></div>`,

    wire(v, body) {
        const filter = body.querySelector("#lease-filter");
        filter.addEventListener("input", () => navigate(leasesUrl({ q: filter.value.trim() }), { replace: true }));

        body.querySelector("#lease-types").addEventListener("click", event => {
            const chip = event.target instanceof Element ? event.target.closest("button[data-type]") : null;
            if (chip !== null) navigate(leasesUrl({ type: chip.dataset.type }), { replace: true });
        });

        body.querySelector("#dhcp-content").addEventListener("click", event => {
            const target = event.target instanceof Element ? event.target : null;
            const sort = target?.closest("button[data-sort]");
            if (sort) {
                const now = leaseSort();
                const descending = now.key === sort.dataset.sort && !now.descending;
                navigate(leasesUrl({ sort: (descending ? "-" : "") + sort.dataset.sort }), { replace: true });
                return;
            }
            const action = target?.closest("button[data-act]");
            if (action) leaseAction(v, action.dataset.act, action.dataset.scope, action.dataset.mac);
        });
    },

    draw(v) {
        const q = param("q");
        const type = param("type");
        const sort = leaseSort();

        const filter = v.root.querySelector("#lease-filter");
        if (filter.value.trim() !== q) filter.value = q;

        const leases = v.data.leases.map(lease => {
            const device = lease.deviceId ? v.data.devices.get(lease.deviceId) : undefined;
            return { ...lease, label: device?.name || lease.hostname || lease.mac };
        });

        const count = t => leases.filter(l => l.type === t).length;
        v.root.querySelector("#lease-types").innerHTML = [["", "All", leases.length], ["dynamic", "Dynamic", count("dynamic")], ["reserved", "Reserved", count("reserved")]]
            .map(([value, label, n]) => `<button type="button" data-type="${value}" aria-pressed="${type === value}">${label} <span class="count">${n}</span></button>`).join("");

        const words = q.toLowerCase().split(/\s+/).filter(w => w !== "");
        const shown = leases
            .filter(l => !type || l.type === type)
            .filter(l => {
                const text = [l.label, l.hostname ?? "", l.address, l.mac, l.scope].join(" ").toLowerCase();
                return words.every(w => text.includes(w));
            })
            .sort((a, b) => (sort.descending ? -1 : 1) * SORTS[sort.key](a, b));

        const content = v.root.querySelector("#dhcp-content");
        if (leases.length === 0) {
            content.innerHTML = `<div class="empty"><strong>No leases</strong>${v.data.scopes.some(s => s.enabled) ? "No device has taken an address yet." : "No scope is turned on, so this server hands out no addresses."}<br><a class="btn" href="${tabUrl("scopes")}">Go to scopes</a></div>`;
            return;
        }
        if (shown.length === 0) {
            content.innerHTML = `<div class="empty"><strong>No lease matches</strong>Nothing here has that name, address, or MAC.</div>`;
            return;
        }

        const several = v.data.scopes.length > 1;
        const header = (key, label) => `<button class="th-sort" type="button" data-sort="${key}" aria-sort="${sort.key === key ? (sort.descending ? "descending" : "ascending") : "none"}">${label}</button>`;
        content.innerHTML = `
            <table class="table leases">
                <thead><tr><th>${header("name", "Device")}</th><th>${header("address", "Address")}</th><th class="hide-narrow">MAC</th><th>Type</th><th class="hide-narrow">${header("expires", "Expires")}</th><th><span class="sr-only">Actions</span></th></tr></thead>
                <tbody>${shown.map(l => leaseRowHtml(l, v.me, several)).join("")}</tbody>
            </table>`;
    },
};

function leaseRowHtml(lease, me, several) {
    const name = lease.deviceId
        ? `<a class="client-name" href="/console/clients/${encodeURIComponent(lease.deviceId)}">${esc(lease.label)}</a>`
        : `<span class="client-name">${esc(lease.label)}</span>`;
    const sub = [lease.hostname ? "Hostname " + lease.hostname : "No hostname sent", several ? lease.scope : ""].filter(s => s !== "").join(" · ");
    const data = `data-scope="${esc(lease.scope)}" data-mac="${esc(lease.mac)}"`;
    const actions = [];
    if (lease.type === "dynamic" && canModify(me)) actions.push(`<button class="btn small quiet" type="button" data-act="reserve" ${data}>Reserve</button>`);
    if (lease.type === "reserved" && canDelete(me)) actions.push(`<button class="btn small quiet" type="button" data-act="dynamic" ${data}>Make dynamic</button>`);
    if (canDelete(me)) actions.push(`<button class="btn small quiet bad" type="button" data-act="release" ${data}>Release</button>`);
    return `<tr>
        <td>${name}<div class="client-ip">${esc(sub)}</div></td>
        <td>${esc(lease.address)}</td>
        <td class="mac hide-narrow">${esc(lease.mac)}</td>
        <td><span class="chip ${lease.type === "reserved" ? "brass" : ""}">${lease.type === "reserved" ? "Reserved" : "Dynamic"}</span></td>
        <td class="muted hide-narrow">${esc(formatUntil(lease.expiresAt))}</td>
        <td><div class="row-actions">${actions.join("")}</div></td>
    </tr>`;
}

async function leaseAction(v, act, scope, mac) {
    const lease = v.data?.leases.find(l => l.scope === scope && l.mac === mac);
    if (lease === undefined) return;
    const reservations = scopePath(scope) + "/reservations";
    const one = reservations + "/" + encodeURIComponent(mac);

    // A release can't be undone, so it asks first.
    if (act === "release") {
        const sure = await confirmDialog({
            title: `Release ${lease.address}?`,
            text: `${lease.hostname || mac} gives up this address and asks for one again when it next needs it.${lease.type === "reserved" ? " Its reservation stays, so it gets the same address back." : ""}`,
            confirmLabel: "Release",
        });
        if (!sure) return;
    }

    try {
        if (act === "reserve") {
            await api.post(reservations, { mac, address: null, hostname: lease.hostname, comment: null });
            undoToast(`${lease.address} is reserved for ${mac}.`, () => api.delete(one), refresh);
        } else if (act === "dynamic") {
            // Read first, so Undo can put the reservation back with its hostname and comment.
            const kept = (await api.get(reservations)).items.find(r => r.address === lease.address);
            await api.delete(one);
            const restore = { mac, address: lease.address, hostname: kept?.hostname ?? lease.hostname, comment: kept?.comment ?? null };
            undoToast(`${lease.address} is dynamic again.`, () => api.post(reservations, restore), refresh);
        } else if (act === "release") {
            await api.delete(scopePath(scope) + "/leases/" + encodeURIComponent(mac));
            toast(`Released ${lease.address}.`);
        }
    } catch (error) {
        fail(error);
    }
    refresh();
}

const scopesView = {
    skeleton: () => `<div id="dhcp-content"><div class="panel"><div class="empty">Loading…</div></div></div>`,

    wire(v, body) {
        const content = body.querySelector("#dhcp-content");
        content.addEventListener("change", event => {
            const toggle = event.target instanceof HTMLInputElement && event.target.dataset.toggle !== undefined ? event.target : null;
            if (toggle !== null) setEnabled(toggle);
        });
        content.addEventListener("click", event => {
            const button = event.target instanceof Element ? event.target.closest("button[data-delete]") : null;
            if (button !== null) deleteScope(v, button.dataset.delete);
        });
    },

    draw(v) {
        const content = v.root.querySelector("#dhcp-content");
        if (v.data.scopes.length === 0) {
            content.innerHTML = `<div class="panel"><div class="empty"><strong>No scopes</strong>Add one to start handing out addresses.${canModify(v.me) ? `<br><a class="btn primary" href="${tabUrl("scopes", { new: "1" })}">Add scope</a>` : ""}</div></div>`;
        } else {
            content.innerHTML = v.data.scopes.map((scope, index) => scopeCardHtml(scope, index, v.me)).join("");
        }

        const editing = param("scope");
        const making = param("new");
        const key = editing ? "edit:" + editing.toLowerCase() : making ? "new:" + making.toLowerCase() : "";
        syncSheet(SHEET_ID, key, () => openScopeSheet(v, editing, making, key));
    },
};

function scopeCardHtml(scope, index, me) {
    const [dynamic, reserved, excluded, free] = ["dynamic", "reserved", "excluded", "free"].map(k => Number(scope.counts[k]) || 0);
    const size = dynamic + reserved + free;
    const share = n => (size > 0 ? (n / size) * 100 : 0).toFixed(2);
    const facts = [
        `<span><b>${esc(scope.firstAddress)}</b> to <b>${esc(scope.lastAddress)}</b></span>`,
        scope.router ? `<span>Router ${esc(scope.router)}</span>` : "",
        `<span>Leases last ${esc(formatLength(scope.leaseSeconds))}</span>`,
        scope.addToZone && scope.domainName ? `<span>Names go in the ${esc(scope.domainName)} zone</span>` : "",
    ].join("");
    const edit = { scope: scope.name };
    const copy = { new: scope.name };
    return `
        <section class="panel scope" aria-labelledby="scope-${index}">
            <div class="scope-card">
                <input type="checkbox" class="switch" data-toggle="${esc(scope.name)}" aria-label="Hand out addresses from ${esc(scope.name)}" ${scope.enabled ? "checked" : ""} ${canModify(me) ? "" : "disabled"}>
                <div><h2 id="scope-${index}">${esc(scope.name)} ${scope.enabled ? "" : `<span class="chip">Off</span>`}</h2><div class="facts">${facts}</div></div>
                <div class="row-actions">
                    <a class="btn" href="${esc(tabUrl("scopes", edit))}">${canModify(me) ? "Edit scope" : "View scope"}</a>
                    ${canModify(me) ? `<a class="btn quiet" href="${esc(tabUrl("scopes", copy))}">Duplicate</a>` : ""}
                    ${canDelete(me) ? `<button class="btn quiet bad" type="button" data-delete="${esc(scope.name)}">Delete</button>` : ""}
                </div>
            </div>
            <div class="pool">
                <svg class="pool-bar" viewBox="0 0 100 4" preserveAspectRatio="none" role="img" aria-label="${dynamic} dynamic, ${reserved} reserved, ${free} free">
                    <rect class="dynamic" x="0" y="0" height="4" width="${share(dynamic)}"/>
                    <rect class="reserved" x="${share(dynamic)}" y="0" height="4" width="${share(reserved)}"/>
                </svg>
                <div class="legend"><span><span class="swatch dynamic"></span>${dynamic} dynamic</span><span><span class="swatch reserved"></span>${reserved} reserved</span><span>${free} free of ${size}${excluded > 0 ? `, after ${excluded} excluded` : ""}</span></div>
            </div>
        </section>`;
}

async function setEnabled(toggle) {
    const name = toggle.dataset.toggle;
    const enabled = toggle.checked;
    if (enabled) {
        const sure = await confirmDialog({ title: `Turn on ${name}?`, text: ROUTER_WARNING, confirmLabel: "Turn on", danger: false });
        if (!sure) {
            toggle.checked = false;
            return;
        }
    }
    try {
        await api.patch(scopePath(name), { enabled });
        toast(enabled ? `${name} is handing out addresses.` : `${name} stopped handing out addresses.`);
    } catch (error) {
        fail(error);
    }
    refresh();
}

async function deleteScope(v, name) {
    const leases = v.data.leases.filter(l => l.scope === name).length;
    const sure = await confirmDialog({
        title: `Delete ${name}?`,
        text: `Its ${leases} ${leases === 1 ? "lease is" : "leases are"} released and its reservations are deleted. This can't be undone.`,
        confirmLabel: "Delete scope",
    });
    if (!sure) return;
    try {
        await api.delete(scopePath(name));
        toast(`Deleted ${name}.`);
    } catch (error) {
        fail(error);
    }
    refresh();
}

/** A scope with upstream's defaults, for the editor to start a new one from. */
function newScope() {
    return {
        name: "",
        firstAddress: "",
        lastAddress: "",
        subnetMask: "255.255.255.0",
        router: null,
        exclusions: [],
        leaseSeconds: 86400,
        offerDelayMs: 0,
        pingCheck: { enabled: false, timeoutMs: 1000, retries: 2 },
        useThisServer: true,
        dnsServers: [],
        domainName: null,
        searchDomains: [],
        ntpServers: [],
        ntpServerNames: [],
        addToZone: false,
        addToZoneTtl: 900,
        addToZoneOverwrite: false,
        reservedOnly: false,
        reservations: [],
        staticRoutes: [],
        bootServerAddress: null,
        bootServerName: null,
        bootFile: null,
        tftpServers: [],
        winsServers: [],
        capwapControllers: [],
        vendorInfo: [],
        customOptions: [],
        blockLocallyAdministeredMacs: false,
        ignoreClientIdentifier: true,
    };
}

function rowsHtml(key, rows, write) {
    const set = ROW_SETS[key];
    const head = rows.length ? `<div class="r ${set.grid} head">${set.columns.map(([, label]) => `<span>${esc(label)}</span>`).join("")}<span></span></div>` : "";
    const body = rows.map(row => `<div class="r ${set.grid}">${set.columns.map(([field, label]) => `<input class="input" data-col="${field}" value="${esc(row[field] ?? "")}" aria-label="${esc(label)}" autocomplete="off" spellcheck="false" ${write ? "" : "disabled"}>`).join("")}${write ? `<button class="btn small quiet" type="button" data-remove>Remove</button>` : "<span></span>"}</div>`).join("");
    return head + body;
}

/** The rows of one list as the form holds them now, blank rows included. */
function readRows(dialog, key) {
    const rows = [];
    for (const row of dialog.querySelectorAll(`[data-rows="${key}"] .r:not(.head)`)) {
        const values = {};
        for (const input of row.querySelectorAll("input[data-col]")) values[input.dataset.col] = input.value.trim();
        rows.push(values);
    }
    return rows;
}

function wireRows(dialog, write) {
    for (const host of dialog.querySelectorAll("[data-rows]")) {
        const key = host.dataset.rows;
        host.addEventListener("click", event => {
            const remove = event.target instanceof Element ? event.target.closest("button[data-remove]") : null;
            if (remove === null) return;
            const rows = readRows(dialog, key);
            rows.splice([...host.querySelectorAll(".r:not(.head)")].indexOf(remove.closest(".r")), 1);
            host.innerHTML = rowsHtml(key, rows, write);
        });
    }
    for (const button of dialog.querySelectorAll("button[data-add]")) {
        button.addEventListener("click", () => {
            const key = button.dataset.add;
            const host = dialog.querySelector(`[data-rows="${key}"]`);
            host.innerHTML = rowsHtml(key, [...readRows(dialog, key), {}], write);
            host.querySelector(".r:last-child input")?.focus();
        });
    }
}

function scopeFormHtml(scope, write) {
    const off = write ? "" : "disabled";
    const text = (id, field, label, value, { hint = "", placeholder = "" } = {}) => `
        <div class="field"><label for="${id}">${esc(label)}</label><input class="input" id="${id}" data-field="${field}" value="${esc(value ?? "")}" placeholder="${esc(placeholder)}" autocomplete="off" spellcheck="false" ${off}>${hint ? `<span class="hint">${esc(hint)}</span>` : ""}</div>`;
    const list = (id, field, label, values, options) => text(id, field, label, values.join(", "), options);
    const toggle = (id, label, sub, checked) => `
        <div class="toggle-row"><input type="checkbox" class="switch" id="${id}" ${checked ? "checked" : ""} ${off}><label for="${id}"><b>${esc(label)}</b><span>${esc(sub)}</span></label></div>`;
    const rows = (key, label, hint = "") => `
        <div class="field"><span class="label" id="rows-${key}">${esc(label)}</span><div class="rows" data-rows="${key}" data-field="${key}" role="group" aria-labelledby="rows-${key}">${rowsHtml(key, scope[key], write)}</div>
            ${write ? `<div><button class="btn small" type="button" data-add="${key}">${esc(ROW_SETS[key].add)}</button></div>` : ""}${hint ? `<span class="hint">${esc(hint)}</span>` : ""}</div>`;

    const days = Math.floor(scope.leaseSeconds / 86400);
    const hours = Math.floor((scope.leaseSeconds % 86400) / 3600);
    const minutes = Math.floor((scope.leaseSeconds % 3600) / 60);
    const number = (id, label, value) => `<input class="input" id="${id}" inputmode="numeric" value="${value}" aria-label="${label}" ${off}>`;

    return `
        ${write ? "" : `<p class="notice">${esc(WHY.modify)}</p>`}
        <div class="err-list" id="s-error" role="alert"></div>
        ${text("s-name", "name", "Name", scope.name, { placeholder: "Home LAN" })}

        <h3>Addresses</h3>
        <div class="kv-grid">
            ${text("s-first", "firstAddress", "First address", scope.firstAddress, { placeholder: "192.168.1.10" })}
            ${text("s-last", "lastAddress", "Last address", scope.lastAddress, { placeholder: "192.168.1.199" })}
            ${text("s-mask", "subnetMask", "Subnet mask", scope.subnetMask)}
            ${text("s-router", "router", "Router", scope.router, { placeholder: "192.168.1.1" })}
        </div>
        ${rows("exclusions", "Excluded ranges", "Addresses in the range that are never handed out.")}

        <h3>Leases</h3>
        <div class="field" data-field="leaseSeconds"><span class="label">Lease length</span>
            <div class="lease-time">${number("s-days", "Days", days)}${number("s-hours", "Hours", hours)}${number("s-minutes", "Minutes", minutes)}</div>
            <span class="hint">Days, hours, minutes.</span></div>
        <div class="kv-grid">
            ${text("s-delay", "offerDelayMs", "Offer delay, in milliseconds", scope.offerDelayMs, { hint: "Lets another DHCP server answer first." })}
        </div>
        ${toggle("s-ping", "Ping an address before offering it", "Skips an address something already answers on.", scope.pingCheck.enabled)}
        <div class="kv-grid" data-field="pingCheck">
            ${text("s-ping-timeout", "pingCheck.timeoutMs", "Ping timeout, in milliseconds", scope.pingCheck.timeoutMs)}
            ${text("s-ping-retries", "pingCheck.retries", "Ping retries", scope.pingCheck.retries)}
        </div>

        <h3>What devices are told</h3>
        ${toggle("s-this-server", "Use this server for DNS", "Devices are given this server's own address in the scope's network.", scope.useThisServer)}
        <div class="kv-grid">
            ${list("s-dns", "dnsServers", "DNS servers", scope.dnsServers, { hint: "Used when this server isn't given out." })}
            ${text("s-domain", "domainName", "Domain name", scope.domainName, { placeholder: "home" })}
            ${list("s-search", "searchDomains", "Search domains", scope.searchDomains)}
            ${list("s-ntp", "ntpServers", "Time servers", scope.ntpServers)}
        </div>
        ${toggle("s-add-to-zone", "Add each device to the domain's zone", "Writes A and PTR records from the device's hostname.", scope.addToZone)}
        <div class="kv-grid">
            ${text("s-zone-ttl", "addToZoneTtl", "Record TTL, in seconds", scope.addToZoneTtl)}
        </div>
        ${toggle("s-zone-overwrite", "Let a new lease replace records at its name", "Off keeps a record already at the name a dynamic lease asks for.", scope.addToZoneOverwrite)}

        <h3>Reserved addresses</h3>
        ${toggle("s-reserved-only", "Only give addresses to reserved devices", "Unknown devices get nothing. Locks the network to the list below.", scope.reservedOnly)}
        ${rows("reservations", "Reservations")}

        <details class="more">
            <summary>More options: routes, boot, vendor and custom options, WINS, CAPWAP</summary>
            <div class="more-body">
                ${rows("staticRoutes", "Static routes", "A destination such as 172.16.0.0/12 and the router that reaches it.")}
                <div class="kv-grid">
                    ${text("s-boot-address", "bootServerAddress", "Boot server address", scope.bootServerAddress)}
                    ${text("s-boot-name", "bootServerName", "Boot server name", scope.bootServerName)}
                    ${text("s-boot-file", "bootFile", "Boot file", scope.bootFile, { placeholder: "pxelinux.0" })}
                    ${list("s-tftp", "tftpServers", "TFTP servers", scope.tftpServers)}
                    ${list("s-wins", "winsServers", "WINS servers", scope.winsServers)}
                    ${list("s-capwap", "capwapControllers", "CAPWAP controllers", scope.capwapControllers)}
                    ${list("s-ntp-names", "ntpServerNames", "Time server names", scope.ntpServerNames)}
                </div>
                ${rows("vendorInfo", "Vendor information")}
                ${rows("customOptions", "Custom options", "Option code and value in hex, for anything without a field above.")}
                ${toggle("s-block-local", "Refuse devices with a private MAC address", "A phone that randomizes its MAC gets no address.", scope.blockLocallyAdministeredMacs)}
                ${toggle("s-ignore-client-id", "Know devices by MAC, not client identifier", "Keeps one lease per device when its identifier changes between boots.", scope.ignoreClientIdentifier)}
            </div>
        </details>`;
}

/** The scope the form holds, as the API takes it. Throws an Error naming a number the form can't read. */
function readScope(dialog) {
    const value = id => dialog.querySelector("#" + id).value.trim();
    const nullable = id => value(id) || null;
    const list = id => value(id).split(/[\s,]+/).filter(item => item !== "");
    const checked = id => dialog.querySelector("#" + id).checked;
    const whole = (id, label) => {
        const text = value(id);
        if (!/^\d+$/.test(text)) throw new Error(`${label} must be a whole number.`);
        return Number(text);
    };
    const filled = key => readRows(dialog, key).filter(row => Object.values(row).some(v => v !== ""));

    return {
        name: value("s-name"),
        firstAddress: value("s-first"),
        lastAddress: value("s-last"),
        subnetMask: value("s-mask"),
        router: nullable("s-router"),
        exclusions: filled("exclusions"),
        leaseSeconds: whole("s-days", "Lease days") * 86400 + whole("s-hours", "Lease hours") * 3600 + whole("s-minutes", "Lease minutes") * 60,
        offerDelayMs: whole("s-delay", "Offer delay"),
        pingCheck: { enabled: checked("s-ping"), timeoutMs: whole("s-ping-timeout", "Ping timeout"), retries: whole("s-ping-retries", "Ping retries") },
        useThisServer: checked("s-this-server"),
        dnsServers: list("s-dns"),
        domainName: nullable("s-domain"),
        searchDomains: list("s-search"),
        ntpServers: list("s-ntp"),
        ntpServerNames: list("s-ntp-names"),
        addToZone: checked("s-add-to-zone"),
        addToZoneTtl: whole("s-zone-ttl", "Record TTL"),
        addToZoneOverwrite: checked("s-zone-overwrite"),
        reservedOnly: checked("s-reserved-only"),
        reservations: filled("reservations").map(r => ({ mac: r.mac, address: r.address, hostname: r.hostname || null, comment: r.comment || null })),
        staticRoutes: filled("staticRoutes"),
        bootServerAddress: nullable("s-boot-address"),
        bootServerName: nullable("s-boot-name"),
        bootFile: nullable("s-boot-file"),
        tftpServers: list("s-tftp"),
        winsServers: list("s-wins"),
        capwapControllers: list("s-capwap"),
        vendorInfo: filled("vendorInfo"),
        customOptions: filled("customOptions").map(o => ({ code: /^\d+$/.test(o.code) ? Number(o.code) : o.code, value: o.value })),
        blockLocallyAdministeredMacs: checked("s-block-local"),
        ignoreClientIdentifier: checked("s-ignore-client-id"),
    };
}

/** Lists what's wrong at the top of the editor and marks the fields the server named. */
function showScopeErrors(dialog, lines, fields = []) {
    for (const marked of dialog.querySelectorAll("[aria-invalid]")) marked.removeAttribute("aria-invalid");
    for (const field of fields) {
        const root = field.split(/[.[]/, 1)[0];
        const target = dialog.querySelector(`[data-field="${CSS.escape(field)}"]`) ?? dialog.querySelector(`[data-field="${CSS.escape(root)}"]`);
        target?.setAttribute("aria-invalid", "true");
    }
    const box = dialog.querySelector("#s-error");
    box.innerHTML = lines.map(line => `<p class="err">${esc(line)}</p>`).join("");
    if (lines.length > 0) box.scrollIntoView({ block: "nearest" });
}

function errorLines(error) {
    if (!(error instanceof ApiError) || !error.errors) return { lines: [message(error)], fields: [] };
    const fields = Object.keys(error.errors);
    const lines = fields.map(field => {
        const root = field.split(/[.[]/, 1)[0];
        const row = /\[(\d+)\]/.exec(field);
        const label = (FIELD_LABELS[root] ?? root) + (row ? `, row ${Number(row[1]) + 1}` : "");
        return `${label}: ${error.fieldError(field)}`;
    });
    return { lines, fields };
}

async function openScopeSheet(v, editing, making, key) {
    const gen = v.gen;
    const source = editing || (making !== "1" ? making : "");
    let scope = newScope();
    if (source) {
        try {
            scope = await api.get(scopePath(source));
        } catch (error) {
            if (error instanceof ApiError && error.code === "not-found") {
                toast(`There's no scope named ${source}.`, { level: "warning" });
                navigate(tabUrl("scopes"), { replace: true });
            } else {
                fail(error);
            }
            return;
        }
        // A draw that started while the scope loaded owns the sheet now.
        if (v.gen !== gen) return;
    }

    if (!editing && source) {
        // A copy needs its own name and range, and can't hold the same reservations.
        scope = { ...scope, name: scope.name + " copy", reservations: [] };
    }

    const write = canModify(v.me);
    const title = editing ? scope.name : source ? `Copy of ${source}` : "New scope";
    const footer = write
        ? `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn primary" type="submit" id="s-save">${editing ? "Save scope" : "Add scope"}</button>`
        : `<button class="btn" type="button" data-close>Close</button>`;
    const dialog = sheet(SHEET_ID, title, scopeFormHtml(scope, write), footer);
    dialog.classList.add("wide");
    wireRows(dialog, write);

    const dns = dialog.querySelector("#s-dns");
    const thisServer = dialog.querySelector("#s-this-server");
    const syncDns = () => {
        dns.disabled = !write || thisServer.checked;
    };
    thisServer.addEventListener("change", syncDns);
    syncDns();

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        if (!write) return;

        let body;
        try {
            body = readScope(dialog);
        } catch (error) {
            showScopeErrors(dialog, [error.message]);
            return;
        }

        // Removing a reservation needs Delete, which the server would refuse after the fact; say so first.
        const kept = new Set(body.reservations.map(r => r.mac.toLowerCase()));
        if (editing && !canDelete(v.me) && scope.reservations.some(r => !kept.has(r.mac.toLowerCase()))) {
            showScopeErrors(dialog, ["Removing a reservation needs the Delete permission on DHCP."], ["reservations"]);
            return;
        }

        const save = dialog.querySelector("#s-save");
        save.disabled = true;
        try {
            if (editing) await api.put(scopePath(editing), body);
            else await api.post("/dhcp/scopes", body);
        } catch (error) {
            save.disabled = false;
            const { lines, fields } = errorLines(error);
            showScopeErrors(dialog, lines, fields);
            return;
        }

        toast(editing ? `Saved ${body.name}.` : `Added ${body.name}. It's off until you turn it on.`);
        view.data = null;
        navigate(tabUrl("scopes"), { replace: true });
        refresh();
    });

    showSheet(dialog, key, editing ? "scope" : "new");
    if (!editing) dialog.querySelector("#s-name").focus();
}

const VIEWS = { leases: leasesView, scopes: scopesView };

/** The page's command palette items. */
export function dhcpCommands(me) {
    const hint = "DHCP";
    const items = [{ group: "Go to", label: "DHCP scopes", hint, kind: "Page", run: () => navigate(tabUrl("scopes")) }];
    if (canModify(me)) {
        items.push({ group: "Actions", label: "Add DHCP scope", hint, kind: "DHCP", run: () => navigate(tabUrl("scopes", { new: "1" })) });
    }
    return items;
}
