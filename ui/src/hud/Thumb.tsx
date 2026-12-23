import { useEffect, useRef, useState } from 'react'
import { api } from '../api'

// Images need the admin token, which an <img> address can't carry, so they are fetched and kept as object URLs.
const MAX_CACHED = 400
const cache = new Map<string, string>()
const waiting: (() => void)[] = []
let running = 0

async function load(path: string): Promise<string> {
  if (running >= 6) await new Promise<void>((resolve) => waiting.push(resolve))
  running++
  try {
    const url = cache.get(path) ?? URL.createObjectURL(await api.blob(path))
    cache.delete(path)
    cache.set(path, url) // most recently used last
    if (cache.size > MAX_CACHED) {
      const [oldest, oldUrl] = cache.entries().next().value!
      cache.delete(oldest)
      URL.revokeObjectURL(oldUrl)
    }
    return url
  } finally {
    running--
    waiting.shift()?.()
  }
}

/** A thumbnail that loads when it scrolls into view. Shows `fallback` when the server can't make one. */
export function Thumb({ fileId, size = 'Grid', fallback }: { fileId: string; size?: 'Grid' | 'Preview'; fallback: string }) {
  const path = `/files/${fileId}/thumbnail?size=${size}`
  const box = useRef<HTMLDivElement>(null)
  const [image, setImage] = useState<{ path: string; url?: string }>()

  useEffect(() => {
    let current = true
    const observer = new IntersectionObserver(
      (entries) => {
        if (!entries.some((e) => e.isIntersecting)) return
        observer.disconnect()
        load(path).then(
          (url) => current && setImage({ path, url }),
          () => current && setImage({ path }),
        )
      },
      { rootMargin: '300px' },
    )
    observer.observe(box.current!)
    return () => {
      current = false
      observer.disconnect()
    }
  }, [path])

  const url = image?.path === path ? image.url : undefined
  return (
    <div ref={box} className={`thumb ${size === 'Preview' ? 'thumb-large' : ''}`}>
      {url ? <img src={url} alt="" draggable={false} /> : <span className="mono muted">{image?.path === path ? fallback : '…'}</span>}
    </div>
  )
}
