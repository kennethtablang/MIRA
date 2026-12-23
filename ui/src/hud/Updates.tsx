import { useState } from 'react'
import { api } from '../api'
import { errorMessage, formatBytes, formatDate } from '../lib'
import type { UpdateStatus } from '../types'
import { Alert, Meter, Panel } from './Hud'

interface Props {
  update: UpdateStatus
  onChanged: () => void
}

function useUpdateActions(onChanged: () => void) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string>()

  async function run(action: () => Promise<unknown>) {
    setBusy(true)
    setError(undefined)
    try {
      await action()
      onChanged()
    } catch (e) {
      setError(errorMessage(e))
    } finally {
      setBusy(false)
    }
  }

  return {
    busy,
    error,
    check: () => run(() => api.post('/updates/check')),
    install: () => run(() => api.post('/updates/install')),
    setAutoCheck: (autoCheck: boolean) => run(() => api.put('/updates/settings', { autoCheck })),
  }
}

function Progress({ update }: { update: UpdateStatus }) {
  const percent = Math.round(update.progress * 100)
  return (
    <>
      <Meter percent={percent} active label="Update download" />
      <div className="muted mono">
        {update.state === 'Installing' ? 'MIRA will close and open again by itself.' : `${percent}% of ${formatBytes(update.sizeBytes)}`}
      </div>
    </>
  )
}

// Outlives the component, which is recreated on every page change.
let resultDismissed = false

/** Shown above every page except Settings, and only when there is something to do or to know. */
export function UpdateNotice({ update, onChanged }: Props) {
  const { busy, error, install } = useUpdateActions(onChanged)
  const [dismissed, setDismissed] = useState(resultDismissed)

  if (update.state === 'Downloading' || update.state === 'Installing') {
    return (
      <Alert tone="info" title={update.state === 'Installing' ? 'Installing update' : `Downloading MIRA ${update.availableVersion}`}>
        <Progress update={update} />
      </Alert>
    )
  }
  if (update.state === 'Available') {
    const problem = error ?? update.error
    return (
      <Alert
        tone={problem ? 'warn' : 'info'}
        title={`Update available: MIRA ${update.availableVersion}`}
        action={
          <button className="btn btn-primary" onClick={install} disabled={busy}>
            Update now
          </button>
        }
      >
        {problem ?? `${formatBytes(update.sizeBytes)}. MIRA restarts once. Your backups, settings and paired phones are kept.`}
      </Alert>
    )
  }
  if (update.lastResult && !dismissed) {
    return (
      <Alert
        tone={update.lastResult.succeeded ? 'info' : 'warn'}
        title={update.lastResult.succeeded ? 'Update installed' : 'Update not installed'}
        action={
          <button className="btn" onClick={() => { resultDismissed = true; setDismissed(true) }}>
            Dismiss
          </button>
        }
      >
        {update.lastResult.message}
      </Alert>
    )
  }
  return null
}

export function UpdatePanel({ update, onChanged }: Props) {
  const { busy, error, check, install, setAutoCheck } = useUpdateActions(onChanged)
  const working = update.state === 'Downloading' || update.state === 'Installing'
  const problem = error ?? update.error

  return (
    <Panel title="Updates" tag="SYS-03">
      <dl className="facts">
        <dt>Installed</dt>
        <dd className="mono">{update.currentVersion}</dd>
        <dt>Latest</dt>
        <dd className="mono">
          {update.availableVersion ?? (update.state === 'UpToDate' ? 'You have the latest version' : '—')}
          {update.checkedAt && <span className="muted"> checked {formatDate(update.checkedAt)}</span>}
        </dd>
      </dl>
      {update.availableVersion && update.notes && <p className="muted pre-line">{update.notes}</p>}
      {problem && <Alert tone="warn" title="Update problem">{problem}</Alert>}
      {working && <Progress update={update} />}
      <div className="actions">
        {update.availableVersion && (
          <button className="btn btn-primary" onClick={install} disabled={busy || working}>
            Update to {update.availableVersion}
          </button>
        )}
        <button className="btn" onClick={check} disabled={busy || working || update.state === 'Checking'}>
          {update.state === 'Checking' ? 'Checking…' : 'Check for updates'}
        </button>
        <label className="check">
          <input type="checkbox" checked={update.autoCheck} disabled={busy} onChange={(e) => setAutoCheck(e.target.checked)} />
          Check once a day
        </label>
      </div>
      <p className="note">Checking contacts GitHub, where MIRA's releases are published. Nothing about your files or phones is sent.</p>
    </Panel>
  )
}
