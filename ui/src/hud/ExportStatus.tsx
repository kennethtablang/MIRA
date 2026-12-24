import { useState } from 'react'
import { api } from '../api'
import { countFiles, errorMessage, useData } from '../lib'
import type { ExportProgress } from '../types'
import { Alert, Meter } from './Hud'

/** Shows the copy to a folder while it runs, and its result until it is dismissed. It goes on when the page is left. */
export function ExportStatus() {
  const status = useData(() => api.get<ExportProgress>('/files/export'), 1000)
  const [error, setError] = useState<string>()
  const s = status.data
  if (!s?.folder) return null

  async function act(action: () => Promise<unknown>) {
    setError(undefined)
    try {
      await action()
    } catch (e) {
      setError(errorMessage(e))
    }
    await status.refresh()
  }

  if (s.run.running)
    return (
      <Alert tone="info" title="Copying files" action={<button className="btn" onClick={() => act(() => api.post('/files/export/stop'))}>Stop</button>}>
        <Meter percent={s.run.total ? (s.run.checked / s.run.total) * 100 : 0} active label="Copying files" />
        <span className="mono">{s.run.checked.toLocaleString()} of {s.run.total.toLocaleString()} files</span> to {s.folder}
      </Alert>
    )

  const problem = !!s.run.message || s.failedCount > 0
  return (
    <Alert tone={problem ? 'warn' : 'info'} title={s.run.message ? 'Not finished' : problem ? 'Some files were not copied' : 'Copied'}
      action={<button className="btn" onClick={() => act(() => api.del('/files/export'))}>Dismiss</button>}>
      {countFiles(s.copied)} copied to {s.folder}. {s.already > 0 && `${countFiles(s.already)} already there. `}
      {s.failedCount > 0 && `${countFiles(s.failedCount)} failed: ${s.failed.join(', ')}${s.failedCount > s.failed.length ? '…' : ''}. `}
      {s.run.message} {error}
    </Alert>
  )
}
