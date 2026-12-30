/* Master Values > Cash Forecast Mapping (CashForecastConfig/Index).
   Holds the configuration being edited in `cfg`, asks the server to review the lab's data with it
   (CashForecastConfig/Review: rows per map, engine issue counts, source checks, a test forecast), and
   saves it with the version it was loaded at (CashForecastConfig/Save). */
(function () {
    'use strict';

    var root = document.getElementById('cf-root');
    if (!root) return;

    var lab = root.dataset.lab;
    var version = root.dataset.version ? parseInt(root.dataset.version, 10) : null;
    var cfg = JSON.parse(document.getElementById('cf-config').textContent || '{}');
    var paramInfo = JSON.parse(document.getElementById('cf-param-info').textContent || '[]');
    var MAPS = ['status_map', 'work_status_map', 'payer_type_map', 'payer_alias', 'params', 'test_category_map', 'denial_code_work_status'];
    MAPS.forEach(function (m) { if (!cfg[m] || typeof cfg[m] !== 'object') cfg[m] = {}; });

    var review = null, suggestions = {}, dirty = false, pending = null, timer = null;
    var filters = {};   // section -> { unmappedOnly, term }

    var $ = function (id) { return document.getElementById(id); };
    var esc = function (s) {
        return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
        });
    };
    var money = function (v) { return v == null ? '' : '$' + Number(v).toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 }); };
    var num = function (v) { return v == null ? '' : Number(v).toLocaleString(); };
    var token = function () { var el = document.querySelector('input[name="__RequestVerificationToken"]'); return el ? el.value : ''; };

    function alertBox(kind, html) {
        $('cf-alerts').innerHTML = html ? '<div class="alert alert-' + kind + ' alert-dismissible fade show py-2" role="alert">' + html +
            '<button type="button" class="btn-close" data-bs-dismiss="alert"></button></div>' : '';
    }

    function post(url, body, signal) {
        return fetch(url, {
            method: 'POST', credentials: 'same-origin', signal: signal,
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() },
            body: JSON.stringify(body)
        }).then(function (r) {
            return r.text().then(function (t) {
                var data = null;
                try { data = t ? JSON.parse(t) : null; } catch (e) { data = { error: 'Unexpected response (' + r.status + ').' }; }
                return { status: r.status, ok: r.ok, data: data || {} };
            });
        });
    }

    // ---------------------------------------------------------------- the config being edited

    function findKey(map, key) {
        var lower = String(key).toLowerCase();
        return Object.keys(map).filter(function (k) { return k.toLowerCase() === lower; });
    }

    /* Sets (or clears, when value is blank) one mapping. Keys are matched without case, as the engine does. */
    function setMapping(mapName, key, value) {
        var map = cfg[mapName];
        findKey(map, key).forEach(function (k) { delete map[k]; });
        if (value !== '' && value != null) map[key] = value;
        changed();
    }

    function changed() {
        dirty = true;
        clearTimeout(timer);
        if (review) timer = setTimeout(function () { runReview(false); }, 700);
    }

    function loadHeader() {
        $('cf-client').value = cfg.client || '';
        $('cf-asof').value = /^\d{4}-\d{2}-\d{2}$/.test(cfg.as_of || '') ? cfg.as_of : '';
        $('cf-enabled').checked = root.dataset.enabled === 'true';
        var methods = ['fee_schedule', 'payer_group_mode', 'group_panel_mode'];
        $('cf-expected').value = methods.indexOf(cfg.expected_amount_method) >= 0 ? cfg.expected_amount_method : 'historical_mode';
        $('cf-mode-min').value = cfg.expected_mode_min_paid_lines == null ? '' : cfg.expected_mode_min_paid_lines;
    }

    $('cf-expected').addEventListener('change', function () { cfg.expected_amount_method = this.value; changed(); });
    $('cf-mode-min').addEventListener('change', function () {
        var v = this.value.trim(), n = Number(v);
        if (v === '') delete cfg.expected_mode_min_paid_lines;
        else if (!isFinite(n) || n < 1 || Math.floor(n) !== n) { alertBox('warning', 'Min. paid lines must be a whole number of 1 or more.'); return; }
        else cfg.expected_mode_min_paid_lines = n;
        changed();
    });

    $('cf-client').addEventListener('input', function () { cfg.client = this.value; dirty = true; });
    $('cf-asof').addEventListener('change', function () { cfg.as_of = this.value || ''; changed(); });
    $('cf-enabled').addEventListener('change', function () { dirty = true; });

    // ---------------------------------------------------------------- review

    function runReview(refresh) {
        if (pending) pending.abort();
        pending = new AbortController();
        var status = $('cf-summary').querySelector('[data-busy]');
        if (status) status.classList.remove('d-none');
        else if (!review) $('cf-summary').innerHTML = '<div class="small text-muted"><span class="spinner-border spinner-border-sm"></span> Reading the lab\'s data&hellip;</div>';
        setBusy(true);
        return post(root.dataset.reviewUrl, { lab: lab, refresh: !!refresh, config: cfg }, pending.signal)
            .then(function (res) {
                if (!res.ok) { alertBox('danger', esc(res.data.error || 'The review failed.')); return; }
                review = res.data.review;
                review.unmappedTotal = res.data.unmappedTotal;
                review.source = res.data.source;
                suggestions = res.data.suggestions || {};
                renderSummary();
                renderSections();
                $('cf-suggest').disabled = Object.keys(suggestions).length === 0;
            })
            .catch(function (e) { if (e.name !== 'AbortError') alertBox('danger', 'The review failed: ' + esc(e.message)); })
            .finally(function () { setBusy(false); });
    }

    function setBusy(on) {
        ['cf-read', 'cf-refresh'].forEach(function (id) { $(id).disabled = on; });
        var b = $('cf-summary').querySelector('[data-busy]');
        if (b) b.classList.toggle('d-none', !on);
    }

    $('cf-read').addEventListener('click', function () { runReview(false); });
    $('cf-refresh').addEventListener('click', function () { runReview(true); });

    function renderSummary() {
        var r = review, p = r.preview, src = r.source;
        var gate = r.unmappedTotal;
        var h = [];
        h.push('<div class="row g-3">');

        // Gate + source
        h.push('<div class="col-lg-3"><div class="card h-100 shadow-sm"><div class="card-body py-2">');
        h.push('<div class="small text-muted">Unmapped claims (status, work status, payer type) <span class="spinner-border spinner-border-sm d-none" data-busy></span></div>');
        h.push('<div class="display-6 ' + (gate === 0 ? 'text-success' : 'text-warning') + '">' + num(gate) + '</div>');
        h.push('<div class="small">' + (gate === 0 ? 'Every value is mapped.' : 'Map the highlighted values in the tabs below.') + '</div>');
        h.push('<hr class="my-2"><div class="small text-muted">' + num(src.claims) + ' claim rows, ' + num(src.lines) + ' lines' +
            (r.isArwbLab ? ', AR Workbench lab' : '') + '. Read ' + esc(new Date(src.readAtUtc).toLocaleString()) +
            ' in ' + (src.readMs / 1000).toFixed(1) + ' s. ' + num(src.feeScheduleRates) + ' fee-schedule rates.</div>');
        if (r.profile) h.push('<div class="small text-muted">DOS ' + esc(r.profile.firstDos || '?') + ' to ' + esc(r.profile.lastDos || '?') +
            '; latest payment ' + esc(r.profile.lastCheckDate || 'none') + '.</div>');
        h.push('</div></div></div>');

        // Test forecast
        h.push('<div class="col-lg-4"><div class="card h-100 shadow-sm"><div class="card-body py-2">');
        h.push('<div class="small text-muted">Test forecast with this mapping (not saved)</div>');
        if (p) {
            h.push('<div class="fs-4 fw-semibold">' + money(p.total13w) + ' <small class="fs-6 text-muted">13 weeks</small></div>');
            h.push('<div class="small">Next 4 weeks ' + money(p.next4w) + ' &middot; as of ' + esc(p.asOf) + (p.asOfFromData ? ' (latest date in the data)' : '') + '</div>');
            h.push('<div class="small text-muted">Open claims ' + money(p.openClaims) + ' &middot; not yet billed ' + money(p.recentNotBilled) + ' &middot; new billings ' + money(p.newBillings) + '</div>');
            h.push('<div class="small mt-1">' + num(p.claimsInForecast) + ' open claims in forecast; ' + num(p.claimsInHistory) + ' claims in the learning history.</div>');
            var pct = p.paidClaims ? p.paidWithoutPaymentDate / p.paidClaims : 0;
            h.push('<div class="small ' + (pct > 0.1 ? 'text-danger' : 'text-muted') + '">' + num(p.paidWithoutPaymentDate) + ' paid claims without a payment date (' +
                (pct * 100).toFixed(1) + '%; the spec asks for under 10%).</div>');
            if (p.nonPayingPayers.length) h.push('<div class="small mt-1"><strong>Payers that do not pay:</strong> ' +
                p.nonPayingPayers.map(function (n) { return esc(n.payer) + ' (' + num(n.claims) + ')'; }).join(', ') + '. Check these with the billing team.</div>');
        } else {
            h.push('<div class="small text-danger">' + esc(r.previewError || 'No forecast.') + '</div>');
        }
        h.push('</div></div></div>');

        // Classes
        h.push('<div class="col-lg-5"><div class="card h-100 shadow-sm"><div class="card-body py-2">');
        h.push('<div class="small text-muted mb-1">Open claims by forecast class</div>');
        if (p) {
            h.push('<table class="table table-sm mb-0 small"><tbody>');
            p.classes.forEach(function (c) {
                h.push('<tr><td>' + esc(c.forecastClass) + '</td><td class="text-end">' + num(c.claims) + '</td><td class="text-end">' + money(c.expected) + '</td></tr>');
            });
            h.push('</tbody></table>');
        }
        h.push('</div></div></div>');
        h.push('</div>');

        if (r.configErrors && r.configErrors.length)
            h.push('<div class="alert alert-danger py-2 mt-3 mb-0 small"><strong>Configuration errors</strong> (cannot be saved): <ul class="mb-0">' +
                r.configErrors.map(function (e) { return '<li>' + esc(e) + '</li>'; }).join('') + '</ul></div>');

        // Data checks + engine issues
        h.push('<details class="mt-2"><summary class="small fw-semibold">Data checks</summary><div class="row g-3 mt-1">');
        h.push('<div class="col-lg-7"><table class="table table-sm table-bordered small mb-0"><thead class="table-light"><tr><th>Lab data</th><th class="text-end">Count</th><th class="text-end">Amount</th><th>Most frequent</th></tr></thead><tbody>');
        r.checks.forEach(function (c) {
            var warn = c.count > 0 && /unpriced|no_priced|no_lines|orphan|unmapped|unreadable|duplicate/.test(c.key);
            h.push('<tr' + (warn ? ' class="table-warning"' : '') + '><td>' + esc(c.label) + '</td><td class="text-end">' + num(c.count) + '</td><td class="text-end">' +
                (c.amount == null ? '' : money(c.amount)) + '</td><td>' + c.top.slice(0, 6).map(function (t) { return esc(t.key) + ' (' + num(t.value) + ')'; }).join(', ') + '</td></tr>');
        });
        h.push('</tbody></table></div><div class="col-lg-5"><table class="table table-sm table-bordered small mb-0"><thead class="table-light"><tr><th>Engine data-quality count</th><th class="text-end">Rows</th></tr></thead><tbody>');
        var issues = Object.keys(r.claimIssues).map(function (k) { return [k, r.claimIssues[k]]; })
            .concat(Object.keys(r.lineIssues).map(function (k) { return ['line: ' + k, r.lineIssues[k]]; }));
        if (!issues.length) h.push('<tr><td colspan="2" class="text-muted">None.</td></tr>');
        issues.forEach(function (i) { h.push('<tr><td>' + esc(i[0]) + '</td><td class="text-end">' + num(i[1]) + '</td></tr>'); });
        h.push('</tbody></table></div></div></details>');

        $('cf-summary').innerHTML = h.join('');
    }

    // ---------------------------------------------------------------- map sections

    var STATE = {
        Mapped: { cls: '', label: 'Mapped' },
        Standard: { cls: '', label: 'Standard value' },
        Unmapped: { cls: 'table-warning', label: 'Unmapped' },
        NotInData: { cls: 'text-muted', label: 'Not in data' }
    };

    function renderSections() {
        review.sections.forEach(function (s) {
            var badge = document.querySelector('[data-count="' + s.key + '"]');
            if (badge) { badge.textContent = num(s.unmappedValues); badge.classList.toggle('d-none', !s.unmappedValues); }
            var el = document.querySelector('.cf-section[data-section="' + s.key + '"]');
            if (el) renderSection(el, s);
        });
    }

    function renderSection(el, s) {
        var f = filters[s.key] || (filters[s.key] = { unmappedOnly: false, term: '' });
        var listId = 'cf-dl-' + s.key;
        var h = [];
        h.push('<div class="d-flex gap-2 align-items-center flex-wrap mb-2">');
        h.push('<input type="search" class="form-control form-control-sm" style="max-width:280px" placeholder="Search" data-act="term" value="' + esc(f.term) + '">');
        h.push('<div class="form-check form-check-inline small mb-0"><input class="form-check-input" type="checkbox" id="cf-un-' + s.key + '" data-act="unmapped"' +
            (f.unmappedOnly ? ' checked' : '') + '><label class="form-check-label" for="cf-un-' + s.key + '">Unmapped only</label></div>');
        h.push('<span class="small text-muted">' + num(s.rows.length) + ' value(s); ' + num(s.unmappedValues) + ' unmapped on ' + num(s.unmappedClaims) + ' claim(s)' +
            (s.unmappedMeans ? ', ' + esc(s.unmappedMeans) : '') + '.</span>');
        h.push('</div>');

        if (s.suggestions && s.suggestions.length) {
            h.push('<datalist id="' + listId + '">' + s.suggestions.map(function (v) { return '<option value="' + esc(v) + '">'; }).join('') + '</datalist>');
        }

        var mapName = s.key;
        var freeText = !s.allowed || !s.allowed.length;
        var keyed = mapName === 'payer_alias' || mapName === 'payer_type_map';
        h.push('<div class="table-responsive" style="max-height:55vh"><table class="table table-sm table-bordered table-hover align-middle mb-0 small">');
        h.push('<thead class="table-light sticky-top"><tr><th>Value in the data</th><th class="text-end" style="width:90px">Claims</th><th style="width:240px">' +
            (mapName === 'payer_alias' ? 'Rename to' : 'Maps to') + '</th><th style="width:150px">Engine uses</th><th>Note</th><th style="width:40px"></th></tr></thead><tbody>');

        var term = f.term.toLowerCase(), shown = 0;
        s.rows.forEach(function (row) {
            if (f.unmappedOnly && row.state !== 'Unmapped') return;
            if (term && String(row.rawValue).toLowerCase().indexOf(term) < 0 && String(row.mappedTo || '').toLowerCase().indexOf(term) < 0) return;
            shown++;
            var st = STATE[row.state] || STATE.Mapped;
            var key = row.mapKey;
            var cell;
            if (key == null) cell = '<span class="text-muted">cannot be mapped</span>';
            else if (freeText) cell = '<input type="text" class="form-control form-control-sm" data-map="' + mapName + '" data-key="' + esc(key) + '" value="' +
                esc(row.mappedTo || '') + '"' + (s.suggestions && s.suggestions.length ? ' list="' + listId + '"' : '') + ' placeholder="' + (mapName === 'payer_alias' ? '' : 'All') + '">';
            else {
                cell = '<select class="form-select form-select-sm" data-map="' + mapName + '" data-key="' + esc(key) + '"><option value="">(not mapped)</option>' +
                    s.allowed.map(function (v) { return '<option' + (v === row.mappedTo ? ' selected' : '') + '>' + esc(v) + '</option>'; }).join('') + '</select>';
            }
            var sug = suggestions[mapName] && key != null && suggestions[mapName][key];
            var note = esc(row.note || '') + (sug ? (row.note ? ' ' : '') + '<span class="text-success">Suggested: ' + esc(sug) + '</span>' : '');
            var remove = row.state === 'NotInData' || (keyed && row.mappedTo != null && row.state !== 'Unmapped')
                ? '<button type="button" class="btn btn-link btn-sm text-danger p-0" title="Remove this entry" data-remove="' + mapName + '" data-key="' + esc(key) + '"><i class="bi bi-x-lg"></i></button>' : '';
            h.push('<tr class="' + st.cls + '"><td>' + esc(row.rawValue) + '</td><td class="text-end">' + num(row.claims) + '</td><td>' + cell + '</td><td>' +
                esc(row.effective) + ' <span class="text-muted">(' + st.label + ')</span></td><td>' + note + '</td><td class="text-center">' + remove + '</td></tr>');
        });
        if (!shown) h.push('<tr><td colspan="6" class="text-muted text-center py-3">' + (s.rows.length ? 'No value matches the filter.' : 'No values.') + '</td></tr>');
        h.push('</tbody></table></div>');

        if (mapName === 'payer_alias' || mapName === 'payer_type_map') {
            h.push('<div class="d-flex gap-2 mt-2 align-items-center flex-wrap"><span class="small fw-semibold">' +
                (mapName === 'payer_alias' ? 'Add a rename' : 'Set the type of one payer') + '</span>' +
                '<input type="text" class="form-control form-control-sm" style="max-width:280px" placeholder="Payer name as in the data" list="' + listId + '" data-add-key>');
            if (mapName === 'payer_alias') h.push('<input type="text" class="form-control form-control-sm" style="max-width:280px" placeholder="Rename to" list="' + listId + '" data-add-value>');
            else h.push('<select class="form-select form-select-sm" style="max-width:160px" data-add-value>' + s.allowed.map(function (v) { return '<option>' + esc(v) + '</option>'; }).join('') + '</select>');
            h.push('<button type="button" class="btn btn-outline-primary btn-sm" data-add="' + mapName + '">Add</button></div>');
        }
        el.innerHTML = h.join('');
    }

    document.addEventListener('change', function (e) {
        var t = e.target;
        if (t.matches('[data-map]')) { setMapping(t.dataset.map, t.dataset.key, t.value.trim()); return; }
        if (t.matches('[data-act="unmapped"]')) {
            var key = t.closest('.cf-section').dataset.section;
            filters[key].unmappedOnly = t.checked;
            rerender(key);
        }
    });

    document.addEventListener('input', function (e) {
        var t = e.target;
        if (t.matches('[data-act="term"]')) {
            var key = t.closest('.cf-section').dataset.section;
            filters[key].term = t.value;
            clearTimeout(t._timer);
            t._timer = setTimeout(function () {
                rerender(key);
                var box = document.querySelector('.cf-section[data-section="' + key + '"] [data-act="term"]');
                if (box) { box.focus(); box.setSelectionRange(box.value.length, box.value.length); }
            }, 250);
        }
    });

    document.addEventListener('click', function (e) {
        var t = e.target.closest('[data-remove],[data-add],[data-load-version]');
        if (!t) return;
        if (t.dataset.remove) { setMapping(t.dataset.remove, t.dataset.key, ''); runReview(false); return; }
        if (t.dataset.add) {
            var box = t.parentElement;
            var k = box.querySelector('[data-add-key]').value.trim(), v = box.querySelector('[data-add-value]').value.trim();
            if (!k || !v) { alertBox('warning', 'Enter both the payer name and the value.'); return; }
            setMapping(t.dataset.add, k, v);
            runReview(false);
            return;
        }
        if (t.dataset.loadVersion) loadVersion(parseInt(t.dataset.loadVersion, 10));
    });

    function rerender(key) {
        var s = review && review.sections.filter(function (x) { return x.key === key; })[0];
        if (s) renderSection(document.querySelector('.cf-section[data-section="' + key + '"]'), s);
    }

    // ---------------------------------------------------------------- suggestions

    $('cf-suggest').addEventListener('click', function () {
        var n = 0;
        Object.keys(suggestions).forEach(function (mapName) {
            var sug = suggestions[mapName];
            Object.keys(sug).forEach(function (key) {
                if (findKey(cfg[mapName], key).length) return;   // never overwrite a mapping
                cfg[mapName][key] = sug[key];
                n++;
            });
        });
        if (!n) { alertBox('info', 'No suggestions to fill.'); return; }
        dirty = true;
        alertBox('success', 'Filled ' + n + ' suggested mapping(s). Check them, then save. Values without a safe guess stay unmapped.');
        runReview(false);
    });

    // ---------------------------------------------------------------- parameters

    function renderParams() {
        var body = document.querySelector('#cf-params tbody');
        body.innerHTML = paramInfo.map(function (p) {
            var cur = cfg.params[p.name];
            var type = p.kind === 'date' ? 'date' : 'number';
            var step = p.kind === 'int' ? '1' : 'any';
            var input = p.kind === 'choice'
                ? '<select class="form-select form-select-sm" data-param="' + esc(p.name) + '" data-kind="choice"><option value="">(default)</option>' +
                    (p.options || []).map(function (o) { return '<option value="' + esc(o) + '"' + (String(cur).toLowerCase() === o ? ' selected' : '') + '>' + esc(o) + '</option>'; }).join('') + '</select>'
                : '<input type="' + type + '" step="' + step + '" class="form-control form-control-sm" data-param="' + esc(p.name) + '" data-kind="' + p.kind +
                    '" value="' + esc(cur == null ? '' : cur) + '">';
            return '<tr><td><code>' + esc(p.name) + '</code></td><td class="text-end">' + esc(p.default == null ? '15 months before as-of' : p.default) +
                '</td><td>' + input + '</td><td class="small">' + esc(p.description) + '</td></tr>';
        }).join('');
    }

    document.querySelector('#cf-params').addEventListener('change', function (e) {
        var t = e.target;
        if (!t.matches('[data-param]')) return;
        var v = t.value.trim();
        if (v === '') delete cfg.params[t.dataset.param];
        else if (t.dataset.kind === 'date' || t.dataset.kind === 'choice') cfg.params[t.dataset.param] = v;
        else {
            var n = Number(v);
            if (!isFinite(n) || (t.dataset.kind === 'int' && Math.floor(n) !== n)) {
                alertBox('warning', esc(t.dataset.param) + ' must be ' + (t.dataset.kind === 'int' ? 'a whole number.' : 'a number.'));
                return;
            }
            cfg.params[t.dataset.param] = n;
        }
        changed();
    });

    // ---------------------------------------------------------------- history

    function loadVersion(v) {
        if (dirty && !confirm('Replace your unsaved edits with version ' + v + '?')) return;
        fetch(root.dataset.versionUrl + '?lab=' + encodeURIComponent(lab) + '&version=' + v, { credentials: 'same-origin' })
            .then(function (r) { return r.json().then(function (d) { return { ok: r.ok, d: d }; }); })
            .then(function (res) {
                if (!res.ok) { alertBox('danger', esc(res.d.error || 'Could not load the version.')); return; }
                cfg = res.d.config;
                MAPS.forEach(function (m) { if (!cfg[m] || typeof cfg[m] !== 'object') cfg[m] = {}; });
                root.dataset.enabled = res.d.isEnabled ? 'true' : 'false';
                loadHeader();
                renderParams();
                dirty = true;
                alertBox('info', 'Version ' + v + ' is loaded into the editor. Save to make it the current version.');
                if (review) runReview(false);
            });
    }

    // ---------------------------------------------------------------- save

    $('cf-save').addEventListener('click', function () {
        var enabled = $('cf-enabled').checked;
        if (enabled && review && review.unmappedTotal > 0 &&
            !confirm(review.unmappedTotal + ' claim(s) still have unmapped values. Save it as ready anyway?')) return;
        $('cf-save').disabled = true;
        post(root.dataset.saveUrl, { lab: lab, expectedVersion: version, isEnabled: enabled, config: cfg })
            .then(function (res) {
                if (res.ok) {
                    dirty = false;
                    sessionStorage.setItem('cf-saved', 'Saved version ' + res.data.version + '.');
                    location.href = root.dataset.indexUrl;
                    return;
                }
                var msg = esc(res.data.error || 'The configuration could not be saved.');
                if (res.data.errors) msg += '<ul class="mb-0">' + res.data.errors.map(function (e) { return '<li>' + esc(e) + '</li>'; }).join('') + '</ul>';
                alertBox(res.status === 409 ? 'warning' : 'danger', msg);
            })
            .catch(function (e) { alertBox('danger', 'The configuration could not be saved: ' + esc(e.message)); })
            .finally(function () { $('cf-save').disabled = false; });
    });

    window.addEventListener('beforeunload', function (e) { if (dirty) { e.preventDefault(); e.returnValue = ''; } });

    // ---------------------------------------------------------------- start

    loadHeader();
    renderParams();
    var saved = sessionStorage.getItem('cf-saved');
    if (saved) { sessionStorage.removeItem('cf-saved'); alertBox('success', esc(saved)); }
})();
