window.openDevHubMonaco = (function () {
    let editor = null;
    let fallbackEl = null;
    let loaderPromise = null;
    let themeDefined = false;
    let saveDotNetRef = null;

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

    function ensureObsidianTheme() {
        if (themeDefined || !window.monaco) return;
        window.monaco.editor.defineTheme('odh-obsidian', {
            base: 'vs-dark',
            inherit: true,
            rules: [],
            colors: {
                'editor.background': '#0a0f16',
                'editor.foreground': '#eef3f8',
                'editorGutter.background': '#0a0f16',
                'editorLineNumber.foreground': '#5c6e84',
                'editorLineNumber.activeForeground': '#6ee7b7',
                'editor.lineHighlightBackground': '#131b26',
                'editor.lineHighlightBorder': '#192332',
                'editor.selectionBackground': '#10b98133',
                'editor.inactiveSelectionBackground': '#10b9811a',
                'editorCursor.foreground': '#10b981',
                'editorIndentGuide.background1': '#202d3f',
                'editorIndentGuide.activeBackground1': '#2e4058',
                'editorWidget.background': '#131b26',
                'editorWidget.border': '#202d3f',
                'scrollbarSlider.background': '#202d3f88',
                'scrollbarSlider.hoverBackground': '#2e4058aa',
                'scrollbarSlider.activeBackground': '#2e4058dd'
            }
        });
        themeDefined = true;
    }

    function triggerSave() {
        if (saveDotNetRef) {
            saveDotNetRef.invokeMethodAsync('SaveFromShortcutAsync').catch(() => {});
        }
    }

    async function openFile(containerId, path, content, dotNetRef) {
        const container = document.getElementById(containerId);
        if (!container) return;

        if (dotNetRef !== undefined) {
            saveDotNetRef = dotNetRef;
        }

        const ok = await ensureMonaco();
        if (ok && window.monaco) {
            ensureObsidianTheme();
            if (!editor) {
                container.innerHTML = '';
                editor = window.monaco.editor.create(container, {
                    value: content,
                    language: detectLanguage(path),
                    theme: 'odh-obsidian',
                    automaticLayout: true,
                    minimap: { enabled: false },
                    fontSize: 13,
                    padding: { top: 10, bottom: 10 }
                });
                editor.addCommand(
                    window.monaco.KeyMod.CtrlCmd | window.monaco.KeyCode.KeyS,
                    () => triggerSave()
                );
            } else {
                const model = window.monaco.editor.createModel(content, detectLanguage(path));
                const old = editor.getModel();
                editor.setModel(model);
                if (old) old.dispose();
            }
            fallbackEl = null;
            editor.layout();
        } else {
            // Offline fallback when CDN is unreachable
            container.innerHTML = '';
            fallbackEl = document.createElement('textarea');
            fallbackEl.style.cssText = 'width:100%;height:100%;background:#0a0f16;color:#eef3f8;border:none;padding:12px;font-family:ui-monospace,SFMono-Regular,Menlo,monospace;font-size:13px;line-height:1.5;resize:none;outline:none;';
            fallbackEl.value = content;
            fallbackEl.addEventListener('keydown', (e) => {
                if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 's') {
                    e.preventDefault();
                    triggerSave();
                }
            });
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
        saveDotNetRef = null;
    }

    return { openFile, getValue, layout, dispose };
})();
