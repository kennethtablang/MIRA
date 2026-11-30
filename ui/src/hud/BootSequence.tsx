import { useEffect, useState } from 'react'
import { useReducedMotion, useTypedText } from './motion'

const SCRIPT = [
  'MIRA // MEMORY INTELLIGENCE & RETRIEVAL ASSISTANT',
  '> secure admin channel ............ LINKED',
  '> loading telemetry modules ....... OK',
  '> calibrating holographic display . OK',
  '> rendering command interface',
].join('\n')

/**
 * Short launch sequence (~1.3s). Skipped entirely under reduced motion; any click or key skips it.
 */
export function BootSequence({ onDone }: { onDone: () => void }) {
  const reduced = useReducedMotion()
  const typed = useTypedText(SCRIPT, 5)
  const [leaving, setLeaving] = useState(false)
  const finished = typed.length === SCRIPT.length

  useEffect(() => {
    if (reduced) onDone()
  }, [reduced, onDone])

  useEffect(() => {
    if (!finished) return
    const leave = window.setTimeout(() => setLeaving(true), 220)
    const done = window.setTimeout(onDone, 520)
    return () => {
      window.clearTimeout(leave)
      window.clearTimeout(done)
    }
  }, [finished, onDone])

  useEffect(() => {
    const skip = () => onDone()
    window.addEventListener('keydown', skip)
    return () => window.removeEventListener('keydown', skip)
  }, [onDone])

  if (reduced) return null

  return (
    <div className={`boot-overlay ${leaving ? 'leaving' : ''}`} onClick={onDone} aria-hidden>
      <div className="boot-frame">
        <span className="br br-tl" />
        <span className="br br-tr" />
        <span className="br br-bl" />
        <span className="br br-br" />
        <pre className="boot-text">
          {typed}
          <span className="caret" />
        </pre>
      </div>
    </div>
  )
}
