/*
 * Revenue Analysis snapshot extractor (weekly build, step 5).
 *
 * Injected by LRN.SnapshotGenerator's RevenueAnalysisSnapshotExtractor into the built page in a headless
 * browser, after window.__raReady. It is NOT part of the page: the template never includes it, so the page
 * users open or download never carries it. Keep it beside RevenueAnalysisTemplate.html and change the two
 * together: it reads the template's markup (page-section, panel, eyebrow, hint, chip-toggle, kpi-card,
 * data-table, insights-panel) and its globals (goPage, PAGE_META, Chart, filtersActive, AI_INSIGHTS).
 *
 * window.__raExtract(options) returns one JSON string in the shape of section 1A of
 * docs/dashboard/Revenue Dashboard.md: { dashboard, filter_context, pages: [ { page_id, …, blocks } ] }.
 *
 * HIPAA: only the nine analysis pages are read. Source Data (sec-sourcedata), which lists claims, is never
 * opened or read, and nothing outside the page's displayed aggregates is collected.
 */
(function () {
  'use strict';

  // Prompt section 6, in dashboard order. `section` is the page's <section id="sec-…">.
  const PAGES = [
    { id: 'overview',           section: 'overview',    insights: 'insights-overview' },
    { id: 'trends',             section: 'trends',      insights: 'insights-trends' },
    { id: 'payer',              section: 'payer',       insights: 'insights-payer' },
    { id: 'service',            section: 'service',     insights: 'insights-service', views: 'service-view-toggle' },
    { id: 'cpt',                section: 'cpt',         insights: 'insights-cpt' },
    { id: 'provider_clinic',    section: 'provider',    insights: 'insights-prov', dim: 'bill' },
    { id: 'provider_referring', section: 'provider',    insights: 'insights-prov', dim: 'rend' },
    { id: 'claimstatus',        section: 'claimstatus', insights: 'insights-claimstatus' },
    { id: 'denial',             section: 'denial',      insights: 'insights-denial' },
  ];

  // Toggles that are not "the same chart, another measure": page-level views / tabs (handled per page),
  // how many items a chart shows, card sort order, expand / collapse. Left at their default.
  const SKIP_TOGGLES = new Set(['service-view-toggle', 'prov-dim-toggle', 'combo-sort-toggle', 'arcs-expand-toggle', 'np-mix-toggle']);

  // Parts of a panel that are read on their own (or are controls), so not repeated in displayed_text.
  const NOT_TEXT = '.panel-head,.chart-box,.table-wrap,.chip-toggle,.search-box,.pager,.kpi-grid,.insights-panel,button,select,input,script,style,svg,canvas';

  const clean = s => String(s == null ? '' : s).replace(/[ \t ]+/g, ' ').replace(/\s*\n\s*/g, '\n').trim();
  const visible = el => !!el && (typeof el.checkVisibility === 'function'
    ? el.checkVisibility()
    : !!(el.offsetWidth || el.offsetHeight || el.getClientRects().length));
  const textOf = el => el ? clean(el.innerText) : '';
  // Text as written, not as styled: no CSS capitals ("The Big Picture", not "THE BIG PICTURE"), one line,
  // with a space between neighbouring elements (a rank badge and the name: "1 United Healthcare").
  function plainText(el) {
    if (!el) return '';
    const parts = [];
    const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT);
    for (let n = walker.nextNode(); n; n = walker.nextNode()) {
      const t = n.nodeValue.replace(/\s+/g, ' ').trim();
      if (t && n.parentElement && !n.parentElement.closest('svg,button,script,style') && visible(n.parentElement)) parts.push(t);
    }
    return parts.join(' ').replace(/\s+/g, ' ').trim();
  }
  const headText = el => plainText(el).replace(/[▾▴▼▲↑↓⇅]/g, '').trim();   // without the sort arrows
  const settle = () => new Promise(r => requestAnimationFrame(() => setTimeout(r, 40)));
  const round = v => (typeof v === 'number' && isFinite(v) && !Number.isInteger(v)) ? Math.round(v * 10000) / 10000 : v;

  function roundDeep(v) {
    if (Array.isArray(v)) return v.map(roundDeep);
    if (v && typeof v === 'object') { const o = {}; for (const k of Object.keys(v)) o[k] = roundDeep(v[k]); return o; }
    return round(v);
  }

  // ---------------------------------------------------------------- pieces of a panel
  function kpiTiles(root) {
    return [...root.querySelectorAll('.kpi-card')].filter(visible)
      .map(c => textOf(c).split('\n').filter(l => !/View source claims/i.test(l)).join('\n'))
      .filter(Boolean);
  }

  function activeToggles(panel) {
    return [...panel.querySelectorAll('.chip-toggle')].filter(t => visible(t) && !t.classList.contains('topn-toggle'))
      .map(t => t.querySelector('button.active')).filter(Boolean).map(textOf);
  }

  function axisTitle(chart, id) {
    try {
      const s = chart.options && chart.options.scales && chart.options.scales[id];
      const t = s && s.title && s.title.display !== false ? s.title.text : null;
      return t ? (Array.isArray(t) ? t.join(' ') : String(t)) : id;
    } catch (e) { return id; }
  }

  function charts(panel) {
    const out = [];
    for (const canvas of panel.querySelectorAll('canvas')) {
      const box = canvas.closest('.chart-box') || canvas;
      if (!visible(box)) continue;
      const chart = (typeof Chart !== 'undefined' && Chart.getChart) ? Chart.getChart(canvas) : null;
      if (!chart || !chart.data) continue;
      const horizontal = chart.options && chart.options.indexAxis === 'y';
      out.push({
        chart_id: canvas.id || null,
        type: chart.config && chart.config.type || null,
        labels: (chart.data.labels || []).map(l => Array.isArray(l) ? l.join(' ') : l),
        datasets: (chart.data.datasets || []).map((d, i) => {
          const axisId = horizontal ? d.xAxisID : d.yAxisID;
          const ds = { label: d.label == null ? null : String(d.label), axis: axisId ? axisTitle(chart, axisId) : null, data: roundDeep(d.data || []) };
          if (d.type && d.type !== (chart.config && chart.config.type)) ds.type = d.type;
          if (chart.isDatasetVisible && !chart.isDatasetVisible(i)) ds.hidden = true;
          return ds;
        }),
      });
    }
    return out;
  }

  function tables(panel) {
    const out = [];
    for (const table of panel.querySelectorAll('table')) {
      if (!visible(table)) continue;
      const headRow = table.tHead ? [...table.tHead.rows].pop() : null;
      const heads = headRow ? [...headRow.cells].map(headText) : [];
      const keep = heads.map(h => h.toLowerCase() !== 'view');          // the "View source claims" link column
      const rows = [];
      for (const body of table.tBodies) {
        for (const tr of body.rows) {
          if (!visible(tr)) continue;
          const cells = [...tr.cells].map(plainText).filter((_, i) => keep[i] !== false);
          if (cells.some(Boolean)) rows.push(cells);
        }
      }
      const t = { table_id: table.id || null, columns: heads.filter((_, i) => keep[i] !== false), rows, rows_shown: rows.length };
      const pager = [...panel.querySelectorAll('.pager')].filter(visible).map(textOf).find(Boolean);
      if (pager) t.pagination = pager.replace(/\n/g, ' ');
      out.push(t);
    }
    return out;
  }

  function displayedText(panel) {
    const parts = [];
    let lastParent = null;
    const walker = document.createTreeWalker(panel, NodeFilter.SHOW_TEXT);
    for (let n = walker.nextNode(); n; n = walker.nextNode()) {
      const t = clean(n.nodeValue);
      if (!t) continue;
      const p = n.parentElement;
      if (!p || p.closest(NOT_TEXT) || !visible(p)) continue;
      const block = p.closest('div,li,td,tr,p') || p;
      parts.push((lastParent && block !== lastParent ? '\n' : (parts.length ? ' ' : '')) + t);
      lastParent = block;
    }
    return clean(parts.join(''));
  }

  function readPanel(panel, view, variantOf) {
    const head = panel.querySelector('.panel-head') || panel;
    return {
      kind: 'panel',
      section_label: plainText(head.querySelector('.eyebrow')) || null,
      title: plainText(head.querySelector('h3')) || null,
      description: [...head.querySelectorAll('.hint')].filter(visible).map(plainText).filter(Boolean).join(' ') || null,
      active_toggles: activeToggles(panel),
      variant_of_toggle: variantOf || null,
      view: view || null,
      kpi_tiles: kpiTiles(panel),
      charts: charts(panel),
      tables: tables(panel),
      displayed_text: displayedText(panel) || null,
    };
  }

  // The panel as shown, then once per other button of each of its measure toggles (then put back).
  async function readPanelWithVariants(panel, view) {
    const blocks = [readPanel(panel, view, null)];
    const toggles = [...panel.querySelectorAll('.chip-toggle')]
      .filter(t => visible(t) && !t.classList.contains('topn-toggle') && !SKIP_TOGGLES.has(t.id));
    for (const toggle of toggles) {
      const original = toggle.querySelector('button.active');
      for (const btn of [...toggle.querySelectorAll('button')]) {
        if (btn === original) continue;
        btn.click(); await settle();
        blocks.push(readPanel(panel, view, textOf(btn)));
      }
      if (original) { original.click(); await settle(); }
    }
    return blocks;
  }

  const isPanel = p => !p.parentElement || !p.parentElement.closest('.panel');   // outermost panels only
  // Hidden panels too (not_displayed), so from the markup, not the rendering.
  const labelOf = p => { const e = p.querySelector('.panel-head .eyebrow') || p.querySelector('.eyebrow'); return e ? clean(e.textContent).replace(/\n/g, ' ') : ''; };

  // ---------------------------------------------------------------- one page
  async function readPage(def, opts) {
    goPage(def.section);
    await settle();
    let tab = null;
    if (def.dim) {
      const btn = document.querySelector('#prov-dim-toggle button[data-dim="' + def.dim + '"]');
      if (btn && !btn.classList.contains('active')) { btn.click(); await settle(); }
      tab = btn ? textOf(btn) : null;
    }

    const section = document.getElementById('sec-' + def.section);
    const meta = (typeof PAGE_META !== 'undefined' && PAGE_META[def.section]) || {};
    const notes = [], tiles = [], panels = [], attention = [];
    const seen = new Set();

    // A page with views (Panel & Bill Type) is read once per view; panels outside both views are read once.
    const viewButtons = def.views ? [...document.querySelectorAll('#' + def.views + ' button')] : [null];
    const firstView = def.views ? document.querySelector('#' + def.views + ' button.active') : null;
    for (const vb of viewButtons) {
      if (vb && !vb.classList.contains('active')) { vb.click(); await settle(); }
      const view = vb ? textOf(vb) : null;

      for (const c of section.querySelectorAll('.callout')) {
        if (!visible(c) || c.closest('.insights-panel')) continue;
        const t = textOf(c);
        if (!t) continue;
        if (c.classList.contains('coral')) { if (!attention.includes(t)) attention.push(t); }
        else if (!notes.some(n => n.text === t)) notes.push({ kind: 'page_note', text: t });
      }
      for (const g of section.querySelectorAll('.kpi-grid')) {
        if (g.closest('.panel') || !visible(g)) continue;
        for (const t of kpiTiles(g)) if (!tiles.includes(t)) tiles.push(t);
      }
      for (const p of [...section.querySelectorAll('.panel')].filter(isPanel)) {
        if (seen.has(p) || !visible(p)) continue;
        if (!labelOf(p) && !p.querySelector('h3')) {
          // A control strip (the Clinic / Referring Provider toggle): keep its note, not its buttons.
          const t = [...p.querySelectorAll('.hint')].filter(visible).map(textOf).filter(Boolean).join(' ');
          if (t && !notes.some(n => n.text === t)) notes.push({ kind: 'page_note', text: t });
          seen.add(p);
          continue;
        }
        // Each panel is read once: in its own view, or (outside every view) in the first view.
        const inView = def.views && p.closest('#otype-view,#combo-view');
        seen.add(p);
        panels.push(...await readPanelWithVariants(p, inView ? view : null));
      }
    }
    if (firstView && !firstView.classList.contains('active')) { firstView.click(); await settle(); }

    const hidden = [...section.querySelectorAll('.panel')].filter(isPanel)
      .filter(p => !seen.has(p) && labelOf(p))
      .map(p => { const h = p.querySelector('h3'); return { section_label: labelOf(p), title: h ? clean(h.textContent).replace(/\n/g, ' ') : null }; });

    const blocks = [...notes];
    if (tiles.length) blocks.push({ kind: 'kpi_tiles', tiles });
    blocks.push(...panels);
    for (const t of attention) blocks.push({ kind: 'attention_box', text: t });
    // The page's own (rule-based) insights: the list, without the panel's heading.
    const ins = document.getElementById(def.insights);
    const insText = ins ? textOf(ins.querySelector('.insights-list') || ins) : '';
    if (insText) blocks.push({ kind: 'dashboard_key_insights', text: insText });
    if (hidden.length) blocks.push({ kind: 'not_displayed', sections: hidden });

    const page = {
      page_id: def.id,
      page_title: meta.title || textOf(document.getElementById('page-title')) || null,
      tab,
      page_description: meta.desc || textOf(document.getElementById('page-desc')) || null,
      blocks,
    };
    return limitSize(page, opts);
  }

  // Size guard: a page over maxChars keeps the first maxTableRows rows of each table, and says so.
  function limitSize(page, opts) {
    const max = opts.maxChars || 120000, rowsMax = opts.maxTableRows || 25;
    if (JSON.stringify(page).length <= max) return page;
    const cut = [];
    for (const b of page.blocks) {
      if (b.kind !== 'panel') continue;
      for (const t of b.tables) {
        if (t.rows.length <= rowsMax) continue;
        t.rows_total_on_screen = t.rows.length;
        t.rows = t.rows.slice(0, rowsMax);
        t.rows_shown = t.rows.length;
        cut.push((b.section_label || b.title || t.table_id) + (b.variant_of_toggle ? ' (' + b.variant_of_toggle + ')' : ''));
      }
    }
    if (cut.length) page.blocks.unshift({ kind: 'page_note',
      text: 'Extraction note: to fit the input size, these tables list only their first ' + rowsMax + ' displayed rows: ' + cut.join('; ') + '.' });
    page.extract_warning = JSON.stringify(page).length > max ? 'Page snapshot is still over ' + max + ' characters after trimming tables.' : null;
    return page;
  }

  // ---------------------------------------------------------------- whole snapshot
  window.__raExtract = async function (options) {
    const opts = options || {};
    if (typeof AI_INSIGHTS !== 'undefined' && AI_INSIGHTS)
      throw new Error('This page already carries AI insights: extract from the page built without them.');
    if (typeof filtersActive === 'function' && filtersActive())
      throw new Error('A filter is applied: the snapshot must be the whole week.');

    const want = Array.isArray(opts.pages) && opts.pages.length ? new Set(opts.pages) : null;
    const lab = textOf(document.querySelector('.client-block .v'));
    const foot = [...document.querySelectorAll('.sidebar-foot .row')].map(r => textOf(r).replace(/\n/g, ' ')).join(' · ');
    const dimPill = textOf(document.getElementById('pill-dimfilter'));
    const snapshot = {
      dashboard: (lab ? lab + ' ' : '') + 'Revenue Analysis · LRN',
      filter_context: {
        date_filter: textOf(document.getElementById('pill-period')) || null,
        dimension_filters: (typeof filtersActive === 'function' && !filtersActive()) ? 'None' : (dimPill || null),
        sidebar: foot || null,
      },
      pages: [],
    };
    try {
      for (const def of PAGES) {
        if (want && !want.has(def.id)) continue;
        snapshot.pages.push(await readPage(def, opts));
      }
    } finally {
      // Leave the page as it opened: Clinic view, Overview.
      const clinic = document.querySelector('#prov-dim-toggle button[data-dim="bill"]');
      if (clinic && !clinic.classList.contains('active')) clinic.click();
      goPage('overview');
    }
    return JSON.stringify(snapshot);
  };
})();
