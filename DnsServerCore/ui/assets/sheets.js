// Side sheets the URL opens. A query parameter names the open sheet, the page calls syncSheet on every draw so the
// sheet follows the URL, and closing the sheet takes the parameter out of the URL. Build the sheet with dom.js's sheet.

import { showModal } from "./dom.js";
import { navigate, onNavigate, param, parseRoute, withParam } from "./router.js";

// Marks a sheet the page closed or replaced, so closing it leaves the URL alone.
const BY_PAGE = "page";

/** Closes the sheet `id` without changing the URL, because the page has moved on. */
export function closeSheet(id) {
    const open = document.getElementById(id);
    if (open === null) return;
    open.dataset.closing = BY_PAGE;
    open.close();
}

/** Closes the sheet `id` whenever the browser goes to a page other than `page`, since the sheet belongs to that page. */
export function closeSheetOffPage(id, page) {
    onNavigate(() => {
        if (parseRoute(location.pathname)?.page !== page) closeSheet(id);
    });
}

/**
 * Opens, keeps, or closes the sheet `id` to match `key`, the URL's name for it ("" for none). `open` builds and shows
 * the sheet for `key`; `reopen` rebuilds it even when it's already open. A sheet shown without a key is left alone.
 */
export function syncSheet(id, key, open, { reopen = false } = {}) {
    const existing = document.getElementById(id);
    if (existing !== null && existing.dataset.key !== undefined) {
        // A closed sheet stays in the page until its close event runs, so only an open one counts as showing `key`.
        if (existing.open && existing.dataset.key === key && !reopen) return;
        existing.dataset.closing = BY_PAGE;
        // Closing gives focus back to what opened the sheet; one about to be replaced, or already closed, is removed.
        if (key || !existing.open) existing.remove();
        else existing.close();
    }
    if (key) open();
}

/** Shows `dialog` as the sheet for `key`. When the user closes it, `paramName` comes out of the URL. */
export function showSheet(dialog, key, paramName) {
    dialog.dataset.key = key;
    // The close event runs as a later task, and a click on the same link before then would find the URL unchanged and
    // do nothing. Watching the open attribute updates the URL before any other input is handled.
    const watcher = new MutationObserver(() => {
        if (dialog.open) return;
        watcher.disconnect();
        if (dialog.dataset.closing === BY_PAGE) return;
        if (param(paramName) !== "") navigate(withParam(paramName, ""), { replace: true });
    });
    watcher.observe(dialog, { attributes: true, attributeFilter: ["open"] });
    showModal(dialog);
}
