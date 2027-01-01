window.openDevHubMonaco = (function () {
    let editor = null;
    let fallbackEl = null;
    let loaderPromise = null;

    function detectLanguage(path) {
        const ext = (path.split('.').pop() || '').toLowerCase();
        const map = {
            cs: 'csharp', razor: 'razor', cshtml: 'razor', json: 'json', js: 'javascript',
            ts: 'typescript', sh: 'shell', bash: 'shell', yml: 'yaml', yaml: 'yaml',
            md: 'markdown', css: 'css', html: 'html', xml: 'xml', csproj: 'xml', slnx: 'xml', py: 'python'
        };
        return map[ext] || 'plaintext';
    }

    function ensureMonaco() {
        if (window.monaco) return Promise.resolve(true);
        if (loaderPromise) return loaderPromise;

        loaderPromise = new Promise((resolve) => {
            const script = document.createElement('script');
            script.src = 'https://cdn.jsdelivr.net/npm/monaco-editor@0.52.2/min/vs/loader.js';
            script.onload = () => {
                window.require.config({ paths: { vs: 'https://cdn.jsdelivr.net/npm/monaco-editor@0.52.2/min/vs' } });
                window.require(['vs/editor/editor.main'], () => resolve(true), () => resolve(false));
            };
            script.onerror = () => resolve(false);
            document.head.appendChild(script);
        });
        return loaderPromise;
    }

    async function openFile(containerId, path, content) {
        const container = document.getElementById(containerId);
        if (!container) return;

        const ok = await ensureMonaco();
        if (ok && window.monaco) {
            if (!editor) {
                container.innerHTML = '';
                editor = window.monaco.editor.create(container, {
                    value: content,
                    language: detectLanguage(path),
                    theme: 'vs-dark',
                    automaticLayout: true,
                    minimap: { enabled: false },
                    fontSize: 13
                });
            } else {
                const model = window.monaco.editor.createModel(content, detectLanguage(path));
                const old = editor.getModel();
                editor.setModel(model);
                if (old) old.dispose();
            }
            fallbackEl = null;
        } else {
            // Offline fallback when CDN is unreachable
            container.innerHTML = '';
            fallbackEl = document.createElement('textarea');
            fallbackEl.style.cssText = 'width:100%;height:100%;background:#0b0d12;color:#e6e9f2;border:none;padding:12px;font-family:monospace;font-size:13px;resize:none;outline:none;';
            fallbackEl.value = content;
            container.appendChild(fallbackEl);
        }
    }

    function getValue() {
        if (editor) return editor.getValue();
        if (fallbackEl) return fallbackEl.value;
        return '';
    }

    function layout() {
        if (editor) {
            try { editor.layout(); } catch {}
        }
    }

    function dispose() {
        if (editor) { editor.dispose(); editor = null; }
        fallbackEl = null;
    }

    return { openFile, getValue, layout, dispose };
})();
