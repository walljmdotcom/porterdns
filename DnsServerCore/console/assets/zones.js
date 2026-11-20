// The Zones page. The path names the zone and its tab (/console/zones/home.arpa, /options, /dnssec, /file), and the
// query holds the rest: `q` filters the zone list, and on the records tab `name` and `type` filter the records,
// `dnssec=true` adds the records signing makes, `cursor` is the page, and `record` is the open record's id, or `new`
// for the add form. Reading needs zones: view and view on the zone. Each change needs a flag on the Zones section
// and on the zone; a control the user lacks one for is disabled, and the notice under the zone's name says why.

import { api, ApiError, apiUrl, errorText, request } from "./api.js";
import { buttonHtml, confirmDialog, esc, formatAgo, setError, sheet, showModal, wireCopy } from "./dom.js";
import { navigate, onNavigate, param, parseRoute } from "./router.js";
import { toast, undoToast } from "./toast.js";
import { holdsOnZone } from "./users.js";

const ROOT = "/console/zones";
const RECORD_SHEET = "zone-record-sheet";
const ZONE_WHY = "zone-why";

const TABS = [
    { id: "records", path: "", label: "Records" },
    { id: "options", path: "options", label: "Options" },
    { id: "dnssec", path: "dnssec", label: "DNSSEC" },
    { id: "file", path: "file", label: "Zone file" },
];

const ZONE_TYPES = { primary: "Primary", secondary: "Secondary", stub: "Stub", forwarder: "Forwarder" };

/** The types a zone can convert to, as the API allows. */
const CONVERSIONS = { primary: ["forwarder"], secondary: ["primary", "forwarder"], forwarder: ["primary"] };

const SIGNING_TYPES = ["DNSKEY", "RRSIG", "NSEC", "NSEC3", "NSEC3PARAM"];

/** Types offered by the records tab's filter; any other can be typed into the URL. */
const FILTER_TYPES = ["A", "AAAA", "CNAME", "MX", "TXT", "NS", "PTR", "SRV", "CAA", "HTTPS", "SVCB", "SOA", "DS", "FWD", "APP"];

/** Types offered when adding a record, in the order people reach for them. Any other goes under "Another type". */
const ADD_TYPES = ["A", "AAAA", "CNAME", "MX", "TXT", "NS", "PTR", "SRV", "CAA", "HTTPS", "SVCB", "ANAME", "DNAME", "DS", "SSHFP", "TLSA", "NAPTR", "URI", "RP", "HINFO", "FWD", "APP"];
const OTHER_TYPE = "other";

const PROTOCOLS = [["udp", "UDP"], ["tcp", "TCP"], ["tls", "TLS"], ["https", "HTTPS"], ["quic", "QUIC"]];
const TRANSFER_PROTOCOLS = [["tcp", "TCP"], ["tls", "TLS"], ["quic", "QUIC"]];
const PROXY_TYPES = [["default", "The server's proxy"], ["none", "No proxy"], ["http", "HTTP proxy"], ["socks5", "SOCKS5 proxy"]];
const EXPIRY = [["", "Never"], ["3600", "1 hour"], ["86400", "1 day"], ["604800", "7 days"], ["2592000", "30 days"]];
const ALGORITHMS = [
    ["ECDSAP256SHA256", "ECDSA P-256 with SHA-256"], ["ECDSAP384SHA384", "ECDSA P-384 with SHA-384"],
    ["ED25519", "Ed25519"], ["ED448", "Ed448"], ["RSASHA256", "RSA with SHA-256"], ["RSASHA512", "RSA with SHA-512"],
];

const WHY = {
    modify: "Changing this zone needs the Modify permission on Zones and on this zone.",
    remove: "Deleting records, converting, or deleting this zone needs the Delete permission on Zones and on this zone.",
    manage: "Changing this zone's options or DNSSEC needs the Modify permission on Zones and Delete on this zone.",
    create: "Adding or cloning a zone needs the Modify permission on Zones.",
    copies: "A secondary or stub zone copies its records from its primary, so they can't be changed here.",
    access: "Who can use this zone is set on the Users page, which needs the View permission on Administration.",
};

// Access modes for each options section, with the labels the page shows.
const MODE_LABELS = {
    nobody: "Nobody", anyone: "Anyone", privateNetworks: "Private networks only", off: "Off",
    zoneNameServers: "The zone's name servers", listed: "These addresses", zoneNameServersAndListed: "Name servers and these addresses",
};
const QUERY_MODES = ["anyone", "privateNetworks", "zoneNameServers", "listed", "zoneNameServersAndListed", "nobody"];
const TRANSFER_MODES = ["nobody", "anyone", "zoneNameServers", "listed", "zoneNameServersAndListed"];
const NOTIFY_MODES = ["off", "zoneNameServers", "listed", "zoneNameServersAndListed"];

/** A field of a record's data: `field` is its path in `data`, `kind` how the form reads it. */
function f(field, label, extra = {}) {
    return { field, label, kind: "text", ...extra };
}

const TARGET_HINT = "A full name, such as host.home.arpa.";

/** The data fields of each record type the form knows. Any other type is edited as hex. */
const FIELDS = {
    A: [f("address", "Address", { placeholder: "192.168.1.10" })],
    AAAA: [f("address", "Address", { placeholder: "fd00::10" })],
    NS: [
        f("nameServer", "Name server", { placeholder: "ns1.example.com" }),
        f("glue", "Glue addresses", { kind: "list", hint: "Only for a name server inside a name this zone delegates. Separate them with commas." }),
    ],
    CNAME: [f("target", "Points to", { hint: TARGET_HINT, wide: true })],
    DNAME: [f("target", "Names below this one move under", { hint: TARGET_HINT, wide: true })],
    ANAME: [f("target", "Answers with the addresses of", { hint: TARGET_HINT, wide: true })],
    PTR: [f("target", "Host name", { hint: TARGET_HINT, wide: true })],
    MX: [f("preference", "Priority", { kind: "number", placeholder: "10" }), f("exchange", "Mail server", { placeholder: "mail.example.com" })],
    TXT: [f("strings", "Text", { kind: "lines", wide: true, hint: "One string per line. Text over 255 bytes is stored as several strings." })],
    RP: [
        f("mailbox", "Mailbox", { placeholder: "admin@example.com", hint: "Or . for none." }),
        f("txtDomain", "Name of a TXT record with more", { hint: "Or . for none." }),
    ],
    SRV: [
        f("priority", "Priority", { kind: "number", placeholder: "0" }), f("weight", "Weight", { kind: "number", placeholder: "0" }),
        f("port", "Port", { kind: "number", placeholder: "631" }), f("target", "Target", { placeholder: "printer.home.arpa" }),
    ],
    NAPTR: [
        f("order", "Order", { kind: "number" }), f("preference", "Preference", { kind: "number" }),
        f("flags", "Flags"), f("services", "Services"), f("regexp", "Regular expression"), f("replacement", "Replacement", { hint: "Or . for none." }),
    ],
    DS: [
        f("keyTag", "Key tag", { kind: "number" }),
        f("algorithm", "Algorithm", { placeholder: "ECDSAP256SHA256" }),
        f("digestType", "Digest type", { kind: "select", choices: ["SHA256", "SHA384", "SHA1", "GOST-R-34-11-94"] }),
        f("digest", "Digest", { wide: true, hint: "Hex." }),
    ],
    SSHFP: [
        f("algorithm", "Algorithm", { kind: "select", choices: ["Ed25519", "ECDSA", "RSA", "Ed448", "DSA"] }),
        f("fingerprintType", "Fingerprint type", { kind: "select", choices: ["SHA256", "SHA1"] }),
        f("fingerprint", "Fingerprint", { wide: true, hint: "Hex." }),
    ],
    TLSA: [
        f("certificateUsage", "Certificate usage", { kind: "select", choices: ["DANE-EE", "DANE-TA", "PKIX-EE", "PKIX-TA"] }),
        f("selector", "Selector", { kind: "select", choices: ["SPKI", "Cert"] }),
        f("matchingType", "Matching type", { kind: "select", choices: ["SHA2-256", "SHA2-512", "Full"] }),
        f("associationData", "Association data", { kind: "textarea", wide: true, hint: "Hex, or a PEM certificate to compute it from." }),
    ],
    SVCB: serviceFields("svc.home.arpa"),
    HTTPS: serviceFields(". for this name"),
    URI: [f("priority", "Priority", { kind: "number" }), f("weight", "Weight", { kind: "number" }), f("uri", "URI", { wide: true, placeholder: "https://home.arpa/" })],
    CAA: [
        f("flags", "Flags", { kind: "number", placeholder: "0" }), f("tag", "Tag", { placeholder: "issue" }),
        f("value", "Value", { wide: true, placeholder: "letsencrypt.org" }),
    ],
    HINFO: [f("cpu", "CPU"), f("os", "Operating system")],
    SOA: [
        f("primaryNameServer", "Primary name server"), f("responsiblePerson", "Responsible person", { placeholder: "hostadmin@example.com" }),
        f("serial", "Serial", { kind: "number", hint: "A higher serial is taken as given; any other counts the current one up by one." }),
        f("refresh", "Refresh (seconds)", { kind: "number" }), f("retry", "Retry (seconds)", { kind: "number" }),
        f("expire", "Expire (seconds)", { kind: "number" }), f("minimum", "Minimum (seconds)", { kind: "number", hint: "How long resolvers keep a “no such name” answer." }),
        f("serialDateScheme", "Serial is the date and a counter", { kind: "bool", hint: "Such as 2026112001." }),
    ],
    FWD: [
        f("protocol", "Protocol", { kind: "select", choices: PROTOCOLS }),
        f("address", "Forward to", { placeholder: "1.1.1.1, dns.quad9.net:853, or this-server", hint: "A server address, or a DoH URL." }),
        f("priority", "Priority", { kind: "number", placeholder: "0", optional: true, hint: "Lower is tried first." }),
        f("dnssecValidation", "Validate DNSSEC", { kind: "bool" }),
        f("proxy.type", "Proxy", { kind: "select", choices: PROXY_TYPES }),
        f("proxy.address", "Proxy address", { proxy: true }), f("proxy.port", "Proxy port", { kind: "number", proxy: true }),
        f("proxy.username", "Proxy username", { proxy: true }), f("proxy.password", "Proxy password", { kind: "password", proxy: true }),
    ],
    APP: [
        f("app", "App", { list: "zr-apps" }), f("class", "Record class", { list: "zr-classes" }),
        f("data", "Settings", { kind: "textarea", wide: true, hint: "The text the class reads, often JSON." }),
    ],
};

const OTHER_FIELDS = [f("rdataHex", "Record data", { kind: "textarea", wide: true, hint: "In hex, as RFC 3597 writes it." })];

function serviceFields(targetPlaceholder) {
    return [
        f("priority", "Priority", { kind: "number", placeholder: "1", hint: "0 makes it an alias, which takes no parameters." }),
        f("target", "Target", { placeholder: targetPlaceholder }),
        f("params", "Parameters", { kind: "params", wide: true, hint: "One per line, such as alpn=h2,h3 or no-default-alpn." }),
        f("autoIpv4Hint", "Keep ipv4hint to the target's A records", { kind: "bool" }),
        f("autoIpv6Hint", "Keep ipv6hint to the target's AAAA records", { kind: "bool" }),
    ];
}

function fieldsOf(type) {
    return FIELDS[type] ?? OTHER_FIELDS;
}

// ---------- URLs ----------

function tabOf(id) {
    return TABS.find(t => t.id === id);
}

/** A zone's tab, keeping the zone list's filter. */
function zoneUrl(zone, tab = "records", query = {}) {
    const search = new URLSearchParams();
    if (param("q")) search.set("q", param("q"));
    for (const [key, value] of Object.entries(query)) if (value) search.set(key, value);
    const path = tabOf(tab).path;
    const qs = search.toString();
    return ROOT + (zone ? "/" + encodeURIComponent(zone) + (path ? "/" + path : "") : "") + (qs ? "?" + qs : "");
}

/** The current URL with some query parameters set, and those given as "" or null removed. */
function urlWith(changes) {
    const search = new URLSearchParams(location.search);
    for (const [key, value] of Object.entries(changes)) {
        if (value === null || value === "") search.delete(key);
        else search.set(key, value);
    }
    const qs = search.toString();
    return location.pathname + (qs ? "?" + qs : "");
}

function zonePath(zone) {
    return "/zones/" + encodeURIComponent(zone);
}

/** A record name in full, for messages. */
function fullName(name, zone) {
    return name === "@" ? zone : `${name}.${zone}`;
}

// ---------- Errors ----------

/** The control a request field's error belongs beside: the field itself, or the nearest list or object holding it. */
function controlFor(container, field) {
    let name = field;
    while (name) {
        const control = container.querySelector(`[data-field="${CSS.escape(name)}"]`);
        if (control !== null) return control;
        const withoutIndex = name.replace(/\[\d+\]$/, "");
        if (withoutIndex !== name) {
            name = withoutIndex;
            continue;
        }
        const dot = name.lastIndexOf(".");
        if (dot < 0) break;
        name = name.slice(0, dot);
    }
    return null;
}

function clearErrors(container) {
    for (const element of container.querySelectorAll(".err[id]")) setError(container, element.id, null);
}

/**
 * Shows a failed call's field errors beside their controls, each control naming its error element first in
 * aria-describedby. A message with no control to sit beside goes to `fallbackId`. Opens a collapsed or hidden part
 * holding an error, and focuses the first control at fault.
 */
function showErrors(container, error, fallbackId) {
    const leftover = [];
    let first = null;
    if (error instanceof ApiError && error.errors) {
        for (const [field, messages] of Object.entries(error.errors)) {
            const control = controlFor(container, field);
            const errorId = control?.getAttribute("aria-describedby")?.split(" ")[0];
            if (!errorId || container.querySelector("#" + errorId) === null) {
                leftover.push(messages[0]);
                continue;
            }
            setError(container, errorId, messages[0]);
            for (let hidden = control.closest("[hidden]"); hidden !== null && container.contains(hidden); hidden = control.closest("[hidden]")) hidden.hidden = false;
            const details = control.closest("details");
            if (details !== null) details.open = true;
            first ??= control.matches("fieldset") ? control.querySelector("input, select") : control;
        }
    } else {
        leftover.push(errorText(error));
    }
    setError(container, fallbackId, leftover.length ? leftover.join(" ") : null);
    (first ?? container.querySelector("#" + fallbackId))?.focus?.();
}

// ---------- Field markup ----------

function inputId(prefix, field) {
    return `${prefix}-${field.replace(/[^A-Za-z0-9]+/g, "-")}`;
}

/** One form control with its label, hint, and error element. `field` is the request field it fills. */
function controlHtml(prefix, field, label, value, { kind = "text", choices = [], hint = "", placeholder = "", wide = false, disabled = false, list = "", hidden = false } = {}) {
    const id = inputId(prefix, field);
    const described = `${id}-error${hint ? ` ${id}-hint` : ""}`;
    const common = `id="${id}" data-field="${esc(field)}" aria-describedby="${described}" ${disabled ? "disabled" : ""}`;
    const hintHtml = hint ? `<span class="hint" id="${id}-hint">${esc(hint)}</span>` : "";
    const errHtml = `<p class="err" id="${id}-error" role="alert"></p>`;
    const wrap = inner => `<div class="field${wide ? " wide" : ""}" ${hidden ? "hidden" : ""} data-wrap="${esc(field)}">${inner}</div>`;

    if (kind === "bool") {
        return wrap(`<label class="check-line"><input type="checkbox" class="switch" ${common} ${value ? "checked" : ""}> <span>${esc(label)}</span></label>${hintHtml}${errHtml}`);
    }

    let control;
    if (kind === "select") {
        const options = choices.map(c => (Array.isArray(c) ? c : [c, c]));
        if (value !== null && value !== undefined && value !== "" && !options.some(([v]) => v === value)) options.push([value, value]);
        control = `<select class="input" ${common}>${options.map(([v, text]) => `<option value="${esc(v)}" ${v === value ? "selected" : ""}>${esc(text)}</option>`).join("")}</select>`;
    } else if (kind === "textarea" || kind === "lines" || kind === "params") {
        control = `<textarea class="input mono" rows="${kind === "textarea" ? 5 : 3}" ${common} spellcheck="false" ${placeholder ? `placeholder="${esc(placeholder)}"` : ""}>${esc(value ?? "")}</textarea>`;
    } else {
        const type = kind === "password" ? "password" : "text";
        control = `<input class="input" type="${type}" ${common} value="${esc(value ?? "")}" ${kind === "number" ? `inputmode="numeric"` : ""} ${placeholder ? `placeholder="${esc(placeholder)}"` : ""} ${list ? `list="${list}"` : ""} ${type === "password" ? `autocomplete="new-password"` : `autocomplete="off" spellcheck="false"`}>`;
    }
    return wrap(`<label for="${id}">${esc(label)}</label>${control}${hintHtml}${errHtml}`);
}

/** Radio buttons for an access mode, as one fieldset that carries the field. */
function modeHtml(prefix, field, legend, value, modes, disabled) {
    const id = inputId(prefix, field);
    return `
        <fieldset class="field wide" data-field="${esc(field)}" aria-describedby="${id}-error">
            <legend>${esc(legend)}</legend>
            <div class="radio-row">${modes.map(m => `<label><input type="radio" name="${id}" value="${m}" ${m === value ? "checked" : ""} ${disabled ? "disabled" : ""}> ${esc(MODE_LABELS[m])}</label>`).join("")}</div>
            <p class="err" id="${id}-error" role="alert"></p>
        </fieldset>`;
}

function splitList(text) {
    return text.split(/[\s,]+/).filter(item => item !== "");
}

/** Reads a whole number from an input, noting a client-side error by request field when it isn't one. */
function readNumber(control, field, errors, { optional = false } = {}) {
    const text = control?.value.trim() ?? "";
    if (text === "" && optional) return null;
    if (!/^-?\d+$/.test(text)) {
        errors[field] = [text === "" ? "Required." : "Enter a whole number."];
        return null;
    }
    return Number(text);
}

// ---------- Access ----------

/** What the user may do to the zone, from their section flags and the zone's grants (null when unreadable). */
function rightsOf(me, grants) {
    const section = me.permissions.zones ?? {};
    const zone = flag => grants !== null && holdsOnZone(grants, me, flag);
    return {
        modify: section.modify === true && zone("modify"),
        remove: section.delete === true && zone("delete"),
        manage: section.modify === true && zone("delete"),
        create: section.modify === true,
    };
}

function copies(zone) {
    return zone.type === "secondary" || zone.type === "stub";
}

/** The attributes of a control the user can't use, pointing at the notice that says why. */
function lockedAttrs(locked) {
    return locked ? `disabled aria-describedby="${ZONE_WHY}"` : "";
}

// ---------- Page ----------

let view = null;
let watching = false;

/** Draws the page for the URL. Called on every change of URL while the page is showing. */
export function renderZones(main, { page, route, me }) {
    if (!watching) {
        watching = true;
        // A sheet belongs to this page, so it closes when the browser goes to another one.
        onNavigate(() => {
            if (parseRoute(location.pathname)?.page !== "zones") closeRecordSheet();
        });
    }

    if (view === null || !main.contains(view.root)) {
        main.innerHTML = `
            <div class="zones-page">
                <div class="page-head">
                    <div><h1 tabindex="-1">${esc(page.title)}</h1><p>${esc(page.blurb)}</p></div>
                    <div class="actions">${me.permissions.zones?.modify === true ? `<button class="btn primary" type="button" id="new-zone">Add zone</button>` : buttonHtml("new-zone", "Add zone", { cls: "primary", why: WHY.create })}</div>
                </div>
                <div class="zones-layout">
                    <div class="panel zone-list">
                        <div class="zl-tools">
                            <label class="sr-only" for="zone-filter">Filter zones</label>
                            <input class="input" id="zone-filter" type="search" placeholder="Filter zones" autocomplete="off" spellcheck="false">
                        </div>
                        <nav id="zone-items" aria-label="Zones"><div class="empty">Loading…</div></nav>
                    </div>
                    <section class="panel zone-main" id="zone-main"></section>
                </div>
            </div>`;
        view = {
            main, root: main.querySelector(".zones-page"), me,
            zones: null, listGen: 0,
            zoneName: null, zone: null, grants: null, zoneGen: 0, headKey: null,
            tab: null, tabKey: null, tabData: null, tabGen: 0,
        };
        const filter = view.root.querySelector("#zone-filter");
        filter.addEventListener("input", () => navigate(urlWith({ q: filter.value.trim() }), { replace: true }));
        view.root.querySelector("#new-zone:not([disabled])")?.addEventListener("click", () => openNewZone());
    }

    view.me = me;
    const zoneName = route.rest[0]?.toLowerCase().replace(/\.$/, "") ?? null;
    const tab = route.rest.length <= 2 ? TABS.find(t => t.path === (route.rest[1] ?? "")) : undefined;
    showList(view, zoneName);
    showZone(view, zoneName, tab);
}

// ---------- Zone list ----------

async function showList(v, current = v.zoneName) {
    const filter = v.root.querySelector("#zone-filter");
    const q = param("q");
    if (document.activeElement !== filter && filter.value.trim() !== q) filter.value = q;

    if (v.zones === null) {
        const gen = ++v.listGen;
        try {
            const zones = (await api.get("/zones")).items;
            if (gen !== v.listGen) return;
            v.zones = zones;
        } catch (error) {
            if (gen !== v.listGen) return;
            v.root.querySelector("#zone-items").innerHTML = `<div class="empty"><strong>This didn't load</strong>${esc(errorText(error))}</div>`;
            return;
        }
    }

    const words = q.toLowerCase().split(/\s+/).filter(w => w !== "");
    const shown = v.zones.filter(z => {
        const text = [z.name, z.type, z.dnssec === "unsigned" ? "" : "signed dnssec", z.enabled ? "" : "disabled off"].join(" ");
        return words.every(w => text.includes(w));
    });
    const items = v.root.querySelector("#zone-items");
    if (v.zones.length === 0) {
        items.innerHTML = `<p class="zl-empty muted">No zones yet.</p>`;
    } else if (shown.length === 0) {
        items.innerHTML = `<p class="zl-empty muted">No zone matches “${esc(q)}”.</p>`;
    } else {
        items.innerHTML = shown.map(z => `
            <a href="${esc(zoneUrl(z.name))}" class="${z.enabled ? "" : "off"}" ${z.name === current ? `aria-current="true"` : ""}>
                <span class="zn">${esc(z.name)}</span>
                <span class="zt">${esc(zoneSummary(z))}</span>
            </a>`).join("");
    }
}

/** A zone's type, signing, and state in a few words. */
function zoneSummary(z) {
    const parts = [ZONE_TYPES[z.type] ?? z.type];
    if (z.dnssec !== "unsigned") parts.push(z.dnssec === "nsec3" ? "signed with NSEC3" : "signed with NSEC");
    if (!z.enabled) parts.push("disabled");
    if (z.sync?.failed) parts.push("refresh failing");
    else if (z.sync?.expired) parts.push("expired");
    return parts.join(", ");
}

/** Loads the zone list again, and the shown zone and tab. */
function reload(v, { list = true } = {}) {
    if (v === null || !v.main.contains(v.root)) return;
    if (list) v.zones = null;
    // The zone's head stays until the new copy differs, so a change doesn't blank the page while it loads.
    v.zone = null;
    v.tabKey = null;
    v.tabData = null;
    showList(v);
    showZone(v, v.zoneName, v.tab);
}

// ---------- One zone ----------

async function showZone(v, zoneName, tab) {
    const main = v.root.querySelector("#zone-main");
    if (zoneName !== v.zoneName) {
        v.zoneName = zoneName;
        v.zone = null;
        v.grants = null;
        v.headKey = null;
        v.tabKey = null;
        v.tabData = null;
        closeRecordSheet();
    }
    v.tab = tab;

    if (zoneName === null) {
        closeRecordSheet();
        main.innerHTML = `<div class="empty"><strong>Pick a zone</strong>Choose a zone on the left to see its records and settings.</div>`;
        return;
    }
    if (tab === undefined) {
        closeRecordSheet();
        main.innerHTML = `<div class="empty"><strong>Nothing is here</strong>There's no tab at this address.<br><a class="btn" href="${esc(zoneUrl(zoneName))}">Go to the records</a></div>`;
        v.headKey = null;
        return;
    }

    if (v.zone === null) {
        const gen = ++v.zoneGen;
        if (v.headKey === null) main.innerHTML = `<div class="empty">Loading…</div>`;
        try {
            const [zone, grants] = await Promise.all([
                api.get(zonePath(zoneName)),
                v.me.permissions.zones?.modify === true ? api.get(zonePath(zoneName) + "/permissions").catch(() => null) : Promise.resolve(null),
            ]);
            if (gen !== v.zoneGen) return;
            v.zone = zone;
            v.grants = grants;
            v.headKey = null;
        } catch (error) {
            if (gen !== v.zoneGen) return;
            closeRecordSheet();
            v.headKey = null;
            const forbidden = error instanceof ApiError && error.code === "forbidden";
            main.innerHTML = forbidden
                ? `<div class="empty"><strong>Can't show ${esc(zoneName)}</strong>Either there's no zone by that name, or your account can't view it.</div>`
                : `<div class="empty"><strong>This didn't load</strong>${esc(errorText(error))}<br><button class="btn" type="button" id="zone-retry">Try again</button></div>`;
            main.querySelector("#zone-retry")?.addEventListener("click", () => reload(v));
            return;
        }
    }

    const headKey = JSON.stringify([v.zone, v.grants, tab.id]);
    if (v.headKey !== headKey) {
        v.headKey = headKey;
        drawZone(v, main, tab);
        v.tabKey = null;
    }

    const views = TAB_VIEWS[tab.id];
    const key = views.key(v);
    const body = main.querySelector("#zone-tab");
    if (v.tabKey !== key) {
        v.tabKey = key;
        const gen = ++v.tabGen;
        if (v.tabData === null || v.tabData.tab !== tab.id || views.reloadsOnKey === true) {
            body.querySelector(".tab-loading")?.removeAttribute("hidden");
            try {
                const data = await views.load(v);
                if (gen !== v.tabGen) return;
                v.tabData = { tab: tab.id, ...data };
            } catch (error) {
                if (gen !== v.tabGen) return;
                closeRecordSheet();
                body.innerHTML = `<div class="empty"><strong>This didn't load</strong>${esc(errorText(error))}<br><button class="btn" type="button" id="tab-retry">Try again</button></div>`;
                body.querySelector("#tab-retry").addEventListener("click", () => reload(v, { list: false }));
                return;
            }
        }
        views.draw(v, body);
    }
    syncRecordSheet(v);
}

function drawZone(v, main, tab) {
    const z = v.zone;
    const r = rightsOf(v.me, v.grants);
    const canSeeAccess = v.me.permissions.administration?.view === true;
    const sync = z.sync;
    const chips = [
        `<span class="chip">${esc(ZONE_TYPES[z.type] ?? z.type)}</span>`,
        z.dnssec !== "unsigned" ? `<span class="chip good">Signed, ${z.dnssec === "nsec3" ? "NSEC3" : "NSEC"}</span>` : "",
        z.enabled ? "" : `<span class="chip blocked">Disabled</span>`,
        sync?.failed ? `<span class="chip blocked">Last refresh failed</span>` : "",
        sync?.expired ? `<span class="chip blocked">Expired</span>` : "",
        sync?.validationFailed ? `<span class="chip blocked">ZONEMD check failed</span>` : "",
    ].filter(c => c !== "").join(" ");
    const facts = [
        z.serial > 0 ? `Serial ${z.serial}` : "",
        z.lastModifiedAt ? `changed ${formatAgo(z.lastModifiedAt)}` : "",
        z.expiresAt ? `copy expires ${new Date(z.expiresAt).toLocaleString()}` : "",
        sync && sync.primaryServers.length ? `from ${sync.primaryServers.join(", ")}` : "",
    ].filter(t => t !== "").join(", ");

    const reasons = [];
    if (!r.modify) reasons.push(WHY.modify);
    else if (copies(z)) reasons.push(WHY.copies);
    if (!r.manage) reasons.push(WHY.manage);
    if (!r.remove) reasons.push(WHY.remove);
    if (!r.create) reasons.push(WHY.create);
    if (!canSeeAccess) reasons.push(WHY.access);

    const conversions = CONVERSIONS[z.type] ?? [];
    main.innerHTML = `
        <div class="zone-head">
            <div class="zone-title">
                <h2>${esc(z.name)}</h2>
                <div class="zone-chips">${chips}</div>
                ${facts ? `<p class="muted">${esc(facts.charAt(0).toUpperCase() + facts.slice(1))}.</p>` : ""}
                ${z.notifyFailed.length ? `<p class="muted">The last NOTIFY didn't reach ${esc(z.notifyFailed.join(", "))}.</p>` : ""}
            </div>
            <div class="zone-actions">
                <label class="zone-switch"><input type="checkbox" class="switch" id="zone-enabled" ${z.enabled ? "checked" : ""} ${lockedAttrs(!r.modify)}> Answering</label>
                ${copies(z) ? `<button class="btn small" type="button" id="zone-resync" ${lockedAttrs(!r.modify)}>Resync</button>` : ""}
                ${z.type === "primary" || z.type === "forwarder" ? `<button class="btn small" type="button" id="zone-clone" ${lockedAttrs(!r.create)}>Clone</button>` : ""}
                ${conversions.length ? `<button class="btn small" type="button" id="zone-convert" ${lockedAttrs(!r.remove)}>Convert</button>` : ""}
                <a class="btn small" href="${esc(apiUrl(zonePath(z.name) + "/file"))}" download="${esc(z.name)}.zone">Export</a>
                ${canSeeAccess ? `<a class="btn small" href="/console/users/zones?zone=${encodeURIComponent(z.name)}">Access</a>` : `<button class="btn small" type="button" ${lockedAttrs(true)}>Access</button>`}
                <button class="btn small bad" type="button" id="zone-delete" ${lockedAttrs(!r.remove)}>Delete</button>
            </div>
        </div>
        ${reasons.length ? `<p class="notice zone-why" id="${ZONE_WHY}">${reasons.map(esc).join(" ")}</p>` : ""}
        <nav class="tabs zone-tabs" aria-label="${esc(z.name)}">${TABS.map(t => `<a href="${esc(zoneUrl(z.name, t.id))}" data-tab="${t.id}" ${t.id === tab.id ? `aria-current="true"` : ""}>${esc(t.label)}</a>`).join("")}</nav>
        <div class="zone-tab" id="zone-tab"><p class="muted tab-loading">Loading…</p></div>`;

    // Switching tabs replaces the history entry, like a filter.
    main.querySelector(".zone-tabs").addEventListener("click", event => {
        const link = event.target instanceof Element ? event.target.closest("a[data-tab]") : null;
        if (link === null || event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return;
        event.preventDefault();
        navigate(link.getAttribute("href"), { replace: true });
    });

    main.querySelector("#zone-enabled:not([disabled])")?.addEventListener("change", async event => {
        const enabled = event.target.checked;
        try {
            await api.patch(zonePath(z.name), { enabled });
            undoToast(`${z.name} ${enabled ? "is answering again" : "stopped answering; queries for it are resolved elsewhere"}.`, () => api.patch(zonePath(z.name), { enabled: !enabled }), () => reload(view));
            reload(v);
        } catch (error) {
            event.target.checked = !enabled;
            fail(error);
        }
    });
    main.querySelector("#zone-resync:not([disabled])")?.addEventListener("click", async () => {
        try {
            await api.post(zonePath(z.name) + "/resync");
            toast(`${z.name} is being fetched again from its primary.`);
            setTimeout(() => reload(v), 2000);
        } catch (error) {
            fail(error);
        }
    });
    main.querySelector("#zone-clone:not([disabled])")?.addEventListener("click", () => openClone(z));
    main.querySelector("#zone-convert:not([disabled])")?.addEventListener("click", () => openConvert(z));
    main.querySelector("#zone-delete:not([disabled])")?.addEventListener("click", async () => {
        const ok = await confirmDialog({
            title: `Delete ${z.name}?`,
            text: "Its records, options, keys, and grants are deleted with it, and queries for it are resolved elsewhere. This can't be undone.",
            confirmLabel: "Delete zone",
        });
        if (!ok) return;
        try {
            await api.delete(zonePath(z.name));
            toast(`Deleted ${z.name}.`);
            if (view !== null) view.zones = null;
            navigate(zoneUrl(null));
        } catch (error) {
            fail(error);
        }
    });
}

function fail(error) {
    toast(errorText(error), { level: "error" });
}

// ---------- Records tab ----------

const recordsView = {
    key: () => ["name", "type", "dnssec", "cursor"].map(k => param(k)).join("|"),

    reloadsOnKey: true,

    async load(v) {
        const query = new URLSearchParams();
        for (const key of ["name", "type", "cursor"]) if (param(key)) query.set(key, param(key));
        if (param("dnssec") === "true") query.set("dnssec", "true");
        query.set("limit", "100");
        const page = await api.get(zonePath(v.zone.name) + "/records?" + query);
        return { page };
    },

    draw(v, body) {
        const z = v.zone;
        const r = rightsOf(v.me, v.grants);
        const editable = r.modify && !copies(z);
        const page = v.tabData.page;
        const type = param("type");
        const types = FILTER_TYPES.includes(type) || !type ? FILTER_TYPES : [...FILTER_TYPES, type];
        const filtered = param("name") || type;

        body.innerHTML = `
            <form class="zone-tools" id="record-filter" novalidate>
                <label class="sr-only" for="rf-name">Name</label>
                <input class="input" type="search" id="rf-name" placeholder="Name, such as www or @" value="${esc(param("name"))}" autocomplete="off" spellcheck="false">
                <label class="sr-only" for="rf-type">Type</label>
                <select class="input" id="rf-type"><option value="">All types</option>${types.map(t => `<option ${t === type ? "selected" : ""}>${esc(t)}</option>`).join("")}</select>
                <button class="btn" type="submit">Filter</button>
                ${filtered ? `<a class="btn quiet" href="${esc(urlWith({ name: null, type: null, cursor: null }))}" data-replace>Clear</a>` : ""}
                <label class="zone-switch"><input type="checkbox" class="switch" id="rf-dnssec" ${param("dnssec") === "true" ? "checked" : ""}> DNSSEC records</label>
                ${editable ? `<a class="btn primary" href="${esc(urlWith({ record: "new" }))}">Add record</a>` : `<button class="btn primary" type="button" ${lockedAttrs(true)}>Add record</button>`}
            </form>
            ${page.items.length === 0
                ? `<div class="empty"><strong>No records</strong>${filtered ? "Nothing matches this filter." : "This zone has no records yet."}</div>`
                : `<table class="table records">
                    <thead><tr><th>Name</th><th>Type</th><th class="num">TTL</th><th>Value</th><th><span class="sr-only">Actions</span></th></tr></thead>
                    <tbody>${page.items.map(rec => recordRowHtml(v, rec, r, editable)).join("")}</tbody>
                </table>`}
            <div class="pager">
                ${param("cursor") ? `<a class="btn small quiet" href="${esc(urlWith({ cursor: null }))}">First page</a>` : ""}
                ${page.nextCursor ? `<a class="btn small" href="${esc(urlWith({ cursor: page.nextCursor }))}">Next page</a>` : ""}
            </div>`;

        const form = body.querySelector("#record-filter");
        form.addEventListener("submit", event => {
            event.preventDefault();
            navigate(urlWith({ name: form.querySelector("#rf-name").value.trim(), type: form.querySelector("#rf-type").value, cursor: null, record: null }), { replace: true });
        });
        form.querySelector("#rf-type").addEventListener("change", () => form.requestSubmit());
        form.querySelector("#rf-dnssec").addEventListener("change", event => {
            navigate(urlWith({ dnssec: event.target.checked ? "true" : null, cursor: null, record: null }), { replace: true });
        });
        form.querySelector("a[data-replace]")?.addEventListener("click", event => {
            event.preventDefault();
            navigate(event.currentTarget.getAttribute("href"), { replace: true });
        });

        body.querySelector("tbody")?.addEventListener("click", event => {
            const button = event.target instanceof Element ? event.target.closest("button[data-act]") : null;
            if (button === null || button.disabled) return;
            const record = page.items.find(rec => rec.id === button.dataset.id);
            if (record === undefined) return;
            if (button.dataset.act === "toggle") toggleRecord(v, record);
            else if (button.dataset.act === "delete") deleteRecord(v, record);
        });
    },
};

function recordRowHtml(v, rec, r, editable) {
    const zone = v.zone.name;
    const name = rec.name === "@" ? `<span class="apex">${esc(zone)}</span>` : `${esc(rec.name)}<span class="apex">.${esc(zone)}</span>`;
    const signing = SIGNING_TYPES.includes(rec.type);
    const changeable = editable && !signing;
    const notes = [
        rec.enabled ? "" : `<span class="chip">Off</span>`,
        rec.expirySeconds ? `<span class="chip brass">Deleted ${esc(durationText(rec.expirySeconds))} after its last change</span>` : "",
    ].filter(n => n !== "").join(" ");
    const actions = [`<a class="btn small quiet" href="${esc(urlWith({ record: rec.id }))}">${changeable ? "Edit" : "View"}</a>`];
    if (!signing && rec.type !== "SOA" && !copies(v.zone)) {
        actions.push(`<button class="btn small quiet" type="button" data-act="toggle" data-id="${esc(rec.id)}" ${lockedAttrs(!r.modify)}>${rec.enabled ? "Turn off" : "Turn on"}</button>`);
        actions.push(`<button class="btn small quiet bad" type="button" data-act="delete" data-id="${esc(rec.id)}" ${lockedAttrs(!r.remove)}>Delete</button>`);
    }
    return `
        <tr class="${rec.enabled ? "" : "off"}">
            <td class="rname">${name}</td>
            <td class="type">${esc(rec.type)}</td>
            <td class="num muted">${rec.type === "FWD" ? "" : rec.ttl}</td>
            <td class="data">${esc(dataText(rec))}${rec.comment ? `<div class="comment">${esc(rec.comment)}</div>` : ""}${notes ? `<div class="rec-notes">${notes}</div>` : ""}</td>
            <td><div class="row-actions">${actions.join("")}</div></td>
        </tr>`;
}

function durationText(seconds) {
    const match = EXPIRY.find(([value]) => value === String(seconds));
    if (match) return match[1];
    if (seconds % 86400 === 0) return `${seconds / 86400} days`;
    if (seconds % 3600 === 0) return `${seconds / 3600} hours`;
    return `${seconds} seconds`;
}

/** A record's data on one line, close to how a zone file writes it. */
function dataText(rec) {
    const d = rec.data ?? {};
    const quote = text => JSON.stringify(text);
    switch (rec.type) {
        case "A": case "AAAA": return d.address;
        case "NS": return d.nameServer + (d.glue?.length ? ` (glue ${d.glue.join(", ")})` : "");
        case "CNAME": case "DNAME": case "ANAME": case "PTR": return d.target;
        case "MX": return `${d.preference} ${d.exchange}`;
        case "TXT": return d.strings.map(quote).join(" ");
        case "CAA": return `${d.flags} ${d.tag} ${quote(d.value)}`;
        case "HINFO": return `${quote(d.cpu)} ${quote(d.os)}`;
        case "URI": return `${d.priority} ${d.weight} ${quote(d.uri)}`;
        case "SVCB": case "HTTPS": {
            const params = Object.entries(d.params ?? {}).map(([k, value]) => (value === "" ? k : `${k}=${value}`));
            const auto = [d.autoIpv4Hint ? "IPv4" : "", d.autoIpv6Hint ? "IPv6" : ""].filter(a => a).join(" and ");
            return [d.priority, d.target, ...params].join(" ") + (auto ? ` (automatic ${auto} hints)` : "");
        }
        case "FWD": {
            const proxy = d.proxy?.type === "http" || d.proxy?.type === "socks5" ? `, through ${d.proxy.type} proxy ${d.proxy.address}:${d.proxy.port}` : "";
            return `${d.address} over ${d.protocol.toUpperCase()}, priority ${d.priority}${d.dnssecValidation ? ", validating DNSSEC" : ""}${proxy}`;
        }
        case "APP": return `${d.app}: ${d.class}${d.data ? " " + d.data : ""}`;
        case "DNSKEY": return `${d.flags} ${d.protocol} ${d.algorithm} key tag ${d.keyTag}`;
        case "RRSIG": return `${d.typeCovered} ${d.algorithm} key tag ${d.keyTag}, signed by ${d.signer}, expires ${new Date(d.expiresAt).toLocaleDateString()}`;
        default:
            return Object.values(d).map(value => {
                if (value === null || typeof value === "boolean") return "";
                if (Array.isArray(value)) return value.join(", ");
                if (typeof value === "object") return Object.entries(value).map(([k, x]) => `${k}=${x}`).join(" ");
                return String(value);
            }).filter(t => t !== "").join(" ");
    }
}

async function toggleRecord(v, rec) {
    const enabled = !rec.enabled;
    const path = zonePath(v.zone.name) + "/records/" + encodeURIComponent(rec.id);
    try {
        await api.patch(path, { enabled });
        const what = `${fullName(rec.name, v.zone.name)} ${rec.type}`;
        undoToast(`Turned ${what} ${enabled ? "on" : "off"}.`, () => api.patch(path, { enabled: !enabled }), () => reload(view, { list: false }));
        reload(v, { list: false });
    } catch (error) {
        fail(error);
    }
}

async function deleteRecord(v, rec) {
    const what = `${fullName(rec.name, v.zone.name)} ${rec.type}`;
    const reverse = rec.type === "A" || rec.type === "AAAA" ? " A PTR record pointing back at this name goes too, where you may delete in the reverse zone." : "";
    const ok = await confirmDialog({
        title: `Delete the ${rec.type} record?`,
        text: `${what} ${dataText(rec)} is deleted.${reverse}`,
        confirmLabel: "Delete record",
    });
    if (!ok) return false;
    try {
        await api.delete(zonePath(v.zone.name) + "/records/" + encodeURIComponent(rec.id));
        toast(`Deleted ${what}.`);
        if (param("record")) navigate(urlWith({ record: null }), { replace: true });
        reload(v, { list: false });
        return true;
    } catch (error) {
        fail(error);
        return false;
    }
}

// ---------- Record sheet ----------

function closeRecordSheet() {
    const open = document.getElementById(RECORD_SHEET);
    if (open !== null) {
        open.dataset.closing = "page";
        open.close();
    }
}

/** Opens, keeps, or closes the record sheet to match the URL's `record`. */
function syncRecordSheet(v) {
    const wanted = v.tab?.id === "records" && v.tabData?.tab === "records" ? param("record") : "";
    const existing = document.getElementById(RECORD_SHEET);
    if (existing !== null && existing.open && existing.dataset.key === wanted) return;
    if (existing !== null) {
        existing.dataset.closing = "page";
        // A sheet that just closed stays in the page until its close event removes it.
        if (wanted || !existing.open) existing.remove();
        else existing.close();
    }
    if (!wanted) return;

    if (wanted === "new") {
        openRecordSheet(v, null);
        return;
    }
    const record = v.tabData.page.items.find(rec => rec.id === wanted);
    if (record === undefined) {
        toast("That record changed or isn't on this page. Open it again from the list.", { level: "warning" });
        navigate(urlWith({ record: null }), { replace: true });
        return;
    }
    openRecordSheet(v, record);
}

let appsCache = null;

/** Installed apps and their record classes, for the APP record's suggestions. Empty without apps: view. */
async function loadApps() {
    appsCache ??= api.get("/apps").then(r => r.items, () => []);
    return appsCache;
}

function openRecordSheet(v, record) {
    const z = v.zone;
    const r = rightsOf(v.me, v.grants);
    const signing = record !== null && SIGNING_TYPES.includes(record.type);
    const editable = r.modify && !copies(z) && !signing;
    const isNew = record === null;
    const startType = isNew ? "A" : record.type;
    const known = isNew || record.type in FIELDS;
    const typeChoices = ADD_TYPES.filter(t => t !== "FWD" || z.type === "forwarder");
    const title = isNew ? "Add record" : `${editable ? "Edit" : ""} ${record.type} record`.trim();
    const expiry = record?.expirySeconds ? String(record.expirySeconds) : "";
    const expiryChoices = EXPIRY.some(([value]) => value === expiry) ? EXPIRY : [...EXPIRY, [expiry, durationText(record.expirySeconds)]];

    const dialog = sheet(
        RECORD_SHEET,
        title,
        `
        ${editable ? "" : `<p class="notice">${esc(signing ? "Signing makes this record; it changes only with the zone's keys." : copies(z) ? WHY.copies : WHY.modify)}</p>`}
        <div class="rec-fields">
            ${controlHtml("zr", "name", "Name", record?.name ?? "", { placeholder: "@ for the zone itself", hint: "", disabled: !editable })}
            <div class="field">
                <label for="zr-type">Type</label>
                <select class="input" id="zr-type" data-field="type" aria-describedby="zr-type-error" ${isNew ? "" : "disabled"}>
                    ${isNew
                        ? typeChoices.map(t => `<option ${t === startType ? "selected" : ""}>${t}</option>`).join("") + `<option value="${OTHER_TYPE}">Another type…</option>`
                        : `<option>${esc(record.type)}</option>`}
                </select>
                <p class="err" id="zr-type-error" role="alert"></p>
            </div>
            ${controlHtml("zr", "otherType", "Type name", "", { placeholder: "APL or TYPE65400", hidden: true, disabled: !editable })}
            ${controlHtml("zr", "ttl", "TTL (seconds)", record?.ttl ?? "", { kind: "number", placeholder: "Server default", disabled: !editable })}
            ${controlHtml("zr", "expirySeconds", "Delete automatically", expiry, { kind: "select", choices: expiryChoices, hint: "Counted from the record's last change.", disabled: !editable })}
        </div>
        <p class="hint muted" id="zr-fqdn"></p>
        <div class="rec-fields" id="zr-data"></div>
        ${controlHtml("zr", "comment", "Comment", record?.comment ?? "", { placeholder: "Why this record exists", wide: true, disabled: !editable })}
        ${controlHtml("zr", "enabled", "Answer with this record", record?.enabled ?? true, { kind: "bool", disabled: !editable })}
        ${controlHtml("zr", "ptr", "Also point the address back at this name (PTR)", false, { kind: "bool", hint: isNew ? "Makes the reverse zone when none covers the address." : "Deletes the PTR records at the old address and points the new one at this name, making the reverse zone when none covers it.", disabled: !editable })}
        <datalist id="zr-apps"></datalist><datalist id="zr-classes"></datalist>
        <p class="err" id="zr-error" role="alert"></p>`,
        `${!isNew && record.type !== "SOA" && !signing && !copies(z) ? buttonHtml("zr-delete", "Delete record", { cls: "bad footer-start", why: r.remove ? null : WHY.remove }) : ""}
         <button class="btn quiet" type="button" data-close>${editable ? "Cancel" : "Close"}</button>
         ${editable ? `<button class="btn primary" type="submit" id="zr-save">${isNew ? "Add record" : "Save record"}</button>` : ""}`
    );
    dialog.dataset.key = isNew ? "new" : record.id;

    const typeSelect = dialog.querySelector("#zr-type");
    const nameInput = dialog.querySelector("#zr-name");
    const currentType = () => (typeSelect.value === OTHER_TYPE ? dialog.querySelector("#zr-otherType").value.trim().toUpperCase() : typeSelect.value);

    const showFqdn = () => {
        const name = nameInput.value.trim();
        dialog.querySelector("#zr-fqdn").textContent = name ? `Full name: ${name.endsWith(".") ? name.slice(0, -1) : fullName(name, z.name)}` : "";
    };
    const showType = () => {
        const type = typeSelect.value === OTHER_TYPE ? OTHER_TYPE : typeSelect.value;
        const specs = signing ? Object.keys(record.data).map(k => f(k, k)) : type === OTHER_TYPE || !known ? OTHER_FIELDS : fieldsOf(type);
        const data = !isNew && type === record.type ? record.data : null;
        dialog.querySelector("#zr-data").innerHTML = specs.map(spec => dataFieldHtml(spec, data, editable)).join("");
        dialog.querySelector("[data-wrap=otherType]").hidden = type !== OTHER_TYPE;
        dialog.querySelector("[data-wrap=ttl]").hidden = type === "FWD";
        const soa = type === "SOA";
        dialog.querySelector("[data-wrap=expirySeconds]").hidden = soa;
        dialog.querySelector("[data-wrap=enabled]").hidden = soa;
        dialog.querySelector("[data-wrap=ptr]").hidden = type !== "A" && type !== "AAAA";
        wireDataFields(dialog);
        if (type === "APP") fillApps(dialog);
    };
    nameInput.addEventListener("input", showFqdn);
    typeSelect.addEventListener("change", () => {
        clearErrors(dialog);
        showType();
    });
    showType();
    showFqdn();

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        if (!editable) return;
        clearErrors(dialog);
        const type = currentType();
        const errors = {};
        const specs = typeSelect.value === OTHER_TYPE || !known ? OTHER_FIELDS : fieldsOf(type);
        const data = readData(dialog, specs, errors);
        const ttl = readNumber(dialog.querySelector("#zr-ttl"), "ttl", errors, { optional: true });
        if (!type) errors.type = ["Enter a type."];
        if (Object.keys(errors).length) {
            showErrors(dialog, new ApiError(422, { code: "validation-failed", title: "Some fields are invalid.", errors }), "zr-error");
            return;
        }

        const body = {
            name: nameInput.value.trim(),
            type,
            data,
            comment: dialog.querySelector("#zr-comment").value.trim() || null,
        };
        if (type !== "FWD" && ttl !== null) body.ttl = ttl;
        if (type !== "SOA") {
            body.enabled = dialog.querySelector("#zr-enabled").checked;
            const expiryValue = dialog.querySelector("#zr-expirySeconds").value;
            body.expirySeconds = expiryValue ? Number(expiryValue) : null;
        }
        const ptr = (type === "A" || type === "AAAA") && dialog.querySelector("#zr-ptr").checked;
        if (ptr) body.ptr = true;

        const save = dialog.querySelector("#zr-save");
        save.disabled = true;
        const records = zonePath(z.name) + "/records";
        try {
            if (isNew) {
                const added = await api.post(records, body);
                undoToast(`Added ${fullName(added.name, z.name)} ${added.type}${ptr ? " and its PTR record" : ""}.`, () => api.delete(records + "/" + encodeURIComponent(added.id)), () => reload(view, { list: ptr }));
            } else {
                const saved = await api.put(records + "/" + encodeURIComponent(record.id), body);
                const before = recordBody(record, ptr);
                undoToast(`Saved ${fullName(saved.name, z.name)} ${saved.type}.`, () => api.put(records + "/" + encodeURIComponent(saved.id), before), () => reload(view, { list: ptr }));
            }
            dialog.dataset.closing = "page";
            dialog.close();
            navigate(urlWith({ record: null }), { replace: true });
            reload(v, { list: ptr || type === "SOA" });
        } catch (error) {
            save.disabled = false;
            showErrors(dialog, error, "zr-error");
        }
    });

    dialog.querySelector("#zr-delete:not([disabled])")?.addEventListener("click", () => deleteRecord(v, record));

    dialog.addEventListener("close", () => {
        if (dialog.dataset.closing === "page") return;
        if (param("record")) navigate(urlWith({ record: null }), { replace: true });
    });
    showModal(dialog);
    (editable ? (isNew ? nameInput : dialog.querySelector("#zr-data input, #zr-data select, #zr-data textarea")) : dialog.querySelector("[data-close]"))?.focus();
}

/** The body that puts a record back as it was, for Undo. A write-only proxy password is left out, which keeps it. */
function recordBody(record, ptr) {
    const data = structuredClone(record.data);
    if (data?.proxy) delete data.proxy.passwordSet;
    const body = { name: record.name, type: record.type, ttl: record.ttl, data, comment: record.comment };
    if (record.type !== "SOA") {
        body.enabled = record.enabled;
        body.expirySeconds = record.expirySeconds;
    }
    if (ptr) body.ptr = true;
    return body;
}

function valueAt(data, path) {
    return path.split(".").reduce((value, key) => (value === null || value === undefined ? undefined : value[key]), data);
}

function dataFieldHtml(spec, data, editable) {
    let value = data === null ? undefined : valueAt(data, spec.field);
    if (spec.kind === "list") value = (value ?? []).join(", ");
    else if (spec.kind === "lines") value = (value ?? []).join("\n");
    else if (spec.kind === "params") value = Object.entries(value ?? {}).map(([k, x]) => (x === "" ? k : `${k}=${x}`)).join("\n");
    else if (spec.kind === "password") value = "";
    else if (spec.kind === "bool") value = value === true;
    else if (spec.kind === "select" && value === undefined) value = (Array.isArray(spec.choices[0]) ? spec.choices[0][0] : spec.choices[0]);
    let hint = spec.hint ?? "";
    if (spec.kind === "password" && valueAt(data, "proxy.passwordSet")) hint = "A password is set. Leave this empty to keep it.";
    const hidden = spec.proxy === true && !["http", "socks5"].includes(valueAt(data, "proxy.type"));
    return controlHtml("zr", "data." + spec.field, spec.label, value, { ...spec, hint, disabled: !editable, hidden });
}

/** Shows the proxy fields only for a proxy that takes them. */
function wireDataFields(dialog) {
    const proxyType = dialog.querySelector('[data-field="data.proxy.type"]');
    if (proxyType === null) return;
    const show = () => {
        const on = proxyType.value === "http" || proxyType.value === "socks5";
        for (const field of ["address", "port", "username", "password"]) dialog.querySelector(`[data-wrap="data.proxy.${field}"]`).hidden = !on;
    };
    proxyType.addEventListener("change", show);
    show();
}

async function fillApps(dialog) {
    const apps = await loadApps();
    const appInput = dialog.querySelector('[data-field="data.app"]');
    if (appInput === null) return;
    dialog.querySelector("#zr-apps").innerHTML = apps.filter(a => a.recordClasses.length).map(a => `<option value="${esc(a.name)}">`).join("");
    const classes = () => {
        const app = apps.find(a => a.name === appInput.value.trim());
        dialog.querySelector("#zr-classes").innerHTML = (app?.recordClasses ?? []).map(c => `<option value="${esc(c.class)}">${esc(c.description ?? "")}</option>`).join("");
        const dataInput = dialog.querySelector('[data-field="data.data"]');
        const chosen = app?.recordClasses.find(c => c.class === dialog.querySelector('[data-field="data.class"]').value.trim());
        if (dataInput !== null && chosen?.dataTemplate) dataInput.placeholder = chosen.dataTemplate;
    };
    appInput.addEventListener("input", classes);
    dialog.querySelector('[data-field="data.class"]').addEventListener("input", classes);
    classes();
}

/** Reads the type's data fields into the `data` object the API takes. */
function readData(dialog, specs, errors) {
    const data = {};
    for (const spec of specs) {
        const control = dialog.querySelector(`[data-field="data.${CSS.escape(spec.field)}"]`);
        if (control === null || control.closest("[hidden]")) continue;
        const raw = control.value;
        let value;
        if (spec.kind === "number") value = readNumber(control, "data." + spec.field, errors, { optional: spec.optional === true });
        else if (spec.kind === "bool") value = control.checked;
        else if (spec.kind === "list") value = splitList(raw);
        else if (spec.kind === "lines") value = raw.split("\n").filter(line => line !== "");
        else if (spec.kind === "params") {
            value = {};
            for (const line of raw.split("\n").map(l => l.trim()).filter(l => l !== "")) {
                const at = line.indexOf("=");
                if (at < 0) value[line] = "";
                else value[line.slice(0, at).trim()] = line.slice(at + 1).trim();
            }
        } else if (spec.kind === "password") {
            if (raw === "") continue;
            value = raw;
        } else value = spec.kind === "textarea" ? raw : raw.trim();

        const path = spec.field.split(".");
        let target = data;
        for (const key of path.slice(0, -1)) target = target[key] ??= {};
        target[path[path.length - 1]] = value;
    }
    if (data.proxy && !["http", "socks5"].includes(data.proxy.type)) data.proxy = { type: data.proxy.type, address: null, port: null, username: null };
    return data;
}

// ---------- Options tab ----------

const optionsView = {
    key: v => v.zone.name,

    async load(v) {
        return { options: await api.get(zonePath(v.zone.name) + "/options") };
    },

    draw(v, body) {
        const z = v.zone;
        const o = v.tabData.options;
        const r = rightsOf(v.me, v.grants);
        const locked = !r.manage;
        const keys = o.tsigKeyNames;
        const nsModes = modes => (z.type === "stub" || z.type === "forwarder" ? modes.filter(m => !m.startsWith("zoneNameServers")) : modes);
        const listHidden = mode => !(mode === "listed" || mode === "zoneNameServersAndListed");
        const keyOptions = (value, none) => [["", none], ...keys.map(k => [k, k])].concat(value && !keys.includes(value) ? [[value, value]] : []);

        const sections = [];
        sections.push(`
            <section class="opt-group">
                <h3>Who may query</h3>
                ${modeHtml("zo", "queryAccess.mode", "Answer queries for this zone from", o.queryAccess.mode, nsModes(QUERY_MODES), locked)}
                <div data-list-for="queryAccess.mode" ${listHidden(o.queryAccess.mode) ? "hidden" : ""}>${controlHtml("zo", "queryAccess.networks", "These addresses", o.queryAccess.networks.join(", "), { kind: "list", wide: true, hint: "Addresses and networks, separated by commas. Start one with ! to refuse it; the first that matches decides.", disabled: locked })}</div>
            </section>`);
        if (o.transfer) {
            sections.push(`
                <section class="opt-group">
                    <h3>Zone transfer</h3>
                    ${modeHtml("zo", "transfer.mode", "Allow zone transfer to", o.transfer.mode, nsModes(TRANSFER_MODES), locked)}
                    <div data-list-for="transfer.mode" ${listHidden(o.transfer.mode) ? "hidden" : ""}>${controlHtml("zo", "transfer.networks", "These addresses", o.transfer.networks.join(", "), { kind: "list", wide: true, disabled: locked })}</div>
                    <fieldset class="field wide" data-field="transfer.tsigKeys" aria-describedby="zo-transfer-tsigKeys-error">
                        <legend>Require one of these TSIG keys</legend>
                        ${keys.length || o.transfer.tsigKeys.length
                            ? `<div class="check-list">${[...new Set([...keys, ...o.transfer.tsigKeys])].map(k => `<label class="check"><input type="checkbox" name="zo-tsig" value="${esc(k)}" ${o.transfer.tsigKeys.includes(k) ? "checked" : ""} ${locked ? "disabled" : ""}><span><b>${esc(k)}</b></span></label>`).join("")}</div><span class="hint">None checked means no key is needed.</span>`
                            : `<span class="hint">The server has no TSIG keys. Add them under Settings, TSIG keys.</span>`}
                        <p class="err" id="zo-transfer-tsigKeys-error" role="alert"></p>
                    </fieldset>
                </section>`);
        }
        if (o.notify) {
            sections.push(`
                <section class="opt-group">
                    <h3>Notify secondaries of changes</h3>
                    ${modeHtml("zo", "notify.mode", "Send NOTIFY to", o.notify.mode, nsModes(NOTIFY_MODES), locked)}
                    <div data-list-for="notify.mode" ${listHidden(o.notify.mode) ? "hidden" : ""}>${controlHtml("zo", "notify.servers", "These servers", o.notify.servers.join(", "), { kind: "list", wide: true, hint: "IP addresses, separated by commas.", disabled: locked })}</div>
                </section>`);
        }
        if (o.updates) {
            const updateModes = z.type === "secondary" || z.type === "forwarder" ? TRANSFER_MODES.filter(m => !m.startsWith("zoneNameServers")) : TRANSFER_MODES;
            sections.push(`
                <section class="opt-group">
                    <h3>Dynamic updates</h3>
                    <p class="muted">Lets tools such as DHCP servers and certbot change records with RFC 2136 updates.</p>
                    ${modeHtml("zo", "updates.mode", "Accept updates from", o.updates.mode, updateModes, locked)}
                    <div data-list-for="updates.mode" ${listHidden(o.updates.mode) ? "hidden" : ""}>${controlHtml("zo", "updates.networks", "These addresses", o.updates.networks.join(", "), { kind: "list", wide: true, disabled: locked })}</div>
                    ${o.updates.policies === null ? "" : `
                    <div class="field wide" data-field="updates.policies" aria-describedby="zo-policies-error">
                        <span class="field-label">Who may change what</span>
                        <span class="hint">With any rule here, an update must be signed with a rule's TSIG key and change only its names and types. Names are full names in this zone, such as _acme-challenge.home.arpa; *.name covers the names below it.</span>
                        <div class="settings-rows" id="zo-policies">${o.updates.policies.map((p, i) => policyRowHtml(z.name, i, p, keys, locked)).join("")}</div>
                        <p class="err" id="zo-policies-error" role="alert"></p>
                        ${locked ? "" : `<div><button class="btn small" type="button" id="zo-add-policy" ${keys.length ? "" : `disabled aria-describedby="zo-policy-why"`}>Add a rule</button>${keys.length ? "" : `<span class="why" id="zo-policy-why"> Add a TSIG key under Settings first.</span>`}</div>`}
                    </div>`}
                </section>`);
        }
        if (o.primary) {
            const p = o.primary;
            const secondary = z.type === "secondary";
            sections.push(`
                <section class="opt-group">
                    <h3>Primary servers</h3>
                    ${controlHtml("zo", "primary.servers", "Copy from", p.servers.join(", "), { kind: "list", wide: true, hint: secondary ? "Addresses with an optional port, separated by commas. Empty finds them by NS lookup." : "Addresses on port 53, separated by commas. Empty finds them by NS lookup.", disabled: locked })}
                    ${secondary ? `<div class="rec-fields">
                        ${controlHtml("zo", "primary.transferProtocol", "Transfer over", p.transferProtocol, { kind: "select", choices: TRANSFER_PROTOCOLS, disabled: locked })}
                        ${controlHtml("zo", "primary.tsigKey", "Sign transfers with", p.tsigKey ?? "", { kind: "select", choices: keyOptions(p.tsigKey, "No key"), disabled: locked })}
                    </div>
                    ${controlHtml("zo", "primary.validateZone", "Check the copy's ZONEMD digest", p.validateZone, { kind: "bool", disabled: locked })}` : ""}
                </section>`);
        }

        body.innerHTML = `
            <form class="zone-options" id="zone-options" novalidate>
                ${sections.join("")}
                <div class="form-foot">
                    <p class="err" id="zo-error" role="alert"></p>
                    ${buttonHtml("zo-save", "Save options", { cls: "primary", type: "submit", why: locked ? WHY.manage : null })}
                </div>
            </form>`;

        const form = body.querySelector("#zone-options");
        for (const fieldset of form.querySelectorAll('fieldset[data-field$=".mode"]')) {
            fieldset.addEventListener("change", () => {
                const mode = fieldset.querySelector("input:checked")?.value;
                const list = form.querySelector(`[data-list-for="${CSS.escape(fieldset.dataset.field)}"]`);
                if (list !== null) list.hidden = listHidden(mode);
            });
        }
        form.querySelector("#zo-add-policy:not([disabled])")?.addEventListener("click", () => {
            const rows = form.querySelector("#zo-policies");
            rows.insertAdjacentHTML("beforeend", policyRowHtml(z.name, rows.children.length, { tsigKey: keys[0], names: [], types: ["ANY"] }, keys, false));
        });
        form.querySelector("#zo-policies")?.addEventListener("click", event => {
            const button = event.target instanceof Element ? event.target.closest("button[data-remove]") : null;
            if (button !== null) button.closest(".settings-row").remove();
        });

        form.addEventListener("submit", async event => {
            event.preventDefault();
            if (locked) return;
            clearErrors(form);
            const mode = field => form.querySelector(`fieldset[data-field="${field}"] input:checked`)?.value ?? null;
            const list = field => splitList(form.querySelector(`[data-field="${field}"]`)?.value ?? "");
            const request = {
                queryAccess: { mode: mode("queryAccess.mode"), networks: list("queryAccess.networks") },
                transfer: o.transfer ? { mode: mode("transfer.mode"), networks: list("transfer.networks"), tsigKeys: [...form.querySelectorAll("input[name=zo-tsig]:checked")].map(c => c.value) } : null,
                notify: o.notify ? { mode: mode("notify.mode"), servers: list("notify.servers") } : null,
                updates: o.updates ? {
                    mode: mode("updates.mode"),
                    networks: list("updates.networks"),
                    policies: o.updates.policies === null ? null : [...form.querySelectorAll("#zo-policies .settings-row")].map(row => ({
                        tsigKey: row.querySelector("[data-part=tsigKey]").value,
                        names: splitList(row.querySelector("[data-part=names]").value),
                        types: splitList(row.querySelector("[data-part=types]").value.toUpperCase()),
                    })),
                } : null,
                primary: o.primary ? {
                    servers: list("primary.servers"),
                    transferProtocol: z.type === "secondary" ? form.querySelector('[data-field="primary.transferProtocol"]').value : null,
                    tsigKey: z.type === "secondary" ? form.querySelector('[data-field="primary.tsigKey"]').value || null : null,
                    validateZone: z.type === "secondary" ? form.querySelector('[data-field="primary.validateZone"]').checked : null,
                } : null,
            };
            const before = { queryAccess: o.queryAccess, transfer: o.transfer, notify: o.notify, updates: o.updates, primary: o.primary };
            const save = form.querySelector("#zo-save");
            save.disabled = true;
            try {
                await api.put(zonePath(z.name) + "/options", request);
                undoToast(`Saved ${z.name}'s options.`, () => api.put(zonePath(z.name) + "/options", before), () => reload(view, { list: false }));
                reload(v, { list: false });
            } catch (error) {
                save.disabled = false;
                showErrors(form, error, "zo-error");
            }
        });
    },
};

function policyRowHtml(zone, index, policy, keys, locked) {
    const base = `updates.policies[${index}]`;
    const keyChoices = keys.includes(policy.tsigKey) ? keys : [...keys, policy.tsigKey];
    const id = `zo-policy-${index}`;
    return `
        <div class="settings-row policy">
            <select class="input" data-part="tsigKey" data-field="${base}.tsigKey" aria-label="TSIG key" aria-describedby="${id}-error" ${locked ? "disabled" : ""}>${keyChoices.map(k => `<option ${k === policy.tsigKey ? "selected" : ""}>${esc(k)}</option>`).join("")}</select>
            <input class="input" data-part="names" data-field="${base}.names" aria-label="Names" aria-describedby="${id}-error" value="${esc(policy.names.join(", "))}" placeholder="_acme-challenge.${esc(zone)}" autocomplete="off" spellcheck="false" ${locked ? "disabled" : ""}>
            <input class="input" data-part="types" data-field="${base}.types" aria-label="Types" aria-describedby="${id}-error" value="${esc(policy.types.join(", "))}" placeholder="TXT, or ANY" autocomplete="off" spellcheck="false" ${locked ? "disabled" : ""}>
            ${locked ? "" : `<button class="btn small quiet" type="button" data-remove>Remove</button>`}
            <p class="err" id="${id}-error" role="alert"></p>
        </div>`;
}

// ---------- DNSSEC tab ----------

const dnssecView = {
    key: v => v.zone.name,

    async load(v) {
        const dnssec = await api.get(zonePath(v.zone.name) + "/dnssec");
        const ds = dnssec.status === "unsigned" ? null : await api.get(zonePath(v.zone.name) + "/dnssec/ds").catch(() => null);
        return { dnssec, ds };
    },

    draw(v, body) {
        const z = v.zone;
        const r = rightsOf(v.me, v.grants);
        const d = v.tabData.dnssec;
        if (z.type !== "primary") {
            body.innerHTML = `<div class="empty"><strong>Not signed here</strong>Only primary zones are signed on this server. A secondary zone serves whatever signatures its primary made.</div>`;
            return;
        }
        if (d.status === "unsigned") {
            drawSign(v, body, r);
            return;
        }
        drawSigned(v, body, r);
    },
};

function algorithmSelect(prefix, field, value, disabled) {
    return controlHtml(prefix, field, "Algorithm", value, { kind: "select", choices: ALGORITHMS, disabled });
}

function drawSign(v, body, r) {
    const z = v.zone;
    const locked = !r.manage;
    body.innerHTML = `
        <form class="zone-dnssec" id="dnssec-sign" novalidate>
            <p class="muted">Signing lets resolvers prove answers came from this server. The zone's parent then needs a DS record for the key signing key, which this tab shows once the zone is signed.</p>
            <div class="rec-fields">
                ${algorithmSelect("zs", "algorithm", "ECDSAP256SHA256", locked)}
                ${controlHtml("zs", "keySize", "RSA key size (bits)", "2048", { kind: "number", hidden: true, hint: "1024 to 4096.", disabled: locked })}
                ${controlHtml("zs", "proof", "Proof that a name doesn't exist", "nsec", { kind: "select", choices: [["nsec", "NSEC"], ["nsec3", "NSEC3"]], disabled: locked })}
                ${controlHtml("zs", "nsec3Iterations", "NSEC3 iterations", "0", { kind: "number", hidden: true, hint: "0 to 50. 0 is the current advice.", disabled: locked })}
                ${controlHtml("zs", "nsec3SaltLength", "NSEC3 salt length (bytes)", "0", { kind: "number", hidden: true, hint: "0 to 32.", disabled: locked })}
                ${controlHtml("zs", "zskRolloverDays", "Roll the zone signing key every (days)", "30", { kind: "number", hint: "0 to 365; 0 turns automatic rollover off.", disabled: locked })}
                ${controlHtml("zs", "dnskeyTtl", "DNSKEY TTL (seconds)", "3600", { kind: "number", disabled: locked })}
            </div>
            <details class="more">
                <summary>Use your own keys</summary>
                <div class="more-body">
                    ${controlHtml("zs", "kskPem", "Key signing key, PEM", "", { kind: "textarea", wide: true, placeholder: "-----BEGIN PRIVATE KEY-----", disabled: locked })}
                    ${controlHtml("zs", "zskPem", "Zone signing key, PEM", "", { kind: "textarea", wide: true, placeholder: "-----BEGIN PRIVATE KEY-----", disabled: locked })}
                </div>
            </details>
            <div class="form-foot">
                <p class="err" id="zs-error" role="alert"></p>
                ${buttonHtml("zs-sign", "Sign zone", { cls: "primary", type: "submit", why: locked ? WHY.manage : null })}
            </div>
        </form>`;

    const form = body.querySelector("#dnssec-sign");
    const showParts = () => {
        const rsa = form.querySelector("#zs-algorithm").value.startsWith("RSA");
        form.querySelector("[data-wrap=keySize]").hidden = !rsa;
        const nsec3 = form.querySelector("#zs-proof").value === "nsec3";
        form.querySelector("[data-wrap=nsec3Iterations]").hidden = !nsec3;
        form.querySelector("[data-wrap=nsec3SaltLength]").hidden = !nsec3;
    };
    form.addEventListener("change", showParts);
    showParts();

    form.addEventListener("submit", async event => {
        event.preventDefault();
        if (locked) return;
        clearErrors(form);
        const errors = {};
        const algorithm = form.querySelector("#zs-algorithm").value;
        const proof = form.querySelector("#zs-proof").value;
        const request = {
            algorithm,
            proof,
            zskRolloverDays: readNumber(form.querySelector("#zs-zskRolloverDays"), "zskRolloverDays", errors),
            dnskeyTtl: readNumber(form.querySelector("#zs-dnskeyTtl"), "dnskeyTtl", errors),
        };
        if (algorithm.startsWith("RSA")) request.keySize = readNumber(form.querySelector("#zs-keySize"), "keySize", errors);
        if (proof === "nsec3") {
            request.nsec3Iterations = readNumber(form.querySelector("#zs-nsec3Iterations"), "nsec3Iterations", errors);
            request.nsec3SaltLength = readNumber(form.querySelector("#zs-nsec3SaltLength"), "nsec3SaltLength", errors);
        }
        for (const pem of ["kskPem", "zskPem"]) {
            const text = form.querySelector("#zs-" + pem).value.trim();
            if (text) request[pem] = text;
        }
        if (Object.keys(errors).length) {
            showErrors(form, new ApiError(422, { code: "validation-failed", title: "Some fields are invalid.", errors }), "zs-error");
            return;
        }
        const button = form.querySelector("#zs-sign");
        button.disabled = true;
        try {
            await api.post(zonePath(z.name) + "/dnssec/sign", request);
            undoToast(`Signed ${z.name}. Give its DS record to the parent zone to finish the chain.`, () => api.post(zonePath(z.name) + "/dnssec/unsign"), () => reload(view));
            reload(v);
        } catch (error) {
            button.disabled = false;
            showErrors(form, error, "zs-error");
        }
    });
}

const KEY_STATES = { generated: "Generated", published: "Published", ready: "Ready", active: "Active", retired: "Retired", revoked: "Revoked" };

function drawSigned(v, body, r) {
    const z = v.zone;
    const d = v.tabData.dnssec;
    const ds = v.tabData.ds;
    const locked = !r.manage;
    const generated = d.keys.some(k => k.state === "generated");
    const when = iso => (iso ? new Date(iso).toLocaleString() : "");

    const keyRows = d.keys.map(k => {
        const tag = k.keyTag;
        const acts = [];
        if (k.type === "ksk" && k.state === "ready") acts.push(`<button class="btn small" type="button" data-key-act="activate" data-tag="${tag}" ${lockedAttrs(locked)}>Activate</button>`);
        if ((k.state === "ready" || k.state === "active") && !k.retiring) acts.push(`<button class="btn small" type="button" data-key-act="rollover" data-tag="${tag}" ${lockedAttrs(locked)}>Roll over</button>`);
        if ((k.state === "ready" || k.state === "active") && !k.retiring) acts.push(`<button class="btn small quiet bad" type="button" data-key-act="retire" data-tag="${tag}" ${lockedAttrs(locked)}>Retire</button>`);
        if (k.state === "generated") acts.push(`<button class="btn small quiet bad" type="button" data-key-act="delete" data-tag="${tag}" ${lockedAttrs(!r.remove)}>Delete</button>`);
        const next = k.nextRolloverAt ? `Rolls over ${when(k.nextRolloverAt)}` : k.nextStateAt ? `Moves on ${when(k.nextStateAt)}` : "";
        return `
            <tr>
                <td><b>${tag}</b></td>
                <td>${k.type === "ksk" ? "Key signing" : "Zone signing"}</td>
                <td>${esc(k.algorithm)}${k.keySize ? `, ${k.keySize} bits` : ""}</td>
                <td>${esc(KEY_STATES[k.state] ?? k.state)}${k.retiring ? ` <span class="chip">Retiring</span>` : ""}<div class="client-ip">since ${esc(when(k.stateChangedAt))}</div></td>
                <td>${k.type === "zsk"
                    ? `<span class="inline-edit"><label class="sr-only" for="zk-roll-${tag}">Rollover days for key ${tag}</label><input class="input" id="zk-roll-${tag}" data-roll="${tag}" value="${k.rolloverDays}" inputmode="numeric" aria-describedby="zk-roll-${tag}-error" ${locked ? "disabled" : ""}>${locked ? "" : `<button class="btn small quiet" type="button" data-key-act="roll-days" data-tag="${tag}">Set</button>`}</span><p class="err" id="zk-roll-${tag}-error" role="alert"></p>`
                    : `<span class="muted">By hand</span>`}
                    ${next ? `<div class="client-ip">${esc(next)}</div>` : ""}</td>
                <td><div class="key-actions">${acts.join("")}</div></td>
            </tr>`;
    }).join("");

    const dsHtml = ds === null || ds.items.length === 0 ? `<p class="muted">No key signing key is in the DNSKEY set yet.</p>` : ds.items.map(item => `
        <div class="ds-key">
            <p><b>Key ${item.keyTag}</b>, ${esc(item.algorithm)}${item.state ? `, ${esc(KEY_STATES[item.state] ?? item.state)}` : ", no private key on this server"}${item.retiring ? ", retiring" : ""}</p>
            ${item.digests.map((dg, i) => `
                <div class="copy-row">
                    <label class="sr-only" for="ds-${item.keyTag}-${i}">DS record for key ${item.keyTag}, ${esc(dg.digestType)}</label>
                    <input class="input mono" id="ds-${item.keyTag}-${i}" readonly value="${esc(`${z.name}. IN DS ${dg.record}`)}">
                    <button class="btn small" type="button" data-copy="ds-${item.keyTag}-${i}">Copy</button>
                </div>`).join("")}
        </div>`).join("");

    body.innerHTML = `
        <div class="zone-dnssec">
            <section class="opt-group">
                <h3>Proof and timing</h3>
                <form id="dnssec-props" novalidate>
                    <div class="rec-fields">
                        ${controlHtml("zp", "proof", "Proof that a name doesn't exist", d.status, { kind: "select", choices: [["nsec", "NSEC"], ["nsec3", "NSEC3"]], disabled: locked })}
                        ${controlHtml("zp", "dnskeyTtl", "DNSKEY TTL (seconds)", d.dnskeyTtl, { kind: "number", hint: "Changes only once every key is ready or active.", disabled: locked })}
                        ${controlHtml("zp", "nsec3Iterations", "NSEC3 iterations", d.nsec3Iterations ?? 0, { kind: "number", hidden: d.status !== "nsec3", hint: "0 to 50.", disabled: locked })}
                        ${controlHtml("zp", "nsec3SaltLength", "NSEC3 salt length (bytes)", d.nsec3SaltLength ?? 0, { kind: "number", hidden: d.status !== "nsec3", hint: "0 to 32.", disabled: locked })}
                    </div>
                    <div class="form-foot">
                        <p class="err" id="zp-error" role="alert"></p>
                        ${buttonHtml("zp-save", "Save", { cls: "primary", type: "submit", why: locked ? WHY.manage : null })}
                    </div>
                </form>
            </section>
            <section class="opt-group">
                <div class="section-title"><h3>Keys</h3>${generated ? `<button class="btn small" type="button" id="zk-publish" ${lockedAttrs(locked)}>Publish generated keys</button>` : ""}</div>
                <table class="table compact keys">
                    <thead><tr><th>Key tag</th><th>Type</th><th>Algorithm</th><th>State</th><th>Rollover days</th><th><span class="sr-only">Actions</span></th></tr></thead>
                    <tbody>${keyRows}</tbody>
                </table>
                <p class="err" id="zk-error" role="alert"></p>
                <details class="more">
                    <summary>Add a key</summary>
                    <form id="dnssec-add-key" class="more-body" novalidate>
                        <div class="rec-fields">
                            ${controlHtml("za", "type", "Type", "zsk", { kind: "select", choices: [["zsk", "Zone signing key"], ["ksk", "Key signing key"]], disabled: locked })}
                            ${algorithmSelect("za", "algorithm", d.keys[0]?.algorithm ?? "ECDSAP256SHA256", locked)}
                            ${controlHtml("za", "keySize", "RSA key size (bits)", "2048", { kind: "number", hidden: true, disabled: locked })}
                            ${controlHtml("za", "rolloverDays", "Rollover days", "30", { kind: "number", hint: "Zone signing keys only; 0 turns it off.", disabled: locked })}
                        </div>
                        ${controlHtml("za", "pem", "Private key, PEM", "", { kind: "textarea", wide: true, hint: "Leave empty to generate one.", placeholder: "-----BEGIN PRIVATE KEY-----", disabled: locked })}
                        <div class="form-foot">
                            <p class="err" id="za-error" role="alert"></p>
                            ${buttonHtml("za-add", "Add key", { type: "submit", why: locked ? WHY.manage : null })}
                        </div>
                    </form>
                </details>
            </section>
            <section class="opt-group">
                <h3>DS records for the parent zone</h3>
                <p class="muted">Give one of these to whoever runs ${esc(parentOf(z.name))}, such as your registrar. Most take the SHA-256 digest.</p>
                ${dsHtml}
            </section>
            <section class="opt-group danger-zone">
                <h3>Unsign</h3>
                <div class="action-row">
                    <div><b>Remove every signature and key</b><span>Take the DS record out of the parent zone first, or validating resolvers stop answering for this zone.</span></div>
                    ${buttonHtml("zd-unsign", "Unsign zone", { cls: "bad", why: locked ? WHY.manage : null })}
                </div>
            </section>
        </div>`;

    for (const button of body.querySelectorAll("[data-copy]")) wireCopy(button, body.querySelector("#" + button.dataset.copy));

    const props = body.querySelector("#dnssec-props");
    props.querySelector("#zp-proof").addEventListener("change", event => {
        const nsec3 = event.target.value === "nsec3";
        props.querySelector("[data-wrap=nsec3Iterations]").hidden = !nsec3;
        props.querySelector("[data-wrap=nsec3SaltLength]").hidden = !nsec3;
    });
    props.addEventListener("submit", async event => {
        event.preventDefault();
        if (locked) return;
        clearErrors(props);
        const errors = {};
        const proof = props.querySelector("#zp-proof").value;
        const request = {
            proof,
            dnskeyTtl: readNumber(props.querySelector("#zp-dnskeyTtl"), "dnskeyTtl", errors),
            nsec3Iterations: proof === "nsec3" ? readNumber(props.querySelector("#zp-nsec3Iterations"), "nsec3Iterations", errors) : null,
            nsec3SaltLength: proof === "nsec3" ? readNumber(props.querySelector("#zp-nsec3SaltLength"), "nsec3SaltLength", errors) : null,
        };
        if (Object.keys(errors).length) {
            showErrors(props, new ApiError(422, { code: "validation-failed", title: "Some fields are invalid.", errors }), "zp-error");
            return;
        }
        const before = { proof: d.status, dnskeyTtl: d.dnskeyTtl, nsec3Iterations: d.nsec3Iterations, nsec3SaltLength: d.nsec3SaltLength };
        try {
            await api.put(zonePath(z.name) + "/dnssec", request);
            undoToast(`Saved ${z.name}'s DNSSEC settings.`, () => api.put(zonePath(z.name) + "/dnssec", before), () => reload(view));
            reload(v);
        } catch (error) {
            showErrors(props, error, "zp-error");
        }
    });

    const keyPath = tag => zonePath(z.name) + "/dnssec/keys/" + tag;
    body.querySelector("#zk-publish:not([disabled])")?.addEventListener("click", async () => {
        try {
            await api.post(zonePath(z.name) + "/dnssec/keys/publish");
            toast("Published the generated keys. Each becomes ready once resolvers have had time to see it.");
            reload(v, { list: false });
        } catch (error) {
            setError(body, "zk-error", errorText(error));
        }
    });
    body.querySelector(".keys tbody").addEventListener("click", async event => {
        const button = event.target instanceof Element ? event.target.closest("button[data-key-act]") : null;
        if (button === null || button.disabled) return;
        const tag = button.dataset.tag;
        const act = button.dataset.keyAct;
        setError(body, "zk-error", null);
        try {
            if (act === "roll-days") {
                const input = body.querySelector(`#zk-roll-${tag}`);
                setError(body, `zk-roll-${tag}-error`, null);
                const old = d.keys.find(k => String(k.keyTag) === tag)?.rolloverDays;
                const days = /^\d+$/.test(input.value.trim()) ? Number(input.value.trim()) : null;
                if (days === null) {
                    setError(body, `zk-roll-${tag}-error`, "Enter a whole number of days.");
                    return;
                }
                try {
                    await api.patch(keyPath(tag), { rolloverDays: days });
                } catch (error) {
                    setError(body, `zk-roll-${tag}-error`, error instanceof ApiError ? error.fieldError("rolloverDays") ?? error.title : errorText(error));
                    return;
                }
                undoToast(`Key ${tag} rolls over every ${days} days.`, () => api.patch(keyPath(tag), { rolloverDays: old }), () => reload(view, { list: false }));
            } else if (act === "activate") {
                await api.post(keyPath(tag) + "/activate");
                toast(`Activated key ${tag}.`);
            } else if (act === "rollover") {
                await api.post(keyPath(tag) + "/rollover");
                toast(`Key ${tag} is rolling over. Its successor takes over once it's ready.`);
            } else if (act === "retire") {
                const ok = await confirmDialog({ title: `Retire key ${tag}?`, text: "The key stops signing now and is removed once resolvers have had time to forget it. Another active key of its type has to take over.", confirmLabel: "Retire key" });
                if (!ok) return;
                await api.post(keyPath(tag) + "/retire");
                toast(`Retired key ${tag}.`);
            } else if (act === "delete") {
                const ok = await confirmDialog({ title: `Delete key ${tag}?`, text: "The key was never published, so nothing depends on it yet.", confirmLabel: "Delete key" });
                if (!ok) return;
                await api.delete(keyPath(tag));
                toast(`Deleted key ${tag}.`);
            }
            reload(v, { list: false });
        } catch (error) {
            setError(body, "zk-error", errorText(error));
        }
    });

    const addKey = body.querySelector("#dnssec-add-key");
    const showKeySize = () => {
        addKey.querySelector("[data-wrap=keySize]").hidden = !addKey.querySelector("#za-algorithm").value.startsWith("RSA");
    };
    addKey.addEventListener("change", showKeySize);
    showKeySize();
    addKey.addEventListener("submit", async event => {
        event.preventDefault();
        if (locked) return;
        clearErrors(addKey);
        const errors = {};
        const algorithm = addKey.querySelector("#za-algorithm").value;
        const type = addKey.querySelector("#za-type").value;
        const request = { type, algorithm, rolloverDays: type === "ksk" ? 0 : readNumber(addKey.querySelector("#za-rolloverDays"), "rolloverDays", errors) };
        if (algorithm.startsWith("RSA")) request.keySize = readNumber(addKey.querySelector("#za-keySize"), "keySize", errors);
        const pem = addKey.querySelector("#za-pem").value.trim();
        if (pem) request.pem = pem;
        if (Object.keys(errors).length) {
            showErrors(addKey, new ApiError(422, { code: "validation-failed", title: "Some fields are invalid.", errors }), "za-error");
            return;
        }
        try {
            const key = await api.post(zonePath(z.name) + "/dnssec/keys", request);
            undoToast(`Added key ${key.keyTag}. Publish it when you're ready.`, () => api.delete(keyPath(key.keyTag)), () => reload(view, { list: false }));
            reload(v, { list: false });
        } catch (error) {
            showErrors(addKey, error, "za-error");
        }
    });

    body.querySelector("#zd-unsign:not([disabled])")?.addEventListener("click", async () => {
        const ok = await confirmDialog({
            title: `Unsign ${z.name}?`,
            text: "Every signature and key is deleted. If the parent zone still has a DS record for it, validating resolvers stop answering for this zone until that's removed. This can't be undone.",
            confirmLabel: "Unsign zone",
        });
        if (!ok) return;
        try {
            await api.post(zonePath(z.name) + "/dnssec/unsign");
            toast(`Unsigned ${z.name}.`);
            reload(v);
        } catch (error) {
            fail(error);
        }
    });
}

function parentOf(name) {
    const dot = name.indexOf(".");
    return dot < 0 ? "the root zone" : name.slice(dot + 1);
}

// ---------- Zone file tab ----------

const fileView = {
    key: v => v.zone.name,

    async load(v) {
        return { text: await api.get(zonePath(v.zone.name) + "/file") };
    },

    draw(v, body) {
        const z = v.zone;
        const r = rightsOf(v.me, v.grants);
        const editable = r.modify && !copies(z);
        const why = !r.modify ? WHY.modify : copies(z) ? WHY.copies : null;
        const text = v.tabData.text;
        body.innerHTML = `
            <form class="zone-file" id="zone-file" novalidate>
                <p class="muted">The whole zone in RFC 1035 format. Saving replaces every record with the file's${z.dnssec !== "unsigned" ? "; signing records are left out and made again" : ""}. A turned-off record's comment holds a small JSON object, so it stays off.</p>
                <div class="field">
                    <label for="zf-file">Zone file</label>
                    <textarea class="input mono zone-text" id="zf-file" data-field="file" aria-describedby="zf-file-error" rows="18" spellcheck="false" ${editable ? "" : "readonly"}>${esc(text)}</textarea>
                    <p class="err" id="zf-file-error" role="alert"></p>
                </div>
                <div class="form-foot">
                    <a class="btn" href="${esc(apiUrl(zonePath(z.name) + "/file"))}" download="${esc(z.name)}.zone">Export</a>
                    ${buttonHtml("zf-save", "Save zone file", { cls: "primary", type: "submit", why })}
                </div>
            </form>
            <form class="zone-file" id="zone-import" novalidate>
                <h3>Import records</h3>
                <p class="muted">Adds the records of a zone file to this zone. Pick a file or paste one.</p>
                <div class="field">
                    <label for="zi-upload">File</label>
                    <input class="input" type="file" id="zi-upload" accept=".zone,.txt,.db,text/plain,text/dns" ${editable ? "" : "disabled"}>
                </div>
                <div class="field">
                    <label for="zi-text">Or paste it</label>
                    <textarea class="input mono" id="zi-text" data-field="file" aria-describedby="zi-text-error" rows="6" spellcheck="false" placeholder="www 3600 IN A 192.168.1.10" ${editable ? "" : "disabled"}></textarea>
                    <p class="err" id="zi-text-error" role="alert"></p>
                </div>
                <label class="check-line"><input type="checkbox" class="switch" id="zi-overwrite" ${editable ? "" : "disabled"}> <span>Replace the records of each name and type the file has</span></label>
                <div class="form-foot">
                    <p class="err" id="zi-error" role="alert"></p>
                    ${buttonHtml("zi-import", "Import", { cls: "primary", type: "submit", why })}
                </div>
            </form>`;

        const undoTo = before => (z.dnssec === "unsigned" ? () => api.putText(zonePath(z.name) + "/file", before) : null);
        const done = (message, before) => {
            const undo = undoTo(before);
            if (undo) undoToast(message, undo, () => reload(view));
            else toast(message);
            reload(v);
        };

        const fileForm = body.querySelector("#zone-file");
        fileForm.addEventListener("submit", async event => {
            event.preventDefault();
            if (!editable) return;
            clearErrors(fileForm);
            const ok = await confirmDialog({
                title: `Replace every record in ${z.name}?`,
                text: "Records the file doesn't have are deleted, and the SOA serial counts up.",
                confirmLabel: "Save zone file",
            });
            if (!ok) return;
            try {
                const result = await api.putText(zonePath(z.name) + "/file", fileForm.querySelector("#zf-file").value);
                done(`Saved ${z.name}: ${result.imported} ${result.imported === 1 ? "record" : "records"}.`, text);
            } catch (error) {
                showErrors(fileForm, error, "zf-file-error");
            }
        });

        const importForm = body.querySelector("#zone-import");
        importForm.addEventListener("submit", async event => {
            event.preventDefault();
            if (!editable) return;
            clearErrors(importForm);
            const upload = importForm.querySelector("#zi-upload").files[0];
            const pasted = importForm.querySelector("#zi-text").value;
            if (!upload && !pasted.trim()) {
                setError(importForm, "zi-text-error", "Pick a file or paste one.");
                return;
            }
            const overwrite = importForm.querySelector("#zi-overwrite").checked;
            if (overwrite) {
                const ok = await confirmDialog({
                    title: `Replace records in ${z.name}?`,
                    text: "For each name and type the file has, the zone's records are replaced by the file's.",
                    confirmLabel: "Import and replace",
                });
                if (!ok) return;
            }
            const path = zonePath(z.name) + "/import" + (overwrite ? "?overwrite=true" : "");
            try {
                let result;
                if (upload) {
                    const form = new FormData();
                    form.append("file", upload);
                    result = await api.upload("POST", path, form);
                } else {
                    result = await request("POST", path, { plain: pasted });
                }
                done(`Imported ${result.imported} ${result.imported === 1 ? "record" : "records"} into ${z.name}.`, text);
            } catch (error) {
                showErrors(importForm, error, "zi-error");
            }
        });
    },
};

const TAB_VIEWS = { records: recordsView, options: optionsView, dnssec: dnssecView, file: fileView };

// ---------- Add, clone, convert ----------

/** TSIG key names for a new secondary zone: from the settings when the user may read them, else from any zone. */
async function tsigKeyNames(zones) {
    try {
        return (await api.get("/settings/tsig-keys")).keys.map(k => k.name);
    } catch {
        const first = zones?.[0];
        if (!first) return [];
        try {
            return (await api.get(zonePath(first.name) + "/options")).tsigKeyNames;
        } catch {
            return [];
        }
    }
}

function openNewZone() {
    const dialog = sheet(
        "new-zone-sheet",
        "Add zone",
        `
        ${controlHtml("nz", "name", "Name", "", { placeholder: "home.arpa", hint: "Or an address or network, such as 192.168.1.0/24, for its reverse zone." })}
        <fieldset class="field" data-field="type" aria-describedby="nz-type-error">
            <legend>Type</legend>
            <div class="check-list">
                ${[
                    ["primary", "Primary", "This server holds the records, and you edit them here."],
                    ["secondary", "Secondary", "A copy of a zone another server holds, kept in step by zone transfer."],
                    ["stub", "Stub", "Only the zone's name servers, so lookups go straight to them."],
                    ["forwarder", "Forwarder", "Queries for the zone go to another server, such as a split-horizon resolver."],
                ].map(([value, label, sub], i) => `<label class="check"><input type="radio" name="nz-type" value="${value}" ${i === 0 ? "checked" : ""}><span><b>${label}</b><small>${esc(sub)}</small></span></label>`).join("")}
            </div>
            <p class="err" id="nz-type-error" role="alert"></p>
        </fieldset>
        <div data-for="primary">
            ${controlHtml("nz", "zoneFile", "Start with these records", "", { kind: "textarea", wide: true, hint: "Optional. A zone file; its SOA and NS replace the ones a new zone gets.", placeholder: "www 3600 IN A 192.168.1.10" })}
        </div>
        <div data-for="secondary stub" hidden>
            ${controlHtml("nz", "primaryServers", "Primary servers", "", { kind: "list", hint: "Separate them with commas. Empty finds them by NS lookup. A stub zone's must be on port 53." })}
        </div>
        <div class="rec-fields" data-for="secondary" hidden>
            ${controlHtml("nz", "transferProtocol", "Transfer over", "tcp", { kind: "select", choices: TRANSFER_PROTOCOLS })}
            ${controlHtml("nz", "tsigKey", "Sign transfers with", "", { list: "nz-tsig-keys", placeholder: "No key", hint: "A TSIG key's name, from Settings." })}
            ${controlHtml("nz", "validateZone", "Check the copy's ZONEMD digest", false, { kind: "bool" })}
        </div>
        <datalist id="nz-tsig-keys"></datalist>
        <div class="rec-fields" data-for="forwarder" hidden>
            ${controlHtml("nz", "forwarder.protocol", "Protocol", "udp", { kind: "select", choices: PROTOCOLS })}
            ${controlHtml("nz", "forwarder.address", "Forward to", "", { placeholder: "1.1.1.1, or this-server", hint: "A server address, or a DoH URL." })}
            ${controlHtml("nz", "forwarder.dnssecValidation", "Validate DNSSEC", true, { kind: "bool" })}
            ${controlHtml("nz", "forwarder.proxy.type", "Proxy", "default", { kind: "select", choices: PROXY_TYPES })}
            ${controlHtml("nz", "forwarder.proxy.address", "Proxy address", "", { hidden: true })}
            ${controlHtml("nz", "forwarder.proxy.port", "Proxy port", "", { kind: "number", hidden: true })}
            ${controlHtml("nz", "forwarder.proxy.username", "Proxy username", "", { hidden: true })}
            ${controlHtml("nz", "forwarder.proxy.password", "Proxy password", "", { kind: "password", hidden: true })}
        </div>
        <p class="err" id="nz-error" role="alert"></p>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn primary" type="submit" id="nz-create">Add zone</button>`
    );

    const typeOf = () => dialog.querySelector("input[name=nz-type]:checked").value;
    const show = () => {
        const type = typeOf();
        for (const part of dialog.querySelectorAll("[data-for]")) part.hidden = !part.dataset.for.split(" ").includes(type);
        const proxy = dialog.querySelector("#nz-forwarder-proxy-type").value;
        for (const field of ["address", "port", "username", "password"]) dialog.querySelector(`[data-wrap="forwarder.proxy.${field}"]`).hidden = proxy !== "http" && proxy !== "socks5";
    };
    dialog.addEventListener("change", show);
    show();
    tsigKeyNames(view?.zones).then(names => {
        dialog.querySelector("#nz-tsig-keys").innerHTML = names.map(n => `<option value="${esc(n)}">`).join("");
    });

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        clearErrors(dialog);
        const type = typeOf();
        const value = id => dialog.querySelector("#" + id).value.trim();
        const body = { name: value("nz-name"), type };
        const errors = {};
        if (type === "primary" && value("nz-zoneFile")) body.zoneFile = dialog.querySelector("#nz-zoneFile").value;
        if (type === "secondary" || type === "stub") body.primaryServers = splitList(value("nz-primaryServers"));
        if (type === "secondary") {
            body.transferProtocol = value("nz-transferProtocol");
            body.tsigKey = value("nz-tsigKey") || null;
            body.validateZone = dialog.querySelector("#nz-validateZone").checked;
        }
        if (type === "forwarder") {
            const proxyType = value("nz-forwarder-proxy-type");
            const withProxy = proxyType === "http" || proxyType === "socks5";
            body.forwarder = {
                protocol: value("nz-forwarder-protocol"),
                address: value("nz-forwarder-address"),
                dnssecValidation: dialog.querySelector("#nz-forwarder-dnssecValidation").checked,
                proxy: {
                    type: proxyType,
                    address: withProxy ? value("nz-forwarder-proxy-address") : null,
                    port: withProxy ? readNumber(dialog.querySelector("#nz-forwarder-proxy-port"), "forwarder.proxy.port", errors) : null,
                    username: withProxy ? value("nz-forwarder-proxy-username") || null : null,
                    password: withProxy ? dialog.querySelector("#nz-forwarder-proxy-password").value || null : null,
                },
            };
        }
        if (!body.name) errors.name = ["Enter a name."];
        if (Object.keys(errors).length) {
            showErrors(dialog, new ApiError(422, { code: "validation-failed", title: "Some fields are invalid.", errors }), "nz-error");
            return;
        }
        const button = dialog.querySelector("#nz-create");
        button.disabled = true;
        try {
            const zone = await api.post("/zones", body);
            dialog.close();
            undoToast(`Added ${zone.name}.`, () => api.delete(zonePath(zone.name)), () => {
                if (view !== null) view.zones = null;
                navigate(zoneUrl(null));
            });
            if (view !== null) view.zones = null;
            navigate(zoneUrl(zone.name));
        } catch (error) {
            button.disabled = false;
            if (error instanceof ApiError && error.code === "conflict") setError(dialog, "nz-name-error", error.title);
            else showErrors(dialog, error, "nz-error");
        }
    });

    showModal(dialog);
    dialog.querySelector("#nz-name").focus();
}

function openClone(z) {
    const dialog = sheet(
        "clone-zone-sheet",
        `Clone ${z.name}`,
        `
        <p class="muted">The new zone gets ${esc(z.name)}'s records, options, and grants, but not its DNSSEC keys. Its SOA names the responsible person a new zone gets.</p>
        ${controlHtml("cz", "name", "New zone's name", "", { placeholder: "copy." + z.name })}
        <p class="err" id="cz-error" role="alert"></p>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn primary" type="submit" id="cz-clone">Clone zone</button>`
    );
    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        clearErrors(dialog);
        const button = dialog.querySelector("#cz-clone");
        button.disabled = true;
        try {
            const clone = await api.post(zonePath(z.name) + "/clone", { name: dialog.querySelector("#cz-name").value.trim() });
            dialog.close();
            undoToast(`Cloned ${z.name} as ${clone.name}.`, () => api.delete(zonePath(clone.name)), () => {
                if (view !== null) view.zones = null;
                navigate(zoneUrl(z.name));
            });
            if (view !== null) view.zones = null;
            navigate(zoneUrl(clone.name));
        } catch (error) {
            button.disabled = false;
            if (error instanceof ApiError && error.code === "conflict") setError(dialog, "cz-name-error", error.title);
            else showErrors(dialog, error, "cz-error");
        }
    });
    showModal(dialog);
    dialog.querySelector("#cz-name").focus();
}

const CONVERT_EFFECTS = {
    forwarder: "A forwarder zone keeps no SOA or NS records; those are deleted.",
    primary: "A primary zone keeps no FWD records; those are deleted. A former forwarder gets the SOA and NS a new zone gets.",
};

function openConvert(z) {
    const targets = CONVERSIONS[z.type] ?? [];
    const dialog = sheet(
        "convert-zone-sheet",
        `Convert ${z.name}`,
        `
        <p class="notice">Converting drops what the new type can't hold, and there's no undo.${z.dnssec !== "unsigned" ? " Unsign the zone first; its keys would be lost." : ""}</p>
        <fieldset class="field" data-field="type" aria-describedby="cv-type-error">
            <legend>Convert to</legend>
            <div class="check-list">${targets.map((t, i) => `<label class="check"><input type="radio" name="cv-type" value="${t}" ${i === 0 ? "checked" : ""}><span><b>${esc(ZONE_TYPES[t])}</b><small>${esc(CONVERT_EFFECTS[t])}</small></span></label>`).join("")}</div>
            <p class="err" id="cv-type-error" role="alert"></p>
        </fieldset>
        <p class="err" id="cv-error" role="alert"></p>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn danger" type="submit" id="cv-convert">Convert zone</button>`
    );
    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        clearErrors(dialog);
        const type = dialog.querySelector("input[name=cv-type]:checked").value;
        try {
            await api.post(zonePath(z.name) + "/convert", { type });
            dialog.close();
            toast(`${z.name} is now a ${ZONE_TYPES[type].toLowerCase()} zone.`);
            reload(view);
        } catch (error) {
            showErrors(dialog, error, "cv-error");
        }
    });
    showModal(dialog);
    dialog.querySelector("input[name=cv-type]")?.focus();
}

/** The page's items for the command palette. */
export function zonesCommands(me) {
    if (me.permissions.zones?.modify !== true) return [];
    return [{ group: "Actions", label: "Add a zone", hint: "Zones", kind: "Zones", run: () => {
        if (parseRoute(location.pathname)?.page !== "zones") navigate(ROOT);
        openNewZone();
    } }];
}
