// Applies the saved theme before first paint, so a dark console never flashes light. A classic script, since a
// module runs only after parsing.
(() => {
    let saved = null;
    try {
        saved = localStorage.getItem("porter-theme");
    } catch {
        // Storage is off; follow the system.
    }

    if (saved === "light" || saved === "dark") document.documentElement.dataset.theme = saved;
    else if (matchMedia("(prefers-color-scheme: dark)").matches) document.documentElement.dataset.theme = "dark";
})();
