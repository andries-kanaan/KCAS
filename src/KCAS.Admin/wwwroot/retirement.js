export function mount(frame, seed, listener) {
    const channel = new MessageChannel();
    const port = channel.port1;
    function ask(data) {
        return new Promise((resolve, reject) => {
            const timeout = setTimeout(() => reject(new Error("Optimiser did not respond.")), 45000);
            port.onmessage = ({data}) => {
                if (data.changed) {
                    listener.invokeMethodAsync("MarkDirty");
                    return;
                }
                clearTimeout(timeout);
                if (data.error) reject(new Error("Could not load this calculation."));
                else resolve(data);
            };
            port.postMessage(data);
        });
    }
    return new Promise((resolve, reject) => {
        frame.onload = async () => {
            try {
                // The frame has an opaque sandbox origin. Only transfer a port, never client data, via window messaging.
                frame.contentWindow.postMessage("kcas-retirement", "*", [channel.port2]);
                await ask(seed);
                resolve({
                    async snapshot() {
                        const reply = await ask("snapshot");
                        port.postMessage("saved");
                        return new Blob([reply.json], { type: "application/json" });
                    },
                    close() { port.close(); frame.onload = null; }
                });
            } catch (e) { port.close(); reject(e); }
        };
        frame.src = "/retirement/workspace";
    });
}

export function download(bytes) {
    const a = document.createElement("a");
    a.download = "retirement-plan.kcas-retirement";
    a.href = URL.createObjectURL(new Blob([bytes], { type: "application/octet-stream" }));
    a.click();
    setTimeout(() => URL.revokeObjectURL(a.href), 10000);
}
