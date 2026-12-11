// The web UI's pages, in rail order. `path` is the path's first segment, `key` the letter after G that
// opens the page, and `sections` the permission sections whose view flag shows it; an empty list needs only a
// session. `render(main, { page, route, me })`, when a page has one, draws it into the main area on every change of
// URL; a page without one shows a placeholder. `commands(me)`, when present, returns the page's own command palette
// items.

import { blockingCommands, renderBlocking } from "./blocking.js";
import { clientsCommands, renderClients } from "./clients.js";
import { dhcpCommands, renderDhcp } from "./dhcp.js";
import { lookupCommands, renderLookup } from "./lookup.js";
import { overviewCommands, renderOverview } from "./overview.js";
import { queriesCommands, renderQueries } from "./queries.js";
import { renderSettings, settingsCommands } from "./settings.js";
import { renderSystem, systemCommands } from "./system.js";
import { renderUsers, usersCommands } from "./users.js";
import { renderZones, zonesCommands } from "./zones.js";

export const pages = [
    {
        id: "overview", path: "", label: "Overview", key: "o", sections: ["dashboard"],
        title: "Overview", blurb: "What the network asked for, and what was blocked.",
        render: renderOverview, commands: overviewCommands,
    },
    {
        id: "queries", path: "queries", label: "Queries", key: "q", sections: ["logs"],
        title: "Queries", blurb: "Every lookup your network made. Open a row to see why it was answered or blocked, and change that in one step.",
        render: renderQueries, commands: queriesCommands,
    },
    {
        id: "clients", path: "clients", label: "Clients", key: "c", sections: ["devices"],
        title: "Clients", blurb: "Every device that asked this server something in the last 7 days. Names come from DHCP leases until you rename them.",
        render: renderClients, commands: clientsCommands,
    },
    {
        id: "dhcp", path: "dhcp", label: "DHCP", key: "d", sections: ["dhcp"],
        title: "DHCP", blurb: "Hands out addresses on your network and registers each device's name in the home zone.",
        render: renderDhcp, commands: dhcpCommands,
    },
    {
        id: "blocking", path: "blocking", label: "Blocking", key: "b", sections: ["blocking"],
        title: "Blocking", blurb: "Block lists, the devices they apply to, and your own allowed and blocked domains. Changes take effect on the next query.",
        render: renderBlocking, commands: blockingCommands,
    },
    {
        id: "zones", path: "zones", label: "Zones", key: "z", sections: ["zones"],
        title: "Zones", blurb: "Names this server answers for itself, like your .home hosts. Everything else is resolved on the internet.",
        render: renderZones, commands: zonesCommands,
    },
    {
        id: "lookup", path: "lookup", label: "Look up", key: "l", sections: ["dnsClient", "cache"], secondary: true,
        title: "Look up", blurb: "Ask this server or any other for a record, the way a device would, and see what's cached for a name.",
        render: renderLookup, commands: lookupCommands,
    },
    {
        id: "system", path: "system", label: "System", key: "y", sections: [], secondary: true,
        title: "System", blurb: "Who has access, the server's own log, and what's running.",
        render: renderSystem, commands: systemCommands,
    },
    {
        // Everyone sees it for their own API tokens; users.js shows the rest only with administration: view.
        id: "users", path: "users", label: "Users", key: "u", sections: [], secondary: true,
        title: "Users and permissions", blurb: "Local users, groups and their members, and what each can see and change.",
        render: renderUsers, commands: usersCommands,
    },
    {
        id: "settings", path: "settings", label: "Settings", key: "s", sections: ["settings", "administration"], secondary: true,
        title: "Settings", blurb: "Each section saves on its own, so a half-finished change in one never rides along with another.",
        render: renderSettings, commands: settingsCommands,
    },
];

/** The page at a path segment, or null. */
export function pageAt(path) {
    return pages.find(p => p.path === path) ?? null;
}

/** The page's URL. */
export function pageUrl(page) {
    return "/" + page.path;
}

/**
 * Whether the user may see a page: they hold view on one of its sections. A section /me doesn't list yet belongs to
 * a page that isn't built, so its placeholder shows to everyone until the section arrives.
 */
export function canSee(page, permissions) {
    if (page.sections.length === 0) return true;
    return page.sections.some(section => !(section in permissions) || permissions[section].view === true);
}
