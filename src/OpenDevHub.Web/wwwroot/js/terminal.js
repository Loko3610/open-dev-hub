window.openDevHubTerm = (function () {
    const instances = new Map();
    const encoder = new TextEncoder();
    let lastActiveId = null;

    function isVisible(el) {
        return !!el && el.offsetWidth > 0 && el.offsetHeight > 0;
    }

    function sendResize(ws, cols, rows) {
        if (!ws || ws.readyState !== WebSocket.OPEN || !cols || !rows) return;
        ws.send(encoder.encode(`${cols},${rows}`));
    }

    function connect(elementId, sessionName) {
        const container = document.getElementById(elementId);
        if (!container) return;

        const existing = instances.get(elementId);
        if (existing && existing.sessionName === sessionName && container.contains(existing.hostEl)) {
            if (existing.fitAddon && isVisible(container)) {
                try {
                    existing.fitAddon.fit();
                    sendResize(existing.ws, existing.term.cols, existing.term.rows);
                } catch {}
            }
            return;
        }

        disconnect(elementId);
        container.innerHTML = '';

        const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
        const entry = { sessionName, container, ws: null, term: null, fitAddon: null, resizeObserver: null, fallbackEl: null, hostEl: null };

        if (window.Terminal) {
            const term = new window.Terminal({
                cursorBlink: true,
                fontSize: 13,
                fontFamily: "ui-monospace, SFMono-Regular, Menlo, Consolas, monospace",
                theme: {
                    background: '#080c12',
                    foreground: '#eef3f8',
                    cursor: '#10b981',
                    selectionBackground: 'rgba(16, 185, 129, 0.28)'
                }
            });

            let fitAddon = null;
            if (window.FitAddon && window.FitAddon.FitAddon) {
                fitAddon = new window.FitAddon.FitAddon();
                term.loadAddon(fitAddon);
            }
            if (window.WebLinksAddon && window.WebLinksAddon.WebLinksAddon) {
                term.loadAddon(new window.WebLinksAddon.WebLinksAddon());
            }

            term.open(container);
            if (fitAddon) { try { fitAddon.fit(); } catch {} }
            term.focus();

            const url = `${proto}//${location.host}/ws/terminal?session=${encodeURIComponent(sessionName)}&cols=${term.cols || 120}&rows=${term.rows || 32}`;
            const ws = new WebSocket(url);
            ws.onopen = () => sendResize(ws, term.cols, term.rows);
            ws.onmessage = (ev) => { term.write(ev.data); };
            ws.onclose = () => { term.writeln('\r\n\x1b[90m[PTY disconnected]\x1b[0m'); };

            term.onData((data) => {
                lastActiveId = elementId;
                if (ws.readyState === WebSocket.OPEN) ws.send(data);
            });
            term.onResize(({ cols, rows }) => sendResize(ws, cols, rows));

            let fitTimer = null;
            const resizeObserver = new ResizeObserver(() => {
                if (!isVisible(container)) return;
                if (fitTimer) clearTimeout(fitTimer);
                fitTimer = setTimeout(() => {
                    if (fitAddon && isVisible(container)) { try { fitAddon.fit(); } catch {} }
                }, 40);
            });
            resizeObserver.observe(container);

            entry.term = term;
            entry.fitAddon = fitAddon;
            entry.resizeObserver = resizeObserver;
            entry.ws = ws;
            entry.hostEl = container.firstElementChild;
        } else {
            const url = `${proto}//${location.host}/ws/terminal?session=${encodeURIComponent(sessionName)}`;
            const fallbackEl = document.createElement('pre');
            fallbackEl.style.cssText = 'margin:0;height:100%;overflow:auto;font-family:monospace;font-size:13px;color:#eef3f8;white-space:pre-wrap;';
            container.appendChild(fallbackEl);
            const ws = new WebSocket(url);
            ws.onmessage = (ev) => {
                fallbackEl.textContent += ev.data.replace(/\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)/g, '');
                fallbackEl.scrollTop = fallbackEl.scrollHeight;
            };
            entry.ws = ws;
            entry.fallbackEl = fallbackEl;
            entry.hostEl = fallbackEl;
        }

        instances.set(elementId, entry);
        lastActiveId = elementId;
    }

    function focus(elementId) {
        const entry = instances.get(elementId);
        if (!entry) return;
        lastActiveId = elementId;
        if (entry.fitAddon && isVisible(entry.container)) { try { entry.fitAddon.fit(); } catch {} }
        if (entry.term) entry.term.focus();
    }

    function fitAll() {
        for (const entry of instances.values()) {
            if (entry.fitAddon && isVisible(entry.container)) {
                try {
                    entry.fitAddon.fit();
                    sendResize(entry.ws, entry.term.cols, entry.term.rows);
                } catch {}
            }
        }
    }

    function send(text, elementId) {
        const targetId = elementId || lastActiveId;
        const entry = targetId ? instances.get(targetId) : null;
        if (!entry) return;
        if (entry.ws && entry.ws.readyState === WebSocket.OPEN) entry.ws.send(text);
        if (entry.term) entry.term.focus();
    }

    function clear(elementId) {
        const targetId = elementId || lastActiveId;
        const entry = targetId ? instances.get(targetId) : null;
        if (!entry) return;
        if (entry.term) entry.term.clear();
        else if (entry.fallbackEl) entry.fallbackEl.textContent = '';
    }

    function disconnect(elementId) {
        if (!elementId) {
            for (const id of Array.from(instances.keys())) disconnect(id);
            lastActiveId = null;
            return;
        }
        const entry = instances.get(elementId);
        if (!entry) return;
        if (entry.resizeObserver) { try { entry.resizeObserver.disconnect(); } catch {} }
        if (entry.ws) { try { entry.ws.close(); } catch {} }
        if (entry.term) { try { entry.term.dispose(); } catch {} }
        instances.delete(elementId);
        if (lastActiveId === elementId) {
            const next = instances.keys().next();
            lastActiveId = next.done ? null : next.value;
        }
    }

    return { connect, focus, fitAll, send, clear, disconnect };
})();
