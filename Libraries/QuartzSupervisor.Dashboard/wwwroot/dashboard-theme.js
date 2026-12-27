(() => {
    const root = document.documentElement;
    const scope = root.dataset.profile;
    const media = window.matchMedia("(prefers-color-scheme: dark)");
    const read = (key, values, fallback) => {
        try {
            const saved = localStorage.getItem(scope + "-" + key);
            return values.includes(saved) ? saved : fallback;
        } catch { return fallback; }
    };
    let theme = read("theme", ["light", "dark", "system"], root.dataset.defaultTheme);
    let density = read("density", ["standard", "compact"], root.dataset.defaultDensity);
    function apply(save = false) {
        const color = theme === "system" ? (media.matches ? "dark" : "light") : theme;
        root.dataset.theme = color;
        root.dataset.density = density;
        root.style.colorScheme = color;
        if (save) {
            try {
                localStorage.setItem(scope + "-theme", theme);
                localStorage.setItem(scope + "-density", density);
            } catch { /* Still apply the choices for this tab. */ }
        }
        return color === "dark";
    }

    apply();
    media.addEventListener("change", () => apply());
    const toggle = () => {
        theme = root.dataset.theme === "dark" ? "light" : "dark";
        return apply(true);
    };
    window.quartzSupervisorTheme = { isDark: () => root.dataset.theme === "dark", toggle };

    document.addEventListener("DOMContentLoaded", () => {
        const dialog = document.getElementById("qs-display");
        if (!dialog) return;
        const color = document.getElementById("display-theme");
        const layout = document.getElementById("display-density");
        const language = document.getElementById("display-language");
        const note = document.getElementById("language-note");
        const error = document.getElementById("display-error");
        const screen = document.getElementById("qs-fullscreen");
        const label = () => {
            screen.hidden = !document.fullscreenEnabled;
            screen.textContent = document.fullscreenElement ? screen.dataset.leave : screen.dataset.enter;
        };
        document.addEventListener("click", event => {
            if (event.target.closest(".theme-toggle")) toggle();
            if (!event.target.closest("#open-display") || document.querySelector("dialog[open]")) return;
            color.value = theme;
            layout.value = density;
            language.value = root.lang;
            note.hidden = error.hidden = true;
            label();
            dialog.showModal();
        });
        document.addEventListener("fullscreenchange", label);
        screen.addEventListener("click", async () => {
            try {
                if (document.fullscreenElement) await document.exitFullscreen();
                else await root.requestFullscreen();
                dialog.close();
            } catch { error.hidden = false; }
        });
        language.addEventListener("change", () => { note.hidden = language.value === root.lang; });
        color.addEventListener("change", () => { theme = color.value; apply(true); });
        layout.addEventListener("change", () => { density = layout.value; apply(true); });
        dialog.addEventListener("submit", event => {
            if (event.submitter?.id !== "display-apply" || language.value === root.lang) return;
            event.preventDefault();
            const pair = scope + "-lang=" + language.value;
            document.cookie = pair + "; Path=" + encodeURI(root.dataset.scope).replaceAll(";", "%3B") +
                "; Max-Age=31536000; SameSite=Lax" + (location.protocol === "https:" ? "; Secure" : "");
            if (document.cookie.split("; ").includes(pair)) location.reload();
            else error.hidden = false;
        });
    });
})();
