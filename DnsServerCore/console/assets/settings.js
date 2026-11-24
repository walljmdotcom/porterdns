// The Settings page. The path picks the section (/console/settings/recursion, /cache, /server, /encrypted-dns,
// /rate-limiting, /tsig-keys, /console, /sign-in, /backup), and /console/settings shows the first the user may see.
// Each form section loads and saves on its own through /settings/{section}. Edits stay in their section while
// another is shown, and the section list marks the ones with unsaved changes; the browser asks before closing a tab
// that has any. Backup and restore is a section of actions, with nothing to save.

import { api, ApiError, apiUrl, errorText } from "./api.js";
import { confirmDialog, esc, setError, sheet, showModal, wireCopy } from "./dom.js";
import { navigate } from "./router.js";
import { toast } from "./toast.js";

const ROOT = "/console/settings";
const SECRETS_SHEET = "settings-secrets";
const RESTORE_SHEET = "settings-restore";

/** How long the console keeps answering at an address it left, as the server keeps it. */
const FORMER_ADDRESS_MINUTES = 2;

/** How long the page waits before following the console to its new address: the restart starts 2 seconds in. */
const FOLLOW_DELAY_MS = 5000;

/** The permission a section needs to be seen and to be changed. Most are the settings section's. */
const SETTINGS_ACCESS = { section: "settings", sectionLabel: "Settings", view: "view", change: "modify" };
const SIGN_IN_ACCESS = { section: "administration", sectionLabel: "Administration", view: "view", change: "delete" };
const BACKUP_ACCESS = { section: "settings", sectionLabel: "Settings", view: "view", change: "delete" };

const FLAG_LABELS = { view: "View", modify: "Modify", delete: "Delete" };

/**
 * A backup's parts, the section that owns each, the flag it needs there to download and to restore on top of the
 * settings flag every backup call needs, and whether a new backup includes it unless the user says otherwise.
 */
const BACKUP_PARTS = [
    { id: "porter", label: "Everything Porter keeps", hint: "Settings, users and sign-in, zones and their keys, DHCP, devices, blocking, and certificates. It holds password hashes and keys, so keep the file somewhere safe.", section: "administration", sectionLabel: "Administration", download: "delete", restore: "delete", included: true },
    { id: "history", label: "Charts and history", hint: "Statistics and query history, which can be large.", section: "logs", sectionLabel: "Logs", download: "view", restore: "delete", included: false },
    { id: "apps", label: "Apps and their settings", hint: "Installed DNS apps, their code, and their configs.", section: "apps", sectionLabel: "Apps", download: "view", restore: "delete", included: true },
];

/** The largest backup file a restore takes, as the server limits it. */
const RESTORE_LIMIT = "1 GiB";

/** How long after a restore the page first looks for the restarted server, how often after, and when it gives up. */
const RESTART_FIRST_LOOK_MS = 4000;
const RESTART_LOOK_EVERY_MS = 1000;
const RESTART_GIVE_UP_MS = 120000;

const TSIG_ALGORITHMS = [
    "hmac-sha256", "hmac-sha512", "hmac-sha384", "hmac-sha224", "hmac-sha1", "hmac-md5",
    "hmac-sha256-128", "hmac-sha384-192", "hmac-sha512-256",
];

/** The default for a new rate limit row: one device, as the house uses it. */
const NEW_LIMIT = { family: "ipv4", prefixLength: 32, udpPerMinute: 600, tcpPerMinute: 600 };

function holds(me, section, flag) {
    return me.permissions[section]?.[flag] === true;
}

function accessOf(section) {
    return section.access ?? SETTINGS_ACCESS;
}

function canView(me, section) {
    const access = accessOf(section);
    return holds(me, access.section, access.view);
}

function canChange(me, section) {
    const access = accessOf(section);
    return holds(me, access.section, access.change);
}

function needsText(access, flag) {
    return `the ${FLAG_LABELS[flag]} permission on ${access.sectionLabel}`;
}

function sectionUrl(id) {
    return `${ROOT}/${id}`;
}

// Field markup. Every control carries `data-field`, the request field it fills, and names its error element first in
// aria-describedby, so a 422 finds where to show each message.

function fieldId(section, field) {
    return `st-${section}-${field.replace(/[^A-Za-z0-9]+/g, "-")}`;
}

function textField(section, field, label, value, { hint = "", placeholder = "", numeric = false, type = "text", wide = false } = {}) {
    const id = fieldId(section, field);
    const described = `${id}-error${hint ? ` ${id}-hint` : ""}`;
    return `
        <div class="field${wide ? " wide" : ""}">
            <label for="${id}">${esc(label)}</label>
            <input class="input" id="${id}" type="${type}" data-field="${esc(field)}" value="${esc(value ?? "")}" ${numeric ? `inputmode="numeric"` : ""} ${placeholder ? `placeholder="${esc(placeholder)}"` : ""} ${type === "password" ? `autocomplete="new-password"` : `autocomplete="off" spellcheck="false"`} aria-describedby="${described}">
            ${hint ? `<span class="hint" id="${id}-hint">${esc(hint)}</span>` : ""}
            <p class="err" id="${id}-error" role="alert"></p>
        </div>`;
}

function listField(section, field, label, values, options = {}) {
    return textField(section, field, label, values.join(", "), { ...options, wide: true });
}

function selectField(section, field, label, value, choices, { hint = "" } = {}) {
    const id = fieldId(section, field);
    return `
        <div class="field">
            <label for="${id}">${esc(label)}</label>
            <select class="input" id="${id}" data-field="${esc(field)}" aria-describedby="${id}-error${hint ? ` ${id}-hint` : ""}">
                ${choices.map(([v, text]) => `<option value="${esc(v)}" ${v === value ? "selected" : ""}>${esc(text)}</option>`).join("")}
            </select>
            ${hint ? `<span class="hint" id="${id}-hint">${esc(hint)}</span>` : ""}
            <p class="err" id="${id}-error" role="alert"></p>
        </div>`;
}

function toggleField(section, field, title, sub, checked, { subId = "" } = {}) {
    const id = fieldId(section, field);
    return `
        <div>
            <div class="toggle-row">
                <input type="checkbox" class="switch" id="${id}" data-field="${esc(field)}" ${checked ? "checked" : ""} aria-describedby="${id}-error">
                <label for="${id}"><b>${esc(title)}</b><span ${subId ? `id="${subId}"` : ""}>${esc(sub)}</span></label>
            </div>
            <p class="err" id="${id}-error" role="alert"></p>
        </div>`;
}

/**
 * Reads a section's form into a request body. A value that can't be sent, such as a number that isn't one, is noted
 * in `errors` by request field, the same shape a 422 has.
 */
class Reader {
    constructor(form) {
        this.form = form;
        this.errors = {};
    }

    control(field) {
        return this.form.querySelector(`[data-field="${CSS.escape(field)}"]`);
    }

    raw(field) {
        return this.control(field)?.value ?? "";
    }

    text(field) {
        return this.raw(field).trim();
    }

    flag(field) {
        return this.control(field)?.checked === true;
    }

    int(field) {
        const text = this.text(field);
        if (!/^-?\d+$/.test(text)) {
            this.errors[field] = [text === "" ? "Required." : "Enter a whole number."];
            return 0;
        }
        return Number(text);
    }

    /** A comma- or space-separated list. */
    list(field) {
        return this.text(field).split(/[\s,]+/).filter(item => item !== "");
    }
}

// The sections, in the list's order. A section with `later` is listed but built in a later phase.

const SECTIONS = [
    {
        group: "Resolving", id: "forwarders", title: "Forwarders", saveLabel: "Save forwarders", undo: true,
        blurb: "The resolvers Porter asks for names it doesn't know. Each has its own protocol, and Porter checks every minute that each one still answers.",
        html: d => {
            const s = "forwarders";
            const proxyTypes = [["none", "No proxy"], ["http", "HTTP proxy"], ["socks5", "SOCKS5 proxy"]];
            const proxy = d.proxy;
            return `
                ${toggleField(s, "resolveFromRoot", "Resolve from the root servers instead", "Porter finds each answer itself, starting at the root. The forwarders below are kept, unused, until this is turned off.", d.resolveFromRoot && d.forwarders.length > 0)}
                <div class="field">
                    <span class="field-label" id="${fieldId(s, "list-label")}">Forwarders</span>
                    <div class="settings-rows" id="${fieldId(s, "rows")}" role="group" aria-labelledby="${fieldId(s, "list-label")}">
                        <div class="settings-row forwarder settings-row-head" aria-hidden="true"><span>Protocol</span><span>Address</span><span>Health</span><span></span></div>
                        ${d.forwarders.map(forwarderRowHtml).join("")}
                    </div>
                    <span class="hint">An address, a host name with its address in brackets, such as dns.quad9.net (9.9.9.9:853), or an https:// URL. With none listed, Porter resolves from the root servers.</span>
                    <div class="button-row">
                        <button class="btn small" type="button" data-add-forwarder>Add a forwarder</button>
                        <span class="preset-row" id="${fieldId(s, "presets")}"></span>
                    </div>
                </div>
                <div class="kv-grid">
                    ${textField(s, "retries", "Tries per forwarder", d.retries, { numeric: true, hint: "1 to 10." })}
                    ${textField(s, "timeoutMs", "Wait for an answer (ms)", d.timeoutMs, { numeric: true, hint: "1000 to 10000." })}
                    ${textField(s, "concurrency", "Forwarders asked at once", d.concurrency, { numeric: true, hint: "1 asks them in turn. The most is 10." })}
                </div>
                <h3 class="settings-sub">Proxy</h3>
                <div class="kv-grid">
                    ${selectField(s, "proxy.type", "Reach forwarders through", proxy.type, proxyTypes)}
                </div>
                <div id="${fieldId(s, "proxy-wrap")}" ${proxy.type === "none" ? "hidden" : ""}>
                    <div class="kv-grid">
                        ${textField(s, "proxy.address", "Proxy address", proxy.address ?? "")}
                        ${textField(s, "proxy.port", "Proxy port", proxy.port ?? "", { numeric: true })}
                        ${textField(s, "proxy.username", "User name", proxy.username ?? "", { hint: "Leave empty when the proxy asks for none." })}
                        ${textField(s, "proxy.password", "Password", "", { type: "password", placeholder: proxy.passwordSet ? "Set. Leave empty to keep it." : "None" })}
                    </div>
                    ${listField(s, "proxy.bypass", "Reach these without the proxy", proxy.bypass, { hint: "Host names, addresses, or networks." })}
                </div>`;
        },
        wire: form => {
            const s = "forwarders";
            const rows = form.querySelector("#" + fieldId(s, "rows"));
            const changed = () => {
                numberRows(form);
                form.dispatchEvent(new Event("input"));
            };
            form.querySelector("[data-add-forwarder]").addEventListener("click", () => {
                rows.insertAdjacentHTML("beforeend", forwarderRowHtml({ protocol: "udp", address: "" }));
                changed();
                rows.lastElementChild.querySelector("input").focus();
            });
            rows.addEventListener("click", event => {
                const button = event.target instanceof Element ? event.target.closest("[data-remove-row]") : null;
                if (button === null) return;
                button.closest(".settings-row").remove();
                changed();
            });
            const type = form.querySelector('[data-field="proxy.type"]');
            type.addEventListener("change", () => {
                form.querySelector("#" + fieldId(s, "proxy-wrap")).hidden = type.value === "none";
            });
            numberRows(form);
            showForwarderHealth(form);
            showForwarderPresets(form, changed);
        },
        read: r => {
            numberRows(r.form);
            const forwarders = [...r.form.querySelectorAll(".settings-row.forwarder[data-row]")].map(row => ({
                protocol: row.querySelector('[data-part="protocol"]').value,
                address: row.querySelector('[data-part="address"]').value.trim(),
            }));
            const type = r.text("proxy.type");
            const password = r.raw("proxy.password");
            return {
                forwarders,
                resolveFromRoot: r.flag("resolveFromRoot") || forwarders.length === 0,
                retries: r.int("retries"),
                timeoutMs: r.int("timeoutMs"),
                concurrency: r.int("concurrency"),
                proxy: type === "none"
                    ? { type }
                    : {
                        type,
                        address: r.text("proxy.address"),
                        port: r.int("proxy.port"),
                        username: r.text("proxy.username") || null,
                        password: password === "" ? null : password,
                        bypass: r.list("proxy.bypass"),
                    },
            };
        },
    },
    {
        group: "Resolving", id: "recursion", title: "Recursion", saveLabel: "Save recursion", undo: true,
        blurb: "Who may use this server to look up names on the internet. Everyone else only gets answers from your own zones.",
        html: d => {
            const s = "recursion";
            const choices = [["anyone", "Anyone"], ["privateNetworks", "Private networks only"], ["listed", "These networks"], ["nobody", "Nobody"]];
            const allowId = fieldId(s, "allow");
            return `
                <fieldset class="field" data-field="allow" aria-describedby="${allowId}-error">
                    <legend>Who may look up names on the internet</legend>
                    <div class="radio-row">${choices.map(([v, text]) => `<label><input type="radio" name="${allowId}" value="${v}" ${d.allow === v ? "checked" : ""}> ${esc(text)}</label>`).join("")}</div>
                    <p class="err" id="${allowId}-error" role="alert"></p>
                </fieldset>
                <div id="${fieldId(s, "allowedFrom-wrap")}" ${d.allow === "listed" ? "" : "hidden"}>
                    ${listField(s, "allowedFrom", "These networks", d.allowedFrom, {
                        placeholder: "192.168.1.0/24, 10.0.0.0/8",
                        hint: "Separate them with commas. Start one with ! to refuse it. The first that matches decides, and this host is always allowed when none does.",
                    })}
                </div>
                ${toggleField(s, "dnssecValidation", "Validate DNSSEC", "Reject answers whose signatures don't check out.", d.dnssecValidation)}
                ${toggleField(s, "qnameMinimization", "Send each server only the part of the name it needs", "QNAME minimization, when resolving from the root.", d.qnameMinimization)}
                ${toggleField(s, "randomizeCase", "Randomize letter case in queries", "Makes spoofed answers harder to slip in.", d.randomizeCase)}
                <details class="more">
                    <summary>Resolver retries and timeouts</summary>
                    <div class="kv-grid">
                        ${textField(s, "retries", "Retries", d.retries, { numeric: true, hint: "1 to 10." })}
                        ${textField(s, "timeoutMs", "Timeout (milliseconds)", d.timeoutMs, { numeric: true, hint: "1000 to 10000." })}
                        ${textField(s, "concurrency", "Ask this many name servers at once", d.concurrency, { numeric: true, hint: "1 to 4." })}
                        ${textField(s, "maxStackCount", "Deepest referral chain", d.maxStackCount, { numeric: true, hint: "10 to 30." })}
                    </div>
                </details>`;
        },
        wire: form => {
            const wrap = form.querySelector("#" + fieldId("recursion", "allowedFrom-wrap"));
            const choices = form.querySelector('fieldset[data-field="allow"]');
            choices.addEventListener("change", () => {
                wrap.hidden = choices.querySelector("input:checked")?.value !== "listed";
            });
        },
        read: r => ({
            allow: r.form.querySelector(`input[name="${fieldId("recursion", "allow")}"]:checked`)?.value ?? null,
            allowedFrom: r.list("allowedFrom"),
            dnssecValidation: r.flag("dnssecValidation"),
            qnameMinimization: r.flag("qnameMinimization"),
            randomizeCase: r.flag("randomizeCase"),
            retries: r.int("retries"),
            timeoutMs: r.int("timeoutMs"),
            concurrency: r.int("concurrency"),
            maxStackCount: r.int("maxStackCount"),
        }),
    },
    {
        group: "Resolving", id: "cache", title: "Cache", saveLabel: "Save cache settings", undo: true,
        blurb: "Answers are kept so repeat lookups return instantly.",
        html: d => {
            const s = "cache";
            return `
                <div class="kv-grid">
                    ${textField(s, "maxEntries", "Most entries to keep", d.maxEntries, { numeric: true, hint: "0 means no limit." })}
                    ${textField(s, "minimumTtl", "Keep answers at least (seconds)", d.minimumTtl, { numeric: true })}
                    ${textField(s, "maximumTtl", "Keep answers at most (seconds)", d.maximumTtl, { numeric: true, hint: "604800 is 7 days." })}
                    ${textField(s, "negativeTtl", "Keep “doesn't exist” answers (seconds)", d.negativeTtl, { numeric: true })}
                </div>
                ${toggleField(s, "serveStale", "Serve expired answers when forwarders are down", "Keeps the house online through an upstream outage.", d.serveStale)}
                <div class="kv-grid">
                    ${textField(s, "serveStaleMaxSeconds", "Serve expired answers for up to (seconds)", d.serveStaleMaxSeconds, { numeric: true, hint: "259200 is 3 days. The most is 7 days." })}
                </div>
                ${toggleField(s, "prefetch", "Refresh popular answers before they expire", "Names asked for often stay warm.", d.prefetch)}`;
        },
        read: r => ({
            maxEntries: r.int("maxEntries"),
            minimumTtl: r.int("minimumTtl"),
            maximumTtl: r.int("maximumTtl"),
            negativeTtl: r.int("negativeTtl"),
            serveStale: r.flag("serveStale"),
            serveStaleMaxSeconds: r.int("serveStaleMaxSeconds"),
            prefetch: r.flag("prefetch"),
        }),
        decorate: async (form, me) => {
            if (me.permissions.cache?.view !== true) return;
            try {
                const total = (await api.get("/cache?limit=1")).totalEntries;
                const note = form.querySelector("header p");
                note.insertAdjacentHTML("beforeend", ` ${esc(total.toLocaleString())} ${total === 1 ? "entry is" : "entries are"} cached right now. <a href="/console/lookup?cache=.">Browse the cache</a>`);
            } catch {
                // The count is a courtesy; the section works without it.
            }
        },
    },
    {
        group: "Serving", id: "server", title: "Server", saveLabel: "Save server", undo: true,
        blurb: "How this server names itself and where it listens.",
        html: d => {
            const s = "server";
            const z = d.zoneDefaults;
            return `
                <div class="kv-grid">
                    ${textField(s, "serverName", "Server name", d.serverName, { hint: "Used in new zones' SOA and NS records." })}
                    ${selectField(s, "ipv6", "IPv6", d.ipv6, [["whenAvailable", "Use when available"], ["prefer", "Prefer IPv6"], ["off", "Off"]])}
                    ${listField(s, "listenAddresses", "Listen on", d.listenAddresses, { hint: "Addresses with an optional port, such as 192.168.1.2:53 or [::]:53. Without a port, 53. Saving a change restarts the DNS listeners." })}
                    ${textField(s, "defaultRecordTtl", "Default TTL for new records (seconds)", d.defaultRecordTtl, { numeric: true })}
                </div>
                <details class="more">
                    <summary>Defaults for new zones, and zone transfer</summary>
                    <div class="more-body">
                        <div class="kv-grid">
                            ${textField(s, "zoneDefaults.nsTtl", "NS record TTL (seconds)", z.nsTtl, { numeric: true })}
                            ${textField(s, "zoneDefaults.soaTtl", "SOA record TTL (seconds)", z.soaTtl, { numeric: true })}
                            ${textField(s, "zoneDefaults.responsiblePerson", "Responsible person", z.responsiblePerson, { placeholder: "hostadmin@<zone name>", hint: "Empty means hostadmin at each new zone's own name." })}
                            ${textField(s, "zoneDefaults.minimumRefreshSeconds", "Shortest SOA refresh (seconds)", z.minimumRefreshSeconds, { numeric: true, hint: "Secondary zones never poll faster than this." })}
                            ${textField(s, "zoneDefaults.minimumRetrySeconds", "Shortest SOA retry (seconds)", z.minimumRetrySeconds, { numeric: true })}
                        </div>
                        ${listField(s, "transferAllowedFrom", "Allow zone transfer from", d.transferAllowedFrom, { placeholder: "None, besides each zone's own setting", hint: "Applies to every zone, on top of its own options." })}
                        ${listField(s, "notifyAllowedFrom", "Accept NOTIFY from", d.notifyAllowedFrom, { placeholder: "Each secondary zone's primary only" })}
                    </div>
                </details>`;
        },
        read: (r, d) => ({
            serverName: r.text("serverName"),
            listenAddresses: r.list("listenAddresses"),
            ipv6: r.text("ipv6"),
            udpPayloadSize: d.udpPayloadSize,
            defaultRecordTtl: r.int("defaultRecordTtl"),
            zoneDefaults: {
                nsTtl: r.int("zoneDefaults.nsTtl"),
                soaTtl: r.int("zoneDefaults.soaTtl"),
                responsiblePerson: r.text("zoneDefaults.responsiblePerson") || null,
                minimumRefreshSeconds: r.int("zoneDefaults.minimumRefreshSeconds"),
                minimumRetrySeconds: r.int("zoneDefaults.minimumRetrySeconds"),
            },
            transferAllowedFrom: r.list("transferAllowedFrom"),
            notifyAllowedFrom: r.list("notifyAllowedFrom"),
        }),
        confirm: (d, body) => {
            const same = d.listenAddresses.length === body.listenAddresses.length && body.listenAddresses.every(a => d.listenAddresses.includes(a));
            if (same) return Promise.resolve(true);
            return confirmDialog({
                title: "Change where DNS listens?",
                text: "Porter restarts its DNS listeners after saving. Devices that use an address you removed stop getting answers until they're pointed at one it still listens on.",
                confirmLabel: "Save and restart",
            });
        },
    },
    {
        group: "Serving", id: "encrypted-dns", title: "Encrypted DNS", saveLabel: "Save encrypted DNS", undo: true,
        blurb: "Let devices reach this server over TLS, HTTPS, or QUIC. All three use the same certificate.",
        html: d => {
            const s = "encrypted-dns";
            const cert = d.certificate;
            const certHint = cert
                ? `Issued to ${cert.subject} by ${cert.issuer}, expires ${new Date(cert.expiresAt).toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" })}.`
                : d.certificatePath ? "This file didn't load a certificate. Check the server log." : "No certificate is loaded, so TLS, HTTPS, and QUIC don't listen yet.";
            const proxyOn = d.proxyProtocolUdp && d.proxyProtocolTcp;
            const proxyMixed = d.proxyProtocolUdp !== d.proxyProtocolTcp;
            const proxySub = proxyMixed
                ? `On for ${d.proxyProtocolUdp ? `UDP only, port ${d.proxyProtocolUdpPort}` : `TCP only, port ${d.proxyProtocolTcpPort}`}. Switching it sets both.`
                : `Port ${d.proxyProtocolUdpPort} for UDP and ${d.proxyProtocolTcpPort} for TCP, so a load balancer can pass the real client address.`;
            return `
                ${toggleField(s, "doh", "DNS over HTTPS", `Port ${d.dohPort}, at /dns-query.`, d.doh)}
                ${toggleField(s, "dot", "DNS over TLS", `Port ${d.dotPort}.`, d.dot)}
                ${toggleField(s, "doq", "DNS over QUIC", `Port ${d.doqPort} over UDP.`, d.doq)}
                <div class="kv-grid">
                    ${textField(s, "certificatePath", "Certificate file", d.certificatePath, { placeholder: "/etc/porter/dns.pfx", hint: `A .pfx or .p12 file on the server, relative to the config folder or absolute. ${certHint}`, wide: true })}
                    ${textField(s, "certificatePassword", "Certificate password", "", { type: "password", placeholder: d.certificatePasswordSet ? "Set. Leave empty to keep it." : "None" })}
                </div>
                <details class="more">
                    <summary>Behind a reverse proxy</summary>
                    <div class="more-body">
                        ${toggleField(s, "plainHttpDoh", "DNS over plain HTTP, for a proxy that handles TLS", `Port ${d.plainHttpDohPort}. Trust the proxy below so its real client address header is believed.`, d.plainHttpDoh)}
                        ${toggleField(s, "proxyProtocol", "Accept the PROXY protocol on UDP and TCP", proxySub, proxyOn)}
                        <div class="kv-grid">
                            ${listField(s, "trustedProxies", "Trust these proxies", d.trustedProxies, { placeholder: "192.168.1.2", hint: "Start an entry with ! to refuse it. The first that matches decides." })}
                            ${textField(s, "realIpHeader", "Real client address header", d.realIpHeader)}
                        </div>
                    </div>
                </details>`;
        },
        read: (r, d) => {
            const path = r.text("certificatePath");
            const password = r.raw("certificatePassword");
            const proxy = r.flag("proxyProtocol");
            const untouched = proxy === (d.proxyProtocolUdp && d.proxyProtocolTcp);
            const body = {
                dot: r.flag("dot"), dotPort: d.dotPort,
                doh: r.flag("doh"), dohPort: d.dohPort,
                doq: r.flag("doq"), doqPort: d.doqPort,
                certificatePath: path || null,
                plainHttpDoh: r.flag("plainHttpDoh"), plainHttpDohPort: d.plainHttpDohPort,
                proxyProtocolUdp: untouched ? d.proxyProtocolUdp : proxy, proxyProtocolUdpPort: d.proxyProtocolUdpPort,
                proxyProtocolTcp: untouched ? d.proxyProtocolTcp : proxy, proxyProtocolTcpPort: d.proxyProtocolTcpPort,
                trustedProxies: r.list("trustedProxies"),
                realIpHeader: r.text("realIpHeader"),
            };
            // An empty password keeps the stored one, unless the file changed: a new file has none until one is typed.
            if (password !== "") body.certificatePassword = password;
            else if ((path || null) !== d.certificatePath) body.certificatePassword = "";
            return body;
        },
        aliases: { proxyProtocolUdp: "proxyProtocol", proxyProtocolTcp: "proxyProtocol" },
    },
    {
        group: "Resolving", id: "forwarding-rules", path: "forwarders/rules", title: "Forwarding rules", saveLabel: "Save forwarding rules", undo: true,
        blurb: "Names that go to forwarders of their own, such as a work domain to the office's resolver. A rule for some networks replaces the rules for everyone for the devices in them.",
        html: d => `
            <div class="rule-cards" id="${fieldId("forwarding-rules", "rows")}">${d.items.map(forwardingRuleHtml).join("")}</div>
            <p class="hint">A domain covers the names under it too. Write *.name for only the names under it, or * for every name Porter doesn't serve itself. Leave the networks empty to apply a rule to every device.</p>
            <div><button class="btn small" type="button" data-add-rule>Add a rule</button></div>`,
        wire: form => {
            const rows = form.querySelector("#" + fieldId("forwarding-rules", "rows"));
            const changed = () => {
                numberForwardingRules(form);
                form.dispatchEvent(new Event("input"));
            };
            form.querySelector("[data-add-rule]").addEventListener("click", () => {
                rows.insertAdjacentHTML("beforeend", forwardingRuleHtml({ enabled: true, domains: [], networks: [], forwarders: [] }));
                changed();
                rows.lastElementChild.querySelector('[data-part="domains"]').focus();
            });
            rows.addEventListener("click", event => {
                const button = event.target instanceof Element ? event.target.closest("[data-remove-rule]") : null;
                if (button === null) return;
                button.closest(".rule-card").remove();
                changed();
            });
            numberForwardingRules(form);
        },
        read: r => {
            numberForwardingRules(r.form);
            const words = text => text.split(/[\s,]+/).filter(item => item !== "");
            return {
                items: [...r.form.querySelectorAll(".rule-card")].map(card => ({
                    enabled: card.querySelector('[data-part="enabled"]').checked,
                    domains: words(card.querySelector('[data-part="domains"]').value),
                    networks: words(card.querySelector('[data-part="networks"]').value),
                    forwarders: card.querySelector('[data-part="forwarders"]').value.split("\n").map(parseRuleForwarder).filter(f => f !== null),
                })),
            };
        },
    },
    {
        group: "Resolving", id: "rebinding", title: "Rebinding protection", saveLabel: "Save rebinding protection", undo: true,
        blurb: "Stops a website from pointing its own name at a device inside your house. Answers from the internet that land in a private network are dropped, except for the names you list.",
        html: d => {
            const s = "rebinding";
            return `
                ${toggleField(s, "enabled", "Drop answers that point into private networks", "Names in your own zones are never filtered.", d.enabled)}
                ${listField(s, "privateNetworks", "Private networks", d.privateNetworks, { hint: "An answer with an address in one of these is dropped." })}
                ${listField(s, "privateDomains", "Names that may point inward", d.privateDomains, { hint: "These names, and the names under them, are left alone. Add a service that answers with home addresses on purpose, such as plex.direct." })}
                ${listField(s, "bypassNetworks", "Never filter for these clients", d.bypassNetworks, { hint: "Networks or single addresses. Leave empty to protect everyone." })}`;
        },
        read: r => ({
            enabled: r.flag("enabled"),
            privateNetworks: r.list("privateNetworks"),
            privateDomains: r.list("privateDomains"),
            bypassNetworks: r.list("bypassNetworks"),
        }),
    },
    {
        group: "Serving", id: "rate-limiting", title: "Rate limiting", saveLabel: "Save rate limiting", undo: true,
        blurb: "Stops one device from flooding the server. A TV stuck in a retry loop is the usual cause. Each limit counts the queries from one block of addresses, so a /32 or /128 block is one device.",
        html: d => {
            const s = "rate-limiting";
            const rows = [...d.ipv4Limits.map(l => ({ ...l, family: "ipv4" })), ...d.ipv6Limits.map(l => ({ ...l, family: "ipv6" }))];
            return `
                <div class="field">
                    <span class="field-label" id="${fieldId(s, "limits-label")}">Most queries per minute</span>
                    <div class="settings-rows" id="${fieldId(s, "rows")}" role="group" aria-labelledby="${fieldId(s, "limits-label")}">
                        <div class="settings-row limit settings-row-head" aria-hidden="true"><span>Addresses</span><span>Block size</span><span>Over UDP</span><span>Over TCP</span><span></span></div>
                        ${rows.map(limitRowHtml).join("")}
                    </div>
                    <span class="hint">0 sets no limit for that protocol. With no limits, nobody is limited.</span>
                    <div><button class="btn small" type="button" data-add-limit>Add a limit</button></div>
                </div>
                <div class="kv-grid">
                    ${textField(s, "sampleMinutes", "Count queries over (minutes)", d.sampleMinutes, { numeric: true, hint: "1 to 60. The limit is the average per minute over this window." })}
                    ${textField(s, "udpTruncationPercent", "Truncate this share of over-limit UDP answers (%)", d.udpTruncationPercent, { numeric: true, hint: "A truncated answer tells the device to retry over TCP. The rest are dropped: 100 drops none, 0 drops all." })}
                </div>
                ${listField(s, "bypassNetworks", "Never limit", d.bypassNetworks, { placeholder: "192.168.1.2, 10.0.0.0/8", hint: "This host is never limited either." })}`;
        },
        wire: form => {
            const rows = form.querySelector("#" + fieldId("rate-limiting", "rows"));
            form.querySelector("[data-add-limit]").addEventListener("click", () => {
                rows.insertAdjacentHTML("beforeend", limitRowHtml(NEW_LIMIT));
                numberRows(form);
                rows.lastElementChild.querySelector("select").focus();
                form.dispatchEvent(new Event("input"));
            });
            rows.addEventListener("click", event => {
                const button = event.target instanceof Element ? event.target.closest("[data-remove-row]") : null;
                if (button === null) return;
                button.closest(".settings-row").remove();
                numberRows(form);
                form.dispatchEvent(new Event("input"));
            });
            rows.addEventListener("change", () => numberRows(form));
            numberRows(form);
        },
        read: r => {
            numberRows(r.form);
            const limits = { ipv4: [], ipv6: [] };
            for (const row of r.form.querySelectorAll(".settings-row.limit[data-row]")) {
                const family = row.querySelector("select").value;
                const key = row.dataset.key;
                limits[family].push({
                    prefixLength: r.int(`${key}.prefixLength`),
                    udpPerMinute: r.int(`${key}.udpPerMinute`),
                    tcpPerMinute: r.int(`${key}.tcpPerMinute`),
                });
            }
            return {
                ipv4Limits: limits.ipv4,
                ipv6Limits: limits.ipv6,
                sampleMinutes: r.int("sampleMinutes"),
                udpTruncationPercent: r.int("udpTruncationPercent"),
                bypassNetworks: r.list("bypassNetworks"),
            };
        },
    },
    {
        group: "Serving", id: "tsig-keys", title: "TSIG keys", saveLabel: "Save keys", undo: false,
        blurb: "Shared secrets for zone transfers, NOTIFY, and dynamic updates. A secret is shown once, when Porter makes it; after that only its name and algorithm are.",
        html: d => {
            const s = "tsig-keys";
            return `
                <div class="settings-rows" id="${fieldId(s, "rows")}">
                    <div class="settings-row tsig settings-row-head" aria-hidden="true"><span>Name</span><span>Algorithm</span><span>Secret</span><span></span></div>
                    ${d.keys.map(k => tsigRowHtml(k, true)).join("")}
                </div>
                <p class="muted empty-rows" ${d.keys.length ? "hidden" : ""}>No keys yet.</p>
                <div><button class="btn small" type="button" data-add-key>Add key</button></div>`;
        },
        wire: form => {
            const rows = form.querySelector("#" + fieldId("tsig-keys", "rows"));
            const refresh = () => {
                numberRows(form);
                form.querySelector(".empty-rows").hidden = rows.querySelector("[data-row]") !== null;
                form.dispatchEvent(new Event("input"));
            };
            form.querySelector("[data-add-key]").addEventListener("click", () => {
                rows.insertAdjacentHTML("beforeend", tsigRowHtml({ name: "", algorithm: "hmac-sha256" }, false));
                refresh();
                rows.lastElementChild.querySelector("input").focus();
            });
            rows.addEventListener("click", event => {
                const button = event.target instanceof Element ? event.target.closest("[data-remove-row]") : null;
                if (button === null) return;
                button.closest(".settings-row").remove();
                refresh();
            });
            numberRows(form);
        },
        read: r => {
            numberRows(r.form);
            return {
                keys: [...r.form.querySelectorAll(".settings-row.tsig[data-row]")].map(row => {
                    const key = row.dataset.key;
                    const secret = r.raw(`${key}.secret`).trim();
                    const body = { name: r.text(`${key}.name`), algorithm: r.text(`${key}.algorithm`) };
                    if (secret !== "") body.secret = secret;
                    return body;
                }),
            };
        },
        dataOf: saved => ({ keys: saved.keys }),
        after: saved => {
            if (saved.generatedSecrets.length > 0) showSecrets(saved.generatedSecrets);
        },
    },
    {
        group: "Console and access", id: "console", title: "Web console", saveLabel: "Save web console", undo: false,
        blurb: `Where this page is served. A change to the addresses or ports can lock you out, so the old address keeps working for ${FORMER_ADDRESS_MINUTES} minutes after you save, and this page moves to the new one.`,
        html: d => {
            const s = "console";
            const cert = d.loadedCertificate;
            const certHint = cert
                ? `Serving ${cert.subject}, issued by ${cert.issuer}, which expires ${formatDate(cert.expiresAt)}.`
                : d.https ? "No certificate is loaded, so HTTPS isn't listening. Check the server log." : "";
            return `
                <div class="kv-grid">
                    ${listField(s, "listenAddresses", "Listen on", d.listenAddresses, { hint: "IP addresses on this host, such as 192.168.1.2. 0.0.0.0 and :: mean every address." })}
                    ${textField(s, "httpPort", "HTTP port", d.httpPort, { numeric: true })}
                    ${textField(s, "httpsPort", "HTTPS port", d.httpsPort, { numeric: true })}
                </div>
                ${toggleField(s, "https", "Serve the console over HTTPS", "Sign-in needs HTTPS, unless the console is reached at localhost or through a proxy that handles TLS.", d.https)}
                <div class="kv-grid">
                    ${selectField(s, "certificate", "HTTPS certificate", d.certificate, [["file", "A certificate file"], ["selfSigned", "Self-signed, made by Porter"]])}
                </div>
                <div class="kv-grid" id="${fieldId(s, "file-wrap")}" ${d.certificate === "file" ? "" : "hidden"}>
                    ${textField(s, "certificatePath", "Certificate file", d.certificatePath, { placeholder: "/etc/porter/console.pfx", hint: `A .pfx or .p12 file on the server, relative to the config folder or absolute. ${certHint}`, wide: true })}
                    ${textField(s, "certificatePassword", "Certificate password", "", { type: "password", placeholder: d.certificatePasswordSet ? "Set. Leave empty to keep it." : "None" })}
                </div>
                ${toggleField(s, "redirectHttp", "Send HTTP visitors to HTTPS", "Leave off when a reverse proxy already does it.", d.redirectHttp)}
                ${toggleField(s, "http3", "HTTP/3", "Over QUIC on the HTTPS port.", d.http3)}
                <details class="more">
                    <summary>Behind a reverse proxy, and framing</summary>
                    <div class="more-body">
                        <div class="kv-grid">
                            ${listField(s, "trustedProxies", "Trust these reverse proxies", d.trustedProxies, { placeholder: "127.0.0.1", hint: "Their forwarded headers and real client address header are believed. Start an entry with ! to refuse it. The first that matches decides." })}
                            ${textField(s, "realIpHeader", "Real client address header", d.realIpHeader)}
                        </div>
                        ${textField(s, "frameAncestors", "Pages that may show the console in a frame", d.frameAncestors, { hint: "A frame-ancestors list: 'none' for no page, 'self', or addresses such as https://grafana.home.", wide: true })}
                    </div>
                </details>`;
        },
        wire: form => {
            const choice = form.querySelector(`[data-field="certificate"]`);
            const wrap = form.querySelector("#" + fieldId("console", "file-wrap"));
            choice.addEventListener("change", () => {
                wrap.hidden = choice.value !== "file";
            });
        },
        read: (r, d) => {
            const certificate = r.text("certificate");
            const path = certificate === "file" ? r.text("certificatePath") || null : null;
            const password = r.raw("certificatePassword");
            const body = {
                listenAddresses: r.list("listenAddresses"),
                httpPort: r.int("httpPort"),
                https: r.flag("https"),
                httpsPort: r.int("httpsPort"),
                certificate,
                certificatePath: path,
                redirectHttp: r.flag("redirectHttp"),
                http3: r.flag("http3"),
                trustedProxies: r.list("trustedProxies"),
                realIpHeader: r.text("realIpHeader"),
                frameAncestors: r.text("frameAncestors"),
            };
            // An empty password keeps the stored one, unless the file changed: a new file has none until one is typed.
            if (password !== "") body.certificatePassword = password;
            else if (path !== null && path !== d.certificatePath) body.certificatePassword = "";
            return body;
        },
        confirm: (d, body) => {
            const target = consoleUrl(d, body);
            if (target === null) return Promise.resolve(true);
            return confirmDialog({
                title: "Move the console?",
                text: `After saving, Porter restarts the console at ${target} and this page moves there. This address keeps answering for ${FORMER_ADDRESS_MINUTES} minutes, so you can come back if the new one doesn't load.`,
                confirmLabel: "Save and move",
                danger: false,
            });
        },
        after: (saved, before) => {
            const target = consoleUrl(before, saved);
            if (target !== null) follow(target);
        },
    },
    {
        group: "Console and access", id: "sign-in", title: "Sign-in", saveLabel: "Save sign-in", undo: false, access: SIGN_IN_ACCESS,
        blurb: "People sign in through Keycloak, and the group map gives each Keycloak group a local group's permissions. Local users, the admin among them, sign in with a password even while Keycloak is down.",
        fetch: async () => {
            const [settings, groups] = await Promise.all([api.get("/settings/sign-in"), api.get("/groups")]);
            return { ...settings, groupNames: groups.items.map(g => g.name) };
        },
        // A save answers with the settings alone, so the group names come from the load before it.
        dataOf: (saved, previous) => ({ ...saved, groupNames: saved.groupNames ?? previous?.groupNames ?? [] }),
        html: d => {
            const s = "sign-in";
            const o = d.oidc;
            const mapId = fieldId(s, "oidc.groupMap");
            return `
                ${toggleField(s, "oidc.enabled", "Sign in through Keycloak", "Saving a change to how Porter reaches Keycloak restarts the console for a moment.", o.enabled)}
                <div class="kv-grid">
                    ${textField(s, "oidc.authority", "Keycloak realm address", o.authority, { placeholder: "https://keycloak.home/realms/home", wide: true })}
                    ${textField(s, "oidc.clientId", "Client ID", o.clientId)}
                    ${textField(s, "oidc.clientSecret", "Client secret", "", { type: "password", placeholder: o.clientSecretSet ? "Set. Paste a new one to replace it." : "None" })}
                    ${listField(s, "oidc.scopes", "Scopes", o.scopes, { placeholder: "openid, profile, email" })}
                </div>
                ${o.clientSecretSet ? toggleField(s, "clearSecret", "Remove the stored client secret", "Only a public client in Keycloak signs people in without one.", false) : ""}
                <details class="more">
                    <summary>Metadata address and sign-up</summary>
                    <div class="more-body">
                        ${textField(s, "oidc.metadataAddress", "Metadata address", o.metadataAddress, { placeholder: "Found from the realm address when left empty", wide: true })}
                        ${toggleField(s, "oidc.allowSignUp", "Create an account on first sign-in", "Off turns away anyone who hasn't signed in before.", o.allowSignUp)}
                        ${toggleField(s, "oidc.signUpOnlyMappedGroups", "Only for people in a mapped group", "Someone in no mapped group is turned away, new or returning.", o.signUpOnlyMappedGroups)}
                    </div>
                </details>
                <fieldset class="field" data-field="oidc.groupMap" aria-describedby="${mapId}-error">
                    <legend>Group access</legend>
                    <div class="settings-rows" id="${fieldId(s, "map-rows")}">
                        <div class="settings-row groupmap settings-row-head" aria-hidden="true"><span>Keycloak group</span><span>Local group</span><span></span></div>
                        ${o.groupMap.map(entry => groupMapRowHtml(entry, d.groupNames)).join("")}
                    </div>
                    <p class="muted empty-rows" ${o.groupMap.length ? "hidden" : ""}>No groups are mapped, so Keycloak users keep the groups set on the Users page.</p>
                    <span class="hint">At each sign-in, a Keycloak user's local groups are set from the groups they're in. A local group's permissions are set on the Users page.</span>
                    <div><button class="btn small" type="button" data-add-map>Map a group</button></div>
                    <p class="err" id="${mapId}-error" role="alert"></p>
                </fieldset>
                <div class="kv-grid">
                    ${textField(s, "idleTimeoutSeconds", "Sign people out after (minutes idle)", d.idleTimeoutSeconds / 60, { numeric: true, hint: "From 1 minute to 7 days (10080 minutes). Covers everyone." })}
                </div>`;
        },
        wire: form => {
            const rows = form.querySelector("#" + fieldId("sign-in", "map-rows"));
            const refresh = () => {
                form.querySelector(".empty-rows").hidden = rows.querySelector("[data-map-row]") !== null;
                form.dispatchEvent(new Event("input"));
            };
            form.querySelector("[data-add-map]").addEventListener("click", () => {
                rows.insertAdjacentHTML("beforeend", groupMapRowHtml({ keycloakGroup: "", group: "" }, view.states.get("sign-in").data.groupNames));
                refresh();
                rows.lastElementChild.querySelector("input").focus();
            });
            rows.addEventListener("click", event => {
                const button = event.target instanceof Element ? event.target.closest("[data-remove-row]") : null;
                if (button === null) return;
                button.closest(".settings-row").remove();
                refresh();
            });
        },
        read: r => {
            const text = r.text("idleTimeoutSeconds");
            const minutes = Number(text);
            if (text === "" || !Number.isFinite(minutes)) r.errors.idleTimeoutSeconds = [text === "" ? "Required." : "Enter a number of minutes."];
            const oidc = {
                enabled: r.flag("oidc.enabled"),
                authority: r.text("oidc.authority") || null,
                clientId: r.text("oidc.clientId") || null,
                scopes: r.list("oidc.scopes"),
                metadataAddress: r.text("oidc.metadataAddress") || null,
                allowSignUp: r.flag("oidc.allowSignUp"),
                signUpOnlyMappedGroups: r.flag("oidc.signUpOnlyMappedGroups"),
                groupMap: [...r.form.querySelectorAll("[data-map-row]")].map(row => ({
                    keycloakGroup: row.querySelector('[data-part="keycloakGroup"]').value.trim(),
                    group: row.querySelector('[data-part="group"]').value,
                })),
            };
            // An empty secret field keeps the stored secret; the switch removes it.
            const secret = r.raw("oidc.clientSecret");
            if (secret !== "") oidc.clientSecret = secret;
            else if (r.flag("clearSecret")) oidc.clientSecret = "";
            return { oidc, idleTimeoutSeconds: Math.round(minutes * 60) };
        },
    },
    {
        group: "Keeping records", id: "logging", title: "Logging", saveLabel: "Save logging", undo: true,
        blurb: "What Porter remembers about the queries it answers, for how long, and where its own log goes.",
        html: (d, me) => {
            const s = "logging";
            const canDelete = holds(me, "logs", "delete") && holds(me, "dashboard", "delete");
            return `
                <h3 class="settings-sub">Query history</h3>
                ${toggleField(s, "queryHistory.enabled", "Keep every query", "The Queries page lists them. With this off, the charts still count.", d.queryHistory.enabled)}
                <div class="kv-grid">
                    ${textField(s, "queryHistory.retentionDays", "Keep queries for (days)", d.queryHistory.retentionDays, { numeric: true, hint: "From 1 to 3650." })}
                    ${textField(s, "statsRetentionDays", "Keep charts for (days)", d.statsRetentionDays ?? "", { numeric: true, hint: "Leave empty to keep them forever." })}
                </div>
                ${toggleField(s, "queryHistory.hideAddresses", "Hide who asked", "Stores a scrambled stand-in for each device and address from now on. Queries already kept stay as they are, and per-device charts stop.", d.queryHistory.hideAddresses)}
                <h3 class="settings-sub">Server log</h3>
                <div class="kv-grid">
                    ${textField(s, "serverLog.retentionDays", "Keep log files for (days)", d.serverLog.retentionDays, { numeric: true, hint: "0 keeps every file." })}
                    ${textField(s, "serverLog.folder", "Log folder", d.serverLog.folder, { hint: "Inside the config folder unless it starts with a slash." })}
                </div>
                ${toggleField(s, "serverLog.localTime", "Write times in the server's time zone", "Otherwise the log is in UTC.", d.serverLog.localTime)}
                ${toggleField(s, "serverLog.logQueries", "Also write every query into the server log", "Query history already keeps them. This makes the log files large.", d.serverLog.logQueries)}
                ${textField(s, "loki.url", "Send the log to Loki at", d.loki.url, { wide: true, placeholder: "https://loki.example/loki/api/v1/push", hint: "Loki's push address. Leave empty to send the log nowhere." })}
                <h3 class="settings-sub">Start over</h3>
                <div class="button-row">
                    <button class="btn danger" type="button" data-delete-history ${canDelete ? "" : "disabled"}>Delete all charts and history</button>
                </div>
                ${canDelete ? "" : `<p class="hint">Needs ${esc(FLAG_LABELS.delete)} on Logs and on Dashboard.</p>`}`;
        },
        read: r => {
            const stats = r.text("statsRetentionDays");
            return {
                queryHistory: {
                    enabled: r.flag("queryHistory.enabled"),
                    retentionDays: r.int("queryHistory.retentionDays"),
                    hideAddresses: r.flag("queryHistory.hideAddresses"),
                },
                statsRetentionDays: stats === "" ? null : r.int("statsRetentionDays"),
                serverLog: {
                    retentionDays: r.int("serverLog.retentionDays"),
                    folder: r.text("serverLog.folder"),
                    localTime: r.flag("serverLog.localTime"),
                    logQueries: r.flag("serverLog.logQueries"),
                },
                loki: { url: r.text("loki.url") },
            };
        },
        wire: form => {
            form.querySelector("[data-delete-history]")?.addEventListener("click", async () => {
                const confirmed = await confirmDialog({
                    title: "Delete all charts and history?",
                    text: "Every stored query and every chart's counts are deleted, and can't be brought back. Porter keeps counting from now.",
                    confirmLabel: "Delete everything",
                });
                if (!confirmed) return;
                try {
                    await api.delete("/queries");
                    await api.delete("/stats");
                    toast("Deleted all charts and history.");
                } catch (error) {
                    toast(errorText(error), { level: "error" });
                }
            });
        },
    },
    {
        group: "Keeping records", id: "backup", title: "Backup and restore", kind: "actions", access: BACKUP_ACCESS,
        blurb: "One file with the parts you pick, each a whole copy taken while Porter runs. Restoring shows what a file holds, lets you pick which parts to put back, and restarts Porter onto them.",
        html: (d, me) => `
            <fieldset class="field">
                <legend>Parts to include</legend>
                <div class="check-list">
                    ${BACKUP_PARTS.map(part => partCheckHtml("backup-part", part, me, "download", part.included)).join("")}
                </div>
            </fieldset>
            <div class="button-row">
                <button class="btn" type="button" data-download>Download backup</button>
                <button class="btn" type="button" data-restore>Restore from a file</button>
            </div>
            <p class="err" id="backup-error" role="alert"></p>`,
        wire: form => {
            form.querySelector("[data-download]").addEventListener("click", () => {
                const parts = [...form.querySelectorAll('input[name="backup-part"]:checked')].map(input => input.value);
                if (parts.length === 0) {
                    setError(form, "backup-error", "Pick at least one part.");
                    return;
                }
                setError(form, "backup-error", null);
                const link = document.createElement("a");
                link.href = apiUrl(`/backup?parts=${encodeURIComponent(parts.join(","))}`);
                link.download = "";
                document.body.append(link);
                link.click();
                link.remove();
                toast("Downloading the backup.");
            });
            form.querySelector("[data-restore]").addEventListener("click", () => openRestoreSheet(view.me));
        },
    },
];

// The sections of one group sit together in the list, with the groups in the order each first appears.
const GROUPS = [...new Set(SECTIONS.map(s => s.group))];
SECTIONS.sort((a, b) => GROUPS.indexOf(a.group) - GROUPS.indexOf(b.group));

const BUILT = SECTIONS.filter(s => !s.later);

function limitRowHtml(limit) {
    const families = [["ipv4", "IPv4"], ["ipv6", "IPv6"]];
    return `
        <div class="settings-row limit" data-row>
            <select class="input" aria-label="Addresses" data-part="family">${families.map(([v, text]) => `<option value="${v}" ${limit.family === v ? "selected" : ""}>${text}</option>`).join("")}</select>
            <input class="input" inputmode="numeric" aria-label="Block size in bits" data-part="prefixLength" value="${esc(limit.prefixLength)}">
            <input class="input" inputmode="numeric" aria-label="Queries per minute over UDP" data-part="udpPerMinute" value="${esc(limit.udpPerMinute)}">
            <input class="input" inputmode="numeric" aria-label="Queries per minute over TCP" data-part="tcpPerMinute" value="${esc(limit.tcpPerMinute)}">
            <button class="btn small quiet" type="button" data-remove-row>Remove</button>
            <p class="err" role="alert"></p>
        </div>`;
}

const FORWARDER_PROTOCOLS = [["udp", "UDP"], ["tcp", "TCP"], ["tls", "DNS over TLS"], ["https", "DNS over HTTPS"], ["quic", "DNS over QUIC"]];

function forwarderRowHtml(forwarder) {
    return `
        <div class="settings-row forwarder" data-row data-list="forwarders">
            <select class="input" aria-label="Protocol" data-part="protocol">${FORWARDER_PROTOCOLS.map(([v, text]) => `<option value="${v}" ${forwarder.protocol === v ? "selected" : ""}>${text}</option>`).join("")}</select>
            <input class="input mono" aria-label="Forwarder address" data-part="address" value="${esc(forwarder.address)}" autocomplete="off" spellcheck="false">
            <span class="forwarder-health muted" data-health></span>
            <button class="btn small quiet" type="button" data-remove-row>Remove</button>
            <p class="err" role="alert"></p>
        </div>`;
}

const DNSSEC_MARK = "+dnssec";

/** A rule's forwarder as its line of text: the protocol, the address, and +dnssec when its answers are validated. */
function ruleForwarderLine(forwarder) {
    return `${forwarder.protocol} ${forwarder.address}${forwarder.dnssecValidation ? " " + DNSSEC_MARK : ""}`;
}

/** Reads a forwarder's line. A line with no protocol in front is UDP, and an empty line is nothing. */
function parseRuleForwarder(line) {
    let text = line.trim();
    if (text === "") return null;
    const dnssecValidation = text.toLowerCase().endsWith(DNSSEC_MARK);
    if (dnssecValidation) text = text.slice(0, -DNSSEC_MARK.length).trim();
    const space = text.indexOf(" ");
    const first = (space < 0 ? text : text.slice(0, space)).toLowerCase();
    const named = space > 0 && FORWARDER_PROTOCOLS.some(([v]) => v === first);
    return { protocol: named ? first : "udp", address: named ? text.slice(space + 1).trim() : text, dnssecValidation };
}

function forwardingRuleHtml(rule) {
    return `
        <div class="rule-card" data-rule>
            <div class="rule-card-head">
                <label class="check-line"><input type="checkbox" data-part="enabled" ${rule.enabled ? "checked" : ""}> <span>On</span></label>
                <button class="btn small quiet" type="button" data-remove-rule>Remove</button>
            </div>
            <div class="field">
                <label>Domains <input class="input mono" data-part="domains" value="${esc(rule.domains.join(", "))}" placeholder="corp.example, *.lab.test" autocomplete="off" spellcheck="false"></label>
                <p class="err" data-error="domains" role="alert"></p>
            </div>
            <div class="field">
                <label>Only for these networks <input class="input mono" data-part="networks" value="${esc(rule.networks.join(", "))}" placeholder="Every device" autocomplete="off" spellcheck="false"></label>
                <p class="err" data-error="networks" role="alert"></p>
            </div>
            <div class="field">
                <label>Forwarders, one a line <textarea class="input mono" rows="3" data-part="forwarders" placeholder="tls dns.quad9.net (9.9.9.9:853) +dnssec" spellcheck="false">${esc(rule.forwarders.map(ruleForwarderLine).join("\n"))}</textarea></label>
                <span class="hint">Start a line with udp, tcp, tls, https, or quic. Without one it is UDP. End it with +dnssec to validate that forwarder's answers.</span>
                <p class="err" data-error="forwarders" role="alert"></p>
            </div>
        </div>`;
}

/** Names each rule's controls by the request field they fill, such as items[1].domains, with its error line. */
function numberForwardingRules(form) {
    [...form.querySelectorAll(".rule-card")].forEach((card, i) => {
        for (const part of ["domains", "networks", "forwarders"]) {
            const key = `items[${i}].${part}`;
            const errorId = fieldId("forwarding-rules", key) + "-error";
            card.querySelector(`[data-error="${part}"]`).id = errorId;
            const control = card.querySelector(`[data-part="${part}"]`);
            control.dataset.field = key;
            control.setAttribute("aria-describedby", errorId);
        }
    });
}

/** Shows each saved forwarder's health beside its row. A row not saved yet has none to show. */
async function showForwarderHealth(form) {
    let items;
    try {
        items = (await api.get("/settings/forwarders/health")).items;
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        return;
    }
    for (const row of form.querySelectorAll(".settings-row.forwarder[data-row]")) {
        const protocol = row.querySelector('[data-part="protocol"]').value;
        const address = row.querySelector('[data-part="address"]').value.trim();
        const health = items.find(item => item.protocol === protocol && item.address === address);
        const cell = row.querySelector("[data-health]");
        if (!health || health.status === "untested") {
            cell.textContent = health ? "Not checked yet" : "";
        } else if (health.status === "up") {
            cell.innerHTML = `<span class="chip good">Answering</span> ${esc(Math.round(health.latencyMs))} ms`;
        } else {
            cell.innerHTML = `<span class="chip blocked">Not answering</span> ${esc(health.lastError ?? "")}`;
        }
    }
}

/** Offers the well-known resolvers: picking one adds its addresses for the protocol chosen beside it. */
async function showForwarderPresets(form, changed) {
    let presets;
    try {
        presets = (await api.get("/settings/forwarders/presets")).items;
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        return;
    }
    const slot = form.querySelector("#" + fieldId("forwarders", "presets"));
    const rows = form.querySelector("#" + fieldId("forwarders", "rows"));
    slot.innerHTML = `
        <label class="sr-only" for="fw-preset">Add a well-known resolver</label>
        <select class="input" id="fw-preset"><option value="">Add a well-known resolver…</option>${presets.map((preset, i) => `<option value="${i}">${esc(preset.name)}</option>`).join("")}</select>
        <label class="sr-only" for="fw-preset-protocol">Over</label>
        <select class="input" id="fw-preset-protocol">${FORWARDER_PROTOCOLS.filter(([v]) => v !== "tcp").map(([v, text]) => `<option value="${v}">${text}</option>`).join("")}</select>`;
    const pick = slot.querySelector("#fw-preset");
    pick.addEventListener("change", () => {
        const preset = presets[Number(pick.value)];
        const protocol = slot.querySelector("#fw-preset-protocol").value;
        pick.value = "";
        if (!preset) return;
        const addresses = preset[protocol] ?? [];
        if (addresses.length === 0) {
            toast(`${preset.name} has no ${FORWARDER_PROTOCOLS.find(([v]) => v === protocol)[1]} address.`, { level: "warning" });
            return;
        }
        for (const address of addresses) rows.insertAdjacentHTML("beforeend", forwarderRowHtml({ protocol, address }));
        changed();
    });
}

function tsigRowHtml(key, existing) {
    const algorithm = key.algorithm === "hmac-md5.sig-alg.reg.int" ? "hmac-md5" : key.algorithm;
    const choices = TSIG_ALGORITHMS.includes(algorithm) ? TSIG_ALGORITHMS : [algorithm, ...TSIG_ALGORITHMS];
    return `
        <div class="settings-row tsig" data-row>
            <input class="input" aria-label="Key name" data-part="name" value="${esc(key.name)}" autocomplete="off" spellcheck="false">
            <select class="input" aria-label="Algorithm" data-part="algorithm">${choices.map(a => `<option ${a === algorithm ? "selected" : ""}>${esc(a)}</option>`).join("")}</select>
            <input class="input" type="password" aria-label="Secret" data-part="secret" autocomplete="new-password" placeholder="${existing ? "Kept unless you paste one" : "Made when you save"}">
            <button class="btn small quiet" type="button" data-remove-row>Remove</button>
            <p class="err" role="alert"></p>
        </div>`;
}

/**
 * Names each row's controls by the request field they fill, such as `keys[2].name` or `ipv6Limits[0].udpPerMinute`,
 * and points them at the row's error line. Rate limits count IPv4 and IPv6 rows separately, as the body lists them.
 */
function numberRows(form) {
    const section = form.dataset.section;
    const counts = {};
    for (const row of form.querySelectorAll(".settings-row[data-row]")) {
        const family = row.querySelector('[data-part="family"]')?.value;
        const list = row.dataset.list ?? (family ? `${family}Limits` : "keys");
        const index = counts[list] ?? 0;
        counts[list] = index + 1;
        const key = `${list}[${index}]`;
        const errorId = fieldId(section, key) + "-error";
        row.dataset.key = key;
        row.querySelector(".err").id = errorId;
        for (const control of row.querySelectorAll("[data-part]")) {
            if (control.dataset.part === "family") continue;
            control.dataset.field = `${key}.${control.dataset.part}`;
            control.setAttribute("aria-describedby", errorId);
        }
        row.querySelector('[data-part="family"]')?.setAttribute("aria-describedby", errorId);
    }
}

/** Shows the secrets a save made, once, with a copy button for each. */
function showSecrets(secrets) {
    const body = `
        <p>Copy ${secrets.length === 1 ? "this secret" : "these secrets"} now: Porter won't show ${secrets.length === 1 ? "it" : "them"} again. The other side of each zone transfer or update needs the same name, algorithm, and secret.</p>
        ${secrets.map((s, i) => `
            <div class="field">
                <label for="secret-${i}">${esc(s.name)}</label>
                <div class="copy-row">
                    <input class="input secret" id="secret-${i}" readonly value="${esc(s.secret)}">
                    <button class="btn" type="button" data-copy="${i}">Copy</button>
                </div>
            </div>`).join("")}`;
    const dialog = sheet(SECRETS_SHEET, secrets.length === 1 ? "New TSIG secret" : "New TSIG secrets", body, `<button class="btn primary" type="submit">Done</button>`);
    for (const button of dialog.querySelectorAll("[data-copy]")) wireCopy(button, dialog.querySelector("#secret-" + button.dataset.copy));
    showModal(dialog);
    dialog.querySelector("#secret-0")?.select();
}

// The page

let view = null;
let watchingUnload = false;

/** Draws the page for the URL. Called on every change of URL while the page is showing. */
export function renderSettings(main, { page, route, me }) {
    if (!watchingUnload) {
        watchingUnload = true;
        addEventListener("beforeunload", event => {
            if (view !== null && BUILT.some(s => view.states.get(s.id)?.dirty)) event.preventDefault();
        });
    }

    if (view === null) {
        view = { root: null, me, states: new Map(BUILT.map(s => [s.id, { data: null, baseline: null, dirty: false, loading: false }])) };
        view.root = document.createElement("div");
        view.root.className = "settings-page";
        view.root.innerHTML = `
            <div class="page-head"><div><h1 tabindex="-1">${esc(page.title)}</h1><p>${esc(page.blurb)}</p></div></div>
            <div class="settings-layout">
                <nav class="toc" id="settings-nav" aria-label="Settings sections">${tocHtml()}</nav>
                <div id="settings-content"></div>
            </div>`;
        view.root.querySelector("#settings-nav").addEventListener("click", event => {
            const link = event.target instanceof Element ? event.target.closest("a[data-section]") : null;
            if (link === null || event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return;
            event.preventDefault();
            navigate(link.getAttribute("href"), { replace: true });
        });
    }

    if (!main.contains(view.root)) {
        // Coming back to the page keeps unsaved edits; sections without any load again when shown.
        main.replaceChildren(view.root);
        for (const state of view.states.values()) if (!state.dirty) state.data = null;
    }

    view.me = me;
    const first = BUILT.find(s => canView(me, s)) ?? BUILT[0];
    const wanted = route.rest.length <= 1 ? (route.rest[0] ?? first.id) : null;
    const section = SECTIONS.find(s => s.id === wanted);
    for (const link of view.root.querySelectorAll("#settings-nav a")) {
        if (section !== undefined && link.dataset.section === section.id) link.setAttribute("aria-current", "true");
        else link.removeAttribute("aria-current");
    }

    const content = view.root.querySelector("#settings-content");
    for (const child of content.children) child.hidden = true;

    if (section === undefined) {
        showPanel(content, "missing", `<div class="panel"><div class="empty"><strong>Nothing is here</strong>There's no settings section at this address.<br><a class="btn" href="${ROOT}">Go to Settings</a></div></div>`);
        return;
    }
    if (section.later) {
        showPanel(content, "later-" + section.id, `<div class="panel"><div class="empty"><strong>${esc(section.title)}</strong>${esc(section.later)}</div></div>`);
        return;
    }
    if (!canView(me, section)) {
        const access = accessOf(section);
        showPanel(content, "no-view-" + access.section, `<div class="panel"><div class="empty"><strong>No access</strong>Seeing this section needs ${esc(needsText(access, access.view))}.</div></div>`);
        return;
    }

    let form = content.querySelector(`form[data-section="${section.id}"]`);
    if (form === null) {
        form = document.createElement("form");
        form.className = "panel section";
        form.dataset.section = section.id;
        form.noValidate = true;
        form.innerHTML = `<div class="empty">Loading…</div>`;
        content.append(form);
        wireForm(section, form);
    }
    form.hidden = false;

    const state = view.states.get(section.id);
    if (state.data === null && !state.loading) load(section, form);
}

function showPanel(content, key, html) {
    let panel = content.querySelector(`[data-panel="${key}"]`);
    if (panel === null) {
        panel = document.createElement("div");
        panel.dataset.panel = key;
        panel.innerHTML = html;
        content.append(panel);
    }
    panel.hidden = false;
}

function tocHtml() {
    let html = "";
    let group = null;
    for (const s of SECTIONS) {
        if (s.group !== group) {
            group = s.group;
            html += `<span class="toc-label">${esc(group)}</span>`;
        }
        html += s.later
            ? `<a href="${sectionUrl(s.id)}" data-section="${s.id}" class="later">${esc(s.title)}<span class="soon">Later</span></a>`
            : `<a href="${sectionUrl(s.id)}" data-section="${s.id}">${esc(s.title)}<span class="dirty" hidden><span class="sr-only">, unsaved changes</span></span></a>`;
    }
    return html;
}

async function load(section, form) {
    const state = view.states.get(section.id);
    state.loading = true;
    // A form drawn from data since dropped, such as before a restore, isn't left editable while it reloads.
    form.innerHTML = `<div class="empty">Loading…</div>`;
    try {
        if (section.kind === "actions") {
            state.data = {};
        } else {
            const data = section.fetch ? await section.fetch() : await api.get(`/settings/${section.path ?? section.id}`);
            state.data = section.dataOf ? section.dataOf(data, null) : data;
        }
        draw(section, form);
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        form.innerHTML = `<div class="empty"><strong>${error.code === "forbidden" ? "No access" : "This didn't load"}</strong>${esc(errorText(error))}<br><button class="btn" type="button" data-retry>Try again</button></div>`;
        form.querySelector("[data-retry]").addEventListener("click", () => load(section, form));
    } finally {
        state.loading = false;
    }
}

/**
 * Draws a section's form from its saved data, which drops any unsaved edits. A section of actions has no save bar
 * and nothing to mark unsaved.
 */
function draw(section, form) {
    const state = view.states.get(section.id);
    const access = accessOf(section);
    const editable = canChange(view.me, section);
    const header = `
        <header><h2>${esc(section.title)}</h2><p>${esc(section.blurb)}</p></header>
        ${editable ? "" : `<p class="notice section-notice">Changing this needs ${esc(needsText(access, access.change))}.</p>`}`;

    if (section.kind === "actions") {
        form.innerHTML = `${header}<fieldset class="body" ${editable ? "" : "disabled"}>${section.html(state.data, view.me)}</fieldset>`;
        section.wire?.(form);
        return;
    }

    form.innerHTML = `
        ${header}
        <fieldset class="body" ${editable ? "" : "disabled"}>${section.html(state.data, view.me)}</fieldset>
        <div class="save-bar" hidden>
            <span class="msg">Unsaved changes</span>
            <p class="err" id="${fieldId(section.id, "save")}-error" role="alert"></p>
            <button class="btn small" type="button" data-discard>Discard</button>
            <button class="btn small primary" type="submit">${esc(section.saveLabel)}</button>
        </div>`;
    section.wire?.(form);
    state.baseline = snapshot(form);
    setDirty(section, form, false);
    section.decorate?.(form, view.me);
}

/** Everything the user can change in a form, as one string to compare. */
function snapshot(form) {
    return JSON.stringify([...form.querySelectorAll("input, select, textarea")].map(c => (c.type === "checkbox" || c.type === "radio" ? c.checked : c.value)));
}

function setDirty(section, form, dirty) {
    view.states.get(section.id).dirty = dirty;
    const bar = form.querySelector(".save-bar");
    if (bar !== null) bar.hidden = !dirty;
    view.root.querySelector(`#settings-nav a[data-section="${section.id}"] .dirty`)?.toggleAttribute("hidden", !dirty);
}

function wireForm(section, form) {
    const changed = () => {
        const state = view.states.get(section.id);
        if (state.baseline === null) return;
        setDirty(section, form, snapshot(form) !== state.baseline);
    };
    form.addEventListener("input", changed);
    form.addEventListener("change", changed);
    form.addEventListener("click", event => {
        if (event.target instanceof Element && event.target.closest("[data-discard]")) {
            draw(section, form);
            toast(`Discarded changes to ${section.title.toLowerCase()}.`);
        }
    });
    form.addEventListener("submit", event => {
        event.preventDefault();
        if (section.kind !== "actions") save(section, form);
    });
}

function clearErrors(form) {
    for (const element of form.querySelectorAll(".err")) {
        if (element.id) setError(form, element.id, null);
        else element.textContent = "";
    }
}

/**
 * Shows field errors beside their controls, by request field. A message with no control to sit beside goes to the
 * save bar. Collapsed or hidden fields with an error are opened.
 */
function showErrors(section, form, errors) {
    const leftover = [];
    let first = null;
    for (const [field, messages] of Object.entries(errors)) {
        const name = section.aliases?.[field] ?? field;
        const control = form.querySelector(`[data-field="${CSS.escape(name)}"]`);
        const errorId = control?.getAttribute("aria-describedby")?.split(" ")[0];
        if (!errorId) {
            leftover.push(messages[0]);
            continue;
        }
        setError(form, errorId, messages[0]);
        for (let hidden = control.closest("[hidden]"); hidden !== null && form.contains(hidden); hidden = control.closest("[hidden]")) hidden.hidden = false;
        const details = control.closest("details");
        if (details !== null) details.open = true;
        first ??= control.matches("fieldset") ? control.querySelector("input") : control;
    }
    setError(form, fieldId(section.id, "save") + "-error", leftover.length ? leftover.join(" ") : null);
    first?.focus();
}

async function save(section, form) {
    const state = view.states.get(section.id);
    clearErrors(form);
    const reader = new Reader(form);
    const body = section.read(reader, state.data);
    if (Object.keys(reader.errors).length > 0) {
        showErrors(section, form, reader.errors);
        return;
    }
    if (section.confirm && !(await section.confirm(state.data, body))) return;

    const before = state.data;
    const button = form.querySelector('.save-bar button[type="submit"]');
    button.disabled = true;
    try {
        const saved = await api.put(`/settings/${section.path ?? section.id}`, body);
        state.data = section.dataOf ? section.dataOf(saved, before) : saved;
        draw(section, form);
        toast(`${section.title} saved.`, section.undo ? { action: { label: "Undo", run: () => undo(section, form, before) } } : {});
        section.after?.(saved, before);
    } catch (error) {
        button.disabled = false;
        if (error instanceof ApiError && error.errors) showErrors(section, form, error.errors);
        else if (error instanceof ApiError) setError(form, fieldId(section.id, "save") + "-error", errorText(error));
        else throw error;
    }
}

/** Puts back the settings a save replaced, by saving them again. */
async function undo(section, form, before) {
    try {
        const saved = await api.put(`/settings/${section.path ?? section.id}`, before);
        view.states.get(section.id).data = section.dataOf ? section.dataOf(saved, before) : saved;
        draw(section, form);
        toast(`${section.title} changes undone.`);
    } catch (error) {
        toast(errorText(error), { level: "error" });
    }
}

/** The page's command palette items. */
export function settingsCommands(me) {
    return BUILT.filter(s => canView(me, s)).map(s => ({ group: "Go to", label: `${s.title} settings`, hint: "Settings", kind: "Page", run: () => navigate(sectionUrl(s.id)) }));
}

function formatDate(iso) {
    return new Date(iso).toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" });
}

function groupMapRowHtml(entry, groupNames) {
    const names = entry.group && !groupNames.includes(entry.group) ? [entry.group, ...groupNames] : groupNames;
    return `
        <div class="settings-row groupmap" data-map-row>
            <input class="input" aria-label="Keycloak group" data-part="keycloakGroup" value="${esc(entry.keycloakGroup)}" autocomplete="off" spellcheck="false">
            <select class="input" aria-label="Local group" data-part="group">${names.map(n => `<option ${n === entry.group ? "selected" : ""}>${esc(n)}</option>`).join("")}</select>
            <button class="btn small quiet" type="button" data-remove-row>Remove</button>
        </div>`;
}

/**
 * A backup part's checkbox. A part whose own section the user lacks the flag for is shown, locked, with what it
 * needs, since the server refuses it.
 */
function partCheckHtml(name, part, me, mode, checked) {
    const allowed = holds(me, part.section, part[mode]);
    const note = allowed ? part.hint : `Needs ${needsText(part, part[mode])}.`;
    return `
        <label class="check${allowed ? "" : " locked"}">
            <input type="checkbox" name="${name}" value="${part.id}" ${allowed && checked ? "checked" : ""} ${allowed ? "" : "disabled"}>
            <span><b>${esc(part.label)}</b><small>${esc(note)}</small></span>
        </label>`;
}

/**
 * Where this page will be after a console settings change, or null when it stays. Only a page reached straight at
 * the console's own port moves: behind a reverse proxy, the proxy's address doesn't change. The host stays unless it
 * is an IP address the console no longer listens on.
 */
function consoleUrl(before, after) {
    const secure = location.protocol === "https:";
    const port = Number(location.port || (secure ? 443 : 80));
    if (port !== (secure ? before.httpsPort : before.httpPort)) return null;

    const https = secure && after.https;
    let host = location.hostname;
    const bare = host.replace(/^\[|\]$/g, "");
    const isAddress = /^[\d.]+$/.test(bare) || bare.includes(":");
    const everywhere = after.listenAddresses.some(a => a === "0.0.0.0" || a === "::");
    if (isAddress && !everywhere && !after.listenAddresses.includes(bare) && after.listenAddresses.length > 0) {
        const address = after.listenAddresses[0];
        host = address.includes(":") ? `[${address}]` : address;
    }

    const target = `${https ? "https:" : "http:"}//${host}:${https ? after.httpsPort : after.httpPort}${location.pathname}`;
    return target === location.origin + location.pathname ? null : target;
}

/** Tells the user where the console went and follows it there once the restart has had time to finish. */
function follow(target) {
    const here = location.origin + location.pathname;
    const dialog = document.createElement("dialog");
    dialog.className = "confirm";
    dialog.setAttribute("aria-labelledby", "move-title");
    dialog.setAttribute("aria-describedby", "move-text");
    dialog.innerHTML = `
        <form method="dialog">
            <h2 id="move-title">The console is moving</h2>
            <p id="move-text">Porter is restarting the console at <a href="${esc(target)}">${esc(target)}</a>, and this page goes there in a few seconds. If it doesn't load, come back to ${esc(here)} within ${FORMER_ADDRESS_MINUTES} minutes.</p>
            <footer><button class="btn primary" type="submit" value="go">Go now</button></footer>
        </form>`;
    const go = () => location.assign(target);
    const timer = setTimeout(go, FOLLOW_DELAY_MS);
    dialog.addEventListener("close", () => {
        clearTimeout(timer);
        go();
    });
    document.body.append(dialog);
    showModal(dialog);
}

/**
 * Reloads the page once the restarted server answers. The restart begins a moment after the restore's response, so
 * the first look waits, and a look that fails means the server is still down.
 */
function reloadAfterRestart() {
    const started = Date.now();
    const look = async () => {
        try {
            const response = await fetch(location.href, { cache: "no-store", credentials: "same-origin" });
            if (response.ok) {
                location.reload();
                return;
            }
        } catch {
            // Still restarting.
        }
        if (Date.now() - started > RESTART_GIVE_UP_MS) {
            toast("Porter hasn't come back yet. Reload this page to try again, and check the server log if it stays down.", { level: "error" });
            return;
        }
        setTimeout(look, RESTART_LOOK_EVERY_MS);
    };
    setTimeout(look, RESTART_FIRST_LOOK_MS);
}

/**
 * Restoring from a file: the user picks a backup, the server says which parts it holds, the user picks which to
 * restore, and a confirm step says what restoring replaces and that Porter restarts.
 */
function openRestoreSheet(me) {
    const dialog = sheet(
        RESTORE_SHEET,
        "Restore from a backup",
        `
        <p class="muted">Restoring replaces each part you pick with the file's copy. Porter checks the file first, then restarts onto it, which takes a few seconds and interrupts DNS while it does. Restoring everything Porter keeps replaces every user, session, and token with the file's, so you sign in again as a user the backup holds. What a restore replaced stays in the config folder until that part is restored again.</p>
        <div class="field">
            <label for="restore-file">Backup file</label>
            <input class="input" id="restore-file" type="file" accept=".zip,application/zip" aria-describedby="restore-file-hint restore-file-error">
            <span class="hint" id="restore-file-hint">A zip Porter made, of at most ${RESTORE_LIMIT}.</span>
            <p class="err" id="restore-file-error"></p>
        </div>
        <fieldset class="field" id="restore-parts" hidden aria-describedby="restore-parts-error">
            <legend>Parts to restore</legend>
            <div class="check-list" id="restore-part-list"></div>
            <p class="err" id="restore-parts-error"></p>
        </fieldset>
        <p class="err" id="restore-error" role="alert"></p>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn danger" type="submit" disabled>Restore</button>`
    );

    const file = dialog.querySelector("#restore-file");
    const partsBox = dialog.querySelector("#restore-parts");
    const list = dialog.querySelector("#restore-part-list");
    const submit = dialog.querySelector("button[type=submit]");
    const clear = () => {
        for (const id of ["restore-file-error", "restore-parts-error", "restore-error"]) setError(dialog, id, null);
    };
    const showFailure = error => {
        const fileError = error instanceof ApiError ? error.fieldError("file") : null;
        const partsError = error instanceof ApiError ? error.fieldError("parts") : null;
        if (fileError) setError(dialog, "restore-file-error", fileError);
        else if (partsError) setError(dialog, "restore-parts-error", partsError);
        else setError(dialog, "restore-error", error instanceof ApiError && error.code === "too-large" ? `The file is larger than ${RESTORE_LIMIT}.` : errorText(error));
    };

    file.addEventListener("change", async () => {
        clear();
        partsBox.hidden = true;
        submit.disabled = true;
        const chosen = file.files?.[0];
        if (!chosen) return;
        const form = new FormData();
        form.append("file", chosen, chosen.name);
        try {
            const inspected = await api.upload("POST", "/backup/inspect", form);
            list.innerHTML = BACKUP_PARTS.filter(part => inspected.parts.includes(part.id)).map(part => partCheckHtml("restore-part", part, me, "restore", true)).join("");
            partsBox.hidden = false;
            submit.disabled = list.querySelector("input:not(:disabled)") === null;
        } catch (error) {
            showFailure(error);
        }
    });

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        clear();
        const chosen = file.files?.[0];
        const parts = [...list.querySelectorAll("input:checked")].map(input => input.value);
        if (!chosen) {
            setError(dialog, "restore-file-error", "Choose a backup file.");
            return;
        }
        if (parts.length === 0) {
            setError(dialog, "restore-parts-error", "Pick at least one part.");
            return;
        }

        const labels = BACKUP_PARTS.filter(part => parts.includes(part.id)).map(part => part.label[0].toLowerCase() + part.label.slice(1));
        const signIn = parts.includes("porter") ? " Every user, session, and token becomes the file's, so you sign in again." : "";
        const confirmed = await confirmDialog({
            title: "Restore from this backup?",
            text: `This replaces ${labels.join(", ")} with the file's copy, and Porter restarts onto it, interrupting DNS for a few seconds.${signIn}`,
            confirmLabel: "Restore",
        });
        if (!confirmed) return;

        const form = new FormData();
        form.append("parts", parts.join(","));
        form.append("file", chosen, chosen.name);
        submit.disabled = true;
        try {
            await api.upload("POST", "/backup/restore", form);
            dialog.close();
            toast("The backup checked out. Porter is restarting onto it, and this page reloads when it's back.", { level: "warning" });
            reloadAfterRestart();
        } catch (error) {
            submit.disabled = false;
            showFailure(error);
        }
    });

    showModal(dialog);
    file.focus();
}
