/*
 * CashForecastUI — drop-in forecast panel for the client dashboards. Needs cashforecast.js loaded first. No other dependencies.
 *
 *   CashForecastUI.mount(document.getElementById('cash'), { claims, config, issues });
 *
 * claims = CashForecast.standardise(rows, config).claims ; config = client configuration (as_of, maps, params).
 * Renders: assumptions, KPIs, weekly chart (actual vs forecast), weekly table, payer groups, open-claim classes,
 * non-paying payers, payment patterns, back-test, CSV downloads and the data-quality report.
 */
(function (root) {
  'use strict';
  var CSS = '' +
    '.cfx{--ink:#0E2438;--teal:#0F6B66;--teal2:#7FC4BD;--amber:#DE9C33;--coral:#C85A4E;--mist:#EEF2F4;--line:#DDE3E6;--muted:#5C6E79;' +
    'font:14px/1.45 system-ui,-apple-system,Segoe UI,Roboto,Arial,sans-serif;color:var(--ink)}' +
    '.cfx *{box-sizing:border-box}.cfx h3{font-size:16px;margin:0 0 2px}.cfx .sub{color:var(--muted);font-size:12.5px;margin:0 0 12px}' +
    '.cfx .card{background:#fff;border:1px solid var(--line);border-radius:12px;padding:16px 18px;margin:0 0 16px}' +
    '.cfx .eyebrow{font-size:11px;font-weight:700;letter-spacing:.08em;text-transform:uppercase;color:var(--teal);margin-bottom:4px}' +
    '.cfx .kpis{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:12px;margin:0 0 16px}' +
    '.cfx .kpi{background:#fff;border:1px solid var(--line);border-radius:12px;padding:14px 16px}' +
    '.cfx .kpi .l{font-size:11.5px;font-weight:700;letter-spacing:.05em;text-transform:uppercase;color:var(--muted)}' +
    '.cfx .kpi .v{font-size:26px;font-weight:700;margin:4px 0 2px;font-variant-numeric:tabular-nums}.cfx .kpi .s{font-size:12.5px;color:var(--muted)}' +
    '.cfx .ctl{display:flex;flex-wrap:wrap;gap:14px 22px;align-items:center;font-size:13px}' +
    '.cfx .ctl input[type=range]{width:120px;vertical-align:middle}.cfx .ctl input[type=date],.cfx .ctl select,.cfx .adv input{font:inherit;padding:3px 6px;border:1px solid var(--line);border-radius:6px}' +
    '.cfx button{font:inherit;font-size:13px;padding:6px 12px;border-radius:8px;border:1px solid var(--teal);background:#fff;color:var(--teal);cursor:pointer}' +
    '.cfx button.pri{background:var(--teal);color:#fff}.cfx button:hover{filter:brightness(.95)}' +
    '.cfx details.adv{margin-top:10px}.cfx details.adv summary{cursor:pointer;color:var(--teal);font-size:13px}' +
    '.cfx .adv-grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(250px,1fr));gap:8px 18px;margin-top:10px;font-size:12.5px}' +
    '.cfx .adv-grid label{display:flex;justify-content:space-between;gap:8px;align-items:center}.cfx .adv-grid input{width:96px}' +
    '.cfx .tw{overflow-x:auto}.cfx table{border-collapse:collapse;width:100%;font-size:13px;font-variant-numeric:tabular-nums}' +
    '.cfx th{background:var(--mist);text-align:right;font-weight:600;padding:7px 10px;border-bottom:1px solid var(--line);white-space:nowrap}' +
    '.cfx td{text-align:right;padding:6px 10px;border-bottom:1px solid var(--line);white-space:nowrap}.cfx th.l,.cfx td.l{text-align:left;white-space:normal}' +
    '.cfx tr.tot td{font-weight:700;background:#F7F9FA}.cfx .sw{display:inline-block;width:10px;height:10px;border-radius:2px;margin-right:6px;vertical-align:-1px}' +
    '.cfx .legend{display:flex;flex-wrap:wrap;gap:14px;font-size:12.5px;color:var(--muted);margin-top:6px}' +
    '.cfx .note{background:#F1F8F7;border:1px solid #CFE6E3;border-radius:10px;padding:10px 14px;font-size:13px;margin:0 0 16px}' +
    '.cfx .warn{background:#FDF6EA;border-color:#F2DDB5}.cfx .grid2{display:grid;grid-template-columns:1fr 1fr;gap:16px}' +
    '.cfx svg text{font-family:inherit}' +
    '@media (max-width:900px){.cfx .kpis{grid-template-columns:repeat(2,minmax(0,1fr))}.cfx .grid2{grid-template-columns:1fr}}' +
    '@media (max-width:520px){.cfx .kpis{grid-template-columns:1fr}}';
  var COL = { actual: '#B7C3C9', open: '#0F6B66', den: '#DE9C33', unb: '#7FC4BD', fc: '#0F6B66' };

  function esc(s) { return String(s === null || s === undefined ? '' : s).replace(/[&<>"]/g, function (c) { return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]; }); }
  function money(v, dp) { var a = Math.abs(v), s = v < 0 ? '-' : ''; if (dp === 'k') return a >= 1e6 ? s + '$' + (a / 1e6).toFixed(2) + 'M' : a >= 1e3 ? s + '$' + (a / 1e3).toFixed(a >= 1e5 ? 0 : 1) + 'K' : s + '$' + a.toFixed(0); return s + '$' + a.toLocaleString('en-US', { maximumFractionDigits: 0 }); }
  function pct(v, d) { return v === null || v === undefined || isNaN(v) ? '—' : (v * 100).toFixed(d === undefined ? 1 : d) + '%'; }
  function int(v) { return Math.round(v).toLocaleString('en-US'); }
  function md(iso) { return iso.slice(5, 7) + '/' + iso.slice(8, 10); }
  function mdy(iso) { return iso.slice(5, 7) + '/' + iso.slice(8, 10) + '/' + iso.slice(0, 4); }
  function sum(v) { return v.reduce(function (s, x) { return s + x; }, 0); }
  function table(cols, rows, foot) {
    return '<div class="tw"><table><thead><tr>' + cols.map(function (c) { return '<th class="' + (c.l ? 'l' : '') + '">' + esc(c.t) + '</th>'; }).join('') + '</tr></thead><tbody>' +
      rows.map(function (r) { return '<tr>' + cols.map(function (c) { return '<td class="' + (c.l ? 'l' : '') + '">' + c.f(r) + '</td>'; }).join('') + '</tr>'; }).join('') +
      (foot ? '<tr class="tot">' + foot.map(function (x, i) { return '<td class="' + (cols[i].l ? 'l' : '') + '">' + x + '</td>'; }).join('') + '</tr>' : '') + '</tbody></table></div>';
  }
  function download(name, text) {
    var b = new Blob([text], { type: 'text/csv' }), a = document.createElement('a');
    a.href = URL.createObjectURL(b); a.download = name; document.body.appendChild(a); a.click();
    setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 500);
  }

  /* stacked bar chart, drawn as an SVG string */
  function barChart(labels, series, opts) {
    opts = opts || {};
    var W = 900, H = opts.h || 300, L = 64, R = 14, T = 14, B = 40, n = labels.length;
    var tot = labels.map(function (_, i) { return sum(series.filter(function (s) { return s.stack !== false; }).map(function (s) { return s.data[i] || 0; })); });
    var line = series.filter(function (s) { return s.stack === false; })[0];
    var max = Math.max.apply(null, tot.concat(line ? line.data : [0]).concat([1]));
    var step = Math.pow(10, Math.floor(Math.log10(max / 4))), nice = [1, 2, 2.5, 5, 10].map(function (m) { return m * step; }).filter(function (s) { return max / s <= 5; })[0] || step * 10;
    var top = Math.ceil(max / nice) * nice, y = function (v) { return T + (H - T - B) * (1 - v / top); };
    var bw = (W - L - R) / n, out = '<svg viewBox="0 0 ' + W + ' ' + H + '" width="100%" role="img" aria-label="' + esc(opts.label || 'chart') + '">';
    for (var g = 0; g <= top + 1e-9; g += nice) out += '<line x1="' + L + '" x2="' + (W - R) + '" y1="' + y(g) + '" y2="' + y(g) + '" stroke="#E6EBEE"/><text x="' + (L - 8) + '" y="' + (y(g) + 4) + '" text-anchor="end" font-size="11" fill="#5C6E79">' + money(g, 'k') + '</text>';
    if (opts.split !== undefined) out += '<line x1="' + (L + bw * opts.split) + '" x2="' + (L + bw * opts.split) + '" y1="' + T + '" y2="' + (H - B) + '" stroke="#0E2438" stroke-dasharray="4 4" stroke-width="1"/><text x="' + (L + bw * opts.split + 6) + '" y="' + (T + 11) + '" font-size="11" fill="#0E2438">forecast →</text>';
    labels.forEach(function (lab, i) {
      var acc = 0, x = L + bw * i + bw * 0.14, w = bw * 0.72, tip = lab + ': ' + money(tot[i]);
      series.forEach(function (s) {
        if (s.stack === false) return; var v = s.data[i] || 0; if (v <= 0) return;
        out += '<rect x="' + x.toFixed(1) + '" y="' + y(acc + v).toFixed(1) + '" width="' + w.toFixed(1) + '" height="' + (y(acc) - y(acc + v)).toFixed(1) + '" fill="' + s.color + '"><title>' + esc(lab + ' · ' + s.name + ': ' + money(v)) + '</title></rect>';
        acc += v;
      });
      if (i % Math.ceil(n / 14) === 0) out += '<text x="' + (L + bw * i + bw / 2) + '" y="' + (H - B + 16) + '" text-anchor="middle" font-size="11" fill="#5C6E79">' + esc(lab) + '</text>';
      void tip;
    });
    if (line) {
      out += '<polyline fill="none" stroke="' + line.color + '" stroke-width="2" points="' + line.data.map(function (v, i) { return (L + bw * i + bw / 2).toFixed(1) + ',' + y(v).toFixed(1); }).join(' ') + '"/>';
      line.data.forEach(function (v, i) { out += '<circle cx="' + (L + bw * i + bw / 2).toFixed(1) + '" cy="' + y(v).toFixed(1) + '" r="3" fill="' + line.color + '"><title>' + esc(labels[i] + ' · ' + line.name + ': ' + money(v)) + '</title></circle>'; });
    }
    return out + '</svg><div class="legend">' + series.map(function (s) { return '<span><span class="sw" style="background:' + s.color + '"></span>' + esc(s.name) + '</span>'; }).join('') + '</div>';
  }

  function mount(el, opts) {
    var CF = root.CashForecast; if (!CF) throw new Error('Load cashforecast.js before cashforecast-ui.js');
    if (!document.getElementById('cfx-style')) { var st = document.createElement('style'); st.id = 'cfx-style'; st.textContent = CSS; document.head.appendChild(st); }
    var claims = opts.claims, cfg = opts.config || {}, issues = opts.issues || {};
    var P = {}; Object.keys(CF.DEFAULT_PARAMS).forEach(function (k) { P[k] = CF.DEFAULT_PARAMS[k]; });
    Object.keys(cfg.params || {}).forEach(function (k) { P[k] = cfg.params[k]; });
    var asOf = cfg.as_of || CF.lastDataDate(claims), btAsOf = CF.isoDate(CF.dayNumber(asOf) - 91), R = null, B = null;
    el.classList.add('cfx');
    function compute() { R = CF.run(claims, asOf, P); }
    function computeBT() { B = CF.backtest(claims, btAsOf, P); }
    var ADV = [['history_start', 'Learn payment patterns from DOS (blank = 15 months)', 'date'], ['yield_months', 'Yield window (months)'], ['min_claims_own_pattern', 'Claims for own payer pattern'],
      ['min_exposure', 'Min claim-weeks per rate'], ['min_paid_for_yield', 'Min paid claims for a yield'], ['nonpay_min_claims', 'Non-paying: min claims'], ['nonpay_min_age_days', 'Non-paying: min age (days)'],
      ['nonpay_max_paid_rate', 'Non-paying: max share paid'], ['nonpay_max_yield', 'Non-paying: max yield'], ['timely_filing_days', 'Timely filing (days)'], ['run_rate_weeks', 'Run-rate weeks'],
      ['run_rate_gap_weeks', 'Recent weeks not fully billed'], ['horizon_weeks', 'Forecast weeks']];
    function controls() {
      return '<div class="card"><div class="eyebrow">Assumptions</div><div class="ctl">' +
        '<label>As of <input type="date" data-k="asof" value="' + asOf + '"></label>' +
        '<label>Denials being worked at <input type="range" min="0" max="100" step="5" data-k="denial_working_share" value="' + Math.round(P.denial_working_share * 100) + '"> <b>' + Math.round(P.denial_working_share * 100) + '%</b></label>' +
        '<label>New-billing volume <input type="range" min="50" max="150" step="5" data-k="volume_factor" value="' + Math.round(P.volume_factor * 100) + '"> <b>' + Math.round(P.volume_factor * 100) + '%</b></label>' +
        '<label><input type="checkbox" data-k="include_unbilled"' + (P.include_unbilled ? ' checked' : '') + '> Include claims not yet billed</label>' +
        '<label><input type="checkbox" data-k="paid_not_posted_share"' + (P.paid_not_posted_share ? ' checked' : '') + '> Include "paid, not posted"</label></div>' +
        '<details class="adv"><summary>Advanced parameters</summary><div class="adv-grid">' + ADV.map(function (a) {
          return '<label>' + esc(a[1]) + ' <input ' + (a[2] === 'date' ? 'type="date"' : 'type="number" step="any"') + ' data-adv="' + a[0] + '" value="' + (P[a[0]] === null ? '' : P[a[0]]) + '"></label>';
        }).join('') + '</div><div style="margin-top:10px"><button class="pri" data-act="apply">Apply</button> <button data-act="reset">Reset to defaults</button></div></details></div>';
    }
    function render() {
      var wk = R.weekly, T = function (k) { return sum(wk.map(function (w) { return w[k]; })); }, total = T('total');
      var billed = T('open_claims') + T('denials_working') + T('paid_not_posted');
      var hist = CF.actualWeekly(claims, asOf, 0, 13);
      var exc = R.open_claim_classes.filter(function (x) { return x.forecast_class.indexOf('Excluded') === 0; });
      var openAll = sum(R.open_claim_classes.map(function (x) { return x.expected; }));
      var nw = wk.length, avgHist = sum(hist.map(function (h) { return h.total; })) / hist.length;
      var dq = Object.keys(issues).length ? '<div class="note warn"><b>Data checks:</b> ' + Object.keys(issues).map(function (k) { return esc(k) + ': ' + int(issues[k]); }).join(' · ') + '</div>' : '';
      var labels = hist.map(function (h) { return md(h.week_ending); }).concat(wk.map(function (w) { return md(w.week_ending); }));
      var z = function (n) { var a = []; for (var i = 0; i < n; i++) a.push(0); return a; };
      var chart = barChart(labels, [
        { name: 'Actual deposits', color: COL.actual, data: hist.map(function (h) { return h.total; }).concat(z(nw)) },
        { name: 'Open billed claims', color: COL.open, data: z(hist.length).concat(wk.map(function (w) { return w.open_claims; })) },
        { name: 'Denials being worked / paid not posted', color: COL.den, data: z(hist.length).concat(wk.map(function (w) { return w.denials_working + w.paid_not_posted; })) },
        { name: 'Claims not yet billed', color: COL.unb, data: z(hist.length).concat(wk.map(function (w) { return w.recent_not_billed + w.new_billings; })) }
      ], { split: hist.length, label: 'Weekly insurance cash, actual and forecast' });
      var byG = {};
      R.detail.forEach(function (d) {
        var g = byG[d.group] || (byG[d.group] = { g: d.group, n: 0, ea: 0, open: 0, den: 0, nw: 0 });
        if (d.forecast_class === 'In forecast') { g.n++; g.ea += d.expected_amount; g.open += sum(d.weekly); }
        if (d.forecast_class === 'Denial being worked') g.den += sum(d.weekly) * P.denial_working_share;
      });
      R.run_rate.forEach(function (r) { var g = byG[r.group] || (byG[r.group] = { g: r.group, n: 0, ea: 0, open: 0, den: 0, nw: 0 }); g.nw += sum(r.weekly) * P.include_unbilled * P.volume_factor; });
      var gRows = Object.keys(byG).map(function (k) { var g = byG[k]; g.t = g.open + g.den + g.nw; return g; }).filter(function (g) { return g.t > 0 || g.n > 0; }).sort(function (a, b) { return b.t - a.t; });
      var cum = 0;
      el.innerHTML = '<div class="note">Insurance payments expected for the ' + nw + ' weeks after <b>' + mdy(asOf) + '</b>' + (cfg.client ? ' · ' + esc(cfg.client) : '') +
        '. Each open claim gets a weekly chance of payment from its payer’s history at that claim age, and an amount of expected amount × the payer’s recent yield. Payers that do not pay, claims past timely filing and hard denials get no value. Patient, self-pay and client-bill collections are not included.</div>' + dq +
        '<div class="kpis">' +
        '<div class="kpi"><div class="l">Next 4 weeks</div><div class="v">' + money(sum(wk.slice(0, 4).map(function (w) { return w.total; })), 'k') + '</div><div class="s">weeks ending ' + md(wk[0].week_ending) + '–' + md(wk[Math.min(3, nw - 1)].week_ending) + '</div></div>' +
        '<div class="kpi"><div class="l">' + nw + '-week forecast</div><div class="v">' + money(total, 'k') + '</div><div class="s">about ' + money(total / nw, 'k') + ' a week · last 13 weeks actual ' + money(avgHist, 'k') + ' a week</div></div>' +
        '<div class="kpi"><div class="l">From claims already billed</div><div class="v">' + money(billed, 'k') + '</div><div class="s">' + pct(total ? billed / total : 0, 0) + ' of the forecast</div></div>' +
        '<div class="kpi"><div class="l">Open claims given no value</div><div class="v">' + money(sum(exc.map(function (x) { return x.expected; })), 'k') + '</div><div class="s">' + int(sum(exc.map(function (x) { return x.claims; }))) + ' claims · expected amount, of ' + money(openAll, 'k') + ' open</div></div></div>' +
        controls() +
        '<div class="card"><div class="eyebrow">Weekly cash</div><h3>Actual deposits (last 13 weeks) and forecast (next ' + nw + ')</h3><p class="sub">Week ending dates. Hover a bar for its value. Actual = insurance payments with a payment date.</p>' + chart + '</div>' +
        '<div class="card"><div class="eyebrow">Forecast by week</div><h3>Weekly forecast</h3><p class="sub">Changes with the assumptions above.</p>' +
        table([{ t: 'Week', f: function (w) { return w.week; } }, { t: 'Week ending', l: 1, f: function (w) { return mdy(w.week_ending); } }, { t: 'Open billed claims', f: function (w) { return money(w.open_claims); } },
          { t: 'Denials being worked', f: function (w) { return money(w.denials_working); } }, { t: 'Paid, not posted', f: function (w) { return money(w.paid_not_posted); } },
          { t: 'Recent DOS not billed', f: function (w) { return money(w.recent_not_billed); } }, { t: 'New billings', f: function (w) { return money(w.new_billings); } },
          { t: 'Total', f: function (w) { return '<b>' + money(w.total) + '</b>'; } }, { t: 'Cumulative', f: function (w) { cum += w.total; return money(cum); } }], wk,
          ['Total', '', money(T('open_claims')), money(T('denials_working')), money(T('paid_not_posted')), money(T('recent_not_billed')), money(T('new_billings')), money(total), '']) +
        '<div style="margin-top:10px"><button data-act="dl-weekly">Download weekly CSV</button> <button data-act="dl-detail">Download claim detail CSV</button></div></div>' +
        '<div class="card"><div class="eyebrow">By payer</div><h3>Where the forecast cash comes from</h3><p class="sub">Payers with ' + P.min_claims_own_pattern + '+ claims in the history have their own pattern; the rest share one.</p>' +
        table([{ t: 'Payer group', l: 1, f: function (g) { return esc(g.g); } }, { t: 'Open claims in forecast', f: function (g) { return int(g.n); } }, { t: 'Their expected amount', f: function (g) { return money(g.ea); } },
          { t: 'From open claims', f: function (g) { return money(g.open); } }, { t: 'Denials being worked', f: function (g) { return money(g.den); } }, { t: 'New billings', f: function (g) { return money(g.nw); } },
          { t: nw + '-week total', f: function (g) { return '<b>' + money(g.t) + '</b>'; } }], gRows) + '</div>' +
        '<div class="grid2"><div class="card"><div class="eyebrow">Open claims</div><h3>What is in and out of the forecast</h3><p class="sub">' + int(sum(R.open_claim_classes.map(function (x) { return x.claims; }))) + ' open billed insurance claims, ' + money(openAll) + ' expected.</p>' +
        table([{ t: 'Class', l: 1, f: function (x) { return esc(x.forecast_class); } }, { t: 'Claims', f: function (x) { return int(x.claims); } }, { t: 'Expected', f: function (x) { return money(x.expected); } }], R.open_claim_classes.filter(function (x) { return x.claims; })) + '</div>' +
        '<div class="card"><div class="eyebrow">Non-paying payers</div><h3>Payers given zero cash</h3><p class="sub">' + P.nonpay_min_claims + '+ claims aged ' + P.nonpay_min_age_days + '+ days, under ' + pct(P.nonpay_max_paid_rate, 0) + ' paid and under ' + pct(P.nonpay_max_yield, 0) + ' of expected collected.</p>' +
        (R.nonpaying_payers.length ? table([{ t: 'Payer', l: 1, f: function (x) { return esc(x.payer); } }, { t: 'Claims', f: function (x) { return int(x.claims); } }, { t: '% paid', f: function (x) { return pct(x.paid_claims / x.claims); } }, { t: 'Expected', f: function (x) { return money(x.expected); } }], R.nonpaying_payers) : '<p class="sub">None.</p>') + '</div></div>' +
        '<div class="card"><div class="eyebrow">Payment patterns</div><h3>How fast each payer group pays, and how much</h3><p class="sub">Share of claims paid by weeks since DOS (model), and yield = paid ÷ expected on claims paid in the last ' + P.yield_months + ' months.</p>' +
        table([{ t: 'Payer group', l: 1, f: function (g) { return esc(g.group); } }, { t: 'Claims', f: function (g) { return int(g.claims); } }, { t: '% paid so far', f: function (g) { return pct(g.paid_claims / g.claims); } },
          { t: 'Median days to pay', f: function (g) { return g.median_days_to_pay === null ? '—' : int(g.median_days_to_pay); } }, { t: 'Paid by wk 4', f: function (g) { return pct(g.paid_by_week_4); } },
          { t: 'by wk 13', f: function (g) { return pct(g.paid_by_week_13); } }, { t: 'by wk 52', f: function (g) { return pct(g.paid_by_week_52); } }, { t: 'Yield', f: function (g) { return pct(g.yield_all); } }], R.groups) + '</div>' +
        '<div class="card"><div class="eyebrow">Back-test</div><h3>How accurate would it have been?</h3><p class="sub">The model re-run as of a past date with only the data known then, against what was actually paid.</p>' +
        '<div class="ctl" style="margin-bottom:10px"><label>Forecast as of <input type="date" data-k="btasof" value="' + btAsOf + '"></label> <button class="pri" data-act="bt">Run back-test</button></div><div data-slot="bt"></div></div>';
      renderBT();
    }
    function renderBT() {
      var slot = el.querySelector('[data-slot="bt"]'); if (!slot) return;
      if (!B) { slot.innerHTML = '<p class="sub">Not run yet.</p>'; return; }
      var complete = B.weekly.filter(function (w) { return w.week_ending <= asOf; }).length;
      slot.innerHTML = '<div class="kpis" style="grid-template-columns:repeat(3,minmax(0,1fr))"><div class="kpi"><div class="l">Forecast</div><div class="v">' + money(B.forecast_total, 'k') + '</div></div>' +
        '<div class="kpi"><div class="l">Actual</div><div class="v">' + money(B.actual_total, 'k') + '</div></div>' +
        '<div class="kpi"><div class="l">Difference</div><div class="v">' + (B.difference_pct === null ? '—' : (B.difference_pct >= 0 ? '+' : '') + pct(B.difference_pct)) + '</div><div class="s">average weekly miss ' + pct(B.mean_abs_weekly_miss, 0) + '</div></div></div>' +
        (complete < B.weekly.length ? '<div class="note warn">Only ' + complete + ' of ' + B.weekly.length + ' weeks have happened by the data date, so the actual total is incomplete. Pick an earlier date for a full comparison.</div>' : '') +
        barChart(B.weekly.map(function (w) { return md(w.week_ending); }), [{ name: 'Actual', color: COL.actual, data: B.weekly.map(function (w) { return w.actual; }) }, { name: 'Forecast', color: COL.fc, stack: false, data: B.weekly.map(function (w) { return w.forecast; }) }], { h: 240, label: 'Back-test' });
    }
    function refresh() { compute(); render(); }
    el.addEventListener('input', function (e) {
      var k = e.target.getAttribute('data-k'); if (!k) return;
      if (k === 'denial_working_share' || k === 'volume_factor') { P[k] = e.target.value / 100; e.target.nextElementSibling.textContent = e.target.value + '%'; }
      else return;
      clearTimeout(el._t); el._t = setTimeout(refresh, 120);
    });
    el.addEventListener('change', function (e) {
      var k = e.target.getAttribute('data-k'); if (!k) return;
      if (k === 'include_unbilled') { P.include_unbilled = e.target.checked ? 1 : 0; refresh(); }
      else if (k === 'paid_not_posted_share') { P.paid_not_posted_share = e.target.checked ? 1 : 0; refresh(); }
      else if (k === 'asof' && e.target.value) { asOf = e.target.value; refresh(); }
      else if (k === 'btasof' && e.target.value) { btAsOf = e.target.value; }
    });
    el.addEventListener('click', function (e) {
      var a = e.target.getAttribute('data-act'); if (!a) return;
      if (a === 'apply') { el.querySelectorAll('[data-adv]').forEach(function (inp) { var k = inp.getAttribute('data-adv'); P[k] = k === 'history_start' ? (inp.value || null) : Number(inp.value); }); refresh(); }
      if (a === 'reset') { Object.keys(CF.DEFAULT_PARAMS).forEach(function (k) { P[k] = CF.DEFAULT_PARAMS[k]; }); Object.keys(cfg.params || {}).forEach(function (k) { P[k] = cfg.params[k]; }); refresh(); }
      if (a === 'bt') { computeBT(); renderBT(); }
      if (a === 'dl-weekly') download('cash_forecast_weekly_' + asOf + '.csv', CF.toCSV(R.weekly.map(function (w) { var o = {}; for (var k in w) o[k] = typeof w[k] === 'number' && k !== 'week' ? w[k].toFixed(2) : w[k]; return o; })));
      if (a === 'dl-detail') download('cash_forecast_claims_' + asOf + '.csv', CF.toCSV(R.detail.map(function (d) {
        var o = { claim_id: d.claim_id, payer: d.payer, payer_group: d.group, test_category: d.test_category, dos: d.dos, age_days: d.age_days, work_status: d.work_status,
          expected_amount: d.expected_amount.toFixed(2), yield: d.yield_.toFixed(4), expected_if_paid: d.expected_if_paid.toFixed(2), forecast_class: d.forecast_class, chance_paid: d.chance_paid.toFixed(4) };
        d.weekly.forEach(function (v, i) { o['week_' + (i + 1)] = v.toFixed(2); }); o.total = sum(d.weekly).toFixed(2); return o;
      })));
    });
    compute(); computeBT(); render();
    return { result: function () { return R; }, backtest: function () { return B; }, params: P, refresh: refresh };
  }

  /* ======================= PERFORMANCE PANEL (v1.1) ======================= */
  var DIM_LABEL = { sales_rep: 'Sales rep', clinic: 'Clinic', referring_provider: 'Referring provider', payer: 'Payer', panel: 'Panel', test_category: 'Test category', cpt: 'CPT' };
  var RATE_COL = { 'Above expected': '#0F6B66', 'As expected': '#8FA3AE', 'Below expected': '#C85A4E', 'Too few claims': '#D5DDE1', 'No benchmark': '#D5DDE1' };
  var PCSS = '.cfx .chip{display:inline-block;padding:2px 8px;border-radius:999px;font-size:11.5px;font-weight:600;white-space:nowrap}' +
    '.cfx tr.click{cursor:pointer}.cfx tr.click:hover td{background:#F1F8F7}.cfx tr.sel td{background:#E4F1EF}' +
    '.cfx .ctl select,.cfx .ctl input[type=search],.cfx .ctl input[type=number]{font:inherit;padding:4px 8px;border:1px solid var(--line);border-radius:6px}' +
    '.cfx .drill{border-left:3px solid var(--teal)}.cfx td.l:first-child,.cfx th.l:first-child{min-width:190px}';
  function chip(r) { var c = RATE_COL[r] || '#D5DDE1', dark = r === 'Too few claims' || r === 'No benchmark'; return '<span class="chip" style="background:' + c + (dark ? '' : '') + ';color:' + (dark ? '#33444F' : '#fff') + '">' + esc(r) + '</span>'; }
  function idxChart(rows, label2) {
    var n = rows.length; if (!n) return '<p class="sub">Nothing to show.</p>';
    var W = 900, rowH = 22, T = 26, L = 250, Rt = 70, H = T + n * rowH + 10;
    var mx = Math.max(2, Math.min(3, Math.ceil(Math.max.apply(null, rows.map(function (r) { return r.index || 0; })) * 2) / 2));
    var x = function (v) { return L + (W - L - Rt) * Math.min(v, mx) / mx; };
    var out = '<svg viewBox="0 0 ' + W + ' ' + H + '" width="100%" role="img" aria-label="Performance index">';
    for (var t = 0; t <= mx + 1e-9; t += 0.5) out += '<line x1="' + x(t) + '" x2="' + x(t) + '" y1="' + (T - 6) + '" y2="' + (H - 6) + '" stroke="' + (t === 1 ? '#0E2438' : '#E6EBEE') + '"' + (t === 1 ? ' stroke-dasharray="4 3"' : '') + '/><text x="' + x(t) + '" y="' + (T - 10) + '" text-anchor="middle" font-size="11" fill="#5C6E79">' + t.toFixed(1) + (t === 1 ? ' = as expected' : '') + '</text>';
    rows.forEach(function (r, i) {
      var y = T + i * rowH, v = r.index === null ? 0 : r.index, lab = r.value + (label2 && r.by_value !== null ? ' · ' + r.by_value : '');
      if (lab.length > 40) lab = lab.slice(0, 39) + '…';
      out += '<text x="' + (L - 8) + '" y="' + (y + 15) + '" text-anchor="end" font-size="12" fill="#0E2438">' + esc(lab) + '</text>' +
        '<rect x="' + L + '" y="' + (y + 4) + '" width="' + Math.max(1, x(v) - L).toFixed(1) + '" height="14" rx="3" fill="' + (RATE_COL[r.rating] || '#D5DDE1') + '"><title>' + esc(lab + ': index ' + (r.index === null ? '—' : r.index.toFixed(2)) + ' · ' + r.rating) + '</title></rect>' +
        '<text x="' + (x(v) + 6) + '" y="' + (y + 15) + '" font-size="11.5" fill="#33444F">' + (r.index === null ? '—' : r.index.toFixed(2)) + (r.index !== null && r.index > mx ? ' ▸' : '') + '</text>';
    });
    return out + '</svg>';
  }
  function monthChart(monthly) {
    var m = monthly.slice(-18); if (!m.length) return '';
    var W = 900, H = 230, L = 64, R = 14, T = 14, B = 36, n = m.length, bw = (W - L - R) / n;
    var max = Math.max.apply(null, m.map(function (x) { return x.expected; }).concat([1]));
    var step = Math.pow(10, Math.floor(Math.log10(max / 4))), nice = [1, 2, 2.5, 5, 10].map(function (k) { return k * step; }).filter(function (s) { return max / s <= 5; })[0] || step * 10;
    var top = Math.ceil(max / nice) * nice, y = function (v) { return T + (H - T - B) * (1 - v / top); };
    var out = '<svg viewBox="0 0 ' + W + ' ' + H + '" width="100%" role="img" aria-label="Expected and collected by month">';
    for (var g = 0; g <= top + 1e-9; g += nice) out += '<line x1="' + L + '" x2="' + (W - R) + '" y1="' + y(g) + '" y2="' + y(g) + '" stroke="#E6EBEE"/><text x="' + (L - 8) + '" y="' + (y(g) + 4) + '" text-anchor="end" font-size="11" fill="#5C6E79">' + money(g, 'k') + '</text>';
    m.forEach(function (r, i) {
      var x0 = L + bw * i, w = bw * 0.36;
      out += '<rect x="' + (x0 + bw * 0.12).toFixed(1) + '" y="' + y(r.expected).toFixed(1) + '" width="' + w.toFixed(1) + '" height="' + (y(0) - y(r.expected)).toFixed(1) + '" fill="#C9D4DA"><title>' + r.month + ' expected ' + money(r.expected) + '</title></rect>' +
        '<rect x="' + (x0 + bw * 0.5).toFixed(1) + '" y="' + y(r.collected).toFixed(1) + '" width="' + w.toFixed(1) + '" height="' + (y(0) - y(r.collected)).toFixed(1) + '" fill="#0F6B66"><title>' + r.month + ' collected ' + money(r.collected) + ' (' + pct(r.expected ? r.collected / r.expected : 0) + ')</title></rect>';
      if (i % Math.ceil(n / 12) === 0) out += '<text x="' + (x0 + bw / 2) + '" y="' + (H - B + 16) + '" text-anchor="middle" font-size="11" fill="#5C6E79">' + r.month.slice(5) + '/' + r.month.slice(2, 4) + '</text>';
    });
    return out + '</svg><div class="legend"><span><span class="sw" style="background:#C9D4DA"></span>Expected (billed)</span><span><span class="sw" style="background:#0F6B66"></span>Collected so far</span><span>By date of service; recent months are still being paid.</span></div>';
  }
  function mountPerformance(el, opts) {
    var CF = root.CashForecast;
    if (!document.getElementById('cfx-style')) { var st = document.createElement('style'); st.id = 'cfx-style'; st.textContent = CSS; document.head.appendChild(st); }
    if (!document.getElementById('cfx-pstyle')) { var s2 = document.createElement('style'); s2.id = 'cfx-pstyle'; s2.textContent = PCSS; document.head.appendChild(s2); }
    el.classList.add('cfx');
    var claims = opts.claims, lines = opts.lines || null, cfg = opts.config || {};
    var getR = typeof opts.result === 'function' ? opts.result : function () { return opts.result || CF.run(claims, cfg.as_of || CF.lastDataDate(claims), cfg.params); };
    var dims = CF.availableDimensions(claims, lines), S = { dim: dims.indexOf('clinic') >= 0 ? 'clinic' : dims[0], by: '', show: 'all', minN: 0, q: '', sort: 'expected', sel: null };
    var cur = null, R = null;
    function opt(v, t, sel) { return '<option value="' + esc(v) + '"' + (v === sel ? ' selected' : '') + '>' + esc(t) + '</option>'; }
    function compute() { R = getR(); cur = CF.performance(claims, R, S.dim, S.by || null, lines); }
    function filtered() {
      var q = S.q.toLowerCase();
      var rows = cur.rows.filter(function (r) {
        if (S.show !== 'all' && r.rating !== S.show) return false;
        if (r.matured_units < S.minN) return false;
        if (q && (String(r.value) + ' ' + String(r.by_value || '')).toLowerCase().indexOf(q) < 0) return false;
        return true;
      });
      var key = { expected: 'expected', forecast: 'forecast_13w', index_low: 'index', index_high: 'index', paid: 'paid_pct_of_expected' }[S.sort];
      rows.sort(function (a, b) {
        var x = a[key], y = b[key];
        if (S.sort === 'index_low') { x = x === null ? 9e9 : x; y = y === null ? 9e9 : y; return x - y; }
        x = x === null ? -1 : x; y = y === null ? -1 : y; return y - x;
      });
      return rows;
    }
    function render() {
      var P = R.params, unitL = cur.unit === 'line' ? 'Lines' : 'Claims', rows = filtered();
      var all = cur.rows, sumf = function (rs, k) { return rs.reduce(function (s, r) { return s + (r[k] || 0); }, 0); };
      var tm = sumf(all, 'matured_collected'), te = sumf(all, 'matured_expected');
      var cnt = function (rt) { return all.filter(function (r) { return r.rating === rt; }); };
      var above = cnt('Above expected'), below = cnt('Below expected');
      var dl = DIM_LABEL[S.dim], bl = S.by ? DIM_LABEL[S.by] : '';
      var html = '<div class="note"><b>How to read this.</b> Each ' + dl.toLowerCase() + (S.by ? ' × ' + bl.toLowerCase() : '') + ' is judged on claims at least ' + P.maturity_days + ' days old. <b>Paid % of expected</b> = insurance collected ÷ expected amount. <b>Expected for its mix</b> = what the same ' +
        ((S.dim === 'payer' || S.by === 'payer') ? '' : 'payer ') + (S.by ? bl.toLowerCase() : ((S.dim === 'panel' || S.dim === 'cpt' || S.dim === 'test_category') ? '' : 'and test category ')) + 'mix collects across the whole client. <b>Index</b> = paid ÷ expected for its mix: 1.00 is as expected, ' + P.index_good.toFixed(2) + '+ is above, ' + P.index_poor.toFixed(2) + ' or less is below. ' +
        'So a clinic is not marked down just because its patients carry a slow payer. Forecast = the share of the 13-week cash forecast from its claims.</div>' +
        '<div class="kpis">' +
        '<div class="kpi"><div class="l">Paid % of expected</div><div class="v">' + pct(te ? tm / te : 0) + '</div><div class="s">all ' + unitL.toLowerCase() + ' aged ' + P.maturity_days + '+ days</div></div>' +
        '<div class="kpi"><div class="l">Above expected</div><div class="v" style="color:#0F6B66">' + above.length + '</div><div class="s">' + money(sumf(above, 'expected'), 'k') + ' expected · of ' + all.length + ' ' + dl.toLowerCase() + (S.by ? ' × ' + bl.toLowerCase() : '') + ' rows</div></div>' +
        '<div class="kpi"><div class="l">Below expected</div><div class="v" style="color:#C85A4E">' + below.length + '</div><div class="s">' + money(sumf(below, 'expected'), 'k') + ' expected · ' + money(sumf(below, 'benchmark_collected') - sumf(below, 'matured_collected'), 'k') + ' short of their mix</div></div>' +
        '<div class="kpi"><div class="l">13-week forecast</div><div class="v">' + money(sumf(all, 'forecast_13w'), 'k') + '</div><div class="s">split across the rows below</div></div></div>' +
        '<div class="card"><div class="eyebrow">View</div><div class="ctl">' +
        '<label>View by <select data-p="dim">' + dims.map(function (d) { return opt(d, DIM_LABEL[d], S.dim); }).join('') + '</select></label>' +
        '<label>Break down by <select data-p="by">' + opt('', 'Nothing', S.by) + dims.filter(function (d) { return d !== S.dim; }).map(function (d) { return opt(d, DIM_LABEL[d], S.by); }).join('') + '</select></label>' +
        '<label>Show <select data-p="show">' + [['all', 'All'], ['Above expected', 'Above expected'], ['As expected', 'As expected'], ['Below expected', 'Below expected'], ['Too few claims', 'Too few claims']].map(function (o) { return opt(o[0], o[1], S.show); }).join('') + '</select></label>' +
        '<label>Sort by <select data-p="sort">' + [['expected', 'Expected amount'], ['forecast', '13-week forecast'], ['index_low', 'Index, lowest first'], ['index_high', 'Index, highest first'], ['paid', 'Paid % of expected']].map(function (o) { return opt(o[0], o[1], S.sort); }).join('') + '</select></label>' +
        '<label>Min matured ' + unitL.toLowerCase() + ' <input type="number" min="0" step="10" data-p="minN" value="' + S.minN + '" style="width:80px"></label>' +
        '<label><input type="search" placeholder="Search…" data-p="q" value="' + esc(S.q) + '"></label></div></div>' +
        '<div class="card"><div class="eyebrow">Performance index</div><h3>' + esc(dl + (S.by ? ' × ' + bl : '')) + ': paid vs expected for its mix</h3><p class="sub">Top ' + Math.min(25, rows.length) + ' of ' + rows.length + ' rows in the current sort. Bars past the scale are capped (▸).</p>' + idxChart(rows.slice(0, 25), !!S.by) + '</div>' +
        '<div class="card"><div class="eyebrow">KPIs</div><h3>' + esc(dl + (S.by ? ' × ' + bl : '')) + ' scorecard</h3><p class="sub">' + (S.by ? '' : 'Click a row to see its trend and breakdowns. ') + 'Money is expected amount (Revenue Expectation) unless stated.</p>' + table(rows.slice(0, 300)) +
        (rows.length > 300 ? '<p class="sub">Showing 300 of ' + rows.length + ' rows; download for all.</p>' : '') + '<div style="margin-top:10px"><button data-act="pdl">Download this table (CSV)</button></div></div><div data-slot="drill"></div>';
      el.innerHTML = html;
      if (S.sel !== null && !S.by) drill(S.sel);
      function table(rs) {
        var cols = [{ t: dl, l: 1, f: function (r) { return esc(r.value); } }];
        if (S.by) cols.push({ t: bl, l: 1, f: function (r) { return esc(r.by_value); } });
        cols = cols.concat([{ t: unitL, f: function (r) { return int(r.units); } }, { t: 'Expected', f: function (r) { return money(r.expected); } }, { t: 'Collected', f: function (r) { return money(r.collected); } },
          { t: 'Paid % of expected', f: function (r) { return pct(r.paid_pct_of_expected); } }, { t: 'Expected for its mix', f: function (r) { return pct(r.benchmark_pct); } },
          { t: 'Index', f: function (r) { return r.index === null ? '—' : '<b>' + r.index.toFixed(2) + '</b>'; } }, { t: 'Rating', l: 1, f: function (r) { return chip(r.rating); } },
          { t: unitL + ' paid', f: function (r) { return pct(r.paid_units_pct); } }, { t: 'Paid when paid', f: function (r) { return pct(r.yield_when_paid); } },
          { t: 'Median days to pay', f: function (r) { return r.median_days_to_pay === null ? '—' : int(r.median_days_to_pay); } }, { t: 'Closed unpaid', f: function (r) { return pct(r.closed_unpaid_pct); } },
          { t: 'Open, collectible', f: function (r) { return money(r.open_collectible); } }, { t: 'Open, not collectible', f: function (r) { return money(r.open_not_collectible); } },
          { t: '13-week forecast', f: function (r) { return money(r.forecast_13w); } }, { t: 'Share', f: function (r) { return pct(r.forecast_share); } }]);
        return '<div class="tw"><table><thead><tr>' + cols.map(function (c) { return '<th class="' + (c.l ? 'l' : '') + '">' + esc(c.t) + '</th>'; }).join('') + '</tr></thead><tbody>' +
          rs.map(function (r) { return '<tr class="' + (S.by ? '' : 'click') + (S.sel === r.value && !S.by ? ' sel' : '') + '" data-v="' + esc(r.value) + '">' + cols.map(function (c) { return '<td class="' + (c.l ? 'l' : '') + '">' + c.f(r) + '</td>'; }).join('') + '</tr>'; }).join('') + '</tbody></table></div>';
      }
    }
    function drill(v) {
      var slot = el.querySelector('[data-slot="drill"]'); if (!slot) return;
      var row = cur.rows.filter(function (r) { return r.value === v; })[0]; if (!row) { slot.innerHTML = ''; return; }
      var dl = DIM_LABEL[S.dim], parts = [];
      ['payer', 'panel', 'cpt', 'sales_rep', 'clinic', 'referring_provider'].forEach(function (b) {
        if (b === S.dim || dims.indexOf(b) < 0 || parts.length >= 3) return;
        if ((S.dim === 'clinic' || S.dim === 'referring_provider') && b === 'sales_rep') return;
        var rs = CF.performance(claims, R, S.dim, b, lines).rows.filter(function (r) { return r.value === v; }).slice(0, 10);
        if (!rs.length) return;
        parts.push('<div><h3 style="font-size:14px;margin:12px 0 6px">By ' + esc(DIM_LABEL[b].toLowerCase()) + '</h3><div class="tw"><table><thead><tr><th class="l">' + esc(DIM_LABEL[b]) + '</th><th>Expected</th><th>Paid % of expected</th><th>Expected for its mix</th><th>Index</th><th class="l">Rating</th><th>13-week forecast</th></tr></thead><tbody>' +
          rs.map(function (r) { return '<tr><td class="l">' + esc(r.by_value) + '</td><td>' + money(r.expected) + '</td><td>' + pct(r.paid_pct_of_expected) + '</td><td>' + pct(r.benchmark_pct) + '</td><td>' + (r.index === null ? '—' : r.index.toFixed(2)) + '</td><td class="l">' + chip(r.rating) + '</td><td>' + money(r.forecast_13w) + '</td></tr>'; }).join('') + '</tbody></table></div></div>');
      });
      slot.innerHTML = '<div class="card drill"><div class="eyebrow">' + esc(dl) + ' detail</div><h3>' + esc(v) + ' ' + chip(row.rating) + '</h3><p class="sub">Index ' + (row.index === null ? '—' : row.index.toFixed(2)) + ' · paid ' + pct(row.paid_pct_of_expected) + ' of expected vs ' + pct(row.benchmark_pct) + ' for its mix · ' +
        money(row.forecast_13w) + ' forecast over 13 weeks. Each breakdown row compares this ' + dl.toLowerCase() + '’s claims with all of the client’s claims for the same payer, panel or CPT (for example, its Medicare claims against all Medicare claims).</p>' +
        monthChart(row.monthly) + parts.join('') + '</div>';
      slot.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
    function rerender() { compute(); render(); }
    el.addEventListener('change', function (e) {
      var p = e.target.getAttribute('data-p'); if (!p) return;
      if (p === 'dim') { S.dim = e.target.value; if (S.by === S.dim) S.by = ''; S.sel = null; rerender(); }
      else if (p === 'by') { S.by = e.target.value; S.sel = null; rerender(); }
      else if (p === 'show' || p === 'sort') { S[p] = e.target.value; render(); }
      else if (p === 'minN') { S.minN = Number(e.target.value) || 0; render(); }
    });
    el.addEventListener('input', function (e) { if (e.target.getAttribute('data-p') === 'q') { S.q = e.target.value; clearTimeout(el._q); el._q = setTimeout(function () { var pos = e.target.selectionStart; render(); var i = el.querySelector('[data-p="q"]'); if (i) { i.focus(); try { i.setSelectionRange(pos, pos); } catch (x) {} } }, 250); } });
    el.addEventListener('click', function (e) {
      if (e.target.getAttribute('data-act') === 'pdl') {
        var rows = filtered(), dl = DIM_LABEL[S.dim];
        download('performance_' + S.dim + (S.by ? '_by_' + S.by : '') + '.csv', CF.toCSV(rows.map(function (r) {
          var o = {}; o[dl] = r.value; if (S.by) o[DIM_LABEL[S.by]] = r.by_value;
          ['units', 'expected', 'collected', 'matured_units', 'matured_expected', 'matured_collected', 'paid_pct_of_expected', 'benchmark_pct', 'index', 'rating', 'paid_units_pct', 'yield_when_paid',
            'median_days_to_pay', 'closed_unpaid_pct', 'open_collectible', 'open_not_collectible', 'forecast_open_claims', 'forecast_unbilled', 'forecast_13w', 'forecast_share'].forEach(function (k) {
            var v = r[k]; o[k] = typeof v === 'number' ? (Math.abs(v) < 10 ? v.toFixed(4) : v.toFixed(2)) : (v === null ? '' : v); });
          return o;
        })));
        return;
      }
      var tr = e.target.closest ? e.target.closest('tr.click') : null;
      if (tr) { S.sel = tr.getAttribute('data-v'); el.querySelectorAll('tr.sel').forEach(function (x) { x.classList.remove('sel'); }); tr.classList.add('sel'); drill(S.sel); }
    });
    rerender();
    return { refresh: rerender, state: S, rows: function () { return cur; } };
  }
  root.CashForecastUI = { mount: mount, mountPerformance: mountPerformance, version: '1.1.0' };
})(typeof window !== 'undefined' ? window : this);
