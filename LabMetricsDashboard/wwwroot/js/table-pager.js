// Shared numbered pager for admin tables (Manage Users, Sent Emails, Email Log).
//   window.renderTablePager(container, page, pages, onPage, options)
// Renders « ‹ 1 … 4 5 6 … 20 › » into container; clears it when there is only one page.
// options.compact: for narrow places (a sidebar): no « » buttons and one page either side, ‹ 1 … 5 6 7 … 20 ›.
(function () {
    function item(label, target, opts) {
        opts = opts || {};
        if (opts.ellipsis) return '<li class="page-item disabled"><span class="page-link">…</span></li>';
        var cls = 'page-item' + (opts.disabled ? ' disabled' : '') + (opts.active ? ' active' : '');
        return '<li class="' + cls + '"><button type="button" class="page-link" data-page="' + target + '"'
            + (opts.title ? ' title="' + opts.title + '" aria-label="' + opts.title + '"' : '')
            + (opts.active ? ' aria-current="page"' : '') + (opts.disabled ? ' disabled' : '') + '>' + label + '</button></li>';
    }

    window.renderTablePager = function (container, page, pages, onPage, options) {
        if (!container) return;
        var compact = !!(options && options.compact);
        var span = compact ? 1 : 2;
        pages = Math.max(1, pages || 1);
        if (pages <= 1) { container.innerHTML = ''; container.onclick = null; return; }

        var html = (compact ? '' : item('&laquo;', 1, { disabled: page <= 1, title: 'First page' }))
            + item('&lsaquo;', page - 1, { disabled: page <= 1, title: 'Previous page' });
        var start = Math.max(1, page - span), end = Math.min(pages, page + span);
        if (start > 1) { html += item('1', 1); if (start > 2) html += item('', 0, { ellipsis: true }); }
        for (var p = start; p <= end; p++) html += item(String(p), p, { active: p === page });
        if (end < pages) { if (end < pages - 1) html += item('', 0, { ellipsis: true }); html += item(String(pages), pages); }
        html += item('&rsaquo;', page + 1, { disabled: page >= pages, title: 'Next page' })
            + (compact ? '' : item('&raquo;', pages, { disabled: page >= pages, title: 'Last page' }));

        container.innerHTML = '<ul class="pagination pagination-sm mb-0">' + html + '</ul>';
        container.onclick = function (e) {
            var btn = e.target.closest('[data-page]');
            if (!btn || btn.disabled) return;
            var n = Number(btn.getAttribute('data-page'));
            if (n >= 1 && n <= pages && n !== page) onPage(n);
        };
    };
})();
