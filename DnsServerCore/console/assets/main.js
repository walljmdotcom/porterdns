// Starts the console: the sign-in page at /console/login, otherwise the shell for whoever /me says is signed in.

import { api, ApiError, onUnauthenticated } from "./api.js";
import { esc } from "./dom.js";
import { renderLogin } from "./login.js";
import { LOGIN, currentLocation, loginUrl, parseRoute, startRouter } from "./router.js";
import { startShell } from "./shell.js";

// A failed single sign-on comes back to /console/ with the message in the fragment.
const SSO_ERROR = "#error=";

async function start() {
    const root = document.getElementById("app");

    if (location.hash.startsWith(SSO_ERROR)) {
        let message;
        try {
            message = decodeURIComponent(location.hash.slice(SSO_ERROR.length));
        } catch {
            message = "Single sign-on failed.";
        }
        history.replaceState(null, "", LOGIN);
        await renderLogin(root, { returnTo: null, error: message });
        return;
    }

    if (parseRoute(location.pathname)?.page === "login") {
        await renderLogin(root, { returnTo: new URLSearchParams(location.search).get("return") });
        return;
    }

    onUnauthenticated(() => location.replace(loginUrl(currentLocation())));

    let me;
    try {
        me = await api.get("/me");
    } catch (error) {
        if (error instanceof ApiError && error.code === "unauthenticated") return;
        root.innerHTML = `
            <div class="door"><main class="door-card">
                <h1>Porter can't be reached</h1>
                <p>${esc(error instanceof ApiError ? error.title : "The console couldn't start.")}</p>
                <button class="btn primary" type="button" id="retry">Try again</button>
            </main></div>`;
        root.querySelector("#retry").addEventListener("click", () => location.reload());
        return;
    }

    startRouter();
    startShell(root, me);
}

start();
