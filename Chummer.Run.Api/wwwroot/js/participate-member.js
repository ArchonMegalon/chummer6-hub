(() => {
    "use strict";
    const root = document.querySelector("[data-chummer-member]");
    const form = root?.querySelector("[data-chummer-member-form]");
    const button = root?.querySelector("[data-chummer-member-continue]");
    const status = root?.querySelector("[data-chummer-member-status]");
    const frameSlot = root?.querySelector("[data-chummer-member-frame]");
    const reload = root?.querySelector("[data-chummer-member-reload]");
    const logoutKey = "chummer-member-logout";
    let pending = null;
    let generation = 0;
    let blocked = false;
    let channel = null;

    function clearBoard() {
        generation += 1;
        pending?.abort();
        pending = null;
        if (frameSlot) {
            const frame = frameSlot.querySelector("iframe");
            if (frame) {
                frame.src = "about:blank";
                frame.removeAttribute("src");
            }
            frameSlot.replaceChildren();
            frameSlot.hidden = true;
        }
    }

    function invalidate(message) {
        blocked = true;
        clearBoard();
        if (button) button.disabled = true;
        if (status) status.textContent = message;
        if (reload) reload.hidden = false;
    }

    try {
        channel = new BroadcastChannel(logoutKey);
        channel.onmessage = event => {
            if (event.data === "logout") {
                invalidate("Chummer sign-out was requested. Reload this page before continuing.");
            }
        };
    } catch { /* Storage events also carry sign-out notifications. */ }

    window.addEventListener("storage", event => {
        if (event.key === logoutKey) {
            invalidate("Chummer sign-out was requested. Reload this page before continuing.");
        }
    });
    document.addEventListener("submit", event => {
        if (!(event.target instanceof HTMLFormElement)
            || !event.target.matches("[data-chummer-member-logout]")
            || event.target.method.toLowerCase() !== "post"
            || new URL(event.target.action).origin !== location.origin
            || new URL(event.target.action).pathname !== "/logout") return;
        invalidate("Signing out of Chummer. Reload this page before continuing.");
        try { channel?.postMessage("logout"); } catch { /* Continue local cleanup. */ }
        try { localStorage.setItem(logoutKey, String(Date.now())); } catch { /* Channel remains available. */ }
    }, true);

    window.addEventListener("pagehide", () => {
        invalidate("Reload this page before continuing with Chummer.");
        channel?.close();
        channel = null;
    });
    window.addEventListener("pageshow", event => {
        if (event.persisted) invalidate("Reload this page before continuing with Chummer.");
    });
    form?.addEventListener("submit", event => event.preventDefault());
    button?.addEventListener("click", async event => {
        if (!event.isTrusted || blocked || pending) return;
        clearBoard();
        const attempt = generation;
        const controller = new AbortController();
        pending = controller;
        button.disabled = true;
        status.textContent = "Connecting to the participation board…";
        try {
            const response = await fetch("/participate/member", {
                method: "POST",
                body: new FormData(form),
                headers: { "X-Chummer-Board": "member" },
                credentials: "same-origin",
                cache: "no-store",
                redirect: "error",
                signal: controller.signal
            });
            if (response.status !== 200 || response.redirected
                || response.headers.get("Content-Type")?.split(";")[0].trim().toLowerCase() !== "application/json") {
                throw new Error("Member sign-in unavailable");
            }
            const payload = await response.json();
            if (!payload || typeof payload.token !== "string" || payload.token.length > 8192
                || !/^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$/.test(payload.token)) {
                throw new Error("Invalid member response");
            }
            if (blocked || controller.signal.aborted || attempt !== generation) return;
            const frame = document.createElement("iframe");
            frame.className = "participate-hosted__frame";
            frame.title = "Chummer participation board";
            frame.referrerPolicy = "no-referrer";
            frame.src = "https://chummer6.productlift.dev/?sso=" + encodeURIComponent(payload.token);
            frameSlot.replaceChildren(frame);
            frameSlot.hidden = false;
            status.textContent = "Participation board opened with Chummer.";
        } catch {
            if (blocked || controller.signal.aborted || attempt !== generation) return;
            clearBoard();
            status.textContent = "We couldn’t connect with Chummer. Please try again. If you signed out, reload this page first.";
            button.textContent = "Retry with Chummer";
            reload.hidden = false;
        } finally {
            if (pending === controller) pending = null;
            if (!blocked) button.disabled = false;
        }
    });
})();
