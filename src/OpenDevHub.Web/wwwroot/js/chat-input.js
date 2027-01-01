window.openDevHubChat = {
    initComposer(textareaId, sendBtnId) {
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

        ta.addEventListener("input", resize);
        ta.addEventListener("keydown", (e) => {
            if (e.key === "Enter" && !e.shiftKey && !e.isComposing && ta.dataset.enterSends === "true") {
                e.preventDefault();
                const btn = document.getElementById(sendBtnId);
                if (btn && !btn.disabled) btn.click();
            }
        });

        resize();
    },

    resetHeight(textareaId) {
        const ta = document.getElementById(textareaId);
        if (!ta) return;
        ta.style.height = "auto";
        ta.style.overflowY = "hidden";
    }
};
