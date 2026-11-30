import { api } from '../api'
import type { PageId } from '../App'
import { formatBytes, storageLabel, useData } from '../lib'
import type { HistoryItem, Paged, ServerStatus, Stats } from '../types'
import { Alert, CountUp, Meter, PageHeader, Panel, Readout } from '../hud/Hud'
import { ServerCore } from '../hud/ServerCore'
import { TelemetryLog } from '../hud/TelemetryLog'

function uptime(since: string | null | undefined): string {
  if (!since) return '—'
  const s = Math.max(0, Math.floor((Date.now() - new Date(since).getTime()) / 1000))
  const h = Math.floor(s / 3600)
  const m = Math.floor((s % 3600) / 60)
  return `${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}`
}

export function Overview({ status, statusError, onNavigate }: { status?: ServerStatus; statusError?: string; onNavigate: (page: PageId) => void }) {
  const stats = useData(() => api.get<Stats>('/stats'), 10000)
  const recent = useData(() => api.get<Paged<HistoryItem>>('/backup/history?pageSize=10'), 4000)
  const storage = status?.storage
  const api_ = status?.deviceApi
  const usedPct = storage?.totalBytes && storage.freeBytes != null ? ((storage.totalBytes - storage.freeBytes) / storage.totalBytes) * 100 : 0
  const lastUpload = recent.data?.items[0]?.finishedAt
  const uploading = !!lastUpload && Date.now() - new Date(lastUpload).getTime() < 60_000
  const storageTone = !storage ? 'default' : !storage.isAvailable ? 'danger' : storage.isLowSpace ? 'warn' : 'success'

  return (
    <>
      <PageHeader index="01" title="Overview" subtitle="Live status of this backup server." />

      <div className="alerts">
        {statusError && !status && <Alert tone="danger" title="No link to server">{statusError}</Alert>}
        {api_?.state === 'Error' && <Alert tone="danger" title="Server error">{api_.error}</Alert>}
        {api_?.state === 'Stopped' && (
          <Alert tone="warn" title="Server stopped" action={<button className="btn" onClick={() => onNavigate('settings')}>Open settings</button>}>
            Phones cannot back up until the server is started again.
          </Alert>
        )}
        {storage?.availability === 'NotConfigured' && (
          <Alert tone="info" title="Storage not set up" action={<button className="btn btn-primary" onClick={() => onNavigate('storage')}>Set up storage</button>}>
            Choose the drive where backups are stored before pairing phones.
          </Alert>
        )}
        {storage && !storage.isAvailable && storage.availability !== 'NotConfigured' && (
          <Alert tone="danger" title={storageLabel(storage.availability)}>
            {storage.message} New uploads are paused; phones keep their files queued until the drive is back.
          </Alert>
        )}
        {storage?.isLowSpace && <Alert tone="warn" title="Low storage space">{storage.message}</Alert>}
      </div>

      <div className="overview-grid">
        <div className="overview-side">
          <Panel title="Storage" tag="STO-01" tone={storageTone === 'default' ? 'default' : storageTone}>
            <Readout label="Drive" tone={storageTone}>
              {storage?.volumeLabel ?? storage?.driveLetter ?? (storage?.availability === 'NotConfigured' ? 'Not set up' : '—')}
            </Readout>
            <Readout label="State" tone={storageTone}>{storage ? (storage.isLowSpace ? 'Low space' : storageLabel(storage.availability)) : '…'}</Readout>
            <Readout label="Free" sub={`of ${formatBytes(storage?.totalBytes)}`}>{formatBytes(storage?.freeBytes)}</Readout>
            {storage?.totalBytes != null && (
              <Meter percent={usedPct} tone={storage.isLowSpace ? 'warn' : 'default'} active={uploading} label="Drive used" />
            )}
          </Panel>
          <Panel title="Device link" tag="NET-01">
            <Readout label="Port">{api_ ? `:${api_.port}` : '—'}</Readout>
            <Readout label="Uptime">{api_?.state === 'Running' ? uptime(api_.startedAt) : '—'}</Readout>
            <Readout label="Address" sub={api_?.connection.serverName}>{api_?.connection.addresses[0] ?? '—'}</Readout>
          </Panel>
        </div>

        <ServerCore state={api_?.state} port={api_?.port} />

        <div className="overview-side">
          <Panel title="Library" tag="LIB-01">
            <Readout label="Files backed up">{stats.data ? <CountUp value={stats.data.fileCount} /> : '…'}</Readout>
            <Readout label="Data stored">{stats.data ? <CountUp value={stats.data.totalBytes} format={formatBytes} /> : '…'}</Readout>
            <Readout label="Backup records" sub="Per-device, incl. duplicates">{stats.data ? <CountUp value={stats.data.backupCount} /> : '…'}</Readout>
          </Panel>
          <Panel title="Devices" tag="DEV-01" actions={<button className="btn btn-ghost" onClick={() => onNavigate('devices')}>Manage</button>}>
            <Readout label="Paired">{stats.data ? <CountUp value={stats.data.deviceCount} /> : '…'}</Readout>
          </Panel>
        </div>
      </div>

      <Panel title="Telemetry" tag="LOG-01" actions={<button className="btn btn-ghost" onClick={() => onNavigate('activity')}>Full log</button>}>
        <TelemetryLog items={recent.data?.items ?? []} emptyText="No uploads yet. Pair a phone to start backing up." compact />
      </Panel>
    </>
  )
}
