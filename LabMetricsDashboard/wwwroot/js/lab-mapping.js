// Admin > Lab Mapping Manager (Views/LabMapping/Index.cshtml).
(function () {
    'use strict';

    const page = document.getElementById('lm-page');
    if (!page) return;

    const $ = id => document.getElementById(id);
    const typeLabels = Object.fromEntries([...$('lm-type').options].map(o => [o.value, o.text]));
    const statusColors = { Active: 'success', PendingApproval: 'warning', Rejected: 'danger' };
    const modal = new bootstrap.Modal($('lm-modal'));
    let auditPageSize = 50;
    let auditPage = 1;
    let mappingRequest = 0;

    // ── Paging (Mapping and Version history page in the browser; Audit log pages on the server) ──
    // Rows are hidden, not rebuilt, so values typed in edit mode on other pages are kept.
    const paging = {
        fields: { page: 1, size: 50, rows: [] },
        versions: { page: 1, size: 10, rows: [] }
    };

    function showPage(name, noun) {
        const state = paging[name];
        const rows = state.rows;
        const pages = Math.max(1, Math.ceil(rows.length / state.size));
        state.page = Math.min(Math.max(1, state.page), pages);
        const start = (state.page - 1) * state.size;
        rows.forEach((r, i) => r.classList.toggle('d-none', i < start || i >= start + state.size));
        $(`lm-${name}-info`).textContent = rows.length
            ? `Showing ${start + 1}–${Math.min(start + state.size, rows.length)} of ${rows.length} ${noun}` : '';
        window.renderTablePager($(`lm-${name}-pager`), state.page, pages, p => {
            state.page = p;
            showPage(name, noun);
            if (name === 'fields' && editing) checkEdits();   // keeps "first on page N" current
        });
        $(`lm-${name}-wrap`).scrollTop = 0;
    }

    /** The page of the mapping table a row is on, or 0 when the search hides it. */
    const fieldPageOf = row => {
        const at = paging.fields.rows.indexOf(row);
        return at < 0 ? 0 : Math.floor(at / paging.fields.size) + 1;
    };

    const esc = v => String(v ?? '').replace(/[&<>"']/g, c => '&#' + c.charCodeAt(0) + ';');
    const when = v => v ? new Date(v).toLocaleString() : '';
    const emptyRow = (columns, text) => `<tr><td colspan="${columns}" class="text-center text-muted py-4">${esc(text)}</td></tr>`;
    const statusBadge = s => `<span class="badge text-bg-${statusColors[s] || 'secondary'}">${esc(s === 'PendingApproval' ? 'Pending approval' : s)}</span>`;

    function showError(message) {
        $('lm-error').textContent = message || '';
        $('lm-error').classList.toggle('d-none', !message);
    }

    async function getJson(url, params) {
        const response = await fetch(url + '?' + new URLSearchParams(params), { headers: { Accept: 'application/json' } });
        // A signed-out or refused request is redirected to the login page, which is not JSON.
        if (!(response.headers.get('content-type') || '').includes('json'))
            throw new Error(response.redirected ? 'You are signed out or no longer have access. Reload the page.' : 'The request failed. Try again.');
        const body = await response.json();
        if (!response.ok) throw new Error(body.message || 'The request failed. Try again.');
        return body;
    }

    async function run(action) {
        showError('');
        try { await action(); } catch (e) { showError(e.message); }
    }

    async function postJson(url, body) {
        const response = await fetch(url, {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                Accept: 'application/json',
                RequestVerificationToken: page.querySelector('input[name="__RequestVerificationToken"]').value
            },
            body: JSON.stringify(body)
        });
        if (!(response.headers.get('content-type') || '').includes('json'))
            throw new Error(response.redirected ? 'You are signed out or no longer have access. Reload the page.' : 'The request failed. Try again.');
        const result = await response.json();
        if (!response.ok) {
            let message = result.message || 'The request failed. Try again.';
            if (result.modifiedBy) message += ` Last changed by ${result.modifiedBy} on ${when(result.modifiedOn)}.`;
            if (result.errors && result.errors.length) message += ' ' + result.errors.join(' ');
            throw new Error(message);
        }
        return result;
    }

    // ── Mapping + version history ──────────────────────────────────────────────

    let current = null;   // the loaded mapping
    let editing = false;

    const isLis = () => $('lm-type').value === 'LIS';
    const splitAliases = text => text.split('|').map(a => a.trim()).filter(Boolean);
    // The worker's header comparison: letters and digits only, ignoring case.
    const norm = v => String(v ?? '').toLowerCase().replace(/[^a-z0-9]+/g, '');

    async function loadMapping() {
        const request = ++mappingRequest;
        current = null;
        setEditing(false);
        $('lm-fields').innerHTML = emptyRow(5, 'Loading...');
        $('lm-versions').innerHTML = emptyRow(7, 'Loading...');
        $('lm-active').textContent = '';
        paging.fields.rows = [];
        paging.versions.rows = [];
        showPage('fields', 'columns');
        showPage('versions', 'versions');

        let data;
        try {
            data = await getJson(page.dataset.mappingUrl, { labId: $('lm-lab').value, schemaType: $('lm-type').value });
        } catch (e) {
            if (request !== mappingRequest) return;
            $('lm-fields').innerHTML = emptyRow(5, 'Not loaded.');
            $('lm-versions').innerHTML = emptyRow(7, 'Not loaded.');
            throw e;
        }
        if (request !== mappingRequest) return; // another lab was picked while this one loaded

        current = data;
        paging.fields.page = 1;
        $('lm-active').textContent = data.active
            ? `Version ${data.active.versionNo}, saved by ${data.active.createdBy} on ${when(data.active.createdOn)}`
            : 'No active version';

        renderFields();
        renderVersions(data.versions);
    }

    function renderFields() {
        const fields = current ? current.fields : [];
        $('lm-fields').innerHTML = fields.map((f, i) => `<tr data-i="${i}">
            <td>${f.sqlColumns.length ? f.sqlColumns.map(esc).join('<br>') : '<span class="text-muted">No column of its own</span>'}</td>
            ${editing ? `
            <td><input class="form-control form-control-sm fw-semibold" data-f="header" value="${esc(f.sourceHeader)}" aria-label="Excel column for ${esc(f.key)}" />
                <div class="small text-muted d-none" data-hint></div><div class="invalid-feedback" data-problem></div></td>
            <td><input class="form-control form-control-sm" data-f="aliases" value="${esc(f.aliases.join(' | '))}" placeholder="None" aria-label="Also accepted as, for ${esc(f.key)}" /></td>
            <td><select class="form-select form-select-sm" data-f="dataType" aria-label="Data type of ${esc(f.key)}">${dataTypeOptions(f.dataType)}</select></td>
            <td class="text-center"><input class="form-check-input" type="checkbox" data-f="required" ${f.required ? 'checked' : ''} aria-label="${esc(f.key)} is required" /></td>`
            : `
            <td class="fw-semibold">${esc(f.sourceHeader)}</td>
            <td>${f.aliases.map(a => `<span class="badge text-bg-light border me-1">${esc(a)}</span>`).join('')}</td>
            <td>${esc(f.dataType)}</td>
            <td>${f.required ? 'Yes' : ''}</td>`}</tr>`).join('') || emptyRow(5, 'This mapping has no columns.');
        filterFields(true);   // switching edit mode on or off stays on the same page
        updateEditButtons();
    }

    function dataTypeOptions(selected) {
        const types = [...current.dataTypes];
        if (selected && !types.includes(selected)) types.unshift(selected);
        if (!selected) types.unshift('');
        return types.map(t => `<option value="${esc(t)}" ${t === selected ? 'selected' : ''}>${esc(t || '(not set)')}</option>`).join('');
    }

    // ── Editing ────────────────────────────────────────────────────────────────

    function setEditing(on) {
        editing = on;
        $('lm-edit-help').classList.toggle('d-none', !on);
        $('lm-alias-help').classList.toggle('d-none', isLis());
        $('lm-lab').disabled = $('lm-type').disabled = on;
        if (current) renderFields(); else updateEditButtons();
    }

    function updateEditButtons() {
        const needsApproval = page.dataset.needsApproval === 'true';
        const blocked = !current || !current.active
            ? 'There is no active version to edit.'
            : current.pending && needsApproval
                ? `Version ${current.pending.versionNo} is waiting for approval, so another change cannot be sent yet.`
                : '';
        $('lm-edit').classList.toggle('d-none', editing || !current);
        $('lm-edit').disabled = !!blocked;
        $('lm-edit-note').classList.remove('text-danger');
        $('lm-edit-note').textContent = editing ? '' : blocked
            || (current && current.pending ? `Version ${current.pending.versionNo} is waiting for approval.` : '');
        $('lm-cancel').classList.toggle('d-none', !editing);
        $('lm-review').classList.toggle('d-none', !editing);
        if (editing) checkEdits();
    }

    /** The rows the user changed, as the server expects them. */
    function editedFields() {
        return [...$('lm-fields').querySelectorAll('tr[data-i]')].map(row => {
            const f = current.fields[+row.dataset.i];
            const edit = {
                key: f.key,
                sourceHeader: row.querySelector('[data-f="header"]').value.trim(),
                aliases: splitAliases(row.querySelector('[data-f="aliases"]').value),
                dataType: row.querySelector('[data-f="dataType"]').value,
                required: row.querySelector('[data-f="required"]').checked
            };
            const changed = edit.sourceHeader !== f.sourceHeader.trim()
                || edit.aliases.join('|') !== f.aliases.map(a => a.trim()).filter(Boolean).join('|')
                || edit.dataType !== f.dataType
                || edit.required !== f.required;
            return { row, field: f, edit, changed };
        });
    }

    /** Mirrors the server's checks so problems show while typing; the server checks again on save. */
    function checkEdits() {
        const rows = editedFields();
        const headersOf = (header, aliases) => [...new Set([header, ...aliases].map(norm).filter(Boolean))];
        const owners = list => {
            const map = new Map();
            list.forEach(({ key, headers }) => headers.forEach(h => map.set(h, [...(map.get(h) || []), key])));
            return map;
        };
        const before = owners(rows.map(r => ({ key: r.field.key, headers: headersOf(r.field.sourceHeader, r.field.aliases) })));
        const after = owners(rows.map(r => ({
            key: r.field.key,
            headers: headersOf(r.edit.sourceHeader, isLis() ? r.edit.aliases : [r.field.sourceHeader, ...r.edit.aliases])
        })));

        let problems = 0;
        let firstProblemPage = 0;
        rows.forEach(({ row, field, edit, changed }) => {
            let problem = '';
            if (!edit.sourceHeader) problem = 'The Excel column cannot be blank.';
            else {
                const clash = headersOf(edit.sourceHeader, edit.aliases)
                    .map(h => ({ h, keys: (after.get(h) || []).filter(k => k !== field.key) }))
                    .find(c => c.keys.length && !((before.get(c.h) || []).length > 1));
                if (clash) problem = `Already used by ${clash.keys.join(', ')}.`;
            }
            const input = row.querySelector('[data-f="header"]');
            input.classList.toggle('is-invalid', !!problem);
            row.querySelector('[data-problem]').textContent = problem;
            if (problem) {
                problems++;
                if (!firstProblemPage) firstProblemPage = fieldPageOf(row) || -1;
            }

            const renamed = !isLis() && edit.sourceHeader && norm(edit.sourceHeader) !== norm(field.sourceHeader);
            const hint = row.querySelector('[data-hint]');
            hint.textContent = renamed ? `Saved as an accepted header; the column keeps the name "${field.sourceHeader}".` : '';
            hint.classList.toggle('d-none', !renamed);
            row.classList.toggle('table-warning', changed);
        });

        const changedCount = rows.filter(r => r.changed).length;
        $('lm-review').disabled = changedCount === 0 || problems > 0;
        // A problem can sit on another page (or be hidden by the search): say where.
        const where = firstProblemPage === -1 ? ' (hidden by the search)'
            : firstProblemPage && firstProblemPage !== paging.fields.page ? ` (first on page ${firstProblemPage})` : '';
        $('lm-edit-note').textContent = problems ? `${problems} problem(s) to fix${where}`
            : changedCount ? `${changedCount} column(s) changed` : 'No changes yet';
        $('lm-edit-note').classList.toggle('text-danger', problems > 0);
        return rows;
    }

    function isDirty() {
        return editing && editedFields().some(r => r.changed);
    }

    function saveBody(reason) {
        return {
            labId: +$('lm-lab').value,
            schemaType: $('lm-type').value,
            baseVersionId: current.active.versionId,
            rowVersion: current.rowVersion,
            changeReason: reason,
            fields: editedFields().filter(r => r.changed).map(r => r.edit)
        };
    }

    const saveModal = new bootstrap.Modal($('lm-save-modal'));

    async function review() {
        const result = await postJson(page.dataset.previewUrl, saveBody(''));
        const list = (items, css, title) => items.length
            ? `<div class="alert alert-${css} py-2"><b>${title}</b><ul class="mb-0">${items.map(i => `<li>${esc(i)}</li>`).join('')}</ul></div>` : '';
        $('lm-save-problems').innerHTML = list(result.errors, 'danger', 'These must be fixed before saving:')
            + list(result.warnings, 'warning', 'Please check:');
        $('lm-save-changes').innerHTML = result.changes.map(c => `<tr><td>${esc(c.fieldKey)}</td><td>${esc(c.action)}</td><td>${esc(c.propertyName)}</td>
            <td class="${c.oldValue == null ? '' : 'table-danger'}">${esc(c.oldValue)}</td>
            <td class="${c.newValue == null ? '' : 'table-success'}">${esc(c.newValue)}</td></tr>`).join('')
            || emptyRow(5, 'Nothing has changed.');
        $('lm-save-note').textContent = result.needsApproval
            ? 'Your change will be saved as a new version and sent to a Super Admin for approval. The current version stays in use until then.'
            : 'Your change will be saved as a new version and become the active one. The current version is kept in the history.';
        $('lm-save').disabled = result.errors.length > 0 || result.changes.length === 0;
        $('lm-reason').classList.remove('is-invalid');
        saveModal.show();
    }

    async function save() {
        const reason = $('lm-reason').value.trim();
        if (!reason) {
            $('lm-reason').classList.add('is-invalid');
            $('lm-reason').focus();
            return;
        }
        $('lm-save').disabled = true;
        try {
            const result = await postJson(page.dataset.saveUrl, saveBody(reason));
            saveModal.hide();
            $('lm-reason').value = '';
            await loadMapping();
            $('lm-saved').textContent = result.status === 'Active'
                ? `Saved as version ${result.versionNo}. It is now the active version.`
                : `Saved as version ${result.versionNo} and sent for approval.`;
            $('lm-saved').classList.remove('d-none');
        } catch (e) {
            saveModal.hide();
            throw e;
        } finally {
            $('lm-save').disabled = false;
        }
    }

    function confirmDiscard() {
        return !isDirty() || confirm('Discard your unsaved changes to this mapping?');
    }

    function renderVersions(versions) {
        $('lm-versions').innerHTML = versions.map(v => `<tr>
            <td>${v.versionNo}</td>
            <td>${statusBadge(v.status)}</td>
            <td>${esc(v.createdBy)}</td>
            <td class="text-nowrap">${when(v.createdOn)}</td>
            <td>${esc(v.changeReason)}${v.reviewComment ? `<div class="small text-muted">Review: ${esc(v.reviewComment)}</div>` : ''}</td>
            <td>${esc(v.approvedBy)}${v.approvedOn ? `<div class="small text-muted">${when(v.approvedOn)}</div>` : ''}</td>
            <td><button class="btn btn-sm btn-outline-secondary" type="button" data-view="${v.versionId}">View JSON</button></td></tr>`).join('')
            || emptyRow(7, 'No versions yet.');
        paging.versions.page = 1;
        paging.versions.rows = [...$('lm-versions').rows].filter(r => r.cells.length > 1);
        showPage('versions', 'versions');

        const options = versions.map(v => `<option value="${v.versionId}">Version ${v.versionNo}</option>`).join('');
        $('lm-from').innerHTML = $('lm-to').innerHTML = options;
        if (versions.length > 1) $('lm-from').selectedIndex = 1; // newest against the one before it
        $('lm-compare').classList.toggle('d-none', versions.length < 2);
    }

    function filterFields(keepPage) {
        if (keepPage !== true) paging.fields.page = 1;
        const term = $('lm-search').value.trim().toLowerCase();
        const rows = [...$('lm-fields').rows].filter(r => r.cells.length > 1);
        const matched = rows.filter(r => {
            const text = r.textContent + ' ' + [...r.querySelectorAll('input:not([type="checkbox"])')].map(i => i.value).join(' ');
            const match = !term || text.toLowerCase().includes(term);
            if (!match) r.classList.add('d-none');
            return match;
        });
        paging.fields.rows = matched;
        showPage('fields', 'columns');
        $('lm-count').textContent = term ? `${matched.length} of ${rows.length} columns` : `${rows.length} columns`;
    }

    async function viewVersion(id) {
        const version = await getJson(page.dataset.versionUrl, { id });
        $('lm-modal-title').textContent = `Version ${version.versionNo}`;
        const pre = document.createElement('pre');
        pre.className = 'small mb-0';
        pre.textContent = JSON.stringify(JSON.parse(version.mappingJson), null, 2);
        $('lm-modal-body').replaceChildren(pre);
        modal.show();
    }

    async function showDiff() {
        const from = $('lm-from'), to = $('lm-to');
        const changes = await getJson(page.dataset.diffUrl, { fromId: from.value, toId: to.value });
        const names = [from, to].map(s => s.selectedOptions[0].text);
        $('lm-modal-title').textContent = `${names[0]} compared with ${names[1].toLowerCase()}`;
        $('lm-modal-body').innerHTML = `<table class="table table-sm table-bordered align-middle mb-0">
            <thead class="table-light"><tr><th>Column</th><th>Change</th><th>Property</th><th>${esc(names[0])}</th><th>${esc(names[1])}</th></tr></thead>
            <tbody>${changes.map(c => `<tr><td>${esc(c.fieldKey)}</td><td>${esc(c.action)}</td><td>${esc(c.propertyName)}</td>
                <td class="${c.oldValue == null ? '' : 'table-danger'}">${esc(c.oldValue)}</td>
                <td class="${c.newValue == null ? '' : 'table-success'}">${esc(c.newValue)}</td></tr>`).join('')
                || emptyRow(5, 'These versions are the same.')}</tbody></table>`;
        modal.show();
    }

    // ── Audit log ──────────────────────────────────────────────────────────────

    function auditParams() {
        const params = new URLSearchParams(new FormData($('lm-audit-form')));
        // Dates are the user's own days; the server works in UTC.
        const midnight = (value, addDays) => {
            const [y, m, d] = value.split('-').map(Number);
            return new Date(y, m - 1, d + addDays).toISOString();
        };
        if ($('lm-a-from').value) params.set('fromUtc', midnight($('lm-a-from').value, 0));
        if ($('lm-a-to').value) params.set('toUtc', midnight($('lm-a-to').value, 1));
        return params;
    }

    async function loadAudit() {
        const params = auditParams();
        params.set('page', auditPage);
        params.set('pageSize', auditPageSize);
        const data = await getJson(page.dataset.auditUrl, params);
        const pages = Math.max(1, Math.ceil(data.total / auditPageSize));

        $('lm-audit').innerHTML = data.rows.map(a => `<tr>
            <td class="text-nowrap">${when(a.changedOn)}</td><td>${esc(a.labName)}</td><td>${esc(typeLabels[a.schemaType])}</td>
            <td>${a.versionNo}</td><td>${esc(a.action)}</td><td>${esc(a.fieldKey)}</td><td>${esc(a.propertyName)}</td>
            <td>${esc(a.oldValue)}</td><td>${esc(a.newValue)}</td><td>${esc(a.changedBy)}</td></tr>`).join('')
            || emptyRow(10, 'No changes match these filters.');
        const first = (auditPage - 1) * auditPageSize;
        $('lm-audit-info').textContent = data.total
            ? `Showing ${first + 1}–${Math.min(first + auditPageSize, data.total)} of ${data.total} entries` : '';
        window.renderTablePager($('lm-audit-pager'), auditPage, pages, p => {
            auditPage = p;
            run(loadAudit);
        });
        $('lm-audit-wrap').scrollTop = 0;
    }

    // ── Events ─────────────────────────────────────────────────────────────────

    $('lm-lab').addEventListener('change', () => run(loadMapping));
    $('lm-type').addEventListener('change', () => run(loadMapping));
    $('lm-search').addEventListener('input', () => { filterFields(); if (editing) checkEdits(); });

    $('lm-edit').addEventListener('click', () => { $('lm-saved').classList.add('d-none'); setEditing(true); });
    $('lm-cancel').addEventListener('click', () => { if (confirmDiscard()) setEditing(false); });
    $('lm-fields').addEventListener('input', () => { if (editing) checkEdits(); });
    $('lm-fields').addEventListener('change', () => { if (editing) checkEdits(); });
    $('lm-review').addEventListener('click', () => run(review));
    $('lm-save').addEventListener('click', () => run(save));
    $('lm-reason').addEventListener('input', () => $('lm-reason').classList.remove('is-invalid'));
    window.addEventListener('beforeunload', e => { if (isDirty()) e.preventDefault(); });
    $('lm-diff').addEventListener('click', () => run(showDiff));
    $('lm-versions').addEventListener('click', e => {
        const button = e.target.closest('[data-view]');
        if (button) run(() => viewVersion(button.dataset.view));
    });

    $('lm-audit-tab').addEventListener('shown.bs.tab', () => run(loadAudit));
    $('lm-audit-form').addEventListener('submit', e => { e.preventDefault(); auditPage = 1; run(loadAudit); });
    $('lm-audit-size').addEventListener('change', e => {
        auditPageSize = Number(e.target.value) || 50;
        auditPage = 1;
        run(loadAudit);
    });
    $('lm-fields-size').addEventListener('change', e => {
        paging.fields.size = Number(e.target.value) || 50;
        paging.fields.page = 1;
        showPage('fields', 'columns');
        if (editing) checkEdits();
    });
    $('lm-versions-size').addEventListener('change', e => {
        paging.versions.size = Number(e.target.value) || 10;
        paging.versions.page = 1;
        showPage('versions', 'versions');
    });
    $('lm-export').addEventListener('click', () => {
        const params = auditParams();
        params.set('timeZone', Intl.DateTimeFormat().resolvedOptions().timeZone);
        location.href = page.dataset.exportUrl + '?' + params;
    });

    run(loadMapping);
})();
