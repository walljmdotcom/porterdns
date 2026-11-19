// The signed-in user's own account: changing a local password, and setting up or turning off two-factor sign-in.
// Two-factor setup shows the secret and its otpauth:// link as text to copy or open, not as a QR code.

import { api, ApiError } from "./api.js";
import { esc, showModal } from "./dom.js";
import { signInMessage } from "./login.js";
import { toast } from "./toast.js";

/** Splits a base32 secret into groups of four, the way authenticator apps show it for typing. */
export function groupSecret(secret) {
    return (secret.match(/.{1,4}/g) ?? []).join(" ");
}

function sheet(id, title, body, footer) {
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

function setError(dialog, id, message) {
    const element = dialog.querySelector("#" + id);
    element.textContent = message ?? "";
    const input = dialog.querySelector(`[aria-describedby~="${id}"]`);
    if (input !== null) {
        if (message) input.setAttribute("aria-invalid", "true");
        else input.removeAttribute("aria-invalid");
    }
}

/** Opens the change-password sheet for a local user. */
export function openPasswordSheet() {
    const dialog = sheet(
        "password-sheet",
        "Change your password",
        `
        <p class="muted">Changing it signs out your other sessions. Your API tokens keep working.</p>
        <div class="field">
            <label for="current-password">Current password</label>
            <input class="input" id="current-password" type="password" autocomplete="current-password" aria-describedby="current-password-error">
            <p class="err" id="current-password-error"></p>
        </div>
        <div class="field">
            <label for="new-password">New password</label>
            <input class="input" id="new-password" type="password" autocomplete="new-password" aria-describedby="new-password-error">
            <p class="err" id="new-password-error"></p>
        </div>
        <div class="field">
            <label for="confirm-password">New password again</label>
            <input class="input" id="confirm-password" type="password" autocomplete="new-password" aria-describedby="confirm-password-error">
            <p class="err" id="confirm-password-error"></p>
        </div>
        <p class="err" id="password-sheet-error" role="alert"></p>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn primary" type="submit">Change password</button>`
    );

    const current = dialog.querySelector("#current-password");
    const next = dialog.querySelector("#new-password");
    const confirm = dialog.querySelector("#confirm-password");
    const submit = dialog.querySelector("button[type=submit]");

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        for (const id of ["current-password-error", "new-password-error", "confirm-password-error", "password-sheet-error"]) setError(dialog, id, null);

        if (!current.value) return focusError(dialog, current, "current-password-error", "Enter your current password.");
        if (!next.value) return focusError(dialog, next, "new-password-error", "Enter a new password.");
        if (next.value !== confirm.value) return focusError(dialog, confirm, "confirm-password-error", "The two new passwords don't match.");

        submit.disabled = true;
        try {
            await api.put("/me/password", { currentPassword: current.value, newPassword: next.value });
            dialog.close();
            toast("Password changed. Your other sessions were signed out.");
        } catch (error) {
            submit.disabled = false;
            if (error instanceof ApiError && error.code === "invalid-credentials") {
                focusError(dialog, current, "current-password-error", signInMessage(error));
            } else if (error instanceof ApiError && error.code === "validation-failed" && error.errors) {
                setError(dialog, "current-password-error", error.fieldError("currentPassword"));
                setError(dialog, "new-password-error", error.fieldError("newPassword"));
                setError(dialog, "password-sheet-error", error.fieldError("currentPassword") || error.fieldError("newPassword") ? null : error.title);
            } else {
                setError(dialog, "password-sheet-error", signInMessage(error));
            }
        }
    });

    showModal(dialog);
    current.focus();
}

function focusError(dialog, input, errorId, message) {
    setError(dialog, errorId, message);
    input.focus();
}

/**
 * Opens the two-factor sheet for a local user. `me` is the /me body; `onChange` gets the new on or off state after a
 * change.
 */
export function openTotpSheet(me, onChange) {
    if (me.totpEnabled) showTotpOn(onChange);
    else startTotpSetup(onChange, false);
}

function showTotpOn(onChange) {
    const dialog = sheet(
        "totp-sheet",
        "Two-factor sign-in",
        `
        <p>Two-factor sign-in is on. Signing in with your password also asks for a code from your authenticator app.</p>
        <p class="muted">Set it up again to move it to a new app. The current app keeps working until the new one is confirmed.</p>
        <p class="err" id="totp-sheet-error" role="alert"></p>`,
        `<button class="btn bad" type="button" id="totp-off">Turn off</button><button class="btn primary" type="button" id="totp-reset">Set up again</button>`
    );

    dialog.querySelector("#totp-reset").addEventListener("click", () => {
        dialog.close();
        startTotpSetup(onChange, true);
    });

    const off = dialog.querySelector("#totp-off");
    off.addEventListener("click", async () => {
        off.disabled = true;
        try {
            await api.delete("/me/totp");
            dialog.close();
            onChange(false);
            toast("Two-factor sign-in is off.");
        } catch (error) {
            off.disabled = false;
            setError(dialog, "totp-sheet-error", error instanceof ApiError ? error.title : "That didn't work. Try again.");
        }
    });

    showModal(dialog);
    dialog.querySelector("#totp-reset").focus();
}

async function startTotpSetup(onChange, replacing) {
    let setup;
    try {
        setup = await api.post("/me/totp");
    } catch (error) {
        toast(error instanceof ApiError ? error.title : "Two-factor setup couldn't start.", { level: "error" });
        return;
    }

    const dialog = sheet(
        "totp-sheet",
        replacing ? "Set up two-factor sign-in again" : "Set up two-factor sign-in",
        `
        <p>Add Porter to an authenticator app, then enter the code it shows. On a phone, the link opens the app directly.</p>
        <p><a class="btn" href="${esc(setup.uri)}">Open in authenticator app</a></p>
        <div class="field">
            <label for="totp-secret">Secret, to type into the app</label>
            <div class="copy-row">
                <input class="input secret" id="totp-secret" readonly value="${esc(groupSecret(setup.secret))}">
                <button class="btn" type="button" data-copy="${esc(setup.secret)}">Copy</button>
            </div>
        </div>
        <div class="field">
            <label for="totp-uri">Setup link, for apps that take one</label>
            <div class="copy-row">
                <input class="input" id="totp-uri" readonly value="${esc(setup.uri)}">
                <button class="btn" type="button" data-copy="${esc(setup.uri)}">Copy</button>
            </div>
        </div>
        <div class="field">
            <label for="totp-code">Code from the app</label>
            <input class="input" id="totp-code" inputmode="numeric" autocomplete="one-time-code" aria-describedby="totp-code-error">
            <p class="err" id="totp-code-error"></p>
        </div>
        <p class="err" id="totp-sheet-error" role="alert"></p>`,
        `<button class="btn quiet" type="button" data-close>Cancel</button><button class="btn primary" type="submit">Turn on</button>`
    );

    for (const button of dialog.querySelectorAll("[data-copy]")) {
        button.addEventListener("click", async () => {
            const input = button.previousElementSibling;
            try {
                await navigator.clipboard.writeText(button.dataset.copy);
                button.textContent = "Copied";
            } catch {
                input.select();
            }
        });
    }

    const code = dialog.querySelector("#totp-code");
    const submit = dialog.querySelector("button[type=submit]");

    dialog.querySelector("form").addEventListener("submit", async event => {
        event.preventDefault();
        setError(dialog, "totp-code-error", null);
        setError(dialog, "totp-sheet-error", null);

        const value = code.value.replace(/\s+/g, "");
        if (!value) return focusError(dialog, code, "totp-code-error", "Enter the code.");

        submit.disabled = true;
        try {
            await api.post("/me/totp/confirm", { code: value });
            dialog.close();
            onChange(true);
            toast("Two-factor sign-in is on.");
        } catch (error) {
            submit.disabled = false;
            if (error instanceof ApiError && error.fieldError("code")) {
                focusError(dialog, code, "totp-code-error", error.fieldError("code"));
                code.select();
            } else {
                setError(dialog, "totp-sheet-error", error instanceof ApiError ? error.title : "That didn't work. Try again.");
            }
        }
    });

    showModal(dialog);
    code.focus();
}
