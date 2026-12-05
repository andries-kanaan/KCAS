document.addEventListener("click", event => {
    document.querySelectorAll(".workspace-action-menu[open]").forEach(menu => {
        if (!menu.contains(event.target) || event.target.closest(".workspace-action-list a, .workspace-action-list button:not([data-keep-menu-open])")) {
            menu.open = false;
        }
    });
});

window.kcasBellDismissals = (() => {
    const prefix = "kcas.bell.dismissed.v1.";
    const retention = 30 * 24 * 60 * 60 * 1000;
    const tokenPattern = /^[A-F0-9]{64}$/;

    function current(account) {
        let stored;
        try {
            stored = JSON.parse(localStorage.getItem(prefix + account) || "[]");
        } catch {
            return new Map();
        }
        if (!Array.isArray(stored)) return new Map();
        const now = Date.now();
        return new Map(stored.filter(entry => Array.isArray(entry) && tokenPattern.test(entry[0]) &&
            Number.isFinite(entry[1]) && entry[1] > now));
    }

    return {
        load: account => [...current(account).keys()],
        set(account, token, hide) {
            if (!tokenPattern.test(account) || !tokenPattern.test(token)) throw new Error("Invalid dismissal key");
            const entries = current(account);
            if (hide) entries.set(token, Date.now() + retention);
            else entries.delete(token);
            const retained = [...entries].sort((a, b) => b[1] - a[1]).slice(0, 1000);
            const key = prefix + account;
            if (retained.length) localStorage.setItem(key, JSON.stringify(retained));
            else localStorage.removeItem(key);
            return retained.map(entry => entry[0]);
        }
    };
})();

document.addEventListener("keydown", event => {
    if (event.key !== "Escape") return;
    document.querySelectorAll(".workspace-action-menu[open]").forEach(menu => {
        if (menu.contains(document.activeElement)) menu.querySelector("summary").focus();
        menu.open = false;
    });
});
