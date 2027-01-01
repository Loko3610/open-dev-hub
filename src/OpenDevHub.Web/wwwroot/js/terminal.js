window.openDevHubTerm = (function () {
    let ws = null;
    let outputEl = null;

    function connect(elementId, sessionName) {
        disconnect();
        outputEl = document.getElementById(elementId);
        if (!outputEl) return;

        const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
        ws = new WebSocket(`${proto}//${location.host}/ws/terminal?session=${encodeURIComponent(sessionName)}`);
        ws.onmessage = (ev) => {
            if (!outputEl) return;
            outputEl.textContent += ev.data;
            outputEl.scrollTop = outputEl.scrollHeight;
        };
        ws.onclose = () => {
            if (outputEl) outputEl.textContent += '\n[PTY disconnected]\n';
        };
    }

    function send(text) {
        if (ws && ws.readyState === WebSocket.OPEN) {
            ws.send(text);
        }
    }

    function clear(elementId) {
        const el = document.getElementById(elementId);
        if (el) el.textContent = '';
    }

    function disconnect() {
        if (ws) {
            try { ws.close(); } catch {}
            ws = null;
        }
    }

    return { connect, send, clear, disconnect };
})();
