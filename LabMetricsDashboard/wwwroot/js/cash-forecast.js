/*
 * Cash Forecast page, Forecast tab (plan Part 10). Renders what POST /CashForecast/Run and /CashForecast/Backtest
 * return; every number is computed server-side (LRN.CashForecast). Layout and wording follow the reference
 * cashforecast-ui.js: cards, assumptions (what-ifs), weekly chart and table, by insurer group, open-claim classes,
 * insurers that do not pay, payment patterns, back-test. Labels follow the step-by-step build guide (step 7.5).
 */
(function () {
    'use strict';
    var root = document.getElementById('cfp');
    if (!root) return;

    var LAB = root.dataset.lab;
    var RUN_URL = root.dataset.runUrl, BT_URL = root.dataset.backtestUrl;
    var tokenEl = document.querySelector('input[name="__RequestVerificationToken"]');
    var PARAM_INFO = JSON.parse(document.getElementById('cfp-param-info').textContent || '[]');
    var COL = { actual: '#B7C3C9', open: '#0F6B66', den: '#DE9C33', unb: '#7FC4BD', fc: '#0F6B66' };
    // Advanced parameters, labelled with the build guide's "What it controls" (step 1.3).
    var ADV = [['history_start', 'Earliest test date to learn from (blank = 15 months back)'], ['yield_months', 'Months of paid claims used for yield'],
        ['min_claims_own_pattern', 'History claims an insurer needs for its own pattern'], ['min_exposure', 'Unpaid weeks needed in a week range to use an insurer’s own rate'],
        ['min_paid_for_yield', 'Paid claims needed to trust a yield'], ['nonpay_min_claims', 'Does not pay: fewest claims to judge an insurer'],
        ['nonpay_min_age_days', 'Does not pay: youngest claim age used (days)'], ['nonpay_max_paid_rate', 'Does not pay: flagged below this share of claims paid'],
        ['nonpay_max_yield', 'Does not pay: flagged below this share of money paid'], ['timely_filing_days', 'Open claims older than this count as zero (days)'],
        ['run_rate_weeks', 'Weeks averaged to find a normal week of new tests'], ['run_rate_gap_weeks', 'Latest weeks left out of that average'], ['horizon_weeks', 'Number of weeks to forecast']];
    var KIND = {};
    PARAM_INFO.forEach(function (p) { KIND[p.name] = p.kind; });

    var S = { asOf: null, overrides: {}, good: { overrides: {}, asOf: null }, labParams: null, last: null, seq: 0, btSeq: 0, btTouched: false, chart: null, btChart: null };

    // ------------------------------------------------------------------ formatting

    function $(id) { return document.getElementById(id); }
    function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"']/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]; }); }
    function money(v, k) {
        var a = Math.abs(v || 0), s = v < 0 ? '-' : '';
        if (k === 'k') return a >= 1e6 ? s + '$' + (a / 1e6).toFixed(2) + 'M' : a >= 1e3 ? s + '$' + (a / 1e3).toFixed(a >= 1e5 ? 0 : 1) + 'K' : s + '$' + a.toFixed(0);
        return s + '$' + a.toLocaleString('en-US', { maximumFractionDigits: 0 });
    }
    function pct(v, d) { return v === null || v === undefined || isNaN(v) ? '—' : (v * 100).toFixed(d === undefined ? 1 : d) + '%'; }
    function int(v) { return Math.round(v || 0).toLocaleString('en-US'); }
    function md(iso) { return iso.slice(5, 7) + '/' + iso.slice(8, 10); }
    function mdy(iso) { return iso.slice(5, 7) + '/' + iso.slice(8, 10) + '/' + iso.slice(0, 4); }
    function sum(a, f) { return a.reduce(function (s, x) { return s + (f ? f(x) : x); }, 0); }
    function addDays(iso, n) { var d = new Date(iso + 'T00:00:00Z'); d.setUTCDate(d.getUTCDate() + n); return d.toISOString().slice(0, 10); }

    function table(el, cols, rows, foot) {
        el.innerHTML = '<thead class="table-light"><tr>' + cols.map(function (c) { return '<th class="' + (c.l ? 'l' : '') + '">' + esc(c.t) + '</th>'; }).join('') + '</tr></thead><tbody>' +
            rows.map(function (r) { return '<tr>' + cols.map(function (c) { return '<td class="' + (c.l ? 'l' : '') + '">' + c.f(r) + '</td>'; }).join('') + '</tr>'; }).join('') +
            (foot || []).map(function (f) { return '<tr class="' + (f.cls || 'tot') + '">' + f.cells.map(function (x, i) { return '<td class="' + (cols[i].l ? 'l' : '') + '">' + x + '</td>'; }).join('') + '</tr>'; }).join('') +
            '</tbody>';
    }

    function alertBox(msg, kind) {
        $('cfp-alerts').innerHTML = msg ? '<div class="alert alert-' + (kind || 'danger') + ' alert-dismissible small py-2">' + esc(msg) +
            '<button type="button" class="btn-close btn-sm" data-bs-dismiss="alert" aria-label="Close"></button></div>' : '';
    }

    function post(url, body) {
        return fetch(url, {
            method: 'POST', credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': tokenEl ? tokenEl.value : '' },
            body: JSON.stringify(body)
        }).then(function (r) {
            return r.text().then(function (t) {
                var j = null;
                try { j = t ? JSON.parse(t) : null; } catch (e) { j = null; }
                if (!r.ok) throw new Error((j && j.error) || ('The request failed (' + r.status + ').'));
                return j;
            });
        });
    }

    // ------------------------------------------------------------------ run

    function run(refresh) {
        var seq = ++S.seq;
        $('cfp-body').classList.add('busy');
        return post(RUN_URL, { lab: LAB, asOf: S.asOf, params: S.overrides, refresh: !!refresh }).then(function (res) {
            if (seq !== S.seq) return;          // a newer request is on its way
            if (S.labParams === null && Object.keys(S.overrides).length === 0) S.labParams = res.result.params;
            S.last = res;
            S.good = { overrides: JSON.parse(JSON.stringify(S.overrides)), asOf: S.asOf };
            alertBox(null);
            render(res);
            if (!dlBusy) $('cfp-dl-btn').disabled = false;
            listeners.forEach(function (fn) { try { fn(res); } catch (e) { if (window.console) console.error(e); } });
        }).catch(function (err) {
            if (seq !== S.seq) return;
            if (!S.last) { $('cfp-status').className = 'alert alert-warning'; $('cfp-status').textContent = err.message; }
            else {
                // Back to the last what-ifs the server accepted, so the next change does not fail the same way.
                alertBox(err.message + ' The previous values are kept.');
                S.overrides = JSON.parse(JSON.stringify(S.good.overrides));
                S.asOf = S.good.asOf;
                syncControls(S.last.result);
            }
        }).then(function () {
            if (seq === S.seq) $('cfp-body').classList.remove('busy');
        });
    }

    function render(res) {
        var r = res.result, P = r.params, c = r.cards, wk = r.weekly, nw = wk.length;
        $('cfp-status').className = 'small text-muted mb-2';
        var read = new Date(res.dataReadAtUtc);
        $('cfp-status').innerHTML = 'Data read ' + esc(read.toLocaleString()) + ' · mapping version ' + esc(res.configVersion) +
            (res.preview ? ' <span class="badge bg-warning text-dark ms-1" title="Only full admins see this lab before its page is switched on and its mapping is marked ready.">Preview: ' +
                esc(!res.labEnabled ? 'page not switched on for this lab' : 'mapping not marked ready') + '</span>' : '');
        $('cfp-body').classList.remove('d-none');

        $('cfp-note').innerHTML = 'Insurance money expected in each of the ' + nw + ' weeks after <b>' + mdy(r.asOf) + '</b>' + (r.client ? ' · ' + esc(r.client) : '') +
            '. For every claim still waiting for payment it asks: will it be paid, when, and how much? Will it be paid: insurers that do not pay, ' +
            'claims past timely filing, hard denials, patient responsibility and holds count as zero. When: each insurer’s weekly payment rate at the claim’s age. ' +
            'How much: expected amount × the insurer’s recent yield. Three streams: claims already sent, recent tests not yet billed, and future tests. ' +
            'Patient, self-pay and client-bill collections are not included. Claim age and time to payment count from the <b>' +
            (r.agingBasis === 'billed' ? 'billed date' : 'date of service') + '</b>; expected amount: ' +
            (r.expectedAmountMethod === 'fee_schedule' ? 'fee schedule × units.' : 'the most frequent paid amount per CPT for the insurer and panel, summed per claim.');
        var issues = Object.keys(r.claimIssues || {});
        $('cfp-checks').innerHTML = (r.yieldTooFewPaid ? '<div class="alert alert-danger small py-2"><b>Do not use this forecast.</b> Only ' + int(r.yieldPaidClaims) +
                ' paid claims with test dates in the last ' + P.yield_months + ' months, fewer than the ' + P.min_paid_for_yield +
                ' needed to trust a yield, so insurers without enough paid claims of their own are given no cash.</div>' : '') +
            (r.agingBasis === 'billed' && r.agedFromDosFallback > 0 ? '<div class="alert alert-info small py-2">' + int(r.agedFromDosFallback) +
                ' billed claims have no billed date and are aged from their date of service.</div>' : '') +
            (issues.length ? '<div class="alert alert-warning small py-2"><b>Data checks:</b> ' +
            issues.map(function (k) { return esc(k) + ': ' + int(r.claimIssues[k]); }).join(' · ') + '</div>' : '');

        var kpi = function (l, v, s) { return '<div class="col-md-6 col-xl-3"><div class="cfp-kpi"><div class="l">' + l + '</div><div class="v">' + v + '</div><div class="s">' + s + '</div></div></div>'; };
        $('cfp-kpis').innerHTML =
            kpi('Next 4 weeks', money(c.next4w, 'k'), 'weeks ending ' + md(c.next4wFrom) + '–' + md(c.next4wTo)) +
            kpi(nw + '-week forecast', money(c.total, 'k'), 'about ' + money(c.weeklyAverage, 'k') + ' a week · last 13 weeks actual ' + money(c.actualWeeklyAverage, 'k') + ' a week') +
            kpi('From claims already sent', money(c.fromBilledClaims, 'k'), pct(c.fromBilledShare, 0) + ' of the forecast') +
            kpi('Open claims given no value', money(c.noValueExpected, 'k'), int(c.noValueClaims) + ' claims · expected amount, of ' + money(c.openExpected, 'k') + ' open');

        syncControls(r);
        drawChart(r);

        var cum = 0;
        table($('cfp-weekly'), [
            { t: 'Week', f: function (w) { return w.week; } }, { t: 'Week ending', l: 1, f: function (w) { return mdy(w.weekEnding); } },
            { t: 'Open claims, in forecast', f: function (w) { return money(w.openClaims); } }, { t: 'Denials being worked', f: function (w) { return money(w.denialsWorking); } },
            { t: 'Paid, not posted', f: function (w) { return money(w.paidNotPosted); } }, { t: 'Recent tests not yet billed', f: function (w) { return money(w.recentNotBilled); } },
            { t: 'Future tests', f: function (w) { return money(w.newBillings); } }, { t: 'Total', f: function (w) { return '<b>' + money(w.total) + '</b>'; } },
            { t: 'Cumulative', f: function (w) { cum += w.total; return money(cum); } }], wk,
            [{ cells: ['Total', '', money(sum(wk, function (w) { return w.openClaims; })), money(sum(wk, function (w) { return w.denialsWorking; })),
                money(sum(wk, function (w) { return w.paidNotPosted; })), money(sum(wk, function (w) { return w.recentNotBilled; })),
                money(sum(wk, function (w) { return w.newBillings; })), money(c.total), ''] }]);

        // By insurer group. As in the reference, recent tests not yet billed (and paid-not-posted) are not split by
        // group; they are added as their own rows so the table reconciles to the forecast total.
        $('cfp-groups-sub').textContent = 'Insurers with ' + P.min_claims_own_pattern + '+ history claims are their own group; the rest share “All other paying payers”.';
        var g = r.byPayerGroup, unb = sum(wk, function (w) { return w.recentNotBilled; }), pnp = sum(wk, function (w) { return w.paidNotPosted; });
        var foot = [];
        if (unb > 0) foot.push({ cls: 'text-muted', cells: ['Recent tests not yet billed (all insurers)', '', '', '', '', '', money(unb)] });
        if (pnp > 0) foot.push({ cls: 'text-muted', cells: ['Paid, not posted (all insurers)', '', '', '', '', '', money(pnp)] });
        foot.push({ cells: ['Total', int(sum(g, function (x) { return x.openClaimsInForecast; })), money(sum(g, function (x) { return x.theirExpected; })),
            money(sum(g, function (x) { return x.fromOpenClaims; })), money(sum(g, function (x) { return x.denialsWorking; })),
            money(sum(g, function (x) { return x.newBillings; })), money(c.total)] });
        table($('cfp-groups'), [
            { t: 'Insurer group', l: 1, f: function (x) { return esc(x.group); } }, { t: 'Open claims in forecast', f: function (x) { return int(x.openClaimsInForecast); } },
            { t: 'Their expected amount', f: function (x) { return money(x.theirExpected); } }, { t: 'From open claims', f: function (x) { return money(x.fromOpenClaims); } },
            { t: 'Denials being worked', f: function (x) { return money(x.denialsWorking); } }, { t: 'Future tests', f: function (x) { return money(x.newBillings); } },
            { t: nw + '-week total', f: function (x) { return '<b>' + money(x.total) + '</b>'; } }], g, foot);

        var cls = r.openClaimClasses;
        $('cfp-classes-sub').textContent = int(sum(cls, function (x) { return x.claims; })) + ' open insurance claims already sent, ' + money(c.openExpected) + ' expected.';
        table($('cfp-classes'), [{ t: 'Class', l: 1, f: function (x) { return esc(x.forecastClass); } }, { t: 'Claims', f: function (x) { return int(x.claims); } },
            { t: 'Expected', f: function (x) { return money(x.expected); } }], cls.filter(function (x) { return x.claims; }));

        $('cfp-nonpay-sub').textContent = P.nonpay_min_claims + '+ claims aged ' + P.nonpay_min_age_days + '+ days, under ' + pct(P.nonpay_max_paid_rate, 0) +
            ' paid and under ' + pct(P.nonpay_max_yield, 0) + ' of expected collected.';
        if (r.nonPayingPayers.length) {
            $('cfp-nonpay').innerHTML = '<table class="table table-sm num mb-0"></table>';
            table($('cfp-nonpay').firstChild, [{ t: 'Insurer', l: 1, f: function (x) { return esc(x.payer); } }, { t: 'Claims', f: function (x) { return int(x.claims); } },
                { t: '% paid', f: function (x) { return pct(x.claims ? x.paidClaims / x.claims : null); } }, { t: 'Expected', f: function (x) { return money(x.expected); } }], r.nonPayingPayers);
        } else $('cfp-nonpay').innerHTML = '<p class="small text-muted mb-0">None.</p>';

        $('cfp-patterns-sub').textContent = 'Share of claims paid by weeks since the test date (model), and yield = insurance paid ÷ expected amount on paid claims with test dates in the last ' + P.yield_months + ' months.';
        table($('cfp-patterns'), [
            { t: 'Insurer group', l: 1, f: function (x) { return esc(x.group); } }, { t: 'History claims', f: function (x) { return int(x.claims); } },
            { t: '% paid so far', f: function (x) { return pct(x.claims ? x.paidClaims / x.claims : null); } },
            { t: 'Median days to pay', f: function (x) { return x.medianDaysToPay === null ? '—' : int(x.medianDaysToPay); } },
            { t: 'Paid by wk 4', f: function (x) { return pct(x.paidByWeek4); } }, { t: 'by wk 13', f: function (x) { return pct(x.paidByWeek13); } },
            { t: 'by wk 52', f: function (x) { return pct(x.paidByWeek52); } }, { t: 'Yield', f: function (x) { return pct(x.yieldAll); } }], r.paymentPatterns);

        if (!S.btTouched) $('cfp-bt-asof').value = addDays(r.asOf, -91);
    }

    function drawChart(r) {
        var hist = r.actualLast13Weeks, wk = r.weekly, nh = hist.length, nw = wk.length;
        var z = function (n) { var a = []; for (var i = 0; i < n; i++) a.push(0); return a; };
        $('cfp-chart-title').textContent = 'Actual deposits (last ' + nh + ' weeks) and forecast (next ' + nw + ')';
        var data = {
            labels: hist.map(function (h) { return md(h.weekEnding); }).concat(wk.map(function (w) { return md(w.weekEnding); })),
            datasets: [
                { label: 'Actual deposits', backgroundColor: COL.actual, data: hist.map(function (h) { return h.total; }).concat(z(nw)) },
                { label: 'Claims already sent', backgroundColor: COL.open, data: z(nh).concat(wk.map(function (w) { return w.openClaims; })) },
                { label: 'Denials being worked / paid not posted', backgroundColor: COL.den, data: z(nh).concat(wk.map(function (w) { return w.denialsWorking + w.paidNotPosted; })) },
                { label: 'Recent and future tests', backgroundColor: COL.unb, data: z(nh).concat(wk.map(function (w) { return w.recentNotBilled + w.newBillings; })) }
            ]
        };
        if (typeof Chart === 'undefined') return;
        if (S.chart) S.chart.destroy();
        S.chart = new Chart($('cfp-chart'), {
            type: 'bar', data: data,
            options: {
                responsive: true, maintainAspectRatio: false, animation: false,
                scales: { x: { stacked: true, grid: { display: false } }, y: { stacked: true, ticks: { callback: function (v) { return money(v, 'k'); } } } },
                plugins: {
                    legend: { position: 'bottom', labels: { boxWidth: 12 } },
                    tooltip: { filter: function (i) { return i.raw > 0; }, callbacks: { label: function (i) { return i.dataset.label + ': ' + money(i.raw); } } }
                }
            }
        });
    }

    // ------------------------------------------------------------------ assumptions

    function syncControls(r) {
        var P = r.params;
        $('cfp-asof').value = r.asOf;
        $('cfp-den').value = Math.round(P.denial_working_share * 100); $('cfp-den-v').textContent = Math.round(P.denial_working_share * 100) + '%';
        $('cfp-vol').value = Math.round(P.volume_factor * 100); $('cfp-vol-v').textContent = Math.round(P.volume_factor * 100) + '%';
        $('cfp-unbilled').checked = !!P.include_unbilled;
        $('cfp-pnp').checked = !!P.paid_not_posted_share;
        $('cfp-aging').value = P.aging_basis === 'billed' ? 'billed' : 'dos';
        var adv = $('cfp-adv');
        if (!adv.childElementCount) {
            adv.innerHTML = ADV.map(function (a) {
                return '<label>' + esc(a[1]) + ' <input class="form-control form-control-sm" ' + (KIND[a[0]] === 'date' ? 'type="date"' : 'type="number" step="any" min="0"') +
                    ' data-adv="' + a[0] + '"></label>';
            }).join('');
        }
        adv.querySelectorAll('[data-adv]').forEach(function (inp) { var v = P[inp.dataset.adv]; inp.value = v === null || v === undefined ? '' : v; });
    }

    /** Sets or clears one what-if; a value equal to the lab's own is not sent. */
    function setOverride(name, value) {
        var base = S.labParams ? S.labParams[name] : undefined;
        if (value === base || (value === null && (base === null || base === undefined))) delete S.overrides[name];
        else S.overrides[name] = value;
    }

    var timer = null;
    function later() { clearTimeout(timer); timer = setTimeout(function () { run(false); }, 350); }

    $('cfp-den').addEventListener('input', function () { $('cfp-den-v').textContent = this.value + '%'; setOverride('denial_working_share', Number(this.value) / 100); later(); });
    $('cfp-vol').addEventListener('input', function () { $('cfp-vol-v').textContent = this.value + '%'; setOverride('volume_factor', Number(this.value) / 100); later(); });
    $('cfp-unbilled').addEventListener('change', function () { setOverride('include_unbilled', this.checked ? 1 : 0); run(false); });
    $('cfp-pnp').addEventListener('change', function () { setOverride('paid_not_posted_share', this.checked ? 1 : 0); run(false); });
    $('cfp-aging').addEventListener('change', function () { setOverride('aging_basis', this.value); run(false); });
    $('cfp-asof').addEventListener('change', function () { if (this.value) { S.asOf = this.value; S.btTouched = false; run(false); } });
    $('cfp-apply').addEventListener('click', function () {
        var bad = [];
        $('cfp-adv').querySelectorAll('[data-adv]').forEach(function (inp) {
            var k = inp.dataset.adv, v = inp.value.trim();
            if (KIND[k] === 'date') { setOverride(k, v || null); return; }
            if (v === '' || isNaN(Number(v)) || Number(v) < 0 || (KIND[k] === 'int' && Number(v) % 1 !== 0)) { bad.push(k); return; }
            setOverride(k, Number(v));
        });
        if (bad.length) { alertBox('Not applied: ' + bad.join(', ') + (bad.length > 1 ? ' need' : ' needs') + ' a number of 0 or more (whole numbers for weeks and months).', 'warning'); return; }
        run(false);
    });
    $('cfp-reset').addEventListener('click', function () { S.overrides = {}; S.asOf = null; S.btTouched = false; run(false); });
    if ($('cfp-refresh')) $('cfp-refresh').addEventListener('click', function () { run(true); });

    // ------------------------------------------------------------------ back-test

    $('cfp-bt-asof').addEventListener('change', function () { S.btTouched = true; });
    $('cfp-bt-run').addEventListener('click', function () {
        var seq = ++S.btSeq, slot = $('cfp-bt');
        slot.innerHTML = '<p class="small text-muted mb-0">Running&hellip;</p>';
        post(BT_URL, { lab: LAB, asOf: S.last ? S.last.result.asOf : S.asOf, params: S.overrides, backtestAsOf: $('cfp-bt-asof').value || null })
            .then(function (res) { if (seq === S.btSeq) renderBacktest(res.result); })
            .catch(function (err) { if (seq === S.btSeq) slot.innerHTML = '<div class="alert alert-warning small py-2 mb-0">' + esc(err.message) + '</div>'; });
    });

    function renderBacktest(v) {
        var B = v.result, d = B.differencePct, ok = d !== null && Math.abs(d) <= 0.10;
        var kpi = function (l, val, s) { return '<div class="col-md-4"><div class="cfp-kpi"><div class="l">' + l + '</div><div class="v">' + val + '</div><div class="s">' + (s || '') + '</div></div></div>'; };
        $('cfp-bt').innerHTML = '<div class="row g-3 mb-2">' +
            kpi('Forecast', money(B.forecastTotal, 'k'), 'as of ' + mdy(B.asOf)) +
            kpi('Actual', money(B.actualTotal, 'k'), v.weeks + ' weeks ending ' + mdy(B.weekly[B.weekly.length - 1].weekEnding)) +
            kpi('Difference', d === null ? '—' : (d >= 0 ? '+' : '') + pct(d),
                'average weekly miss ' + pct(B.meanAbsWeeklyMiss, 0) + (d === null ? '' : ' · <span class="badge ' + (ok ? 'bg-success' : 'bg-warning text-dark') + '">' + (ok ? 'within ±10%' : 'outside ±10%') + '</span>')) +
            '</div>' +
            (v.completeWeeks < v.weeks ? '<div class="alert alert-warning small py-2">Only ' + v.completeWeeks + ' of ' + v.weeks +
                ' weeks have happened by the data date, so the actual total is incomplete. Pick an earlier date for a full comparison.</div>' : '') +
            '<div class="cfp-chart sm"><canvas id="cfp-bt-chart"></canvas></div>';
        if (typeof Chart === 'undefined') return;
        if (S.btChart) S.btChart.destroy();
        S.btChart = new Chart($('cfp-bt-chart'), {
            type: 'bar',
            data: {
                labels: B.weekly.map(function (w) { return md(w.weekEnding); }),
                datasets: [
                    { type: 'line', label: 'Forecast', borderColor: COL.fc, backgroundColor: COL.fc, data: B.weekly.map(function (w) { return w.forecast; }), tension: 0, pointRadius: 3 },
                    { label: 'Actual', backgroundColor: COL.actual, data: B.weekly.map(function (w) { return w.actual; }) }
                ]
            },
            options: {
                responsive: true, maintainAspectRatio: false, animation: false,
                scales: { y: { ticks: { callback: function (x) { return money(x, 'k'); } } }, x: { grid: { display: false } } },
                plugins: { legend: { position: 'bottom', labels: { boxWidth: 12 } }, tooltip: { callbacks: { label: function (i) { return i.dataset.label + ': ' + money(i.raw); } } } }
            }
        });
    }

    // ------------------------------------------------------------------ downloads (plan Part 12)

    var DL_URL = { excel: root.dataset.exportExcelUrl, weekly: root.dataset.exportWeeklyUrl,
        performance: root.dataset.exportPerformanceUrl, claims: root.dataset.exportClaimsUrl };
    var dlBusy = false;

    /** The run shown (as-of and the accepted what-ifs), the back-test date for the workbook and the Performance tab's view. */
    function downloadQuery(kind) {
        var q = { lab: LAB, asOf: S.last ? S.last.result.asOf : S.asOf };
        if (Object.keys(S.good.overrides).length) q.params = JSON.stringify(S.good.overrides);
        if (kind === 'excel' && $('cfp-bt-asof').value) q.backtestAsOf = $('cfp-bt-asof').value;
        var pv = window.CashForecastPage.performanceView;
        if ((kind === 'excel' || kind === 'performance') && pv) {
            var v = pv();
            Object.keys(v).forEach(function (k) { q[k] = v[k]; });
        }
        return Object.keys(q).filter(function (k) { return q[k] !== null && q[k] !== undefined && q[k] !== ''; })
            .map(function (k) { return encodeURIComponent(k) + '=' + encodeURIComponent(q[k]); }).join('&');
    }

    function fileName(res, fallback) {
        var cd = res.headers.get('Content-Disposition') || '';
        var m = /filename\*=UTF-8''([^;]+)/i.exec(cd) || /filename="?([^";]+)"?/i.exec(cd);
        return m ? decodeURIComponent(m[1]) : fallback;
    }

    /** Fetches a file and saves it; errors (JSON or an HTML login page) go to the alert box. One at a time. */
    function download(href) {
        if (dlBusy) return;
        dlBusy = true;
        $('cfp-dl-btn').disabled = true;
        $('cfp-dl-label').textContent = 'Preparing…';
        fetch(href, { credentials: 'same-origin' }).then(function (r) {
            var type = r.headers.get('Content-Type') || '';
            if (!r.ok || type.indexOf('text/html') >= 0) {
                return r.text().then(function (t) {
                    var j = null;
                    try { j = JSON.parse(t); } catch (e) { j = null; }
                    throw new Error((j && j.error) || (r.ok ? 'The download failed; your session may have ended. Reload the page.' : 'The download failed (' + r.status + ').'));
                });
            }
            return r.blob().then(function (blob) {
                var a = document.createElement('a');
                a.href = URL.createObjectURL(blob);
                a.download = fileName(r, 'cash_forecast');
                document.body.appendChild(a);
                a.click();
                setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 1000);
            });
        }).catch(function (err) { alertBox(err.message); }).then(function () {
            dlBusy = false;
            $('cfp-dl-btn').disabled = false;
            $('cfp-dl-label').textContent = 'Download';
        });
    }

    root.querySelectorAll('[data-dl]').forEach(function (b) {
        b.addEventListener('click', function () {
            var kind = this.dataset.dl, url = DL_URL[kind];
            if (!url || !S.last) return;
            download(url + '?' + downloadQuery(kind));
        });
    });

    // The workbooks LRN.SnapshotGenerator stored for the lab's last weeks (plan Part 13): listed once, under the downloads.
    var WEEKLY_LIST = root.dataset.weeklyListUrl, WEEKLY_FILE = root.dataset.weeklyFileUrl;
    if (WEEKLY_LIST && WEEKLY_FILE) {
        fetch(WEEKLY_LIST + '?lab=' + encodeURIComponent(LAB), { credentials: 'same-origin' }).then(function (r) {
            return r.ok && (r.headers.get('Content-Type') || '').indexOf('json') >= 0 ? r.json() : null;
        }).then(function (j) {
            var list = j && j.workbooks ? j.workbooks : [];
            if (!list.length) return;
            var end = $('cfp-weekly-end');
            list.forEach(function (w) {
                var li = document.createElement('li');
                var b = document.createElement('button');
                b.type = 'button';
                b.className = 'dropdown-item';
                b.dataset.weeklyId = w.id;
                b.innerHTML = '<i class="bi bi-calendar-week"></i> ' + esc(w.weekFolder || w.snapshotDate) +
                    (w.expectedTotal !== null && w.expectedTotal !== undefined ? ' <span class="text-muted">· ' + esc(money(w.expectedTotal)) + '</span>' : '');
                b.title = 'As of ' + (w.asOf || w.snapshotDate) + (w.runId ? ' · run ' + w.runId : '');
                b.addEventListener('click', function () {
                    download(WEEKLY_FILE + '?lab=' + encodeURIComponent(LAB) + '&id=' + encodeURIComponent(this.dataset.weeklyId));
                });
                li.appendChild(b);
                end.parentNode.insertBefore(li, end);
            });
            $('cfp-weekly-head').classList.remove('d-none');
            end.classList.remove('d-none');
        }).catch(function () { /* the stored workbooks are optional; the live downloads still work */ });
    }

    // ------------------------------------------------------------------ shared with the Performance tab

    var listeners = [];
    window.CashForecastPage = {
        lab: LAB, post: post, esc: esc, money: money, pct: pct, int: int, alert: alertBox,
        /** The as-of and what-ifs of the forecast shown, so other tabs score the same run. */
        runRequest: function () {
            return { lab: LAB, asOf: S.last ? S.last.result.asOf : S.asOf, params: JSON.parse(JSON.stringify(S.good.overrides)) };
        },
        last: function () { return S.last; },
        onRun: function (fn) { listeners.push(fn); }
    };

    run(false);
})();
