// Small DOM helpers shared by the shell and the pages.

/** Escapes text for use inside HTML markup and attribute values. */
export function esc(value) {
    return String(value).replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
}

const icons = {
    overview: '<path d="M5 21V8a7 7 0 0 1 14 0v13"/><path d="M3 21h18"/><path d="M14.5 14.5h.01"/>',
    queries: '<path d="M4 6h16M4 12h16M4 18h10"/>',
    clients: '<rect x="3" y="4" width="13" height="10" rx="1.5"/><path d="M7 18h5"/><rect x="18" y="8" width="4" height="11" rx="1"/>',
    blocking: '<path d="M12 3 4.5 6v5.5c0 4.6 3.1 8 7.5 9.5 4.4-1.5 7.5-4.9 7.5-9.5V6L12 3Z"/><path d="m9 12 2 2 4-4"/>',
    dhcp: '<rect x="3" y="14" width="18" height="6" rx="1.5"/><path d="M7 17h.01M11 17h.01"/><path d="M12 14V9"/><path d="M8.5 6.5a5 5 0 0 1 7 0M6 4a8.5 8.5 0 0 1 12 0"/>',
    zones: '<circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c2.6 2.6 3.8 5.6 3.8 9s-1.2 6.4-3.8 9c-2.6-2.6-3.8-5.6-3.8-9S9.4 5.6 12 3Z"/>',
    settings: '<path d="M4 7h10M18 7h2M4 17h4M12 17h8"/><circle cx="16" cy="7" r="2"/><circle cx="10" cy="17" r="2"/>',
    lookup: '<circle cx="10" cy="10" r="6"/><path d="m20 20-5.5-5.5"/><path d="M7.5 10h5M10 7.5v5"/>',
    system: '<rect x="4" y="4" width="16" height="7" rx="1.5"/><rect x="4" y="13" width="16" height="7" rx="1.5"/><path d="M8 7.5h.01M8 16.5h.01"/>',
    users: '<circle cx="9" cy="8" r="3.5"/><path d="M2.5 20a6.5 6.5 0 0 1 13 0"/><path d="M16 4.5a3.5 3.5 0 0 1 0 7M18 14.5a6.5 6.5 0 0 1 3.5 5.5"/>',
    search: '<circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/>',
    moon: '<path d="M20 14.5A8 8 0 1 1 9.5 4a6.5 6.5 0 0 0 10.5 10.5Z"/>',
    sun: '<circle cx="12" cy="12" r="4"/><path d="M12 2v2M12 20v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M2 12h2M20 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4"/>',
};

/** An icon from the console's set as inline SVG markup. */
export function svg(name, size = 18) {
    return `<svg width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${icons[name] ?? ""}</svg>`;
}

/** Porter's arch mark. */
export function brandMark(size = 26) {
    return `<svg width="${size}" height="${size}" viewBox="0 0 26 26" aria-hidden="true">
        <path d="M5 24V11a8 8 0 0 1 16 0v13" fill="none" stroke="var(--brass)" stroke-width="2.4"/>
        <path d="M9.5 24V12.5a3.5 3.5 0 0 1 7 0V24" fill="var(--brass)" opacity=".35"/>
        <circle cx="15" cy="17.5" r="1.3" fill="var(--brass)"/>
    </svg>`;
}

/**
 * Opens a dialog as a modal and gives focus back to whatever had it when the dialog closes. The browser keeps focus
 * inside a modal dialog and closes it on Escape.
 */
export function showModal(dialog) {
    const opener = document.activeElement;
    dialog.addEventListener(
        "close",
        () => {
            if (opener instanceof HTMLElement && opener.isConnected) opener.focus();
        },
        { once: true }
    );
    dialog.showModal();
}

/**
 * Builds a side sheet: a modal dialog holding a form, with a title, a body, and a footer of buttons. Any button with
 * `data-close` closes it, and closing removes it. A sheet with the same id is replaced. Show it with showModal.
 */
export function sheet(id, title, body, footer) {
    document.getElementById(id)?.remove();
    const dialog = document.createElement("dialog");
    dialog.className = "sheet";
    dialog.id = id;
    dialog.setAttribute("aria-labelledby", id + "-title");
    dialog.innerHTML = `
        <form method="dialog" novalidate>
            <header><h2 id="${id}-title">${esc(title)}</h2><button class="btn small quiet" type="button" data-close>Close</button></header>
            <div class="sheet-body">${body}</div>
            <footer>${footer}</footer>
        </form>`;
    for (const button of dialog.querySelectorAll("[data-close]")) button.addEventListener("click", () => dialog.close());
    dialog.addEventListener("close", () => dialog.remove());
    document.body.append(dialog);
    return dialog;
}

/**
 * Shows or clears the message in the element with id `id` inside `container`, and marks the input it describes
 * (through aria-describedby) as invalid while there is one.
 */
export function setError(container, id, message) {
    const element = container.querySelector("#" + id);
    if (element === null) return;
    element.textContent = message ?? "";
    for (const input of container.querySelectorAll(`[aria-describedby~="${id}"]`)) {
        if (message) input.setAttribute("aria-invalid", "true");
        else input.removeAttribute("aria-invalid");
    }
}

/** A button, or the disabled button and the reason it can't be used beside it. */
export function buttonHtml(id, label, { cls = "", why = null, type = "button" } = {}) {
    if (why === null) return `<button class="btn ${cls}" type="${type}" id="${id}">${esc(label)}</button>`;
    return `<span class="why-wrap"><button class="btn ${cls}" type="${type}" id="${id}" disabled aria-describedby="${id}-why">${esc(label)}</button><span class="why" id="${id}-why">${esc(why)}</span></span>`;
}

/** Makes a button copy an input's value, selecting the text instead when the clipboard is unavailable. */
export function wireCopy(button, input) {
    button.addEventListener("click", async () => {
        try {
            await navigator.clipboard.writeText(input.value);
            button.textContent = "Copied";
        } catch {
            input.select();
        }
    });
}

/**
 * Asks before an action that can't be undone. Resolves true when the user confirms, false when they cancel or
 * press Escape. `danger` colors the confirm button as destructive.
 */
export function confirmDialog({ title, text, confirmLabel, danger = true }) {
    return new Promise(resolve => {
        const dialog = document.createElement("dialog");
        dialog.className = "confirm";
        dialog.setAttribute("aria-labelledby", "confirm-title");
        dialog.setAttribute("aria-describedby", "confirm-text");
        dialog.innerHTML = `
            <form method="dialog">
                <h2 id="confirm-title">${esc(title)}</h2>
                <p id="confirm-text">${esc(text)}</p>
                <footer>
                    <button class="btn quiet" type="submit" value="cancel">Cancel</button>
                    <button class="btn ${danger ? "danger" : "primary"}" type="submit" value="confirm">${esc(confirmLabel)}</button>
                </footer>
            </form>`;
        dialog.addEventListener("close", () => {
            resolve(dialog.returnValue === "confirm");
            dialog.remove();
        });
        document.body.append(dialog);
        showModal(dialog);
        dialog.querySelector("button[value=cancel]").focus();
    });
}

/** A past time as people say it: "just now", "5 minutes ago", "3 days ago", or the date past a month. */
export function formatAgo(iso, now = Date.now()) {
    const at = Date.parse(iso);
    if (Number.isNaN(at)) return "";
    const seconds = Math.max(0, Math.round((now - at) / 1000));
    const unit = (n, word) => `${n} ${word}${n === 1 ? "" : "s"} ago`;
    if (seconds < 60) return "just now";
    if (seconds < 3600) return unit(Math.floor(seconds / 60), "minute");
    if (seconds < 86400) return unit(Math.floor(seconds / 3600), "hour");
    if (seconds < 30 * 86400) return unit(Math.floor(seconds / 86400), "day");
    return new Date(at).toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" });
}
