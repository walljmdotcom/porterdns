// The sign-in page: single sign-on through Keycloak, a local account's password, and the code step for a local
// account with two-factor sign-in.

import { api, ApiError, checkRedirect } from "./api.js";
import { brandMark, esc } from "./dom.js";
import { returnPath } from "./router.js";

/** What to tell the user about a failed local sign-in. */
export function signInMessage(error) {
    if (!(error instanceof ApiError)) return "Sign-in failed. Try again.";

    switch (error.code) {
        case "invalid-credentials": {
            const left = error.problem.attemptsLeft;
            if (typeof left !== "number") return error.title;
            if (left <= 0) return `${error.title} This address is now locked out.`;
            return `${error.title} ${left} ${left === 1 ? "try" : "tries"} left before this address is locked out.`;
        }
        case "locked-out":
            return `${error.title} Try again in ${waitText(error.problem.retryAfterSeconds)}.`;
        default:
            return error.title;
    }
}

/** "3 minutes" or "40 seconds", rounded up. */
export function waitText(seconds) {
    const s = typeof seconds === "number" && seconds > 0 ? Math.ceil(seconds) : 60;
    if (s < 60) return `${s} ${s === 1 ? "second" : "seconds"}`;
    const m = Math.ceil(s / 60);
    return `${m} ${m === 1 ? "minute" : "minutes"}`;
}

/**
 * Draws the sign-in page into `root`. `returnTo` is where a successful sign-in goes; `error` is a message to show
 * first, such as a failed single sign-on.
 */
export async function renderLogin(root, { returnTo, error = null }) {
    const target = returnPath(returnTo);
    document.title = "Sign in | Porter";
    root.innerHTML = `
        <div class="door">
            <main class="door-card" aria-labelledby="door-title">
                <div class="mark">${brandMark(28)}Porter</div>
                <h1 id="door-title">Sign in</h1>
                <p>DNS for the house, at ${esc(location.hostname)}.</p>
                <p class="err door-error" id="door-error" role="alert"></p>
                <div id="methods"><p class="muted">Loading sign-in options…</p></div>
            </main>
        </div>`;

    const doorError = root.querySelector("#door-error");
    const showDoorError = message => {
        doorError.textContent = message ?? "";
    };
    showDoorError(error);

    // Already signed in, such as from another tab: go straight back.
    try {
        await api.get("/me");
        location.replace(target);
        return;
    } catch {
        // Not signed in; show the methods.
    }

    let methods;
    try {
        methods = await api.get("/auth/methods");
    } catch (e) {
        root.querySelector("#methods").innerHTML = `<button class="btn" type="button" id="retry">Try again</button>`;
        showDoorError(e instanceof ApiError ? e.title : "Sign-in options couldn't be loaded.");
        root.querySelector("#retry").addEventListener("click", () => renderLogin(root, { returnTo: target }));
        return;
    }

    const oidc = methods.oidc?.enabled === true;
    const local = methods.local === true;
    const container = root.querySelector("#methods");

    if (!oidc && !local) {
        container.innerHTML = `<p>No sign-in method is turned on for this server.</p>`;
        return;
    }

    container.innerHTML = `
        ${oidc ? `<button class="btn primary primary-signin" type="button" id="sso">Sign in with ${esc(methods.oidc.label)}</button>` : ""}
        ${oidc && local ? `<div class="or">or</div><details class="local"><summary>Use a local account</summary>${localForm()}</details>` : ""}
        ${!oidc && local ? localForm() : ""}
        ${oidc && local ? `<div class="host">For when Keycloak is down. Sign-in attempts are logged.</div>` : ""}`;

    if (oidc) {
        const button = container.querySelector("#sso");
        button.addEventListener("click", async () => {
            const start = "/auth/oidc/start?return=" + encodeURIComponent(target);
            button.disabled = true;
            showDoorError(null);
            try {
                await checkRedirect(start);
                location.assign("/api/v1" + start);
            } catch (e) {
                button.disabled = false;
                showDoorError(e instanceof ApiError ? e.title : "Single sign-on couldn't start.");
            }
        });
    }

    if (local) wireLocalForm(container.querySelector("form"), target);
}

function localForm() {
    return `
        <form id="local" novalidate>
            <div class="field" id="credentials">
                <label for="username">Username</label>
                <input class="input" id="username" name="username" autocomplete="username" autocapitalize="none" spellcheck="false" required aria-describedby="username-error">
                <p class="err" id="username-error"></p>
            </div>
            <div class="field" id="password-field">
                <label for="password">Password</label>
                <input class="input" id="password" name="password" type="password" autocomplete="current-password" required aria-describedby="password-error">
                <p class="err" id="password-error"></p>
            </div>
            <div class="field" id="totp-field" hidden>
                <label for="totp">One-time code</label>
                <input class="input" id="totp" name="totp" inputmode="numeric" autocomplete="one-time-code" placeholder="6 digits from your authenticator" aria-describedby="totp-error">
                <p class="err" id="totp-error"></p>
            </div>
            <p class="err" id="form-error" role="alert"></p>
            <div class="step-actions">
                <button class="btn primary" type="submit" id="submit">Sign in</button>
                <button class="btn quiet" type="button" id="back" hidden>Use another account</button>
            </div>
        </form>`;
}

function wireLocalForm(form, target) {
    const field = id => form.querySelector("#" + id);
    const username = field("username");
    const password = field("password");
    const totp = field("totp");
    const submit = field("submit");
    const back = field("back");
    let codeStep = false;

    const clearErrors = () => {
        for (const id of ["username-error", "password-error", "totp-error", "form-error"]) field(id).textContent = "";
        for (const input of [username, password, totp]) input.removeAttribute("aria-invalid");
    };

    const fieldError = (input, message) => {
        field(input.id + "-error").textContent = message;
        input.setAttribute("aria-invalid", "true");
    };

    const setCodeStep = on => {
        codeStep = on;
        field("credentials").hidden = on;
        field("password-field").hidden = on;
        field("totp-field").hidden = !on;
        back.hidden = !on;
        totp.value = "";
        (on ? totp : password).focus();
    };

    back.addEventListener("click", () => {
        clearErrors();
        setCodeStep(false);
    });

    form.addEventListener("submit", async event => {
        event.preventDefault();
        clearErrors();

        const missing = !username.value ? [username, "Enter a username."]
            : !password.value ? [password, "Enter a password."]
            : codeStep && !totp.value.trim() ? [totp, "Enter the code."]
            : null;
        if (missing !== null) {
            if (missing[0] !== totp) setCodeStep(false);
            fieldError(missing[0], missing[1]);
            missing[0].focus();
            return;
        }

        submit.disabled = true;
        try {
            await api.post("/auth/local", {
                username: username.value,
                password: password.value,
                totp: codeStep ? totp.value.replace(/\s+/g, "") : null,
            });
            location.replace(target);
            return;
        } catch (error) {
            submit.disabled = false;
            if (error instanceof ApiError && error.code === "totp-required") {
                setCodeStep(true);
                return;
            }

            if (error instanceof ApiError && error.code === "validation-failed" && error.errors) {
                const u = error.fieldError("username");
                const p = error.fieldError("password");
                if (u) fieldError(username, u);
                if (p) fieldError(password, p);
                if (u || p) {
                    setCodeStep(false);
                    return;
                }
            }

            field("form-error").textContent = signInMessage(error);
            const retry = codeStep ? totp : password;
            retry.select();
            retry.focus();
        }
    });
}
