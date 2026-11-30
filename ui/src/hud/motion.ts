import { useEffect, useRef, useState } from 'react'

const query = '(prefers-reduced-motion: reduce)'

/** True when the OS asks for reduced motion. All JS-driven animation must check this. */
export function useReducedMotion(): boolean {
  const [reduced, setReduced] = useState(() => window.matchMedia(query).matches)
  useEffect(() => {
    const mq = window.matchMedia(query)
    const onChange = () => setReduced(mq.matches)
    mq.addEventListener('change', onChange)
    return () => mq.removeEventListener('change', onChange)
  }, [])
  return reduced
}

/** Animates a number from its previous value to `target` (ease-out cubic). Jumps immediately under reduced motion. */
export function useCountUp(target: number, durationMs = 700): number {
  const reduced = useReducedMotion()
  const [value, setValue] = useState(reduced ? target : 0)
  const current = useRef(value)

  useEffect(() => {
    if (reduced || !Number.isFinite(target)) {
      current.current = target
      setValue(target)
      return
    }
    const from = current.current
    if (from === target) return
    const start = performance.now()
    let frame = 0
    const step = (now: number) => {
      const p = Math.min(1, (now - start) / durationMs)
      const v = from + (target - from) * (1 - Math.pow(1 - p, 3))
      current.current = v
      setValue(v)
      if (p < 1) frame = requestAnimationFrame(step)
    }
    frame = requestAnimationFrame(step)
    return () => cancelAnimationFrame(frame)
  }, [target, durationMs, reduced])

  return value
}

/** Reveals text one character at a time. Shows the full text immediately under reduced motion. */
export function useTypedText(text: string, charMs = 18, startDelayMs = 0): string {
  const reduced = useReducedMotion()
  const [count, setCount] = useState(reduced ? text.length : 0)

  useEffect(() => {
    if (reduced) {
      setCount(text.length)
      return
    }
    setCount(0)
    let i = 0
    let interval = 0
    const timeout = window.setTimeout(() => {
      interval = window.setInterval(() => {
        i++
        setCount(i)
        if (i >= text.length) window.clearInterval(interval)
      }, charMs)
    }, startDelayMs)
    return () => {
      window.clearTimeout(timeout)
      window.clearInterval(interval)
    }
  }, [text, charMs, startDelayMs, reduced])

  return text.slice(0, count)
}
