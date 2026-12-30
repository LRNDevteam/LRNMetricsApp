"""
Insurance cash forecast — reference implementation (client-neutral).

Input : a standard claims table (see STANDARD_COLUMNS) + a config dict (see DEFAULT_PARAMS and load_config).
Output: weekly forecast for N weeks after the as-of date, by stream, plus claim-level detail and model inputs.

This file is the specification in code. Any other implementation (JavaScript, SQL, etc.) must give the same
numbers on sample_claims.csv as expected_output_sample.json (to the cent, before rounding for display).
"""
import json, math, csv, sys
from datetime import date, timedelta

STANDARD_COLUMNS = ['claim_id', 'payer', 'payer_type', 'dos', 'submitted', 'submitted_date', 'status',
                    'expected_amount', 'ins_paid', 'payment_date', 'test_category', 'work_status',
                    'sales_rep', 'clinic', 'referring_provider', 'panel']          # last four optional (performance views)
LINE_COLUMNS = ['claim_id', 'cpt', 'units', 'expected_amount', 'paid_amount']     # optional CPT line file
DIMENSIONS = ['sales_rep', 'clinic', 'referring_provider', 'payer', 'panel', 'test_category', 'cpt']
NOT_SET = '(not set)'
STATUSES = ['OPEN', 'PAID', 'PARTIAL_PAID', 'ADJUSTED', 'PATIENT_RESP']
WORK_STATUSES = ['NONE', 'DENIAL_WORKING', 'HARD_DENIAL', 'PATIENT_RESP', 'ON_HOLD', 'PAID_NOT_POSTED']
PAYER_TYPES = ['insurance', 'self_pay', 'client_bill']

DEFAULT_PARAMS = {
    'horizon_weeks': 13,          # forecast length
    'history_start': None,        # first DOS used to learn payment timing (None = 15 months before as-of)
    'yield_months': 9,            # months of paid claims used for the yield
    'min_claims_own_pattern': 200,  # payers with fewer claims in history share one pattern
    'min_exposure': 30,           # claim-weeks needed before a payer's own weekly rate is trusted
    'min_paid_for_yield': 20,     # paid claims needed for a payer/test yield
    'nonpay_min_claims': 25,      # non-paying payer rule: at least this many claims ...
    'nonpay_min_age_days': 60,    # ... aged at least this many days ...
    'nonpay_max_paid_rate': 0.05,  # ... with fewer than this share paid ...
    'nonpay_max_yield': 0.02,     # ... and less than this share of expected amount collected
    'timely_filing_days': 365,    # open claims older than this get zero
    'run_rate_weeks': 8,          # weeks of DOS used for the new-billing run-rate
    'run_rate_gap_weeks': 3,      # most recent DOS weeks skipped (not fully billed yet)
    'denial_working_share': 0.5,  # share of normal value counted for denials being worked
    'paid_not_posted_share': 0.0,  # share counted for "paid per billing company, not posted"
    'include_unbilled': 1,        # 1 = add recent-DOS and new-billing streams
    'volume_factor': 1.0,         # scales the new-billing run-rate
    'maturity_days': 90,          # performance: only claims at least this old count in paid-rate KPIs
    'rating_min_claims': 30,      # performance: fewer matured claims than this = "Too few claims"
    'index_good': 1.05,           # performance: index at or above = "Above expected"
    'index_poor': 0.90,           # performance: index at or below = "Below expected"
}
BUCKETS = [(w, w) for w in range(13)] + [(13, 17), (18, 26), (27, 39), (40, 52), (53, 600)]
POOLED = 'All other paying payers'
CLASSES = ['In forecast', 'Denial being worked', 'Paid per billing company, not posted',
           'Excluded: payer does not pay', 'Excluded: no expected amount', 'Excluded: past timely filing',
           'Excluded: hard denial', 'Excluded: patient responsibility', 'Excluded: on hold']


# ----------------------------------------------------------------------------- dates
def d(s):
    if s is None or s == '': return None
    if isinstance(s, date): return s
    s = str(s).strip()
    if '/' in s:                                   # US style MM/DD/YYYY is accepted too
        m, dd_, y = s.split(' ')[0].split('/')
        return date(int(y), int(m), int(dd_))
    return date.fromisoformat(s[:10])

def days(a, b): return (a - b).days

def add_months(x, m):
    y, mo = x.year + (x.month - 1 + m) // 12, (x.month - 1 + m) % 12 + 1
    last = [31, 29 if (y % 4 == 0 and (y % 100 != 0 or y % 400 == 0)) else 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][mo - 1]
    return date(y, mo, min(x.day, last))


# ----------------------------------------------------------------------------- loading / standardising
def standardise(rows, cfg):
    """rows: list of dicts with STANDARD_COLUMNS (raw client values allowed in status / work_status / payer_type,
    translated through cfg maps). Returns (claims, issues)."""
    smap = {k.lower(): v for k, v in cfg.get('status_map', {}).items()}
    wmap = {k.lower(): v for k, v in cfg.get('work_status_map', {}).items()}
    tmap = {k.lower(): v for k, v in cfg.get('payer_type_map', {}).items()}
    amap = {k.lower(): v for k, v in cfg.get('payer_alias', {}).items()}
    out, issues, seen = [], {}, set()
    def bad(k): issues[k] = issues.get(k, 0) + 1
    for r in rows:
        cid = str(r.get('claim_id', '')).strip()
        if not cid: bad('missing claim_id'); continue
        if cid in seen: bad('duplicate claim_id (later rows dropped)'); continue
        try: dos = d(r.get('dos'))
        except (ValueError, TypeError): dos = None
        if dos is None: bad('missing or invalid dos'); continue
        payer = ' '.join(str(r.get('payer', '') or '').split())
        if not payer: bad('missing payer'); continue
        payer = amap.get(payer.lower(), payer)
        pt = str(r.get('payer_type', '') or '').strip()
        pt = tmap.get(payer.lower(), tmap.get(pt.lower(), pt.lower() if pt else 'insurance'))
        if pt not in PAYER_TYPES: bad('unknown payer_type (treated as insurance)'); pt = 'insurance'
        st_raw = str(r.get('status', '') or '').strip()
        st = smap.get(st_raw.lower(), st_raw.upper())
        if st not in STATUSES: bad('unmapped status (treated as OPEN)'); st = 'OPEN'
        ws_raw = str(r.get('work_status', '') or '').strip()
        ws = wmap.get(ws_raw.lower(), ws_raw.upper() if ws_raw else 'NONE')
        if ws not in WORK_STATUSES: bad('unmapped work_status (treated as NONE)'); ws = 'NONE'
        def num(v, label):
            v = ''.join(str(v if v is not None else '').replace('$', '').replace(',', '').split())
            if v == '': return 0.0
            try: return float(v)
            except ValueError: bad(label); return 0.0
        ea = num(r.get('expected_amount'), 'invalid expected_amount (treated as 0)')
        ip = num(r.get('ins_paid'), 'invalid ins_paid (treated as 0)')
        try: pdt = d(r.get('payment_date'))
        except ValueError: pdt = None; bad('invalid payment_date (treated as blank)')
        try: sdt = d(r.get('submitted_date'))
        except ValueError: sdt = None
        sub = str(r.get('submitted', '') or '').strip().upper()
        sub = sub in ('Y', 'YES', 'TRUE', '1') or (sub == '' and sdt is not None)
        if ip > 0 and pdt is None: bad('paid without payment_date (timing imputed)')
        seen.add(cid)
        out.append(dict(id=cid, payer=payer, type=pt, dos=dos, sub=sub, sdate=sdt, status=st, ea=max(ea, 0.0), ip=max(ip, 0.0),
                        pdate=pdt, tm=(str(r.get('test_category') or '').strip() or 'All'), work=ws,
                        rep=' '.join(str(r.get('sales_rep') or '').split()) or NOT_SET, clinic=' '.join(str(r.get('clinic') or '').split()) or NOT_SET,
                        prov=' '.join(str(r.get('referring_provider') or '').split()) or NOT_SET, panel=' '.join(str(r.get('panel') or '').split()) or NOT_SET))
    # merge payer spellings that differ only by case/spacing: most common spelling wins (ties: first seen)
    cnt = {}
    for c in out:
        k = c['payer'].lower(); cnt.setdefault(k, {}); cnt[k][c['payer']] = cnt[k].get(c['payer'], 0) + 1
    best = {k: max(v.items(), key=lambda kv: kv[1])[0] for k, v in cnt.items()}
    for c in out: c['payer'] = best[c['payer'].lower()]
    return out, issues

def read_csv(path):
    with open(path, newline='', encoding='utf-8-sig') as f:
        return list(csv.DictReader(f))


# ----------------------------------------------------------------------------- model
def run(claims, as_of, params=None, mode='live'):
    """mode='live': uses current status / work status.  mode='backtest': only what was knowable on as_of
    (payments dated after as_of are unpaid; undated payments dropped; status and work status ignored)."""
    P = dict(DEFAULT_PARAMS); P.update(params or {})
    A = d(as_of); NW = int(P['horizon_weeks'])
    hist_from = d(P['history_start']) if P['history_start'] else add_months(A, -15)
    live = mode == 'live'
    # H = insurance claims billed by the as-of date
    H = [c for c in claims if c['type'] == 'insurance' and c['sub'] and c['dos'] <= A and (c['sdate'] is None or c['sdate'] <= A)]
    if not live: H = [c for c in H if not (c['ip'] > 0 and c['pdate'] is None)]
    def paid_by(c):
        if c['ip'] <= 0: return False
        return (c['pdate'] is None or c['pdate'] <= A) if live else (c['pdate'] is not None and c['pdate'] <= A)
    for c in H: c['_paid'] = paid_by(c); c['_age'] = days(A, c['dos'])

    # 1. payers that do not pay
    ps = {}
    for c in H:
        if c['_age'] < P['nonpay_min_age_days']: continue
        s = ps.setdefault(c['payer'], [0, 0.0, 0, 0.0]); s[0] += 1; s[1] += c['ea']
        if c['_paid']: s[2] += 1; s[3] += c['ip']
    nonpay = {}
    for p, (n, ea, npd, paid) in ps.items():
        rate = npd / n; yl = paid / ea if ea > 0 else 0.0
        if n >= P['nonpay_min_claims'] and rate < P['nonpay_max_paid_rate'] and yl < P['nonpay_max_yield']:
            nonpay[p] = dict(payer=p, claims=n, expected=ea, paid_claims=npd, paid=paid)

    # 2. payer groups (history set)
    hh = [c for c in H if c['dos'] >= hist_from and c['ea'] > 0 and c['payer'] not in nonpay]
    cnt = {}
    for c in hh: cnt[c['payer']] = cnt.get(c['payer'], 0) + 1
    own = {p for p, n in cnt.items() if n >= P['min_claims_own_pattern']}
    grp = lambda p: p if p in own else POOLED
    for c in hh: c['_g'] = grp(c['payer'])

    # 3. time to payment (weeks since DOS); undated payments placed at the group's median lag
    lags = {}
    for c in hh:
        if c['_paid'] and c['pdate'] is not None: lags.setdefault(c['_g'], []).append(max(days(c['pdate'], c['dos']), 0))
    def median(v):
        v = sorted(v); n = len(v)
        return None if n == 0 else (v[n // 2] if n % 2 else (v[n // 2 - 1] + v[n // 2]) / 2)
    allmed = median([x for v in lags.values() for x in v]); med = {g: median(v) for g, v in lags.items()}
    for c in hh:
        if c['_paid']:
            if c['pdate'] is not None: lag = max(days(c['pdate'], c['dos']), 0)
            else:
                m = med.get(c['_g']); m = allmed if m is None else m
                lag = min(m if m is not None else 0, c['_age'])
            c['_tw'] = int(lag // 7)
        else: c['_tw'] = -1
        c['_obs'] = c['_age'] // 7

    # 4. weekly payment rate by age bucket
    def rates(cs):
        ev = [0] * len(BUCKETS); ex = [0] * len(BUCKETS)
        for c in cs:
            tw, ob = c['_tw'], c['_obs']
            last = min(tw, ob - 1) if tw >= 0 else ob - 1
            for i, (a, b) in enumerate(BUCKETS):
                hi = min(b, last)
                if hi >= a: ex[i] += hi - a + 1
                if tw >= 0 and a <= tw <= b and tw < ob: ev[i] += 1
        return ev, ex
    pe, px = rates(hh)
    pool = [pe[i] / px[i] if px[i] > 0 else 0.0 for i in range(len(BUCKETS))]
    HZ = {}
    for g in sorted({c['_g'] for c in hh}):
        e, x = rates([c for c in hh if c['_g'] == g])
        HZ[g] = [e[i] / x[i] if x[i] >= P['min_exposure'] else pool[i] for i in range(len(BUCKETS))]
    def bidx(w):
        w = min(w, 600)
        for i, (a, b) in enumerate(BUCKETS):
            if a <= w <= b: return i
        return len(BUCKETS) - 1
    def hz(g, w): return HZ.get(g, pool)[bidx(w)] if w >= 0 else 0.0

    # 5. yield (paid amount / expected amount on recently paid claims)
    y0 = add_months(A, -int(P['yield_months']))
    acc = {}
    for c in hh:
        if not (c['_paid'] and c['dos'] >= y0): continue
        for k in (('all',), ('g', c['_g']), ('gt', c['_g'], c['tm'])):
            s = acc.setdefault(k, [0, 0.0, 0.0]); s[0] += 1; s[1] += c['ip']; s[2] += c['ea']
    def ystat(k):
        s = acc.get(k)
        return s[1] / s[2] if s and s[0] >= P['min_paid_for_yield'] and s[2] > 0 else None
    Yall = ystat(('all',)) or 0.0
    def yld(g, t):
        v = ystat(('gt', g, t))
        if v is None: v = ystat(('g', g))
        return Yall if v is None else v

    # 6. stream A: open billed claims
    O = [c for c in H if not c['_paid'] and (not live or c['status'] == 'OPEN')]
    detail = []
    tot = {k: [0.0] * NW for k in CLASSES}
    for c in O:
        g = grp(c['payer']); w = c['work'] if live else 'NONE'
        if c['payer'] in nonpay: cl = CLASSES[3]
        elif c['ea'] <= 0: cl = CLASSES[4]
        elif c['_age'] > P['timely_filing_days']: cl = CLASSES[5]
        elif w == 'HARD_DENIAL': cl = CLASSES[6]
        elif w == 'PATIENT_RESP': cl = CLASSES[7]
        elif w == 'ON_HOLD': cl = CLASSES[8]
        elif w == 'PAID_NOT_POSTED': cl = CLASSES[2]
        elif w == 'DENIAL_WORKING': cl = CLASSES[1]
        else: cl = CLASSES[0]
        y = yld(g, c['tm']); amt = c['ea'] * y; W = [0.0] * NW; s = 1.0
        if not cl.startswith('Excluded'):
            for k in range(NW):
                h = hz(g, (c['_age'] + 7 * k) // 7); W[k] = amt * s * h; s *= (1 - h)
        for k in range(NW): tot[cl][k] += W[k]
        detail.append(dict(claim_id=c['id'], payer=c['payer'], group=('Payers that do not pay' if c['payer'] in nonpay else g),
                           test_category=c['tm'], dos=c['dos'].isoformat(), age_days=c['_age'], work_status=w,
                           expected_amount=c['ea'], yield_=y, expected_if_paid=amt, forecast_class=cl,
                           chance_paid=(0.0 if cl.startswith('Excluded') else 1 - s), weekly=W))

    # 7. stream C: new billings at the run-rate; stream B: recent DOS not yet billed
    v1 = A - timedelta(days=7 * P['run_rate_gap_weeks']); v0 = v1 - timedelta(days=7 * P['run_rate_weeks'])
    vol = {}
    for c in H:
        if v0 < c['dos'] <= v1 and c['ea'] > 0 and c['payer'] not in nonpay:
            k = (grp(c['payer']), c['tm']); vol[k] = vol.get(k, 0.0) + c['ea']
    vol = {k: v / P['run_rate_weeks'] for k, v in vol.items()}
    NEW = [0.0] * NW; newrows = []
    for (g, t) in sorted(vol):
        r = vol[(g, t)]; y = yld(g, t); row = [0.0] * NW
        for j in range(NW):
            s = 1.0
            for k in range(j, NW):
                h = hz(g, k - j); row[k] += r * y * s * h; s *= (1 - h)
        for k in range(NW): NEW[k] += row[k]
        newrows.append(dict(group=g, test_category=t, expected_per_week=r, yield_=y, weekly=row))
    LAG = [0.0] * NW; lagrows = []
    for j in range(1, int(P['run_rate_gap_weeks']) + 1):
        a_ = A - timedelta(days=7 * j); b_ = a_ + timedelta(days=7)
        have = {}
        for c in H:
            if a_ < c['dos'] <= b_ and c['ea'] > 0 and c['payer'] not in nonpay:
                k = (grp(c['payer']), c['tm']); have[k] = have.get(k, 0.0) + c['ea']
        for (g, t) in sorted(vol):
            miss = max(vol[(g, t)] - have.get((g, t), 0.0), 0.0)
            if miss <= 0: continue
            y = yld(g, t); s = 1.0; cash = 0.0
            for k in range(NW):
                h = hz(g, k + j - 1); v = miss * y * s * h; LAG[k] += v; cash += v; s *= (1 - h)
            lagrows.append(dict(dos_week_ending=b_.isoformat(), group=g, test_category=t, missing_expected=miss, cash=cash))

    # 8. totals with adjustable shares
    f = P['include_unbilled'] * P['volume_factor']
    weekly = []
    for k in range(NW):
        o, dw, pn = tot[CLASSES[0]][k], tot[CLASSES[1]][k] * P['denial_working_share'], tot[CLASSES[2]][k] * P['paid_not_posted_share']
        b, n = LAG[k] * f, NEW[k] * f
        weekly.append(dict(week=k + 1, week_ending=(A + timedelta(days=7 * (k + 1))).isoformat(), open_claims=o, denials_working=dw,
                           paid_not_posted=pn, recent_not_billed=b, new_billings=n, total=o + dw + pn + b + n))

    def curve(g):
        s, out = 1.0, []
        for w in range(53): s *= (1 - hz(g, w)); out.append(1 - s)
        return out
    groups = []
    for g in sorted(HZ, key=lambda x: (-cnt.get(x, 0), x)):
        cs = [c for c in hh if c['_g'] == g]; cv = curve(g)
        dl = sorted(max(days(c['pdate'], c['dos']), 0) for c in cs if c['_paid'] and c['pdate'] is not None)
        groups.append(dict(group=g, claims=len(cs), paid_claims=sum(1 for c in cs if c['_paid']), median_days_to_pay=median(dl),
                           paid_by_week_4=cv[3], paid_by_week_8=cv[7], paid_by_week_13=cv[12], paid_by_week_26=cv[25], paid_by_week_52=cv[51],
                           yield_all=yld(g, '__none__'), weekly_rate_by_age_bucket=HZ[g]))
    excl = [dict(forecast_class=k, claims=sum(1 for x in detail if x['forecast_class'] == k),
                 expected=sum(x['expected_amount'] for x in detail if x['forecast_class'] == k)) for k in CLASSES]
    return dict(as_of=A.isoformat(), mode=mode, params=P, weekly=weekly,
                totals=dict(open_claims=sum(tot[CLASSES[0]]), denials_working_unadjusted=sum(tot[CLASSES[1]]),
                            paid_not_posted_unadjusted=sum(tot[CLASSES[2]]), recent_not_billed_unadjusted=sum(LAG),
                            new_billings_unadjusted=sum(NEW), total=sum(w['total'] for w in weekly)),
                nonpaying_payers=sorted(nonpay.values(), key=lambda x: -x['expected']), groups=groups, pooled_rate=pool,
                age_buckets=[f'{a}' if a == b else (f'{a}+' if b >= 600 else f'{a}-{b}') for a, b in BUCKETS],
                yield_overall=Yall, run_rate=newrows, recent_shortfall=lagrows, open_claim_classes=excl, detail=detail,
                claims_in_history=len(hh), claims_billed=len(H))

def actual_weekly(claims, as_of, weeks=13, back=0):
    """Actual dated insurance payments per week (Saturday after as_of .. Friday), for charts and back-tests."""
    A = d(as_of); out = []
    for k in range(-back, weeks):
        a = A + timedelta(days=7 * k); b = a + timedelta(days=7); old = new = 0.0
        for c in claims:
            if c['type'] == 'insurance' and c['ip'] > 0 and c['pdate'] is not None and a < c['pdate'] <= b:
                if c['dos'] <= A: old += c['ip']
                else: new += c['ip']
        out.append(dict(week_ending=b.isoformat(), from_claims_billed_by_as_of=old, from_later_claims=new, total=old + new))
    return out

def backtest(claims, as_of, params=None):
    """Forecast as if on as_of, compared with what was actually paid (dated payments only)."""
    R = run(claims, as_of, params, mode='backtest')
    act = actual_weekly(claims, as_of, R['params']['horizon_weeks'])
    rows = []
    for w, a in zip(R['weekly'], act):
        rows.append(dict(week_ending=w['week_ending'], forecast=w['total'], actual=a['total']))   # status ignored in back-test mode
    F = sum(r['forecast'] for r in rows); Aa = sum(r['actual'] for r in rows)
    return dict(as_of=R['as_of'], weekly=rows, forecast_total=F, actual_total=Aa, difference_pct=(F - Aa) / Aa if Aa else None,
                mean_abs_weekly_miss=(sum(abs(r['forecast'] - r['actual']) for r in rows) / Aa) if Aa else None)

def summary(R, ndigits=2):
    """Compact, rounded result used as the golden test file."""
    rd = lambda v: round(v, ndigits) if isinstance(v, float) else v
    return dict(as_of=R['as_of'], totals={k: rd(v) for k, v in R['totals'].items()},
                weekly=[{k: rd(v) for k, v in w.items()} for w in R['weekly']],
                open_claim_classes=[{k: rd(v) for k, v in x.items()} for x in R['open_claim_classes']],
                nonpaying_payers=[x['payer'] for x in R['nonpaying_payers']],
                groups=[dict(group=g['group'], claims=g['claims'], paid_claims=g['paid_claims'], yield_all=round(g['yield_all'], 6),
                             paid_by_week_13=round(g['paid_by_week_13'], 6)) for g in R['groups']],
                claims_billed=R['claims_billed'], claims_in_history=R['claims_in_history'])

# ----------------------------------------------------------------------------- performance (v1.1)
def standardise_lines(rows, claims):
    """Optional CPT line file: claim_id, cpt, units, expected_amount, paid_amount (blank = allocate the claim payment)."""
    ids = {c['id'] for c in claims}; out = {}; issues = {}
    def bad(k): issues[k] = issues.get(k, 0) + 1
    def num(v):
        v = ''.join(str(v if v is not None else '').replace('$', '').replace(',', '').split())
        if v == '': return None
        try: return float(v)
        except ValueError: return 'bad'
    for r in rows:
        cid = str(r.get('claim_id', '')).strip()
        if cid not in ids: bad('line for unknown claim_id (dropped)'); continue
        cpt = ' '.join(str(r.get('cpt') or '').split()).upper() or NOT_SET
        ea = num(r.get('expected_amount')); pa = num(r.get('paid_amount')); un = num(r.get('units'))
        if ea == 'bad' or ea is None: bad('line expected_amount missing or invalid (treated as 0)'); ea = 0.0
        if pa == 'bad': bad('line paid_amount invalid (allocated from claim)'); pa = None
        out.setdefault(cid, []).append(dict(cpt=cpt, units=(un if isinstance(un, float) else 1.0), ea=max(ea, 0.0), pa=(None if pa is None else max(pa, 0.0))))
    return out, issues

def _units(claims, R, lines=None, use_lines=False):
    P = R['params']; A = d(R['as_of'])
    nonpay = {x['payer'] for x in R['nonpaying_payers']}
    own = {g['group'] for g in R['groups']} - {POOLED}
    grp = lambda p: 'Payers that do not pay' if p in nonpay else (p if p in own else POOLED)
    share = {CLASSES[0]: 1.0, CLASSES[1]: P['denial_working_share'], CLASSES[2]: P['paid_not_posted_share']}
    det = {x['claim_id']: x for x in R['detail']}
    v1 = A - timedelta(days=7 * P['run_rate_gap_weeks']); v0 = v1 - timedelta(days=7 * P['run_rate_weeks'])
    units = []
    for c in claims:
        if not (c['type'] == 'insurance' and c['sub'] and c['dos'] <= A and (c['sdate'] is None or c['sdate'] <= A)): continue
        paid = c['ip'] > 0 and (c['pdate'] is None or c['pdate'] <= A)
        age = days(A, c['dos']); g = grp(c['payer']); x = det.get(c['id'])
        cl = x['forecast_class'] if x else None
        fc = sum(x['weekly']) * share.get(cl, 0.0) if x else 0.0
        is_open = (not paid) and c['status'] == 'OPEN'
        base = dict(dims=dict(sales_rep=c['rep'], clinic=c['clinic'], referring_provider=c['prov'], payer=c['payer'], panel=c['panel'],
                              test_category=c['tm'], cpt=None),
                    g=g, tm=c['tm'], month=c['dos'].isoformat()[:7], mat=age >= P['maturity_days'], paid=paid,
                    lag=(max(days(c['pdate'], c['dos']), 0) if paid and c['pdate'] is not None else None),
                    closed_no=(age >= P['maturity_days']) and not paid and c['status'] in ('ADJUSTED', 'PATIENT_RESP'),
                    rr=(v0 < c['dos'] <= v1 and c['ea'] > 0 and c['payer'] not in nonpay))
        col = c['ip'] if paid else 0.0
        oc = c['ea'] if is_open and cl is not None and not cl.startswith('Excluded') else 0.0
        on = c['ea'] if is_open and (cl is None or cl.startswith('Excluded')) else 0.0
        if not use_lines or not (lines or {}).get(c['id']):
            u = dict(base); u.update(ea=c['ea'], col=col, fc=fc, oc=oc, on=on, open=1 if is_open else 0, n=1)
            if use_lines: u['dims'] = dict(base['dims'], cpt='(no line detail)')
            units.append(u); continue
        ls = lines[c['id']]; tot = sum(l['ea'] for l in ls)
        for l in ls:
            sh = l['ea'] / tot if tot > 0 else 1.0 / len(ls)
            lc = (l['pa'] if l['pa'] is not None else col * sh) if paid else 0.0
            u = dict(base); u['dims'] = dict(base['dims'], cpt=l['cpt'])
            u.update(ea=l['ea'], col=lc, fc=fc * sh, oc=oc * sh, on=on * sh, open=(1 if is_open else 0), n=1, units=l['units'])
            units.append(u)
    return units

def performance(claims, R, dim, by=None, lines=None):
    """KPIs per value of `dim` (and of `by` when given). Rates use matured claims only; the index compares what was
    collected with what the same payer / test mix collects across the whole client."""
    P = R['params']
    use_lines = 'cpt' in (dim, by)
    U = _units(claims, R, lines, use_lines)
    def cell(u):
        a = '' if 'payer' in (dim, by) else u['g']
        b = u['dims'][by] if by else ('' if dim in ('panel', 'cpt', 'test_category') else u['tm'])
        return (a, b)
    rate = {}
    for u in U:
        if u['mat'] and u['ea'] > 0:
            k = cell(u); s = rate.setdefault(k, [0.0, 0.0]); s[0] += u['col']; s[1] += u['ea']
    rate = {k: (v[0] / v[1] if v[1] > 0 else 0.0) for k, v in rate.items()}
    f = P['include_unbilled'] * P['volume_factor']
    kc = {}
    for r in R['run_rate']: kc[(r['group'], r['test_category'])] = kc.get((r['group'], r['test_category']), 0.0) + sum(r['weekly'])
    for r in R['recent_shortfall']: kc[(r['group'], r['test_category'])] = kc.get((r['group'], r['test_category']), 0.0) + r['cash']
    krr = {}
    for u in U:
        if u['rr']: krr[(u['g'], u['tm'])] = krr.get((u['g'], u['tm']), 0.0) + u['ea']
    agg = {}
    for u in U:
        key = (u['dims'][dim], u['dims'][by]) if by else (u['dims'][dim],)
        a = agg.get(key)
        if a is None:
            a = agg[key] = dict(n=0, ea=0.0, col=0.0, mn=0, mea=0.0, mcol=0.0, mpn=0, mpea=0.0, mpcol=0.0, lags=[], cno=0, bench=0.0,
                                on_n=0, oea=0.0, oc=0.0, onc=0.0, fo=0.0, fu=0.0, months={})
        a['n'] += 1; a['ea'] += u['ea']; a['col'] += u['col']
        mo = a['months'].setdefault(u['month'], [0, 0.0, 0.0]); mo[0] += 1; mo[1] += u['ea']; mo[2] += u['col']
        if u['mat']:
            a['mn'] += 1; a['mea'] += u['ea']; a['mcol'] += u['col']; a['bench'] += u['ea'] * rate.get(cell(u), 0.0)
            if u['col'] > 0: a['mpn'] += 1; a['mpea'] += u['ea']; a['mpcol'] += u['col']
            if u['closed_no']: a['cno'] += 1
        if u['lag'] is not None: a['lags'].append(u['lag'])
        if u['open']: a['on_n'] += 1; a['oea'] += u['ea']
        a['oc'] += u['oc']; a['onc'] += u['on']; a['fo'] += u['fc']
        if u['rr']:
            k = (u['g'], u['tm']); a['fu'] += (u['ea'] / krr[k] * kc.get(k, 0.0) * f) if krr.get(k) else 0.0
    def median(v):
        v = sorted(v); n = len(v)
        return None if n == 0 else (v[n // 2] if n % 2 else (v[n // 2 - 1] + v[n // 2]) / 2)
    rows = []
    total_fc = sum(a['fo'] + a['fu'] for a in agg.values())
    for key, a in agg.items():
        idx = a['mcol'] / a['bench'] if a['bench'] > 0 else None
        if a['mn'] < P['rating_min_claims']: rt = 'Too few claims'
        elif idx is None: rt = 'No benchmark'
        elif idx >= P['index_good']: rt = 'Above expected'
        elif idx <= P['index_poor']: rt = 'Below expected'
        else: rt = 'As expected'
        fc13 = a['fo'] + a['fu']
        rows.append(dict(value=key[0], by_value=(key[1] if by else None), units=a['n'], expected=a['ea'], collected=a['col'],
                         matured_units=a['mn'], matured_expected=a['mea'], matured_collected=a['mcol'],
                         paid_pct_of_expected=(a['mcol'] / a['mea'] if a['mea'] > 0 else None),
                         paid_units_pct=(a['mpn'] / a['mn'] if a['mn'] else None),
                         yield_when_paid=(a['mpcol'] / a['mpea'] if a['mpea'] > 0 else None),
                         median_days_to_pay=median(a['lags']), closed_unpaid_pct=(a['cno'] / a['mn'] if a['mn'] else None),
                         benchmark_collected=a['bench'], benchmark_pct=(a['bench'] / a['mea'] if a['mea'] > 0 else None),
                         index=idx, rating=rt, open_units=a['on_n'], open_expected=a['oea'], open_collectible=a['oc'],
                         open_not_collectible=a['onc'], forecast_open_claims=a['fo'], forecast_unbilled=a['fu'], forecast_13w=fc13,
                         forecast_share=(fc13 / total_fc if total_fc > 0 else None),
                         monthly=[dict(month=m, units=v[0], expected=v[1], collected=v[2]) for m, v in sorted(a['months'].items())]))
    rows.sort(key=lambda r: (-r['expected'], str(r['value']), str(r['by_value'])))
    return dict(dimension=dim, by=by, unit=('line' if use_lines else 'claim'), rows=rows)


if __name__ == '__main__':
    # usage: python cf_engine.py claims.csv config.json                       -> forecast summary
    #        python cf_engine.py claims.csv config.json lines.csv|- VIEW [BY]  -> performance rows (CSV-ready JSON)
    rows = read_csv(sys.argv[1]); cfg = json.load(open(sys.argv[2]))
    claims, issues = standardise(rows, cfg)
    R = run(claims, cfg['as_of'], cfg.get('params'))
    if len(sys.argv) > 4:
        lines = None
        if sys.argv[3] != '-':
            lines, line_issues = standardise_lines(read_csv(sys.argv[3]), claims)
        P = performance(claims, R, sys.argv[4], sys.argv[5] if len(sys.argv) > 5 else None, lines)
        for r in P['rows']: r.pop('monthly', None)
        print(json.dumps(P, indent=1))
    else:
        print(json.dumps(dict(issues=issues, **summary(R)), indent=1))
