import type { ReactNode } from 'react'
import { api } from '../api'
import type { PageId } from '../App'
import { FULL_NAME, formatAgo, formatBytes, storageLabel, useData } from '../lib'
import type { AttentionItem, BackupItem, Device, HistoryItem, Paged, ServerStatus, Stats, Usage } from '../types'
import { Alert, Meter, Panel, StatusTag } from '../hud/Hud'
import type { View } from './Library'
import { RecoveryPanel } from '../hud/Recovery'
import { ServerCore } from '../hud/ServerCore'
import { ActivityList } from '../hud/ActivityList'
import { Thumb } from '../hud/Thumb'
import { UsageBars } from '../hud/UsageBars'

export function Overview({ status, statusError, onNavigate, onOpenPhoto }: { status?: ServerStatus; statusError?: string; onNavigate: (page: PageId) => void; onOpenPhoto: (view: View, backupId: string) => void }) {
  const stats = useData(() => api.get<Stats>('/stats'), 10000)
  const attention = useData(() => api.get<AttentionItem[]>('/attention'), 10000)
  const recent = useData(() => api.get<Paged<HistoryItem>>('/backup/history?pageSize=8'), 4000)
  const devices = useData(() => api.get<Device[]>('/devices'), 10000)
  const usage = useData(() => api.get<Usage>('/usage'), 30000)
  const photos = useData(() => api.get<Paged<BackupItem>>('/files?media=true&sort=Taken&pageSize=12'), 15000)
  const memories = useData(() => api.get<BackupItem[]>(`/files/memories?offsetMinutes=${-new Date().getTimezoneOffset()}`), 600000)

  const storage = status?.storage
  const link = status?.deviceApi
  const active = devices.data?.filter((d) => d.status === 'Active') ?? []
  const lastUpload = recent.data?.items[0]?.finishedAt
  const usedPct = storage?.totalBytes && storage.freeBytes != null ? ((storage.totalBytes - storage.freeBytes) / storage.totalBytes) * 100 : 0
  const problems = attention.data ?? []
  const verdict = getVerdict()

  /** The one sentence this page exists for. The most basic missing step comes first. */
  function getVerdict(): { tone: string; title: string; text: ReactNode; action?: ReactNode } {
    if (!status) return { tone: statusError ? 'danger' : 'idle', title: statusError ? 'No link to the server' : 'Checking…', text: statusError ?? 'Reading the state of your backups.' }
    if (link?.state === 'Error') return { tone: 'danger', title: 'Phones can’t connect', text: link.error, action: go('settings', 'Open settings') }
    if (link?.state !== 'Running') return { tone: 'warn', title: 'Backups are off', text: 'Phones can’t back up until the server is started again.', action: go('settings', 'Open settings') }
    if (storage?.availability === 'NotConfigured') return { tone: 'warn', title: 'Choose a backup drive', text: 'MIRA needs to know where to keep your files before a phone can back up.', action: go('storage', 'Choose drive') }
    if (devices.data && active.length === 0) return { tone: 'warn', title: 'Pair your first phone', text: 'Install MIRA on the phone, then scan a code to connect it to this computer.', action: go('devices', 'Pair a phone') }
    if (problems.length > 0) return { tone: problems.some((p) => p.level === 'Problem') ? 'danger' : 'warn', title: problems.length === 1 ? 'One thing needs attention' : `${problems.length} things need attention`, text: summary() }
    return { tone: 'success', title: 'Backups are running', text: summary(), action: go('library', 'Open library') }
  }

  function go(page: PageId, label: string) {
    return <button className="btn btn-primary" onClick={() => onNavigate(page)}>{label}</button>
  }

  function summary() {
    if (!stats.data) return 'Counting your files…'
    const { fileCount, totalBytes, deviceCount } = stats.data
    if (fileCount === 0) return 'Nothing is backed up yet. Files appear here after the first backup from a phone.'
    return `${fileCount.toLocaleString()} ${fileCount === 1 ? 'file' : 'files'} (${formatBytes(totalBytes)}) from ${deviceCount} ${deviceCount === 1 ? 'phone' : 'phones'}. Last upload ${formatAgo(lastUpload)}.`
  }

  return (
    <>
      <section className={`hero tone-${verdict.tone}`}>
        <ServerCore state={link?.state} />
        <div className="hero-body">
          <span className="hero-eyebrow">MIRA · {FULL_NAME}</span>
          <h1>{verdict.title}</h1>
          <p>{verdict.text}</p>
          {verdict.action && <div className="actions">{verdict.action}</div>}
        </div>
      </section>

      {stats.data?.fileCount === 0 && <RecoveryPanel />}

      {problems.length > 0 && (
        <div className="alerts">
          {problems.map((p) => (
            <Alert key={p.key} tone={p.level === 'Problem' ? 'danger' : 'warn'} title={p.title}
              action={<button className="btn" onClick={() => onNavigate(p.page as PageId)}>Show me</button>}>
              {p.text}
            </Alert>
          ))}
        </div>
      )}

      {memories.data && memories.data.length > 0 && (
        <Strip title="On this day" note={yearsAgo(memories.data)} items={memories.data} onOpen={(i) => onOpenPhoto('memories', i.backupId)} />
      )}
      {photos.data && photos.data.items.length > 0 && (
        <Strip title="Latest photos" items={photos.data.items} onOpen={(i) => onOpenPhoto('media', i.backupId)} onAll={() => onNavigate('library')} />
      )}

      <div className="overview-cols">
        <Panel title="Phones" actions={<button className="btn btn-ghost" onClick={() => onNavigate('devices')}>Manage</button>}>
          {devices.data && active.length === 0 && <p className="empty">No phones paired yet.</p>}
          <ul className="rows">
            {active.map((d) => (
              <li key={d.id}>
                <span className="row-main">
                  <strong>{d.name}</strong>
                  <span className="muted small">{d.backupCount.toLocaleString()} files · seen {formatAgo(d.lastSeenAt)}</span>
                </span>
                <StatusTag tone={d.isOnline ? 'success' : 'default'}>{d.isOnline ? 'Online' : 'Offline'}</StatusTag>
              </li>
            ))}
          </ul>
        </Panel>

        <Panel title="Backup drive" tone={storage?.isLowSpace ? 'warn' : 'default'} actions={<button className="btn btn-ghost" onClick={() => onNavigate('storage')}>Details</button>}>
          {storage?.isAvailable ? (
            <>
              <div className="big-line"><strong>{formatBytes(storage.freeBytes)}</strong> free of {formatBytes(storage.totalBytes)}</div>
              <Meter percent={usedPct} tone={storage.isLowSpace ? 'warn' : 'default'} label="Drive used" />
              {usage.data && <UsageBars usage={usage.data} />}
            </>
          ) : (
            <p className="empty">{storage ? storageLabel(storage.availability) : '…'}</p>
          )}
        </Panel>

        <Panel title="Recent uploads" actions={<button className="btn btn-ghost" onClick={() => onNavigate('activity')}>All activity</button>}>
          <ActivityList items={recent.data?.items ?? []} emptyText="No uploads yet" compact />
        </Panel>
      </div>
    </>
  )
}

function yearsAgo(items: BackupItem[]): string {
  const years = [...new Set(items.map((i) => new Date().getFullYear() - new Date(i.originalCreatedAt!).getFullYear()))].sort((a, b) => a - b)
  return years.length === 1 ? `${years[0]} ${years[0] === 1 ? 'year' : 'years'} ago` : `${years[0]} to ${years[years.length - 1]} years ago`
}

function Strip({ title, note, items, onAll, onOpen }: { title: string; note?: string; items: BackupItem[]; onAll?: () => void; onOpen: (item: BackupItem) => void }) {
  return (
    <section className="strip">
      <header>
        <h2 className="panel-title">{title}</h2>
        {note && <span className="muted">{note}</span>}
        {onAll && <button className="btn btn-ghost" onClick={onAll}>All photos</button>}
      </header>
      <div className="strip-items">
        {items.slice(0, 12).map((i) => (
          <button key={i.backupId} onClick={() => onOpen(i)} aria-label={`View ${i.name}`} title={i.name}>
            <Thumb fileId={i.fileId} fallback={i.category === 'Video' ? '▶' : i.name} />
            {i.category === 'Video' && <span className="tile-play" aria-hidden>▶</span>}
          </button>
        ))}
      </div>
    </section>
  )
}
