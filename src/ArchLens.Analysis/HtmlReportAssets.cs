using System.Text;
using System.Net;

namespace ArchLens.Analysis;

internal static class HtmlReportAssets
{
    public static string Esc(string text) => WebUtility.HtmlEncode(text);

    public static void AppendStyles(StringBuilder sb) => sb.AppendLine("""
          <style>
            :root { --bg: #f8fafc; --card: #ffffff; --text: #0f172a; --muted: #475569; --border: #e2e8f0; }
            body { font-family: system-ui, -apple-system, Segoe UI, Roboto, sans-serif; background: var(--bg); color: var(--text); margin: 0; padding: 24px; }
            .container { max-width: 1280px; margin: 0 auto; }
            h1 { margin: 0 0 6px; font-size: 1.75rem; }
            h2 { margin: 0 0 12px; font-size: 1.2rem; }
            h3 { margin: 14px 0 8px; font-size: 1rem; color: #334155; }
            .meta { color: var(--muted); font-size: 0.9rem; margin: 0 0 16px; }
            .kpi-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(130px, 1fr)); gap: 12px; margin-bottom: 20px; }
            .kpi-card { background: var(--card); border: 1px solid var(--border); border-radius: 10px; padding: 14px; text-align: center; }
            .kpi-card.danger { border-color: #ef4444; background: #fef2f2; }
            .kpi-card.warn { border-color: #f59e0b; background: #fffbeb; }
            .kpi-card.ok { border-color: #22c55e; background: #f0fdf4; }
            .kpi-val { font-size: 1.6rem; font-weight: 700; }
            .kpi-label { font-size: 0.8rem; color: var(--muted); text-transform: uppercase; letter-spacing: .04em; }
            .card { background: var(--card); border: 1px solid var(--border); border-radius: 10px; padding: 18px; margin-bottom: 20px; }
            .table-scroll { overflow-x: auto; }
            .dsm-scroll { max-height: 70vh; overflow: auto; }
            table { border-collapse: separate; border-spacing: 0; width: 100%; font-size: 0.88rem; }
            th, td { border-right: 1px solid var(--border); border-bottom: 1px solid var(--border); padding: 6px 8px; text-align: left; }
            tr th:first-child, tr td:first-child { border-left: 1px solid var(--border); }
            thead tr:first-child th { border-top: 1px solid var(--border); }
            th { background: #f1f5f9; }
            .dsm thead th { position: sticky; top: 0; z-index: 2; }
            .dsm thead th.corner { left: 0; z-index: 3; }
            .dsm th, .dsm td { text-align: center; min-width: 26px; padding: 4px; }
            .dsm th.row-hdr { position: sticky; left: 0; z-index: 1; background: #f8fafc; text-align: left; white-space: nowrap; max-width: 300px; overflow: hidden; text-overflow: ellipsis; }
            .dsm td.diag { background: #f1f5f9; color: #94a3b8; }
            .dsm td.dep { color: #2563eb; font-weight: bold; }
            .dsm td.dep.cycle { background: #fee2e2; color: #dc2626; }
            .dsm tbody tr:hover td:not(.cycle), .dsm tbody tr:hover th.row-hdr, .dsm .dsm-hl:not(.cycle) { background: #eff6ff; }
            .dsm thead th.dsm-hl { background: #dbeafe; }
            .sortable thead th { cursor: pointer; user-select: none; white-space: nowrap; }
            .sortable thead th:hover { background: #e2e8f0; }
            .sortable thead th[data-dir="asc"]::after { content: " \25B2"; font-size: 0.7rem; }
            .sortable thead th[data-dir="desc"]::after { content: " \25BC"; font-size: 0.7rem; }
            .search { padding: 6px 10px; border: 1px solid var(--border); border-radius: 6px; margin-bottom: 10px; width: 280px; }
            .badge { padding: 2px 8px; border-radius: 999px; font-size: 0.78rem; font-weight: 600; }
            .badge.error { background: #fee2e2; color: #b91c1c; }
            .badge.warning { background: #fef3c7; color: #b45309; }
            .badge.info { background: #e0f2fe; color: #0369a1; }
            .ok-text { color: #15803d; font-weight: 600; }
            .warn-text { color: #b45309; font-weight: 600; }
            .note-banner { background: #f0f9ff; border: 1px solid #bae6fd; border-left: 4px solid #0284c7; border-radius: 6px; padding: 8px 12px; margin: 0 0 12px; color: #0c4a6e; font-size: 0.88rem; }
            .degraded-banner { background: #fef2f2; border: 1px solid #ef4444; border-left: 4px solid #dc2626; border-radius: 8px; padding: 12px 16px; margin-bottom: 18px; color: #991b1b; }
            .degraded-banner p { margin: 6px 0 0; font-size: 0.9rem; color: #7f1d1d; }
            details { margin-top: 10px; }
            summary { cursor: pointer; font-weight: 600; color: #334155; margin-bottom: 8px; }
            code { font-family: ui-monospace, SFMono-Regular, Consolas, monospace; font-size: 0.85em; }
          </style>
        """);

    public static void AppendClientScript(StringBuilder sb) => sb.AppendLine("""
        <script>
          const input = document.getElementById('hotspotFilter');
          if (input) {
            input.addEventListener('input', () => {
              const q = input.value.toLowerCase();
              for (const row of document.querySelectorAll('#hotspotsTable tbody tr')) {
                row.style.display = row.textContent.toLowerCase().includes(q) ? '' : 'none';
              }
            });
          }

          const hotspotsTable = document.getElementById('hotspotsTable');
          if (hotspotsTable) {
            const headers = hotspotsTable.querySelectorAll('thead th');
            headers.forEach((th, colIdx) => {
              th.addEventListener('click', () => {
                const tbody = hotspotsTable.querySelector('tbody');
                const rows = Array.from(tbody.querySelectorAll('tr'));
                const isNum = th.dataset.sort === 'num';
                const nextDir = th.dataset.dir === 'desc' ? 'asc' : 'desc';
                headers.forEach(h => h.removeAttribute('data-dir'));
                th.dataset.dir = nextDir;
                rows.sort((a, b) => {
                  const av = (a.children[colIdx]?.textContent || '').trim();
                  const bv = (b.children[colIdx]?.textContent || '').trim();
                  const cmp = isNum ? (parseFloat(av) || 0) - (parseFloat(bv) || 0) : av.localeCompare(bv);
                  return nextDir === 'asc' ? cmp : -cmp;
                });
                rows.forEach(r => tbody.appendChild(r));
              });
            });
          }

          const dsm = document.getElementById('dsmTable');
          if (dsm) {
            let activeCol = null;
            const clearCol = () => {
              if (activeCol === null) return;
              dsm.querySelectorAll('[data-col="' + activeCol + '"]').forEach(el => el.classList.remove('dsm-hl'));
              activeCol = null;
            };
            dsm.addEventListener('mouseover', e => {
              const cell = e.target.closest('td[data-col], th[data-col]');
              const col = cell ? cell.dataset.col : null;
              if (col === activeCol) return;
              clearCol();
              if (col !== null) {
                activeCol = col;
                dsm.querySelectorAll('[data-col="' + col + '"]').forEach(el => el.classList.add('dsm-hl'));
              }
            });
            dsm.addEventListener('mouseleave', clearCol);
          }
        </script>
        """);
}
