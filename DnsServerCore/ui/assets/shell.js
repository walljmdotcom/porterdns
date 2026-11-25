// The frame around every signed-in page: the rail, the top bar with the palette, theme switch, and user menu, the
// notices stream, and the idle check.

import { api, ApiError, apiUrl, lastActivity } from "./api.js";
import { openPasswordSheet, openTotpSheet } from "./account.js";
import { brandMark, esc, svg } from "./dom.js";
import { setupGate } from "./gate.js";
import { canSee, pageAt, pages, pageUrl } from "./pages.js";
import { createPalette } from "./palette.js";
import { LOGIN, isUiPath, navigate, onNavigate, parseRoute } from "./router.js";
import { toast } from "./toast.js";

const THEME_KEY = "porter-theme";

// The server ends an idle session at its own deadline; checking a little after that keeps this tab's check from
// being the request that extends it.
const IDLE_SLACK_MS = 5000;

/** Draws the shell for the signed-in user `me` (the /me body) and keeps it in step with the URL. */
export function startShell(root, me) {
    const visible = pages.filter(p => canSee(p, me.permissions));

    root.innerHTML = `
        <a class="skip-link" href="#main">Skip to content</a>
        <div class="shell">
            <aside class="rail">
                <a class="brand" href="/" aria-label="Porter overview">${brandMark()}Porter</a>
                <nav class="nav" aria-label="Main">${navHtml(visible)}</nav>
                <div class="rail-foot" id="rail-foot"><strong>${esc(location.hostname)}</strong><br>PorterDNS</div>
            </aside>
            <div class="main">
                <header class="topbar">
                    <button class="search-trigger" type="button" id="open-palette" aria-keyshortcuts="Control+K Meta+K /">
                        ${svg("search", 16)}<span class="hide-narrow">Find a page or an action</span><span class="show-narrow">Search</span><kbd>${/Mac|iPhone|iPad/.test(navigator.platform) ? "⌘K" : "Ctrl K"}</kbd>
                    </button>
                    <div class="topbar-right">
                        <div id="gate-slot"></div>
                        <button class="icon-btn" type="button" id="theme"></button>
                        <div class="user">
                            <button class="avatar" type="button" id="user-button" aria-haspopup="menu" aria-expanded="false" aria-controls="user-menu" aria-label="Account: ${esc(me.displayName || me.username)}">${esc(initials(me))}</button>
                            <div class="popover" id="user-menu" role="menu" aria-label="Account"></div>
                        </div>
                    </div>
                </header>
                <main class="page" id="main" tabindex="-1"></main>
            </div>
        </div>`;

    const state = { me };
    const userButton = root.querySelector("#user-button");
    const menu = root.querySelector("#user-menu");

    const actions = {
        changePassword: () => {
            userButton.focus();
            openPasswordSheet();
        },
        twoFactor: () => {
            userButton.focus();
            openTotpSheet(state.me, enabled => {
                state.me = { ...state.me, totpEnabled: enabled };
                renderUserMenu(menu, state.me, actions);
            });
        },
        signOut,
        toggleTheme: () => setTheme(currentTheme() === "dark" ? "light" : "dark"),
    };

    renderUserMenu(menu, me, actions);
    wireMenu(userButton, menu);
    setupTheme(root.querySelector("#theme"));

    const palette = createPalette(() => paletteItems(visible, state.me, actions));
    root.querySelector("#open-palette").addEventListener("click", () => palette.open());
    setupKeys(visible, palette);

    let shownPage;
    const render = () => {
        const main = root.querySelector("#main");
        const page = renderPage(main, visible, state.me);
        // Moving to another page puts focus on its heading, so a screen reader announces where the user landed. A
        // change within a page, such as a tab or a filter, leaves focus where it is.
        if (shownPage !== undefined && page !== shownPage) (main.querySelector("h1") ?? main).focus();
        shownPage = page;
    };
    onNavigate(render);
    render();

    const updateGate = setupGate(root.querySelector("#gate-slot"), me, wireMenu);
    connectEvents(updateGate);
    watchIdle(me.idleTimeoutSeconds);
    showServer(root.querySelector("#rail-foot"));
}

/** Names the server and Porter's version in the rail, once /system answers. */
async function showServer(foot) {
    try {
        const system = await api.get("/system");
        foot.innerHTML = `<strong>${esc(system.serverName)}</strong><br>PorterDNS ${esc(system.version)}`;
    } catch {
        // The host name the page was loaded from stays.
    }
}

function navHtml(visible) {
    return visible.map((p, i) => {
        const gap = p.secondary && (i === 0 || !visible[i - 1].secondary) ? '<span class="nav-gap" aria-hidden="true"></span>' : "";
        return `${gap}<a href="${pageUrl(p)}" class="${p.secondary ? "secondary" : ""}" data-page="${p.id}" aria-keyshortcuts="G ${p.key.toUpperCase()}">${svg(p.id)}<span>${esc(p.label)}</span><span class="key" aria-hidden="true">G ${p.key.toUpperCase()}</span></a>`;
    }).join("");
}

function initials(me) {
    const words = (me.displayName || me.username).trim().split(/\s+/);
    const letters = words.length > 1 ? words[0][0] + words[words.length - 1][0] : words[0].slice(0, 2);
    return letters.toUpperCase();
}

/** Draws the page the URL names for the signed-in user `me`, and returns it, or null when no page is there. */
function renderPage(main, visible, me) {
    const route = parseRoute(location.pathname) ?? { page: "", rest: [] };
    const page = pageAt(route.page);

    for (const link of document.querySelectorAll(".nav a")) {
        if (page !== null && link.dataset.page === page.id) link.setAttribute("aria-current", "page");
        else link.removeAttribute("aria-current");
    }

    if (page === null) {
        document.title = "Not found | Porter";
        main.innerHTML = stateHtml("Nothing is here", "There's no page at this address.", "Go to the overview", "/");
    } else if (!visible.includes(page)) {
        document.title = `${page.label} | Porter`;
        main.innerHTML = stateHtml(page.title, "Your account doesn't have access to this page.");
    } else {
        document.title = `${page.label} | Porter`;
        if (page.render) {
            page.render(main, { page, route, me });
        } else {
            main.innerHTML = `
                <div class="page-head"><div><h1 tabindex="-1">${esc(page.title)}</h1><p>${esc(page.blurb)}</p></div></div>
                <div class="panel"><div class="empty"><strong>Coming in a later phase</strong>This page isn't built yet.</div></div>`;
        }
    }

    return page;
}

function stateHtml(title, text, linkLabel = null, href = null) {
    return `
        <div class="page-head"><div><h1 tabindex="-1">${esc(title)}</h1></div></div>
        <div class="panel"><div class="empty"><strong>${esc(title)}</strong>${esc(text)}${linkLabel ? `<br><a class="btn" href="${esc(href)}">${esc(linkLabel)}</a>` : ""}</div></div>`;
}

function renderUserMenu(menu, me, actions) {
    const local = me.type === "local";
    const groups = me.groups.filter(g => g !== "Everyone");
    menu.innerHTML = `
        <div class="who"><b>${esc(me.displayName || me.username)}</b><span>${esc(me.username)}, ${local ? "local account" : "signed in with Keycloak"}</span>${groups.length ? `<span>${esc(groups.join(", "))}</span>` : ""}</div>
        <hr>
        <a class="item" role="menuitem" href="/system/tokens">API tokens<span></span></a>
        <a class="item" role="menuitem" href="/system/sessions">Your sessions<span></span></a>
        ${local ? `
        <button class="item" type="button" role="menuitem" data-action="changePassword">Change password<span></span></button>
        <button class="item" type="button" role="menuitem" data-action="twoFactor">Two-factor sign-in<span>${me.totpEnabled ? "On" : "Off"}</span></button>`
        : `<div class="who"><span>Keycloak manages your password and two-factor sign-in.</span></div>`}
        <hr>
        <button class="item" type="button" role="menuitem" data-action="signOut">Sign out<span></span></button>`;

    for (const item of menu.querySelectorAll("[data-action]")) {
        item.addEventListener("click", () => actions[item.dataset.action]());
    }
}

/** A button that opens a menu: arrows move between items, Escape closes it and returns to the button. */
function wireMenu(button, menu) {
    const items = () => [...menu.querySelectorAll("[role=menuitem]")];
    const setOpen = (open, focusButton = false) => {
        menu.classList.toggle("open", open);
        button.setAttribute("aria-expanded", String(open));
        if (open) items()[0]?.focus();
        else if (focusButton) button.focus();
    };

    button.addEventListener("click", event => {
        event.stopPropagation();
        setOpen(!menu.classList.contains("open"));
    });
    button.addEventListener("keydown", event => {
        if (event.key === "ArrowDown") {
            event.preventDefault();
            setOpen(true);
        }
    });
    menu.addEventListener("click", event => {
        if (event.target instanceof Element && event.target.closest("[role=menuitem]")) setOpen(false);
    });
    menu.addEventListener("keydown", event => {
        const list = items();
        const at = list.indexOf(document.activeElement);
        if (event.key === "Escape") {
            event.preventDefault();
            setOpen(false, true);
        } else if (event.key === "ArrowDown" || event.key === "ArrowUp") {
            event.preventDefault();
            const step = event.key === "ArrowDown" ? 1 : -1;
            list[(at + step + list.length) % list.length].focus();
        } else if (event.key === "Home" || event.key === "End") {
            event.preventDefault();
            list[event.key === "Home" ? 0 : list.length - 1].focus();
        } else if (event.key === "Tab") {
            setOpen(false);
        }
    });
    document.addEventListener("click", event => {
        if (!menu.contains(event.target)) setOpen(false);
    });
}

function currentTheme() {
    return document.documentElement.dataset.theme === "dark" ? "dark" : "light";
}

function setTheme(theme) {
    document.documentElement.dataset.theme = theme;
    try {
        localStorage.setItem(THEME_KEY, theme);
    } catch {
        // Storage is off; the choice lasts until the page reloads.
    }
    document.dispatchEvent(new CustomEvent("themechange"));
}

function setupTheme(button) {
    const show = () => {
        const dark = currentTheme() === "dark";
        button.innerHTML = svg(dark ? "sun" : "moon", 18);
        button.setAttribute("aria-label", dark ? "Switch to the light theme" : "Switch to the dark theme");
    };
    button.addEventListener("click", () => setTheme(currentTheme() === "dark" ? "light" : "dark"));
    document.addEventListener("themechange", show);
    show();
}

function paletteItems(visible, me, actions) {
    const items = visible.map(p => ({ group: "Go to", label: p.label, kind: `G ${p.key.toUpperCase()}`, run: () => navigate(pageUrl(p)) }));
    items.push({ group: "Go to", label: "API tokens", hint: "System", kind: "Page", run: () => navigate("/system/tokens") });
    items.push({ group: "Go to", label: "Your sessions", hint: "System", kind: "Page", run: () => navigate("/system/sessions") });
    const pageCommands = visible.flatMap(p => (p.commands ? p.commands(me) : []));
    items.push(...pageCommands.filter(item => item.group === "Go to"));

    const dark = currentTheme() === "dark";
    items.push({ group: "Actions", label: dark ? "Switch to the light theme" : "Switch to the dark theme", kind: "Theme", run: actions.toggleTheme });
    if (me.type === "local") {
        items.push({ group: "Actions", label: "Change your password", kind: "Account", run: actions.changePassword });
        items.push({ group: "Actions", label: me.totpEnabled ? "Two-factor sign-in" : "Set up two-factor sign-in", kind: "Account", run: actions.twoFactor });
    }
    items.push(...pageCommands.filter(item => item.group !== "Go to"));
    items.push({ group: "Actions", label: "Sign out", kind: "Account", run: actions.signOut });
    return items;
}

function setupKeys(visible, palette) {
    let pendingG = false;
    document.addEventListener("keydown", event => {
        if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === "k") {
            event.preventDefault();
            palette.open();
            return;
        }

        const target = document.activeElement;
        const typing = target instanceof HTMLElement && (target.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(target.tagName));
        if (typing || event.metaKey || event.ctrlKey || event.altKey || document.querySelector("dialog[open]")) return;

        if (event.key === "/") {
            event.preventDefault();
            palette.open();
        } else if (pendingG) {
            pendingG = false;
            // The letter after G is the chord's, so a page's own key for that letter doesn't also fire.
            if (event.key.length === 1) event.preventDefault();
            const page = visible.find(p => p.key === event.key.toLowerCase());
            if (page) navigate(pageUrl(page));
        } else if (event.key === "g") {
            pendingG = true;
            setTimeout(() => {
                pendingG = false;
            }, 900);
        }
    });
}

async function signOut() {
    try {
        await api.post("/auth/sign-out");
    } catch (error) {
        if (!(error instanceof ApiError) || error.status !== 401) {
            toast(error instanceof ApiError ? error.title : "Sign-out failed.", { level: "error" });
            return;
        }
    }
    location.replace(LOGIN);
}

/**
 * Shows the server's notices as toasts. The browser reconnects a dropped stream on its own; a stream it gave up on
 * means the server refused it, so /me finds out whether the session ended, which sends the tab to sign-in.
 */
function connectEvents(onPause, delayMs = 0) {
    setTimeout(() => {
        // The pause topic needs blocking: view, which is also what gives the shell something to show it in.
        const source = new EventSource(apiUrl("/events?topics=" + (onPause ? "notices,pause" : "notices")));
        if (onPause) {
            source.addEventListener("pause", event => {
                try {
                    onPause(JSON.parse(event.data));
                } catch {
                    // A body that isn't JSON changes nothing.
                }
            });
        }
        source.addEventListener("notice", event => {
            let notice;
            try {
                notice = JSON.parse(event.data);
            } catch {
                return;
            }
            const link = isUiPath(notice.link) ? notice.link : null;
            toast(String(notice.message ?? ""), {
                level: notice.level,
                action: link ? { label: "Show", run: () => navigate(link) } : null,
            });
        });
        source.addEventListener("error", async () => {
            if (source.readyState !== EventSource.CLOSED) return;
            try {
                await api.get("/me");
                connectEvents(onPause, Math.min(Math.max(delayMs * 2, 5000), 60000));
            } catch {
                // A 401 has already sent the tab to sign-in; anything else gets another try later.
                connectEvents(onPause, 60000);
            }
        });
    }, delayMs);
}

/** Checks the session once the server's idle timeout has passed since this tab last called it. */
function watchIdle(idleTimeoutSeconds) {
    if (!(idleTimeoutSeconds > 0)) return;
    const check = () => {
        const due = lastActivity() + idleTimeoutSeconds * 1000 + IDLE_SLACK_MS;
        const wait = due - Date.now();
        if (wait > 0) {
            setTimeout(check, wait);
            return;
        }
        api.get("/me").then(check, error => {
            if (!(error instanceof ApiError) || error.code !== "unauthenticated") setTimeout(check, 60000);
        });
    };
    check();
}
