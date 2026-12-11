// The Users and permissions page. The path picks the tab (/users, /groups, /tokens, /sections, /zones) and the
// query holds the rest: the user filter, the open user or group, the section, and the zone. Every change to users,
// groups, or grants needs administration: delete on the server, except zone grants, which need modify and delete on
// the zone itself. Everyone sees the page: without administration: view it shows only the Tokens tab, listing the
// caller's own tokens.

import { api, ApiError, errorText as message } from "./api.js";
import { buttonHtml, confirmDialog, esc, formatAgo, setError, sheet, showModal, wireCopy } from "./dom.js";
import { navigate, param, withParam } from "./router.js";
import { closeSheet, closeSheetOffPage, showSheet, syncSheet } from "./sheets.js";
import { toast, undoToast } from "./toast.js";

const ROOT = "/users";
const SHEET_ID = "users-sheet";

closeSheetOffPage(SHEET_ID, "users");

// `admin` tabs need administration: view; the Tokens tab shows to everyone.
const TABS = [
    { id: "users", path: "", label: "Users", admin: true },
    { id: "groups", path: "groups", label: "Groups", admin: true },
    { id: "tokens", path: "tokens", label: "Tokens", admin: false },
    { id: "sections", path: "sections", label: "Section access", admin: true },
    { id: "zones", path: "zones", label: "Zone access", admin: true },
];

// What the page is called for someone who sees only the Tokens tab.
const TOKENS_ONLY_TITLE = "API tokens";
const TOKENS_ONLY_BLURB = "The tokens you made for scripts and metrics scrapers.";

/** Each permission section's label and what it covers. */
export const SECTIONS = {
    administration: ["Administration", "Users, groups, access, sign-in settings, and other people's tokens and sessions."],
    blocking: ["Blocking", "Block lists, groups, rules, pauses, and each device's group."],
    cache: ["Cache", "Browsing and clearing the DNS cache."],
    dashboard: ["Dashboard", "Statistics and the metrics endpoint."],
    devices: ["Devices", "The devices seen on the network, their names, and the vendor registry."],
    dhcp: ["DHCP", "Scopes, leases, and reservations."],
    dnsClient: ["DNS client", "Look up, against this server or another."],
    logs: ["Logs", "The query log and the server log."],
    settings: ["Settings", "Server settings and backups."],
    zones: ["Zones", "Listing and creating zones. Each zone also has its own access, under Zone access."],
};

const FLAGS = ["view", "modify", "delete"];

const WHY = {
    readOnly: "Changing users, groups, or access needs the Delete permission on Administration.",
    everyone: "Every user is in Everyone.",
    selfAdmin: "You can't remove yourself from Administrators.",
    selfDisable: "You can't disable your own account.",
    selfDelete: "You can't delete your own account.",
    keycloak: "Keycloak manages this.",
    groupMap: "The sign-in group map sets Keycloak users' groups.",
    builtInRename: "Built-in groups can't be renamed.",
    builtInDelete: "Built-in groups can't be deleted.",
    fixed: "Always holds every permission here.",
    zoneModify: "Zone access needs the Modify permission on Zones.",
    zoneDelete: "Changing a zone's access needs Delete on that zone.",
};

/** Whether two user or group names are the same; the server compares them without case. */
function same(a, b) {
    return a.toLowerCase() === b.toLowerCase();
}

function canWrite(me) {
    return me.permissions.administration?.delete === true;
}

/** Whether the caller sees users, groups, grants, and everyone's tokens. */
function canSeeAll(me) {
    return me.permissions.administration?.view === true;
}

function visibleTabs(me) {
    return TABS.filter(t => !t.admin || canSeeAll(me));
}

/** The groups that keep every flag on a section or a zone whatever a save says, as the server enforces. */
function fixedGroups(section) {
    if (section === "zones") return ["administrators", "dns administrators"];
    if (section === "dhcp") return ["administrators", "dhcp administrators"];
    return ["administrators"];
}

/** A permission section's label, or its name for a section this web UI doesn't know yet. */
export function sectionLabel(section) {
    return section in SECTIONS ? SECTIONS[section][0] : section;
}

function tabUrl(id, query = {}) {
    const tab = TABS.find(t => t.id === id);
    const search = new URLSearchParams();
    for (const [key, value] of Object.entries(query)) if (value) search.set(key, value);
    const qs = search.toString();
    return ROOT + (tab.path ? "/" + tab.path : "") + (qs ? "?" + qs : "");
}

function fail(error) {
    toast(message(error), { level: "error" });
}

/**
 * Shows a failed call's field errors beside their fields. `fields` maps request fields to error element ids. A
 * problem with no matching field goes to `fallbackId`, or to a toast without one.
 */
function showErrors(container, error, fields, fallbackId = null) {
    let shown = false;
    if (error instanceof ApiError && error.errors) {
        for (const [field, id] of Object.entries(fields)) {
            const text = error.fieldError(field);
            if (text) {
                setError(container, id, text);
                shown = true;
            }
        }
    }
    if (shown) return;
    if (fallbackId !== null && container.querySelector("#" + fallbackId) !== null) setError(container, fallbackId, message(error));
    else fail(error);
}

/** A toast confirming a change, whose Undo sends the inverse call and then redraws the page. */
function undoable(text, undo) {
    undoToast(text, undo, () => refresh({ reopen: true }));
}

/**
 * A checkbox in a list, with the reason beside it when it's locked. `readOnly` disables it without a reason of its
 * own, for a page that already says why nothing can change.
 */
function checkHtml({ name, value, label, sub = "", checked, why = null, readOnly = false }) {
    return `<label class="check${why ? " locked" : ""}"><input type="checkbox" name="${esc(name)}" value="${esc(value)}" ${checked ? "checked" : ""} ${why || readOnly ? "disabled" : ""}>
        <span><b>${esc(label)}</b>${sub ? ` <span class="muted">${esc(sub)}</span>` : ""}${why ? `<small>${esc(why)}</small>` : ""}</span></label>`;
}

let view = null;

/** Draws the page for the URL. Called on every change of URL while the page is showing. */
export function renderUsers(main, { page, route, me }) {
    const tabs = visibleTabs(me);
    const tokensOnly = !canSeeAll(me);
    if (tokensOnly) document.title = `${TOKENS_ONLY_TITLE} | Porter`;

    if (view === null || !main.contains(view.root)) {
        const title = tokensOnly ? TOKENS_ONLY_TITLE : page.title;
        const blurb = tokensOnly ? TOKENS_ONLY_BLURB : page.blurb;
        main.innerHTML = `
            <div class="users-page">
                <div class="page-head"><div><h1 tabindex="-1">${esc(title)}</h1><p>${esc(blurb)}</p></div><div class="actions" id="users-actions"></div></div>
                ${canWrite(me) || tokensOnly ? "" : `<p class="notice" id="users-readonly">${esc(WHY.readOnly)}</p>`}
                <nav class="tabs" aria-label="${esc(title)}">${tabs.map(t => `<a href="${tabUrl(t.id)}" data-tab="${t.id}">${esc(t.label)}</a>`).join("")}</nav>
                <div id="users-body"></div>
            </div>`;
        view = { main, root: main.querySelector(".users-page"), me, tab: null, data: null, gen: 0, edit: null, reopen: false };
        // Switching tabs replaces the history entry, like a filter.
        view.root.querySelector(".tabs").addEventListener("click", event => {
            const link = event.target instanceof Element ? event.target.closest("a[data-tab]") : null;
            if (link === null || event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return;
            event.preventDefault();
            navigate(link.getAttribute("href"), { replace: true });
        });
    }

    view.me = me;
    // Without the Users tab, the page's own address opens the first tab there is.
    const first = route.rest[0] ?? "";
    const tab = route.rest.length > 1 ? undefined
        : first === "" && tokensOnly ? tabs[0]
            : tabs.find(t => t.path === first);
    for (const link of view.root.querySelectorAll(".tabs a")) {
        if (tab !== undefined && link.dataset.tab === tab.id) link.setAttribute("aria-current", "true");
        else link.removeAttribute("aria-current");
    }

    const body = view.root.querySelector("#users-body");
    if (tab === undefined) {
        view.tab = null;
        closeSheet(SHEET_ID);
        const hidden = route.rest.length <= 1 && TABS.some(t => t.path === first);
        body.innerHTML = `<div class="panel"><div class="empty"><strong>${hidden ? "No access" : "Nothing is here"}</strong>${hidden ? "Your account doesn't have access to this tab." : "There's no tab at this address."}<br><a class="btn" href="${ROOT}">Go to ${tokensOnly ? "your tokens" : "users"}</a></div></div>`;
        view.root.querySelector("#users-actions").innerHTML = "";
        return;
    }

    if (view.tab !== tab.id) {
        view.tab = tab.id;
        view.data = null;
        view.edit = null;
        closeSheet(SHEET_ID);
        body.innerHTML = VIEWS[tab.id].skeleton(view);
        VIEWS[tab.id].wire(view, body);
        drawActions(view);
    }

    show(view);
}

/** Loads the data again and redraws, reopening the open user or group when `reopen` is set. */
function refresh({ reopen = false } = {}) {
    if (view === null || !view.main.contains(view.root) || view.tab === null) return;
    view.data = null;
    view.edit = null;
    view.reopen = reopen;
    show(view);
}

async function show(v) {
    const gen = ++v.gen;
    const tab = VIEWS[v.tab];
    const target = v.root.querySelector("#users-content");
    try {
        if (v.data === null) {
            const data = await tab.load(v);
            if (gen !== v.gen) return;
            v.data = data;
        }
        await tab.draw(v, gen);
    } catch (error) {
        if (gen !== v.gen) return;
        if (!(error instanceof ApiError)) throw error;
        target.innerHTML = `<div class="empty"><strong>${error.code === "forbidden" ? "No access" : "This didn't load"}</strong>${esc(message(error))}<br><button class="btn" type="button" id="users-retry">Try again</button></div>`;
        target.querySelector("#users-retry").addEventListener("click", () => refresh());
    }
}

function drawActions(v) {
    const actions = v.root.querySelector("#users-actions");
    const why = canWrite(v.me) ? null : WHY.readOnly;
    const disabled = why === null ? "" : `disabled aria-describedby="users-readonly"`;
    if (v.tab === "users") actions.innerHTML = `<button class="btn primary" type="button" id="new-user" ${disabled}>New user</button>`;
    else if (v.tab === "groups") actions.innerHTML = `<button class="btn primary" type="button" id="new-group" ${disabled}>New group</button>`;
    else if (v.tab === "tokens") actions.innerHTML = `<button class="btn primary" type="button" id="new-token">New token</button>`;
    else actions.innerHTML = "";
    actions.querySelector("#new-user")?.addEventListener("click", () => openNewUser());
    actions.querySelector("#new-group")?.addEventListener("click", () => openNewGroup());
    actions.querySelector("#new-token")?.addEventListener("click", () => openTokenSheet(v.me));
}

/** Opens, keeps, or closes the user or group sheet to match the URL, rebuilding it when `v.reopen` is set. */
function syncNamedSheet(v, kind, name, open) {
    const key = name ? kind + ":" + name.toLowerCase() : "";
    const reopen = v.reopen;
    v.reopen = false;
    // Read before syncSheet removes the sheet being rebuilt, so the new one can put focus back.
    const focusedId = document.activeElement?.closest(`#${SHEET_ID}`) ? document.activeElement.id : null;
    syncSheet(SHEET_ID, key, () => open(name, key, focusedId), { reopen });
}

/** Puts a replaced sheet's focus back on the control that had it. */
function refocus(dialog, id) {
    const target = id ? dialog.querySelector("#" + id) : null;
    if (target instanceof HTMLElement && !target.disabled) target.focus();
}

const usersView = {
    skeleton: () => `
        <div class="toolbar">
            <label class="sr-only" for="user-filter">Filter users</label>
            <input class="input" type="search" id="user-filter" placeholder="Filter by name or group" autocomplete="off">
            <span class="muted" id="user-count"></span>
        </div>
        <div class="panel table-panel" id="users-content"><div class="empty">Loading…</div></div>`,

    wire(v, body) {
        const filter = body.querySelector("#user-filter");
        filter.addEventListener("input", () => navigate(tabUrl("users", { q: filter.value.trim(), user: param("user") }), { replace: true }));
    },

    async load() {
        const [users, groups, groupMapSet] = await Promise.all([api.get("/users"), api.get("/groups"), loadGroupMapSet()]);
        return { users: users.items, groups: groups.items, groupMapSet };
    },

    async draw(v) {
        const q = param("q");
        const filter = v.root.querySelector("#user-filter");
        if (filter.value.trim() !== q) filter.value = q;

        const words = q.toLowerCase().split(/\s+/).filter(w => w !== "");
        const shown = v.data.users.filter(u => {
            const text = [u.username, u.displayName, ...u.groups].join(" ").toLowerCase();
            return words.every(w => text.includes(w));
        });
        v.root.querySelector("#user-count").textContent = q ? `${shown.length} of ${v.data.users.length}` : `${v.data.users.length} ${v.data.users.length === 1 ? "user" : "users"}`;

        const content = v.root.querySelector("#users-content");
        if (shown.length === 0) {
            content.innerHTML = `<div class="empty"><strong>No user matches</strong>Nothing has “${esc(q)}” in its name or groups.</div>`;
        } else {
            content.innerHTML = `
                <table class="table">
                    <thead><tr><th>User</th><th>Type</th><th>Groups</th><th>Status</th><th class="hide-narrow">Last signed in</th></tr></thead>
                    <tbody>${shown.map(u => userRowHtml(u, v.me, q)).join("")}</tbody>
                </table>`;
        }

        syncNamedSheet(v, "user", param("user"), (name, key, focusedId) => openUserSheet(v, name, key, focusedId));
    },
};

function userRowHtml(u, me, q) {
    const groups = u.groups.filter(g => !same(g, "Everyone"));
    const status = [
        u.disabled ? `<span class="chip blocked">Disabled</span>` : "",
        u.totpEnabled ? `<span class="chip good">2FA on</span>` : "",
    ].filter(chip => chip !== "").join(" ");
    return `<tr>
        <td><a class="client-name" href="${esc(tabUrl("users", { q, user: u.username }))}">${esc(u.displayName || u.username)}</a>${same(u.username, me.username) ? ` <span class="chip brass">You</span>` : ""}<div class="client-ip">${esc(u.username)}</div></td>
        <td>${u.type === "keycloak" ? "Keycloak" : "Local"}</td>
        <td>${groups.length ? groups.map(g => `<span class="chip">${esc(g)}</span>`).join(" ") : `<span class="muted">Everyone only</span>`}</td>
        <td>${status || `<span class="muted">Active</span>`}</td>
        <td class="hide-narrow">${u.lastSignInAt ? `${esc(formatAgo(u.lastSignInAt))}${u.lastSignInFrom ? `<div class="client-ip">from ${esc(u.lastSignInFrom)}</div>` : ""}` : `<span class="muted">Never</span>`}</td>
    </tr>`;
}

/** Whether the sign-in group map is set, which makes it the owner of Keycloak users' groups. */
async function loadGroupMapSet() {
    const signIn = await api.get("/settings/sign-in");
    return signIn.oidc.groupMap.length > 0;
}

async function openUserSheet(v, username, key, focusedId) {
    const gen = v.gen;
    let user;
    try {
        user = await api.get("/users/" + encodeURIComponent(username));
    } catch (error) {
        if (error instanceof ApiError && error.code === "not-found") {
            toast(`There's no user named ${username}.`, { level: "warning" });
            navigate(withParam("user", ""), { replace: true });
        } else {
            fail(error);
        }
        return;
    }
    // A draw that started while the user loaded owns the sheet now, and may have cleared v.data.
    if (v.gen !== gen || param("user").toLowerCase() !== username.toLowerCase()) return;

    const me = v.me;
    const write = canWrite(me);
    const self = same(user.username, me.username);
    const local = user.type === "local";
    const groupsLocked = !local && v.data.groupMapSet;
    const readOnlyNote = write ? "" : `<p class="notice">${esc(WHY.readOnly)}</p>`;

    const groupChecks = v.data.groups.map(g => {
        const member = user.groups.some(name => same(name, g.name));
        let why = null;
        if (same(g.name, "Everyone")) why = WHY.everyone;
        else if (self && member && same(g.name, "Administrators")) why = WHY.selfAdmin;
        else if (groupsLocked) why = WHY.groupMap;
        return checkHtml({ name: "group", value: g.name, label: g.name, sub: g.builtIn ? "Built-in" : "", checked: member || same(g.name, "Everyone"), why, readOnly: !write });
    }).join("");

    const flagCell = on => `<td class="c">${on ? `<span aria-hidden="true">✓</span><span class="sr-only">Yes</span>` : `<span class="muted" aria-hidden="true">–</span><span class="sr-only">No</span>`}</td>`;
    const access = Object.entries(user.permissions).map(([section, flags]) => `<tr><td>${esc(sectionLabel(section))}</td>${FLAGS.map(f => flagCell(flags[f])).join("")}</tr>`).join("");

    const dialog = sheet(
        SHEET_ID,
        user.displayName || user.username,
        `
        <div class="sheet-lede">
            <span class="chip">${local ? "Local" : "Keycloak"}</span>
            ${self ? `<span class="chip brass">You</span>` : ""}
            ${user.disabled ? `<span class="chip blocked">Disabled</span>` : ""}
            ${user.totpEnabled ? `<span class="chip good">2FA on</span>` : ""}
            <span class="muted">${esc(user.username)}, ${user.lastSignInAt ? `last signed in ${esc(formatAgo(user.lastSignInAt))}${user.lastSignInFrom ? ` from ${esc(user.lastSignInFrom)}` : ""}` : "never signed in"}</span>
        </div>
        ${readOnlyNote}
        ${local ? "" : `<p class="notice">Keycloak manages this user's name, password, and two-factor sign-in.${groupsLocked ? " The sign-in group map sets their groups." : ""}</p>`}
        <div class="field">
            <label for="u-display">Display name</label>
            <input class="input" id="u-display" value="${esc(user.displayName)}" maxlength="255" ${local && write ? "" : "disabled"} aria-describedby="u-display-error${local ? "" : " u-display-why"}">
            ${local ? "" : `<span class="why" id="u-display-why">${esc(WHY.keycloak)}</span>`}
            <p class="err" id="u-display-error"></p>
        </div>
        <fieldset class="field">
            <legend>Groups</legend>
            <div class="check-list">${groupChecks}</div>
            <p class="err" id="u-groups-error"></p>
        </fieldset>
        <p class="err" id="u-save-error" role="alert"></p>

        <section class="sheet-section" aria-labelledby="u-account-title">
            <h3 id="u-account-title">Account</h3>
            <div class="action-row">
                <div><b>${user.disabled ? "Disabled" : "Can sign in"}</b><span>${user.disabled ? "This account can't sign in, and its API tokens don't work." : "Disabling signs this user out and stops their API tokens until it's turned back on."}</span></div>
                ${buttonHtml("u-disable", user.disabled ? "Enable" : "Disable", { cls: "small", why: !write ? WHY.readOnly : self && !user.disabled ? WHY.selfDisable : null })}
            </div>
            ${local ? `
            <div class="action-row stacked">
                <div><b>Reset password</b><span>Signs this user out of every web UI session. Their API tokens keep working.</span></div>
                <div class="kv-grid">
                    <div class="field"><label for="u-pass">New password</label><input class="input" id="u-pass" type="password" autocomplete="new-password" ${write ? "" : "disabled"} aria-describedby="u-pass-error"><p class="err" id="u-pass-error"></p></div>
                    <div class="field"><label for="u-pass2">New password again</label><input class="input" id="u-pass2" type="password" autocomplete="new-password" ${write ? "" : "disabled"} aria-describedby="u-pass2-error"><p class="err" id="u-pass2-error"></p></div>
                </div>
                <div>${buttonHtml("u-set-pass", "Set password", { cls: "small", why: write ? null : WHY.readOnly })}</div>
            </div>` : ""}
            ${local && user.totpEnabled ? `
            <div class="action-row">
                <div><b>Two-factor sign-in is on</b><span>Turn it off when they've lost their authenticator. Only they can turn it back on.</span></div>
                ${buttonHtml("u-totp-off", "Turn off", { cls: "small", why: write ? null : WHY.readOnly })}
            </div>` : ""}
            <div class="action-row">
                <div><b>Delete this user</b><span>Their sessions, API tokens, and grants go with the account.</span></div>
                ${buttonHtml("u-delete", "Delete user", { cls: "small bad", why: !write ? WHY.readOnly : self ? WHY.selfDelete : null })}
            </div>
        </section>

        <section class="sheet-section" aria-labelledby="u-access-title">
            <h3 id="u-access-title">What they can do</h3>
            <p class="muted">From their own grants and their groups', under Section access.</p>
            <table class="table compact"><thead><tr><th>Section</th><th class="c">View</th><th class="c">Modify</th><th class="c">Delete</th></tr></thead><tbody>${access}</tbody></table>
        </section>`,
        `<button class="btn quiet" type="button" data-close>Close</button>${write ? `<button class="btn primary" type="submit" id="u-save" disabled>Save changes</button>` : ""}`
    );

    const display = dialog.querySelector("#u-display");
    const checks = [...dialog.querySelectorAll("input[name=group]")];
    const save = dialog.querySelector("#u-save");
    const chosenGroups = () => checks.filter(c => c.checked).map(c => c.value);
    const groupsChanged = () => {
        const chosen = chosenGroups();
        return chosen.length !== user.groups.length || chosen.some(g => !user.groups.some(h => same(g, h)));
    };
    const displayChanged = () => local && display.value !== user.displayName;
    const markDirty = () => {
        if (save !== null) save.disabled = !(displayChanged() || groupsChanged());
    };
    display.addEventListener("input", markDirty);
    for (const c of checks) c.addEventListener("change", markDirty);

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        for (const id of ["u-display-error", "u-groups-error", "u-save-error"]) setError(dialog, id, null);
        const patch = {};
        const undo = {};
        if (displayChanged()) {
            patch.displayName = display.value.trim() || null;
            undo.displayName = user.displayName;
        }
        if (groupsChanged()) {
            patch.groups = chosenGroups();
            undo.groups = user.groups;
        }
        if (Object.keys(patch).length === 0) return;
        save.disabled = true;
        try {
            await api.patch("/users/" + encodeURIComponent(user.username), patch);
            undoable(`Saved ${user.displayName || user.username}.`, () => api.patch("/users/" + encodeURIComponent(user.username), undo));
            refresh({ reopen: true });
        } catch (error) {
            save.disabled = false;
            showErrors(dialog, error, { displayName: "u-display-error", groups: "u-groups-error" }, "u-save-error");
        }
    });

    dialog.querySelector("#u-disable:not([disabled])")?.addEventListener("click", async () => {
        const disabled = !user.disabled;
        try {
            await api.patch("/users/" + encodeURIComponent(user.username), { disabled });
            undoable(`${disabled ? "Disabled" : "Enabled"} ${user.username}.`, () => api.patch("/users/" + encodeURIComponent(user.username), { disabled: !disabled }));
            refresh({ reopen: true });
        } catch (error) {
            showErrors(dialog, error, { disabled: "u-save-error" }, "u-save-error");
        }
    });

    dialog.querySelector("#u-set-pass:not([disabled])")?.addEventListener("click", async () => {
        const pass = dialog.querySelector("#u-pass");
        const again = dialog.querySelector("#u-pass2");
        setError(dialog, "u-pass-error", null);
        setError(dialog, "u-pass2-error", null);
        if (!pass.value) {
            setError(dialog, "u-pass-error", "Enter a password.");
            pass.focus();
            return;
        }
        if (pass.value !== again.value) {
            setError(dialog, "u-pass2-error", "The two passwords don't match.");
            again.focus();
            return;
        }
        try {
            await api.patch("/users/" + encodeURIComponent(user.username), { password: pass.value });
            pass.value = "";
            again.value = "";
            toast(`Password set. ${user.username} was signed out of their web UI sessions.`);
        } catch (error) {
            showErrors(dialog, error, { password: "u-pass-error" }, "u-pass-error");
        }
    });

    dialog.querySelector("#u-totp-off:not([disabled])")?.addEventListener("click", async () => {
        const ok = await confirmDialog({
            title: "Turn off two-factor sign-in?",
            text: `${user.username} will sign in with a password alone until they set it up again. Only they can turn it back on.`,
            confirmLabel: "Turn off",
        });
        if (!ok) return;
        try {
            await api.patch("/users/" + encodeURIComponent(user.username), { totpEnabled: false });
            toast(`Two-factor sign-in is off for ${user.username}.`);
            refresh({ reopen: true });
        } catch (error) {
            fail(error);
        }
    });

    dialog.querySelector("#u-delete:not([disabled])")?.addEventListener("click", async () => {
        const ok = await confirmDialog({
            title: `Delete ${user.username}?`,
            text: "Their sessions, API tokens, and grants are deleted with the account. This can't be undone.",
            confirmLabel: "Delete user",
        });
        if (!ok) return;
        try {
            await api.delete("/users/" + encodeURIComponent(user.username));
            toast(`Deleted ${user.username}.`);
            v.data = null;
            navigate(withParam("user", ""), { replace: true });
        } catch (error) {
            fail(error);
        }
    });

    showSheet(dialog, key, "user");
    refocus(dialog, focusedId);
}

async function openNewUser() {
    let groups;
    try {
        groups = (await api.get("/groups")).items;
    } catch (error) {
        fail(error);
        return;
    }

    const dialog = sheet(
        "new-user-sheet",
        "New local user",
        `
        <p class="muted">A local user signs in with a password. Keycloak users are added at their first sign-in.</p>
        <div class="field">
            <label for="n-username">Username</label>
            <input class="input" id="n-username" autocomplete="off" spellcheck="false" maxlength="255" aria-describedby="n-username-error n-username-hint">
            <span class="hint" id="n-username-hint">Letters, digits, and @ - _ . only.</span>
            <p class="err" id="n-username-error"></p>
        </div>
        <div class="field">
            <label for="n-display">Display name</label>
            <input class="input" id="n-display" autocomplete="off" maxlength="255" aria-describedby="n-display-error">
            <p class="err" id="n-display-error"></p>
        </div>
        <div class="kv-grid">
            <div class="field"><label for="n-pass">Password</label><input class="input" id="n-pass" type="password" autocomplete="new-password" aria-describedby="n-pass-error"><p class="err" id="n-pass-error"></p></div>
            <div class="field"><label for="n-pass2">Password again</label><input class="input" id="n-pass2" type="password" autocomplete="new-password" aria-describedby="n-pass2-error"><p class="err" id="n-pass2-error"></p></div>
        </div>
        <fieldset class="field">
            <legend>Groups</legend>
            <div class="check-list">${groups.map(g => checkHtml({ name: "group", value: g.name, label: g.name, sub: g.builtIn ? "Built-in" : "", checked: same(g.name, "Everyone"), why: same(g.name, "Everyone") ? WHY.everyone : null })).join("")}</div>
            <p class="err" id="n-groups-error"></p>
        </fieldset>
        <p class="err" id="n-error" role="alert"></p>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn primary" type="submit">Create user</button>`
    );

    const username = dialog.querySelector("#n-username");
    const pass = dialog.querySelector("#n-pass");
    const again = dialog.querySelector("#n-pass2");
    const submit = dialog.querySelector("button[type=submit]");

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        for (const id of ["n-username-error", "n-display-error", "n-pass-error", "n-pass2-error", "n-groups-error", "n-error"]) setError(dialog, id, null);
        if (!username.value.trim()) {
            setError(dialog, "n-username-error", "Enter a username.");
            username.focus();
            return;
        }
        if (!pass.value) {
            setError(dialog, "n-pass-error", "Enter a password.");
            pass.focus();
            return;
        }
        if (pass.value !== again.value) {
            setError(dialog, "n-pass2-error", "The two passwords don't match.");
            again.focus();
            return;
        }

        const body = {
            username: username.value.trim(),
            displayName: dialog.querySelector("#n-display").value.trim() || null,
            password: pass.value,
            groups: [...dialog.querySelectorAll("input[name=group]:checked:not([disabled])")].map(c => c.value),
        };
        submit.disabled = true;
        try {
            const created = await api.post("/users", body);
            dialog.close();
            undoable(`Created ${created.username}.`, () => api.delete("/users/" + encodeURIComponent(created.username)));
            if (view !== null) view.data = null;
            navigate(tabUrl("users", { user: created.username }));
        } catch (error) {
            submit.disabled = false;
            if (error instanceof ApiError && error.code === "conflict") {
                setError(dialog, "n-username-error", error.title);
                username.focus();
                return;
            }
            showErrors(dialog, error, { username: "n-username-error", displayName: "n-display-error", password: "n-pass-error", groups: "n-groups-error" }, "n-error");
        }
    });

    showModal(dialog);
    username.focus();
}

const groupsView = {
    skeleton: () => `<div class="panel table-panel" id="users-content"><div class="empty">Loading…</div></div>`,

    wire() {},

    async load() {
        const [groups, users, groupMapSet] = await Promise.all([api.get("/groups"), api.get("/users"), loadGroupMapSet()]);
        return { groups: groups.items, users: users.items, groupMapSet };
    },

    async draw(v) {
        const content = v.root.querySelector("#users-content");
        content.innerHTML = `
            <table class="table">
                <thead><tr><th>Group</th><th>Description</th><th class="num">Members</th></tr></thead>
                <tbody>${v.data.groups.map(g => `<tr>
                    <td><a class="client-name" href="${esc(tabUrl("groups", { group: g.name }))}">${esc(g.name)}</a>${g.builtIn ? ` <span class="chip">Built-in</span>` : ""}</td>
                    <td>${g.description ? esc(g.description) : `<span class="muted">No description</span>`}</td>
                    <td class="num">${g.memberCount}</td>
                </tr>`).join("")}</tbody>
            </table>`;

        syncNamedSheet(v, "group", param("group"), (name, key, focusedId) => openGroupSheet(v, name, key, focusedId));
    },
};

async function openGroupSheet(v, name, key, focusedId) {
    const gen = v.gen;
    let group;
    try {
        group = await api.get("/groups/" + encodeURIComponent(name));
    } catch (error) {
        if (error instanceof ApiError && error.code === "not-found") {
            toast(`There's no group named ${name}.`, { level: "warning" });
            navigate(withParam("group", ""), { replace: true });
        } else {
            fail(error);
        }
        return;
    }
    // A draw that started while the group loaded owns the sheet now, and may have cleared v.data.
    if (v.gen !== gen || param("group").toLowerCase() !== name.toLowerCase()) return;

    const me = v.me;
    const write = canWrite(me);
    const everyone = same(group.name, "Everyone");
    const administrators = same(group.name, "Administrators");

    const memberChecks = v.data.users.map(u => {
        const member = group.members.some(m => same(m, u.username));
        let why = null;
        if (everyone) why = WHY.everyone;
        else if (administrators && member && same(u.username, me.username)) why = WHY.selfAdmin;
        else if (u.type === "keycloak" && v.data.groupMapSet && !member) why = WHY.groupMap;
        const sub = u.displayName && u.displayName !== u.username ? u.username : u.type === "keycloak" ? "Keycloak" : "";
        return checkHtml({ name: "member", value: u.username, label: u.displayName || u.username, sub, checked: member, why, readOnly: !write });
    }).join("");

    const dialog = sheet(
        SHEET_ID,
        group.name,
        `
        <div class="sheet-lede">
            ${group.builtIn ? `<span class="chip">Built-in</span>` : ""}
            <span class="muted">${group.memberCount} ${group.memberCount === 1 ? "member" : "members"}</span>
        </div>
        ${write ? "" : `<p class="notice">${esc(WHY.readOnly)}</p>`}
        <div class="field">
            <label for="g-name">Name</label>
            <input class="input" id="g-name" value="${esc(group.name)}" maxlength="255" ${write && !group.builtIn ? "" : "disabled"} aria-describedby="g-name-error${group.builtIn ? " g-name-why" : ""}">
            ${group.builtIn ? `<span class="why" id="g-name-why">${esc(WHY.builtInRename)}</span>` : ""}
            <p class="err" id="g-name-error"></p>
        </div>
        <div class="field">
            <label for="g-description">Description</label>
            <input class="input" id="g-description" value="${esc(group.description)}" maxlength="255" ${write ? "" : "disabled"} aria-describedby="g-description-error">
            <p class="err" id="g-description-error"></p>
        </div>
        <fieldset class="field">
            <legend>Members</legend>
            <div class="check-list">${memberChecks || `<span class="muted">There are no users.</span>`}</div>
            <p class="err" id="g-members-error"></p>
        </fieldset>
        <p class="muted">What the group can do is set under <a href="${tabUrl("sections")}">Section access</a> and <a href="${tabUrl("zones")}">Zone access</a>.</p>
        <p class="err" id="g-save-error" role="alert"></p>`,
        `${buttonHtml("g-delete", "Delete group", { cls: "bad footer-start", why: !write ? WHY.readOnly : group.builtIn ? WHY.builtInDelete : null })}
         <button class="btn quiet" type="button" data-close>Close</button>${write ? `<button class="btn primary" type="submit" id="g-save" disabled>Save changes</button>` : ""}`
    );

    const nameInput = dialog.querySelector("#g-name");
    const description = dialog.querySelector("#g-description");
    const checks = [...dialog.querySelectorAll("input[name=member]")];
    const save = dialog.querySelector("#g-save");
    const chosen = () => checks.filter(c => c.checked).map(c => c.value);
    const membersChanged = () => {
        const list = chosen();
        return list.length !== group.members.length || list.some(m => !group.members.some(n => same(m, n)));
    };
    const nameChanged = () => !group.builtIn && nameInput.value.trim() !== group.name;
    const descriptionChanged = () => description.value !== group.description;
    const markDirty = () => {
        if (save !== null) save.disabled = !(nameChanged() || descriptionChanged() || membersChanged());
    };
    nameInput.addEventListener("input", markDirty);
    description.addEventListener("input", markDirty);
    for (const c of checks) c.addEventListener("change", markDirty);

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        for (const id of ["g-name-error", "g-description-error", "g-members-error", "g-save-error"]) setError(dialog, id, null);
        const patch = {};
        const undo = {};
        if (nameChanged()) {
            patch.name = nameInput.value.trim();
            undo.name = group.name;
        }
        if (descriptionChanged()) {
            patch.description = description.value;
            undo.description = group.description;
        }
        if (!everyone && membersChanged()) {
            patch.members = chosen();
            undo.members = group.members;
        }
        if (Object.keys(patch).length === 0) return;
        save.disabled = true;
        try {
            const saved = await api.patch("/groups/" + encodeURIComponent(group.name), patch);
            undoable(`Saved ${saved.name}.`, () => api.patch("/groups/" + encodeURIComponent(saved.name), undo));
            if (!same(saved.name, group.name)) {
                v.data = null;
                navigate(tabUrl("groups", { group: saved.name }), { replace: true });
            } else {
                refresh({ reopen: true });
            }
        } catch (error) {
            save.disabled = false;
            if (error instanceof ApiError && error.code === "conflict" && patch.name !== undefined) {
                setError(dialog, "g-name-error", error.title);
                return;
            }
            showErrors(dialog, error, { name: "g-name-error", description: "g-description-error", members: "g-members-error" }, "g-save-error");
        }
    });

    dialog.querySelector("#g-delete:not([disabled])")?.addEventListener("click", async () => {
        const ok = await confirmDialog({
            title: `Delete ${group.name}?`,
            text: `Its ${group.memberCount === 1 ? "member leaves" : `${group.memberCount} members leave`} it, and its grants on every section and zone are dropped. This can't be undone.`,
            confirmLabel: "Delete group",
        });
        if (!ok) return;
        try {
            await api.delete("/groups/" + encodeURIComponent(group.name));
            toast(`Deleted ${group.name}.`);
            v.data = null;
            navigate(withParam("group", ""), { replace: true });
        } catch (error) {
            fail(error);
        }
    });

    showSheet(dialog, key, "group");
    refocus(dialog, focusedId);
}

async function openNewGroup() {
    const dialog = sheet(
        "new-group-sheet",
        "New group",
        `
        <p class="muted">Add members once it exists, and give it access under Section access or Zone access.</p>
        <div class="field">
            <label for="ng-name">Name</label>
            <input class="input" id="ng-name" autocomplete="off" maxlength="255" aria-describedby="ng-name-error">
            <p class="err" id="ng-name-error"></p>
        </div>
        <div class="field">
            <label for="ng-description">Description</label>
            <input class="input" id="ng-description" autocomplete="off" maxlength="255" aria-describedby="ng-description-error">
            <p class="err" id="ng-description-error"></p>
        </div>
        <p class="err" id="ng-error" role="alert"></p>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn primary" type="submit">Create group</button>`
    );

    const nameInput = dialog.querySelector("#ng-name");
    const submit = dialog.querySelector("button[type=submit]");

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        for (const id of ["ng-name-error", "ng-description-error", "ng-error"]) setError(dialog, id, null);
        if (!nameInput.value.trim()) {
            setError(dialog, "ng-name-error", "Enter a name.");
            nameInput.focus();
            return;
        }
        submit.disabled = true;
        try {
            const created = await api.post("/groups", { name: nameInput.value.trim(), description: dialog.querySelector("#ng-description").value });
            dialog.close();
            undoable(`Created ${created.name}.`, () => api.delete("/groups/" + encodeURIComponent(created.name)));
            if (view !== null) view.data = null;
            navigate(tabUrl("groups", { group: created.name }));
        } catch (error) {
            submit.disabled = false;
            if (error instanceof ApiError && error.code === "conflict") {
                setError(dialog, "ng-name-error", error.title);
                nameInput.focus();
                return;
            }
            showErrors(dialog, error, { name: "ng-name-error", description: "ng-description-error" }, "ng-error");
        }
    });

    showModal(dialog);
    nameInput.focus();
}

function grantKey(kind, name) {
    return kind + ":" + name.toLowerCase();
}

/** The grants response as a map from user or group key to its flags. */
function grantMap(grants) {
    const map = new Map();
    for (const u of grants.users) map.set(grantKey("u", u.username), { view: u.view, modify: u.modify, delete: u.delete });
    for (const g of grants.groups) map.set(grantKey("g", g.name), { view: g.view, modify: g.modify, delete: g.delete });
    return map;
}

const NONE = { view: false, modify: false, delete: false };

/** The PUT body for the grants in `map`, naming each user and group as the server lists them. */
function grantsBody(map, users, groups) {
    const any = flags => flags !== undefined && (flags.view || flags.modify || flags.delete);
    return {
        users: users.filter(u => any(map.get(grantKey("u", u.username)))).map(u => ({ username: u.username, ...map.get(grantKey("u", u.username)) })),
        groups: groups.filter(g => any(map.get(grantKey("g", g.name)))).map(g => ({ name: g.name, ...map.get(grantKey("g", g.name)) })),
    };
}

function sameGrants(a, b) {
    const keys = new Set([...a.keys(), ...b.keys()]);
    for (const key of keys) {
        const x = a.get(key) ?? NONE;
        const y = b.get(key) ?? NONE;
        if (FLAGS.some(f => x[f] !== y[f])) return false;
    }
    return true;
}

/**
 * Draws the grant matrix into `container`: one row per group and per user, a checkbox per flag. `fixed` lists the
 * groups the server always keeps full. `lockedWhy` disables every box with that reason. `save` sends a body and
 * resolves with the saved grants.
 */
function drawMatrix(container, { v, key, title, blurb, grants, fixed, lockedWhy, save }) {
    if (v.edit === null || v.edit.key !== key) v.edit = { key, original: grantMap(grants), current: grantMap(grants) };
    const edit = v.edit;
    const { users, groups } = v.data;
    const isFixed = name => fixed.includes(name.toLowerCase());

    const cell = (k, label, flag, fixedRow) => {
        const flags = fixedRow ? { view: true, modify: true, delete: true } : edit.current.get(k) ?? NONE;
        const disabled = fixedRow || lockedWhy !== null;
        return `<td class="c"><input type="checkbox" data-key="${esc(k)}" data-flag="${flag}" ${flags[flag] ? "checked" : ""} ${disabled ? "disabled" : ""} aria-label="${esc(flag[0].toUpperCase() + flag.slice(1))} for ${esc(label)}"></td>`;
    };
    const row = (kind, name, label, sub) => {
        const k = grantKey(kind, name);
        const fixedRow = kind === "g" && isFixed(name);
        return `<tr><th scope="row"><span class="name">${esc(label)}</span>${sub ? `<span class="sub">${esc(sub)}</span>` : ""}${fixedRow ? `<span class="sub">${esc(WHY.fixed)}</span>` : ""}</th>${FLAGS.map(f => cell(k, label, f, fixedRow)).join("")}</tr>`;
    };

    container.innerHTML = `
        <header class="matrix-head"><h2>${esc(title)}</h2><p>${esc(blurb)}</p></header>
        ${lockedWhy === null ? "" : `<p class="notice matrix-why">${esc(lockedWhy)}</p>`}
        <table class="table matrix">
            <thead><tr><th>Who</th><th class="c">View</th><th class="c">Modify</th><th class="c">Delete</th></tr></thead>
            <tbody>
                <tr class="matrix-group"><th colspan="4" scope="rowgroup">Groups</th></tr>
                ${groups.map(g => row("g", g.name, g.name, g.builtIn ? "Built-in" : "")).join("")}
                <tr class="matrix-group"><th colspan="4" scope="rowgroup">Users</th></tr>
                ${users.map(u => row("u", u.username, u.displayName || u.username, (u.displayName && u.displayName !== u.username ? u.username + ", " : "") + (u.type === "keycloak" ? "Keycloak" : "Local"))).join("")}
            </tbody>
        </table>
        <div class="save-bar" hidden><span class="msg">Unsaved changes</span><p class="err" id="grants-error" role="alert"></p><button class="btn small" type="button" id="grants-discard">Discard</button><button class="btn small primary" type="button" id="grants-save">Save access</button></div>`;

    const bar = container.querySelector(".save-bar");
    const showBar = () => {
        bar.hidden = sameGrants(edit.original, edit.current);
    };
    showBar();

    container.querySelector(".matrix").addEventListener("change", event => {
        const box = event.target;
        if (!(box instanceof HTMLInputElement) || !box.dataset.key) return;
        const flags = { ...(edit.current.get(box.dataset.key) ?? NONE), [box.dataset.flag]: box.checked };
        edit.current.set(box.dataset.key, flags);
        setError(container, "grants-error", null);
        showBar();
    });

    container.querySelector("#grants-discard").addEventListener("click", () => {
        edit.current = new Map(edit.original);
        drawMatrix(container, { v, key, title, blurb, grants, fixed, lockedWhy, save });
    });

    const saveButton = container.querySelector("#grants-save");
    saveButton.addEventListener("click", async () => {
        setError(container, "grants-error", null);
        const before = grantsBody(edit.original, users, groups);
        saveButton.disabled = true;
        try {
            const saved = await save(grantsBody(edit.current, users, groups));
            v.edit = { key, original: grantMap(saved), current: grantMap(saved) };
            undoable(`Saved access to ${title}.`, () => save(before));
            drawMatrix(container, { v, key, title, blurb, grants: saved, fixed, lockedWhy, save });
        } catch (error) {
            saveButton.disabled = false;
            if (error instanceof ApiError && error.errors) {
                setError(container, "grants-error", error.fieldError("users") ?? error.fieldError("groups") ?? error.title);
            } else {
                fail(error);
            }
        }
    });
}

const sectionsView = {
    skeleton: () => `
        <div class="access-layout">
            <nav class="toc" id="section-nav" aria-label="Sections"></nav>
            <div class="panel matrix-panel" id="users-content"><div class="empty">Loading…</div></div>
        </div>`,

    wire(v, body) {
        body.querySelector("#section-nav").addEventListener("click", event => {
            const link = event.target instanceof Element ? event.target.closest("a[data-section]") : null;
            if (link === null || event.metaKey || event.ctrlKey || event.shiftKey || event.button !== 0) return;
            event.preventDefault();
            navigate(link.getAttribute("href"), { replace: true });
        });
    },

    async load() {
        const [permissions, users, groups] = await Promise.all([api.get("/permissions"), api.get("/users"), api.get("/groups")]);
        return { permissions: permissions.items, users: users.items, groups: groups.items };
    },

    async draw(v) {
        const items = v.data.permissions;
        const wanted = param("section");
        const current = items.find(i => i.section === wanted) ?? items[0];
        v.root.querySelector("#section-nav").innerHTML = `<span class="toc-label">Sections</span>` + items.map(i =>
            `<a href="${esc(tabUrl("sections", { section: i.section }))}" data-section="${esc(i.section)}" ${i === current ? `aria-current="true"` : ""}>${esc(sectionLabel(i.section))}</a>`).join("");

        const content = v.root.querySelector("#users-content");
        if (current === undefined) {
            content.innerHTML = `<div class="empty"><strong>No sections</strong>The server listed no sections.</div>`;
            return;
        }

        drawMatrix(content, {
            v,
            key: "section:" + current.section,
            title: sectionLabel(current.section),
            blurb: current.section in SECTIONS ? SECTIONS[current.section][1] : "",
            grants: current,
            fixed: fixedGroups(current.section),
            lockedWhy: canWrite(v.me) ? null : WHY.readOnly,
            save: async body => {
                const saved = await api.put("/permissions/" + encodeURIComponent(current.section), body);
                const index = v.data.permissions.findIndex(i => i.section === saved.section);
                if (index >= 0) v.data.permissions[index] = saved;
                return saved;
            },
        });
    },
};

const zonesView = {
    skeleton: () => `
        <form class="toolbar" id="zone-form" novalidate>
            <label for="zone-name">Zone</label>
            <input class="input" id="zone-name" list="zone-names" placeholder="home.arpa" autocomplete="off" spellcheck="false" aria-describedby="zone-hint">
            <datalist id="zone-names"></datalist>
            <button class="btn" type="submit">Show access</button>
            <span class="muted" id="zone-hint">Zone access needs Modify on Zones and View on the zone.</span>
        </form>
        <div class="panel matrix-panel" id="users-content"><div class="empty"><strong>Pick a zone</strong>Enter a zone's name to see who can view, change, and delete it.</div></div>`,

    wire(v, body) {
        const form = body.querySelector("#zone-form");
        form.addEventListener("submit", event => {
            event.preventDefault();
            const name = form.querySelector("#zone-name").value.trim().replace(/\.$/, "").toLowerCase();
            navigate(tabUrl("zones", { zone: name }), { replace: true });
        });
    },

    async load(v) {
        if (v.me.permissions.zones?.modify !== true) return { users: [], groups: [], zones: [], grants: new Map() };
        const [users, groups, zones] = await Promise.all([
            api.get("/users"),
            api.get("/groups"),
            // The zone list only fills the name suggestions, so the tab works without it.
            api.get("/zones").then(r => r.items.map(z => z.name), () => []),
        ]);
        return { users: users.items, groups: groups.items, zones, grants: new Map() };
    },

    async draw(v, gen) {
        const content = v.root.querySelector("#users-content");
        const input = v.root.querySelector("#zone-name");
        const zone = param("zone").toLowerCase();
        if (document.activeElement !== input) input.value = zone;
        v.root.querySelector("#zone-names").innerHTML = v.data.zones.map(z => `<option value="${esc(z)}">`).join("");

        if (v.me.permissions.zones?.modify !== true) {
            input.disabled = true;
            content.innerHTML = `<div class="empty"><strong>No access</strong>${esc(WHY.zoneModify)}</div>`;
            return;
        }
        if (!zone) {
            content.innerHTML = `<div class="empty"><strong>Pick a zone</strong>Enter a zone's name to see who can view, change, and delete it.</div>`;
            return;
        }

        let grants = v.data.grants.get(zone);
        if (grants === undefined) {
            content.innerHTML = `<div class="empty">Loading…</div>`;
            try {
                grants = await api.get("/zones/" + encodeURIComponent(zone) + "/permissions");
            } catch (error) {
                if (gen !== v.gen) return;
                if (error instanceof ApiError && error.code === "forbidden") {
                    content.innerHTML = `<div class="empty"><strong>Can't show ${esc(zone)}</strong>Either there's no zone by that name, or your account can't view it.</div>`;
                    return;
                }
                throw error;
            }
            if (gen !== v.gen) return;
            v.data.grants.set(zone, grants);
        }

        drawMatrix(content, {
            v,
            key: "zone:" + zone,
            title: zone,
            blurb: "Who can view, change, and delete this zone and its records. Listing and creating zones are under Section access.",
            grants,
            fixed: fixedGroups("zones"),
            lockedWhy: holdsOnZone(grants, v.me, "delete") ? null : WHY.zoneDelete,
            save: async body => {
                const saved = await api.put("/zones/" + encodeURIComponent(zone) + "/permissions", body);
                v.data.grants.set(zone, saved);
                return saved;
            },
        });
    },
};

/**
 * Whether the caller holds a flag on a zone, through their own grant or one of their groups', from the zone's grants
 * as GET /zones/{name}/permissions lists them.
 */
export function holdsOnZone(grants, me, flag) {
    if (grants.users.some(u => same(u.username, me.username) && u[flag])) return true;
    return grants.groups.some(g => g[flag] && me.groups.some(name => same(name, g.name)));
}

// Tokens: the caller's own API tokens, or everyone's with administration: view

const tokensView = {
    skeleton: () => `
        <div class="toolbar"><span class="muted">For scripts and metrics scrapers. A token can do only what it was given and what its maker can still do.</span></div>
        <div class="panel table-panel" id="users-content"><div class="empty">Loading…</div></div>`,

    wire(v, body) {
        body.querySelector("#users-content").addEventListener("click", event => {
            const button = event.target instanceof Element ? event.target.closest("button[data-token]") : null;
            const token = button === null ? undefined : v.data?.tokens.find(t => t.id === button.dataset.token);
            if (token === undefined) return;
            if (button.dataset.action === "edit") openTokenSheet(v.me, token);
            else revokeToken(token);
        });
    },

    async load() {
        const tokens = await api.get("/tokens");
        return { tokens: tokens.items };
    },

    async draw(v) {
        const me = v.me;
        const everyone = canSeeAll(me);
        const adminModify = me.permissions.administration?.modify === true;
        const adminDelete = canWrite(me);
        const content = v.root.querySelector("#users-content");

        if (v.data.tokens.length === 0) {
            content.innerHTML = `<div class="empty"><strong>No API tokens</strong>Create one for a script or a metrics scraper.</div>`;
            return;
        }
        content.innerHTML = `
            <table class="table">
                <thead><tr><th>Name</th>${everyone ? "<th>Owner</th>" : ""}<th>Can do</th><th class="hide-narrow">Created</th><th>Last used</th><th class="hide-narrow">Expires</th><th><span class="sr-only">Actions</span></th></tr></thead>
                <tbody>${v.data.tokens.map(t => {
                    const own = same(t.createdBy, me.username);
                    const edit = own || adminModify ? `<button class="btn small quiet" type="button" data-token="${esc(t.id)}" data-action="edit">Edit</button>` : "";
                    const revoke = own || adminDelete ? `<button class="btn small quiet bad" type="button" data-token="${esc(t.id)}" data-action="revoke">Revoke</button>` : "";
                    return `<tr>
                        <td><b>${esc(t.name)}</b></td>
                        ${everyone ? `<td>${esc(t.createdBy)}${own ? ` <span class="chip brass">You</span>` : ""}</td>` : ""}
                        <td>${grantsHtml(t.permissions)}</td>
                        <td class="muted hide-narrow">${esc(formatAgo(t.createdAt))}</td>
                        <td>${t.lastUsedAt ? `${esc(formatAgo(t.lastUsedAt))}${t.lastUsedFrom ? `<div class="client-ip">from ${esc(t.lastUsedFrom)}</div>` : ""}` : `<span class="muted">Never</span>`}</td>
                        <td class="muted hide-narrow">${t.expiresAt ? esc(new Date(t.expiresAt).toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" })) : "Never"}</td>
                        <td><div class="row-actions">${edit}${revoke}</div></td>
                    </tr>`;
                }).join("")}</tbody>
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

/** The local date an expiry falls on, as a date input holds it. */
function localDate(iso) {
    const at = new Date(iso);
    const pad = n => String(n).padStart(2, "0");
    return `${at.getFullYear()}-${pad(at.getMonth() + 1)}-${pad(at.getDate())}`;
}

/**
 * Opens the sheet that creates a token, or edits `token` when one is given. A flag the caller lacks can't be added,
 * but one the token already holds stays ticked and can be cleared. An edit sends only the fields that changed.
 */
function openTokenSheet(me, token = null) {
    closeSheet(SHEET_ID);
    const editing = token !== null;
    const has = (section, flag) => editing && token.permissions[section]?.[flag] === true;
    const sections = Object.keys(me.permissions);
    const rows = sections.map(section => `
        <tr>
            <th scope="row"><span class="name">${esc(sectionLabel(section))}</span>${section in SECTIONS ? `<span class="sub">${esc(SECTIONS[section][1])}</span>` : ""}</th>
            ${FLAGS.map(flag => {
                const held = me.permissions[section][flag] === true;
                const kept = has(section, flag);
                const note = held ? "" : kept ? " (you don't hold this; the token keeps it unless you clear it)" : " (you don't hold this)";
                return `<td class="c"><input type="checkbox" data-section="${esc(section)}" data-flag="${flag}" aria-label="${esc(sectionLabel(section))}: ${flag}${note}" ${kept ? "checked" : ""} ${held || kept ? "" : "disabled"}></td>`;
            }).join("")}
        </tr>`).join("");

    const dialog = sheet(
        SHEET_ID,
        editing ? `Edit ${token.name}` : "Create an API token",
        `
        ${editing ? `<p class="muted">Made by <b>${esc(token.createdBy)}</b>. Its secret stays the same, and changes apply to its next request.</p>` : ""}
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
            <p class="hint">${editing ? "It can gain only what you can do yourself, and keeps what it holds until you clear it. It never does more than its maker can do." : "Never more than you can do yourself, and it loses anything you lose later."} A token can't manage users, access, or other tokens.</p>
            <table class="table compact matrix"><thead><tr><th>Section</th><th class="c">View</th><th class="c">Modify</th><th class="c">Delete</th></tr></thead><tbody>${rows}</tbody></table>
            <p class="err" id="token-permissions-error"></p>
        </fieldset>
        <p class="err" id="token-error" role="alert"></p>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn primary" type="submit">${editing ? "Save" : "Create token"}</button>`
    );

    const name = dialog.querySelector("#token-name");
    const expires = dialog.querySelector("#token-expires");
    const startExpiry = editing && token.expiresAt ? localDate(token.expiresAt) : "";
    name.value = editing ? token.name : "";
    expires.value = startExpiry;

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        if (dialog.dataset.done === "true") {
            dialog.close();
            return;
        }
        for (const id of ["token-name-error", "token-expires-error", "token-permissions-error", "token-error"]) setError(dialog, id, null);
        const trimmed = name.value.trim();
        if (trimmed === "") {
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
            if (!editing) {
                const created = await api.post("/tokens", { name: trimmed, permissions, expiresAt });
                showSecret(dialog, created);
            } else {
                const patch = {};
                if (trimmed !== token.name) patch.name = trimmed;
                if (expires.value !== startExpiry) patch.expiresAt = expiresAt;
                if (sections.some(s => FLAGS.some(f => permissions[s][f] !== has(s, f)))) patch.permissions = permissions;
                if (Object.keys(patch).length > 0) {
                    const saved = await api.patch(`/tokens/${encodeURIComponent(token.id)}`, patch);
                    toast(`Saved ${saved.name}.`);
                }
                dialog.close();
            }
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
            if (!shown) setError(dialog, "token-error", message(error));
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

async function revokeToken(token) {
    const confirmed = await confirmDialog({
        title: `Revoke ${token.name}?`,
        text: "Anything using it stops working on its next request. A revoked token can't be brought back; make a new one instead.",
        confirmLabel: "Revoke",
    });
    if (!confirmed) return;
    try {
        await api.delete(`/tokens/${encodeURIComponent(token.id)}`);
        toast(`Revoked ${token.name}.`);
    } catch (error) {
        fail(error);
    }
    refresh();
}

const VIEWS = { users: usersView, groups: groupsView, tokens: tokensView, sections: sectionsView, zones: zonesView };

/** The page's items for the command palette. */
export function usersCommands(me) {
    const hint = canSeeAll(me) ? "Users and permissions" : TOKENS_ONLY_TITLE;
    const items = [];
    if (canSeeAll(me)) {
        items.push({ group: "Go to", label: "Groups", hint, kind: "Page", run: () => navigate(tabUrl("groups")) });
        items.push({ group: "Go to", label: "Section access", hint, kind: "Page", run: () => navigate(tabUrl("sections")) });
        items.push({ group: "Go to", label: "Zone access", hint, kind: "Page", run: () => navigate(tabUrl("zones")) });
    }
    items.push({ group: "Actions", label: "Create an API token", hint, kind: "Access", run: () => {
        navigate(tabUrl("tokens"));
        openTokenSheet(me);
    } });
    if (canWrite(me)) {
        items.push({ group: "Actions", label: "New local user", hint, kind: "Users", run: () => {
            navigate(tabUrl("users"));
            openNewUser();
        } });
        items.push({ group: "Actions", label: "New group", hint, kind: "Users", run: () => {
            navigate(tabUrl("groups"));
            openNewGroup();
        } });
    }
    return items;
}
