window.openDevHubTerm = (function () {
    let ws = null;
    let term = null;
    let fitAddon = null;
    let resizeObserver = null;
    let fallbackEl = null;

    function connect(elementId, sessionName) {
        disconnect();
        const container = document.getElementById(elementId);
        if (!container) return;

        container.innerHTML = '';
        const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
        const url = `${proto}//${location.host}/ws/terminal?session=${encodeURIComponent(sessionName)}`;

        if (window.Terminal) {
            term = new window.Terminal({
                cursorBlink: true,
                fontSize: 13,
                fontFamily: "ui-monospace, SFMono-Regular, Menlo, Consolas, monospace",
                theme: {
                    background: '#0a0f16',
                    foreground: '#eef3f8',
                    cursor: '#10b981',
                    selectionBackground: 'rgba(16, 185, 129, 0.28)'
                }
            });

            if (window.FitAddon && window.FitAddon.FitAddon) {
                fitAddon = new window.FitAddon.FitAddon();
                term.loadAddon(fitAddon);
            }
            if (window.WebLinksAddon && window.WebLinksAddon.WebLinksAddon) {
                term.loadAddon(new window.WebLinksAddon.WebLinksAddon());
            }

            term.open(container);
            if (fitAddon) fitAddon.fit();
            term.focus();

            resizeObserver = new ResizeObserver(() => {
                if (fitAddon) {
                    try { fitAddon.fit(); } catch {}
                }
            });
            resizeObserver.observe(container);

            ws = new WebSocket(url);
            ws.onmessage = (ev) => {
                if (term) term.write(ev.data);
            };
            ws.onclose = () => {
                if (term) term.writeln('\r\n\x1b[90m[PTY disconnected]\x1b[0m');
            };
            term.onData((data) => {
                if (ws && ws.readyState === WebSocket.OPEN) ws.send(data);
            });
        } else {
            // Offline fallback: strip ANSI escape codes so output stays readable
            fallbackEl = document.createElement('pre');
            fallbackEl.style.cssText = 'margin:0;height:100%;overflow:auto;font-family:monospace;font-size:13px;color:#eef3f8;white-space:pre-wrap;';
            container.appendChild(fallbackEl);
            ws = new WebSocket(url);
            ws.onmessage = (ev) => {
                if (!fallbackEl) return;
                fallbackEl.textContent += ev.data.replace(/\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)/g, '');
                fallbackEl.scrollTop = fallbackEl.scrollHeight;
            };
        }
    }

    function send(text) {
        if (ws && ws.readyState === WebSocket.OPEN) {
            ws.send(text);
        }
        if (term) term.focus();
    }

    function clear(elementId) {
        if (term) term.clear();
        else if (fallbackEl) fallbackEl.textContent = '';
    }

    function disconnect() {
        if (resizeObserver) { try { resizeObserver.disconnect(); } catch {} resizeObserver = null; }
        if (ws) { try { ws.close(); } catch {} ws = null; }
        if (term) { try { term.dispose(); } catch {} term = null; }
        fitAddon = null;
        fallbackEl = null;
    }

    return { connect, send, clear, disconnect };
})();
