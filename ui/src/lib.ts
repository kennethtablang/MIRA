import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError } from './api'
import { isHostIdle, onHostIdleChange } from './hostState'
import type { StorageAvailability } from './types'

/** "1 file", "2 files" */
export function countFiles(n: number): string {
  return `${n.toLocaleString()} ${n === 1 ? 'file' : 'files'}`
}

export function formatBytes(bytes: number | null | undefined): string {
  if (bytes == null) return '—'
  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  let value = bytes
  let unit = 0
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024
    unit++
  }
  return `${value.toFixed(value >= 100 || unit === 0 ? 0 : 1)} ${units[unit]}`
}

const dateTime = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' })
const relative = new Intl.RelativeTimeFormat(undefined, { numeric: 'auto' })

export function formatDate(iso: string | null | undefined): string {
  return iso ? dateTime.format(new Date(iso)) : '—'
}

export function formatAgo(iso: string | null | undefined): string {
  if (!iso) return 'never'
  const seconds = Math.round((new Date(iso).getTime() - Date.now()) / 1000)
  const abs = Math.abs(seconds)
  if (abs < 45) return 'just now'
  if (abs < 3600) return relative.format(Math.round(seconds / 60), 'minute')
  if (abs < 86400) return relative.format(Math.round(seconds / 3600), 'hour')
  return relative.format(Math.round(seconds / 86400), 'day')
}

export function storageLabel(availability: StorageAvailability): string {
  switch (availability) {
    case 'Available':
      return 'Available'
    case 'NotConfigured':
      return 'Not set up'
    case 'VolumeMissing':
      return 'Drive disconnected'
    case 'FolderMissing':
      return 'Folder missing'
    case 'IdentityMismatch':
      return 'Wrong drive'
    case 'NotWritable':
      return 'Read-only'
  }
}

export function errorMessage(error: unknown): string {
  if (error instanceof ApiError) return error.message
  if (error instanceof Error) return error.message
  return 'Something went wrong.'
}

/** Loads data and optionally re-polls it. Keeps the last good value while refreshing. */
export const FULL_NAME = 'Memory Intelligence and Retrieval Assistant'

export function useData<T>(load: () => Promise<T>, intervalMs?: number) {
  const [data, setData] = useState<T>()
  const [error, setError] = useState<string>()
  const loadRef = useRef(load)
  useEffect(() => {
    loadRef.current = load
  })

  const refresh = useCallback(async () => {
    try {
      setData(await loadRef.current())
      setError(undefined)
    } catch (e) {
      setError(errorMessage(e))
    }
  }, [])

  useEffect(() => {
    void refresh()
    if (!intervalMs) return
    // Polling stops while the window is minimized or hidden and catches up as soon as it is visible.
    const id = window.setInterval(() => {
      if (!isHostIdle()) void refresh()
    }, intervalMs)
    const unsubscribe = onHostIdleChange((idle) => {
      if (!idle) void refresh()
    })
    return () => {
      window.clearInterval(id)
      unsubscribe()
    }
  }, [refresh, intervalMs])

  return { data, error, refresh }
}
