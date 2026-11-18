// Shared shell, mock data, command palette, and shortcuts for the console mockup.

const Porter = (() => {
    // ---------- Seeded mock data ----------

    let seed = 20261118;
    function rand() {
        seed = (seed * 1664525 + 1013904223) % 4294967296;
        return seed / 4294967296;
    }
    function pick(list) { return list[Math.floor(rand() * list.length)]; }
    function weighted(list) {
        const total = list.reduce((s, x) => s + x.w, 0);
        let r = rand() * total;
        for (const x of list) { r -= x.w; if (r <= 0) return x; }
        return list[list.length - 1];
    }

    const groups = [
        { id: "everyone", name: "Everyone", lists: ["hagezi", "stevenblack", "mine"] },
        { id: "iot", name: "Smart home", lists: ["hagezi", "stevenblack", "smarttv", "mine"] },
        { id: "guest", name: "Guests", lists: ["hagezi", "mine"] },
    ];

    const clients = [
        { id: "macbook", name: "Jason's MacBook Pro", ip: "192.168.1.23", mac: "3C:22:FB:91:0A:6E", vendor: "Apple", group: "everyone", w: 26 },
        { id: "desktop", name: "walljm-desktop", ip: "192.168.1.20", mac: "D8:5E:D3:4A:11:02", vendor: "ASUS", group: "everyone", w: 22 },
        { id: "tv", name: "Living room TV", ip: "192.168.1.61", mac: "8C:79:F5:0C:3D:A8", vendor: "Samsung", group: "iot", w: 18 },
        { id: "pixel", name: "Pixel 9", ip: "192.168.1.34", mac: "F0:5C:77:21:9B:4E", vendor: "Google", group: "everyone", w: 14 },
        { id: "ipad", name: "Kitchen iPad", ip: "192.168.1.41", mac: "A4:83:E7:3F:52:19", vendor: "Apple", group: "everyone", w: 9 },
        { id: "ring", name: "Front door camera", ip: "192.168.1.72", mac: "54:E0:19:7A:C4:31", vendor: "Ring", group: "iot", w: 7 },
        { id: "nest", name: "Hallway thermostat", ip: "192.168.1.74", mac: "18:B4:30:2E:8D:5F", vendor: "Google Nest", group: "iot", w: 4 },
        { id: "web", name: "web.home", ip: "192.168.1.10", mac: "52:54:00:6B:1E:93", vendor: "QEMU", group: "everyone", w: 6 },
        { id: "printer", name: "Office printer", ip: "192.168.1.80", mac: "00:1E:0B:5D:7C:20", vendor: "HP", group: "iot", w: 2 },
        { id: "guestphone", name: "Unknown device", ip: "192.168.1.153", mac: "B2:41:9E:07:6C:D4", vendor: "Randomized MAC", group: "guest", w: 2 },
    ];

    const lists = [
        { id: "hagezi", name: "HaGeZi Pro", url: "https://raw.githubusercontent.com/hagezi/dns-blocklists/main/adblock/pro.txt", format: "Adblock", entries: 312408, updated: "38 min ago", hits: 4120, enabled: true },
        { id: "stevenblack", name: "Steven Black unified hosts", url: "https://raw.githubusercontent.com/StevenBlack/hosts/master/hosts", format: "Hosts", entries: 81264, updated: "38 min ago", hits: 1877, enabled: true },
        { id: "smarttv", name: "Smart TV trackers", url: "https://raw.githubusercontent.com/Perflyst/PiHoleBlocklist/master/SmartTV.txt", format: "Domains", entries: 241, updated: "38 min ago", hits: 806, enabled: true },
        { id: "oisd", name: "OISD big", url: "https://big.oisd.nl", format: "Adblock", entries: 219877, updated: "3 days ago", hits: 0, enabled: false },
        { id: "mine", name: "My blocked domains", url: null, format: "Yours", entries: 37, updated: "Yesterday", hits: 112, enabled: true },
    ];

    const blockedDomains = [
        { d: "log-config.samsungacr.com", list: "smarttv", rule: "samsungacr.com", w: 30, clients: ["tv"] },
        { d: "samsungads.com", list: "smarttv", rule: "samsungads.com", w: 14, clients: ["tv"] },
        { d: "app-measurement.com", list: "hagezi", rule: "||app-measurement.com^", w: 22 },
        { d: "googleads.g.doubleclick.net", list: "hagezi", rule: "||doubleclick.net^", w: 18 },
        { d: "graph.instagram.com", list: "stevenblack", rule: "0.0.0.0 graph.instagram.com", w: 7, clients: ["pixel", "ipad"] },
        { d: "events.redditmedia.com", list: "hagezi", rule: "||events.redditmedia.com^", w: 6 },
        { d: "browser-intake-datadoghq.com", list: "hagezi", rule: "||browser-intake-datadoghq.com^", w: 8, clients: ["macbook", "desktop"] },
        { d: "metrics.icloud.com", list: "mine", rule: "metrics.icloud.com", w: 9, clients: ["macbook", "ipad"] },
        { d: "sb.scorecardresearch.com", list: "stevenblack", rule: "0.0.0.0 sb.scorecardresearch.com", w: 5 },
        { d: "fw.ring.com", list: "smarttv", rule: "fw.ring.com", w: 4, clients: ["ring"] },
        { d: "telemetry.nest.com", list: "hagezi", rule: "||telemetry.nest.com^", w: 3, clients: ["nest"] },
    ];

    const okDomains = [
        { d: "github.com", w: 14, clients: ["macbook", "desktop"] },
        { d: "api.nuget.org", w: 8, clients: ["desktop", "web"] },
        { d: "www.icloud.com", w: 9, clients: ["macbook", "ipad"] },
        { d: "i.ytimg.com", w: 12 },
        { d: "nflxvideo.net", w: 11, clients: ["tv"] },
        { d: "time.apple.com", w: 6 },
        { d: "connectivitycheck.gstatic.com", w: 10, clients: ["pixel"] },
        { d: "registry-1.docker.io", w: 5, clients: ["web"] },
        { d: "api.cloudflare.com", w: 4, clients: ["web"] },
        { d: "fonts.gstatic.com", w: 6 },
        { d: "push.prod.netflix.com", w: 7, clients: ["tv"] },
        { d: "home.nest.com", w: 3, clients: ["nest"] },
    ];

    const localDomains = [
        { d: "grafana.core.home", w: 6 },
        { d: "ca.core.home", w: 4 },
        { d: "web.home", w: 7 },
        { d: "peakpenguin.home", w: 3 },
        { d: "printer.home", w: 1 },
    ];

    function clientById(id) { return clients.find(c => c.id === id); }
    function listById(id) { return lists.find(l => l.id === id); }
    function groupById(id) { return groups.find(g => g.id === id); }

    // One synthetic query.
    function makeQuery(time, forceClient) {
        const client = forceClient ? clientById(forceClient) : weighted(clients);
        const roll = rand();
        const blockBias = client.group === "iot" ? 0.38 : 0.15;
        let result, entry;
        if (roll < blockBias) {
            const pool = blockedDomains.filter(b => !b.clients || b.clients.includes(client.id));
            entry = weighted(pool.length ? pool : blockedDomains);
            result = "blocked";
        } else if (roll < blockBias + 0.07) {
            entry = weighted(localDomains);
            result = "local";
        } else {
            const pool = okDomains.filter(o => !o.clients || o.clients.includes(client.id));
            entry = weighted(pool.length ? pool : okDomains);
            result = rand() < 0.58 ? "cached" : "resolved";
        }
        const type = result === "local" ? "A" : pick(["A", "A", "A", "AAAA", "AAAA", "HTTPS"]);
        const r2 = rand();
        const rcode = result !== "resolved" ? "NoError" : r2 < 0.08 ? "NxDomain" : r2 < 0.1 ? "ServerFailure" : "NoError";
        return {
            time,
            client,
            domain: entry.d,
            type,
            result,
            rcode,
            protocol: client.id === "macbook" ? "Https" : client.id === "pixel" ? "Tls" : "Udp",
            list: entry.list ? listById(entry.list) : null,
            rule: entry.rule || null,
            ms: result === "resolved" ? Math.round(9 + rand() * 60) : result === "cached" ? 0 : 1,
            answer: result === "blocked" ? "0.0.0.0" : result === "local" ? "192.168.1." + (10 + Math.floor(rand() * 5)) : type === "AAAA" ? "2606:50c0:8000::153" : `140.82.${Math.floor(rand() * 200)}.${Math.floor(rand() * 250)}`,
        };
    }

    function recentQueries(n, opts = {}) {
        const out = [];
        let t = Date.now();
        for (let i = 0; i < n; i++) {
            t -= 400 + rand() * 4200;
            out.push(makeQuery(t, opts.client));
        }
        return out;
    }

    // 96 fifteen-minute buckets for the last 24 hours, with a daily rhythm.
    function daySeries(scale = 1) {
        const buckets = [];
        const now = new Date();
        now.setMinutes(Math.floor(now.getMinutes() / 15) * 15, 0, 0);
        for (let i = 95; i >= 0; i--) {
            const t = new Date(now.getTime() - i * 15 * 60000);
            const h = t.getHours() + t.getMinutes() / 60;
            const day = Math.max(0, Math.sin((h - 6.5) / 24 * Math.PI * 2 - Math.PI / 2 + Math.PI)) ;
            const evening = Math.exp(-Math.pow(h - 20.5, 2) / 4);
            const base = 110 + 420 * (0.25 + 0.75 * (0.6 * day + 0.9 * evening)) * (0.85 + rand() * 0.3);
            const total = base * scale;
            const blocked = total * (0.13 + rand() * 0.06 + (h > 1 && h < 5 ? 0.12 : 0));
            const local = total * (0.05 + rand() * 0.03);
            const rest = total - blocked - local;
            const cached = rest * (0.55 + rand() * 0.1);
            buckets.push({ t, local: Math.round(local), cached: Math.round(cached), resolved: Math.round(rest - cached), blocked: Math.round(blocked) });
        }
        return buckets;
    }

    // ---------- Formatting ----------

    const nf = new Intl.NumberFormat("en-US");
    function fmt(n) { return nf.format(n); }
    function pct(a, b) { return b ? (a / b * 100).toFixed(1) + "%" : "0%"; }
    function clock(t) { return new Date(t).toLocaleTimeString("en-US", { hour: "numeric", minute: "2-digit", second: "2-digit" }); }
    function hourLabel(t) { return new Date(t).toLocaleTimeString("en-US", { hour: "numeric" }).replace(" ", "").toLowerCase(); }
    function ago(t) {
        const s = Math.round((Date.now() - t) / 1000);
        if (s < 60) return s + "s ago";
        if (s < 3600) return Math.round(s / 60) + "m ago";
        return Math.round(s / 3600) + "h ago";
    }
    function esc(s) { return String(s).replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c])); }

    // Bold the registrable part of a domain so the eye lands on who it belongs to.
    function domainHtml(d) {
        const parts = d.split(".");
        const keep = parts.slice(-2).join(".");
        const sub = parts.slice(0, -2).join(".");
        return `<span class="domain">${sub ? `<span class="sub">${esc(sub)}.</span>` : ""}${esc(keep)}</span>`;
    }

    const resultMeta = {
        blocked: { label: "Blocked", color: "var(--s-blocked)" },
        resolved: { label: "Resolved", color: "var(--s-resolved)" },
        cached: { label: "Cached", color: "var(--s-cached)" },
        local: { label: "Local", color: "var(--s-local)" },
    };

    // ---------- Icons ----------

    const icon = {
        overview: '<path d="M5 21V8a7 7 0 0 1 14 0v13"/><path d="M3 21h18"/><path d="M14.5 14.5h.01"/>',
        queries: '<path d="M4 6h16M4 12h16M4 18h10"/>',
        clients: '<rect x="3" y="4" width="13" height="10" rx="1.5"/><path d="M7 18h5"/><rect x="18" y="8" width="4" height="11" rx="1"/>',
        blocking: '<path d="M12 3 4.5 6v5.5c0 4.6 3.1 8 7.5 9.5 4.4-1.5 7.5-4.9 7.5-9.5V6L12 3Z"/><path d="m9 12 2 2 4-4"/>',
        dhcp: '<rect x="3" y="14" width="18" height="6" rx="1.5"/><path d="M7 17h.01M11 17h.01"/><path d="M12 14V9"/><path d="M8.5 6.5a5 5 0 0 1 7 0M6 4a8.5 8.5 0 0 1 12 0"/>',
        zones: '<circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c2.6 2.6 3.8 5.6 3.8 9s-1.2 6.4-3.8 9c-2.6-2.6-3.8-5.6-3.8-9S9.4 5.6 12 3Z"/>',
        settings: '<path d="M4 7h10M18 7h2M4 17h4M12 17h8"/><circle cx="16" cy="7" r="2"/><circle cx="10" cy="17" r="2"/>',
        lookup: '<circle cx="10" cy="10" r="6"/><path d="m20 20-5.5-5.5"/><path d="M7.5 10h5M10 7.5v5"/>',
        system: '<rect x="4" y="4" width="16" height="7" rx="1.5"/><rect x="4" y="13" width="16" height="7" rx="1.5"/><path d="M8 7.5h.01M8 16.5h.01"/>',
        search: '<circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/>',
        moon: '<path d="M20 14.5A8 8 0 1 1 9.5 4a6.5 6.5 0 0 0 10.5 10.5Z"/>',
        sun: '<circle cx="12" cy="12" r="4"/><path d="M12 2v2M12 20v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M2 12h2M20 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4"/>',
    };
    function svg(name, size = 18) {
        return `<svg width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${icon[name]}</svg>`;
    }

    const pages = [
        { id: "overview", label: "Overview", href: "index.html", key: "o" },
        { id: "queries", label: "Queries", href: "queries.html", key: "q" },
        { id: "clients", label: "Clients", href: "clients.html", key: "c" },
        { id: "dhcp", label: "DHCP", href: "dhcp.html", key: "d" },
        { id: "blocking", label: "Blocking", href: "blocking.html", key: "b" },
        { id: "zones", label: "Zones", href: "zones.html", key: "z" },
        { id: "lookup", label: "Look up", href: "lookup.html", key: "l", secondary: true },
        { id: "system", label: "System", href: "system.html", key: "y", secondary: true },
        { id: "settings", label: "Settings", href: "settings.html", key: "s", secondary: true },
    ];

    // ---------- Shell ----------

    function renderShell() {
        const current = document.body.dataset.page;
        const rail = document.getElementById("rail");
        rail.innerHTML = `
            <a class="brand" href="index.html" aria-label="PorterDNS overview">
                <svg width="26" height="26" viewBox="0 0 26 26" aria-hidden="true">
                    <path d="M5 24V11a8 8 0 0 1 16 0v13" fill="none" stroke="var(--brass)" stroke-width="2.4"/>
                    <path d="M9.5 24V12.5a3.5 3.5 0 0 1 7 0V24" fill="var(--brass)" opacity=".35"/>
                    <circle cx="15" cy="17.5" r="1.3" fill="var(--brass)"/>
                </svg>
                Porter
            </a>
            <nav class="nav" aria-label="Main">
                ${pages.map((p, i) => `${p.secondary && !pages[i - 1].secondary ? '<span class="nav-gap" aria-hidden="true"></span>' : ""}<a href="${p.href}" class="${p.secondary ? "secondary" : ""}" ${p.id === current ? 'aria-current="page"' : ""}>${svg(p.id)}<span>${p.label}</span><span class="key" aria-hidden="true">G ${p.key.toUpperCase()}</span></a>`).join("")}
            </nav>
            <div class="rail-foot">
                <strong>dns.core.home</strong><br>
                PorterDNS 0.1, from Technitium 15.6.2<br>
                Up 6 days, 41k queries today
            </div>`;

        const top = document.getElementById("topbar");
        top.innerHTML = `
            <button class="search-trigger" type="button" id="open-palette">
                ${svg("search", 16)}<span class="hide-narrow">Find a domain, device, zone, or setting</span><span class="show-narrow">Search</span><kbd>⌘K</kbd>
            </button>
            <div class="topbar-right">
                <div class="gate" id="gate">
                    <button class="gate-state" type="button" id="gate-state"><span class="dot"></span><span id="gate-label">Blocking on</span></button>
                    <button class="gate-pause" type="button" id="gate-pause" aria-haspopup="true" aria-expanded="false">Pause</button>
                    <div class="popover" id="gate-menu" role="menu">
                        <h4>Pause blocking for everyone</h4>
                        ${[[1, "1 minute"], [5, "5 minutes"], [15, "15 minutes"], [60, "1 hour"]].map(([m, l]) => `<button class="item" role="menuitem" data-pause="${m}">${l}<span>${m === 5 ? "P" : ""}</span></button>`).join("")}
                        <hr>
                        <button class="item" role="menuitem" data-pause="0">Until I turn it back on</button>
                    </div>
                </div>
                <button class="icon-btn" type="button" id="theme" aria-label="Switch theme"></button>
                <div class="user">
                    <button class="avatar" type="button" id="user-btn" aria-haspopup="true" aria-expanded="false" aria-label="Account">JW</button>
                    <div class="popover" id="user-menu" role="menu">
                        <div class="who"><b>Jason Wall</b><span>walljm, signed in with Keycloak</span><span>Group dns-admins, full control</span></div>
                        <hr>
                        <a class="item" role="menuitem" href="system.html#tokens">API tokens<span></span></a>
                        <a class="item" role="menuitem" href="system.html#sessions">Your sessions<span></span></a>
                        <a class="item" role="menuitem" href="https://keycloak.core.home/realms/home/account">Keycloak account<span>Password, 2FA</span></a>
                        <hr>
                        <a class="item" role="menuitem" href="login.html">Sign out<span></span></a>
                    </div>
                </div>
            </div>`;

        document.getElementById("open-palette").addEventListener("click", openPalette);
        menu(document.getElementById("user-btn"), document.getElementById("user-menu"));
        setupTheme();
        setupGate();
        renderPalette();
        setupKeys();
    }

    function setupTheme() {
        const btn = document.getElementById("theme");
        const apply = () => {
            const dark = document.documentElement.dataset.theme === "dark";
            btn.innerHTML = svg(dark ? "sun" : "moon", 18);
            document.dispatchEvent(new CustomEvent("themechange"));
        };
        btn.addEventListener("click", () => {
            const next = document.documentElement.dataset.theme === "dark" ? "light" : "dark";
            document.documentElement.dataset.theme = next;
            localStorage.setItem("porter-theme", next);
            apply();
        });
        apply();
    }

    // ---------- Blocking pause ----------

    let gateTimer;
    function setupGate() {
        const gate = document.getElementById("gate");
        const menu = document.getElementById("gate-menu");
        const pauseBtn = document.getElementById("gate-pause");

        pauseBtn.addEventListener("click", e => {
            e.stopPropagation();
            const open = !menu.classList.contains("open");
            menu.classList.toggle("open", open);
            pauseBtn.setAttribute("aria-expanded", open);
            if (open) menu.querySelector("button").focus();
        });
        document.addEventListener("click", () => { menu.classList.remove("open"); pauseBtn.setAttribute("aria-expanded", "false"); });
        menu.querySelectorAll("[data-pause]").forEach(b => b.addEventListener("click", () => pause(Number(b.dataset.pause))));
        document.getElementById("gate-state").addEventListener("click", () => {
            if (gate.dataset.state === "paused") resume();
            else pauseBtn.click();
        });
        renderGate();
    }

    function pause(minutes) {
        const until = minutes ? Date.now() + minutes * 60000 : -1;
        localStorage.setItem("porter-paused-until", until);
        renderGate();
        toast(minutes ? `Blocking paused for ${minutes === 60 ? "1 hour" : minutes + (minutes === 1 ? " minute" : " minutes")}` : "Blocking paused", "Resume", resume);
    }

    function resume() {
        localStorage.removeItem("porter-paused-until");
        renderGate();
        toast("Blocking resumed");
    }

    function renderGate() {
        const gate = document.getElementById("gate");
        if (!gate) return;
        const label = document.getElementById("gate-label");
        const pauseBtn = document.getElementById("gate-pause");
        clearInterval(gateTimer);
        const until = Number(localStorage.getItem("porter-paused-until") || 0);
        if (until === -1 || until > Date.now()) {
            gate.dataset.state = "paused";
            pauseBtn.textContent = "Resume";
            pauseBtn.onclick = e => { e.stopImmediatePropagation(); resume(); };
            const tick = () => {
                if (until === -1) { label.textContent = "Blocking paused"; return; }
                const left = Math.max(0, until - Date.now());
                if (!left) { resume(); return; }
                const m = Math.floor(left / 60000), s = Math.floor(left % 60000 / 1000);
                label.textContent = `Paused, ${m}:${String(s).padStart(2, "0")} left`;
            };
            tick();
            gateTimer = setInterval(tick, 1000);
        } else {
            if (until) localStorage.removeItem("porter-paused-until");
            gate.dataset.state = "on";
            label.textContent = "Blocking on";
            pauseBtn.textContent = "Pause";
            pauseBtn.onclick = null;
        }
    }

    // ---------- Toasts ----------

    function toast(message, actionLabel, action) {
        let host = document.querySelector(".toasts");
        if (!host) { host = document.createElement("div"); host.className = "toasts"; host.setAttribute("role", "status"); document.body.append(host); }
        const el = document.createElement("div");
        el.className = "toast";
        el.innerHTML = `<span>${esc(message)}</span>${actionLabel ? `<button type="button">${esc(actionLabel)}</button>` : ""}`;
        if (actionLabel) el.querySelector("button").addEventListener("click", () => { action(); el.remove(); });
        host.append(el);
        setTimeout(() => el.remove(), 5000);
    }

    // ---------- Menus and sheets ----------

    // Wires a button to a popover menu that closes on outside click or Escape.
    function menu(button, pop) {
        button.addEventListener("click", e => {
            e.stopPropagation();
            document.querySelectorAll(".popover.open").forEach(p => { if (p !== pop) p.classList.remove("open"); });
            const open = !pop.classList.contains("open");
            pop.classList.toggle("open", open);
            button.setAttribute("aria-expanded", open);
        });
        pop.addEventListener("click", () => { pop.classList.remove("open"); button.setAttribute("aria-expanded", "false"); });
        document.addEventListener("click", () => { pop.classList.remove("open"); button.setAttribute("aria-expanded", "false"); });
        document.addEventListener("keydown", e => { if (e.key === "Escape") pop.classList.remove("open"); });
    }

    function openSheet(id) {
        let back = document.getElementById("sheet-backdrop");
        if (!back) {
            back = document.createElement("div");
            back.id = "sheet-backdrop";
            back.className = "sheet-backdrop";
            back.addEventListener("click", closeSheets);
            document.body.append(back);
        }
        back.classList.add("open");
        const sheet = document.getElementById(id);
        sheet.classList.add("open");
        (sheet.querySelector(".sheet-body input, .sheet-body select, .sheet-body textarea") || sheet.querySelector("button"))?.focus();
    }

    function closeSheets() {
        document.querySelectorAll(".sheet.open").forEach(s => s.classList.remove("open"));
        document.getElementById("sheet-backdrop")?.classList.remove("open");
    }

    document.addEventListener("keydown", e => { if (e.key === "Escape") closeSheets(); });

    // ---------- Command palette ----------

    let paletteItems = [];
    let paletteIndex = 0;

    function renderPalette() {
        const back = document.createElement("div");
        back.className = "palette-backdrop";
        back.id = "palette";
        back.innerHTML = `
            <div class="palette" role="dialog" aria-modal="true" aria-label="Command palette">
                <input type="text" id="palette-input" placeholder="Type a domain, device, zone, or action" autocomplete="off" role="combobox" aria-expanded="true" aria-controls="palette-list">
                <ul id="palette-list" role="listbox"></ul>
                <div class="palette-foot"><span><kbd>↑</kbd> <kbd>↓</kbd> to move</span><span><kbd>↵</kbd> to open</span><span><kbd>esc</kbd> to close</span></div>
            </div>`;
        document.body.append(back);
        back.addEventListener("click", e => { if (e.target === back) closePalette(); });
        const input = back.querySelector("input");
        input.addEventListener("input", () => { paletteIndex = 0; fillPalette(input.value); });
        input.addEventListener("keydown", e => {
            if (e.key === "ArrowDown") { paletteIndex = Math.min(paletteItems.length - 1, paletteIndex + 1); markPalette(); e.preventDefault(); }
            if (e.key === "ArrowUp") { paletteIndex = Math.max(0, paletteIndex - 1); markPalette(); e.preventDefault(); }
            if (e.key === "Enter" && paletteItems[paletteIndex]) { paletteItems[paletteIndex].run(); closePalette(); }
            if (e.key === "Escape") closePalette();
        });
    }

    function paletteSource(q) {
        const items = [];
        const looksLikeDomain = /^[a-z0-9-]+(\.[a-z0-9-]+)+$/i.test(q.trim());
        if (looksLikeDomain) {
            const d = q.trim().toLowerCase();
            items.push({ group: "Domain", label: `Look up ${d}`, kind: "Look up", run: () => location.href = `lookup.html?name=${encodeURIComponent(d)}` });
            items.push({ group: "Domain", label: `Check whether ${d} is blocked`, kind: "Blocking", run: () => location.href = `blocking.html?test=${encodeURIComponent(d)}` });
            items.push({ group: "Domain", label: `Show queries for ${d}`, kind: "Queries", run: () => location.href = `queries.html?q=${encodeURIComponent(d)}` });
            items.push({ group: "Domain", label: `Allow ${d} for everyone`, kind: "Action", run: () => toast(`Allowed ${d} for everyone`, "Undo", () => toast(`Removed ${d} from allowed domains`)) });
        }
        pages.forEach(p => items.push({ group: "Go to", label: p.label, kind: `G ${p.key.toUpperCase()}`, run: () => location.href = p.href }));
        clients.forEach(c => items.push({ group: "Devices", label: c.name, hint: c.ip, kind: groupById(c.group).name, run: () => location.href = `client.html?id=${c.id}` }));
        ["home", "core.home", "1.168.192.in-addr.arpa"].forEach(z => items.push({ group: "Zones", label: z, kind: "Zone", run: () => location.href = `zones.html?zone=${encodeURIComponent(z)}` }));
        [[5, "Pause blocking for 5 minutes"], [60, "Pause blocking for 1 hour"]].forEach(([m, l]) => items.push({ group: "Actions", label: l, kind: "Action", run: () => pause(m) }));
        items.push({ group: "Actions", label: "Update all block lists now", kind: "Action", run: () => toast("Updating 4 block lists") });
        items.push({ group: "Actions", label: "Flush the cache", kind: "Action", run: () => toast("Cache flushed, 18,204 entries removed") });
        [["Forwarders", "forwarders"], ["Cache", "cache"], ["Sign-in", "signin"], ["Logging", "logging"], ["Backup and restore", "backup"]].forEach(([l, a]) => items.push({ group: "Settings", label: l, kind: "Setting", run: () => location.href = `settings.html#${a}` }));
        [["DHCP leases", "leases"], ["DHCP scope options", "scope"], ["Reserved addresses", "reservations"]].forEach(([l, a]) => items.push({ group: "DHCP", label: l, kind: "DHCP", run: () => location.href = `dhcp.html#${a}` }));

        if (looksLikeDomain) return items.filter(i => i.group === "Domain");
        if (!q.trim()) return items;
        const needle = q.toLowerCase();
        return items.filter(i => (i.label + " " + (i.hint || "")).toLowerCase().includes(needle));
    }

    function fillPalette(q) {
        paletteItems = paletteSource(q);
        const list = document.getElementById("palette-list");
        let lastGroup = "";
        list.innerHTML = paletteItems.map((it, i) => {
            const head = it.group !== lastGroup ? `<li class="group-label" role="presentation">${esc(it.group)}</li>` : "";
            lastGroup = it.group;
            return `${head}<li role="option" data-i="${i}" id="pal-${i}"><span>${esc(it.label)}</span>${it.hint ? `<span class="muted">${esc(it.hint)}</span>` : ""}<span class="kind">${esc(it.kind)}</span></li>`;
        }).join("") || `<li class="group-label" role="presentation">Nothing matches. Type a full domain to check it against your block lists.</li>`;
        list.querySelectorAll("[data-i]").forEach(li => {
            li.addEventListener("mousemove", () => { paletteIndex = Number(li.dataset.i); markPalette(); });
            li.addEventListener("click", () => { paletteItems[Number(li.dataset.i)].run(); closePalette(); });
        });
        markPalette();
    }

    function markPalette() {
        document.querySelectorAll("#palette-list [data-i]").forEach(li => li.setAttribute("aria-selected", Number(li.dataset.i) === paletteIndex));
        const sel = document.getElementById("pal-" + paletteIndex);
        if (sel) { sel.scrollIntoView({ block: "nearest" }); document.getElementById("palette-input").setAttribute("aria-activedescendant", sel.id); }
    }

    function openPalette(prefill) {
        const back = document.getElementById("palette");
        const input = document.getElementById("palette-input");
        back.classList.add("open");
        input.value = typeof prefill === "string" ? prefill : "";
        paletteIndex = 0;
        fillPalette(input.value);
        input.focus();
    }

    function closePalette() { document.getElementById("palette").classList.remove("open"); }

    // ---------- Keyboard ----------

    function setupKeys() {
        let pendingG = false;
        document.addEventListener("keydown", e => {
            const typing = /INPUT|TEXTAREA|SELECT/.test(document.activeElement.tagName);
            if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === "k") { e.preventDefault(); openPalette(); return; }
            if (typing || e.metaKey || e.ctrlKey || e.altKey) return;
            if (e.key === "/") { e.preventDefault(); openPalette(); return; }
            if (pendingG) {
                pendingG = false;
                const p = pages.find(x => x.key === e.key.toLowerCase());
                if (p) location.href = p.href;
                return;
            }
            if (e.key === "g") { pendingG = true; setTimeout(() => pendingG = false, 900); return; }
            if (e.key === "p") { pause(5); }
        });
    }

    // Restore the theme before first paint to avoid a flash.
    const savedTheme = localStorage.getItem("porter-theme");
    if (savedTheme) document.documentElement.dataset.theme = savedTheme;
    else if (matchMedia("(prefers-color-scheme: dark)").matches) document.documentElement.dataset.theme = "dark";

    document.addEventListener("DOMContentLoaded", renderShell);

    return { clients, lists, groups, blockedDomains, clientById, listById, groupById, recentQueries, makeQuery, daySeries, fmt, pct, clock, hourLabel, ago, esc, domainHtml, resultMeta, toast, pause, openPalette, svg, rand, menu, openSheet, closeSheets };
})();
