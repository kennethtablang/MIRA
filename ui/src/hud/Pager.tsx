/** Previous and next page. Hidden while everything fits on one page. */
export function Pager({ page, pages, onGo, previous = 'Previous', next = 'Next' }: { page: number; pages: number; onGo: (page: number) => void; previous?: string; next?: string }) {
  if (pages <= 1) return null
  return (
    <nav className="pager" aria-label="Pages">
      <button className="btn btn-small" disabled={page <= 1} onClick={() => onGo(page - 1)}>◂ {previous}</button>
      <span className="muted">Page {page.toLocaleString()} of {pages.toLocaleString()}</span>
      <button className="btn btn-small" disabled={page >= pages} onClick={() => onGo(page + 1)}>{next} ▸</button>
    </nav>
  )
}
