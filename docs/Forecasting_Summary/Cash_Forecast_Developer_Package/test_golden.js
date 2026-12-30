/* node test_golden.js  -> checks cashforecast.js against expected_output_sample.json */
const path = require('path'), fs = require('fs'), CF = require(path.join(__dirname, 'cashforecast.js'));
const rd = f => fs.readFileSync(path.join(__dirname, f), 'utf8');
const exp = JSON.parse(rd('expected_output_sample.json')), cfg = JSON.parse(rd('client_config_example.json'));
const S = CF.standardise(CF.parseCSV(rd('sample_claims.csv')), cfg), R = CF.run(S.claims, cfg.as_of, cfg.params);
let bad = 0; const near = (a, b) => Math.abs(a - b) <= 0.006;
const got = { totals: R.totals, weekly: R.weekly, open_claim_classes: R.open_claim_classes, nonpaying_payers: R.nonpaying_payers.map(x => x.payer),
  groups: R.groups, claims_billed: R.claims_billed, claims_in_history: R.claims_in_history };
function chk(a, b, p) {
  if (Array.isArray(b)) { if (!Array.isArray(a) || a.length !== b.length) { bad++; console.log('length', p); return; } b.forEach((x, i) => chk(a[i], x, p + '[' + i + ']')); }
  else if (b && typeof b === 'object') Object.keys(b).forEach(k => chk(a[k], b[k], p + '.' + k));
  else if (typeof b === 'number' && !Number.isInteger(b)) { if (!near(a, b) && Math.abs(a - b) > 1e-6) { bad++; console.log('diff', p, a, b); } }
  else if (a !== b) { bad++; console.log('diff', p, a, b); }
}
const live = Object.assign({}, exp.live); delete live.as_of; chk(got, live, 'live'); chk(S.issues, exp.standardise_issues, 'issues');
const B = CF.backtest(S.claims, exp.backtest.as_of, cfg.params);
chk(Math.round(B.forecast_total * 100) / 100, exp.backtest.forecast_total, 'backtest.forecast'); chk(Math.round(B.actual_total * 100) / 100, exp.backtest.actual_total, 'backtest.actual');
const L = CF.standardiseLines(CF.parseCSV(rd('sample_lines.csv')), S.claims); chk(L.issues, exp.line_issues, 'line_issues');
Object.keys(exp.performance).forEach(key => {
  const [dim, by] = key.split('|'), rows = CF.performance(S.claims, R, dim, by || null, L.lines).rows, er = exp.performance[key];
  if (rows.length !== er.length) { bad++; console.log('rows', key); return; }
  er.forEach((e, i) => Object.keys(e).forEach(k => { const a = rows[i][k], v = e[k];
    if (typeof v === 'number') { if (a === null || Math.abs(a - v) > 1e-6 * Math.max(1, Math.abs(v))) { bad++; console.log('perf', key, i, k, a, v); } }
    else if (a !== v) { bad++; console.log('perf', key, i, k, a, v); } }));
});
console.log(bad === 0 ? 'PASS' : 'FAIL (' + bad + ' differences)');
