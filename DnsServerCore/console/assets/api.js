// The client for /api/v1. Every page calls the server through this module.

const PREFIX = "/api/v1";

/** The code an error gets when the server sent no problem details, such as a proxy's HTML error page. */
export const UNEXPECTED_RESPONSE = "unexpected-response";

/** The code an error gets when the request never reached the server. */
export const NETWORK_ERROR = "network-error";

/**
 * A failed call. `code` is the problem's stable code to branch on, `title` and `detail` are for people, `errors`
 * maps request fields to messages, and `problem` holds the whole body, with the fields some codes add
 * (`attemptsLeft`, `retryAfterSeconds`, `required`, `at`).
 */
export class ApiError extends Error {
    constructor(status, problem) {
        super(problem.title);
        this.name = "ApiError";
        this.status = status;
        this.code = problem.code;
        this.title = problem.title;
        this.detail = problem.detail ?? null;
        this.errors = problem.errors ?? null;
        this.problem = problem;
    }

    /** The first message for a request field, or null. */
    fieldError(field) {
        const messages = this.errors?.[field];
        return Array.isArray(messages) && messages.length > 0 ? messages[0] : null;
    }
}

/**
 * Turns an error response into an ApiError. A body that isn't problem details still gives an error with a code,
 * so callers never have to check for one.
 */
export function errorFromResponse(status, contentType, text) {
    if (/^application\/(problem\+)?json\b/i.test(contentType ?? "")) {
        try {
            const body = JSON.parse(text);
            if (body !== null && typeof body === "object" && typeof body.code === "string") {
                const title = typeof body.title === "string" && body.title ? body.title : fallbackTitle(status);
                return new ApiError(status, { ...body, status, title });
            }
        } catch {
            // Not JSON after all; handled below.
        }
    }

    return new ApiError(status, { status, code: UNEXPECTED_RESPONSE, title: fallbackTitle(status) });
}

function fallbackTitle(status) {
    if (status === 0) return "Porter can't be reached. Check the connection and try again.";
    if (status >= 500) return `The server answered with an error (${status}).`;
    return `The request failed (${status}).`;
}

let unauthenticatedHandler = null;
let lastRequestAt = Date.now();

/**
 * Sets what happens when a call answers 401 `unauthenticated`, meaning the session has ended. Sign-in answers such
 * as `invalid-credentials` and `totp-required` don't count; their callers handle them.
 */
export function onUnauthenticated(handler) {
    unauthenticatedHandler = handler;
}

/** When this tab last called the server, which is when the server's idle timer last restarted for it. */
export function lastActivity() {
    return lastRequestAt;
}

/** What to show for a failed call: the problem's title, or a general line for anything else. */
export function errorText(error) {
    return error instanceof ApiError ? error.title : "That didn't work. Try again.";
}

/**
 * Calls /api/v1. `path` is relative to the prefix. A `body` is sent as JSON, `plain` as text/plain, and `form` (a
 * FormData) as multipart/form-data. Resolves with the parsed JSON, the text of a non-JSON answer, or null for 204;
 * rejects with an ApiError.
 */
export async function request(method, path, { body, plain, form, signal } = {}) {
    const headers = { Accept: "application/json" };
    const init = { method, headers, credentials: "same-origin", signal };
    if (body !== undefined) {
        headers["Content-Type"] = "application/json";
        init.body = JSON.stringify(body);
    } else if (plain !== undefined) {
        headers["Content-Type"] = "text/plain; charset=utf-8";
        init.body = plain;
    } else if (form !== undefined) {
        // The browser writes the multipart Content-Type with its boundary.
        init.body = form;
    }

    lastRequestAt = Date.now();

    let response;
    try {
        response = await fetch(PREFIX + path, init);
    } catch (error) {
        if (error?.name === "AbortError") throw error;
        throw new ApiError(0, { status: 0, code: NETWORK_ERROR, title: fallbackTitle(0) });
    }

    const contentType = response.headers.get("Content-Type") ?? "";
    if (response.status === 204) return null;

    const text = await response.text();
    if (!response.ok) {
        const error = errorFromResponse(response.status, contentType, text);
        if (error.code === "unauthenticated" && unauthenticatedHandler !== null) unauthenticatedHandler(error);
        throw error;
    }

    return /\bjson\b/i.test(contentType) ? JSON.parse(text) : text;
}

export const api = {
    get: (path, options) => request("GET", path, options),
    post: (path, body, options) => request("POST", path, { ...options, body }),
    put: (path, body, options) => request("PUT", path, { ...options, body }),
    patch: (path, body, options) => request("PATCH", path, { ...options, body }),
    delete: (path, options) => request("DELETE", path, options),
    putText: (path, plain, options) => request("PUT", path, { ...options, plain }),
    upload: (method, path, form, options) => request(method, path, { ...options, form }),
};

/**
 * Checks that a GET under /api/v1 answers with a redirect, without following it, so a page can send the browser
 * there knowing it won't land on an error body. Rejects with an ApiError when it doesn't redirect.
 */
export async function checkRedirect(path) {
    let response;
    try {
        response = await fetch(PREFIX + path, { credentials: "same-origin", redirect: "manual" });
    } catch {
        throw new ApiError(0, { status: 0, code: NETWORK_ERROR, title: fallbackTitle(0) });
    }

    if (response.type === "opaqueredirect") return;
    throw errorFromResponse(response.status, response.headers.get("Content-Type"), await response.text());
}

/** The URL of a path under /api/v1, for links and EventSource. */
export function apiUrl(path) {
    return PREFIX + path;
}
