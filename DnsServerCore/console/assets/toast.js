// Short messages at the bottom of the screen: the result of the user's own action, or a notice from the server.

import { esc } from "./dom.js";

const LIFETIME_MS = { info: 5000, warning: 8000, error: 10000 };

function host() {
    let element = document.querySelector(".toasts");
    if (element === null) {
        element = document.createElement("div");
        element.className = "toasts";
        element.setAttribute("role", "status");
        element.setAttribute("aria-live", "polite");
        document.body.append(element);
    }
    return element;
}

/**
 * Shows a toast. `level` is info, warning, or error. `action` adds a button: `{ label, run }`. The toast stays while
 * the pointer or focus is on it.
 */
export function toast(message, { level = "info", action = null } = {}) {
    const element = document.createElement("div");
    element.className = "toast " + (level in LIFETIME_MS ? level : "info");
    element.innerHTML = `<span>${esc(message)}</span>${action ? `<button type="button">${esc(action.label)}</button>` : ""}`;
    if (action) {
        element.querySelector("button").addEventListener("click", () => {
            element.remove();
            action.run();
        });
    }

    let timer;
    const start = () => {
        timer = setTimeout(() => element.remove(), LIFETIME_MS[level] ?? LIFETIME_MS.info);
    };
    const stop = () => clearTimeout(timer);
    element.addEventListener("pointerenter", stop);
    element.addEventListener("pointerleave", start);
    element.addEventListener("focusin", stop);
    element.addEventListener("focusout", start);

    host().append(element);
    start();
}
