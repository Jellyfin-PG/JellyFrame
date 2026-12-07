(function () {
    'use strict';

    var PLUGIN_ID = 'd4e5f6a7-b8c9-0123-defa-456789012345';
    var DAY_NAMES = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'];
    var automations = [];
    var editingId = null;
    var dirty = false;

    function el(id) { return document.getElementById(id); }

    function esc(s) {
        return String(s || '')
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;');
    }

    function markDirty(val) {
        dirty = !!val;
        var btn = el('jfa-btnSave');
        var lbl = el('jfa-pendingLabel');
        if (btn) btn.disabled = !dirty;
        if (lbl) {
            lbl.textContent = dirty ? 'Unsaved changes' : 'No pending changes';
            lbl.style.opacity = dirty ? '1' : '0.7';
        }
    }

    function defaultAutomation() {
        return {
            id: 'auto_' + Date.now().toString(36),
            name: 'New Automation',
            description: '',
            enabled: true,
            mode: 'visual',
            language: 'js',
            code: "jf.onStart(function () {\n    jf.log.info('Automation started');\n    jf.jellyfin.on('item.added', function (data) {\n        jf.log.info('Item added: ' + JSON.stringify(data));\n    });\n});\n",
            permissions: [],
            trigger: {
                type: 'event',
                eventName: 'item.added',
                time: '03:00',
                days: [1, 2, 3, 4, 5],
                date: '',
                intervalValue: 15,
                intervalUnit: 'minutes',
                cron: '0 * * * *',
                webhookName: 'trigger',
                busEvent: 'custom.event'
            },
            conditions: [],
            actions: [{ type: 'log', level: 'info', message: 'Triggered:' }]
        };
    }

    function summarizeTrigger(a) {
        if (a.mode === 'script') return 'Scripted (' + (a.language || 'js').toUpperCase() + ')';
        var t = a.trigger || {};
        switch (t.type) {
            case 'time': return 'Daily at ' + (t.time || '03:00');
            case 'days_time': return (t.days || []).map(function (d) { return DAY_NAMES[d]; }).join(',') + ' at ' + (t.time || '03:00');
            case 'date_time': return 'On ' + (t.date || '?') + ' at ' + (t.time || '00:00');
            case 'interval': return 'Every ' + (t.intervalValue || 15) + ' ' + (t.intervalUnit || 'minutes');
            case 'cron': return 'Cron "' + (t.cron || '0 * * * *') + '"';
            case 'webhook': return 'Webhook "' + (t.webhookName || 'trigger') + '"';
            case 'bus': return 'Bus "' + (t.busEvent || 'custom.event') + '"';
            case 'startup': return 'On server startup';
            case 'manual': return 'Manual trigger only';
            default: return 'Event "' + (t.eventName || 'item.added') + '"';
        }
    }

    function loadConfig() {
        Dashboard.showLoadingMsg();
        ApiClient.getPluginConfiguration(PLUGIN_ID).then(function (cfg) {
            Dashboard.hideLoadingMsg();
            try {
                automations = JSON.parse(cfg.AutomationsJson || '[]') || [];
            } catch (e) {
                automations = [];
            }
            markDirty(false);
            renderList();
        }).catch(function (err) {
            Dashboard.hideLoadingMsg();
            Dashboard.alert('Failed to load Automations configuration: ' + err);
        });
    }

    function saveConfig() {
        Dashboard.showLoadingMsg();
        ApiClient.getPluginConfiguration(PLUGIN_ID).then(function (cfg) {
            cfg.AutomationsJson = JSON.stringify(automations);
            return ApiClient.updatePluginConfiguration(PLUGIN_ID, cfg);
        }).then(function (result) {
            Dashboard.processPluginConfigurationUpdateResult(result);
            markDirty(false);
            renderList();
        }).catch(function (err) {
            Dashboard.hideLoadingMsg();
            Dashboard.alert('Failed to save Automations: ' + err);
        });
    }

    function runNow(id) {
        var url = ApiClient.getUrl('JellyFrame/automations/' + encodeURIComponent(id) + '/run');
        ApiClient.ajax({ type: 'POST', url: url, dataType: 'json' }).then(function (rawRes) {
            var res = typeof rawRes === 'string' ? JSON.parse(rawRes) : rawRes;
            var msg = (res && (res.message || res.Message)) ? (res.message || res.Message) : 'Automation triggered.';
            Dashboard.alert(msg);
        }).catch(function (xhr) {
            var msg = 'Failed to run automation.';
            try {
                if (xhr && xhr.responseText) {
                    var errObj = JSON.parse(xhr.responseText);
                    msg = errObj.message || errObj.Message || msg;
                }
            } catch (e) { }
            Dashboard.alert(msg);
        });
    }

    function renderList() {
        var list = el('jfa-list');
        if (!list) return;
        list.innerHTML = '';

        if (automations.length === 0) {
            list.innerHTML = '<div class="jfa-empty">No automations yet. Click <strong>+ New Automation</strong> to build a visual rule or write a script using the full <code>jf.*</code> API surface.</div>';
            return;
        }

        automations.forEach(function (a) {
            var card = document.createElement('div');
            card.className = 'jfa-card' + (a.enabled ? ' jfa-card-on' : '');
            var condCount = (a.conditions && a.conditions.length) ? a.conditions.length : (a.condition && a.condition.enabled ? 1 : 0);
            var summary = summarizeTrigger(a) + (a.mode === 'visual' ? (' · ' + condCount + ' condition(s) → ' + (a.actions || []).length + ' action(s)') : '');

            card.innerHTML =
                '<div style="flex:1;min-width:220px;">' +
                    '<div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;margin-bottom:4px;">' +
                        '<strong style="font-size:1rem;">' + esc(a.name || a.id) + '</strong>' +
                        '<span class="jfa-badge ' + (a.mode === 'script' ? 'jfa-badge-script' : 'jfa-badge-visual') + '">' +
                            (a.mode === 'script' ? 'Script' : 'Visual') +
                        '</span>' +
                        '<span class="jfa-badge jfa-badge-lang">' +
                            esc((a.mode === 'visual' ? 'JS' : (a.language || 'js')).toUpperCase()) +
                        '</span>' +
                        (a.enabled ? '<span class="jfa-badge jfa-badge-on">Enabled</span>' : '<span class="jfa-badge">Disabled</span>') +
                    '</div>' +
                    '<div style="font-size:0.8125rem;opacity:0.75;">' + esc(summary) + (a.description ? ' — ' + esc(a.description) : '') + '</div>' +
                '</div>' +
                '<div style="display:flex;align-items:center;gap:8px;flex-wrap:wrap;">' +
                    '<button type="button" class="mui-btn-outlined jfa-act-toggle">' + (a.enabled ? 'Disable' : 'Enable') + '</button>' +
                    '<button type="button" class="mui-btn-outlined jfa-act-run">Run Now</button>' +
                    '<button type="button" class="mui-btn-contained jfa-act-edit">Edit</button>' +
                    '<button type="button" class="mui-btn-outlined mui-btn-outlined-danger jfa-act-del">Delete</button>' +
                '</div>';

            card.querySelector('.jfa-act-toggle').addEventListener('click', function () {
                a.enabled = !a.enabled;
                markDirty(true);
                renderList();
            });
            card.querySelector('.jfa-act-run').addEventListener('click', function () { runNow(a.id); });
            card.querySelector('.jfa-act-edit').addEventListener('click', function () { openEditor(a.id); });
            card.querySelector('.jfa-act-del').addEventListener('click', function () {
                if (!confirm('Delete automation "' + (a.name || a.id) + '"?')) return;
                automations = automations.filter(function (x) { return x.id !== a.id; });
                markDirty(true);
                renderList();
            });

            list.appendChild(card);
        });
    }

    function renderDayPills(container, selectedDays, onChange) {
        container.innerHTML = '';
        DAY_NAMES.forEach(function (name, idx) {
            var lbl = document.createElement('label');
            lbl.className = 'jfa-day-pill';
            var cb = document.createElement('input');
            cb.type = 'checkbox';
            cb.checked = selectedDays.indexOf(idx) !== -1;
            cb.addEventListener('change', function () {
                var next = [];
                container.querySelectorAll('input[type="checkbox"]').forEach(function (box, i) {
                    if (box.checked) next.push(i);
                });
                onChange(next);
            });
            lbl.appendChild(cb);
            lbl.appendChild(document.createTextNode(name));
            container.appendChild(lbl);
        });
    }

    function openEditor(id) {
        var existing = automations.find(function (x) { return x.id === id; });
        var draft = existing ? JSON.parse(JSON.stringify(existing)) : defaultAutomation();
        editingId = existing ? existing.id : null;

        el('jfa-ed-name').value = draft.name || '';
        el('jfa-ed-desc').value = draft.description || '';
        el('jfa-ed-mode').value = draft.mode || 'visual';
        el('jfa-ed-lang').value = draft.language || 'js';
        el('jfa-ed-code').value = draft.code || '';

        var trig = draft.trigger || {};
        el('jfa-ed-trig-type').value = trig.type || 'event';
        el('jfa-ed-trig-event').value = trig.eventName || 'item.added';
        el('jfa-ed-trig-time').value = trig.time || '03:00';
        el('jfa-ed-trig-date').value = trig.date || '';
        el('jfa-ed-trig-interval-val').value = trig.intervalValue || 15;
        el('jfa-ed-trig-interval-unit').value = trig.intervalUnit || 'minutes';
        el('jfa-ed-trig-cron').value = trig.cron || '0 * * * *';
        el('jfa-ed-trig-webhook').value = trig.webhookName || 'trigger';
        el('jfa-ed-trig-bus').value = trig.busEvent || 'custom.event';

        window.__jfaDraftTrigDays = Array.isArray(trig.days) ? trig.days.slice() : [1, 2, 3, 4, 5];
        renderDayPills(el('jfa-trig-days-wrap'), window.__jfaDraftTrigDays, function (d) { window.__jfaDraftTrigDays = d; });

        var conds = (draft.conditions && draft.conditions.length > 0)
            ? draft.conditions
            : (draft.condition && draft.condition.enabled ? [draft.condition] : []);
        window.__jfaDraftConds = conds;
        window.__jfaDraftActions = (draft.actions && draft.actions.length > 0) ? draft.actions : [{ type: 'log', level: 'info', message: 'Triggered:' }];

        renderConditionsEditor();
        renderActionsEditor();
        syncEditorModeVisibility();
        el('jfa-modal').style.display = 'flex';
    }

    function syncEditorModeVisibility() {
        var isScript = el('jfa-ed-mode').value === 'script';
        el('jfa-visual-pane').style.display = isScript ? 'none' : 'block';
        el('jfa-script-pane').style.display = isScript ? 'block' : 'none';
        if (el('jfa-ed-convert')) el('jfa-ed-convert').style.display = isScript ? 'none' : 'inline-block';

        var t = el('jfa-ed-trig-type').value;
        el('jfa-trig-event-wrap').style.display = t === 'event' ? 'block' : 'none';
        el('jfa-trig-time-wrap').style.display = (t === 'time' || t === 'days_time' || t === 'date_time') ? 'flex' : 'none';
        el('jfa-trig-days-wrap').style.display = t === 'days_time' ? 'flex' : 'none';
        el('jfa-trig-date-wrap').style.display = t === 'date_time' ? 'block' : 'none';
        el('jfa-trig-interval-wrap').style.display = t === 'interval' ? 'flex' : 'none';
        el('jfa-trig-cron-wrap').style.display = t === 'cron' ? 'block' : 'none';
        el('jfa-trig-webhook-wrap').style.display = t === 'webhook' ? 'block' : 'none';
        el('jfa-trig-bus-wrap').style.display = t === 'bus' ? 'block' : 'none';
    }

    function renderConditionsEditor() {
        var wrap = el('jfa-conds-wrap');
        wrap.innerHTML = '';
        var list = window.__jfaDraftConds || [];
        if (list.length === 0) {
            wrap.innerHTML = '<div style="font-size:0.8rem;opacity:0.6;">No conditions — automation runs every time the trigger fires.</div>';
            return;
        }

        list.forEach(function (cond, idx) {
            var row = document.createElement('div');
            row.className = 'jfa-row-box';
            cond.kind = cond.kind || 'field';
            cond.enabled = true;

            var kindSel = document.createElement('select');
            kindSel.className = 'emby-select';
            kindSel.style.width = '180px';
            kindSel.innerHTML =
                '<option value="field">Event Payload Field</option>' +
                '<option value="time_window">Time Window</option>' +
                '<option value="day_of_week">Day of Week</option>' +
                '<option value="date_match">Specific Date</option>' +
                '<option value="active_sessions">Active Streams Count</option>' +
                '<option value="kv_equals">KV Store Value</option>';
            kindSel.value = cond.kind;

            var body = document.createElement('div');
            body.style.cssText = 'display:flex;gap:8px;flex:1;flex-wrap:wrap;align-items:center;';

            function rebuildBody() {
                body.innerHTML = '';
                var k = cond.kind;
                if (k === 'time_window') {
                    var s = document.createElement('input'); s.type = 'time'; s.className = 'emby-input'; s.value = cond.startTime || '22:00';
                    var to = document.createElement('span'); to.textContent = 'to';
                    var e = document.createElement('input'); e.type = 'time'; e.className = 'emby-input'; e.value = cond.endTime || '06:00';
                    s.addEventListener('change', function () { cond.startTime = s.value; });
                    e.addEventListener('change', function () { cond.endTime = e.value; });
                    body.appendChild(s); body.appendChild(to); body.appendChild(e);
                } else if (k === 'day_of_week') {
                    var dp = document.createElement('div'); dp.className = 'jfa-day-pills';
                    cond.days = Array.isArray(cond.days) ? cond.days : [0, 1, 2, 3, 4, 5, 6];
                    renderDayPills(dp, cond.days, function (d) { cond.days = d; });
                    body.appendChild(dp);
                } else if (k === 'date_match') {
                    var dt = document.createElement('input'); dt.type = 'date'; dt.className = 'emby-input'; dt.value = cond.date || '';
                    dt.addEventListener('change', function () { cond.date = dt.value; });
                    body.appendChild(dt);
                } else if (k === 'active_sessions') {
                    var op = document.createElement('select'); op.className = 'emby-select'; op.style.width = '120px';
                    op.innerHTML = '<option value="equals">equals</option><option value="lt">less than</option><option value="gt">greater than</option>';
                    op.value = cond.op || 'equals';
                    var num = document.createElement('input'); num.type = 'number'; num.className = 'emby-input'; num.style.width = '90px'; num.min = '0'; num.value = cond.sessionCount || 0;
                    op.addEventListener('change', function () { cond.op = op.value; });
                    num.addEventListener('input', function () { cond.sessionCount = parseInt(num.value, 10) || 0; });
                    body.appendChild(op); body.appendChild(num);
                } else if (k === 'kv_equals') {
                    var kvK = document.createElement('input'); kvK.type = 'text'; kvK.className = 'emby-input'; kvK.placeholder = 'KV key'; kvK.value = cond.key || '';
                    var kvV = document.createElement('input'); kvV.type = 'text'; kvV.className = 'emby-input'; kvV.placeholder = 'Expected value'; kvV.value = cond.value || '';
                    kvK.addEventListener('input', function () { cond.key = kvK.value; });
                    kvV.addEventListener('input', function () { cond.value = kvV.value; });
                    body.appendChild(kvK); body.appendChild(kvV);
                } else {
                    var fld = document.createElement('select'); fld.className = 'emby-select'; fld.style.width = '150px';
                    fld.innerHTML = '<option value="itemType">itemType</option><option value="itemName">itemName</option><option value="userName">userName</option><option value="clientName">clientName</option><option value="deviceName">deviceName</option><option value="taskName">taskName</option><option value="isFavorite">isFavorite</option><option value="played">played</option>';
                    fld.value = cond.field || 'itemType';
                    var fOp = document.createElement('select'); fOp.className = 'emby-select'; fOp.style.width = '120px';
                    fOp.innerHTML = '<option value="equals">equals</option><option value="not_equals">not equals</option><option value="contains">contains</option><option value="exists">exists</option>';
                    fOp.value = cond.op || 'equals';

                    var valWrap = document.createElement('div');
                    valWrap.style.cssText = 'flex:1;min-width:130px;';
                    function renderValControl() {
                        valWrap.innerHTML = '';
                        if (fOp.value === 'exists') return;
                        if (fld.value === 'itemType') {
                            var it = document.createElement('select'); it.className = 'emby-select';
                            it.innerHTML = '<option value="Movie">Movie</option><option value="Series">Series</option><option value="Episode">Episode</option><option value="Audio">Audio</option><option value="MusicAlbum">MusicAlbum</option><option value="BoxSet">BoxSet</option><option value="Book">Book</option>';
                            it.value = cond.value || 'Movie';
                            cond.value = it.value;
                            it.addEventListener('change', function () { cond.value = it.value; });
                            valWrap.appendChild(it);
                        } else if (fld.value === 'isFavorite' || fld.value === 'played') {
                            var bs = document.createElement('select'); bs.className = 'emby-select';
                            bs.innerHTML = '<option value="True">True</option><option value="False">False</option>';
                            bs.value = cond.value || 'True';
                            cond.value = bs.value;
                            bs.addEventListener('change', function () { cond.value = bs.value; });
                            valWrap.appendChild(bs);
                        } else {
                            var txt = document.createElement('input'); txt.type = 'text'; txt.className = 'emby-input'; txt.placeholder = 'Value'; txt.value = cond.value || '';
                            txt.addEventListener('input', function () { cond.value = txt.value; });
                            valWrap.appendChild(txt);
                        }
                    }

                    fld.addEventListener('change', function () { cond.field = fld.value; renderValControl(); });
                    fOp.addEventListener('change', function () { cond.op = fOp.value; renderValControl(); });
                    renderValControl();
                    body.appendChild(fld); body.appendChild(fOp); body.appendChild(valWrap);
                }
            }

            kindSel.addEventListener('change', function () { cond.kind = kindSel.value; rebuildBody(); });
            rebuildBody();

            var rm = document.createElement('button');
            rm.type = 'button';
            rm.className = 'mui-btn-outlined mui-btn-outlined-danger';
            rm.style.padding = '4px 10px';
            rm.textContent = '✕';
            rm.addEventListener('click', function () { list.splice(idx, 1); renderConditionsEditor(); });

            row.appendChild(kindSel);
            row.appendChild(body);
            row.appendChild(rm);
            wrap.appendChild(row);
        });
    }

    function renderActionsEditor() {
        var wrap = el('jfa-actions-wrap');
        wrap.innerHTML = '';
        var list = window.__jfaDraftActions || [];

        list.forEach(function (act, idx) {
            var row = document.createElement('div');
            row.className = 'jfa-row-box';

            var sel = document.createElement('select');
            sel.className = 'emby-select';
            sel.style.width = '190px';
            sel.innerHTML =
                '<option value="log">Log Message</option>' +
                '<option value="notify_session">Notify Active Sessions</option>' +
                '<option value="webhook">Send Webhook</option>' +
                '<option value="http">HTTP Request</option>' +
                '<option value="refresh_item">Refresh Item Metadata</option>' +
                '<option value="run_task">Run Jellyfin Task</option>' +
                '<option value="db_insert">Insert into jf.db</option>' +
                '<option value="kv_set">Set jf.kv</option>' +
                '<option value="bus_emit">Emit jf.bus Event</option>';
            sel.value = act.type || 'log';

            var body = document.createElement('div');
            body.style.cssText = 'display:flex;gap:8px;flex:1;flex-wrap:wrap;align-items:center;';

            function rebuildBody() {
                body.innerHTML = '';
                var t = act.type;
                if (t === 'log') {
                    var lvl = document.createElement('select'); lvl.className = 'emby-select'; lvl.style.width = '100px';
                    lvl.innerHTML = '<option value="info">INFO</option><option value="warn">WARN</option><option value="error">ERROR</option><option value="debug">DEBUG</option>';
                    lvl.value = act.level || 'info';
                    var msg = document.createElement('input'); msg.type = 'text'; msg.className = 'emby-input'; msg.style.flex = '1'; msg.placeholder = 'Log message'; msg.value = act.message || '';
                    lvl.addEventListener('change', function () { act.level = lvl.value; });
                    msg.addEventListener('input', function () { act.message = msg.value; });
                    body.appendChild(lvl); body.appendChild(msg);
                } else if (t === 'notify_session') {
                    var hdr = document.createElement('input'); hdr.type = 'text'; hdr.className = 'emby-input'; hdr.style.width = '140px'; hdr.placeholder = 'Header'; hdr.value = act.header || 'JellyFrame';
                    var msg = document.createElement('input'); msg.type = 'text'; msg.className = 'emby-input'; msg.style.flex = '1'; msg.placeholder = 'Notification text'; msg.value = act.message || '';
                    hdr.addEventListener('input', function () { act.header = hdr.value; });
                    msg.addEventListener('input', function () { act.message = msg.value; });
                    body.appendChild(hdr); body.appendChild(msg);
                } else if (t === 'webhook') {
                    var url = document.createElement('input'); url.type = 'url'; url.className = 'emby-input'; url.style.flex = '1'; url.placeholder = 'Webhook URL'; url.value = act.url || '';
                    var sec = document.createElement('input'); sec.type = 'text'; sec.className = 'emby-input'; sec.style.width = '150px'; sec.placeholder = 'HMAC secret (optional)'; sec.value = act.secret || '';
                    url.addEventListener('input', function () { act.url = url.value; });
                    sec.addEventListener('input', function () { act.secret = sec.value; });
                    body.appendChild(url); body.appendChild(sec);
                } else if (t === 'http') {
                    var m = document.createElement('select'); m.className = 'emby-select'; m.style.width = '100px';
                    m.innerHTML = '<option value="POST">POST</option><option value="GET">GET</option><option value="PUT">PUT</option><option value="DELETE">DELETE</option>';
                    m.value = act.method || 'POST';
                    var url = document.createElement('input'); url.type = 'url'; url.className = 'emby-input'; url.style.flex = '1'; url.placeholder = 'https://...'; url.value = act.url || '';
                    var b = document.createElement('input'); b.type = 'text'; b.className = 'emby-input'; b.style.flex = '1'; b.placeholder = 'JSON body (optional)'; b.value = act.body || '';
                    m.addEventListener('change', function () { act.method = m.value; });
                    url.addEventListener('input', function () { act.url = url.value; });
                    b.addEventListener('input', function () { act.body = b.value; });
                    body.appendChild(m); body.appendChild(url); body.appendChild(b);
                } else if (t === 'refresh_item') {
                    var iid = document.createElement('input'); iid.type = 'text'; iid.className = 'emby-input'; iid.style.flex = '1'; iid.placeholder = 'Item ID (leave blank to use event itemId)'; iid.value = act.itemId || '';
                    iid.addEventListener('input', function () { act.itemId = iid.value; });
                    body.appendChild(iid);
                } else if (t === 'run_task') {
                    var ts = document.createElement('select'); ts.className = 'emby-select'; ts.style.flex = '1';
                    ts.innerHTML = '<option value="Scan Media Library">Scan Media Library</option><option value="Clean Cache Directory">Clean Cache Directory</option><option value="Clean Log Directory">Clean Log Directory</option><option value="Refresh Guide">Refresh Guide</option><option value="Extract Chapter Images">Extract Chapter Images</option><option value="Refresh People">Refresh People</option>';
                    ts.value = act.taskName || 'Scan Media Library';
                    act.taskName = ts.value;
                    ts.addEventListener('change', function () { act.taskName = ts.value; });
                    body.appendChild(ts);
                } else if (t === 'db_insert') {
                    var tbl = document.createElement('input'); tbl.type = 'text'; tbl.className = 'emby-input'; tbl.style.flex = '1'; tbl.placeholder = 'LiteDB table name'; tbl.value = act.table || 'events';
                    tbl.addEventListener('input', function () { act.table = tbl.value; });
                    body.appendChild(tbl);
                } else if (t === 'kv_set') {
                    var k = document.createElement('input'); k.type = 'text'; k.className = 'emby-input'; k.style.flex = '1'; k.placeholder = 'KV key'; k.value = act.key || '';
                    var v = document.createElement('input'); v.type = 'text'; v.className = 'emby-input'; v.style.flex = '1'; v.placeholder = 'Value (optional)'; v.value = act.value || '';
                    k.addEventListener('input', function () { act.key = k.value; });
                    v.addEventListener('input', function () { act.value = v.value; });
                    body.appendChild(k); body.appendChild(v);
                } else if (t === 'bus_emit') {
                    var ev = document.createElement('input'); ev.type = 'text'; ev.className = 'emby-input'; ev.style.flex = '1'; ev.placeholder = 'Bus event name'; ev.value = act.eventName || '';
                    ev.addEventListener('input', function () { act.eventName = ev.value; });
                    body.appendChild(ev);
                }
            }

            sel.addEventListener('change', function () { act.type = sel.value; rebuildBody(); });
            rebuildBody();

            var rm = document.createElement('button');
            rm.type = 'button';
            rm.className = 'mui-btn-outlined mui-btn-outlined-danger';
            rm.style.padding = '4px 10px';
            rm.textContent = '✕';
            rm.addEventListener('click', function () { list.splice(idx, 1); renderActionsEditor(); });

            row.appendChild(sel);
            row.appendChild(body);
            row.appendChild(rm);
            wrap.appendChild(row);
        });
    }

    function buildDraftFromModal() {
        return {
            id: editingId || ('auto_' + Date.now().toString(36)),
            name: el('jfa-ed-name').value.trim() || 'Untitled Automation',
            description: el('jfa-ed-desc').value.trim(),
            enabled: true,
            mode: el('jfa-ed-mode').value,
            language: el('jfa-ed-lang').value,
            code: el('jfa-ed-code').value,
            permissions: [],
            trigger: {
                type: el('jfa-ed-trig-type').value,
                eventName: el('jfa-ed-trig-event').value,
                time: el('jfa-ed-trig-time').value || '03:00',
                days: window.__jfaDraftTrigDays || [1, 2, 3, 4, 5],
                date: el('jfa-ed-trig-date').value || '',
                intervalValue: parseFloat(el('jfa-ed-trig-interval-val').value) || 15,
                intervalUnit: el('jfa-ed-trig-interval-unit').value || 'minutes',
                cron: el('jfa-ed-trig-cron').value.trim() || '0 * * * *',
                webhookName: el('jfa-ed-trig-webhook').value.trim() || 'trigger',
                busEvent: el('jfa-ed-trig-bus').value.trim() || 'custom.event'
            },
            conditions: window.__jfaDraftConds || [],
            actions: window.__jfaDraftActions || []
        };
    }

    function saveEditorDraft() {
        var entry = buildDraftFromModal();

        var idx = automations.findIndex(function (x) { return x.id === entry.id; });
        if (idx !== -1) {
            entry.enabled = automations[idx].enabled;
            automations[idx] = entry;
        } else {
            automations.push(entry);
        }

        el('jfa-modal').style.display = 'none';
        markDirty(true);
        renderList();
    }

    function convertVisualToScript() {
        var draft = buildDraftFromModal();
        var url = ApiClient.getUrl('JellyFrame/automations/preview');
        ApiClient.ajax({
            type: 'POST',
            url: url,
            data: JSON.stringify(draft),
            contentType: 'application/json',
            dataType: 'json'
        }).then(function (rawRes) {
            var res = typeof rawRes === 'string' ? JSON.parse(rawRes) : rawRes;
            el('jfa-ed-mode').value = 'script';
            el('jfa-ed-lang').value = 'js';
            el('jfa-ed-code').value = (res && (res.code || res.Code)) ? (res.code || res.Code) : '';
            syncEditorModeVisibility();
        }).catch(function (err) {
            Dashboard.alert('Failed to compile visual automation: ' + err);
        });
    }

    function loadHistory() {
        var box = el('jfa-history-list');
        if (!box) return;
        box.innerHTML = '<div style="padding:20px;opacity:0.6;">Loading history…</div>';
        var url = ApiClient.getUrl('JellyFrame/automations/history');
        ApiClient.ajax({ type: 'GET', url: url, dataType: 'json' }).then(function (rawRes) {
            var res = typeof rawRes === 'string' ? JSON.parse(rawRes) : rawRes;
            var entries = (res && (res.entries || res.Entries)) || [];
            if (entries.length === 0) {
                box.innerHTML = '<div style="padding:24px;opacity:0.65;text-align:center;">No automation history recorded yet.</div>';
                return;
            }
            box.innerHTML =
                '<div class="jfa-hist-row" style="font-weight:700;opacity:0.75;background:rgba(255,255,255,0.03);">' +
                    '<span>Time</span><span>Automation</span><span>Trigger</span><span>Status</span><span>Message</span>' +
                '</div>';
            entries.forEach(function (e) {
                var row = document.createElement('div');
                row.className = 'jfa-hist-row';
                var ts = e.timestampUtc || e.TimestampUtc;
                var dt = ts ? new Date(ts).toLocaleString() : '';
                var name = e.automationName || e.AutomationName || e.automationId || e.AutomationId || '';
                var trig = e.trigger || e.Trigger || '';
                var status = e.status || e.Status || 'ok';
                var msg = e.message || e.Message || '';
                var stColor = status === 'error' ? '#f44336' : '#66bb6a';
                row.innerHTML =
                    '<span style="opacity:0.75;">' + esc(dt) + '</span>' +
                    '<strong>' + esc(name) + '</strong>' +
                    '<span style="opacity:0.8;">' + esc(trig) + '</span>' +
                    '<span style="font-weight:700;color:' + stColor + ';text-transform:uppercase;">' + esc(status) + '</span>' +
                    '<span style="opacity:0.85;word-break:break-word;">' + esc(msg) + '</span>';
                box.appendChild(row);
            });
        }).catch(function () {
            box.innerHTML = '<div style="padding:20px;color:#f44336;">Failed to load history.</div>';
        });
    }

    function switchTab(tabName) {
        document.querySelectorAll('.jfa-tab-btn').forEach(function (b) {
            b.classList.toggle('mui-tab-active', b.dataset.tab === tabName);
        });
        el('jfa-tab-automations').style.display = tabName === 'automations' ? 'block' : 'none';
        el('jfa-tab-history').style.display = tabName === 'history' ? 'block' : 'none';
        if (tabName === 'history') loadHistory();
    }

    function initPage() {
        if (window.__jfaInitDone) { loadConfig(); return; }
        window.__jfaInitDone = true;

        document.querySelectorAll('.jfa-tab-btn').forEach(function (b) {
            b.addEventListener('click', function () { switchTab(b.dataset.tab); });
        });
        el('jfa-btnRefreshHistory').addEventListener('click', loadHistory);
        el('jfa-btnClearHistory').addEventListener('click', function () {
            var url = ApiClient.getUrl('JellyFrame/automations/history');
            ApiClient.ajax({ type: 'DELETE', url: url }).then(loadHistory);
        });
        el('jfa-ed-convert').addEventListener('click', convertVisualToScript);

        el('jfa-btnNew').addEventListener('click', function () { openEditor(null); });
        el('jfa-btnSave').addEventListener('click', saveConfig);
        el('jfa-ed-mode').addEventListener('change', syncEditorModeVisibility);
        el('jfa-ed-trig-type').addEventListener('change', syncEditorModeVisibility);
        el('jfa-ed-addCond').addEventListener('click', function () {
            window.__jfaDraftConds.push({ kind: 'field', enabled: true, field: 'itemType', op: 'equals', value: 'Movie' });
            renderConditionsEditor();
        });
        el('jfa-ed-addAction').addEventListener('click', function () {
            window.__jfaDraftActions.push({ type: 'log', level: 'info', message: 'Triggered:' });
            renderActionsEditor();
        });
        el('jfa-ed-cancel').addEventListener('click', function () { el('jfa-modal').style.display = 'none'; });
        el('jfa-ed-ok').addEventListener('click', saveEditorDraft);

        var snippets = {
            'jf.jellyfin': "jf.jellyfin.on('item.added', function (item) {\n    jf.log.info('Added: ' + item.itemName);\n});\n",
            'jf.db': "jf.db.table('events').insert({ name: 'test', at: new Date().toISOString() });\n",
            'jf.scheduler': "jf.scheduler.cron('0 * * * *', function () {\n    jf.log.info('Hourly job ran');\n});\n",
            'jf.http': "var res = jf.http.request({ url: 'https://example.com/hook', method: 'POST', body: '{}' });\n",
            'jf.routes': "jf.routes.get('/ping', function (req, res) {\n    res.json({ ok: true });\n});\n"
        };
        document.querySelectorAll('.jfa-snippet-btn').forEach(function (btn) {
            btn.addEventListener('click', function () {
                var ta = el('jfa-ed-code');
                ta.value = (ta.value ? ta.value + '\n' : '') + (snippets[btn.dataset.snippet] || '');
            });
        });

        loadConfig();
    }

    var page = el('JellyFrameAutomationsPage');
    if (page) {
        page.addEventListener('pageshow', initPage);
    }
    if (document.readyState === 'complete' || document.readyState === 'interactive') {
        initPage();
    }
})();
