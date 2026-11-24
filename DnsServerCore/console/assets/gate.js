// The top bar's blocking control: whether blocking is on for the network, and a pause for a while or until resumed.
// It needs blocking: view to show and blocking: modify to change anything.

import { api, errorText } from "./api.js";
import { esc } from "./dom.js";
import { toast } from "./toast.js";

const PAUSES = [[1, "1 minute"], [5, "5 minutes"], [15, "15 minutes"], [60, "1 hour"]];

/** When a pause ends, as a time today or a date and time after that. */
function untilText(iso) {
    const until = new Date(iso);
    const sameDay = until.toDateString() === new Date().toDateString();
    return sameDay
        ? until.toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" })
        : until.toLocaleString(undefined, { month: "short", day: "numeric", hour: "numeric", minute: "2-digit" });
}

/**
 * Draws the control into `slot` and keeps it current. `wireMenu(button, menu)` is the shell's menu behavior. Returns
 * `update(pause)`, which the shell calls with each pause event from the server; null when the user can't see blocking.
 */
export function setupGate(slot, me, wireMenu) {
    const blocking = me.permissions.blocking;
    if (!blocking || blocking.view !== true) return null;
    const canChange = blocking.modify === true;

    let expiry = null;

    const draw = pause => {
        clearTimeout(expiry);
        const paused = pause.paused === true;
        const label = paused ? (pause.until ? `Paused until ${untilText(pause.until)}` : "Blocking paused") : "Blocking on";

        slot.innerHTML = `
            <div class="gate" data-state="${paused ? "paused" : "on"}">
                <a class="gate-state" href="/console/blocking"><span class="dot"></span><span>${esc(label)}</span></a>
                ${!canChange ? "" : paused
                    ? `<button class="gate-pause" type="button" id="gate-resume">Resume</button>`
                    : `<button class="gate-pause" type="button" id="gate-pause" aria-haspopup="menu" aria-expanded="false" aria-controls="gate-menu">Pause</button>
                       <div class="popover" id="gate-menu" role="menu" aria-label="Pause blocking for everyone">
                           <h4>Pause blocking for everyone</h4>
                           ${PAUSES.map(([minutes, text]) => `<button class="item" type="button" role="menuitem" data-minutes="${minutes}">${text}</button>`).join("")}
                           <hr>
                           <button class="item" type="button" role="menuitem" data-minutes="">Until I turn it back on</button>
                       </div>`}
            </div>`;

        const change = async request => {
            try {
                draw(await request());
            } catch (error) {
                toast(errorText(error), { level: "error" });
            }
        };

        slot.querySelector("#gate-resume")?.addEventListener("click", () => change(() => api.delete("/blocking/pause")));

        const menu = slot.querySelector("#gate-menu");
        if (menu !== null) {
            wireMenu(slot.querySelector("#gate-pause"), menu);
            menu.addEventListener("click", event => {
                const item = event.target instanceof Element ? event.target.closest("[data-minutes]") : null;
                if (item === null) return;
                const minutes = item.dataset.minutes === "" ? null : Number(item.dataset.minutes);
                change(() => api.put("/blocking/pause", { minutes }));
            });
        }

        // A timed pause ends on its own, so the control says so without waiting for the server.
        if (paused && pause.until) {
            const wait = Date.parse(pause.until) - Date.now();
            expiry = setTimeout(() => draw({ paused: false, until: null, devices: [] }), Math.min(Math.max(wait, 0) + 500, 2 ** 31 - 1));
        }
    };

    api.get("/blocking/pause").then(draw, () => {
        // The control stays out of the bar when the pause can't be read.
    });

    return draw;
}
