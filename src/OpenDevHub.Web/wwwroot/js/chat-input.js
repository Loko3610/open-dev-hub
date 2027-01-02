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
    }
};
