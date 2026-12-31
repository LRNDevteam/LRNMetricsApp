/* Admin > Forecasting Summary (CashForecastAdmin/Index).
   Tab 1 edits one lab's calculation settings and saves them as a new config version (SaveSettings), with the
   lab's own status values to pick the write-offs from (StatusValues). Tab 2 lists, searches, moves and confirms
   the shared payer groups (Members, Search, Assign, Confirm, AddGroup, GroupFromLab). */
(function () {
    'use strict';

    var $ = function (id) { return document.getElementById(id); };
    var esc = function (s) {
        return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
        });
    };
    var num = function (v) { return v == null ? '' : Number(v).toLocaleString(); };
    var token = function () { var el = document.querySelector('input[name="__RequestVerificationToken"]'); return el ? el.value : ''; };

    function alertBox(kind, html) {
        $('fs-alerts').innerHTML = html ? '<div class="alert alert-' + kind + ' alert-dismissible fade show py-2" role="alert">' + html +
            '<button type="button" class="btn-close" data-bs-dismiss="alert"></button></div>' : '';
    }

    function parse(r) {
        return r.text().then(function (t) {
            var data = null;
            try { data = t ? JSON.parse(t) : null; } catch (e) { data = { error: 'Unexpected response (' + r.status + ').' }; }
            return { status: r.status, ok: r.ok, data: data || {} };
        });
    }
    function post(url, body) {
        return fetch(url, {
            method: 'POST', credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token() },
            body: JSON.stringify(body)
        }).then(parse);
    }
    function get(url) { return fetch(url, { credentials: 'same-origin' }).then(parse); }
    function failed(res) {
        var d = res.data || {};
        alertBox('danger', esc(d.error || ('Request failed (' + res.status + ').')) +
            (d.errors && d.errors.length ? '<ul class="mb-0">' + d.errors.map(function (e) { return '<li>' + esc(e) + '</li>'; }).join('') + '</ul>' : ''));
    }

    // ================================================================ tab 1: calculation settings
    (function () {
        var root = $('fs-settings');
        if (!root) return;
        var lab = root.dataset.lab;
        var version = parseInt(root.dataset.version, 10);
        var s = JSON.parse($('fs-settings-json').textContent || '{}');
        var writeOffs = (s.writeOffStatuses || []).slice();
        var dirty = false;

        var HELP = {
            payer_group_mode: 'Per payer group + CPT, the most frequent paid amount per unit in the lookback weeks. A group with fewer than the minimum payments for the CPT uses the CPT\'s "Other Payers" amount; fewer there too: no expected payment (flagged). Uses the payer groups on the next tab.',
            group_panel_mode: 'Per forecast payer group (a payer with enough history claims, else "All other paying payers") + panel + CPT, the most frequent line payment in the lookback months. Matches the reporting team\'s PNC workbook. Does not use the shared payer groups.',
            historical_mode: 'Per payer + panel + CPT, the most frequent paid amount per unit; too few paid lines: payer + CPT, then CPT, then the fee schedule. Does not use the payer groups or the lookback settings.',
            fee_schedule: 'The fee-schedule rate × units. Does not use the payer groups or the lookback settings.'
        };

        function load() {
            $('fs-method').value = HELP[s.method] ? s.method : 'historical_mode';
            $('fs-date').value = s.lookbackDate === 'ingested' ? 'ingested' : 'dos';
            $('fs-weeks').value = s.lookbackWeeks == null ? '' : s.lookbackWeeks;
            $('fs-min').value = s.minPayments == null ? '' : s.minPayments;
            $('fs-months').value = s.lookbackMonths == null ? '' : s.lookbackMonths;
            $('fs-by-reason').checked = !!s.writeOffByReason;
            methodChanged();
            chips();
        }

        /* Fields a method does not use stay editable (kept in the config) but are dimmed with a note. */
        function methodChanged() {
            var m = $('fs-method').value;
            $('fs-method-help').textContent = HELP[m] || '';
            document.querySelectorAll('#fs-settings [data-method]').forEach(function (el) {
                el.classList.toggle('opacity-50', el.dataset.method !== m);
                el.title = el.dataset.method !== m ? 'Not used by the method chosen above; kept for when the method changes.' : '';
            });
            $('fs-date').closest('div').classList.toggle('opacity-50', m !== 'payer_group_mode');
        }

        function setDirty() { dirty = true; $('fs-dirty').textContent = 'Unsaved changes.'; }

        function chips() {
            $('fs-wo-chips').innerHTML = writeOffs.length === 0
                ? '<span class="small text-muted">None: only the write-off reason rule above (if ticked) marks a claim written off.</span>'
                : writeOffs.map(function (v, i) {
                    return '<span class="badge bg-secondary d-inline-flex align-items-center gap-1">' + esc(v) +
                        '<button type="button" class="btn-close btn-close-white" style="font-size:.55rem" data-remove="' + i + '" title="Remove"></button></span>';
                }).join('');
            document.querySelectorAll('#fs-status-values input[data-value]').forEach(function (cb) { cb.checked = has(cb.dataset.value); });
        }
        function has(v) { var l = String(v).toLowerCase(); return writeOffs.some(function (w) { return w.toLowerCase() === l; }); }
        function add(v) { v = String(v || '').trim(); if (v && !has(v)) { writeOffs.push(v); setDirty(); } chips(); }
        function remove(v) { var l = String(v).toLowerCase(); writeOffs = writeOffs.filter(function (w) { return w.toLowerCase() !== l; }); setDirty(); chips(); }

        $('fs-wo-chips').addEventListener('click', function (e) {
            var i = e.target.getAttribute('data-remove');
            if (i != null) remove(writeOffs[parseInt(i, 10)]);
        });
        $('fs-wo-add-btn').addEventListener('click', function () { add($('fs-wo-add').value); $('fs-wo-add').value = ''; });
        $('fs-wo-add').addEventListener('keydown', function (e) { if (e.key === 'Enter') { e.preventDefault(); $('fs-wo-add-btn').click(); } });
        ['fs-method', 'fs-date', 'fs-weeks', 'fs-min', 'fs-months', 'fs-by-reason'].forEach(function (id) {
            $(id).addEventListener('change', function () { if (id === 'fs-method') methodChanged(); setDirty(); });
        });

        function loadStatuses(refresh) {
            $('fs-status-values').innerHTML = '<div class="small text-muted"><span class="spinner-border spinner-border-sm"></span> Reading ' + esc(lab) + '\'s claims (this can take a minute for a large lab)…</div>';
            post(root.dataset.statusUrl, { lab: lab, refresh: !!refresh }).then(function (res) {
                if (!res.ok) { $('fs-status-values').innerHTML = ''; failed(res); return; }
                var vals = res.data.values || [];
                if (vals.length === 0) { $('fs-status-values').innerHTML = '<div class="small text-muted">The lab\'s data has no status values.</div>'; return; }
                var rows = vals.map(function (v) {
                    return '<tr><td><input type="checkbox" class="form-check-input" data-value="' + esc(v.value) + '"' + (has(v.value) ? ' checked' : '') + '></td>' +
                        '<td>' + esc(v.value) + '</td><td class="small text-muted">' + esc(v.field) + '</td>' +
                        '<td class="text-end">' + num(v.count) + '</td><td class="text-end">' + (v.field === 'Line status' ? '' : num(v.withReason)) + '</td></tr>';
                }).join('');
                $('fs-status-values').innerHTML = '<div class="small text-muted mb-1">' + num(res.data.claims) + ' claims, read ' + esc(new Date(res.data.readAtUtc).toLocaleString()) +
                    '. Tick the values that mean written off.</div>' +
                    '<div class="table-responsive" style="max-height:360px;overflow-y:auto"><table class="table table-sm table-bordered align-middle mb-0">' +
                    '<thead class="table-light"><tr><th style="width:32px"></th><th>Value</th><th>Column</th><th class="text-end">Claims / lines</th><th class="text-end" title="Claims with a WriteOffReason">With a write-off reason</th></tr></thead>' +
                    '<tbody>' + rows + '</tbody></table></div>';
            });
        }
        $('fs-status-load').addEventListener('click', function () { loadStatuses(false); });
        $('fs-status-refresh').addEventListener('click', function () { loadStatuses(true); });
        $('fs-status-values').addEventListener('change', function (e) {
            var v = e.target.getAttribute('data-value');
            if (v == null) return;
            if (e.target.checked) add(v); else remove(v);
        });

        function intOrNull(id) { var v = $(id).value.trim(); return v === '' ? null : parseInt(v, 10); }

        $('fs-save').addEventListener('click', function () {
            var btn = this;
            btn.disabled = true;
            post(root.dataset.saveUrl, {
                lab: lab, expectedVersion: version, method: $('fs-method').value, lookbackDate: $('fs-date').value,
                lookbackWeeks: intOrNull('fs-weeks'), minPayments: intOrNull('fs-min'), lookbackMonths: intOrNull('fs-months'),
                writeOffStatuses: writeOffs, writeOffByReason: $('fs-by-reason').checked
            }).then(function (res) {
                btn.disabled = false;
                if (!res.ok) { failed(res); return; }
                version = res.data.version;
                s = res.data.settings || s;
                writeOffs = (s.writeOffStatuses || []).slice();
                load();
                dirty = false;
                $('fs-dirty').textContent = '';
                $('fs-version').textContent = 'Config version ' + version;
                alertBox('success', 'Saved as version ' + esc(version) + ' of ' + esc(lab) + '\'s configuration. The forecast uses it from its next run.');
            }).catch(function () { btn.disabled = false; alertBox('danger', 'The settings could not be saved (network error).'); });
        });

        window.addEventListener('beforeunload', function (e) { if (dirty) { e.preventDefault(); e.returnValue = ''; } });
        load();
    })();

    // ================================================================ tab 2: payer grouping
    (function () {
        var root = $('fs-grouping');
        if (!root) return;
        var groups = JSON.parse($('fs-groups-json').textContent || '[]');
        var rows = [];            // the list shown: members or suggestions
        var selected = {};        // payerKey -> true
        var view = null;          // { kind: 'group' | 'show' | 'search', value }
        var searchTimer = null, seq = 0;

        function groupName(id) { var g = groups.filter(function (x) { return x.id === id; })[0]; return g ? g.name : ''; }

        function sourceLabel(r) {
            if (r.source === 'Admin') return 'Admin';
            var how = r.source === 'Seed' ? 'Initial grouping' : 'Automatic';
            return how + (r.matchedPhrase ? ' (rule "' + esc(r.matchedPhrase) + '")' : ' (no rule: Other Payers)');
        }

        function render() {
            var term = $('fs-filter').value.trim().toLowerCase();
            var shown = term ? rows.filter(function (r) { return r.payerName.toLowerCase().indexOf(term) >= 0 || (r.groupName || '').toLowerCase().indexOf(term) >= 0; }) : rows;
            var cap = 2000;
            $('fs-col-extra').textContent = view && view.kind === 'search' ? 'Why suggested' : 'Status';
            $('fs-members').querySelector('tbody').innerHTML = shown.slice(0, cap).map(function (r) {
                var status = view && view.kind === 'search'
                    ? '<span class="small">' + esc(r.reason) + '</span>'
                    : (r.isConfirmed ? '<span class="badge bg-success">Checked</span>' : r.isNew ? '<span class="badge bg-info text-dark">New</span>' : '<span class="badge bg-light text-dark border">To check</span>') +
                      (r.firstSeenLab ? ' <span class="small text-muted">first seen: ' + esc(r.firstSeenLab) + '</span>' : '');
                return '<tr><td><input type="checkbox" class="form-check-input" data-key="' + esc(r.payerKey) + '"' + (selected[r.payerKey] ? ' checked' : '') + '></td>' +
                    '<td>' + esc(r.payerName) + '</td><td>' + esc(r.groupName) + (view && view.kind === 'search' && !r.isConfirmed ? ' <span class="badge bg-light text-dark border">to check</span>' : '') + '</td>' +
                    '<td class="small">' + (view && view.kind === 'search' ? esc({ Seed: 'Initial grouping', Auto: 'Automatic', Admin: 'Admin' }[r.source] || r.source) : sourceLabel(r)) + '</td><td>' + status + '</td></tr>';
            }).join('') || '<tr><td colspan="5" class="text-muted small">Nothing to show.</td></tr>';
            $('fs-list-count').textContent = num(shown.length) + ' payer' + (shown.length === 1 ? '' : 's') + (shown.length > cap ? ' (first ' + num(cap) + ' shown: filter to narrow)' : '');
            $('fs-all').checked = shown.length > 0 && shown.slice(0, cap).every(function (r) { return selected[r.payerKey]; });
            counts();
        }

        function counts() {
            var n = Object.keys(selected).length;
            $('fs-selected').textContent = num(n);
            $('fs-move').disabled = n === 0;
            $('fs-confirm').disabled = n === 0;
        }

        function show(newView, title) {
            view = newView;
            selected = {};
            $('fs-list-title').textContent = title;
            $('fs-members').querySelector('tbody').innerHTML = '<tr><td colspan="5" class="small text-muted"><span class="spinner-border spinner-border-sm"></span> Loading…</td></tr>';
            document.querySelectorAll('#fs-groups tr[data-group]').forEach(function (tr) {
                tr.classList.toggle('table-primary', newView.kind === 'group' && parseInt(tr.dataset.group, 10) === newView.value);
            });
            var my = ++seq;
            var url = newView.kind === 'search'
                ? root.dataset.searchUrl + '?q=' + encodeURIComponent(newView.value)
                : root.dataset.membersUrl + '?' + (newView.kind === 'group' ? 'groupId=' + newView.value : 'show=' + newView.value);
            return get(url).then(function (res) {
                if (my !== seq) return;
                if (!res.ok) { failed(res); rows = []; render(); return; }
                rows = newView.kind === 'search' ? (res.data.suggestions || []) : (res.data.members || []);
                if (newView.kind === 'search' && rows.length >= (res.data.limit || 1e9))
                    $('fs-list-title').textContent = title + ' (first ' + num(res.data.limit) + ': type more to narrow)';
                render();
            });
        }

        function reload() { if (view) show(view, $('fs-list-title').textContent); }

        $('fs-groups').addEventListener('click', function (e) {
            var tr = e.target.closest('tr[data-group]');
            if (!tr) return;
            var id = parseInt(tr.dataset.group, 10);
            $('fs-search').value = '';
            $('fs-target').value = String(id);
            show({ kind: 'group', value: id }, groupName(id));
        });
        document.querySelectorAll('#fs-grouping button[data-show]').forEach(function (b) {
            b.addEventListener('click', function () {
                $('fs-search').value = '';
                show({ kind: 'show', value: b.dataset.show }, b.dataset.show === 'new' ? 'New payers grouped automatically' : 'Every payer not checked yet');
            });
        });
        $('fs-search').addEventListener('input', function () {
            var q = this.value.trim();
            clearTimeout(searchTimer);
            if (q.length < 2) return;
            searchTimer = setTimeout(function () { show({ kind: 'search', value: q }, 'Payers matching "' + q + '"'); }, 300);
        });
        $('fs-filter').addEventListener('input', render);

        $('fs-members').addEventListener('change', function (e) {
            if (e.target.id === 'fs-all') {
                var term = $('fs-filter').value.trim().toLowerCase();
                rows.filter(function (r) { return !term || r.payerName.toLowerCase().indexOf(term) >= 0 || (r.groupName || '').toLowerCase().indexOf(term) >= 0; })
                    .slice(0, 2000).forEach(function (r) { if (e.target.checked) selected[r.payerKey] = true; else delete selected[r.payerKey]; });
                render();
                return;
            }
            var key = e.target.getAttribute('data-key');
            if (key == null) return;
            if (e.target.checked) selected[key] = true; else delete selected[key];
            counts();
        });

        function change(url, body, done) {
            post(url, body).then(function (res) {
                if (!res.ok) { failed(res); return; }
                done(res.data);
            }).catch(function () { alertBox('danger', 'The change could not be saved (network error).'); });
        }

        /* Group counts on the left are server-rendered: reload the page (same tab and list) after a change. */
        function reloadPage(message) {
            sessionStorage.setItem('fs-message', message);
            if (view) sessionStorage.setItem('fs-view', JSON.stringify({ view: view, title: $('fs-list-title').textContent }));
            location.href = root.dataset.indexUrl;
        }

        $('fs-move').addEventListener('click', function () {
            var keys = Object.keys(selected);
            var target = parseInt($('fs-target').value, 10);
            if (!confirm('Move ' + keys.length + ' payer' + (keys.length === 1 ? '' : 's') + ' to "' + groupName(target) + '"? They are marked as checked by you, and automatic grouping never changes them again.')) return;
            change(root.dataset.assignUrl, { payerKeys: keys, groupId: target }, function (d) {
                reloadPage(num(d.changed) + ' payer' + (d.changed === 1 ? '' : 's') + ' moved to "' + groupName(target) + '".');
            });
        });
        $('fs-confirm').addEventListener('click', function () {
            var keys = Object.keys(selected);
            change(root.dataset.confirmUrl, { payerKeys: keys }, function (d) {
                reloadPage(num(d.changed) + ' payer' + (d.changed === 1 ? '' : 's') + ' confirmed in their current group' + (d.changed < keys.length ? ' (the others were already checked)' : '') + '.');
            });
        });
        $('fs-group-add').addEventListener('click', function () {
            var name = $('fs-group-name').value.trim();
            if (!name) { alertBox('warning', 'Enter a group name.'); return; }
            change(root.dataset.addUrl, { name: name, description: $('fs-group-desc').value.trim() }, function () {
                reloadPage('Group "' + name + '" added. Search for its payers and move them to it.');
            });
        });
        $('fs-from-lab-btn').addEventListener('click', function () {
            var btn = this, lab = $('fs-from-lab').value;
            btn.disabled = true;
            $('fs-from-lab-result').innerHTML = '<span class="spinner-border spinner-border-sm"></span> Reading ' + esc(lab) + '\'s claims…';
            post(root.dataset.fromLabUrl, { lab: lab, refresh: false }).then(function (res) {
                btn.disabled = false;
                if (!res.ok) { $('fs-from-lab-result').innerHTML = ''; failed(res); return; }
                var added = res.data.added || [];
                if (added.length === 0) { $('fs-from-lab-result').textContent = 'All ' + num(res.data.checkedNames) + ' payer names of ' + lab + ' are already grouped.'; return; }
                reloadPage(num(added.length) + ' new payer' + (added.length === 1 ? '' : 's') + ' of ' + lab + ' grouped automatically (of ' + num(res.data.checkedNames) + ' names). They are listed below for you to check.');
            }).catch(function () { btn.disabled = false; alertBox('danger', 'The lab could not be read (network error).'); });
        });

        // After a reload: the message, then the same list (or the new payers when opened from the notice).
        var msg = sessionStorage.getItem('fs-message');
        var saved = sessionStorage.getItem('fs-view');
        sessionStorage.removeItem('fs-message');
        sessionStorage.removeItem('fs-view');
        if (msg) alertBox('success', esc(msg));
        if (msg && /grouped automatically/.test(msg)) show({ kind: 'show', value: 'new' }, 'New payers grouped automatically');
        else if (saved) { try { var v = JSON.parse(saved); show(v.view, v.title); } catch (e) { /* ignore */ } }
        else if (root.dataset.show === 'new') show({ kind: 'show', value: 'new' }, 'New payers grouped automatically');
    })();
})();
