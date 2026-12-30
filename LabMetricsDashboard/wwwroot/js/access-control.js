// Admin > Access Control (Views/Admin/AccessControl.cshtml).
// One role at a time. `access` holds the three tabs as edited; `saved` holds each tab as last saved, so a
// tab is "dirty" when the two differ. Settings maps: no entry = Default, "1" = on, "0" = off.
(function () {
    'use strict';

    const page = document.getElementById('acPage');
    if (!page) return;

    const $ = id => document.getElementById(id);
    const all = (selector, root) => [...(root || document).querySelectorAll(selector)];
    const esc = v => String(v ?? '').replace(/[&<>"']/g, c => '&#' + c.charCodeAt(0) + ';');

    const TABS = { menus: 'Menu Mapping', features: 'Other Screen Access', reports: 'Report Visibility' };
    const ENABLE = [['', 'Default'], ['1', 'Enabled'], ['0', 'Disabled']];
    const SHOW = [['', 'Default'], ['1', 'Visible'], ['0', 'Hidden']];
    const ALLOW = [['', 'Default'], ['1', 'Allow'], ['0', 'Deny']];
    // AR Workbench options are read only for roles with this name, and there "no setting" means off.
    const AR_ROLE = 'ar workbench - ', AR_KEY = 'ARWorkbench.';

    // Key Insights quick settings: the panel itself, then every action (with the exceptions in `allow`).
    const PRESETS = [
        { id: '', label: 'Default', view: '', rest: '' },
        { id: 'full', label: 'Full access', view: '1', rest: '1' },
        { id: 'add', label: 'View + add insights', view: '1', rest: '0', allow: ['Add'] },
        { id: 'import', label: 'View + import', view: '1', rest: '0', allow: ['Import', 'Template'] },
        { id: 'view', label: 'View only', view: '1', rest: '0' },
        { id: 'hidden', label: 'Hidden', view: '0', rest: '0' }
    ];

    let roles = [], menuItems = [], features = [], reportPages = [];
    let role = null, access = null, saved = null;
    let reportPage = null, tab = 'menus', saving = false, loadNo = 0, nextRole = null;

    // ── Requests ───────────────────────────────────────────────────────────────

    async function request(url, body) {
        const response = await fetch(url, body && {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                'RequestVerificationToken': document.querySelector('input[name="__RequestVerificationToken"]').value
            },
            body: JSON.stringify(body)
        });
        let data = null;
        try { data = await response.json(); } catch { /* not JSON: a login page or a server error */ }
        if (!response.ok || data === null) {
            const error = new Error((data && data.message)
                || (response.redirected ? 'You are signed out. Reload the page and sign in again.' : 'The request failed. Try again.'));
            error.saved = (data && data.saved) || [];
            throw error;
        }
        return data;
    }

    function showAlert(message) {
        $('acAlert').textContent = message || '';
        $('acAlert').classList.toggle('d-none', !message);
    }

    function setStatus(message, kind) {
        $('acStatus').textContent = message;
        $('acStatus').className = 'ac-status' + (kind ? ' ac-' + kind : '');
    }

    // ── State ──────────────────────────────────────────────────────────────────

    const snapshot = name => JSON.stringify([...access[name]].sort((a, b) => String(a) < String(b) ? -1 : 1));
    const isDirty = name => !!access && snapshot(name) !== saved[name];
    const dirtyTabs = () => Object.keys(TABS).filter(isDirty);
    const valueOf = (name, key) => access[name].get(key) ?? '';
    const isArRole = () => role.roleName.toLowerCase().startsWith(AR_ROLE);
    const roleKey = () => role.roleName.replace(/ /g, '').toUpperCase();

    function setValue(name, key, value) {
        if (value === '') access[name].delete(key); else access[name].set(key, value);
    }

    function setAccess(menuIds, settings) {
        const isReport = s => s.featureKey.startsWith('Report.');
        const toMap = list => new Map(list.map(s => [s.featureKey, s.isEnabled ? '1' : '0']));
        access = {
            menus: new Set(menuIds),
            features: toMap(settings.filter(s => !isReport(s) && (s.isEnabled || !s.featureKey.startsWith(AR_KEY)))),
            reports: toMap(settings.filter(isReport))
        };
        saved = Object.fromEntries(Object.keys(TABS).map(name => [name, snapshot(name)]));
    }

    // ── Roles ──────────────────────────────────────────────────────────────────

    const ROLE_PAGE_SIZE = 15;
    let rolePage = 1;

    /** showChosen: turn to the page holding the chosen role (on load from a link, or after picking one). */
    function renderRoles(showChosen) {
        const term = $('acRoleSearch').value.trim().toLowerCase();
        const found = roles.filter(r => r.roleName.toLowerCase().includes(term));
        const pages = Math.max(1, Math.ceil(found.length / ROLE_PAGE_SIZE));
        if (showChosen === true && role) {
            const at = found.findIndex(r => r.roleId === role.roleId);
            if (at >= 0) rolePage = Math.floor(at / ROLE_PAGE_SIZE) + 1;
        }
        rolePage = Math.min(Math.max(1, rolePage), pages);
        const start = (rolePage - 1) * ROLE_PAGE_SIZE;

        $('acRoles').innerHTML = found.slice(start, start + ROLE_PAGE_SIZE).map(r =>
            `<button type="button" class="ac-role${role && r.roleId === role.roleId ? ' active' : ''}" data-role="${r.roleId}"
                ${role && r.roleId === role.roleId ? 'aria-current="true"' : ''}>${esc(r.roleName)}</button>`).join('')
            || '<div class="text-secondary small p-3">No roles found.</div>';

        $('acRolesFoot').classList.toggle('d-none', found.length === 0);
        $('acRolePageInfo').textContent = found.length
            ? `${start + 1}–${Math.min(start + ROLE_PAGE_SIZE, found.length)} of ${found.length} roles` : '';
        window.renderTablePager($('acRolePager'), rolePage, pages, p => {
            rolePage = p;
            renderRoles();
            $('acRoles').scrollTop = 0;
        }, { compact: true });
    }

    function pickRole(id) {
        const next = roles.find(r => r.roleId === id);
        if (!next || saving || (role && access && role.roleId === id)) return;
        if (dirtyTabs().length) {
            nextRole = next;
            $('acLeaveRole').textContent = role.roleName;
            bootstrap.Modal.getOrCreateInstance($('acLeave')).show();
            return;
        }
        loadRole(next);
    }

    async function loadRole(next) {
        const load = ++loadNo;
        role = next;
        access = null;
        showAlert('');
        renderRoles(true);
        $('acEditor').classList.add('d-none');
        $('acEmpty').classList.remove('d-none');
        $('acEmptyText').textContent = 'Loading...';
        try {
            const [menuIds, settings] = await Promise.all([
                request(page.dataset.roleMenusUrl + '?roleId=' + next.roleId),
                request(page.dataset.roleFeaturesUrl + '?roleId=' + next.roleId)
            ]);
            if (load !== loadNo) return; // another role was picked meanwhile
            setAccess(menuIds, settings);
        } catch (e) {
            if (load !== loadNo) return;
            $('acEmptyText').textContent = 'This role could not be loaded. Choose it again to retry.';
            showAlert(e.message);
            return;
        }
        $('acRoleName').textContent = role.roleName;
        $('acAdminNote').classList.toggle('d-none', !['ADMIN', 'SUPERADMIN', 'LRNADMIN'].includes(roleKey()));
        $('acLabUserNote').classList.toggle('d-none', roleKey() !== 'LABUSER');
        renderFeatures();
        setStatus('');
        refresh();
        $('acEmpty').classList.add('d-none');
        $('acEditor').classList.remove('d-none');
        document.querySelector('.ac-body').scrollTop = 0;
        rememberPlace();
    }

    function rememberPlace() {
        const params = new URLSearchParams({ tab });
        if (role) params.set('role', role.roleId);
        history.replaceState(null, '', location.pathname + '?' + params);
    }

    // ── Rendering (once per role or page; refresh() then keeps the inputs in step with `access`) ──

    const childrenOf = id => menuItems.filter(m => m.parentMenuItemId === id);

    function renderMenus() {
        const box = m => `<label><input class="form-check-input" type="checkbox" data-menu="${m.menuItemId}">
            <i class="bi ${esc(m.iconClass || 'bi-app')}"></i><span>${esc(m.menuName)}</span>
            ${m.isDisabled ? '<span class="badge text-bg-light border">Disabled</span>' : ''}</label>`;
        $('acMenuGrid').innerHTML = childrenOf(null).map(parent => {
            const children = childrenOf(parent.menuItemId);
            return `<div class="ac-menu" data-group="${parent.menuItemId}">
                <div class="ac-menu-head">${box(parent)}
                    ${children.length ? `<span class="ac-count" data-group-count="${parent.menuItemId}"></span>
                        <button type="button" class="btn btn-link btn-sm p-0" data-group-all="${parent.menuItemId}"></button>` : ''}</div>
                ${children.map(c => `<div class="ac-menu-item">${box(c)}</div>`).join('')}</div>`;
        }).join('') || '<div class="text-secondary">No menus are defined yet.</div>';
    }

    function choice(name, key, options, label) {
        return `<div class="btn-group ac-seg" role="group" aria-label="${esc(label)}">` + options.map(([value, text]) => {
            const id = esc('ac-' + key + '-' + (value || 'd'));
            return `<input type="radio" class="btn-check" name="${esc('ac-' + key)}" id="${id}" value="${value}" data-set="${name}" data-key="${esc(key)}">
                <label class="btn" for="${id}">${text}</label>`;
        }).join('') + '</div>';
    }

    const row = (title, hint, control, attributes) => `<div class="ac-row" ${attributes || ''}>
        <div>${esc(title)}${hint ? `<div class="ac-hint">${esc(hint)}</div>` : ''}</div>${control}</div>`;

    function renderFeatures() {
        const isAr = f => f.featureKey.startsWith(AR_KEY);
        const screens = features.filter(f => !isAr(f)).map(f =>
            row(f.displayName, f.description, choice('features', f.featureKey, ENABLE, f.displayName))).join('');
        const workbench = features.filter(isAr).map(f =>
            row(f.displayName.replace(/^AR Workbench: ./, s => s.slice(-1).toUpperCase()), f.description,
                `<div class="form-switch"><input class="form-check-input" type="checkbox" role="switch" data-set="features"
                    data-key="${esc(f.featureKey)}" aria-label="${esc(f.displayName)}"></div>`)).join('');

        $('acFeatures').innerHTML =
            (isArRole() ? `<div class="ac-group"><div class="ac-group-head">AR Workbench</div>${workbench}</div>` : '') +
            `<div class="ac-group"><div class="ac-group-head"><div>Icons and shortcuts
                <div class="ac-group-note"><strong>Default</strong> follows the role's access to the screen behind it.
                <strong>Enabled</strong> also lets the role open that screen, which turns on any other shortcut to it left on Default.</div></div></div>${screens}</div>`;
    }

    function renderReportPage() {
        $('acReportPages').innerHTML = reportPages.map(p =>
            `<button type="button" class="ac-report-page${p === reportPage ? ' active' : ''}" data-report="${esc(p.key)}"
                aria-pressed="${p === reportPage}">${esc(p.displayName)} <span class="ac-count" data-report-count="${esc(p.key)}"></span></button>`).join('');

        const p = reportPage;
        if (!p) return;
        $('acReportBody').innerHTML = `<div class="ac-report-cols">
            <div class="ac-group">
                <div class="ac-group-head"><span><i class="bi bi-window-stack me-2"></i>Tabs</span>
                    <span><button type="button" class="btn btn-link btn-sm p-0 me-3" data-tabs-all="1">All visible</button>
                    <button type="button" class="btn btn-link btn-sm p-0" data-tabs-all="">All default</button></span></div>
                ${p.tabs.map(t => row(t.displayName, t.note, choice('reports', t.viewKey, SHOW, t.displayName))).join('')}
            </div>
            <div class="ac-group">
                <div class="ac-group-head"><span><i class="bi bi-lightbulb me-2"></i>Key Insights: ${esc(p.keyInsightsLabel)}</span>
                    <select class="form-select form-select-sm w-auto" id="acPreset" aria-label="Key Insights quick setting">
                        ${presets().map(x => `<option value="${x.id}">${x.label}</option>`).join('')}<option value="custom">Custom</option></select></div>
                ${row('See Key Insights', 'Hidden removes the whole panel.', choice('reports', p.keyInsightsViewKey, SHOW, 'See Key Insights'))}
                ${p.keyInsightActions.map(a => row(a.displayName, a.description, choice('reports', a.featureKey, ALLOW, a.displayName), 'data-insight-action')).join('')}
            </div></div>`;
    }

    // ── Key Insights quick settings ────────────────────────────────────────────

    const presets = () => PRESETS.filter(x => !x.allow || reportPage.keyInsightActions.some(a => a.action === x.allow[0]));

    /** The settings a quick setting stands for on the open page: [key, value] pairs. */
    const presetValues = x => [[reportPage.keyInsightsViewKey, x.view],
        ...reportPage.keyInsightActions.map(a => [a.featureKey, x.allow && x.allow.includes(a.action) ? '1' : x.rest])];

    const currentPreset = () =>
        (presets().find(x => presetValues(x).every(([key, value]) => valueOf('reports', key) === value)) || { id: 'custom' }).id;

    // ── Keep the screen in step with `access` ──────────────────────────────────

    function refresh() {
        all('[data-menu]').forEach(c => { c.checked = access.menus.has(+c.dataset.menu); });
        all('[data-group-count]').forEach(el => {
            const children = childrenOf(+el.dataset.groupCount);
            const on = children.filter(c => access.menus.has(c.menuItemId)).length;
            el.textContent = `${on} of ${children.length}`;
            document.querySelector(`[data-group-all="${el.dataset.groupCount}"]`).textContent = on === children.length ? 'None' : 'All';
        });

        all('[data-set]').forEach(el => {
            const value = valueOf(el.dataset.set, el.dataset.key);
            el.checked = el.type === 'radio' ? el.value === value : value === '1';
        });

        if (reportPage) {
            $('acPreset').value = currentPreset();
            const hidden = valueOf('reports', reportPage.keyInsightsViewKey) === '0';
            all('[data-insight-action]').forEach(r => r.classList.toggle('ac-off', hidden));
        }
        all('[data-report-count]').forEach(el => {
            const prefix = 'Report.' + el.dataset.reportCount + '.';
            el.textContent = [...access.reports.keys()].filter(k => k.startsWith(prefix)).length || '';
        });

        const count = name => document.querySelector(`[data-count="${name}"]`);
        count('menus').textContent = menuItems.filter(m => access.menus.has(m.menuItemId)).length;
        count('features').textContent = [...access.features.keys()].filter(k => isArRole() || !k.startsWith(AR_KEY)).length || '';
        count('reports').textContent = access.reports.size || '';
        refreshSave();
    }

    function refreshSave() {
        const dirty = dirtyTabs();
        all('.ac-tabs [data-tab]').forEach(b => b.classList.toggle('ac-dirty', dirty.includes(b.dataset.tab)));
        $('acSaveTab').textContent = 'Save ' + TABS[tab];
        $('acSaveTab').disabled = saving || !dirty.includes(tab);
        $('acSaveAll').disabled = $('acDiscard').disabled = saving || !dirty.length;
    }

    function changed() {
        refresh();
        const dirty = dirtyTabs();
        setStatus(dirty.length ? 'Unsaved changes: ' + dirty.map(name => TABS[name]).join(', ') : '');
    }

    // ── Save ───────────────────────────────────────────────────────────────────

    /** Saves the given tabs; true when all of them were saved. */
    async function save(names) {
        if (saving || !names.length) return false;
        const settings = name => [...access[name]].map(([featureKey, value]) => ({ featureKey, isEnabled: value === '1' }));
        const sent = Object.fromEntries(names.map(name => [name, snapshot(name)]));
        const body = { roleId: role.roleId };
        if (sent.menus) body.menuIds = [...access.menus];
        if (sent.features) body.features = settings('features');
        if (sent.reports) body.reports = settings('reports');

        const keep = done => done.forEach(name => { saved[name] = sent[name]; });
        const list = done => done.map(name => TABS[name]).join(', ');
        saving = true;
        setStatus('Saving...');
        refreshSave();
        try {
            const result = await request(page.dataset.saveUrl, body);
            keep(result.saved);
            setStatus(`Saved: ${list(result.saved)}. Users see the change on their next page load.`, 'ok');
            return true;
        } catch (e) {
            keep(e.saved || []);
            setStatus((e.saved && e.saved.length ? `Saved: ${list(e.saved)}. ` : '')
                + `Not saved: ${list(names.filter(name => !(e.saved || []).includes(name)))}. ${e.message}`, 'bad');
            return false;
        } finally {
            saving = false;
            refreshSave();
        }
    }

    // ── Events ─────────────────────────────────────────────────────────────────

    $('acRoleSearch').addEventListener('input', () => { rolePage = 1; renderRoles(); });
    $('acRoles').addEventListener('click', e => {
        const button = e.target.closest('[data-role]');
        if (button) pickRole(+button.dataset.role);
    });

    all('.ac-tabs [data-tab]').forEach(button => button.addEventListener('shown.bs.tab', () => {
        tab = button.dataset.tab;
        document.querySelector('.ac-body').scrollTop = 0; // the tabs share one scroll area
        rememberPlace();
        if (access) refreshSave();
    }));

    function setMenu(item, on) {
        if (on) {
            access.menus.add(item.menuItemId);
            if (item.parentMenuItemId) access.menus.add(item.parentMenuItemId); // a submenu needs its parent
        } else {
            access.menus.delete(item.menuItemId);
            childrenOf(item.menuItemId).forEach(c => access.menus.delete(c.menuItemId));
        }
    }

    $('acMenuGrid').addEventListener('change', e => {
        setMenu(menuItems.find(m => m.menuItemId === +e.target.dataset.menu), e.target.checked);
        changed();
    });
    $('acMenuGrid').addEventListener('click', e => {
        const button = e.target.closest('[data-group-all]');
        if (!button) return;
        const parent = menuItems.find(m => m.menuItemId === +button.dataset.groupAll);
        const children = childrenOf(parent.menuItemId);
        const on = !children.every(c => access.menus.has(c.menuItemId));
        children.forEach(c => setMenu(c, on));
        if (!on && !parent.controllerName) setMenu(parent, false); // a heading with nothing under it
        changed();
    });
    all('[data-menu-all]').forEach(button => button.addEventListener('click', () => {
        menuItems.forEach(m => setMenu(m, !!button.dataset.menuAll));
        changed();
    }));
    $('acMenuSearch').addEventListener('input', () => {
        const term = $('acMenuSearch').value.trim().toLowerCase();
        const matches = el => el.textContent.toLowerCase().includes(term);
        all('.ac-menu').forEach(group => {
            const whole = matches(group.querySelector('label'));
            const items = all('.ac-menu-item', group);
            items.forEach(i => i.classList.toggle('d-none', !whole && !matches(i)));
            group.classList.toggle('d-none', !whole && !items.some(matches));
        });
        all('[data-menu-all]').forEach(b => { b.disabled = !!term; }); // they act on every menu, not just those found
    });

    $('acEditor').addEventListener('change', e => {
        const el = e.target;
        if (el.dataset.set) setValue(el.dataset.set, el.dataset.key, el.type === 'radio' ? el.value : el.checked ? '1' : '');
        else if (el.id === 'acPreset') {
            const preset = presets().find(x => x.id === el.value);
            if (preset) presetValues(preset).forEach(([key, value]) => setValue('reports', key, value));
        } else return;
        changed();
    });
    $('acReportPages').addEventListener('click', e => {
        const button = e.target.closest('[data-report]');
        if (!button) return;
        reportPage = reportPages.find(p => p.key === button.dataset.report);
        renderReportPage();
        refresh();
        document.querySelector('.ac-report-page.active').focus();
    });
    $('acReportBody').addEventListener('click', e => {
        const button = e.target.closest('[data-tabs-all]');
        if (!button) return;
        reportPage.tabs.forEach(t => setValue('reports', t.viewKey, button.dataset.tabsAll));
        changed();
    });
    $('acReportsReset').addEventListener('click', () => { access.reports.clear(); changed(); });

    $('acSaveTab').addEventListener('click', () => save([tab]));
    $('acSaveAll').addEventListener('click', () => save(dirtyTabs()));
    $('acDiscard').addEventListener('click', () => {
        access = {
            menus: new Set(JSON.parse(saved.menus)),
            features: new Map(JSON.parse(saved.features)),
            reports: new Map(JSON.parse(saved.reports))
        };
        changed();
    });

    const closeLeave = () => bootstrap.Modal.getInstance($('acLeave')).hide();
    $('acLeaveDiscard').addEventListener('click', () => { closeLeave(); loadRole(nextRole); });
    $('acLeaveSave').addEventListener('click', async () => {
        closeLeave();
        if (await save(dirtyTabs())) loadRole(nextRole);
    });
    window.addEventListener('beforeunload', e => { if (dirtyTabs().length) e.preventDefault(); });

    // ── Start ──────────────────────────────────────────────────────────────────

    (async function () {
        const params = new URLSearchParams(location.search);
        if (TABS[params.get('tab')]) bootstrap.Tab.getOrCreateInstance(document.querySelector(`[data-tab="${params.get('tab')}"]`)).show();
        try {
            [roles, menuItems, features, reportPages] = await Promise.all(
                ['rolesUrl', 'itemsUrl', 'featuresUrl', 'catalogUrl'].map(name => request(page.dataset[name])));
        } catch (e) {
            $('acRoles').innerHTML = '';
            showAlert(e.message);
            return;
        }
        menuItems.forEach(m => { m.parentMenuItemId = m.parentMenuItemId || null; });
        menuItems.sort((a, b) => a.menuOrder - b.menuOrder || a.menuName.localeCompare(b.menuName));
        reportPage = reportPages[0] || null;
        renderMenus();
        renderReportPage();
        renderRoles();
        pickRole(+params.get('role'));
    })();
})();
