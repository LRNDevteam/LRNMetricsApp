"""python3 test_golden.py  -> checks cf_engine.py against expected_output_sample.json"""
import json, os, sys
here = os.path.dirname(os.path.abspath(__file__)); sys.path.insert(0, here)
import cf_engine as E
exp = json.load(open(os.path.join(here, 'expected_output_sample.json')))
cfg = json.load(open(os.path.join(here, 'client_config_example.json')))
claims, issues = E.standardise(E.read_csv(os.path.join(here, 'sample_claims.csv')), cfg)
got = E.summary(E.run(claims, cfg['as_of'], cfg['params']))
bad = 0
def chk(a, b, path):
    global bad
    if isinstance(b, dict):
        for k in b: chk(a[k], b[k], f'{path}.{k}')
    elif isinstance(b, list):
        if len(a) != len(b): bad += 1; print('length', path)
        for i, (x, y) in enumerate(zip(a, b)): chk(x, y, f'{path}[{i}]')
    elif isinstance(b, float): 
        if abs(a - b) > 0.006: bad += 1; print('diff', path, a, b)
    elif a != b: bad += 1; print('diff', path, a, b)
chk(got, exp['live'], 'live'); chk(issues, exp['standardise_issues'], 'issues')
B = E.backtest(claims, exp['backtest']['as_of'], cfg['params'])
chk(round(B['forecast_total'], 2), exp['backtest']['forecast_total'], 'backtest.forecast'); chk(round(B['actual_total'], 2), exp['backtest']['actual_total'], 'backtest.actual')
lines, line_issues = E.standardise_lines(E.read_csv(os.path.join(here, 'sample_lines.csv')), claims)
chk(line_issues, exp['line_issues'], 'line_issues')
Rl = E.run(claims, cfg['as_of'], cfg['params'])
for key, rows in exp['performance'].items():
    dim, by = key.split('|'); got_rows = E.performance(claims, Rl, dim, by or None, lines)['rows']
    if len(got_rows) != len(rows): bad += 1; print('rows', key); continue
    for i, (g_, e_) in enumerate(zip(got_rows, rows)):
        for k, v in e_.items():
            a_ = g_[k]
            if isinstance(v, float):
                if a_ is None or abs(a_ - v) > 1e-6 * max(1, abs(v)): bad += 1; print('perf', key, i, k, a_, v)
            elif a_ != v: bad += 1; print('perf', key, i, k, a_, v)
print('PASS' if bad == 0 else f'FAIL ({bad} differences)')
