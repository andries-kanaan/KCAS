// Only the authorised parent receives a private port. No case data goes in the URL.
window.addEventListener("message", function connect(event) {
    if (parent === window || event.source !== parent || event.origin !== new URL(location.href).origin ||
        event.data !== "kcas-retirement" || event.ports.length !== 1) return;
    window.removeEventListener("message", connect);
    const port = event.ports[0];
    const ui = window.RTO_UI, state = ui.S;
    const nav = document.getElementById("nav");
    const picker = document.getElementById("compactNav");
    function refreshPicker() {
        picker.replaceChildren(...Array.from(nav.querySelectorAll("a[data-page]"),
            a => new Option(a.textContent, a.dataset.page, false, a.classList.contains("on"))));
    }
    picker.addEventListener("change", () => nav.querySelectorAll("a[data-page]")[picker.selectedIndex].click());
    new MutationObserver(refreshPicker).observe(nav, {childList:true});
    refreshPicker();
    let loaded = false;
    port.onmessage = ({data}) => {
        try {
            if (!loaded) {
                state.today = new Date(data.asOf + "T12:00:00");
                if (data.case) {
                    state.c = ui.normalizeCase(data.case);
                    state.page = data.calculated ? "rec" : "client";
                } else {
                    const seed = data.seed;
                    Object.assign(state.c.client, seed.client);
                    Object.assign(state.c.spouse, seed.spouse);
                    state.c.existingLA.value = seed.annuity;
                    if (seed.drawdown != null) state.c.existingLA.drawdown = seed.drawdown;
                    if (seed.retirementAge > 0 && seed.retirementAge < 110 && seed.client.birthDate) {
                        const target = new Date(seed.client.birthDate + "T00:00:00Z");
                        target.setUTCFullYear(target.getUTCFullYear() + seed.retirementAge);
                        const date = target.toISOString().slice(0,10);
                        if (date > data.asOf) state.c.client.retireDate = date;
                    }
                    state.c.voluntary.wrapper.value = seed.voluntary;
                    state.c.voluntary.wrapper.base = seed.wrapperBase;
                    state.c.meta.sources = seed.sources;
                    state.c.voluntary.reserve.value = seed.cash;
                    if (seed.funds.length) state.c.funds = seed.funds;
                }
                document.querySelector('[data-lang="' + (data.lang === "af" ? "af" : "en") + '"]').click();
                ui.recomputeNow();
                loaded = true;
                let dirty = false;
                const changed = () => {
                    if (!dirty) port.postMessage({changed:true});
                    dirty = true;
                };
                document.addEventListener("input", e => { if (e.target !== picker) changed(); });
                document.addEventListener("change", e => { if (e.target !== picker) changed(); });
                document.addEventListener("click", e => {
                    if (e.target.closest("[data-lang],[data-act=addFund],[data-act=delFund],[data-act=resetDefaults],[data-act=growthInfl]")) changed();
                });
                port.addEventListener("message", e => { if (e.data === "saved") dirty = false; });
                port.postMessage({ready:true});
                return;
            }
            if (data !== "snapshot") return;
            clearTimeout(state.timer);
            document.getElementById("busy").style.display = "none";
            ui.recomputeNow();
            const best = state.res?.all.C;
            const result = best ? {strategy:best.strategy, presAmount:best.presAmount, cashTaken:best.cashTaken,
                sustainable:best.sustainable, value:best.end.value, years:best.years} : null;
            port.postMessage({json:JSON.stringify({case:state.c, lang:state.lang, result})});
        } catch (error) {
            console.error("Retirement calculation failed", error.name);
            port.postMessage({error:true});
        }
    };
});
