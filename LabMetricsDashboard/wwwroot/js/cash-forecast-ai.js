/*
 * Cash Forecast page: AI key insights at the top of each tab (loaded only when CashForecast:Ai:Enabled is on).
 * Each tab's insights are written from that tab's numbers for the run shown (POST /CashForecast/AiInsights) when the
 * tab is opened, and again when the as-of, the what-ifs, the back-test dates or the Performance view change. The
 * model explains the numbers; it never changes the forecast. Hide / Show applies to every tab and is remembered.
 */
(function () {
    'use strict';
    var page = window.CashForecastPage, root = document.getElementById('cfp');
    if (!page || !root || !root.dataset.aiUrl) return;

    var URL_ = root.dataset.aiUrl, HIDE_KEY = 'cfp.aiInsights.hidden';
    var esc = page.esc;
    var TONE = {
        good: ['bi-check-circle-fill', 'Working well'], info: ['bi-info-circle-fill', 'Context'], watch: ['bi-eye-fill', 'Watch'],
        risk: ['bi-exclamation-triangle-fill', 'Risk'], action: ['bi-arrow-right-circle-fill', 'Next step']
    };
    var hidden = false;
    try { hidden = localStorage.getItem(HIDE_KEY) === '1'; } catch (e) { hidden = false; }

    var boxes = {}, ST = {};

    // ------------------------------------------------------------------ the insight box on each tab

    root.querySelectorAll('.tab-pane[data-ai-tab]').forEach(function (pane) {
        var tab = pane.dataset.aiTab, box = document.createElement('section');
        box.className = 'cfp-ins';
        box.innerHTML =
            '<div class="cfp-ins-head">' +
            '<div class="cfp-ins-title"><span class="cfp-ins-icon"><i class="bi bi-stars"></i></span> Key insights <span class="cfp-ins-badge">AI</span>' +
            '<span class="cfp-ins-conf"></span></div>' +
            '<button type="button" class="btn btn-cfp-ghost btn-sm cfp-ins-toggle" aria-expanded="true"></button>' +
            '</div><div class="cfp-ins-body"></div>';
        box.querySelector('.cfp-ins-toggle').addEventListener('click', function () { setHidden(!hidden); });
        pane.insertBefore(box, pane.firstChild);
        boxes[tab] = box;
        ST[tab] = { key: null, seq: 0, busy: false, done: false };
    });

    function setHidden(h) {
        hidden = h;
        try { localStorage.setItem(HIDE_KEY, h ? '1' : '0'); } catch (e) { /* private mode: not remembered */ }
        Object.keys(boxes).forEach(function (t) {
            var b = boxes[t], btn = b.querySelector('.cfp-ins-toggle');
            b.classList.toggle('collapsed', h);
            btn.setAttribute('aria-expanded', h ? 'false' : 'true');
            btn.innerHTML = h ? '<i class="bi bi-chevron-down"></i> Show' : '<i class="bi bi-chevron-up"></i> Hide';
            btn.title = h ? 'Show the AI key insights on every tab' : 'Hide the AI key insights on every tab';
        });
        if (!h) ensure(activeTab());
    }

    function activeTab() {
        var p = root.querySelector('.tab-pane.active[data-ai-tab]');
        return p ? p.dataset.aiTab : null;
    }

    // ------------------------------------------------------------------ what each tab's insights depend on

    function btDates() {
        return ['cfp-bt-asof', 'cfp-bt-asof2'].map(function (id) { var el = document.getElementById(id); return el ? el.value : ''; }).filter(Boolean);
    }

    function perfView() { return page.performanceView ? page.performanceView() : {}; }

    /** The run shown plus what else changes the tab's numbers; null = not ready yet. */
    function keyFor(tab) {
        if (!page.last()) return null;
        var r = page.runRequest(), k = r.asOf + '|' + JSON.stringify(r.params);
        if (tab === 'forecast') k += '|' + btDates().join(',');
        if (tab === 'performance') { var v = perfView(); if (!v.dim) return null; k += '|' + v.dim + '|' + (v.by || ''); }
        return k;
    }

    function request(tab) {
        var r = page.runRequest();
        r.tab = tab;
        if (tab === 'forecast') r.backtestAsOf = btDates();
        if (tab === 'performance') { var v = perfView(); r.dim = v.dim; r.by = v.by || null; }
        return r;
    }

    // ------------------------------------------------------------------ load and render

    function ensure(tab, force) {
        var box = tab && boxes[tab], st = tab && ST[tab];
        if (!box || hidden) return;
        var key = keyFor(tab);
        if (!key) { body(box).innerHTML = '<div class="cfp-loading">Waiting for the forecast&hellip;</div>'; return; }
        if (!force && st.key === key && (st.busy || st.done)) return;
        st.key = key; st.busy = true; st.done = false;
        var seq = ++st.seq;
        loading(box);
        page.post(URL_, request(tab)).then(function (res) {
            if (seq !== st.seq) return;
            st.done = true;
            show(box, res.result);
        }).catch(function (err) {
            if (seq !== st.seq) return;
            box.querySelector('.cfp-ins-conf').innerHTML = '';
            body(box).innerHTML = '<div class="cfp-ins-error"><i class="bi bi-exclamation-circle"></i> <span>' + esc(err.message) + '</span>' +
                ' <button type="button" class="btn btn-link btn-sm p-0 cfp-ins-retry">Try again</button></div>';
            body(box).querySelector('.cfp-ins-retry').addEventListener('click', function () { ensure(tab, true); });
        }).then(function () {
            if (seq === st.seq) st.busy = false;
        });
    }

    function body(box) { return box.querySelector('.cfp-ins-body'); }

    function loading(box) {
        box.querySelector('.cfp-ins-conf').innerHTML = '';
        var sk = '<div class="cfp-ins-item sk-item"><div class="sk sk-row"></div><div class="sk sk-row short"></div></div>';
        body(box).innerHTML = '<div class="cfp-loading">The AI model is reading the numbers on this tab&hellip; this can take up to a minute.</div>' +
            '<div class="cfp-ins-grid">' + sk + sk + sk + '</div>';
    }

    function show(box, a) {
        var conf = a.confidence && a.confidence !== 'none'
            ? '<span class="conf ' + esc(a.confidence) + '" title="' + esc(a.confidenceReason) + '">' + esc(a.confidence) + ' confidence</span>' : '';
        box.querySelector('.cfp-ins-conf').innerHTML = conf;
        var items = (a.insights || []).map(function (i) {
            var t = TONE[i.tone] || TONE.info;
            return '<div class="cfp-ins-item ' + esc(i.tone) + '"><i class="bi ' + t[0] + '"></i><div>' +
                '<div class="t">' + esc(i.title) + ' <span class="tag">' + t[1] + '</span></div>' +
                '<div class="d">' + esc(i.detail) + '</div></div></div>';
        }).join('');
        body(box).innerHTML = (a.headline ? '<p class="cfp-ins-headline">' + esc(a.headline) + '</p>' : '') +
            (items ? '<div class="cfp-ins-grid">' + items + '</div>' : '<p class="cfp-meta mb-0">No insights were written for this tab.</p>') +
            '<div class="cfp-ins-foot">' + (conf && a.confidenceReason ? esc(a.confidenceReason) + ' · ' : '') +
            'Written by ' + esc(a.model) + ' at ' + esc(new Date(a.generatedAtUtc).toLocaleString()) +
            ' from the numbers on this tab. AI explains the forecast; it does not change it. Check figures against the tables.</div>';
    }

    // ------------------------------------------------------------------ when to write them

    root.querySelectorAll('[data-bs-toggle="tab"]').forEach(function (b) {
        b.addEventListener('shown.bs.tab', function () { ensure(activeTab()); });
    });

    // A new run (as-of or what-ifs): insights written for the old run are cleared; the open tab gets new ones.
    page.onRun(function () {
        Object.keys(boxes).forEach(function (t) {
            var st = ST[t];
            if (st.key !== null && st.key !== keyFor(t)) {
                st.seq++; st.key = null; st.busy = false; st.done = false;
                body(boxes[t]).innerHTML = '';
                boxes[t].querySelector('.cfp-ins-conf').innerHTML = '';
            }
        });
        ensure(activeTab());
    });

    // New back-test dates change the Forecast tab's insights; a new Performance view changes that tab's.
    var btRun = document.getElementById('cfp-bt-run');
    if (btRun) btRun.addEventListener('click', function () { if (activeTab() === 'forecast') ensure('forecast'); });
    page.aiChanged = function (tab) { if (activeTab() === tab) ensure(tab); };

    setHidden(hidden);
    if (!page.last()) Object.keys(boxes).forEach(function (t) { if (!hidden) body(boxes[t]).innerHTML = '<div class="cfp-loading">Waiting for the forecast&hellip;</div>'; });
})();
