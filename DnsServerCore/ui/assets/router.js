// The web UI's URLs. The path names the page and anything below it, the query holds the page's own state, and
// both survive a refresh or a bookmark.

export const ROOT = "/";
export const LOGIN = ROOT + "login";

// Paths the server answers itself, matched without regard to case as the server matches them.
const SERVER_PATHS = ["/api", "/sso"];

function isServerPath(pathname) {
    const lower = pathname.toLowerCase();
    return SERVER_PATHS.some(p => lower === p || lower.startsWith(p + "/"));
}

/**
 * Splits a web UI path into the page and the segments after it: `/zones/core.home` is page `zones` with rest
 * `["core.home"]`, and `/` is page `""`. Null for a path outside the web UI, such as one under /api.
 */
export function parseRoute(pathname) {
    if (!pathname.startsWith(ROOT) || isServerPath(pathname)) return null;
    const segments = pathname.slice(ROOT.length).split("/").filter(s => s !== "").map(decodeSegment);
    return { page: segments[0] ?? "", rest: segments.slice(1) };
}

function decodeSegment(segment) {
    try {
        return decodeURIComponent(segment);
    } catch {
        return segment;
    }
}

/**
 * Whether a value is a path a sign-in may return to. The rules match the server's check on the return path it
 * accepts for single sign-on: starting with `/` and outside /api and /sso, with no `//`, backslash, control
 * character, dot segment, or percent escape in the path part.
 */
export function isUiPath(value) {
    if (typeof value !== "string" || !value.startsWith(ROOT)) return false;
    if (value.includes("//") || value.includes("\\") || /[\u0000-\u001f\u007f-\u009f]/.test(value)) return false;
    const pathOnly = value.split(/[?#]/, 1)[0];
    return pathOnly.split("/").every(s => s !== "." && s !== ".." && !s.includes("%")) && !isServerPath(pathOnly);
}

/** The page a sign-in returns to: the given path when it is safe and isn't the login page, else the web UI root. */
export function returnPath(value) {
    if (!isUiPath(value)) return ROOT;
    const page = parseRoute(value.split(/[?#]/, 1)[0])?.page;
    return page === "login" ? ROOT : value;
}

/** The login page's URL, carrying where to go back to. */
export function loginUrl(returnTo) {
    const target = returnPath(returnTo);
    return target === ROOT ? LOGIN : `${LOGIN}?return=${encodeURIComponent(target)}`;
}

/** The current path and query, as a sign-in would return to it. */
export function currentLocation() {
    return location.pathname + location.search;
}

/** A query parameter of the current URL, or "" when it's absent. */
export function param(name) {
    return new URLSearchParams(location.search).get(name) ?? "";
}

/** The current URL with one query parameter set, or removed when `value` is empty. */
export function withParam(name, value) {
    const search = new URLSearchParams(location.search);
    if (value) search.set(name, value);
    else search.delete(name);
    const qs = search.toString();
    return location.pathname + (qs ? "?" + qs : "");
}

const listeners = new Set();

/**
 * Calls `handler` after every change of URL made here or by the browser's back and forward, in the order the
 * handlers were added. Returns a function that stops the calls.
 */
export function onNavigate(handler) {
    listeners.add(handler);
    return () => listeners.delete(handler);
}

/**
 * Moves to a web UI URL without reloading. Filters and tabs pass `replace` so each click doesn't add a history
 * entry.
 */
export function navigate(url, { replace = false } = {}) {
    if (url === currentLocation()) return;
    if (replace) history.replaceState(null, "", url);
    else history.pushState(null, "", url);
    for (const handler of listeners) handler();
}

/** Routes clicks on same-origin web UI links through navigate, leaving new-tab and download clicks alone. */
export function startRouter() {
    addEventListener("popstate", () => {
        for (const handler of listeners) handler();
    });

    document.addEventListener("click", event => {
        if (event.defaultPrevented || event.button !== 0) return;
        if (event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
        const link = event.target instanceof Element ? event.target.closest("a[href]") : null;
        if (link === null || link.target || link.hasAttribute("download")) return;
        const url = new URL(link.href);
        if (url.origin !== location.origin || parseRoute(url.pathname) === null) return;
        if (parseRoute(url.pathname).page === "login") return;
        // A link to a spot on this page, such as the skip link, is the browser's to follow.
        if (url.pathname + url.search === currentLocation() && url.hash) return;
        event.preventDefault();
        navigate(url.pathname + url.search + url.hash);
    });
}
