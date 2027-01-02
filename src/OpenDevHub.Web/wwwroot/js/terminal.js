window.openDevHubTerm = (function () {
    const instances = new Map();
    const encoder = new TextEncoder();
    const decoder = new TextDecoder();
    let lastActiveId = null;
    let activeCtxMenu = null;

    function isVisible(el) {
        return !!el && el.offsetWidth > 0 && el.offsetHeight > 0;
    }

    function sendResize(ws, cols, rows) {
        if (!ws || ws.readyState !== WebSocket.OPEN || !cols || !rows) return;
        ws.send(encoder.encode(`${cols},${rows}`));
    }

    function isValidHttpUrl(str) {
        if (!str || typeof str !== 'string') return false;
        try {
            const u = new URL(str);
            return u.protocol === 'http:' || u.protocol === 'https:';
        } catch {
            return false;
        }
    }

    function openExternalUrl(url) {
        if (!isValidHttpUrl(url)) return;
        window.open(url, '_blank', 'noopener,noreferrer');
    }

    async function copyToClipboard(text) {
        if (!text) return false;
        try {
            if (navigator.clipboard && navigator.clipboard.writeText) {
                await navigator.clipboard.writeText(text);
                return true;
            }
        } catch {}
        try {
            const ta = document.createElement('textarea');
            ta.value = text;
            ta.setAttribute('readonly', '');
            ta.style.cssText = 'position:fixed;left:-9999px;top:-9999px;opacity:0;';
            document.body.appendChild(ta);
            ta.select();
            const ok = document.execCommand('copy');
            document.body.removeChild(ta);
            return ok;
        } catch {
            return false;
        }
    }

    function base64ToUtf8(b64) {
        try {
            const bin = atob(b64.trim());
            const bytes = new Uint8Array(bin.length);
            for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
            return decoder.decode(bytes);
        } catch {
            return null;
        }
    }

    function cleanTrailingPunctuation(url) {
        let out = url;
        while (out.length > 0) {
            const last = out[out.length - 1];
            if ('.,;:!?\'"`<>'.includes(last)) {
                out = out.slice(0, -1);
                continue;
            }
            if (last === ')' && (out.match(/\(/g) || []).length < (out.match(/\)/g) || []).length) {
                out = out.slice(0, -1);
                continue;
            }
            if (last === ']' && (out.match(/\[/g) || []).length < (out.match(/\]/g) || []).length) {
                out = out.slice(0, -1);
                continue;
            }
            break;
        }
        return out;
    }

    const URL_START_RE = /https?:\/\/[^\s"'`<>]+/g;
    const URL_CONT_RE = /^[A-Za-z0-9\-._~:/?#[\]@!$&'()*+,;=%]+/;

    function extractWrappedUrls(term) {
        if (!term || !term.buffer || !term.buffer.active) return [];
        const buf = term.buffer.active;
        const startY = Math.max(0, buf.viewportY - 8);
        const endY = Math.min(buf.length - 1, buf.viewportY + term.rows - 1);
        const cols = term.cols || 80;

        const lines = [];
        for (let y = startY; y <= endY; y++) {
            const line = buf.getLine(y);
            lines.push({
                y,
                text: line ? line.translateToString(true) : '',
                isWrapped: line ? !!line.isWrapped : false
            });
        }

        const results = [];
        for (let i = 0; i < lines.length; i++) {
            const text = lines[i].text;
            if (!text || text.indexOf('http') === -1) continue;

            URL_START_RE.lastIndex = 0;
            let match;
            while ((match = URL_START_RE.exec(text)) !== null) {
                let candidate = match[0];
                const matchStart = match.index;
                const matchEnd = matchStart + candidate.length;
                const rowSet = new Set([lines[i].y]);

                // Reassemble wrapped URLs (both soft-wrapped and TUI-wrapped across lines)
                if (matchEnd === text.length) {
                    let prevLen = text.length;
                    for (let j = i + 1; j < lines.length && j <= i + 12; j++) {
                        const next = lines[j];
                        if (!next.text) break;
                        const trimmedNext = next.text.trim();
                        if (!trimmedNext) break;
                        if (/^https?:\/\//i.test(trimmedNext)) break;

                        const leadingSpaces = next.text.length - next.text.trimStart().length;
                        const looksLikeWrap =
                            next.isWrapped ||
                            (prevLen >= Math.min(cols - 16, 60) &&
                             leadingSpaces <= matchStart + 2 &&
                             !/^\s*(\(|shift\+|ctrl\+|press\s|enter\s|esc\s)/i.test(trimmedNext));

                        if (!looksLikeWrap) break;

                        const contMatch = URL_CONT_RE.exec(trimmedNext);
                        if (!contMatch) break;

                        const part = contMatch[0];
                        // If the next line contains spaces after a short word, it's probably prose, not a URL continuation
                        if (part.length < trimmedNext.length && !next.isWrapped) {
                            // Only accept if it clearly continues query/path syntax
                            if (!/^[=&%/_?#-]|^[A-Za-z0-9._-]+[=&%]/.test(part)) break;
                        }

                        candidate += part;
                        rowSet.add(next.y);
                        prevLen = next.text.length;

                        if (part.length < trimmedNext.length) break;
                    }
                }

                const cleaned = cleanTrailingPunctuation(candidate);
                if (isValidHttpUrl(cleaned)) {
                    results.push({ url: cleaned, rows: rowSet });
                }
            }
        }
        return results;
    }

    function createLinkBar(entry) {
        const bar = document.createElement('div');
        bar.className = 'odh-term-linkbar';

        const badge = document.createElement('span');
        badge.className = 'odh-term-link-badge';
        badge.textContent = 'Link';

        const anchor = document.createElement('a');
        anchor.className = 'odh-term-link-url';
        anchor.target = '_blank';
        anchor.rel = 'noopener noreferrer';

        const actions = document.createElement('div');
        actions.className = 'odh-term-link-actions';

        const prevBtn = document.createElement('button');
        prevBtn.type = 'button';
        prevBtn.className = 'odh-term-link-btn';
        prevBtn.title = 'Previous detected link';
        prevBtn.textContent = '‹';
        prevBtn.style.display = 'none';

        const countLabel = document.createElement('span');
        countLabel.style.cssText = 'font-size:11px;color:#8a9bb0;display:none;white-space:nowrap;';

        const nextBtn = document.createElement('button');
        nextBtn.type = 'button';
        nextBtn.className = 'odh-term-link-btn';
        nextBtn.title = 'Next detected link';
        nextBtn.textContent = '›';
        nextBtn.style.display = 'none';

        const openBtn = document.createElement('button');
        openBtn.type = 'button';
        openBtn.className = 'odh-term-link-btn primary';
        openBtn.textContent = 'Open ↗';

        const copyBtn = document.createElement('button');
        copyBtn.type = 'button';
        copyBtn.className = 'odh-term-link-btn';
        copyBtn.textContent = 'Copy';

        const dismissBtn = document.createElement('button');
        dismissBtn.type = 'button';
        dismissBtn.className = 'odh-term-link-dismiss';
        dismissBtn.title = 'Dismiss link bar';
        dismissBtn.textContent = '×';

        prevBtn.addEventListener('click', (e) => {
            e.stopPropagation();
            if (entry.links.length > 1) {
                entry.activeLinkIndex = (entry.activeLinkIndex - 1 + entry.links.length) % entry.links.length;
                renderLinkBar(entry);
            }
        });

        nextBtn.addEventListener('click', (e) => {
            e.stopPropagation();
            if (entry.links.length > 1) {
                entry.activeLinkIndex = (entry.activeLinkIndex + 1) % entry.links.length;
                renderLinkBar(entry);
            }
        });

        openBtn.addEventListener('click', (e) => {
            e.stopPropagation();
            const current = entry.links[entry.activeLinkIndex];
            if (current) openExternalUrl(current.url);
        });

        copyBtn.addEventListener('click', async (e) => {
            e.stopPropagation();
            const current = entry.links[entry.activeLinkIndex];
            if (!current) return;
            const ok = await copyToClipboard(current.url);
            copyBtn.textContent = ok ? 'Copied!' : 'Failed';
            setTimeout(() => { copyBtn.textContent = 'Copy'; }, 1500);
        });

        dismissBtn.addEventListener('click', (e) => {
            e.stopPropagation();
            const current = entry.links[entry.activeLinkIndex];
            if (current) entry.dismissedUrls.add(current.url);
            bar.classList.remove('visible');
            if (entry.fitAddon && isVisible(entry.termHost)) {
                setTimeout(() => { try { entry.fitAddon.fit(); } catch {} }, 20);
            }
        });

        actions.appendChild(prevBtn);
        actions.appendChild(countLabel);
        actions.appendChild(nextBtn);
        actions.appendChild(openBtn);
        actions.appendChild(copyBtn);
        actions.appendChild(dismissBtn);

        bar.appendChild(badge);
        bar.appendChild(anchor);
        bar.appendChild(actions);

        entry.linkBar = { bar, badge, anchor, prevBtn, countLabel, nextBtn };
        return bar;
    }

    function renderLinkBar(entry) {
        if (!entry.linkBar) return;
        const { bar, badge, anchor, prevBtn, countLabel, nextBtn } = entry.linkBar;
        const current = entry.links[entry.activeLinkIndex];
        if (!current) {
            bar.classList.remove('visible');
            return;
        }

        const wasVisible = bar.classList.contains('visible');
        badge.textContent = current.source === 'osc' ? 'Browser Link' : 'Link Detected';
        badge.className = 'odh-term-link-badge' + (current.source === 'osc' ? ' osc' : '');
        anchor.href = current.url;
        anchor.textContent = current.url;
        anchor.title = current.url;

        const multi = entry.links.length > 1;
        prevBtn.style.display = multi ? '' : 'none';
        nextBtn.style.display = multi ? '' : 'none';
        countLabel.style.display = multi ? '' : 'none';
        if (multi) countLabel.textContent = `${entry.activeLinkIndex + 1}/${entry.links.length}`;

        bar.classList.add('visible');
        if (!wasVisible && entry.fitAddon && isVisible(entry.termHost)) {
            setTimeout(() => { try { entry.fitAddon.fit(); } catch {} }, 20);
        }
    }

    function recordLink(entry, url, source) {
        if (!isValidHttpUrl(url)) return;

        // If this URL is already in the list, update source priority (osc > scan)
        const existingIdx = entry.links.findIndex((l) => l.url === url);
        if (existingIdx !== -1) {
            if (source === 'osc') {
                entry.links[existingIdx].source = 'osc';
                entry.dismissedUrls.delete(url);
                entry.activeLinkIndex = existingIdx;
                renderLinkBar(entry);
            }
            return;
        }

        // If an existing scan link is a truncated prefix of this longer URL, upgrade it in place
        const prefixIdx = entry.links.findIndex((l) => l.source === 'scan' && url.startsWith(l.url) && url.length > l.url.length);
        if (prefixIdx !== -1) {
            entry.links[prefixIdx] = { url, source };
            if (source === 'osc') entry.dismissedUrls.delete(url);
            if (!entry.dismissedUrls.has(url)) {
                entry.activeLinkIndex = prefixIdx;
                renderLinkBar(entry);
            }
            return;
        }

        // If a scan found a shorter prefix of an already-captured full link, ignore it
        if (source === 'scan' && entry.links.some((l) => l.url.startsWith(url))) {
            return;
        }

        entry.links.push({ url, source });
        if (entry.links.length > 12) entry.links.shift();

        if (source === 'osc') entry.dismissedUrls.delete(url);
        if (!entry.dismissedUrls.has(url)) {
            entry.activeLinkIndex = entry.links.length - 1;
            renderLinkBar(entry);
        }
    }

    function scheduleBufferLinkScan(entry) {
        if (!entry.term) return;
        if (entry.scanTimer) clearTimeout(entry.scanTimer);
        entry.scanTimer = setTimeout(() => {
            entry.scanTimer = null;
            if (!entry.term) return;
            const found = extractWrappedUrls(entry.term);
            entry.lastScannedLinks = found;
            for (const item of found) {
                recordLink(entry, item.url, 'scan');
            }
        }, 220);
    }

    function closeContextMenu() {
        if (activeCtxMenu) {
            activeCtxMenu.remove();
            activeCtxMenu = null;
        }
    }

    document.addEventListener('click', closeContextMenu);
    document.addEventListener('keydown', (e) => {
        if (e.key === 'Escape') closeContextMenu();
    });

    function findLinkForClick(entry, clientY) {
        if (entry.term && entry.termHost && entry.lastScannedLinks && entry.lastScannedLinks.length > 0) {
            const rect = entry.termHost.getBoundingClientRect();
            if (rect.height > 0 && entry.term.rows > 0) {
                const relRow = Math.floor(((clientY - rect.top) / rect.height) * entry.term.rows);
                const absRow = (entry.term.buffer?.active?.viewportY || 0) + relRow;
                for (let i = entry.lastScannedLinks.length - 1; i >= 0; i--) {
                    if (entry.lastScannedLinks[i].rows.has(absRow)) {
                        return entry.lastScannedLinks[i].url;
                    }
                }
            }
        }
        const current = entry.links[entry.activeLinkIndex];
        return current ? current.url : null;
    }

    function showContextMenu(entry, ev) {
        ev.preventDefault();
        ev.stopPropagation();
        closeContextMenu();

        const menu = document.createElement('div');
        menu.className = 'odh-term-ctxmenu';

        const addItem = (label, onClick, disabled = false) => {
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'odh-term-ctxmenu-item';
            btn.textContent = label;
            btn.disabled = disabled;
            btn.addEventListener('click', (e) => {
                e.stopPropagation();
                closeContextMenu();
                onClick();
            });
            menu.appendChild(btn);
        };

        const addSep = () => {
            const sep = document.createElement('div');
            sep.className = 'odh-term-ctxmenu-sep';
            menu.appendChild(sep);
        };

        const linkUrl = findLinkForClick(entry, ev.clientY);
        if (linkUrl) {
            addItem('Open Link in New Tab ↗', () => openExternalUrl(linkUrl));
            addItem('Copy Link', () => copyToClipboard(linkUrl));
            addSep();
        }

        const selection = entry.term && entry.term.hasSelection() ? entry.term.getSelection() : '';
        addItem('Copy Selection', () => copyToClipboard(selection), !selection);

        addItem('Paste', async () => {
            try {
                if (navigator.clipboard && navigator.clipboard.readText) {
                    const text = await navigator.clipboard.readText();
                    if (text && entry.ws && entry.ws.readyState === WebSocket.OPEN) {
                        entry.ws.send(text);
                    }
                }
            } catch {}
            if (entry.term) entry.term.focus();
        });

        addSep();
        addItem('Clear Terminal', () => {
            if (entry.term) entry.term.clear();
            else if (entry.fallbackEl) entry.fallbackEl.textContent = '';
        });

        document.body.appendChild(menu);
        activeCtxMenu = menu;

        const rect = menu.getBoundingClientRect();
        const left = Math.min(ev.clientX, window.innerWidth - rect.width - 8);
        const top = Math.min(ev.clientY, window.innerHeight - rect.height - 8);
        menu.style.left = `${Math.max(8, left)}px`;
        menu.style.top = `${Math.max(8, top)}px`;
    }

    function connect(elementId, sessionName) {
        const container = document.getElementById(elementId);
        if (!container) return;

        const existing = instances.get(elementId);
        if (existing && existing.sessionName === sessionName && container.contains(existing.hostEl)) {
            if (existing.fitAddon && isVisible(existing.termHost || container)) {
                try {
                    existing.fitAddon.fit();
                    sendResize(existing.ws, existing.term.cols, existing.term.rows);
                } catch {}
            }
            return;
        }

        disconnect(elementId);
        container.innerHTML = '';
        container.style.display = 'flex';
        container.style.flexDirection = 'column';

        const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
        const entry = {
            sessionName,
            container,
            ws: null,
            term: null,
            fitAddon: null,
            resizeObserver: null,
            fallbackEl: null,
            hostEl: null,
            termHost: null,
            linkBar: null,
            links: [],
            activeLinkIndex: 0,
            dismissedUrls: new Set(),
            lastScannedLinks: [],
            scanTimer: null
        };

        const linkBarEl = createLinkBar(entry);
        const termHost = document.createElement('div');
        termHost.style.cssText = 'flex:1; min-height:0; width:100%; overflow:hidden; position:relative;';
        container.appendChild(linkBarEl);
        container.appendChild(termHost);
        entry.termHost = termHost;

        if (window.Terminal) {
            const term = new window.Terminal({
                cursorBlink: true,
                fontSize: 13,
                fontFamily: "ui-monospace, SFMono-Regular, Menlo, Consolas, monospace",
                linkHandler: {
                    activate: (ev, uri) => openExternalUrl(uri)
                },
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
                term.loadAddon(new window.WebLinksAddon.WebLinksAddon((ev, uri) => {
                    openExternalUrl(uri);
                }));
            }

            // Receive exact browser-open URLs intercepted from $BROWSER / xdg-open on the VM
            if (term.parser && term.parser.registerOscHandler) {
                term.parser.registerOscHandler(1337, (data) => {
                    if (typeof data === 'string' && data.startsWith('OdhOpenUrl=')) {
                        const decoded = base64ToUtf8(data.slice('OdhOpenUrl='.length));
                        if (decoded) recordLink(entry, decoded, 'osc');
                        return true;
                    }
                    return false;
                });
            }

            term.open(termHost);
            if (fitAddon) { try { fitAddon.fit(); } catch {} }
            term.focus();

            // Intercept right-click in capture phase so tmux mouse reporting cannot swallow it
            termHost.addEventListener('contextmenu', (ev) => showContextMenu(entry, ev), true);

            const url = `${proto}//${location.host}/ws/terminal?session=${encodeURIComponent(sessionName)}&cols=${term.cols || 120}&rows=${term.rows || 32}`;
            const ws = new WebSocket(url);
            ws.onopen = () => sendResize(ws, term.cols, term.rows);
            ws.onmessage = (ev) => {
                term.write(ev.data, () => scheduleBufferLinkScan(entry));
            };
            ws.onclose = () => { term.writeln('\r\n\x1b[90m[PTY disconnected]\x1b[0m'); };

            term.onData((data) => {
                lastActiveId = elementId;
                if (ws.readyState === WebSocket.OPEN) ws.send(data);
            });
            term.onResize(({ cols, rows }) => sendResize(ws, cols, rows));

            let fitTimer = null;
            const resizeObserver = new ResizeObserver(() => {
                if (!isVisible(termHost)) return;
                if (fitTimer) clearTimeout(fitTimer);
                fitTimer = setTimeout(() => {
                    if (fitAddon && isVisible(termHost)) { try { fitAddon.fit(); } catch {} }
                }, 40);
            });
            resizeObserver.observe(termHost);

            entry.term = term;
            entry.fitAddon = fitAddon;
            entry.resizeObserver = resizeObserver;
            entry.ws = ws;
            entry.hostEl = termHost;
        } else {
            const url = `${proto}//${location.host}/ws/terminal?session=${encodeURIComponent(sessionName)}`;
            const fallbackEl = document.createElement('pre');
            fallbackEl.style.cssText = 'margin:0;height:100%;overflow:auto;font-family:monospace;font-size:13px;color:#eef3f8;white-space:pre-wrap;';
            termHost.appendChild(fallbackEl);
            const ws = new WebSocket(url);
            ws.onmessage = (ev) => {
                const clean = ev.data.replace(/\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)/g, '');
                fallbackEl.textContent += clean;
                fallbackEl.scrollTop = fallbackEl.scrollHeight;
                URL_START_RE.lastIndex = 0;
                let m;
                while ((m = URL_START_RE.exec(clean)) !== null) {
                    recordLink(entry, cleanTrailingPunctuation(m[0]), 'scan');
                }
            };
            entry.ws = ws;
            entry.fallbackEl = fallbackEl;
            entry.hostEl = termHost;
        }

        instances.set(elementId, entry);
        lastActiveId = elementId;
    }

    function focus(elementId) {
        const entry = instances.get(elementId);
        if (!entry) return;
        lastActiveId = elementId;
        if (entry.fitAddon && isVisible(entry.termHost || entry.container)) { try { entry.fitAddon.fit(); } catch {} }
        if (entry.term) entry.term.focus();
    }

    function fitAll() {
        for (const entry of instances.values()) {
            if (entry.fitAddon && isVisible(entry.termHost || entry.container)) {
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
            closeContextMenu();
            return;
        }
        const entry = instances.get(elementId);
        if (!entry) return;
        if (entry.scanTimer) { clearTimeout(entry.scanTimer); entry.scanTimer = null; }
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
