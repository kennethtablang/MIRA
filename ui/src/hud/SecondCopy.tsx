import { useState } from 'react'
import { api } from '../api'
import { countFiles, errorMessage, formatAgo, formatBytes } from '../lib'
import type { Mirror, Volume } from '../types'
import { Alert, Meter, Panel, StatusTag } from './Hud'

/** The copy of the whole library on another drive. */
export function SecondCopyPanel({ mirror: m, volumes, mainVolume, onChanged }: { mirror?: Mirror; volumes: Volume[]; mainVolume: string | null; onChanged: () => Promise<unknown> }) {
  const [choosing, setChoosing] = useState(false)
  const [volume, setVolume] = useState('')
  const [folder, setFolder] = useState('MIRA')
  const [confirm, setConfirm] = useState<'remove' | 'take-over'>()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string>()
  const [done, setDone] = useState<string>()

  const choices = volumes.filter((v) => v.isReady && !v.isSelected && v.identifier !== mainVolume)
  const chosen = choices.find((v) => v.identifier === volume)
  const run = m?.run
  const complete = !!m?.isConfigured && m.pending === 0

  async function act(action: () => Promise<unknown>) {
    setBusy(true)
    setError(undefined)
    setDone(undefined)
    try {
      await action()
      setChoosing(false)
      setConfirm(undefined)
    } catch (e) {
      setError(errorMessage(e))
    } finally {
      await onChanged()
      setBusy(false)
    }
  }

  const save = () => act(() => api.put('/mirror', { volumeIdentifier: volume, relativeDirectory: folder }))
  const takeOver = () =>
    act(async () => {
      const r = await api.post<{ moved: number; leftBehind: number }>('/mirror/take-over')
      setDone(
        `This drive is now the main drive, with ${countFiles(r.moved)}.` +
          (r.leftBehind > 0 ? ` Only on the old drive: ${countFiles(r.leftBehind)}. Reconnect it to open them.` : '') +
          ' Now choose another drive for the second copy.',
      )
    })

  if (!m) return null
  return (
    <Panel title="Second copy" tone={m.isConfigured && !complete ? 'warn' : 'default'}>
      {done && <Alert tone="info" title="Second drive is in use">{done}</Alert>}
      {error && <Alert tone="danger" title="That didn’t work">{error}</Alert>}

      {!m.isConfigured && (
        <p className="muted">
          One drive is not a complete backup: if it fails, everything on it is gone. MIRA can keep a checked copy of all files on another drive,
          repair damaged files from it, and switch to it if the main drive breaks.
        </p>
      )}

      {m.isConfigured && (
        <>
          <dl className="facts">
            <dt>Drive</dt>
            <dd>
              {m.volumeLabel ?? 'Unnamed drive'} {m.driveLetter && <span className="muted mono">[{m.driveLetter}]</span>}{' '}
              {!m.isAvailable && <StatusTag tone="default">Not connected</StatusTag>}
            </dd>
            <dt>Status</dt>
            <dd>
              {complete ? <StatusTag tone="success">Complete: {countFiles(m.copied)}</StatusTag>
                : <StatusTag tone="warn">{`${countFiles(m.pending)} (${formatBytes(m.pendingBytes)}) not copied yet`}</StatusTag>}
            </dd>
            <dt>Last complete</dt>
            <dd>{m.completedAt ? formatAgo(m.completedAt) : 'Not yet'}</dd>
          </dl>
          {run?.running && (
            <>
              <Meter percent={run.total ? (run.checked / run.total) * 100 : 0} active label="Second copy progress" />
              <div className="muted mono">{run.checked.toLocaleString()} of {run.total.toLocaleString()} files</div>
            </>
          )}
          {!run?.running && run?.message && <p className="note">{run.message}</p>}
          {!m.isAvailable && <p className="muted small">You can keep this drive unplugged. Connect it now and then, and MIRA copies what is new.</p>}
        </>
      )}

      {m.canTakeOver && confirm !== 'take-over' && (
        <Alert tone="warn" title="Main drive not available" action={<button className="btn" disabled={busy || run?.running} onClick={() => setConfirm('take-over')}>Use this drive instead</button>}>
          If the main drive is only unplugged, connect it again. If it is broken or lost, this drive can replace it.
        </Alert>
      )}
      {confirm === 'take-over' && (
        <div className="confirm-panel">
          <p>
            MIRA will use this drive as the main drive from now on. It holds {countFiles(m.copied)}.
            {m.pending > 0 && ` Not copied yet: ${countFiles(m.pending)}, which you can only open by reconnecting the old drive.`}
          </p>
          <div className="actions">
            <button className="btn btn-primary" disabled={busy} onClick={takeOver}>Make it the main drive</button>
            <button className="btn" disabled={busy} onClick={() => setConfirm(undefined)}>Cancel</button>
          </div>
        </div>
      )}

      {confirm === 'remove' && (
        <div className="confirm-panel">
          <p>MIRA will stop updating the second copy. The files already on that drive stay there.</p>
          <div className="actions">
            <button className="btn btn-primary" disabled={busy} onClick={() => act(() => api.del('/mirror'))}>Stop second copy</button>
            <button className="btn" disabled={busy} onClick={() => setConfirm(undefined)}>Cancel</button>
          </div>
        </div>
      )}

      {choosing && (
        <div className="confirm-panel">
          {choices.length === 0 ? (
            <p className="empty">No other drive is connected. Plug in a second drive and it appears here.</p>
          ) : (
            <>
              <label className="field">
                <span className="field-label">Second drive</span>
                <select value={volume} onChange={(e) => setVolume(e.target.value)}>
                  <option value="">Choose a drive…</option>
                  {choices.map((v) => (
                    <option key={v.identifier} value={v.identifier}>
                      {[v.driveLetter, v.label ?? 'Local Disk', `${formatBytes(v.freeBytes)} free`].filter(Boolean).join(' · ')}
                    </option>
                  ))}
                </select>
              </label>
              <label className="field">
                <span className="field-label">Folder</span>
                <input value={folder} onChange={(e) => setFolder(e.target.value)} placeholder="MIRA" spellCheck={false} />
              </label>
              {chosen && chosen.freeBytes < m.pendingBytes && (
                <Alert tone="warn" title="Not enough free space">Your backups need {formatBytes(m.pendingBytes)}. MIRA would copy until this drive is full.</Alert>
              )}
              <p className="muted small">Use a separate physical drive. Two partitions of the same drive fail together.</p>
            </>
          )}
          <div className="actions">
            <button className="btn btn-primary" disabled={!chosen || busy} onClick={save}>{busy ? 'Checking drive…' : 'Start copying'}</button>
            <button className="btn" disabled={busy} onClick={() => setChoosing(false)}>Cancel</button>
          </div>
        </div>
      )}

      {!choosing && !confirm && (
        <div className="actions">
          {!m.isConfigured && <button className="btn btn-primary" onClick={() => setChoosing(true)}>Set up second copy</button>}
          {m.isConfigured && (run?.running
            ? <button className="btn" onClick={() => act(() => api.post('/mirror/stop'))}>Stop copying</button>
            : (
              <>
                <button className="btn" disabled={busy || !m.isAvailable} onClick={() => act(() => api.post('/mirror/run'))}>Copy now</button>
                <button className="btn btn-ghost" disabled={busy} onClick={() => setConfirm('remove')}>Stop using this drive</button>
              </>
            ))}
        </div>
      )}
    </Panel>
  )
}
