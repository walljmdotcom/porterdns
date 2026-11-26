// The Blocking page: check a domain, the lists Porter downloads, which group uses which list, your own rules, and how
// a blocked name is answered. The query holds the domain being checked (`check`) and whether the import sheet is open
// (`import`). Changes need blocking: modify, and removing a list, a group, or a rule needs blocking: delete.

import { api, apiUrl, ApiError, errorText as message } from "./api.js";
import { confirmDialog, esc, formatAgo, sheet } from "./dom.js";
import { navigate, param, withParam } from "./router.js";
import { closeSheetOffPage, showSheet, syncSheet } from "./sheets.js";
import { toast, undoToast } from "./toast.js";

const SHEET_ID = "blocking-sheet";

closeSheetOffPage(SHEET_ID, "blocking");

const FORMATS = { adblock: "Adblock", hosts: "Hosts file", domains: "Domains", regex: "Patterns" };

const ANSWERS = [
    ["zeroAddress", "0.0.0.0 and ::", "Apps fail fast and don't retry. The best default."],
    ["nxDomain", "Name doesn't exist", "The device is told there is no such name."],
    ["customAddress", "Custom address", "Send blocked names to an address of yours, such as a page that says why."],
];

const INTERVALS = [[0, "Never"], [6, "6 hours"], [12, "12 hours"], [24, "24 hours"], [72, "3 days"], [168, "7 days"]];

const WHY = {
    modify: "Changing blocking needs the Modify permission on Blocking.",
};

function canModify(me) {
    return me.permissions.blocking?.modify === true;
}

function canDelete(me) {
    return me.permissions.blocking?.delete === true;
}

/** Says why a call failed: the first field's own message when the server named a field, else the problem's title. */
function fail(error) {
    const first = error instanceof ApiError && error.errors ? Object.values(error.errors)[0]?.[0] : null;
    toast(first ?? message(error), { level: "error" });
}

/** A rule's scope as the API takes it, from a select's value: "everyone" or "group:{id}". */
function scopeOf(value) {
    return value.startsWith("group:") ? { type: "group", id: value.slice(6) } : { type: "everyone", id: null };
}

function scopeLabel(scope) {
    if (scope.type === "everyone") return "Everyone";
    return scope.name ?? (scope.type === "group" ? "A deleted group" : "A device");
}

let view = null;

/** Draws the page for the URL. Called on every change of URL while the page is showing. */
export function renderBlocking(main, { page, me }) {
    if (view === null || !main.contains(view.root)) {
        main.innerHTML = `
            <div class="blocking-page">
                <div class="page-head"><div><h1 tabindex="-1">${esc(page.title)}</h1><p>${esc(page.blurb)}</p></div>
                    <div class="actions">${canModify(me) ? `<button class="btn" type="button" data-act="update-all">Update lists now</button>` : ""}</div></div>
                ${canModify(me) ? "" : `<p class="notice">${esc(WHY.modify)}</p>`}
                <nav class="seg subnav" aria-label="Sections">
                    <a href="#blocking-lists">Lists</a><a href="#blocking-groups">Groups</a><a href="#blocking-rules">Your rules</a><a href="#blocking-answers">Answers</a>
                </nav>
                <section class="panel tester" aria-labelledby="tester-title">
                    <h2 class="section-title" id="tester-title">Check a domain</h2>
                    <form id="check-form">
                        <label class="sr-only" for="check-domain">Domain</label>
                        <input class="input" id="check-domain" placeholder="Paste a domain, like ads.example.com" autocomplete="off" spellcheck="false">
                        <button class="btn primary" type="submit">Check</button>
                    </form>
                    <div class="verdicts" id="verdicts"></div>
                </section>
                <div id="blocking-content"><div class="panel"><div class="empty">Loading…</div></div></div>
            </div>`;
        view = { main, root: main.querySelector(".blocking-page"), me, data: null, gen: 0, checked: null };
        wire(view);
    }

    view.me = me;
    show(view);
}

function refresh() {
    if (view === null || !view.main.contains(view.root)) return;
    view.data = null;
    show(view);
}

async function loadRules() {
    const rules = [];
    let cursor = "";
    // A page holds up to the server's limit, so a long rule list takes a few calls.
    for (let page = 0; page < 100; page++) {
        const answer = await api.get("/blocking/rules?limit=200" + (cursor ? "&cursor=" + encodeURIComponent(cursor) : ""));
        rules.push(...answer.items);
        if (!answer.nextCursor) break;
        cursor = answer.nextCursor;
    }
    return rules;
}

async function load() {
    const [lists, groups, rules, settings, presets] = await Promise.all([
        api.get("/blocking/lists"),
        api.get("/blocking/groups"),
        loadRules(),
        api.get("/blocking/settings"),
        api.get("/blocking/list-presets"),
    ]);
    return { lists: lists.items, groups: groups.items, rules, settings, presets: presets.items };
}

async function show(v) {
    const gen = ++v.gen;
    const content = v.root.querySelector("#blocking-content");
    try {
        if (v.data === null) {
            const data = await load();
            if (gen !== v.gen) return;
            v.data = data;
            content.innerHTML = listsHtml(v) + groupsHtml(v) + rulesHtml(v) + answersHtml(v);
        }
    } catch (error) {
        if (gen !== v.gen) return;
        if (!(error instanceof ApiError)) throw error;
        content.innerHTML = `<div class="panel"><div class="empty"><strong>${error.code === "forbidden" ? "No access" : "This didn't load"}</strong>${esc(message(error))}<br><button class="btn" type="button" data-act="retry">Try again</button></div></div>`;
        return;
    }

    showCheck(v, gen);
    syncSheet(SHEET_ID, param("import") ? "import" : "", () => openImportSheet(v));
}

/** Shows the verdicts for the domain in the URL, asking the server only when the domain changed. */
async function showCheck(v, gen) {
    const domain = param("check");
    const input = v.root.querySelector("#check-domain");
    if (document.activeElement !== input && input.value.trim() !== domain) input.value = domain;

    const verdicts = v.root.querySelector("#verdicts");
    if (!domain) {
        v.checked = null;
        verdicts.innerHTML = "";
        return;
    }
    if (v.checked === domain) return;

    let items;
    try {
        items = (await api.get("/blocking/check?domain=" + encodeURIComponent(domain))).items;
    } catch (error) {
        if (gen !== v.gen) return;
        v.checked = null;
        verdicts.innerHTML = `<p class="err">${esc(error instanceof ApiError && error.code === "bad-request" ? "That isn't a domain name." : message(error))}</p>`;
        return;
    }
    if (gen !== v.gen) return;

    v.checked = domain;
    const groups = new Map((v.data?.groups ?? []).map(g => [g.id, g]));
    verdicts.innerHTML = items.map(item => {
        const group = groups.get(item.groupId);
        const blocked = item.verdict === "blocked";
        const matched = item.matched;
        const why = matched === null
            ? "Nothing lists it."
            : matched.source === "rule"
                ? `${blocked ? "Blocked" : "Allowed"} by your rule <span class="rule">${esc(matched.rule)}</span>.`
                : `${blocked ? "Blocked" : "Allowed"} by ${esc(matched.listName ?? "a list")}: <span class="rule">${esc(matched.rule)}</span>.`;
        const unused = item.unusedMatches.length
            ? `<div class="devices">Also on ${esc(item.unusedMatches.map(m => m.listName).join(", "))}, which this group doesn't use.</div>`
            : "";
        return `<div class="verdict ${blocked ? "blocked" : "allowed"}">
            <div class="who">${esc(group?.name ?? "A group")}<span class="chip ${blocked ? "blocked" : "good"}">${blocked ? "Blocked" : "Allowed"}</span></div>
            <p>${why}</p>${unused}
        </div>`;
    }).join("");
}

function listsHtml(v) {
    const { lists, presets } = v.data;
    const write = canModify(v.me);
    const on = lists.filter(l => l.enabled).length;
    const used = new Set(lists.map(l => l.url));
    const offered = presets.filter(p => !used.has(p.url));

    const rows = lists.map(list => {
        const updated = list.lastError
            ? `<span class="bad-text">Couldn't update</span><div class="url">${esc(list.lastError)}</div>`
            : list.lastUpdatedAt ? esc(formatAgo(list.lastUpdatedAt)) : `<span class="muted">${list.file ? "Reading…" : "Downloading…"}</span>`;
        return `<tr class="${list.enabled ? "" : "off"}">
            <td><input type="checkbox" class="switch" data-list-on="${list.id}" aria-label="Use ${esc(list.name)}" ${list.enabled ? "checked" : ""} ${write ? "" : "disabled"}></td>
            <td><span class="name">${esc(list.name)}</span> ${list.action === "allow" ? `<span class="chip good">Allows</span>` : ""}<span class="url">${esc(list.url ?? "blocklists/" + list.file)}</span></td>
            <td>${esc(FORMATS[list.format] ?? list.format)}</td>
            <td class="num">${Number(list.entryCount).toLocaleString()}</td>
            <td class="num">${Number(list.hitsToday).toLocaleString()}</td>
            <td>${updated}</td>
            <td><div class="row-actions">${write ? `<button class="btn small quiet" type="button" data-act="update-list" data-id="${list.id}">Update</button>` : ""}${canDelete(v.me) ? `<button class="btn small quiet bad" type="button" data-act="delete-list" data-id="${list.id}">Remove</button>` : ""}</div></td>
        </tr>`;
    }).join("");

    const add = !write ? "" : `
        <form class="add-form" id="add-list">
            <div class="field"><label for="list-url">Add a list by its address</label><input class="input" id="list-url" placeholder="https://" autocomplete="off" spellcheck="false" aria-describedby="list-url-hint"><span class="hint" id="list-url-hint">Adblock, hosts, plain domain, and pattern lists all work.</span></div>
            <div class="field"><label for="list-file">Or a file in the blocklists folder</label><input class="input" id="list-file" placeholder="blocklist.txt" autocomplete="off" spellcheck="false" aria-describedby="list-file-hint"><span class="hint" id="list-file-hint">Its name only. It's read again at each update.</span></div>
            <div class="field"><label for="list-preset">Or pick a well-known one</label><select class="input" id="list-preset"><option value="">Choose…</option>${offered.map(p => `<option value="${esc(p.url)}">${esc(p.name)}: ${esc(p.description)}</option>`).join("")}</select></div>
            <div class="field"><label for="list-action">It lists names to</label><select class="input" id="list-action"><option value="block">Block</option><option value="allow">Allow</option></select></div>
            <button class="btn primary" type="submit">Add list</button>
        </form>`;

    return `
        <section class="block-section" id="blocking-lists">
            <h2 class="section-title">Lists <span class="meta">${on} of ${lists.length} on</span></h2>
            <p class="lede">Turn a list off to stop using it without losing it. New lists are used by Everyone.</p>
            <div class="panel table-panel">${lists.length === 0
                ? `<div class="empty"><strong>No lists yet</strong>Add one below, and names on it are blocked from the next query.</div>`
                : `<table class="table lists">
                    <thead><tr><th><span class="sr-only">On</span></th><th>List</th><th>Format</th><th class="num">Entries</th><th class="num">Hits today</th><th>Updated</th><th><span class="sr-only">Actions</span></th></tr></thead>
                    <tbody>${rows}</tbody></table>`}
            </div>
            ${add}
        </section>`;
}

function groupsHtml(v) {
    const { lists, groups } = v.data;
    const write = canModify(v.me);

    const head = groups.map(g => `<th class="g" scope="col">${esc(g.name)}<span class="gdev">${g.deviceCount} ${g.deviceCount === 1 ? "device" : "devices"}${g.builtIn ? " named, and all others" : ""}</span>${!g.builtIn && canDelete(v.me) ? `<button class="btn small quiet bad" type="button" data-act="delete-group" data-id="${g.id}">Delete</button>` : ""}</th>`).join("");
    const rows = lists.map(list => `<tr><th scope="row">${esc(list.name)}</th>${groups.map(g => `<td class="c"><input type="checkbox" data-group="${g.id}" data-list="${list.id}" aria-label="${esc(g.name)} uses ${esc(list.name)}" ${g.listIds.includes(list.id) ? "checked" : ""} ${write ? "" : "disabled"}></td>`).join("")}</tr>`).join("");

    return `
        <section class="block-section" id="blocking-groups">
            <h2 class="section-title">Groups</h2>
            <p class="lede">A group decides which lists apply to a device. A device is in Everyone until you move it, on its page under Clients.</p>
            <div class="panel table-panel">
                <table class="table list-matrix"><thead><tr><th scope="col">List</th>${head}</tr></thead>
                <tbody>${rows || `<tr><td colspan="${groups.length + 1}" class="muted">Add a list to choose who uses it.</td></tr>`}</tbody></table>
            </div>
            ${write ? `<form class="inline-form" id="add-group"><label class="sr-only" for="group-name">New group's name</label><input class="input" id="group-name" placeholder="New group, like Kids or Smart home" maxlength="100" autocomplete="off"><button class="btn" type="submit">Add group</button></form>` : ""}
        </section>`;
}

function scopeOptions(groups) {
    return `<option value="everyone">Everyone</option>` + groups.filter(g => !g.builtIn).map(g => `<option value="group:${g.id}">${esc(g.name)}</option>`).join("");
}

function ruleItemHtml(rule, me) {
    return `<li><span class="rule">${esc(rule.value)}</span><span class="scope">${esc(scopeLabel(rule.scope))}${rule.hitsToday ? ` · ${Number(rule.hitsToday).toLocaleString()} today` : ""}</span>${canDelete(me) ? `<button class="btn small quiet" type="button" data-act="delete-rule" data-id="${rule.id}">Remove</button>` : ""}</li>`;
}

function rulesHtml(v) {
    const { rules, groups } = v.data;
    const write = canModify(v.me);
    const domains = action => rules.filter(r => r.kind === "domain" && r.action === action);
    const patterns = rules.filter(r => r.kind === "pattern");

    const panel = (action, title, verb, swatch) => {
        const list = domains(action);
        return `<div class="panel">
            <header>
                <h3><span class="swatch ${swatch}"></span>${title}</h3>
                ${write ? `<form data-rule="${action}"><label class="sr-only" for="${action}-domain">Domain to ${action}</label><input class="input" id="${action}-domain" placeholder="Add a domain to ${action}" autocomplete="off" spellcheck="false"><label class="sr-only" for="${action}-scope">For</label><select class="input" id="${action}-scope">${scopeOptions(groups)}</select><button class="btn" type="submit">${verb}</button></form>` : ""}
            </header>
            <ul class="rule-list">${list.map(r => ruleItemHtml(r, v.me)).join("") || `<li class="muted">None yet.</li>`}</ul>
        </div>`;
    };

    const patternRows = patterns.map(rule => `<tr>
        <td><span class="rule">${esc(rule.value)}</span></td>
        <td><span class="chip ${rule.action === "allow" ? "good" : "blocked"}">${rule.action === "allow" ? "Allows" : "Blocks"}</span></td>
        <td>${esc(scopeLabel(rule.scope))}</td>
        <td class="num">${Number(rule.hitsToday).toLocaleString()}</td>
        <td><div class="row-actions">${canDelete(v.me) ? `<button class="btn small quiet" type="button" data-act="delete-rule" data-id="${rule.id}">Remove</button>` : ""}</div></td>
    </tr>`).join("");

    return `
        <section class="block-section" id="blocking-rules">
            <h2 class="section-title">Your rules</h2>
            <p class="lede">Your rules win over every list. A rule for one group or one device wins over a rule for everyone, and where an allow and a block are equally specific, the allow wins. <span class="rule">*.example.com</span> covers only the names under example.com.</p>
            <div class="rules">${panel("allow", "Allowed domains", "Allow", "allow")}${panel("block", "Blocked domains", "Block", "block")}</div>
            <div class="button-row rule-tools">
                ${write ? `<a class="btn small" href="${esc(withParam("import", "1"))}">Import domains</a>` : ""}
                <a class="btn small quiet" href="${apiUrl("/blocking/rules/export")}" download="porter-rules.json">Export your rules</a>
            </div>
            <details class="more" ${patterns.length ? "open" : ""}>
                <summary>Pattern rules (${patterns.length})</summary>
                <div class="panel table-panel">
                    <table class="table"><thead><tr><th>Pattern</th><th>Does</th><th>For</th><th class="num">Hits today</th><th><span class="sr-only">Actions</span></th></tr></thead>
                    <tbody>${patternRows || `<tr><td colspan="5" class="muted">No patterns. A pattern is a regular expression matched against the whole name, in lower case.</td></tr>`}</tbody></table>
                </div>
                ${write ? `<form class="inline-form" id="add-pattern"><label class="sr-only" for="pattern-value">Pattern</label><input class="input mono" id="pattern-value" placeholder="^ad[0-9]+\\." autocomplete="off" spellcheck="false"><label class="sr-only" for="pattern-action">Does</label><select class="input" id="pattern-action"><option value="block">Blocks</option><option value="allow">Allows</option></select><label class="sr-only" for="pattern-scope">For</label><select class="input" id="pattern-scope">${scopeOptions(groups)}</select><button class="btn" type="submit">Add pattern</button></form>` : ""}
            </details>
        </section>`;
}

function answersHtml(v) {
    const s = v.data.settings;
    const off = canModify(v.me) ? "" : "disabled";
    const hint = ANSWERS.find(([value]) => value === s.answer)?.[2] ?? "";
    const intervals = INTERVALS.some(([hours]) => hours === s.updateIntervalHours) ? INTERVALS : [...INTERVALS, [s.updateIntervalHours, `${s.updateIntervalHours} hours`]];

    return `
        <section class="block-section" id="blocking-answers">
            <h2 class="section-title">How blocked queries are answered</h2>
            <p class="lede">What a device gets back when Porter turns a query away.</p>
            <form class="panel panel-pad answers" id="answer-form" novalidate>
                <p class="err" id="answer-error" role="alert"></p>
                <fieldset class="field"><legend>Answer with</legend>
                    <div class="radio-row">${ANSWERS.map(([value, label]) => `<label class="check-line"><input type="radio" name="answer" value="${value}" ${s.answer === value ? "checked" : ""} ${off}> ${esc(label)}</label>`).join("")}</div>
                    <span class="hint" id="answer-hint">${esc(hint)}</span>
                </fieldset>
                <div class="field" id="custom-field" ${s.answer === "customAddress" ? "" : "hidden"}><label for="answer-custom">Addresses to answer with</label><input class="input" id="answer-custom" value="${esc(s.customAddresses.join(", "))}" placeholder="192.168.1.2, fd00::2" autocomplete="off" spellcheck="false" ${off}><span class="hint">An IPv4 address for A queries and an IPv6 address for AAAA queries.</span></div>
                <div class="kv-grid">
                    <div class="field"><label for="answer-ttl">Answer TTL, in seconds</label><input class="input" id="answer-ttl" inputmode="numeric" value="${Number(s.answerTtl)}" ${off}><span class="hint">Short, so a domain you allow works again quickly.</span></div>
                    <div class="field"><label for="answer-interval">Download each list again every</label><select class="input" id="answer-interval" ${off}>${intervals.map(([hours, label]) => `<option value="${hours}" ${hours === s.updateIntervalHours ? "selected" : ""}>${esc(label)}</option>`).join("")}</select></div>
                </div>
                <div class="toggle-row"><input type="checkbox" class="switch" id="answer-txt" ${s.txtReport ? "checked" : ""} ${off}><label for="answer-txt"><b>Explain blocks in TXT answers</b><span>A TXT query for a blocked name returns the rule or list that matched, so asking for the name's TXT record shows why from any device.</span></label></div>
                <div class="field"><label for="answer-bypass">Never block for these addresses</label><input class="input" id="answer-bypass" value="${esc(s.bypassNetworks.join(", "))}" placeholder="192.168.1.2, 10.0.0.0/24" autocomplete="off" spellcheck="false" ${off}><span class="hint">Addresses or networks, comma separated. A group with no lists is usually the better tool. This is for servers that ask on others' behalf.</span></div>
                ${canModify(v.me) ? `<div><button class="btn primary" type="submit">Save</button></div>` : ""}
            </form>
        </section>`;
}

async function act(v, request, done) {
    try {
        const result = await request();
        if (done) done(result);
    } catch (error) {
        fail(error);
    }
    refresh();
}

function wire(v) {
    const root = v.root;

    root.querySelector("#check-form").addEventListener("submit", event => {
        event.preventDefault();
        v.checked = null;
        navigate(withParam("check", root.querySelector("#check-domain").value.trim()), { replace: true });
        // The same domain checked again leaves the URL as it was, so nothing else would redraw.
        show(v);
    });

    root.addEventListener("click", async event => {
        const button = event.target instanceof Element ? event.target.closest("[data-act]") : null;
        if (button === null) return;
        const id = button.dataset.id;
        const data = v.data;

        switch (button.dataset.act) {
            case "retry":
                refresh();
                break;

            case "update-all":
                await act(v, () => api.post("/blocking/lists/update"), () => toast("Downloading every list that's on. A notice says how each went."));
                break;

            case "update-list":
                await act(v, () => api.post(`/blocking/lists/${id}/update`), () => toast("Downloading the list. A notice says how it went."));
                break;

            case "delete-list": {
                const list = data.lists.find(l => String(l.id) === id);
                const sure = await confirmDialog({ title: `Remove ${list.name}?`, text: "It comes out of every group and its download is deleted. Adding it again puts it back in Everyone only.", confirmLabel: "Remove list" });
                if (sure) await act(v, () => api.delete("/blocking/lists/" + id), () => toast(`Removed ${list.name}.`));
                break;
            }

            case "delete-group": {
                const group = data.groups.find(g => String(g.id) === id);
                const sure = await confirmDialog({ title: `Delete ${group.name}?`, text: `Its ${group.deviceCount} ${group.deviceCount === 1 ? "device moves" : "devices move"} to Everyone, and rules made for the group are deleted.`, confirmLabel: "Delete group" });
                if (sure) await act(v, () => api.delete("/blocking/groups/" + id), () => toast(`Deleted ${group.name}.`));
                break;
            }

            case "delete-rule": {
                const rule = data.rules.find(r => String(r.id) === id);
                const again = { action: rule.action, kind: rule.kind, value: rule.value, scope: { type: rule.scope.type, id: rule.scope.id }, comment: rule.comment };
                await act(v, () => api.delete("/blocking/rules/" + id), () => undoToast(`Removed the rule for ${rule.value}.`, () => api.post("/blocking/rules", again), refresh));
                break;
            }
        }
    });

    root.addEventListener("change", event => {
        const target = event.target;
        if (!(target instanceof HTMLInputElement || target instanceof HTMLSelectElement)) return;

        if (target.dataset.listOn !== undefined) {
            const list = v.data.lists.find(l => String(l.id) === target.dataset.listOn);
            act(v, () => api.patch("/blocking/lists/" + list.id, { enabled: target.checked }), () => toast(target.checked ? `${list.name} is on.` : `${list.name} is off.`));
        } else if (target.dataset.group !== undefined) {
            const group = v.data.groups.find(g => String(g.id) === target.dataset.group);
            const listId = Number(target.dataset.list);
            const listIds = target.checked ? [...group.listIds, listId] : group.listIds.filter(l => l !== listId);
            act(v, () => api.patch("/blocking/groups/" + group.id, { listIds }));
        } else if (target.id === "list-preset" && target.value) {
            root.querySelector("#list-url").value = target.value;
        } else if (target.name === "answer") {
            root.querySelector("#custom-field").hidden = target.value !== "customAddress";
            root.querySelector("#answer-hint").textContent = ANSWERS.find(([value]) => value === target.value)?.[2] ?? "";
        }
    });

    root.addEventListener("submit", event => {
        const form = event.target;
        if (!(form instanceof HTMLFormElement) || form.id === "check-form") return;
        event.preventDefault();
        const value = id => form.querySelector("#" + id).value.trim();

        if (form.id === "add-list") {
            const file = value("list-file");
            const source = file && !value("list-url") ? { file } : { url: value("list-url"), file: file || null };
            act(v, () => api.post("/blocking/lists", { ...source, name: null, action: value("list-action") }), list => toast(`Added ${list.name}. It's ${list.file ? "being read" : "downloading"} now.`));
        } else if (form.id === "add-group") {
            act(v, () => api.post("/blocking/groups", { name: value("group-name"), listIds: [] }), group => toast(`Added ${group.name}. Tick the lists it uses.`));
        } else if (form.dataset.rule) {
            const action = form.dataset.rule;
            act(
                v,
                () => api.post("/blocking/rules", { action, kind: "domain", value: value(action + "-domain"), scope: scopeOf(value(action + "-scope")), comment: null }),
                rule => undoToast(`${rule.value} is ${action === "allow" ? "allowed" : "blocked"} for ${scopeLabel(rule.scope).toLowerCase()}.`, () => api.delete("/blocking/rules/" + rule.id), refresh)
            );
        } else if (form.id === "add-pattern") {
            act(
                v,
                () => api.post("/blocking/rules", { action: value("pattern-action"), kind: "pattern", value: value("pattern-value"), scope: scopeOf(value("pattern-scope")), comment: null }),
                rule => undoToast("Added the pattern.", () => api.delete("/blocking/rules/" + rule.id), refresh)
            );
        } else if (form.id === "answer-form") {
            saveAnswers(v, form);
        }
    });
}

async function saveAnswers(v, form) {
    const error = form.querySelector("#answer-error");
    error.textContent = "";
    const list = id => form.querySelector("#" + id).value.split(/[\s,]+/).filter(item => item !== "");
    const ttl = form.querySelector("#answer-ttl").value.trim();
    if (!/^\d+$/.test(ttl)) {
        error.textContent = "The answer TTL must be a whole number of seconds.";
        return;
    }

    const answer = form.querySelector("input[name=answer]:checked")?.value ?? "zeroAddress";
    const before = v.data.settings;
    const body = {
        answer,
        // The addresses are kept while another answer is chosen, so switching back needs no retyping.
        customAddresses: list("answer-custom"),
        answerTtl: Number(ttl),
        updateIntervalHours: Number(form.querySelector("#answer-interval").value),
        txtReport: form.querySelector("#answer-txt").checked,
        bypassNetworks: list("answer-bypass"),
    };

    try {
        await api.put("/blocking/settings", body);
    } catch (problem) {
        const first = problem instanceof ApiError && problem.errors ? Object.entries(problem.errors)[0] : null;
        error.textContent = first ? first[1][0] : message(problem);
        return;
    }

    undoToast("Saved how blocked queries are answered.", () => api.put("/blocking/settings", before), refresh);
    refresh();
}

function openImportSheet(v) {
    const groups = v.data?.groups ?? [];
    const dialog = sheet(
        SHEET_ID,
        "Import domains",
        `<p class="err" id="import-error" role="alert"></p>
        <div class="field"><label for="import-action">Add them as</label><select class="input" id="import-action"><option value="block">Blocked domains</option><option value="allow">Allowed domains</option></select></div>
        <div class="field"><label for="import-scope">For</label><select class="input" id="import-scope">${scopeOptions(groups)}</select></div>
        <div class="field"><label for="import-text">Domains</label><textarea class="input mono" id="import-text" rows="14" spellcheck="false" placeholder="One per line. Hosts-file lines, Adblock lines, and # comments are fine."></textarea><span class="hint">Paste a list of names. Lines that aren't a domain are reported back and skipped.</span></div>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn primary" type="submit" id="import-go">Import</button>`
    );

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        const error = dialog.querySelector("#import-error");
        const go = dialog.querySelector("#import-go");
        go.disabled = true;
        let result;
        try {
            result = await api.post("/blocking/rules/import", {
                action: dialog.querySelector("#import-action").value,
                scope: scopeOf(dialog.querySelector("#import-scope").value),
                format: "lines",
                text: dialog.querySelector("#import-text").value,
            });
        } catch (problem) {
            go.disabled = false;
            const first = problem instanceof ApiError && problem.errors ? Object.values(problem.errors)[0]?.[0] : null;
            error.textContent = first ?? message(problem);
            return;
        }

        const parts = [`Added ${result.added}`];
        if (result.duplicates) parts.push(`${result.duplicates} already there`);
        if (result.invalid.length) parts.push(`couldn't read ${result.invalid.length === 20 ? "20 or more" : result.invalid.length}, starting with “${result.invalid[0]}”`);
        toast(parts.join(", ") + ".", { level: result.invalid.length ? "warning" : "info" });
        navigate(withParam("import", ""), { replace: true });
        refresh();
    });

    showSheet(dialog, "import", "import");
    dialog.querySelector("#import-text").focus();
}

/** The page's command palette items. */
export function blockingCommands(me) {
    const hint = "Blocking";
    const items = [];
    if (canModify(me)) {
        items.push({ group: "Actions", label: "Update block lists now", hint, kind: "Blocking", run: async () => {
            try {
                await api.post("/blocking/lists/update");
                toast("Downloading every list that's on.");
            } catch (error) {
                fail(error);
            }
        } });
        items.push({ group: "Actions", label: "Import blocked or allowed domains", hint, kind: "Blocking", run: () => navigate("/blocking?import=1") });
    }
    return items;
}
