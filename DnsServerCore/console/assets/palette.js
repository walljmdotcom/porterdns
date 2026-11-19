// The command palette: type to find a page or an action, arrows to move, Enter to run.

import { esc, showModal } from "./dom.js";

/**
 * The items matching a query, in their given order. An item is `{ group, label, hint, kind, run }`; a query
 * matches when every word in it appears in the label or hint.
 */
export function filterItems(items, query) {
    const words = query.toLowerCase().split(/\s+/).filter(w => w !== "");
    if (words.length === 0) return items;
    return items.filter(item => {
        const text = (item.label + " " + (item.hint ?? "")).toLowerCase();
        return words.every(w => text.includes(w));
    });
}

/** Builds the palette once. `source` returns every item the palette can offer right now. */
export function createPalette(source) {
    const dialog = document.createElement("dialog");
    dialog.className = "palette";
    dialog.setAttribute("aria-label", "Command palette");
    dialog.innerHTML = `
        <input type="text" id="palette-input" placeholder="Type a page or an action" autocomplete="off" spellcheck="false"
            role="combobox" aria-expanded="true" aria-controls="palette-list" aria-autocomplete="list" aria-label="Find a page or action">
        <ul id="palette-list" role="listbox" aria-label="Results"></ul>
        <div class="palette-foot" aria-hidden="true"><span><kbd>↑</kbd> <kbd>↓</kbd> to move</span><span><kbd>↵</kbd> to open</span><span><kbd>esc</kbd> to close</span></div>`;
    document.body.append(dialog);

    const input = dialog.querySelector("input");
    const list = dialog.querySelector("ul");
    let shown = [];
    let index = 0;

    const mark = () => {
        for (const li of list.querySelectorAll("[data-i]")) li.setAttribute("aria-selected", String(Number(li.dataset.i) === index));
        const selected = list.querySelector(`#pal-${index}`);
        if (selected !== null) {
            selected.scrollIntoView({ block: "nearest" });
            input.setAttribute("aria-activedescendant", selected.id);
        } else {
            input.removeAttribute("aria-activedescendant");
        }
    };

    const fill = () => {
        shown = filterItems(source(), input.value);
        index = 0;
        let lastGroup = "";
        list.innerHTML = shown.map((item, i) => {
            const head = item.group !== lastGroup ? `<li class="group-label" role="presentation">${esc(item.group)}</li>` : "";
            lastGroup = item.group;
            return `${head}<li role="option" data-i="${i}" id="pal-${i}"><span>${esc(item.label)}</span>${item.hint ? `<span class="muted">${esc(item.hint)}</span>` : ""}<span class="kind">${esc(item.kind ?? "")}</span></li>`;
        }).join("") || `<li class="group-label" role="presentation">Nothing matches.</li>`;
        mark();
    };

    const run = item => {
        dialog.close();
        item.run();
    };

    input.addEventListener("input", fill);
    input.addEventListener("keydown", event => {
        if (event.key === "ArrowDown" && shown.length > 0) {
            index = Math.min(shown.length - 1, index + 1);
            mark();
            event.preventDefault();
        } else if (event.key === "ArrowUp" && shown.length > 0) {
            index = Math.max(0, index - 1);
            mark();
            event.preventDefault();
        } else if (event.key === "Enter" && shown[index]) {
            event.preventDefault();
            run(shown[index]);
        }
    });

    list.addEventListener("click", event => {
        const li = event.target instanceof Element ? event.target.closest("[data-i]") : null;
        if (li !== null) run(shown[Number(li.dataset.i)]);
    });
    list.addEventListener("mousemove", event => {
        const li = event.target instanceof Element ? event.target.closest("[data-i]") : null;
        if (li !== null && Number(li.dataset.i) !== index) {
            index = Number(li.dataset.i);
            mark();
        }
    });

    // A click on the backdrop lands on the dialog itself.
    dialog.addEventListener("click", event => {
        if (event.target === dialog) dialog.close();
    });

    return {
        open() {
            if (dialog.open) return;
            input.value = "";
            fill();
            showModal(dialog);
            input.focus();
        },
    };
}
