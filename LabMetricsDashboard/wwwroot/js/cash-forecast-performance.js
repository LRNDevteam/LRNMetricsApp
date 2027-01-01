/*
 * Cash Forecast page, Performance tab (plan Part 11). Renders POST /CashForecast/Performance and /CashForecast/Drill
 * for the forecast shown on the Forecast tab (same as-of and what-ifs). Layout and wording follow the reference
 * cashforecast-ui.js mountPerformance: KPIs, view / break down by, filters, index chart, scorecard, drill-down.
 * Filtering, sorting and the KPI cards are computed server-side (ForecastQueries).
 */
(function () {
    'use strict';
    var page = window.CashForecastPage, root = document.getElementById('cfp');
    if (!page || !root || !document.getElementById('cfp-tab-performance')) return;

    var PERF_URL = root.dataset.performanceUrl, DRILL_URL = root.dataset.drillUrl;
    var esc = page.esc, money = page.money, pct = page.pct, int = page.int;
    var LABEL = { sales_rep: 'Sales rep', clinic: 'Clinic', referring_provider: 'Referring provider', payer: 'Payer', panel: 'Panel', test_category: 'Test category', cpt: 'CPT' };
    var RATE_COL = { 'Above expected': '#0F6B66', 'As expected': '#8FA3AE', 'Below expected': '#C85A4E', 'Too few claims': '#D5DDE1', 'No benchmark': '#D5DDE1' };
    var S = { dims: [], dim: null, by: '', show: 'all', minN: 0, q: '', sort: 'expected', sel: null, rows: [], view: null,
        seq: 0, drillSeq: 0, stale: true, chart: null, mchart: null };

    function $(id) { return document.getElementById(id); }
    function visible() { return $('cfp-tab-performance').classList.contains('active'); }
    function chip(r) {
        var dark = r === 'Too few claims' || r === 'No benchmark';
        return '<span class="cfp-chip" style="background:' + (RATE_COL[r] || '#D5DDE1') + ';color:' + (dark ? '#33444F' : '#fff') + '">' + esc(r) + '</span>';
    }
    function idx(v) { return v === null || v === undefined ? '—' : v.toFixed(2); }
    function opt(v, t, sel) { return '<option value="' + esc(v) + '"' + (v === sel ? ' selected' : '') + '>' + esc(t) + '</option>'; }

    // ------------------------------------------------------------------ loading

    page.onRun(function (res) {
        S.dims = res.result.dimensions || [];
        if (!S.dim || S.dims.indexOf(S.dim) < 0) { S.dim = S.dims.indexOf('clinic') >= 0 ? 'clinic' : S.dims[0]; S.by = ''; S.sel = null; }
        if (S.by && S.dims.indexOf(S.by) < 0) S.by = '';
        fillSelects();
        S.stale = true;
        if (visible()) load();
    });
    $('cfp-perf-tab').addEventListener('shown.bs.tab', function () { if (S.stale) load(); });

    /** The view and filters shown, for the downloads (Performance sheet and CSV). */
    page.performanceView = function () {
        return S.dim ? { dim: S.dim, by: S.by || null, show: S.show, minMatured: S.minN || null, search: S.q || null, sort: S.sort } : {};
    };

    function fillSelects() {
        $('cfp-p-dim').innerHTML = S.dims.map(function (d) { return opt(d, LABEL[d] || d, S.dim); }).join('');
        $('cfp-p-by').innerHTML = opt('', 'Nothing', S.by) + S.dims.filter(function (d) { return d !== S.dim; }).map(function (d) { return opt(d, LABEL[d] || d, S.by); }).join('');
    }

    /**
     * The tab's status line. kind: 'loading' (spinner), 'text' (plain message), 'error' (HTML alert); no message hides it.
     * The spinner is drawn by the cfp-loading class, so it is set only while loading, never left on an empty line.
     */
    function status(msg, kind) {
        var el = $('cfp-perf-status');
        el.className = msg ? (kind === 'loading' ? 'cfp-loading' : '') : 'd-none';
        if (kind === 'error') el.innerHTML = msg; else el.textContent = msg || '';
    }

    function load() {
        if (!S.dim) { status('No performance dimensions in this lab\'s data.', 'text'); return; }
        S.stale = false;
        var seq = ++S.seq, req = page.runRequest();
        req.dim = S.dim; req.by = S.by || null; req.show = S.show; req.minMatured = S.minN; req.search = S.q || null; req.sort = S.sort; req.limit = 300;
        $('cfp-perf-body').classList.add('busy');
        status('Loading…', 'loading');
        page.post(PERF_URL, req).then(function (res) {
            if (seq !== S.seq) return;
            status(null);
            render(res.result.view);
            if (S.sel !== null && !S.by) drill(S.sel); else $('cfp-p-drill').innerHTML = '';
        }).catch(function (err) {
            if (seq !== S.seq) return;
            status('<div class="alert alert-warning small py-2">' + esc(err.message) + '</div>', 'error');
        }).then(function () { if (seq === S.seq) $('cfp-perf-body').classList.remove('busy'); });
    }

    // ------------------------------------------------------------------ rendering

    function render(v) {
        S.view = v; S.rows = v.rows;
        if (page.aiChanged) page.aiChanged('performance');   // the AI insights follow the view shown
        var unitL = v.unit === 'line' ? 'Lines' : 'Claims', dl = LABEL[v.dimension], bl = v.by ? LABEL[v.by] : '', sm = v.summary;
        var name = dl + (v.by ? ' × ' + bl : '');
        $('cfp-perf-body').classList.remove('d-none');
        $('cfp-p-minlabel').textContent = 'Min matured ' + unitL.toLowerCase();

        $('cfp-perf-note').innerHTML = '<b>How to read this.</b> Each ' + esc(name.toLowerCase()) + ' is judged on ' + unitL.toLowerCase() + ' at least ' + v.maturityDays +
            ' days old. <b>Paid % of expected</b> = insurance collected ÷ expected amount. <b>Expected for its mix</b> = what the same ' +
            ((v.dimension === 'payer' || v.by === 'payer') ? '' : 'payer ') +
            (v.by ? esc(bl.toLowerCase()) + ' ' : ((v.dimension === 'panel' || v.dimension === 'cpt' || v.dimension === 'test_category') ? '' : 'and test category ')) +
            'mix collects across the whole lab. <b>Index</b> = paid ÷ expected for its mix: 1.00 is as expected, ' + v.indexGood.toFixed(2) + '+ is above, ' +
            v.indexPoor.toFixed(2) + ' or less is below. So a clinic is not marked down just because its patients carry a slow payer. ' +
            'Forecast = the share of the 13-week cash forecast from its claims.';

        var kpi = function (l, val, s, color) {
            return '<div class="col-md-6 col-xl-3"><div class="cfp-kpi"><div class="l">' + l + '</div><div class="v"' + (color ? ' style="color:' + color + '"' : '') + '>' + val + '</div><div class="s">' + s + '</div></div></div>';
        };
        $('cfp-perf-kpis').innerHTML =
            kpi('Paid % of expected', pct(sm.paidPctOfExpected), 'all ' + unitL.toLowerCase() + ' aged ' + v.maturityDays + '+ days') +
            kpi('Above expected', int(sm.aboveCount), money(sm.aboveExpected, 'k') + ' expected · of ' + int(sm.rows) + ' ' + esc(name.toLowerCase()) + ' rows', RATE_COL['Above expected']) +
            kpi('Below expected', int(sm.belowCount), money(sm.belowExpected, 'k') + ' expected · ' + money(sm.belowShortOfMix, 'k') + ' short of their mix', RATE_COL['Below expected']) +
            kpi('13-week forecast', money(sm.forecast13w, 'k'), 'split across the rows below');

        var top = v.rows.slice(0, 25);
        $('cfp-p-chart-title').textContent = name + ': paid vs expected for its mix';
        $('cfp-p-chart-sub').textContent = 'Top ' + top.length + ' of ' + int(v.matchingRows) + ' rows in the current sort. Bars past the scale are capped (▸).';
        drawIndex(top, !!v.by);

        $('cfp-p-table-title').textContent = name + ' scorecard';
        $('cfp-p-table-sub').textContent = (v.by ? '' : 'Click a row to see its trend and breakdowns. ') + 'Money is expected amount (Revenue Expectation) unless stated.';
        var cols = [{ t: dl, l: 1, f: function (r) { return esc(r.value); } }];
        if (v.by) cols.push({ t: bl, l: 1, f: function (r) { return esc(r.byValue); } });
        cols = cols.concat([
            { t: unitL, f: function (r) { return int(r.units); } }, { t: 'Expected', f: function (r) { return money(r.expected); } },
            { t: 'Collected', f: function (r) { return money(r.collected); } }, { t: 'Paid % of expected', f: function (r) { return pct(r.paidPctOfExpected); } },
            { t: 'Expected for its mix', f: function (r) { return pct(r.benchmarkPct); } },
            { t: 'Index', f: function (r) { return r.index === null ? '—' : '<b>' + idx(r.index) + '</b>'; } }, { t: 'Rating', l: 1, f: function (r) { return chip(r.rating); } },
            { t: unitL + ' paid', f: function (r) { return pct(r.paidUnitsPct); } }, { t: 'Paid when paid', f: function (r) { return pct(r.yieldWhenPaid); } },
            { t: 'Median days to pay', f: function (r) { return r.medianDaysToPay === null ? '—' : int(r.medianDaysToPay); } },
            { t: 'Closed unpaid', f: function (r) { return pct(r.closedUnpaidPct); } },
            { t: 'Open, collectible', f: function (r) { return money(r.openCollectible); } }, { t: 'Open, not collectible', f: function (r) { return money(r.openNotCollectible); } },
            { t: '13-week forecast', f: function (r) { return money(r.forecast13w); } }, { t: 'Share', f: function (r) { return pct(r.forecastShare); } }]);
        $('cfp-p-table').innerHTML = '<thead class="table-light"><tr>' + cols.map(function (c) { return '<th class="' + (c.l ? 'l' : '') + '">' + esc(c.t) + '</th>'; }).join('') + '</tr></thead><tbody>' +
            v.rows.map(function (r, i) {
                return '<tr data-i="' + i + '" class="' + (v.by ? '' : 'cfp-click') + (!v.by && S.sel === r.value ? ' cfp-sel' : '') + '">' +
                    cols.map(function (c) { return '<td class="' + (c.l ? 'l' : '') + '">' + c.f(r) + '</td>'; }).join('') + '</tr>';
            }).join('') + '</tbody>';
        $('cfp-p-more').textContent = v.matchingRows > v.rows.length ? 'Showing ' + int(v.rows.length) + ' of ' + int(v.matchingRows) + ' rows; narrow the view with the filters or search.'
            : (v.matchingRows < sm.rows ? int(v.matchingRows) + ' of ' + int(sm.rows) + ' rows match the filters.' : '');
        if (!v.rows.length) $('cfp-p-more').textContent = 'No rows match the filters.';
    }

    /** Horizontal index bars (reference idxChart): capped scale of 2–3, a dashed line at 1.00, colour = rating. */
    var refLine = {
        id: 'cfpRefLine',
        afterDatasetsDraw: function (c) {
            var x = c.scales.x, a = c.chartArea, px = x.getPixelForValue(1), ctx = c.ctx;
            ctx.save(); ctx.strokeStyle = '#0E2438'; ctx.setLineDash([4, 3]); ctx.beginPath(); ctx.moveTo(px, a.top); ctx.lineTo(px, a.bottom); ctx.stroke(); ctx.restore();
        }
    };
    function drawIndex(rows, withBy) {
        var box = $('cfp-p-chart-box');
        box.style.height = Math.max(120, 40 + rows.length * 22) + 'px';
        if (S.chart) { S.chart.destroy(); S.chart = null; }
        if (typeof Chart === 'undefined' || !rows.length) return;
        var maxI = Math.max.apply(null, rows.map(function (r) { return r.index || 0; }));
        var mx = Math.max(2, Math.min(3, Math.ceil(maxI * 2) / 2));
        var label = function (r) { var s = r.value + (withBy && r.byValue !== null ? ' · ' + r.byValue : ''); return s.length > 40 ? s.slice(0, 39) + '…' : s; };
        S.chart = new Chart($('cfp-p-chart'), {
            type: 'bar',
            data: {
                labels: rows.map(label),
                datasets: [{ data: rows.map(function (r) { return r.index === null ? 0 : Math.min(r.index, mx); }), backgroundColor: rows.map(function (r) { return RATE_COL[r.rating] || '#D5DDE1'; }), barThickness: 14 }]
            },
            options: {
                indexAxis: 'y', responsive: true, maintainAspectRatio: false, animation: false,
                scales: { x: { min: 0, max: mx, ticks: { stepSize: 0.5, callback: function (t) { return Number(t).toFixed(1); } } }, y: { grid: { display: false }, ticks: { autoSkip: false } } },
                plugins: {
                    legend: { display: false },
                    tooltip: { callbacks: { label: function (i) { var r = rows[i.dataIndex]; return 'Index ' + idx(r.index) + (r.index > mx ? ' (beyond the scale)' : '') + ' · ' + r.rating; } } }
                }
            },
            plugins: [refLine]
        });
    }

    // ------------------------------------------------------------------ drill-down

    $('cfp-p-table').addEventListener('click', function (e) {
        var tr = e.target.closest('tr[data-i]');
        if (!tr || S.by) return;
        var r = S.rows[Number(tr.dataset.i)];
        S.sel = r.value;
        document.querySelectorAll('#cfp-p-table tr.cfp-sel').forEach(function (x) { x.classList.remove('cfp-sel'); });
        tr.classList.add('cfp-sel');
        drill(r.value, true);
    });

    function drill(value, scroll) {
        var seq = ++S.drillSeq, slot = $('cfp-p-drill'), req = page.runRequest();
        req.dim = S.dim; req.value = value;
        slot.innerHTML = '<div class="card shadow-sm mb-4 cfp-drill"><div class="card-body small text-muted">Loading ' + esc(value) + '…</div></div>';
        page.post(DRILL_URL, req).then(function (res) {
            if (seq !== S.drillSeq) return;
            renderDrill(res.result);
            if (scroll) slot.scrollIntoView({ behavior: 'smooth', block: 'start' });
        }).catch(function (err) {
            if (seq !== S.drillSeq) return;
            slot.innerHTML = '<div class="alert alert-warning small py-2">' + esc(err.message) + '</div>';
        });
    }

    function renderDrill(d) {
        var row = d.row, dl = LABEL[d.dimension];
        var parts = d.breakdowns.map(function (b) {
            return '<h6 class="mt-3 mb-1 small fw-bold">By ' + esc(LABEL[b.by].toLowerCase()) + '</h6><div class="table-responsive"><table class="table table-sm num mb-0"><thead class="table-light"><tr>' +
                '<th class="l">' + esc(LABEL[b.by]) + '</th><th>Expected</th><th>Paid % of expected</th><th>Expected for its mix</th><th>Index</th><th class="l">Rating</th><th>13-week forecast</th></tr></thead><tbody>' +
                b.rows.map(function (r) {
                    return '<tr><td class="l">' + esc(r.byValue) + '</td><td>' + money(r.expected) + '</td><td>' + pct(r.paidPctOfExpected) + '</td><td>' + pct(r.benchmarkPct) +
                        '</td><td>' + idx(r.index) + '</td><td class="l">' + chip(r.rating) + '</td><td>' + money(r.forecast13w) + '</td></tr>';
                }).join('') + '</tbody></table></div>';
        }).join('');
        $('cfp-p-drill').innerHTML = '<div class="card shadow-sm mb-4 cfp-drill"><div class="card-body">' +
            '<div class="d-flex justify-content-between"><div class="eyebrow">' + esc(dl) + ' detail</div><button type="button" class="btn-close btn-sm" id="cfp-p-drill-close" aria-label="Close"></button></div>' +
            '<h6>' + esc(row.value) + ' ' + chip(row.rating) + '</h6>' +
            '<p class="small text-muted">Index ' + idx(row.index) + ' · paid ' + pct(row.paidPctOfExpected) + ' of expected vs ' + pct(row.benchmarkPct) + ' for its mix · ' +
            money(row.forecast13w) + ' forecast over 13 weeks. Each breakdown row compares this ' + esc(dl.toLowerCase()) + '’s claims with all of the lab’s claims for the same payer, panel or CPT ' +
            '(for example, its Medicare claims against all Medicare claims).</p>' +
            '<div class="cfp-chart sm"><canvas id="cfp-p-mchart"></canvas></div>' +
            '<div class="small text-muted mt-1">By date of service, last 18 months; recent months are still being paid.</div>' + parts + '</div></div>';
        $('cfp-p-drill-close').addEventListener('click', function () {
            S.sel = null; $('cfp-p-drill').innerHTML = '';
            document.querySelectorAll('#cfp-p-table tr.cfp-sel').forEach(function (x) { x.classList.remove('cfp-sel'); });
        });
        if (S.mchart) { S.mchart.destroy(); S.mchart = null; }
        if (typeof Chart === 'undefined') return;
        var m = row.monthly.slice(-18);
        S.mchart = new Chart($('cfp-p-mchart'), {
            type: 'bar',
            data: {
                labels: m.map(function (x) { return x.month.slice(5) + '/' + x.month.slice(2, 4); }),
                datasets: [{ label: 'Expected (billed)', backgroundColor: '#C9D4DA', data: m.map(function (x) { return x.expected; }) },
                    { label: 'Collected so far', backgroundColor: '#0F6B66', data: m.map(function (x) { return x.collected; }) }]
            },
            options: {
                responsive: true, maintainAspectRatio: false, animation: false,
                scales: { y: { ticks: { callback: function (t) { return money(t, 'k'); } } }, x: { grid: { display: false } } },
                plugins: {
                    legend: { position: 'bottom', labels: { boxWidth: 12 } },
                    tooltip: { callbacks: { label: function (i) { var x = m[i.dataIndex]; return i.dataset.label + ': ' + money(i.raw) + (i.datasetIndex === 1 && x.expected ? ' (' + pct(x.collected / x.expected) + ')' : ''); } } }
                }
            }
        });
    }

    // ------------------------------------------------------------------ controls

    $('cfp-p-dim').addEventListener('change', function () { S.dim = this.value; if (S.by === S.dim) S.by = ''; S.sel = null; fillSelects(); load(); });
    $('cfp-p-by').addEventListener('change', function () { S.by = this.value; S.sel = null; load(); });
    $('cfp-p-show').addEventListener('change', function () { S.show = this.value; load(); });
    $('cfp-p-sort').addEventListener('change', function () { S.sort = this.value; load(); });
    $('cfp-p-min').addEventListener('change', function () { S.minN = Math.max(0, Math.floor(Number(this.value) || 0)); this.value = S.minN; load(); });
    var qt = null;
    $('cfp-p-q').addEventListener('input', function () { var v = this.value; clearTimeout(qt); qt = setTimeout(function () { S.q = v; load(); }, 300); });
})();
