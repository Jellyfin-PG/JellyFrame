(function () {
    'use strict';

    window.JellyFrameAi = {
        _configured: false,
        checkStatus: function () {
            var url = ApiClient.getUrl('JellyFrame/api/ai/status') + '?_=' + Date.now();
            return ApiClient.ajax({ type: 'GET', url: url, dataType: 'json' }).then(function (raw) {
                var res = typeof raw === 'string' ? JSON.parse(raw) : raw;
                var cfg = !!(res && (res.configured || res.Configured));
                window.JellyFrameAi._configured = cfg;
                return cfg;
            }).catch(function () {
                window.JellyFrameAi._configured = false;
                return false;
            });
        },
        openModal: function (opts) {
            var existing = document.getElementById('jfAiOverlay');
            if (existing) existing.remove();

            var kind = (opts && opts.kind) || 'mod';
            var targetId = (opts && opts.targetId) || '';
            var targetName = (opts && opts.targetName) || '';
            var onApplied = opts && opts.onApplied;
            var currentPkg = null;
            var vdocKey = 'jf_vdoc_' + kind + '_' + (targetId || '_new');
            var knownVersion = parseInt(sessionStorage.getItem(vdocKey) || '0', 10) || 0;

            var overlay = document.createElement('div');
            overlay.id = 'jfAiOverlay';
            overlay.style.cssText = 'position:fixed;inset:0;background:rgba(0,0,0,0.75);z-index:100020;display:flex;align-items:center;justify-content:center;padding:20px;';

            var box = document.createElement('div');
            box.style.cssText = 'width:100%;max-width:820px;max-height:90vh;overflow-y:auto;background:#1b1f24;color:#e2e8f0;border:1px solid rgba(255,255,255,0.16);border-radius:14px;padding:24px;box-shadow:0 20px 60px rgba(0,0,0,0.65);font-family:inherit;';

            var titleText = targetId
                ? ('Update ' + (kind === 'theme' ? 'Theme' : 'Mod') + ' with AI: ' + (targetName || targetId))
                : ('Generate New ' + (kind === 'theme' ? 'Theme' : 'Mod') + ' with AI');

            var langRowHtml = kind === 'mod'
                ? '<div style="margin-bottom:12px;"><label style="display:block;font-size:0.8rem;opacity:0.8;margin-bottom:4px;">Target Stack / Language</label>' +
                  '<select id="jfAiLang" class="emby-select" style="width:100%;">' +
                  '<option value="CSS + JavaScript">Frontend (CSS + JS)</option>' +
                  '<option value="CSS + TypeScript">Frontend (CSS + TypeScript)</option>' +
                  '<option value="Server JavaScript (Jint)">Backend (Server JS)</option>' +
                  '<option value="Server TypeScript (Jint)">Backend (Server TypeScript)</option>' +
                  '<option value="Server Python (IronPython)">Backend (Server Python)</option>' +
                  '<option value="Full-Stack (CSS + TS + Server TS)">Full-Stack (CSS + TS + Server TS)</option>' +
                  '</select></div>'
                : '';

            box.innerHTML =
                '<div style="display:flex;align-items:center;justify-content:space-between;margin-bottom:14px;">' +
                    '<h3 style="margin:0;font-size:1.15rem;">' + titleText.replace(/</g, '&lt;') + '</h3>' +
                    '<button type="button" id="jfAiClose" style="background:none;border:none;color:inherit;font-size:1.25rem;cursor:pointer;opacity:0.7;">✕</button>' +
                '</div>' +
                langRowHtml +
                '<div style="margin-bottom:12px;">' +
                    '<label style="display:block;font-size:0.8rem;opacity:0.8;margin-bottom:4px;">Describe what you want to ' + (targetId ? 'change or add' : 'build') + '</label>' +
                    '<textarea id="jfAiPrompt" rows="4" style="width:100%;background:#111418;color:#e2e8f0;border:1px solid rgba(255,255,255,0.18);border-radius:8px;padding:10px;font-size:0.9rem;box-sizing:border-box;" placeholder="Example: Add rounded glassmorphic cards with a configurable blur variable..."></textarea>' +
                '</div>' +
                '<div style="display:flex;align-items:center;gap:10px;margin-bottom:14px;flex-wrap:wrap;">' +
                    '<button type="button" id="jfAiRun" class="mui-btn-contained">Generate</button>' +
                    '<button type="button" id="jfAiResetCtx" class="mui-btn-outlined" style="font-size:0.75rem;padding:5px 10px;" title="Force full context resend on next generation">Reset Context</button>' +
                    '<span id="jfAiStatus" style="font-size:0.85rem;opacity:0.8;"></span>' +
                '</div>' +
                '<div id="jfAiPreview" style="display:none;border-top:1px solid rgba(255,255,255,0.12);padding-top:14px;">' +
                    '<div id="jfAiSummary" style="margin-bottom:10px;font-size:0.9rem;color:#90caf9;"></div>' +
                    '<div id="jfAiFiles" style="display:flex;flex-direction:column;gap:10px;margin-bottom:14px;"></div>' +
                    '<div style="display:flex;justify-content:flex-end;gap:10px;">' +
                        '<button type="button" id="jfAiApply" class="mui-btn-contained">Save &amp; Apply</button>' +
                    '</div>' +
                '</div>';

            overlay.appendChild(box);
            document.body.appendChild(overlay);

            function close() { overlay.remove(); }
            document.getElementById('jfAiClose').addEventListener('click', close);
            document.getElementById('jfAiResetCtx').addEventListener('click', function () {
                knownVersion = 0;
                sessionStorage.removeItem(vdocKey);
                document.getElementById('jfAiStatus').textContent = 'Context reset — next run will send full virtual doc.';
                document.getElementById('jfAiStatus').style.color = '';
            });

            document.getElementById('jfAiRun').addEventListener('click', function () {
                var prompt = document.getElementById('jfAiPrompt').value.trim();
                if (!prompt) return;
                var runBtn = document.getElementById('jfAiRun');
                var status = document.getElementById('jfAiStatus');
                runBtn.disabled = true;
                status.textContent = knownVersion > 0
                    ? ('Generating with AI (VDoc v' + knownVersion + ' delta)...')
                    : 'Generating with AI (building VDoc v1)...';
                status.style.color = '';

                var langEl = document.getElementById('jfAiLang');
                ApiClient.ajax({
                    type: 'POST',
                    url: ApiClient.getUrl('JellyFrame/api/ai/generate'),
                    data: JSON.stringify({
                        kind: kind,
                        prompt: prompt,
                        targetId: targetId || null,
                        language: langEl ? langEl.value : null,
                        knownContextVersion: knownVersion
                    }),
                    contentType: 'application/json',
                    dataType: 'json'
                }).then(function (raw) {
                    runBtn.disabled = false;
                    var res = typeof raw === 'string' ? JSON.parse(raw) : raw;
                    var pkg = res.package || res.Package;
                    var newVer = res.contextVersion || res.ContextVersion || 1;
                    var ctxMode = res.contextMode || res.ContextMode || 'full';
                    var savedChars = res.savedChars || res.SavedChars || 0;
                    knownVersion = newVer;
                    sessionStorage.setItem(vdocKey, String(newVer));
                    currentPkg = pkg;
                    status.textContent = 'Generated (VDoc v' + newVer + ' · ' + ctxMode + (savedChars > 0 ? (', saved ~' + savedChars + ' chars') : '') + '). Review and click Save & Apply.';
                    status.style.color = '#66bb6a';

                    document.getElementById('jfAiSummary').textContent =
                        (pkg.name || pkg.Name || pkg.id || pkg.Id || '') + ' — ' + (pkg.summary || pkg.Summary || '');

                    var filesWrap = document.getElementById('jfAiFiles');
                    filesWrap.innerHTML = '';
                    (pkg.files || pkg.Files || []).forEach(function (f) {
                        var card = document.createElement('div');
                        card.style.cssText = 'background:#111418;border:1px solid rgba(255,255,255,0.12);border-radius:8px;padding:10px;';
                        var hdr = document.createElement('div');
                        hdr.style.cssText = 'font-size:0.8rem;font-weight:700;margin-bottom:6px;color:#ce93d8;';
                        hdr.textContent = (f.filename || f.Filename) + ' (' + (f.type || f.Type) + ')';
                        var pre = document.createElement('pre');
                        pre.style.cssText = 'margin:0;max-height:180px;overflow:auto;font-size:12px;white-space:pre-wrap;word-break:break-word;';
                        pre.textContent = f.content || f.Content || '';
                        card.appendChild(hdr);
                        card.appendChild(pre);
                        filesWrap.appendChild(card);
                    });

                    document.getElementById('jfAiPreview').style.display = 'block';
                }).catch(function (xhr) {
                    runBtn.disabled = false;
                    var msg = 'AI generation failed.';
                    try {
                        if (xhr && xhr.responseText) {
                            var e = JSON.parse(xhr.responseText);
                            msg = e.error || e.Error || msg;
                        }
                    } catch (ex) { }
                    status.textContent = msg;
                    status.style.color = '#f44336';
                });
            });

            document.getElementById('jfAiApply').addEventListener('click', function () {
                if (!currentPkg) return;
                var applyBtn = document.getElementById('jfAiApply');
                applyBtn.disabled = true;
                ApiClient.ajax({
                    type: 'POST',
                    url: ApiClient.getUrl('JellyFrame/api/ai/apply'),
                    data: JSON.stringify({
                        kind: kind,
                        targetId: targetId || null,
                        activate: true,
                        package: currentPkg
                    }),
                    contentType: 'application/json',
                    dataType: 'json'
                }).then(function () {
                    close();
                    if (typeof onApplied === 'function') onApplied();
                }).catch(function () {
                    applyBtn.disabled = false;
                    document.getElementById('jfAiStatus').textContent = 'Failed to save generated package.';
                });
            });
        }
    };
})();
