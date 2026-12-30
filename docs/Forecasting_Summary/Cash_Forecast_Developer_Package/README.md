# Insurance cash forecast and performance model — developer package (v1.1.0)

Full specification: the "Insurance cash forecast and performance model — developer specification" document shared with this package.

v1.1 adds the performance layer: KPIs, a mix-adjusted index and a rating by sales rep, clinic, referring provider,
payer, panel, test category and CPT (alone or crossed), plus each row's share of the 13-week forecast.
The forecast itself is unchanged from v1.0.

## Files
| File | Purpose |
| --- | --- |
| cf_engine.py | Reference implementation (Python 3, standard library only). The spec in code. |
| cashforecast.js | Same engine in JavaScript, no dependencies (browser or Node). |
| cashforecast-ui.js | Drop-in dashboard panels: `mount()` (forecast) and `mountPerformance()` (scorecard). Needs cashforecast.js. |
| cash_forecast_demo.html | One-file demo with fictional Sample Lab data, Cash forecast and Performance tabs; can load any client's files. |
| sample_claims.csv | 13,838 fictional claims in the standard schema, incl. sales_rep, clinic, referring_provider, panel. |
| sample_lines.csv | 25,606 fictional CPT lines for those claims (optional lines file). |
| client_config_example.json | Configuration for the sample (status, work-status and payer-type maps, parameters). |
| expected_output_sample.json | Golden results (forecast, back-test, data checks, 8 performance views). Any implementation must match. |
| claims_template.csv / lines_template.csv | Standard schemas with example rows. |
| test_golden.py / test_golden.js | Golden tests: `python3 test_golden.py` and `node test_golden.js` must both print PASS. |

## Quick start
```
python3 cf_engine.py sample_claims.csv client_config_example.json                         # forecast summary
python3 cf_engine.py sample_claims.csv client_config_example.json sample_lines.csv clinic  # performance by clinic
python3 cf_engine.py sample_claims.csv client_config_example.json sample_lines.csv payer cpt   # payer x CPT
python3 test_golden.py && node test_golden.js                                              # both print PASS
```
Use `-` instead of the lines file when there is none (CPT views then are not available).
Views: sales_rep, clinic, referring_provider, payer, panel, test_category, cpt.

Open cash_forecast_demo.html in a browser. Use "Load claims CSV", "Load CPT lines CSV" and "Load configuration"
to try a client's own files.

## Embedding in a client dashboard
```
<script src="cashforecast.js"></script>
<script src="cashforecast-ui.js"></script>
<div id="cash"></div>
<div id="perf"></div>
<script>
  const std = CashForecast.standardise(CashForecast.parseCSV(claimsCsvText), clientConfig);
  CashForecastUI.mount(document.getElementById('cash'), { claims: std.claims, config: clientConfig, issues: std.issues });

  const ln = CashForecast.standardiseLines(CashForecast.parseCSV(linesCsvText), std.claims);   // optional
  CashForecastUI.mountPerformance(document.getElementById('perf'), { claims: std.claims, lines: ln.lines, config: clientConfig });
</script>
```
Server side: `CashForecast.performance(claims, run, 'clinic', 'panel', lines)` (JS) or
`performance(claims, R, 'clinic', 'panel', lines)` (Python) returns `{dimension, by, unit, rows}`;
rows of any view add up to the forecast total.

All data in this package is fictional.
