// An offline file contains one encrypted plan, never KCAS credentials or a server URL.
(() => {
    const utf8 = new TextEncoder(), decode = bytes => new TextDecoder().decode(bytes);
    const bytes = text => Uint8Array.from(atob(text), c => c.charCodeAt(0));
    const byId = id => document.getElementById(id);
    const saved = byId("lockedPlan");
    const offline = !!saved;
    const marker = "__PLAN_CIPHERTEXT__";
    // Capture the static, empty file before the optimiser boots or any inputs are filled.
    const template = offline
        ? "<!doctype html>\n" + document.documentElement.outerHTML.replace(saved.textContent, marker)
        : decode(bytes(byId("clientTemplate").textContent));
    let keyMaterial;
    const encode = array => {
        let text = "";
        for (let i = 0; i < array.length; i += 16384)
            text += String.fromCharCode(...array.subarray(i, i + 16384));
        return btoa(text);
    };
    const passwordKey = value => crypto.subtle.importKey("raw", utf8.encode(value), "PBKDF2", false, ["deriveKey"]);
    const fileKey = (material, salt) => crypto.subtle.deriveKey(
        {name:"PBKDF2", hash:"SHA-256", iterations:600000, salt}, material,
        {name:"AES-GCM", length:256}, false, ["encrypt", "decrypt"]);

    function current() {
        const ui = window.RTO_UI;
        clearTimeout(ui.S.timer);
        byId("busy").style.display = "none";
        ui.recomputeNow();
        return ui.S;
    }

    async function download(material) {
        const state = current();
        const plan = structuredClone(state.c);
        // Selected accounts and the original valuation sources are adviser records.
        delete plan.meta;
        plan.funds.forEach((f, i) => {
            if (!offline && f.kcasLabel) f.label = f.kcasLabel;
            delete f.kcasLabel;
        });
        const data = utf8.encode(JSON.stringify({plan, lang:state.lang, asOf:[state.today.getFullYear(),state.today.getMonth(),state.today.getDate()]}));
        const salt = crypto.getRandomValues(new Uint8Array(16));
        const iv = crypto.getRandomValues(new Uint8Array(12));
        const cipher = await crypto.subtle.encrypt({name:"AES-GCM", iv}, await fileKey(material, salt), data);
        const payload = new Uint8Array(28 + cipher.byteLength);
        payload.set(salt);
        payload.set(iv, 16);
        payload.set(new Uint8Array(cipher), 28);
        const file = new Blob([template.replace(marker, encode(payload))], {type:"text/html;charset=utf-8"});
        const link = document.createElement("a");
        link.href = URL.createObjectURL(file);
        link.download = state.lang === "af" ? "Aftreeplan.html" : "Retirement plan.html";
        document.body.append(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(link.href), 60000);
    }

    const dialog = byId("planDialog"), form = byId("planForm"), pass = byId("planPass");
    const message = byId("planError"), submit = byId("planSubmit"), button = byId("clientFile");
    function localise() {
        const af = window.RTO_UI.S.lang === "af";
        button.textContent = offline ? (af ? "Stoor afskrif" : "Save copy") : (af ? "Stoor vir kliënt" : "Save for client");
        if (!offline) {
            byId("planHeading").textContent = button.textContent;
            byId("planHint").textContent = af ? "Minstens 12 karakters. Deel die wagwoord afsonderlik." : "At least 12 characters. Share the passphrase separately.";
            byId("passCaption").textContent = af ? "Wagwoord" : "Passphrase";
            byId("confirmCaption").textContent = af ? "Herhaal wagwoord" : "Confirm passphrase";
            byId("planCancel").textContent = af ? "Kanselleer" : "Cancel";
            submit.textContent = af ? "Laai HTML af" : "Download HTML";
        }
    }

    if (offline) {
        dialog.addEventListener("cancel", e => e.preventDefault());
        dialog.showModal();
        const nav = byId("nav"), picker = byId("compactNav");
        picker.addEventListener("change", () => nav.querySelectorAll("a[data-page]")[picker.selectedIndex].click());
        new MutationObserver(() => {
            picker.replaceChildren(...Array.from(nav.querySelectorAll("a[data-page]"))
                .filter(a => !a.classList.contains("adv-only"))
                .map(a => new Option(a.textContent, a.dataset.page, false, a.classList.contains("on"))));
        }).observe(nav, {childList:true});
    } else {
        byId("planCancel").onclick = () => dialog.close();
    }
    document.addEventListener("DOMContentLoaded", localise);
    document.addEventListener("click", e => { if (e.target.closest("[data-lang]")) localise(); });
    dialog.addEventListener("close", () => {
        form.querySelectorAll("input").forEach(input => input.value = "");
        message.textContent = "";
    });

    button.onclick = async () => {
        localise();
        const af = window.RTO_UI.S.lang === "af";
        if (!offline) {
            const state = current();
            if (!state.res || !state.c.client.name.trim()) {
                alert(af ? "Voltooi die kliënt se naam en berekening." : "Complete the client's name and calculation first.");
                return;
            }
            dialog.showModal();
            return;
        }
        button.disabled = true;
        try { await download(keyMaterial); }
        catch { alert(af ? "Die afskrif kon nie gestoor word nie." : "The copy could not be saved."); }
        finally { button.disabled = false; }
    };

    form.addEventListener("keydown", e => {
        if (e.key === "Enter" && e.target.tagName === "INPUT") {
            e.preventDefault();
            submit.click();
        }
    });
    submit.onclick = async () => {
        message.textContent = "";
        if (!crypto.subtle) {
            message.textContent = "Open in a current browser. / Maak in 'n moderne blaaier oop.";
            return;
        }
        if (!offline && (pass.value.trim().length < 12 || pass.value !== byId("planConfirm").value)) {
            message.textContent = window.RTO_UI.S.lang === "af" ? "Wagwoorde moet ooreenstem en minstens 12 karakters bevat."
                : "Passphrases must match and contain at least 12 characters.";
            return;
        }
        submit.disabled = true;
        try {
            const material = await passwordKey(pass.value);
            if (offline) {
                const payload = bytes(saved.textContent);
                const key = await fileKey(material, payload.slice(0, 16));
                const decrypted = await crypto.subtle.decrypt({name:"AES-GCM", iv:payload.slice(16,28)}, key, payload.slice(28));
                const data = JSON.parse(decode(decrypted));
                const ui = window.RTO_UI;
                ui.S.today = new Date(...data.asOf);
                ui.S.c = ui.normalizeCase(data.plan);
                ui.S.page = "rec";
                document.querySelector('[data-lang="' + (data.lang === "af" ? "af" : "en") + '"]').click();
                ui.recomputeNow();
                keyMaterial = material;
                byId("clientApp").hidden = false;
            } else {
                await download(material);
            }
            dialog.close();
        } catch {
            message.textContent = offline ? "Incorrect passphrase or damaged file. / Verkeerde wagwoord of beskadigde lêer."
                : "Could not save plan. / Kon nie die plan stoor nie.";
        } finally {
            submit.disabled = false;
        }
    };
})();
