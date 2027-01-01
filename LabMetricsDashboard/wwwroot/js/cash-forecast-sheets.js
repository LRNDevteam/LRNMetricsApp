/*
 * Cash Forecast page: the reporting team's other workbook sheets (PNC_Cash_Forecast_12.17.2026.xlsx) as tabs —
 * Not yet billed, Rates & payment chance, Claim detail, Not credentialed (their "Carelon Impact"), Monthly trend,
 * Assumptions & how it works. Renders POST /CashForecast/Sheets and /CashForecast/ClaimRows for the run shown on the
 * Forecast tab (same as-of and what-ifs); every number is computed server-side.
 */
(function () {
    'use strict';
    var root = document.getElementById('cfp');
    var page = window.CashForecastPage;
    if (!root || !page) return;

    var SHEETS_URL = root.dataset.sheetsUrl, CLAIMS_URL = root.dataset.claimRowsUrl;
    var esc = page.esc, money = page.money, pct = page.pct, int = page.int, table = page.table, mdy = page.mdy, md = page.md, sum = page.sum, heat = page.heat;
    var S = { seq: 0, run: null, sheets: null, cd: { page: 1, seq: 0, key: null }, trendChart: null };

    function $(id) { return document.getElementById(id); }
    function status(msg, warn) {
        root.querySelectorAll('.cfp-sheet-status').forEach(function (el) {
            el.className = 'cfp-sheet-status ' + (warn ? 'alert alert-warning small py-2' : 'cfp-loading') + (msg ? '' : ' d-none');
            el.textContent = msg || '';
        });
    }
    function num(v, d) { return v === null || v === undefined ? '—' : Number(v).toFixed(d === undefined ? 4 : d); }
    function kpi(l, v, s) { return '<div class="col-md-6 col-xl-3"><div class="cfp-kpi"><div class="l">' + l + '</div><div class="v">' + v + '</div><div class="s">' + (s || '') + '</div></div></div>'; }

    // ------------------------------------------------------------------ load with each forecast run

    page.onRun(function (res) {
        S.run = res.result;
        var seq = ++S.seq;
        status('Loading…');
        page.post(SHEETS_URL, page.runRequest()).then(function (out) {
            if (seq !== S.seq) return;
            S.sheets = out.result;
            status(null);
            renderAll();
        }).catch(function (err) {
            if (seq === S.seq) status(err.message, true);
        });
        if (CLAIMS_URL) { S.cd.page = 1; S.cd.key = null; if (claimsVisible()) loadClaims(); }
    });

    function renderAll() {
        var r = S.run, x = S.sheets;
        renderNotYetBilled(r, x);
        renderRates(r, x);
        renderImpact(r, x);
        renderTrend(r, x);
        renderAssumptions(r, x);
        renderHow(r, x);
    }

    // ------------------------------------------------------------------ not yet billed

    function renderNotYetBilled(r, x) {
        var v = x.notYetBilled, nw = r.weekly.length, gap = v.recentWeeks.length;
        $('cfp-nyb-sub').textContent = 'Normal week = expected amount billed for DOS ' + mdy(v.normalFrom) + ' to ' + mdy(v.normalTo) + ', divided by ' + v.runRateWeeks +
            '. Recent tests = the shortfall against a normal week in the last ' + gap + ' weeks of DOS. Future tests = one normal week of tests in each forecast week.' +
            (v.factor !== 1 ? ' Cash is × ' + pct(v.factor, 0) + ' (test volume and “include recent and future tests”).' : '');
        drawNyb();
    }

    function drawNyb() {
        if (!S.sheets) return;
        var r = S.run, v = S.sheets.notYetBilled, nw = r.weekly.length, view = $('cfp-nyb-view').value;
        var q = ($('cfp-nyb-q').value || '').toLowerCase();
        var rows = v.rows.filter(function (x) { return !q || (x.group + ' ' + x.testCategory).toLowerCase().indexOf(q) >= 0; });
        var cols = [{ t: 'Payer group', l: 1, f: function (x) { return esc(x.group); } }, { t: 'Panel', l: 1, f: function (x) { return esc(x.testCategory); } }];
        var foot = ['Total', ''];
        if (view === 'summary') {
            var lab = function (w) { return md(w.from) + '–' + md(w.to); };
            cols.push({ t: 'Expected, ' + v.runRateWeeks + ' weeks', f: function (x) { return money(x.expectedRunRateWeeks); } },
                { t: 'Normal week', f: function (x) { return money(x.normalWeek); } });
            foot.push(money(sum(rows, function (x) { return x.expectedRunRateWeeks; })), money(sum(rows, function (x) { return x.normalWeek; })));
            v.recentWeeks.forEach(function (w, j) {
                cols.push({ t: 'Billed: DOS ' + lab(w), f: function (x) { return money(x.billed[j]); } });
                foot.push(money(sum(rows, function (x) { return x.billed[j]; })));
            });
            v.recentWeeks.forEach(function (w, j) {
                cols.push({ t: 'Missing: DOS ' + lab(w), f: function (x) { return money(x.missing[j]); } });
                foot.push(money(sum(rows, function (x) { return x.missing[j]; })));
            });
            cols.push({ t: 'Yield', f: function (x) { return num(x.yield); } },
                { t: 'Recent tests total', f: function (x) { return money(x.recentTotal); } },
                { t: 'Future tests total', f: function (x) { return money(x.futureTotal); } },
                { t: nw + '-week cash', f: function (x) { return '<b>' + money(x.recentTotal + x.futureTotal) + '</b>'; } });
            foot.push('', money(sum(rows, function (x) { return x.recentTotal; })), money(sum(rows, function (x) { return x.futureTotal; })),
                money(sum(rows, function (x) { return x.recentTotal + x.futureTotal; })));
        } else {
            var key = view === 'recent' ? 'recent' : 'future';
            for (var k = 0; k < nw; k++) (function (k) {
                cols.push({ t: 'Week ' + (k + 1) + ' (' + md(r.weekly[k].weekEnding) + ')', f: function (x) { return money(x[key][k]); } });
                foot.push(money(sum(rows, function (x) { return x[key][k]; })));
            })(k);
            cols.push({ t: 'Total', f: function (x) { return '<b>' + money(x[key + 'Total']) + '</b>'; } });
            foot.push(money(sum(rows, function (x) { return x[key + 'Total']; })));
        }
        table($('cfp-nyb'), cols, rows, [{ cells: foot }]);
    }
    $('cfp-nyb-view').addEventListener('change', drawNyb);
    $('cfp-nyb-q').addEventListener('input', drawNyb);

    // ------------------------------------------------------------------ weekly rates and payment chance

    function renderRates(r, x) {
        var labels = x.ageBuckets, groups = r.paymentPatterns;
        var rows = groups.map(function (g) { return { group: g.group, rates: g.weeklyRateByAgeBucket }; });
        var max = 0;
        rows.forEach(function (g) { g.rates.forEach(function (v) { if (v > max) max = v; }); });
        var cols = [{ t: 'Payer group', l: 1, f: function (g) { return esc(g.group); } }];
        labels.forEach(function (lb, i) {
            cols.push({ t: lb.replace('-', '–'), cls: 'heat', st: function (g) { return heat(g.rates[i], max); }, f: function (g) { return num(g.rates[i]); } });
        });
        table($('cfp-rates'), cols, rows,
            [{ cells: ['All payers (used when a group has too few unpaid weeks)'].concat(labels.map(function (lb, i) { return num(r.pooledRate[i]); })) }],
            { groups: [{ t: '' }, { t: 'Claim age (weeks since the test)', span: labels.length }] });

        var sel = $('cfp-chance-group'), keep = sel.value;
        var names = groups.map(function (g) { return g.group; });
        sel.innerHTML = names.map(function (n) { return '<option>' + esc(n) + '</option>'; }).join('');
        if (names.indexOf(keep) >= 0) sel.value = keep;
        drawChance();
    }

    function drawChance() {
        if (!S.sheets) return;
        var g = $('cfp-chance-group').value, nw = S.run.weekly.length;
        var rows = S.sheets.paymentChance.filter(function (c) { return c.group === g; });
        var max = 0;
        rows.forEach(function (c) { c.weekly.forEach(function (v) { if (v > max) max = v; }); });
        var cols = [{ t: 'Age today (weeks)', l: 1, f: function (c) { return c.ageWeeks + (c.ageWeeks === 1 ? ' week' : ' weeks'); } }];
        for (var k = 0; k < nw; k++) (function (k) {
            cols.push({ t: md(S.run.weekly[k].weekEnding), cls: 'heat', st: function (c) { return heat(c.weekly[k], max); }, f: function (c) { return num(c.weekly[k]); } });
        })(k);
        cols.push({ t: 'Paid within ' + nw + ' weeks', f: function (c) { return '<b>' + pct(c.paidWithin) + '</b>'; } });
        table($('cfp-chance'), cols, rows, null,
            { groups: [{ t: '' }, { t: 'Forecast week ending', span: nw }, { t: '' }] });
    }
    $('cfp-chance-group').addEventListener('change', drawChance);

    // ------------------------------------------------------------------ not credentialed

    function renderImpact(r, x) {
        var im = x.impact;
        $('cfp-nc-tabitem').classList.toggle('d-none', !im);
        if (!im) { $('cfp-note-nc').innerHTML = ''; return; }
        var who = im.payers.join(', '), nw = r.weekly.length;
        var diff = im.totalWithoutRule - im.totalWithRule;
        $('cfp-note-nc').innerHTML = '<div class="alert alert-info small py-2">' + esc(who) + (im.payers.length > 1 ? ' are' : ' is') +
            ' forecast at $0 because of the Not Credentialed rule, but ' + (im.payers.length > 1 ? 'they' : 'it') + ' paid <b>' + money(im.paidLast13Weeks) +
            '</b> in the last 13 weeks. If ' + (im.payers.length > 1 ? 'they keep' : 'it keeps') + ' paying, the ' + nw + '-week total is about <b>' +
            money(im.totalWithoutRule) + '</b> instead of <b>' + money(im.totalWithRule) + '</b>. See the Not credentialed tab.</div>';

        $('cfp-nc-tab').textContent = 'Not credentialed (' + (im.payers.length === 1 ? im.payers[0] : im.payers.length + ' payers') + ')';
        $('cfp-nc-sub').textContent = 'Two full runs of the model. “Treated as normal payers” gives ' + who +
            ' its own payer group like any other payer; every other rule is the same.';
        $('cfp-nc-kpis').innerHTML = kpi('Forecast, at $0 (the rule)', money(im.totalWithRule), nw + ' weeks') +
            kpi('Treated as normal payers', money(im.totalWithoutRule), nw + ' weeks') +
            kpi('Difference', money(diff), 'what the rule leaves out') +
            kpi('Paid, last 13 weeks', money(im.paidLast13Weeks), 'by ' + esc(who));

        var n = 0, rows = im.withRule.map(function (w, i) { return { w: w, o: im.withoutRule[i] }; });
        table($('cfp-nc-fc'), [{ t: 'Week', f: function () { return ++n; } }, { t: 'Week ending', l: 1, f: function (x) { return mdy(x.w.weekEnding); } },
            { t: 'At $0 (the rule)', f: function (x) { return money(x.w.total); } }, { t: 'Treated as normal payers', f: function (x) { return money(x.o ? x.o.total : 0); } },
            { t: 'Difference', f: function (x) { return money((x.o ? x.o.total : 0) - x.w.total); } }], rows,
            [{ cells: ['Total', '', money(im.totalWithRule), money(im.totalWithoutRule), money(diff)] }]);

        var a = im.actualLast13Weeks;
        table($('cfp-nc-act'), [{ t: 'Week ending', l: 1, f: function (h) { return mdy(h.weekEnding); } },
            { t: 'Forecast payers', f: function (h) { return money(h.total); } }, { t: 'Not credentialed', f: function (h) { return money(h.notCredentialed); } },
            { t: 'Total', f: function (h) { return '<b>' + money(h.total + h.notCredentialed) + '</b>'; } }], a,
            [{ cells: ['Total', money(sum(a, function (h) { return h.total; })), money(sum(a, function (h) { return h.notCredentialed; })),
                money(sum(a, function (h) { return h.total + h.notCredentialed; }))] }]);

        $('cfp-nc-bt-title').textContent = 'Past-date check with ' + who + ' as normal payers';
        table($('cfp-nc-bt'), [{ t: 'Made on', l: 1, f: function (b) { return mdy(b.asOf); } }, { t: 'Forecast', f: function (b) { return money(b.forecast); } },
            { t: 'Actual', f: function (b) { return money(b.actual); } },
            { t: 'Difference', f: function (b) { return b.differencePct === null ? '—' : (b.differencePct >= 0 ? '+' : '') + pct(b.differencePct); } }], im.backtests);
    }

    // ------------------------------------------------------------------ monthly trend

    function renderTrend(r, x) {
        var rows = x.monthlyTrend, nc = rows.some(function (m) { return m.ncClaims > 0; });
        $('cfp-trend-sub').textContent = 'Billed insurance claims by month of test (DOS), up to ' + mdy(r.asOf) + '. Recent months are still being paid.' +
            (r.expectedAmountMethod === 'group_panel_mode' ? ' Expected amounts use the last months of payments, so older months are priced at current amounts.' : '') +
            (nc ? ' Not-credentialed payers are shown apart.' : '');
        var pc = function (c, e) { return e > 0 ? pct(c / e) : '—'; };
        var cols = [{ t: 'Month', l: 1, f: function (m) { return m.month; } },
            { t: 'Claims', f: function (m) { return int(m.claims); } }, { t: 'Expected', f: function (m) { return money(m.expected); } },
            { t: 'Collected', f: function (m) { return money(m.collected); } }, { t: 'Collected %', f: function (m) { return pc(m.collected, m.expected); } }];
        var T = function (f) { return sum(rows, f); };
        var foot = ['Total', int(T(function (m) { return m.claims; })), money(T(function (m) { return m.expected; })), money(T(function (m) { return m.collected; })),
            pc(T(function (m) { return m.collected; }), T(function (m) { return m.expected; }))];
        if (nc) {
            cols.push({ t: 'Not credentialed: claims', f: function (m) { return int(m.ncClaims); } }, { t: 'Expected', f: function (m) { return money(m.ncExpected); } },
                { t: 'Collected', f: function (m) { return money(m.ncCollected); } }, { t: 'Collected %', f: function (m) { return pc(m.ncCollected, m.ncExpected); } });
            foot.push(int(T(function (m) { return m.ncClaims; })), money(T(function (m) { return m.ncExpected; })), money(T(function (m) { return m.ncCollected; })),
                pc(T(function (m) { return m.ncCollected; }), T(function (m) { return m.ncExpected; })));
        }
        table($('cfp-trend'), cols, rows, [{ cells: foot }]);

        if (typeof Chart === 'undefined') return;
        if (S.trendChart) S.trendChart.destroy();
        S.trendChart = new Chart($('cfp-trend-chart'), {
            type: 'bar',
            data: {
                labels: rows.map(function (m) { return m.month; }),
                datasets: [{ label: 'Expected', backgroundColor: '#B7C3C9', data: rows.map(function (m) { return m.expected; }) },
                    { label: 'Collected', backgroundColor: '#0F6B66', data: rows.map(function (m) { return m.collected; }) }]
            },
            options: {
                responsive: true, maintainAspectRatio: false, animation: false,
                scales: { y: { ticks: { callback: function (v) { return money(v); } } }, x: { grid: { display: false } } },
                plugins: { legend: { position: 'bottom', labels: { boxWidth: 12 } }, tooltip: { callbacks: { label: function (i) { return i.dataset.label + ': ' + money(i.raw); } } } }
            }
        });
    }

    // ------------------------------------------------------------------ assumptions and how it works

    function renderAssumptions(r, x) {
        table($('cfp-assume'), [{ t: 'Setting', l: 1, f: function (a) { return esc(a.setting); } }, { t: 'Value', l: 1, f: function (a) { return '<b>' + esc(a.value) + '</b>'; } },
            { t: 'Change it', l: 1, f: function (a) { return a.live ? '<span class="badge bg-warning text-dark">What-if</span>' : '<span class="badge bg-light text-dark border">Lab configuration</span>'; } },
            { t: 'What it does', l: 1, f: function (a) { return esc(a.whatItDoes); } }], x.assumptions);
    }

    function renderHow(r, x) {
        var P = r.params, nw = r.weekly.length, v = x.notYetBilled, gap = v.recentWeeks.length;
        var method = r.expectedAmountMethod === 'group_panel_mode' ? 'Sum of the most common insurance line payment (mode) for each CPT on the claim, by payer group and panel.'
            : r.expectedAmountMethod === 'payer_group_mode' ? 'Sum of the most common payment for each CPT by payer group.'
            : r.expectedAmountMethod === 'fee_schedule' ? 'Fee schedule rate × units for each CPT on the claim.'
            : 'Sum of the most common paid amount for each CPT on the claim.';
        var steps = [
            ['1. Expected amount', method, 'Claim detail'],
            ['2. Yield', 'Insurance paid ÷ expected amount on paid claims with DOS in the last ' + P.yield_months + ' months, by payer group and panel. Under ' +
                P.min_paid_for_yield + ' paid claims, the payer group yield, else the overall yield, is used.', 'Forecast: payment patterns'],
            ['3. Share counted', 'Open billed claims 100%; denials being worked ' + pct(P.denial_working_share, 0) + '; paid, not posted ' +
                pct(P.paid_not_posted_share, 0) + '; excluded classes 0%.', 'Assumptions; Forecast: open claims'],
            ['4. Chance of payment each week', 'Weekly rate for the payer group at the claim’s age × chance it is still unpaid.', 'Rates & payment chance'],
            ['5. Cash from open claims', 'Expected amount × yield × share counted × chance of payment.', 'Claim detail'],
            ['6. Recent tests not yet billed', 'For each of the last ' + gap + ' weeks: normal week − amount already billed (never below 0). Then steps 2 and 4.', 'Not yet billed'],
            ['7. Future tests', 'One normal week of tests in each forecast week, starting at age 0. Then steps 2 and 4.', 'Not yet billed'],
            ['8. Total', 'Steps 5 + 6 + 7 for each week. Week 1 is ' + mdy(addDays(r.asOf, 1)) + ' to ' + mdy(r.weekly[0].weekEnding) + '.', 'Forecast: weekly forecast']
        ];
        var wk = r.weekly, T = function (f) { return sum(wk, f); };
        var nybRecent = sum(v.rows, function (y) { return y.recentTotal; }), nybFuture = sum(v.rows, function (y) { return y.futureTotal; });
        var groupsTotal = sum(r.byPayerGroup, function (g) { return g.total; }) + T(function (w) { return w.recentNotBilled + w.paidNotPosted; });
        var checks = [
            ['Weekly rows add up to the ' + nw + '-week total', T(function (w) { return w.total; }), r.cards.total],
            ['By insurer group (with recent tests and paid, not posted) = total', groupsTotal, r.cards.total],
            ['Not yet billed: recent tests = weekly column', nybRecent, T(function (w) { return w.recentNotBilled; })],
            ['Not yet billed: future tests = weekly column', nybFuture, T(function (w) { return w.newBillings; })]
        ];
        $('cfp-how').innerHTML = '';
        table($('cfp-how'), [{ t: 'Step', l: 1, f: function (s) { return '<b>' + esc(s[0]) + '</b>'; } }, { t: 'Calculation', l: 1, f: function (s) { return esc(s[1]); } },
            { t: 'Where', l: 1, f: function (s) { return esc(s[2]); } }], steps,
            [{ cls: 'table-light', cells: ['<b>Checks</b>', 'This page', 'Result'] }].concat(checks.map(function (c) {
                var ok = Math.abs(c[1] - c[2]) < 0.01;
                return { cls: 'cfp-check', cells: [esc(c[0]), money(c[1], 'c') + ' vs ' + money(c[2], 'c'), ok ? '<span class="badge bg-success">Match</span>' : '<span class="badge bg-danger">Different</span>'] };
            })));
    }

    function addDays(iso, n) { var d = new Date(iso + 'T00:00:00Z'); d.setUTCDate(d.getUTCDate() + n); return d.toISOString().slice(0, 10); }

    // ------------------------------------------------------------------ claim detail (claim-level: role-gated)

    function claimsVisible() { var p = $('cfp-tab-claims'); return p && p.classList.contains('active'); }

    function loadClaims() {
        if (!CLAIMS_URL || !S.run) return;
        var req = page.runRequest();
        req.page = S.cd.page; req.pageSize = Number($('cfp-cd-size').value); req.search = $('cfp-cd-q').value || null;
        req['class'] = $('cfp-cd-class').value || null; req.group = $('cfp-cd-group').value || null; req.sort = $('cfp-cd-sort').value;
        var seq = ++S.cd.seq;
        $('cfp-cd-sum').textContent = 'Loading…';
        page.post(CLAIMS_URL, req).then(function (out) {
            if (seq !== S.cd.seq) return;
            renderClaims(out.result);
        }).catch(function (err) {
            if (seq === S.cd.seq) $('cfp-cd-sum').innerHTML = '<span class="text-danger">' + esc(err.message) + '</span>';
        });
    }

    function fill(sel, list) {
        var keep = sel.value;
        sel.innerHTML = '<option value="">All</option>' + list.map(function (v) { return '<option>' + esc(v) + '</option>'; }).join('');
        if (list.indexOf(keep) >= 0) sel.value = keep;
    }

    function renderClaims(p) {
        var nw = S.run.weekly.length;
        var key = S.run.asOf + JSON.stringify(page.runRequest().params);
        if (S.cd.key !== key) { fill($('cfp-cd-class'), p.classes); fill($('cfp-cd-group'), p.groups); S.cd.key = key; }
        var pages = Math.max(1, Math.ceil(p.total / p.pageSize));
        $('cfp-cd-sum').innerHTML = '<b>' + int(p.total) + '</b> claims · expected amount <b>' + money(p.totalExpected, 'c') + '</b> · ' + nw + '-week cash <b>' + money(p.totalCash, 'c') + '</b>';
        $('cfp-cd-page').textContent = 'Page ' + p.page + ' of ' + pages;
        $('cfp-cd-prev').disabled = p.page <= 1;
        $('cfp-cd-next').disabled = p.page >= pages;
        var cols = [
            { t: 'Claim ID', l: 1, f: function (c) { return esc(c.claimId); } }, { t: 'Payer', l: 1, f: function (c) { return esc(c.payer); } },
            { t: 'Payer group', l: 1, f: function (c) { return esc(c.group); } }, { t: 'Panel', l: 1, f: function (c) { return esc(c.panel); } },
            { t: 'DOS', f: function (c) { return mdy(c.dos); } }, { t: 'First billed date', f: function (c) { return c.firstBilled ? mdy(c.firstBilled) : '—'; } },
            { t: 'Age (days)', f: function (c) { return int(c.ageDays); } }, { t: 'Work status', l: 1, f: function (c) { return esc(c.workStatus); } },
            { t: 'Forecast class', l: 1, f: function (c) { return esc(c.forecastClass); } }, { t: 'Expected amount', f: function (c) { return money(c.expectedAmount, 'c'); } },
            { t: 'Yield', f: function (c) { return num(c.yield); } }, { t: 'Amount if paid', f: function (c) { return money(c.amountIfPaid, 'c'); } },
            { t: 'Share counted', f: function (c) { return pct(c.shareCounted, 0); } }, { t: 'Age (weeks)', f: function (c) { return c.ageWeeks; } },
            { t: 'Chance paid in ' + nw + ' weeks', f: function (c) { return pct(c.chancePaid); } }
        ];
        for (var k = 0; k < nw; k++) (function (k) { cols.push({ t: 'Week ' + (k + 1), f: function (c) { return money(c.weekly[k], 'c'); } }); })(k);
        cols.push({ t: nw + '-week total', f: function (c) { return '<b>' + money(c.total, 'c') + '</b>'; } });
        table($('cfp-cd'), cols, p.rows);
    }

    if (CLAIMS_URL) {
        var t = null, again = function () { S.cd.page = 1; loadClaims(); };
        $('cfp-cd-q').addEventListener('input', function () { clearTimeout(t); t = setTimeout(again, 350); });
        ['cfp-cd-class', 'cfp-cd-group', 'cfp-cd-sort', 'cfp-cd-size'].forEach(function (id) { $(id).addEventListener('change', again); });
        $('cfp-cd-prev').addEventListener('click', function () { S.cd.page--; loadClaims(); });
        $('cfp-cd-next').addEventListener('click', function () { S.cd.page++; loadClaims(); });
        $('cfp-claims-tab').addEventListener('shown.bs.tab', function () { if (S.run) loadClaims(); });
    }
})();
