import { useState } from 'react'
import { api } from '../api'
import { useData } from '../lib'
import type { Device, HistoryItem, Paged } from '../types'
import { ActivityList } from '../hud/ActivityList'
import { Alert, PageHeader } from '../hud/Hud'
import { Pager } from '../hud/Pager'

export function ActivityPage() {
  const [problems, setProblems] = useState(false)
  const [device, setDevice] = useState('')
  // A new filter gets a new list, so that rows of the old one never show under it.
  return <Feed key={`${problems}${device}`} problems={problems} device={device} onProblems={setProblems} onDevice={setDevice} />
}

function Feed({ problems, device, onProblems, onDevice }: { problems: boolean; device: string; onProblems: (on: boolean) => void; onDevice: (id: string) => void }) {
  const [page, setPage] = useState(1)
  const devices = useData(() => api.get<Device[]>('/devices'))
  const history = useData(() => api.get<Paged<HistoryItem>>(`/backup/history?page=${page}&pageSize=50&problems=${problems}${device && `&deviceId=${device}`}`), 4000)
  const { refresh } = history
  const data = history.data
  const pages = data ? Math.max(1, Math.ceil(data.totalCount / data.pageSize)) : 1

  function go(next: number) {
    setPage(next)
    window.setTimeout(() => void refresh())
    document.querySelector('.content')?.scrollTo({ top: 0 })
  }

  return (
    <div>
      <PageHeader title="Activity" />
      <div className="tabs" role="group" aria-label="Show">
        <button className="tab" aria-pressed={!problems} onClick={() => onProblems(false)}>All uploads</button>
        <button className="tab" aria-pressed={problems} onClick={() => onProblems(true)}>Problems</button>
      </div>
      {history.error && <Alert tone="danger" title="Activity unavailable">{history.error}</Alert>}
      <div className="sticky-bar">
        <span className="bar-title">{data ? `${data.totalCount.toLocaleString()} ${data.totalCount === 1 ? 'upload' : 'uploads'}` : 'Loading…'}</span>
        {(devices.data?.length ?? 0) > 1 && (
          <select aria-label="Phone" value={device} onChange={(e) => onDevice(e.target.value)}>
            <option value="">All phones</option>
            {devices.data?.map((d) => <option key={d.id} value={d.id}>{d.name}</option>)}
          </select>
        )}
        <span className="bar-space" />
        <Pager page={page} pages={pages} onGo={go} previous="Newer" next="Older" />
      </div>
      {data && <ActivityList items={data.items} emptyText={problems ? 'No problems. Every upload was finished.' : 'No uploads yet. They appear here after the first backup.'} />}
      <div className="bottom-pager"><Pager page={page} pages={pages} onGo={go} previous="Newer" next="Older" /></div>
    </div>
  )
}
