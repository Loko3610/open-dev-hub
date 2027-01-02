window.openDevHubChat = {
    initComposer(textareaId, sendBtnId, fileInputId, dotNetRef) {
        const ta = document.getElementById(textareaId);
        if (!ta || ta.dataset.odhBound === "1") return;
        ta.dataset.odhBound = "1";

        const resize = () => {
            const lineHeight = parseFloat(getComputedStyle(ta).lineHeight) || 20;
            const maxHeight = Math.round(lineHeight * 5);
            ta.style.height = "auto";
            const next = Math.min(ta.scrollHeight, maxHeight);
            ta.style.height = next + "px";
            ta.style.overflowY = ta.scrollHeight > maxHeight ? "auto" : "hidden";
        };

        const uploadFile = async (file) => {
            if (!file || !file.type || !file.type.startsWith("image/")) return;
            const fd = new FormData();
            fd.append("file", file, file.name || "pasted-image.png");
            try {
                const res = await fetch("/api/chat/uploads", { method: "POST", body: fd });
                if (!res.ok) return;
                const data = await res.json();
                if (dotNetRef && data.path && data.url) {
                    await dotNetRef.invokeMethodAsync("OnImageUploaded", data.path, data.url, data.name || "image.png");
                }
            } catch { /* best-effort upload */ }
        };

        ta.addEventListener("input", resize);
        ta.addEventListener("keydown", (e) => {
            if (e.key === "Enter" && !e.shiftKey && !e.isComposing && ta.dataset.enterSends === "true") {
                e.preventDefault();
                if (dotNetRef) {
                    dotNetRef.invokeMethodAsync("SubmitFromJsAsync", ta.value);
                } else {
                    const btn = document.getElementById(sendBtnId);
                    if (btn && !btn.disabled) btn.click();
                }
            }
        });

        ta.addEventListener("paste", (e) => {
            const items = e.clipboardData?.items;
            if (!items) return;
            for (const item of items) {
                if (item.kind === "file" && item.type.startsWith("image/")) {
                    const file = item.getAsFile();
                    if (file) {
                        e.preventDefault();
                        uploadFile(file);
                    }
                }
            }
        });

        const fileInput = document.getElementById(fileInputId);
        if (fileInput && fileInput.dataset.odhBound !== "1") {
            fileInput.dataset.odhBound = "1";
            fileInput.addEventListener("change", async () => {
                for (const file of Array.from(fileInput.files || [])) {
                    await uploadFile(file);
                }
                fileInput.value = "";
            });
        }

        resize();
    },

    triggerFilePicker(fileInputId) {
        document.getElementById(fileInputId)?.click();
    },

    resetHeight(textareaId) {
        const ta = document.getElementById(textareaId);
        if (!ta) return;
        ta.value = "";
        ta.style.height = "auto";
        ta.style.overflowY = "hidden";
    },

    syncHeight(textareaId) {
        const ta = document.getElementById(textareaId);
        if (!ta) return;
        const lineHeight = parseFloat(getComputedStyle(ta).lineHeight) || 20;
        const maxHeight = Math.round(lineHeight * 5);
        ta.style.height = "auto";
        const next = Math.min(ta.scrollHeight, maxHeight);
        ta.style.height = next + "px";
        ta.style.overflowY = ta.scrollHeight > maxHeight ? "auto" : "hidden";
    },

    scrollToBottom(elementId) {
        const scroll = () => {
            const el = document.getElementById(elementId);
            if (!el) return;
            el.scrollTop = el.scrollHeight;
        };
        scroll();
        requestAnimationFrame(() => {
            scroll();
            requestAnimationFrame(scroll);
        });
        const el = document.getElementById(elementId);
        if (el) {
            for (const img of el.querySelectorAll("img")) {
                if (!img.complete && img.dataset.odhScrollBound !== "1") {
                    img.dataset.odhScrollBound = "1";
                    img.addEventListener("load", scroll, { once: true });
                }
            }
        }
    },

    initSidebarResizer(sidebarId, handleId, minWidth, maxWidth, storageKey) {
        const sidebar = document.getElementById(sidebarId);
        const handle = document.getElementById(handleId);
        if (!sidebar || !handle) return;

        const min = Number(minWidth) || 248;
        const max = Number(maxWidth) || min * 2;
        const clamp = (w) => Math.min(max, Math.max(min, Math.round(w)));

        if (!sidebar.style.width && storageKey) {
            try {
                const saved = parseInt(localStorage.getItem(storageKey) || "", 10);
                if (!Number.isNaN(saved)) {
                    sidebar.style.width = clamp(saved) + "px";
                }
            } catch { /* ignore storage errors */ }
        }

        if (handle.dataset.odhBound === "1") return;
        handle.dataset.odhBound = "1";

        let dragging = false;
        let startX = 0;
        let startWidth = min;

        const persist = (width) => {
            if (!storageKey) return;
            try {
                localStorage.setItem(storageKey, String(width));
            } catch { /* ignore storage errors */ }
        };

        const endDrag = (e) => {
            if (!dragging) return;
            dragging = false;
            handle.classList.remove("dragging");
            document.body.style.cursor = "";
            document.body.style.userSelect = "";
            if (e && typeof e.pointerId === "number") {
                try { handle.releasePointerCapture(e.pointerId); } catch { }
            }
            const finalWidth = clamp(sidebar.getBoundingClientRect().width);
            sidebar.style.width = finalWidth + "px";
            persist(finalWidth);
        };

        handle.addEventListener("pointerdown", (e) => {
            if (e.button !== 0 && e.pointerType === "mouse") return;
            e.preventDefault();
            dragging = true;
            startX = e.clientX;
            startWidth = sidebar.getBoundingClientRect().width;
            handle.classList.add("dragging");
            document.body.style.cursor = "col-resize";
            document.body.style.userSelect = "none";
            try { handle.setPointerCapture(e.pointerId); } catch { }
        });

        handle.addEventListener("pointermove", (e) => {
            if (!dragging) return;
            const nextWidth = clamp(startWidth + (e.clientX - startX));
            sidebar.style.width = nextWidth + "px";
        });

        handle.addEventListener("pointerup", endDrag);
        handle.addEventListener("pointercancel", endDrag);

        handle.addEventListener("dblclick", () => {
            sidebar.style.width = min + "px";
            persist(min);
        });
    },

    initConsoleResizer(paneId, handleId, storageKey) {
        const pane = document.getElementById(paneId);
        const handle = document.getElementById(handleId);
        if (!pane || !handle) return;

        const container = pane.parentElement;
        if (!container) return;

        const clamp = (w) => {
            const total = container.getBoundingClientRect().width || 1000;
            const minW = 300;
            const maxW = Math.max(minW, Math.round(total - 320));
            return Math.min(maxW, Math.max(minW, Math.round(w)));
        };

        if (!pane.style.width && storageKey) {
            try {
                const saved = parseInt(localStorage.getItem(storageKey) || "", 10);
                if (!Number.isNaN(saved) && saved >= 300) {
                    pane.style.width = clamp(saved) + "px";
                }
            } catch { /* ignore storage errors */ }
        }

        if (handle.dataset.odhBound === "1") return;
        handle.dataset.odhBound = "1";

        let dragging = false;
        let startX = 0;
        let startWidth = 480;

        const persist = (width) => {
            if (!storageKey) return;
            try {
                localStorage.setItem(storageKey, String(width));
            } catch { /* ignore storage errors */ }
        };

        const endDrag = (e) => {
            if (!dragging) return;
            dragging = false;
            handle.classList.remove("dragging");
            document.body.style.cursor = "";
            document.body.style.userSelect = "";
            if (e && typeof e.pointerId === "number") {
                try { handle.releasePointerCapture(e.pointerId); } catch { }
            }
            const finalWidth = clamp(pane.getBoundingClientRect().width);
            pane.style.width = finalWidth + "px";
            persist(finalWidth);
        };

        handle.addEventListener("pointerdown", (e) => {
            if (e.button !== 0 && e.pointerType === "mouse") return;
            e.preventDefault();
            dragging = true;
            startX = e.clientX;
            startWidth = pane.getBoundingClientRect().width;
            handle.classList.add("dragging");
            document.body.style.cursor = "col-resize";
            document.body.style.userSelect = "none";
            try { handle.setPointerCapture(e.pointerId); } catch { }
        });

        handle.addEventListener("pointermove", (e) => {
            if (!dragging) return;
            // Dragging left widens the right-hand console pane
            const nextWidth = clamp(startWidth - (e.clientX - startX));
            pane.style.width = nextWidth + "px";
        });

        handle.addEventListener("pointerup", endDrag);
        handle.addEventListener("pointercancel", endDrag);

        handle.addEventListener("dblclick", () => {
            pane.style.width = "48%";
            try { if (storageKey) localStorage.removeItem(storageKey); } catch { }
        });
    },

    copyText(text) {
        if (!navigator.clipboard) return;
        navigator.clipboard.writeText(text || "").catch(() => { });
    }
};
