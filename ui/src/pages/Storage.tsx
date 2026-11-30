import { useState } from 'react'
import { api } from '../api'
import { errorMessage, formatBytes, storageLabel, useData } from '../lib'
import type { Destination, Volume } from '../types'
import { Alert, Meter, PageHeader, Panel, Readout, StatusTag } from '../hud/Hud'
import { CapacityGauge } from '../hud/CapacityGauge'

export function StoragePage({ onChanged }: { onChanged: () => void }) {
  const volumes = useData(() => api.get<Volume[]>('/storage/volumes'), 5000)
  const destination = useData(() => api.get<Destination>('/storage/destination'), 5000)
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
      <PageHeader index="02" title="Storage matrix" subtitle="Backups are written to one drive you choose. MIRA never switches to another drive on its own." />

      {d?.isConfigured && st && !st.isAvailable && (
        <Alert tone="danger" title={storageLabel(st.availability)}>
          {st.message} Uploads are paused until the drive is back.
        </Alert>
      )}

      <div className="storage-grid">
        <Panel title="Capacity" tag="STO-01" tone={tone === 'success' ? 'default' : tone}>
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
        </Panel>

        <Panel title="Active destination" tag="STO-02" tone={tone === 'success' ? 'default' : tone}>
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
              <dt>Detail</dt>
              <dd className="muted">{st.message}</dd>
            </dl>
          )}
          <p className="note">
            A single drive is not a complete backup. If it fails, is lost or is damaged, its files are gone. Keep a second copy of important files
            on another device.
          </p>
        </Panel>
      </div>

      <Panel title={d?.isConfigured ? 'Change destination' : 'Select drive'} tag="STO-03">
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
    </>
  )
}
