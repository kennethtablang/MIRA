import { useState } from 'react'
import { api } from '../api'
import { UsageBars } from '../hud/UsageBars'
import { SecondCopyPanel } from '../hud/SecondCopy'
import { RecoveryPanel } from '../hud/Recovery'
import { FileHealthPanel } from '../hud/FileHealth'
import { errorMessage, formatBytes, storageLabel, useData } from '../lib'
import type { Destination, Mirror, Volume, Usage } from '../types'
import { Alert, Meter, PageHeader, Panel, Readout, StatusTag } from '../hud/Hud'
import { CapacityGauge } from '../hud/CapacityGauge'

/** @param months How long the free space lasts at the recent pace. */
function lasts(months: number): string {
  if (months < 1) return 'The free space may last less than a month.'
  if (months < 24) return `The free space lasts about ${Math.round(months) === 1 ? 'a month' : `${Math.round(months)} months`}.`
  return months < 120 ? `The free space lasts about ${Math.round(months / 12)} years.` : 'The free space lasts for more than 10 years.'
}

export function StoragePage({ onChanged }: { onChanged: () => void }) {
  const volumes = useData(() => api.get<Volume[]>('/storage/volumes'), 5000)
  const usage = useData(() => api.get<Usage>('/usage'), 30000)
  const destination = useData(() => api.get<Destination>('/storage/destination'), 5000)
  const mirror = useData(() => api.get<Mirror>('/mirror'), 3000)
  const [selected, setSelected] = useState<string>()
  const [folder, setFolder] = useState('MIRA')
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string>()

  const chosen = volumes.data?.find((v) => v.identifier === selected)
  const d = destination.data
  const st = d?.status
  const tone = !st || !d?.isConfigured ? 'default' : !st.isAvailable ? 'danger' : st.isLowSpace ? 'warn' : 'success'

  async function save() {
    if (!chosen) return
    setSaving(true)
    setError(undefined)
    try {
      await api.put<Destination>('/storage/destination', { volumeIdentifier: chosen.identifier, relativeDirectory: folder })
      setSelected(undefined)
      await Promise.all([destination.refresh(), volumes.refresh()])
      onChanged()
    } catch (e) {
      setError(errorMessage(e))
    } finally {
      setSaving(false)
    }
  }

  return (
    <>
      <PageHeader title="Storage" subtitle="Backups are written to one drive you choose. MIRA never switches to another drive on its own." />

      {d?.isConfigured && st && !st.isAvailable && (
        <Alert tone="danger" title={storageLabel(st.availability)}>
          {st.message} Uploads are paused until the drive is back.
        </Alert>
      )}

      {usage.data?.categories.length === 0 && <RecoveryPanel />}

      <div className="storage-grid">
        <Panel title="Capacity" tone={tone === 'success' ? 'default' : tone}>
          <CapacityGauge
            totalBytes={st?.totalBytes ?? null}
            freeBytes={st?.freeBytes ?? null}
            lowSpace={st?.isLowSpace ?? false}
            available={!d?.isConfigured || (st?.isAvailable ?? false)}
          />
          <div className="gauge-foot">
            <Readout label="Free">{formatBytes(st?.freeBytes)}</Readout>
            <Readout label="Total">{formatBytes(st?.totalBytes)}</Readout>
          </div>
          {st?.freeBytes != null && !!usage.data?.monthlyBytes && (
            <p className="muted small">Your library grows by about {formatBytes(usage.data.monthlyBytes)} a month. {lasts(st.freeBytes / usage.data.monthlyBytes)}</p>
          )}
        </Panel>

        <div className="stack">
        <Panel title="Active destination" tone={tone === 'success' ? 'default' : tone}>
          {!d && <p className="muted">Scanning…</p>}
          {d && !d.isConfigured && <p className="empty">No destination selected. Choose a drive below.</p>}
          {d?.isConfigured && st && (
            <dl className="facts">
              <dt>Drive</dt>
              <dd>
                {d.volumeLabel ?? 'Unnamed drive'} {d.driveLetter && <span className="muted mono">[{d.driveLetter}]</span>}
              </dd>
              <dt>Folder</dt>
              <dd className="mono wrap">{st.rootPath ?? `${d.driveLetter ?? ''}\\${d.relativeRoot ?? ''}`}</dd>
              <dt>Status</dt>
              <dd>
                <StatusTag tone={tone === 'default' ? 'default' : tone}>{st.isLowSpace ? 'Low space' : storageLabel(st.availability)}</StatusTag>
              </dd>
              {(st.availability !== 'Available' || st.isLowSpace) && (
                <>
                  <dt>Detail</dt>
                  <dd className="muted">{st.message}</dd>
                </>
              )}
            </dl>
          )}
        </Panel>
        {usage.data && usage.data.categories.length > 0 && (
          <Panel title="What uses the space">
            <UsageBars usage={usage.data} />
            {usage.data.devices.length > 1 && (
              <p className="muted small">{usage.data.devices.map((x) => `${x.name}: ${x.files.toLocaleString()} files, ${formatBytes(x.bytes)}`).join(' · ')}</p>
            )}
            {usage.data.trashBytes > 0 && <p className="muted small">{formatBytes(usage.data.trashBytes)} of this is in the trash. Empty it in the Library to free the space now.</p>}
          </Panel>
        )}
        </div>
      </div>

      {d?.isConfigured && (
        <SecondCopyPanel mirror={mirror.data} volumes={volumes.data ?? []} mainVolume={d.volumeIdentifier}
          onChanged={async () => { await Promise.all([mirror.refresh(), destination.refresh(), volumes.refresh()]); onChanged() }} />
      )}

      {usage.data && usage.data.largest.length > 0 && (
        <Panel title="Largest files">
          <table className="hud-table">
            <tbody>
              {usage.data.largest.map((f) => (
                <tr key={f.backupId}>
                  <td className="wrap">{f.name}</td>
                  <td className="muted">{f.deviceName}</td>
                  <td className="num mono">{formatBytes(f.sizeBytes)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </Panel>
      )}

      <Panel title={d?.isConfigured ? 'Change destination' : 'Select drive'}>
        {volumes.error && <Alert tone="danger" title="Drive scan failed">{volumes.error}</Alert>}
        <div className="volume-grid">
          {volumes.data?.map((v) => {
            const used = v.totalBytes ? ((v.totalBytes - v.freeBytes) / v.totalBytes) * 100 : 0
            return (
              <button
                key={v.identifier}
                className={`volume ${selected === v.identifier ? 'selected' : ''} ${v.isSelected ? 'current' : ''}`}
                disabled={!v.isReady}
                onClick={() => setSelected(v.identifier)}
                aria-pressed={selected === v.identifier}
              >
                <span className="volume-head">
                  <span className="volume-letter">{v.driveLetter ?? '--'}</span>
                  <span className="volume-name">{v.label ?? 'Local Disk'}</span>
                  {v.isSelected && <StatusTag tone="success">In use</StatusTag>}
                </span>
                <span className="volume-meta">
                  {v.kind}
                  {v.fileSystem ? ` · ${v.fileSystem}` : ''}
                  {v.isSystemVolume ? ' · Windows drive' : ''}
                </span>
                {v.isReady ? (
                  <>
                    <Meter percent={used} label={`${v.driveLetter ?? 'Drive'} used`} />
                    <span className="volume-meta mono">
                      {formatBytes(v.freeBytes)} free / {formatBytes(v.totalBytes)}
                    </span>
                  </>
                ) : (
                  <span className="volume-meta">Not ready</span>
                )}
              </button>
            )
          })}
        </div>

        {chosen && (
          <div className="confirm-panel">
            {chosen.isSystemVolume && (
              <Alert tone="warn" title="This is the Windows system drive">
                Backups here are lost if this computer's disk fails. An external drive is recommended.
              </Alert>
            )}
            {chosen.kind === 'Network' && (
              <Alert tone="warn" title="Network drive">Network drives are not fully supported. NTFS on a local or USB drive is recommended.</Alert>
            )}
            <label className="field">
              <span className="field-label">Folder on {chosen.driveLetter ?? 'the drive'}</span>
              <input value={folder} onChange={(e) => setFolder(e.target.value)} placeholder="MIRA" spellCheck={false} />
            </label>
            <p className="muted small">
              MIRA creates this folder if needed and stores files under <span className="mono">Library</span>, organized by device, type and date.
            </p>
            {error && <Alert tone="danger" title="Drive rejected">{error}</Alert>}
            <div className="actions">
              <button className="btn btn-primary" onClick={save} disabled={saving}>
                {saving ? 'Verifying drive…' : `Engage ${chosen.driveLetter ?? 'drive'}`}
              </button>
              <button className="btn" onClick={() => setSelected(undefined)} disabled={saving}>
                Cancel
              </button>
            </div>
          </div>
        )}
      </Panel>

      {d?.isConfigured && <FileHealthPanel mirror={mirror.data} onRepair={mirror.refresh} />}
    </>
  )
}
