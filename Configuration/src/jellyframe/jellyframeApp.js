(function () {
    var currentConfig = null;

    function initPage() {
        el('saveStatus').textContent = '';
        el('feedbackAlert').classList.remove('show');
        el('btnSaveConfig').disabled = true;

        ApiClient.getPluginConfiguration(PLUGIN_ID).then(function (config) {
            currentConfig = config;

            var switchContainer = el('loomToggle');
            if (config.UseLoomInjector) {
                switchContainer.classList.add('checked');
            } else {
                switchContainer.classList.remove('checked');
            }

            el('btnSaveConfig').disabled = false;
        }).catch(function () {
            el('saveStatus').textContent = 'Failed to load configuration.';
            el('saveStatus').style.color = '#ef5350';
        });

        loadAiStatus();
    }

    function syncAiProviderUi() {
        var prov = el('aiProvider').value;
        var isDisabled = (prov === 'none' || !prov);
        el('aiCustomUrlGroup').style.display = prov === 'custom' ? 'block' : 'none';
        el('aiModel').disabled = isDisabled;
        el('aiApiKey').disabled = isDisabled;
        el('aiBaseUrl').disabled = isDisabled;
        el('btnTestAiConfig').disabled = isDisabled;
        var placeholders = {
            openai: 'gpt-4o',
            anthropic: 'claude-sonnet-4-20250514',
            gemini: 'gemini-2.5-flash',
            custom: 'llama3.2'
        };
        if (placeholders[prov]) el('aiModel').placeholder = placeholders[prov];
    }

    function loadAiStatus() {
        ApiClient.ajax({ type: 'GET', url: ApiClient.getUrl('JellyFrame/api/ai/status'), dataType: 'json' }).then(function (raw) {
            var res = typeof raw === 'string' ? JSON.parse(raw) : raw;
            el('aiProvider').value = res.provider || res.Provider || 'none';
            el('aiModel').value = res.model || res.Model || '';
            el('aiBaseUrl').value = res.baseUrl || res.BaseUrl || '';
            el('aiApiKey').value = '';
            var hasKey = !!(res.hasKey || res.HasKey);
            var hint = res.keyHint || res.KeyHint || '';
            el('aiKeyBadge').textContent = hasKey ? ('Encrypted key saved (' + hint + ')') : 'No key saved';
            el('aiKeyBadge').style.color = hasKey ? '#66bb6a' : 'rgba(255,255,255,0.5)';
            syncAiProviderUi();
        }).catch(function () { });
    }

    el('aiProvider').addEventListener('change', syncAiProviderUi);

    el('btnSaveAiConfig').addEventListener('click', function () {
        var status = el('aiSaveStatus');
        status.textContent = 'Saving AI settings...';
        status.style.color = '';
        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl('JellyFrame/api/ai/config'),
            data: JSON.stringify({
                provider: el('aiProvider').value,
                model: el('aiModel').value.trim(),
                baseUrl: el('aiBaseUrl').value.trim(),
                apiKey: el('aiApiKey').value
            }),
            contentType: 'application/json',
            dataType: 'json'
        }).then(function () {
            status.textContent = 'AI settings saved (encrypted).';
            status.style.color = '#66bb6a';
            loadAiStatus();
        }).catch(function () {
            status.textContent = 'Failed to save AI settings.';
            status.style.color = '#ef5350';
        });
    });

    el('btnTestAiConfig').addEventListener('click', function () {
        var status = el('aiSaveStatus');
        status.textContent = 'Testing connection...';
        status.style.color = '';
        ApiClient.ajax({
            type: 'POST',
            url: ApiClient.getUrl('JellyFrame/api/ai/test'),
            dataType: 'json'
        }).then(function (raw) {
            var res = typeof raw === 'string' ? JSON.parse(raw) : raw;
            status.textContent = (res && (res.message || res.Message)) || 'Connected!';
            status.style.color = '#66bb6a';
        }).catch(function (xhr) {
            var msg = 'Connection failed.';
            try { if (xhr && xhr.responseText) { var e = JSON.parse(xhr.responseText); msg = e.message || e.Message || msg; } } catch (ex) { }
            status.textContent = msg;
            status.style.color = '#ef5350';
        });
    });

    // Bind Toggle Event
    el('loomToggle').addEventListener('click', function () {
        this.classList.toggle('checked');
    });

    // Bind Save Event
    el('btnSaveConfig').addEventListener('click', function () {
        if (!currentConfig) return;

        var btn = this;
        btn.disabled = true;
        el('saveStatus').textContent = 'Saving...';
        el('saveStatus').style.color = '';
        el('feedbackAlert').classList.remove('show');

        var isLoomChecked = el('loomToggle').classList.contains('checked');

        var updatedConfig = Object.assign({}, currentConfig, {
            UseLoomInjector: isLoomChecked
        });

        ApiClient.updatePluginConfiguration(PLUGIN_ID, updatedConfig).then(function () {
            currentConfig = updatedConfig;
            btn.disabled = false;
            el('saveStatus').textContent = 'Saved successfully.';
            el('saveStatus').style.color = '#66bb6a';

            // Show MUI Alert notifying about restart
            var alertEl = el('feedbackAlert');
            alertEl.className = 'mui-alert mui-alert-warning show';
            el('alertMessage').textContent = 'Configuration saved successfully! A restart of the Jellyfin server is required to swap the frontend injection method.';

            Dashboard.processPluginConfigurationUpdateResult();
        }).catch(function () {
            btn.disabled = false;
            el('saveStatus').textContent = 'Failed to save configuration.';
            el('saveStatus').style.color = '#ef5350';
        });
    });

    // Bind page initialization to viewshow
    var pageEl = document.querySelector('.jfConfigPage');
    if (pageEl) {
        pageEl.addEventListener('viewshow', initPage);
    }
})();
