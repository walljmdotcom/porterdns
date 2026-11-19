// The Settings page. The path picks the section (/console/settings/recursion, /cache, /server, /encrypted-dns,
// /rate-limiting, /tsig-keys), and /console/settings shows the first. Each section loads and saves on its own through
// /settings/{section}. Edits stay in their section while another is shown, and the section list marks the ones with
// unsaved changes; the browser asks before closing a tab that has any.

import { api, ApiError, errorText } from "./api.js";
import { confirmDialog, esc, setError, sheet, showModal, wireCopy } from "./dom.js";
import { navigate } from "./router.js";
import { toast } from "./toast.js";

const ROOT = "/console/settings";
const SECRETS_SHEET = "settings-secrets";
const READ_ONLY = "Changing settings needs the Modify permission on Settings.";
const NO_VIEW = "Seeing these settings needs the View permission on Settings.";

const TSIG_ALGORITHMS = [
    "hmac-sha256", "hmac-sha512", "hmac-sha384", "hmac-sha224", "hmac-sha1", "hmac-md5",
    "hmac-sha256-128", "hmac-sha384-192", "hmac-sha512-256",
];

/** The default for a new rate limit row: one device, as the house uses it. */
const NEW_LIMIT = { family: "ipv4", prefixLength: 32, udpPerMinute: 600, tcpPerMinute: 600 };

function can(me, flag) {
    return me.permissions.settings?.[flag] === true;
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
    { group: "Resolving", id: "forwarders", title: "Forwarders", later: "Forwarders, with a protocol and a health check for each, arrive with phase 8." },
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
                            ${textField(s, "zoneDefaults.responsiblePerson", "Responsible person", z.responsiblePerson, { placeholder: `hostadmin@${d.serverName}` })}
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
    { group: "Console and access", id: "console", title: "Web console", later: "Where the console listens, its certificate, and HTTP/3 move here in the next part of this phase." },
    { group: "Console and access", id: "sign-in", title: "Sign-in", later: "Keycloak sign-in and the idle timeout move here in the next part of this phase." },
    { group: "Keeping records", id: "logging", title: "Logging", later: "Query history, chart retention, and log shipping arrive with phase 7." },
    { group: "Keeping records", id: "backup", title: "Backup and restore", later: "Backups with the parts you pick, and restoring from one, move here in the next part of this phase." },
];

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
        const list = family ? `${family}Limits` : "keys";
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
    const wanted = route.rest.length <= 1 ? (route.rest[0] ?? BUILT[0].id) : null;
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
    if (!can(me, "view")) {
        showPanel(content, "no-view", `<div class="panel"><div class="empty"><strong>No access</strong>${esc(NO_VIEW)}</div></div>`);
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
    try {
        const data = await api.get(`/settings/${section.id}`);
        state.data = section.dataOf ? section.dataOf(data) : data;
        draw(section, form);
    } catch (error) {
        if (!(error instanceof ApiError)) throw error;
        form.innerHTML = `<div class="empty"><strong>${error.code === "forbidden" ? "No access" : "This didn't load"}</strong>${esc(errorText(error))}<br><button class="btn" type="button" data-retry>Try again</button></div>`;
        form.querySelector("[data-retry]").addEventListener("click", () => load(section, form));
    } finally {
        state.loading = false;
    }
}

/** Draws a section's form from its saved data, which drops any unsaved edits. */
function draw(section, form) {
    const state = view.states.get(section.id);
    const editable = can(view.me, "modify");
    form.innerHTML = `
        <header><h2>${esc(section.title)}</h2><p>${esc(section.blurb)}</p></header>
        ${editable ? "" : `<p class="notice section-notice">${esc(READ_ONLY)}</p>`}
        <fieldset class="body" ${editable ? "" : "disabled"}>${section.html(state.data)}</fieldset>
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
        save(section, form);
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
        const saved = await api.put(`/settings/${section.id}`, body);
        state.data = section.dataOf ? section.dataOf(saved) : saved;
        draw(section, form);
        toast(`${section.title} saved.`, section.undo ? { action: { label: "Undo", run: () => undo(section, form, before) } } : {});
        section.after?.(saved);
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
        const saved = await api.put(`/settings/${section.id}`, before);
        view.states.get(section.id).data = section.dataOf ? section.dataOf(saved) : saved;
        draw(section, form);
        toast(`${section.title} changes undone.`);
    } catch (error) {
        toast(errorText(error), { level: "error" });
    }
}

/** The page's command palette items. */
export function settingsCommands(me) {
    if (!can(me, "view")) return [];
    return BUILT.map(s => ({ group: "Go to", label: `${s.title} settings`, hint: "Settings", kind: "Page", run: () => navigate(sectionUrl(s.id)) }));
}
