// The Clients page. /console/clients lists the devices seen in the last 7 days, filtered by `q`, and
// /console/clients/{id} is one device: its name, which the console can set, where it was seen, and its DHCP lease.
// Renaming needs devices: modify. Reserving the device's address needs dhcp: modify, and giving it up dhcp: delete.

import { api, ApiError, errorText as message } from "./api.js";
import { esc, formatAgo } from "./dom.js";
import { navigate, param } from "./router.js";
import { toast, undoToast } from "./toast.js";

const ROOT = "/console/clients";

const NAME_SOURCES = {
    console: "Named here",
    dhcp: "Name from its DHCP lease",
    reverseDns: "Name from reverse DNS",
    none: "No name known",
};

function canRename(me) {
    return me.permissions.devices?.modify === true;
}

function deviceUrl(id) {
    return ROOT + "/" + encodeURIComponent(id);
}

function listUrl(q) {
    return ROOT + (q ? "?q=" + encodeURIComponent(q) : "");
}

/** Says why a call failed: the first field's own message when the server named a field, else the problem's title. */
function fail(error) {
    const first = error instanceof ApiError && error.errors ? Object.values(error.errors)[0]?.[0] : null;
    toast(first ?? message(error), { level: "error" });
}

/** What to call a device with no name: its MAC, or the address its queries come from. */
function label(device) {
    return device.name || device.mac || device.addresses[0] || "Unknown device";
}

/**
 * Who made the device, as the IEEE registries say. A small block's holder is often a module maker, so its block
 * shows beside it, and a CID holder assigns no unique addresses.
 */
function vendorText(device) {
    if (device.randomizedMac) return "Private address";
    const vendor = device.vendor;
    if (!vendor) return "";
    const name = vendor.name === "Private" ? "Private registration" : vendor.name;
    if (vendor.block === "cid") return name + " · CID";
    const blocks = { maM: "MA-M", maS: "MA-S", iab: "IAB" };
    return vendor.block in blocks ? `${name} · ${blocks[vendor.block]}` : name;
}

function seenHtml(device) {
    return `<span class="seen${device.online ? "" : " stale"}"><span class="dot"></span>${device.online ? "Online" : esc(formatAgo(device.lastSeenAt))}</span>`;
}

let view = null;

/** Draws the page for the URL. Called on every change of URL while the page is showing. */
export function renderClients(main, { page, route, me }) {
    const id = route.rest.length === 1 ? route.rest[0] : null;
    const mode = route.rest.length === 0 ? "list" : id !== null ? "device:" + id : "missing";

    if (view === null || !main.contains(view.root) || view.mode !== mode) {
        main.innerHTML = `<div class="clients-page"></div>`;
        view = { main, root: main.querySelector(".clients-page"), me, mode, gen: 0, devices: null };
        if (mode === "list") listSkeleton(view, page);
    }
    view.me = me;

    if (mode === "missing") {
        view.root.innerHTML = `<div class="panel"><div class="empty"><strong>Nothing is here</strong>There's no page at this address.<br><a class="btn" href="${ROOT}">Go to clients</a></div></div>`;
    } else if (mode === "list") {
        showList(view);
    } else {
        showDevice(view, id);
    }
}

function listSkeleton(v, page) {
    v.root.innerHTML = `
        <div class="page-head"><div><h1 tabindex="-1">${esc(page.title)}</h1><p>${esc(page.blurb)}</p></div>
            <div class="actions">${v.me.permissions.dhcp?.view === false ? "" : `<a class="btn" href="/console/dhcp">DHCP leases</a>`}</div></div>
        <div class="toolbar">
            <label class="sr-only" for="device-filter">Filter devices</label>
            <input class="input" type="search" id="device-filter" placeholder="Filter by name, address, or vendor" autocomplete="off">
            <span class="muted" id="device-count"></span>
        </div>
        <div class="panel table-panel" id="clients-content"><div class="empty">Loading…</div></div>`;
    const filter = v.root.querySelector("#device-filter");
    filter.addEventListener("input", () => navigate(listUrl(filter.value.trim()), { replace: true }));
}

function loadFailed(v, target, error, retry) {
    if (!(error instanceof ApiError)) throw error;
    target.innerHTML = `<div class="empty"><strong>${error.code === "forbidden" ? "No access" : "This didn't load"}</strong>${esc(message(error))}<br><button class="btn" type="button" id="clients-retry">Try again</button></div>`;
    target.querySelector("#clients-retry").addEventListener("click", retry);
}

async function showList(v) {
    const gen = ++v.gen;
    const content = v.root.querySelector("#clients-content");
    if (v.devices === null) {
        try {
            const devices = (await api.get("/devices")).items;
            if (gen !== v.gen) return;
            v.devices = devices;
        } catch (error) {
            if (gen !== v.gen) return;
            loadFailed(v, content, error, () => showList(v));
            return;
        }
    }

    const q = param("q");
    const filter = v.root.querySelector("#device-filter");
    if (filter.value.trim() !== q) filter.value = q;

    const words = q.toLowerCase().split(/\s+/).filter(w => w !== "");
    const shown = v.devices.filter(d => {
        const text = [label(d), d.mac ?? "", vendorText(d), ...d.addresses].join(" ").toLowerCase();
        return words.every(w => text.includes(w));
    });
    const total = v.devices.length;
    v.root.querySelector("#device-count").textContent = q ? `${shown.length} of ${total}` : `${total} ${total === 1 ? "device" : "devices"}`;

    if (total === 0) {
        content.innerHTML = `<div class="empty"><strong>No devices yet</strong>A device shows here once it asks this server something or takes a DHCP lease.</div>`;
    } else if (shown.length === 0) {
        content.innerHTML = `<div class="empty"><strong>No device matches</strong>Nothing here has that name, address, or vendor.</div>`;
    } else {
        content.innerHTML = `
            <table class="table devices">
                <thead><tr><th>Device</th><th>Address</th><th class="hide-narrow">Hardware</th><th>Lease</th><th>Last seen</th></tr></thead>
                <tbody>${shown.map(deviceRowHtml).join("")}</tbody>
            </table>`;
    }
}

function deviceRowHtml(device) {
    const more = device.addresses.length - 1;
    const lease = device.lease
        ? `<span class="chip ${device.lease.type === "reserved" ? "brass" : ""}">${device.lease.type === "reserved" ? "Reserved" : "Dynamic"}</span>`
        : `<span class="muted">None</span>`;
    return `<tr>
        <td><a class="client-name" href="${esc(deviceUrl(device.id))}">${esc(label(device))}</a><div class="client-ip">${esc(NAME_SOURCES[device.nameSource] ?? "")}</div></td>
        <td>${esc(device.addresses[0] ?? "")}${more > 0 ? ` <span class="muted">+${more}</span>` : ""}</td>
        <td class="hide-narrow">${esc(vendorText(device)) || `<span class="muted">Unknown maker</span>`}<div class="mac">${device.mac ? esc(device.mac) : "Known by address only"}</div></td>
        <td>${lease}</td>
        <td>${seenHtml(device)}</td>
    </tr>`;
}

async function showDevice(v, id) {
    const gen = ++v.gen;
    if (v.root.childElementCount === 0) v.root.innerHTML = `<a class="crumb" href="${ROOT}">Clients</a><div class="panel"><div class="empty">Loading…</div></div>`;

    let device;
    try {
        device = await api.get("/devices/" + encodeURIComponent(id));
    } catch (error) {
        if (gen !== v.gen) return;
        const panel = v.root.querySelector(".panel");
        if (error instanceof ApiError && error.code === "not-found") {
            panel.innerHTML = `<div class="empty"><strong>No such device</strong>It may have been forgotten after 90 days unseen.<br><a class="btn" href="${ROOT}">Go to clients</a></div>`;
            return;
        }
        loadFailed(v, panel, error, () => showDevice(v, id));
        return;
    }
    if (gen !== v.gen) return;

    // The groups name the device's own. Without blocking: view the page shows no blocking controls.
    if (v.groups === undefined) {
        v.groups = null;
        if (v.me.permissions.blocking?.view === true) {
            try {
                v.groups = (await api.get("/blocking/groups")).items;
            } catch (error) {
                if (!(error instanceof ApiError)) throw error;
            }
            if (gen !== v.gen) return;
        }
    }

    drawDevice(v, device);
}

/** The device's blocking group and its own pause, for a user who may view blocking. */
function blockingHtml(v, device) {
    if (!v.groups) return "";
    const change = v.me.permissions.blocking?.modify === true;
    const paused = device.pausedUntil !== null;
    const until = paused ? new Date(device.pausedUntil).toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" }) : "";

    return `
        <section class="panel panel-pad"><h2 class="section-title">Blocking</h2>
            <div class="device-blocking">
                <label for="device-group">Group</label>
                <select class="input" id="device-group" ${change ? "" : "disabled"}>${v.groups.map(g => `<option value="${Number(g.id)}" ${g.id === device.groupId ? "selected" : ""}>${esc(g.name)}</option>`).join("")}</select>
            </div>
            <p class="muted">The group decides which block lists apply to this device.</p>
            <div class="device-blocking">${paused
                ? `<span>Blocking is paused for this device until ${esc(until)}.</span>${change ? `<button class="btn" type="button" id="device-resume">Resume</button>` : ""}`
                : change
                    ? `<label for="device-pause">Pause blocking for this device</label><select class="input" id="device-pause"><option value="">Choose how long…</option><option value="15">15 minutes</option><option value="60">1 hour</option><option value="240">4 hours</option></select>`
                    : `<span class="muted">Blocking isn't paused for this device.</span>`}
            </div>
        </section>`;
}

function drawDevice(v, device) {
    const me = v.me;
    const rename = canRename(me);
    const lease = device.lease;
    const dhcp = me.permissions.dhcp ?? {};

    const facts = [
        `<span class="fact">${seenHtml(device)}</span>`,
        device.addresses.length ? `<span class="fact"><b>${esc(device.addresses[0])}</b></span>` : "",
        device.mac ? `<span class="fact mono">${esc(device.mac)}</span>` : `<span class="fact">Known by address only</span>`,
        vendorText(device) ? `<span class="fact">${esc(vendorText(device))}</span>` : "",
    ].join("");

    let leaseHtml;
    if (lease) {
        const reserved = lease.type === "reserved";
        const button = reserved
            ? dhcp.delete === true ? `<button class="btn" type="button" id="device-unreserve">Stop reserving it</button>` : ""
            : dhcp.modify === true ? `<button class="btn" type="button" id="device-reserve">Always give it this address</button>` : "";
        leaseHtml = `
            <dl class="facts-list">
                <div><dt>Address</dt><dd>${esc(lease.address)} <span class="chip ${reserved ? "brass" : ""}">${reserved ? "Reserved" : "Dynamic"}</span></dd></div>
                <div><dt>Scope</dt><dd>${dhcp.view === false ? esc(lease.scope) : `<a href="/console/dhcp/scopes?scope=${encodeURIComponent(lease.scope)}">${esc(lease.scope)}</a>`}</dd></div>
                <div><dt>Lease ends</dt><dd>${esc(new Date(lease.expiresAt).toLocaleString())}</dd></div>
            </dl>
            <div class="button-row">${button}</div>`;
    } else {
        leaseHtml = `<p class="muted">This device holds no lease from this server. Its address comes from another DHCP server or is set on the device.</p>`;
    }

    v.root.innerHTML = `
        <a class="crumb" href="${ROOT}">Clients</a>
        <div class="page-head device-head">
            <div>
                <label class="sr-only" for="device-name">Device name</label>
                <input class="name-edit" id="device-name" spellcheck="false" autocomplete="off" maxlength="100" value="${esc(device.name ?? "")}" placeholder="${esc(label({ ...device, name: null }))}" ${rename ? "" : "disabled"} aria-describedby="device-name-note">
                <p class="muted name-note" id="device-name-note">${esc(NAME_SOURCES[device.nameSource] ?? "")}${rename ? ". Type a name and press Enter to change it." : ". Renaming needs the Modify permission on Devices."}</p>
                <div class="facts-row">${facts}</div>
            </div>
            <div class="actions">${rename && device.nameSource === "console" ? `<button class="btn" type="button" id="device-auto-name">Use its own name</button>` : ""}</div>
        </div>
        <div class="split">
            <section class="panel panel-pad"><h2 class="section-title">DHCP lease</h2>${leaseHtml}</section>
            <section class="panel panel-pad"><h2 class="section-title">Addresses seen</h2>
                ${device.addresses.length ? `<ul class="plain-list">${device.addresses.map(a => `<li class="mono">${esc(a)}</li>`).join("")}</ul>` : `<p class="muted">None yet.</p>`}
                <p class="muted">Last seen ${esc(formatAgo(device.lastSeenAt))}.</p>
            </section>
            ${blockingHtml(v, device)}
        </div>`;

    const redraw = () => showDevice(v, device.id);
    const path = "/devices/" + encodeURIComponent(device.id);

    v.root.querySelector("#device-group")?.addEventListener("change", async event => {
        const groupId = Number(event.target.value);
        const before = device.groupId;
        try {
            const moved = await api.patch(path, { groupId });
            const name = v.groups.find(g => g.id === groupId)?.name ?? "the group";
            undoToast(`Moved to ${name}.`, () => api.patch(path, { groupId: before }), redraw);
            drawDevice(v, moved);
        } catch (error) {
            fail(error);
            redraw();
        }
    });
    v.root.querySelector("#device-pause")?.addEventListener("change", async event => {
        if (!event.target.value) return;
        try {
            drawDevice(v, await api.put(path + "/pause", { minutes: Number(event.target.value) }));
        } catch (error) {
            fail(error);
            redraw();
        }
    });
    v.root.querySelector("#device-resume")?.addEventListener("click", async () => {
        try {
            drawDevice(v, await api.delete(path + "/pause"));
        } catch (error) {
            fail(error);
            redraw();
        }
    });
    const input = v.root.querySelector("#device-name");

    const saveName = async name => {
        try {
            const saved = await api.patch("/devices/" + encodeURIComponent(device.id), { name });
            const before = device.nameSource === "console" ? device.name : null;
            undoToast(name === null ? "Using the device's own name." : `Renamed to ${saved.name}.`, () => api.patch("/devices/" + encodeURIComponent(device.id), { name: before }), redraw);
            drawDevice(v, saved);
        } catch (error) {
            const text = error instanceof ApiError ? error.fieldError("name") : null;
            toast(text ?? message(error), { level: "error" });
            input.value = device.name ?? "";
        }
    };

    input.addEventListener("keydown", event => {
        if (event.key === "Enter") {
            event.preventDefault();
            input.blur();
        } else if (event.key === "Escape") {
            input.value = device.name ?? "";
            input.blur();
        }
    });
    input.addEventListener("change", () => {
        const name = input.value.trim();
        if (name === (device.name ?? "")) return;
        // An emptied name goes back to the device's own.
        saveName(name === "" ? null : name);
    });

    v.root.querySelector("#device-auto-name")?.addEventListener("click", () => saveName(null));

    const reservations = lease ? "/dhcp/scopes/" + encodeURIComponent(lease.scope) + "/reservations" : "";
    v.root.querySelector("#device-reserve")?.addEventListener("click", async () => {
        try {
            const made = await api.post(reservations, { deviceId: device.id, address: null, hostname: null, comment: null });
            undoToast(`${made.address} is reserved for this device.`, () => api.delete(reservations + "/" + encodeURIComponent(made.mac)), redraw);
        } catch (error) {
            fail(error);
        }
        redraw();
    });
    v.root.querySelector("#device-unreserve")?.addEventListener("click", async () => {
        try {
            // Read first, so Undo can put the reservation back as it was.
            const kept = (await api.get(reservations)).items.find(r => r.address === lease.address);
            if (kept === undefined) throw new ApiError(404, { code: "not-found", title: "The reservation is already gone." });
            await api.delete(reservations + "/" + encodeURIComponent(kept.mac));
            undoToast(`${lease.address} is no longer reserved.`, () => api.post(reservations, kept), redraw);
        } catch (error) {
            fail(error);
        }
        redraw();
    });
}

/** The page's command palette items: each device seen, once the list has loaded. */
export function clientsCommands() {
    if (view === null || view.devices === null) return [];
    return view.devices.map(device => ({
        group: "Devices", label: label(device), hint: device.addresses[0] ?? "", kind: "Device", run: () => navigate(deviceUrl(device.id)),
    }));
}
