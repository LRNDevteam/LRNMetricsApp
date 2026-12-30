/*
 * CashForecast — insurance cash forecast engine (client-neutral). No dependencies.
 * Mirrors cf_engine.py (the reference implementation) rule for rule; on sample_claims.csv it must reproduce
 * expected_output_sample.json.
 *
 *   const claims = CashForecast.standardise(CashForecast.parseCSV(text), config).claims;
 *   const result = CashForecast.run(claims, config.as_of, config.params);            live forecast
 *   const bt     = CashForecast.backtest(claims, '2026-08-28', config.params);       accuracy check
 *
 * Dates are ISO strings (YYYY-MM-DD) and are handled as whole UTC days, so results do not depend on time zone.
 */
(function (root) {
  'use strict';
  var STATUSES = ['OPEN', 'PAID', 'PARTIAL_PAID', 'ADJUSTED', 'PATIENT_RESP'];
  var WORK = ['NONE', 'DENIAL_WORKING', 'HARD_DENIAL', 'PATIENT_RESP', 'ON_HOLD', 'PAID_NOT_POSTED'];
  var TYPES = ['insurance', 'self_pay', 'client_bill'];
  var DEFAULT_PARAMS = {
    horizon_weeks: 13, history_start: null, yield_months: 9, min_claims_own_pattern: 200, min_exposure: 30,
    min_paid_for_yield: 20, nonpay_min_claims: 25, nonpay_min_age_days: 60, nonpay_max_paid_rate: 0.05,
    nonpay_max_yield: 0.02, timely_filing_days: 365, run_rate_weeks: 8, run_rate_gap_weeks: 3,
    denial_working_share: 0.5, paid_not_posted_share: 0.0, include_unbilled: 1, volume_factor: 1.0,
    maturity_days: 90, rating_min_claims: 30, index_good: 1.05, index_poor: 0.90
  };
  var NOT_SET = '(not set)', DIMENSIONS = ['sales_rep', 'clinic', 'referring_provider', 'payer', 'panel', 'test_category', 'cpt'];
  function clean(v) { return String(v === undefined || v === null ? '' : v).split(/\s+/).filter(Boolean).join(' '); }
  var BUCKETS = [];
  for (var w0 = 0; w0 < 13; w0++) BUCKETS.push([w0, w0]);
  BUCKETS.push([13, 17], [18, 26], [27, 39], [40, 52], [53, 600]);
  var POOLED = 'All other paying payers';
  var CLASSES = ['In forecast', 'Denial being worked', 'Paid per billing company, not posted',
    'Excluded: payer does not pay', 'Excluded: no expected amount', 'Excluded: past timely filing',
    'Excluded: hard denial', 'Excluded: patient responsibility', 'Excluded: on hold'];

  /* ---------- dates: integer day numbers ---------- */
  function dnum(s) {
    if (s === null || s === undefined || s === '') return null;
    var m = /^(\d{4})-(\d{2})-(\d{2})/.exec(String(s).trim());
    if (!m) {
      var us = /^(\d{1,2})\/(\d{1,2})\/(\d{4})/.exec(String(s).trim());
      if (!us) return NaN;
      return Date.UTC(+us[3], +us[1] - 1, +us[2]) / 864e5;
    }
    var y = +m[1], mo = +m[2], da = +m[3], t = Date.UTC(y, mo - 1, da);
    var chk = new Date(t);
    if (chk.getUTCMonth() !== mo - 1 || chk.getUTCDate() !== da) return NaN;
    return t / 864e5;
  }
  function diso(n) { return new Date(n * 864e5).toISOString().slice(0, 10); }
  function addMonths(n, months) {
    var x = new Date(n * 864e5), y = x.getUTCFullYear(), m0 = x.getUTCMonth() + months;
    var yy = y + Math.floor(m0 / 12), mm = ((m0 % 12) + 12) % 12;
    var last = new Date(Date.UTC(yy, mm + 1, 0)).getUTCDate();
    return Date.UTC(yy, mm, Math.min(x.getUTCDate(), last)) / 864e5;
  }
  function cmp(a, b) { return a < b ? -1 : a > b ? 1 : 0; }
  function median(v) {
    if (!v.length) return null;
    v = v.slice().sort(function (a, b) { return a - b; });
    var n = v.length;
    return n % 2 ? v[(n - 1) / 2] : (v[n / 2 - 1] + v[n / 2]) / 2;
  }

  /* ---------- CSV ---------- */
  function parseCSV(text) {
    var rows = [], row = [], f = '', q = false, i = 0, c;
    text = String(text).replace(/^﻿/, '');
    for (; i < text.length; i++) {
      c = text[i];
      if (q) {
        if (c === '"') { if (text[i + 1] === '"') { f += '"'; i++; } else q = false; }
        else f += c;
      } else if (c === '"') q = true;
      else if (c === ',') { row.push(f); f = ''; }
      else if (c === '\n' || c === '\r') {
        if (c === '\r' && text[i + 1] === '\n') i++;
        row.push(f); f = ''; if (row.length > 1 || row[0] !== '') rows.push(row); row = [];
      } else f += c;
    }
    if (f !== '' || row.length) { row.push(f); rows.push(row); }
    if (!rows.length) return [];
    var hdr = rows[0].map(function (h) { return h.trim(); });
    return rows.slice(1).map(function (r) { var o = {}; hdr.forEach(function (h, j) { o[h] = r[j] === undefined ? '' : r[j]; }); return o; });
  }
  function toCSV(objs, cols) {
    cols = cols || Object.keys(objs[0] || {});
    var esc = function (v) { v = v === null || v === undefined ? '' : String(v); return /[",\n\r]/.test(v) ? '"' + v.replace(/"/g, '""') + '"' : v; };
    return [cols.join(',')].concat(objs.map(function (o) { return cols.map(function (c) { return esc(o[c]); }).join(','); })).join('\n');
  }

  /* ---------- standardise ---------- */
  function lowerMap(m) { var o = {}; Object.keys(m || {}).forEach(function (k) { o[k.toLowerCase()] = m[k]; }); return o; }
  function standardise(rows, cfg) {
    cfg = cfg || {};
    var smap = lowerMap(cfg.status_map), wmap = lowerMap(cfg.work_status_map), tmap = lowerMap(cfg.payer_type_map), amap = lowerMap(cfg.payer_alias);
    var out = [], issues = {}, seen = {};
    function bad(k) { issues[k] = (issues[k] || 0) + 1; }
    function num(v, label) { if (v === '' || v === null || v === undefined) return 0; var x = Number(String(v).replace(/[$,\s]/g, '')); if (isNaN(x)) { bad(label); return 0; } return x; }
    rows.forEach(function (r) {
      var cid = String(r.claim_id === undefined ? '' : r.claim_id).trim();
      if (!cid) { bad('missing claim_id'); return; }
      if (seen[cid]) { bad('duplicate claim_id (later rows dropped)'); return; }
      var dos = dnum(r.dos);
      if (dos === null || isNaN(dos)) { bad('missing or invalid dos'); return; }
      var payer = String(r.payer || '').split(/\s+/).filter(Boolean).join(' ');
      if (!payer) { bad('missing payer'); return; }
      if (amap[payer.toLowerCase()] !== undefined) payer = amap[payer.toLowerCase()];
      var pt = String(r.payer_type || '').trim();
      pt = tmap[payer.toLowerCase()] !== undefined ? tmap[payer.toLowerCase()] : (tmap[pt.toLowerCase()] !== undefined ? tmap[pt.toLowerCase()] : (pt ? pt.toLowerCase() : 'insurance'));
      if (TYPES.indexOf(pt) < 0) { bad('unknown payer_type (treated as insurance)'); pt = 'insurance'; }
      var sr = String(r.status || '').trim(), st = smap[sr.toLowerCase()] !== undefined ? smap[sr.toLowerCase()] : sr.toUpperCase();
      if (STATUSES.indexOf(st) < 0) { bad('unmapped status (treated as OPEN)'); st = 'OPEN'; }
      var wr = String(r.work_status || '').trim(), ws = wmap[wr.toLowerCase()] !== undefined ? wmap[wr.toLowerCase()] : (wr ? wr.toUpperCase() : 'NONE');
      if (WORK.indexOf(ws) < 0) { bad('unmapped work_status (treated as NONE)'); ws = 'NONE'; }
      var ea = num(r.expected_amount, 'invalid expected_amount (treated as 0)'), ip = num(r.ins_paid, 'invalid ins_paid (treated as 0)');
      var pd = dnum(r.payment_date); if (pd !== null && isNaN(pd)) { bad('invalid payment_date (treated as blank)'); pd = null; }
      var sd = dnum(r.submitted_date); if (sd !== null && isNaN(sd)) sd = null;
      var sub = String(r.submitted || '').trim().toUpperCase();
      sub = ['Y', 'YES', 'TRUE', '1'].indexOf(sub) >= 0 || (sub === '' && sd !== null);
      if (ip > 0 && pd === null) bad('paid without payment_date (timing imputed)');
      seen[cid] = 1;
      out.push({ id: cid, payer: payer, type: pt, dos: dos, sub: sub, sdate: sd, status: st, ea: Math.max(ea, 0), ip: Math.max(ip, 0),
        pdate: pd, tm: String(r.test_category || '').trim() || 'All', work: ws,
        rep: clean(r.sales_rep) || NOT_SET, clinic: clean(r.clinic) || NOT_SET, prov: clean(r.referring_provider) || NOT_SET, panel: clean(r.panel) || NOT_SET });
    });
    var cnt = new Map();
    out.forEach(function (c) { var k = c.payer.toLowerCase(); if (!cnt.has(k)) cnt.set(k, new Map()); var m = cnt.get(k); m.set(c.payer, (m.get(c.payer) || 0) + 1); });
    var best = {};
    cnt.forEach(function (m, k) { var b = null, bn = -1; m.forEach(function (n, s) { if (n > bn) { b = s; bn = n; } }); best[k] = b; });
    out.forEach(function (c) { c.payer = best[c.payer.toLowerCase()]; });
    return { claims: out, issues: issues };
  }

  /* ---------- model ---------- */
  function run(claims, asOf, params, mode) {
    var P = {}, k; for (k in DEFAULT_PARAMS) P[k] = DEFAULT_PARAMS[k];
    for (k in (params || {})) if (params[k] !== undefined && params[k] !== null && params[k] !== '') P[k] = params[k];
    if (params && params.history_start === null) P.history_start = null;
    var A = dnum(asOf), NW = P.horizon_weeks | 0, live = (mode || 'live') === 'live';
    var histFrom = P.history_start ? dnum(P.history_start) : addMonths(A, -15);
    var H = [], i, c;
    for (i = 0; i < claims.length; i++) {
      c = claims[i];
      if (c.type !== 'insurance' || !c.sub || c.dos > A || (c.sdate !== null && c.sdate > A)) continue;
      if (!live && c.ip > 0 && c.pdate === null) continue;
      var paid = c.ip > 0 && (live ? (c.pdate === null || c.pdate <= A) : (c.pdate !== null && c.pdate <= A));
      H.push({ c: c, paid: paid, age: A - c.dos });
    }
    /* 1. payers that do not pay */
    var ps = new Map();
    H.forEach(function (h) {
      if (h.age < P.nonpay_min_age_days) return;
      var s = ps.get(h.c.payer); if (!s) { s = [0, 0, 0, 0]; ps.set(h.c.payer, s); }
      s[0]++; s[1] += h.c.ea; if (h.paid) { s[2]++; s[3] += h.c.ip; }
    });
    var nonpay = {}, nonpayList = [];
    ps.forEach(function (s, p) {
      var rate = s[2] / s[0], yl = s[1] > 0 ? s[3] / s[1] : 0;
      if (s[0] >= P.nonpay_min_claims && rate < P.nonpay_max_paid_rate && yl < P.nonpay_max_yield) {
        nonpay[p] = 1; nonpayList.push({ payer: p, claims: s[0], expected: s[1], paid_claims: s[2], paid: s[3] });
      }
    });
    nonpayList.sort(function (a, b) { return b.expected - a.expected; });
    /* 2. payer groups */
    var hh = H.filter(function (h) { return h.c.dos >= histFrom && h.c.ea > 0 && !nonpay[h.c.payer]; });
    var cnt = {}; hh.forEach(function (h) { cnt[h.c.payer] = (cnt[h.c.payer] || 0) + 1; });
    function grp(p) { return (cnt[p] || 0) >= P.min_claims_own_pattern ? p : POOLED; }
    hh.forEach(function (h) { h.g = grp(h.c.payer); });
    /* 3. time to payment */
    var lags = {}, all = [];
    hh.forEach(function (h) { if (h.paid && h.c.pdate !== null) { var l = Math.max(h.c.pdate - h.c.dos, 0); (lags[h.g] = lags[h.g] || []).push(l); all.push(l); } });
    var allmed = median(all), med = {}; Object.keys(lags).forEach(function (g) { med[g] = median(lags[g]); });
    hh.forEach(function (h) {
      if (h.paid) {
        var lag;
        if (h.c.pdate !== null) lag = Math.max(h.c.pdate - h.c.dos, 0);
        else { var m = med[h.g] !== undefined && med[h.g] !== null ? med[h.g] : allmed; lag = Math.min(m === null ? 0 : m, h.age); }
        h.tw = Math.floor(lag / 7);
      } else h.tw = -1;
      h.obs = Math.floor(h.age / 7);
    });
    /* 4. weekly payment rates */
    function rates(list) {
      var ev = BUCKETS.map(function () { return 0; }), ex = BUCKETS.map(function () { return 0; });
      list.forEach(function (h) {
        var tw = h.tw, ob = h.obs, last = tw >= 0 ? Math.min(tw, ob - 1) : ob - 1;
        for (var b = 0; b < BUCKETS.length; b++) {
          var a = BUCKETS[b][0], z = BUCKETS[b][1], hi = Math.min(z, last);
          if (hi >= a) ex[b] += hi - a + 1;
          if (tw >= 0 && a <= tw && tw <= z && tw < ob) ev[b]++;
        }
      });
      return [ev, ex];
    }
    var pr = rates(hh), pool = pr[0].map(function (e, b) { return pr[1][b] > 0 ? e / pr[1][b] : 0; });
    var HZ = {}, gnames = Array.from(new Set(hh.map(function (h) { return h.g; }))).sort(cmp);
    gnames.forEach(function (g) {
      var r = rates(hh.filter(function (h) { return h.g === g; }));
      HZ[g] = r[0].map(function (e, b) { return r[1][b] >= P.min_exposure ? e / r[1][b] : pool[b]; });
    });
    function bidx(w) { w = Math.min(w, 600); for (var b = 0; b < BUCKETS.length; b++) if (BUCKETS[b][0] <= w && w <= BUCKETS[b][1]) return b; return BUCKETS.length - 1; }
    function hz(g, w) { return w >= 0 ? (HZ[g] || pool)[bidx(w)] : 0; }
    /* 5. yield */
    var y0 = addMonths(A, -(P.yield_months | 0)), acc = {};
    hh.forEach(function (h) {
      if (!(h.paid && h.c.dos >= y0)) return;
      ['all', 'g|' + h.g, 'gt|' + h.g + '|' + h.c.tm].forEach(function (key) { var s = acc[key] || (acc[key] = [0, 0, 0]); s[0]++; s[1] += h.c.ip; s[2] += h.c.ea; });
    });
    function ystat(key) { var s = acc[key]; return s && s[0] >= P.min_paid_for_yield && s[2] > 0 ? s[1] / s[2] : null; }
    var Yall = ystat('all') || 0;
    function yld(g, t) { var v = ystat('gt|' + g + '|' + t); if (v === null) v = ystat('g|' + g); return v === null ? Yall : v; }
    /* 6. open billed claims */
    var tot = {}; CLASSES.forEach(function (cl) { tot[cl] = new Array(NW).fill(0); });
    var detail = [];
    H.forEach(function (h) {
      if (h.paid || (live && h.c.status !== 'OPEN')) return;
      var c2 = h.c, g = grp(c2.payer), wk = live ? c2.work : 'NONE', cl;
      if (nonpay[c2.payer]) cl = CLASSES[3];
      else if (c2.ea <= 0) cl = CLASSES[4];
      else if (h.age > P.timely_filing_days) cl = CLASSES[5];
      else if (wk === 'HARD_DENIAL') cl = CLASSES[6];
      else if (wk === 'PATIENT_RESP') cl = CLASSES[7];
      else if (wk === 'ON_HOLD') cl = CLASSES[8];
      else if (wk === 'PAID_NOT_POSTED') cl = CLASSES[2];
      else if (wk === 'DENIAL_WORKING') cl = CLASSES[1];
      else cl = CLASSES[0];
      var y = yld(g, c2.tm), amt = c2.ea * y, W = new Array(NW).fill(0), s = 1, excluded = cl.indexOf('Excluded') === 0;
      if (!excluded) for (var kk = 0; kk < NW; kk++) { var hr = hz(g, Math.floor((h.age + 7 * kk) / 7)); W[kk] = amt * s * hr; s *= (1 - hr); }
      for (var k2 = 0; k2 < NW; k2++) tot[cl][k2] += W[k2];
      detail.push({ claim_id: c2.id, payer: c2.payer, group: nonpay[c2.payer] ? 'Payers that do not pay' : g, test_category: c2.tm, dos: diso(c2.dos),
        age_days: h.age, work_status: wk, expected_amount: c2.ea, yield_: y, expected_if_paid: amt, forecast_class: cl,
        chance_paid: excluded ? 0 : 1 - s, weekly: W });
    });
    /* 7. new billings + recent DOS not yet billed */
    var v1 = A - 7 * P.run_rate_gap_weeks, v0 = v1 - 7 * P.run_rate_weeks, vol = new Map();
    H.forEach(function (h) {
      if (h.c.dos > v0 && h.c.dos <= v1 && h.c.ea > 0 && !nonpay[h.c.payer]) {
        var key = grp(h.c.payer) + '\u0000' + h.c.tm; vol.set(key, (vol.get(key) || 0) + h.c.ea);
      }
    });
    var vkeys = Array.from(vol.keys()).sort(function (a, b) { var x = a.split('\u0000'), z = b.split('\u0000'); return cmp(x[0], z[0]) || cmp(x[1], z[1]); });
    vkeys.forEach(function (key) { vol.set(key, vol.get(key) / P.run_rate_weeks); });
    var NEW = new Array(NW).fill(0), newrows = [];
    vkeys.forEach(function (key) {
      var parts = key.split('\u0000'), g = parts[0], t = parts[1], r = vol.get(key), y = yld(g, t), row = new Array(NW).fill(0);
      for (var j = 0; j < NW; j++) { var s = 1; for (var kk = j; kk < NW; kk++) { var hr = hz(g, kk - j); row[kk] += r * y * s * hr; s *= (1 - hr); } }
      for (var k3 = 0; k3 < NW; k3++) NEW[k3] += row[k3];
      newrows.push({ group: g, test_category: t, expected_per_week: r, yield_: y, weekly: row });
    });
    var LAG = new Array(NW).fill(0), lagrows = [];
    for (var j = 1; j <= (P.run_rate_gap_weeks | 0); j++) {
      var a_ = A - 7 * j, b_ = a_ + 7, have = {};
      H.forEach(function (h) {
        if (h.c.dos > a_ && h.c.dos <= b_ && h.c.ea > 0 && !nonpay[h.c.payer]) { var key = grp(h.c.payer) + '\u0000' + h.c.tm; have[key] = (have[key] || 0) + h.c.ea; }
      });
      vkeys.forEach(function (key) {
        var miss = Math.max(vol.get(key) - (have[key] || 0), 0); if (miss <= 0) return;
        var parts = key.split('\u0000'), g = parts[0], t = parts[1], y = yld(g, t), s = 1, cash = 0;
        for (var kk = 0; kk < NW; kk++) { var hr = hz(g, kk + j - 1), v = miss * y * s * hr; LAG[kk] += v; cash += v; s *= (1 - hr); }
        lagrows.push({ dos_week_ending: diso(b_), group: g, test_category: t, missing_expected: miss, cash: cash });
      });
    }
    /* 8. totals */
    var f = P.include_unbilled * P.volume_factor, weekly = [];
    for (var q = 0; q < NW; q++) {
      var o = tot[CLASSES[0]][q], dw = tot[CLASSES[1]][q] * P.denial_working_share, pn = tot[CLASSES[2]][q] * P.paid_not_posted_share, bb = LAG[q] * f, nn = NEW[q] * f;
      weekly.push({ week: q + 1, week_ending: diso(A + 7 * (q + 1)), open_claims: o, denials_working: dw, paid_not_posted: pn, recent_not_billed: bb, new_billings: nn, total: o + dw + pn + bb + nn });
    }
    function sum(v) { return v.reduce(function (s, x) { return s + x; }, 0); }
    function curve(g) { var s = 1, out = []; for (var w = 0; w < 53; w++) { s *= (1 - hz(g, w)); out.push(1 - s); } return out; }
    var groups = Object.keys(HZ).sort(function (a, b) { return ((cnt[b] || 0) - (cnt[a] || 0)) || cmp(a, b); }).map(function (g) {
      var cs = hh.filter(function (h) { return h.g === g; }), cv = curve(g);
      var dl = cs.filter(function (h) { return h.paid && h.c.pdate !== null; }).map(function (h) { return Math.max(h.c.pdate - h.c.dos, 0); });
      return { group: g, claims: cs.length, paid_claims: cs.filter(function (h) { return h.paid; }).length, median_days_to_pay: median(dl),
        paid_by_week_4: cv[3], paid_by_week_8: cv[7], paid_by_week_13: cv[12], paid_by_week_26: cv[25], paid_by_week_52: cv[51],
        yield_all: yld(g, '__none__'), weekly_rate_by_age_bucket: HZ[g] };
    });
    var excl = CLASSES.map(function (cl) {
      var xs = detail.filter(function (x) { return x.forecast_class === cl; });
      return { forecast_class: cl, claims: xs.length, expected: sum(xs.map(function (x) { return x.expected_amount; })) };
    });
    return {
      as_of: diso(A), mode: live ? 'live' : 'backtest', params: P, weekly: weekly,
      totals: { open_claims: sum(tot[CLASSES[0]]), denials_working_unadjusted: sum(tot[CLASSES[1]]), paid_not_posted_unadjusted: sum(tot[CLASSES[2]]),
        recent_not_billed_unadjusted: sum(LAG), new_billings_unadjusted: sum(NEW), total: sum(weekly.map(function (x) { return x.total; })) },
      nonpaying_payers: nonpayList, groups: groups, pooled_rate: pool,
      age_buckets: BUCKETS.map(function (b) { return b[0] === b[1] ? String(b[0]) : (b[1] >= 600 ? b[0] + '+' : b[0] + '-' + b[1]); }),
      yield_overall: Yall, run_rate: newrows, recent_shortfall: lagrows, open_claim_classes: excl, detail: detail,
      claims_in_history: hh.length, claims_billed: H.length
    };
  }
  function actualWeekly(claims, asOf, weeks, back) {
    var A = dnum(asOf), out = []; weeks = weeks === undefined ? 13 : weeks; back = back || 0;
    for (var k = -back; k < weeks; k++) {
      var a = A + 7 * k, b = a + 7, old = 0, nw = 0;
      claims.forEach(function (c) {
        if (c.type === 'insurance' && c.ip > 0 && c.pdate !== null && c.pdate > a && c.pdate <= b) { if (c.dos <= A) old += c.ip; else nw += c.ip; }
      });
      out.push({ week_ending: diso(b), from_claims_billed_by_as_of: old, from_later_claims: nw, total: old + nw });
    }
    return out;
  }
  function backtest(claims, asOf, params) {
    var R = run(claims, asOf, params, 'backtest'), act = actualWeekly(claims, asOf, R.params.horizon_weeks);
    var rows = R.weekly.map(function (w, i) { return { week_ending: w.week_ending, forecast: w.total, actual: act[i].total }; });
    var F = rows.reduce(function (s, r) { return s + r.forecast; }, 0), Aa = rows.reduce(function (s, r) { return s + r.actual; }, 0);
    return { as_of: R.as_of, weekly: rows, forecast_total: F, actual_total: Aa, difference_pct: Aa ? (F - Aa) / Aa : null,
      mean_abs_weekly_miss: Aa ? rows.reduce(function (s, r) { return s + Math.abs(r.forecast - r.actual); }, 0) / Aa : null };
  }

  /* ---------- performance (v1.1) ---------- */
  function standardiseLines(rows, claims) {
    var ids = {}, out = {}, issues = {};
    claims.forEach(function (c) { ids[c.id] = 1; });
    function bad(k) { issues[k] = (issues[k] || 0) + 1; }
    function num(v) { v = String(v === undefined || v === null ? '' : v).replace(/[$,\s]/g, ''); if (v === '') return null; var x = Number(v); return isNaN(x) ? 'bad' : x; }
    rows.forEach(function (r) {
      var cid = String(r.claim_id === undefined ? '' : r.claim_id).trim();
      if (!ids[cid]) { bad('line for unknown claim_id (dropped)'); return; }
      var cpt = clean(r.cpt).toUpperCase() || NOT_SET, ea = num(r.expected_amount), pa = num(r.paid_amount), un = num(r.units);
      if (ea === 'bad' || ea === null) { bad('line expected_amount missing or invalid (treated as 0)'); ea = 0; }
      if (pa === 'bad') { bad('line paid_amount invalid (allocated from claim)'); pa = null; }
      (out[cid] = out[cid] || []).push({ cpt: cpt, units: typeof un === 'number' ? un : 1, ea: Math.max(ea, 0), pa: pa === null ? null : Math.max(pa, 0) });
    });
    return { lines: out, issues: issues };
  }
  function units(claims, R, lines, useLines) {
    var P = R.params, A = dnum(R.as_of), nonpay = {}, own = {}, det = {};
    R.nonpaying_payers.forEach(function (x) { nonpay[x.payer] = 1; });
    R.groups.forEach(function (g) { if (g.group !== POOLED) own[g.group] = 1; });
    R.detail.forEach(function (x) { det[x.claim_id] = x; });
    function grp(p) { return nonpay[p] ? 'Payers that do not pay' : (own[p] ? p : POOLED); }
    var share = {}; share[CLASSES[0]] = 1; share[CLASSES[1]] = P.denial_working_share; share[CLASSES[2]] = P.paid_not_posted_share;
    var v1 = A - 7 * P.run_rate_gap_weeks, v0 = v1 - 7 * P.run_rate_weeks, U = [];
    claims.forEach(function (c) {
      if (!(c.type === 'insurance' && c.sub && c.dos <= A && (c.sdate === null || c.sdate <= A))) return;
      var paid = c.ip > 0 && (c.pdate === null || c.pdate <= A), age = A - c.dos, g = grp(c.payer), x = det[c.id];
      var cl = x ? x.forecast_class : null, fc = x ? x.weekly.reduce(function (s, v) { return s + v; }, 0) * (share[cl] || 0) : 0;
      var isOpen = !paid && c.status === 'OPEN', mat = age >= P.maturity_days;
      var dims = { sales_rep: c.rep, clinic: c.clinic, referring_provider: c.prov, payer: c.payer, panel: c.panel, test_category: c.tm, cpt: null };
      var base = { g: g, tm: c.tm, month: diso(c.dos).slice(0, 7), mat: mat, paid: paid,
        lag: paid && c.pdate !== null ? Math.max(c.pdate - c.dos, 0) : null,
        closed_no: mat && !paid && (c.status === 'ADJUSTED' || c.status === 'PATIENT_RESP'),
        rr: c.dos > v0 && c.dos <= v1 && c.ea > 0 && !nonpay[c.payer] };
      var col = paid ? c.ip : 0, oc = isOpen && cl !== null && cl.indexOf('Excluded') !== 0 ? c.ea : 0, on = isOpen && (cl === null || cl.indexOf('Excluded') === 0) ? c.ea : 0;
      function mk(d2, ea, cc, f2, o1, o2) { var u = {}; for (var k in base) u[k] = base[k]; u.dims = d2; u.ea = ea; u.col = cc; u.fc = f2; u.oc = o1; u.on = o2; u.open = isOpen ? 1 : 0; return u; }
      var ls = useLines && lines ? lines[c.id] : null;
      if (!useLines || !ls || !ls.length) {
        var d1 = {}; for (var k1 in dims) d1[k1] = dims[k1]; if (useLines) d1.cpt = '(no line detail)';
        U.push(mk(d1, c.ea, col, fc, oc, on)); return;
      }
      var tot = ls.reduce(function (s, l) { return s + l.ea; }, 0);
      ls.forEach(function (l) {
        var sh = tot > 0 ? l.ea / tot : 1 / ls.length, lc = paid ? (l.pa !== null ? l.pa : col * sh) : 0, d2 = {};
        for (var k2 in dims) d2[k2] = dims[k2]; d2.cpt = l.cpt;
        U.push(mk(d2, l.ea, lc, fc * sh, oc * sh, on * sh));
      });
    });
    return U;
  }
  function performance(claims, R, dim, by, lines) {
    var P = R.params, useLines = dim === 'cpt' || by === 'cpt', U = units(claims, R, lines, useLines);
    by = by || null;
    function cell(u) {
      var a = (dim === 'payer' || by === 'payer') ? '' : u.g;
      var b = by ? u.dims[by] : ((dim === 'panel' || dim === 'cpt' || dim === 'test_category') ? '' : u.tm);
      return a + '\u0000' + b;
    }
    var rs = {};
    U.forEach(function (u) { if (u.mat && u.ea > 0) { var k = cell(u), s = rs[k] || (rs[k] = [0, 0]); s[0] += u.col; s[1] += u.ea; } });
    var rate = {}; Object.keys(rs).forEach(function (k) { rate[k] = rs[k][1] > 0 ? rs[k][0] / rs[k][1] : 0; });
    var f = P.include_unbilled * P.volume_factor, kc = {}, krr = {};
    R.run_rate.forEach(function (r) { var k = r.group + '\u0000' + r.test_category; kc[k] = (kc[k] || 0) + r.weekly.reduce(function (s, v) { return s + v; }, 0); });
    R.recent_shortfall.forEach(function (r) { var k = r.group + '\u0000' + r.test_category; kc[k] = (kc[k] || 0) + r.cash; });
    U.forEach(function (u) { if (u.rr) { var k = u.g + '\u0000' + u.tm; krr[k] = (krr[k] || 0) + u.ea; } });
    var agg = new Map();
    U.forEach(function (u) {
      var key = by ? u.dims[dim] + '\u0000' + u.dims[by] : u.dims[dim], a = agg.get(key);
      if (!a) { a = { v: u.dims[dim], b: by ? u.dims[by] : null, n: 0, ea: 0, col: 0, mn: 0, mea: 0, mcol: 0, mpn: 0, mpea: 0, mpcol: 0, lags: [], cno: 0, bench: 0, onn: 0, oea: 0, oc: 0, onc: 0, fo: 0, fu: 0, months: {} }; agg.set(key, a); }
      a.n++; a.ea += u.ea; a.col += u.col;
      var mo = a.months[u.month] || (a.months[u.month] = [0, 0, 0]); mo[0]++; mo[1] += u.ea; mo[2] += u.col;
      if (u.mat) {
        a.mn++; a.mea += u.ea; a.mcol += u.col; a.bench += u.ea * (rate[cell(u)] || 0);
        if (u.col > 0) { a.mpn++; a.mpea += u.ea; a.mpcol += u.col; }
        if (u.closed_no) a.cno++;
      }
      if (u.lag !== null) a.lags.push(u.lag);
      if (u.open) { a.onn++; a.oea += u.ea; }
      a.oc += u.oc; a.onc += u.on; a.fo += u.fc;
      if (u.rr) { var k = u.g + '\u0000' + u.tm; a.fu += krr[k] ? u.ea / krr[k] * (kc[k] || 0) * f : 0; }
    });
    var totalFc = 0; agg.forEach(function (a) { totalFc += a.fo + a.fu; });
    var rows = [];
    agg.forEach(function (a) {
      var idx = a.bench > 0 ? a.mcol / a.bench : null, rt;
      if (a.mn < P.rating_min_claims) rt = 'Too few claims';
      else if (idx === null) rt = 'No benchmark';
      else if (idx >= P.index_good) rt = 'Above expected';
      else if (idx <= P.index_poor) rt = 'Below expected';
      else rt = 'As expected';
      var fc13 = a.fo + a.fu;
      rows.push({ value: a.v, by_value: a.b, units: a.n, expected: a.ea, collected: a.col, matured_units: a.mn, matured_expected: a.mea, matured_collected: a.mcol,
        paid_pct_of_expected: a.mea > 0 ? a.mcol / a.mea : null, paid_units_pct: a.mn ? a.mpn / a.mn : null, yield_when_paid: a.mpea > 0 ? a.mpcol / a.mpea : null,
        median_days_to_pay: median(a.lags), closed_unpaid_pct: a.mn ? a.cno / a.mn : null, benchmark_collected: a.bench,
        benchmark_pct: a.mea > 0 ? a.bench / a.mea : null, index: idx, rating: rt, open_units: a.onn, open_expected: a.oea,
        open_collectible: a.oc, open_not_collectible: a.onc, forecast_open_claims: a.fo, forecast_unbilled: a.fu, forecast_13w: fc13,
        forecast_share: totalFc > 0 ? fc13 / totalFc : null,
        monthly: Object.keys(a.months).sort().map(function (m) { return { month: m, units: a.months[m][0], expected: a.months[m][1], collected: a.months[m][2] }; }) });
    });
    rows.sort(function (x, y) { return (y.expected - x.expected) || cmp(String(x.value), String(y.value)) || cmp(String(x.by_value), String(y.by_value)); });
    return { dimension: dim, by: by, unit: useLines ? 'line' : 'claim', rows: rows };
  }
  function availableDimensions(claims, lines) {
    var out = [];
    [['sales_rep', 'rep'], ['clinic', 'clinic'], ['referring_provider', 'prov'], ['payer', 'payer'], ['panel', 'panel'], ['test_category', 'tm']].forEach(function (d) {
      var seen = {}, n = 0;
      for (var i = 0; i < claims.length && n < 2; i++) { var v = claims[i][d[1]]; if (v !== NOT_SET && v !== 'All' && !seen[v]) { seen[v] = 1; n++; } }
      if (n >= 1) out.push(d[0]);
    });
    if (lines && Object.keys(lines).length) out.push('cpt');
    return out;
  }
  function lastDataDate(claims) {
    var m = -Infinity; claims.forEach(function (c) { if (c.dos > m) m = c.dos; if (c.pdate !== null && c.pdate > m) m = c.pdate; });
    return m === -Infinity ? null : diso(m);
  }
  var API = { version: '1.1.0', DIMENSIONS: DIMENSIONS, performance: performance, standardiseLines: standardiseLines, availableDimensions: availableDimensions, DEFAULT_PARAMS: DEFAULT_PARAMS, CLASSES: CLASSES, STATUSES: STATUSES, WORK_STATUSES: WORK, PAYER_TYPES: TYPES,
    parseCSV: parseCSV, toCSV: toCSV, standardise: standardise, run: run, backtest: backtest, actualWeekly: actualWeekly,
    lastDataDate: lastDataDate, dayNumber: dnum, isoDate: diso };
  if (typeof module !== 'undefined' && module.exports) module.exports = API;
  else root.CashForecast = API;
})(typeof window !== 'undefined' ? window : this);
