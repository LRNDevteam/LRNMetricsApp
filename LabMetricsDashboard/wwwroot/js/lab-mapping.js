// Admin > Lab Mapping Manager (Views/LabMapping/Index.cshtml).
(function () {
    'use strict';

    const page = document.getElementById('lm-page');
    if (!page) return;

    const $ = id => document.getElementById(id);
    const typeLabels = Object.fromEntries([...$('lm-type').options].map(o => [o.value, o.text]));
    const statusColors = { Active: 'success', PendingApproval: 'warning', Rejected: 'danger' };
    const modal = new bootstrap.Modal($('lm-modal'));
    const auditPageSize = 50;
    let auditPage = 1;
    let mappingRequest = 0;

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

    // ── Mapping + version history ──────────────────────────────────────────────

    async function loadMapping() {
        const request = ++mappingRequest;
        $('lm-fields').innerHTML = emptyRow(5, 'Loading...');
        $('lm-versions').innerHTML = emptyRow(7, 'Loading...');
        $('lm-active').textContent = '';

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

        $('lm-active').textContent = data.active
            ? `Version ${data.active.versionNo}, saved by ${data.active.createdBy} on ${when(data.active.createdOn)}`
            : 'No active version';

        $('lm-fields').innerHTML = data.fields.map(f => `<tr>
            <td>${f.sqlColumns.length ? f.sqlColumns.map(esc).join('<br>') : '<span class="text-muted">No column of its own</span>'}</td>
            <td class="fw-semibold">${esc(f.sourceHeader)}</td>
            <td>${f.aliases.map(a => `<span class="badge text-bg-light border me-1">${esc(a)}</span>`).join('')}</td>
            <td>${esc(f.dataType)}</td>
            <td>${f.required ? 'Yes' : ''}</td></tr>`).join('') || emptyRow(5, 'This mapping has no columns.');
        filterFields();

        renderVersions(data.versions);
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

        const options = versions.map(v => `<option value="${v.versionId}">Version ${v.versionNo}</option>`).join('');
        $('lm-from').innerHTML = $('lm-to').innerHTML = options;
        if (versions.length > 1) $('lm-from').selectedIndex = 1; // newest against the one before it
        $('lm-compare').classList.toggle('d-none', versions.length < 2);
    }

    function filterFields() {
        const term = $('lm-search').value.trim().toLowerCase();
        const rows = [...$('lm-fields').rows].filter(r => r.cells.length > 1);
        let shown = 0;
        rows.forEach(r => {
            const match = !term || r.textContent.toLowerCase().includes(term);
            r.classList.toggle('d-none', !match);
            if (match) shown++;
        });
        $('lm-count').textContent = term ? `${shown} of ${rows.length} columns` : `${rows.length} columns`;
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
        $('lm-audit-info').textContent = `Page ${auditPage} of ${pages}, ${data.total} entries`;
        $('lm-prev').disabled = auditPage <= 1;
        $('lm-next').disabled = auditPage >= pages;
    }

    // ── Events ─────────────────────────────────────────────────────────────────

    $('lm-lab').addEventListener('change', () => run(loadMapping));
    $('lm-type').addEventListener('change', () => run(loadMapping));
    $('lm-search').addEventListener('input', filterFields);
    $('lm-diff').addEventListener('click', () => run(showDiff));
    $('lm-versions').addEventListener('click', e => {
        const button = e.target.closest('[data-view]');
        if (button) run(() => viewVersion(button.dataset.view));
    });

    $('lm-audit-tab').addEventListener('shown.bs.tab', () => run(loadAudit));
    $('lm-audit-form').addEventListener('submit', e => { e.preventDefault(); auditPage = 1; run(loadAudit); });
    $('lm-prev').addEventListener('click', () => { auditPage--; run(loadAudit); });
    $('lm-next').addEventListener('click', () => { auditPage++; run(loadAudit); });
    $('lm-export').addEventListener('click', () => {
        const params = auditParams();
        params.set('timeZone', Intl.DateTimeFormat().resolvedOptions().timeZone);
        location.href = page.dataset.exportUrl + '?' + params;
    });

    run(loadMapping);
})();
