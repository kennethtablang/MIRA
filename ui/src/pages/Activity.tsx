import { useState } from 'react'
import { api } from '../api'
import { useData } from '../lib'
import type { HistoryItem, Paged } from '../types'
import { Alert, PageHeader, Panel } from '../hud/Hud'
import { TelemetryLog } from '../hud/TelemetryLog'

export function ActivityPage() {
  const [page, setPage] = useState(1)
  const history = useData(() => api.get<Paged<HistoryItem>>(`/backup/history?page=${page}&pageSize=50`), 4000)
  const data = history.data
  const pages = data ? Math.max(1, Math.ceil(data.totalCount / data.pageSize)) : 1

  return (
    <>
      <PageHeader index="04" title="Backup activity" subtitle="Every finished, failed or abandoned upload, newest first." />
      {history.error && <Alert tone="danger" title="Telemetry unavailable">{history.error}</Alert>}
      <Panel
        title="Telemetry stream"
        tag={data ? `${data.totalCount.toLocaleString()} EVENTS` : 'LOG-01'}
        actions={
          <div className="pager">
            <button className="btn btn-small" disabled={page <= 1} onClick={() => setPage((p) => p - 1)}>
              ◂ Newer
            </button>
            <span className="mono muted">
              {String(data?.page ?? page).padStart(2, '0')}/{String(pages).padStart(2, '0')}
            </span>
            <button className="btn btn-small" disabled={!data?.hasMore} onClick={() => setPage((p) => p + 1)}>
              Older ▸
            </button>
          </div>
        }
      >
        <div className="tl-legend mono">
          <span className="tone-success-text">[OK ] stored</span>
          <span className="tone-success-text">[DUP] already stored</span>
          <span className="tone-danger-text">[ERR] failed</span>
          <span className="tone-warn-text">[EXP] abandoned</span>
          <span className="muted">[CXL] cancelled</span>
        </div>
        <TelemetryLog items={data?.items ?? []} emptyText="No uploads yet." />
      </Panel>
    </>
  )
}
