import type { Problem } from './types'

interface Bootstrap {
  apiBase: string
  token: string
  version: string
  shell: string
}

declare global {
  interface Window {
    __MIRA__?: Bootstrap
  }
}

/** Injected by the desktop shell (WebView2) for our origin only. Absent when opened in a normal browser. */
export const bootstrap: Bootstrap | undefined = window.__MIRA__

export class ApiError extends Error {
  readonly status: number
  readonly code: string
  readonly problem?: Problem

  constructor(status: number, code: string, message: string, problem?: Problem) {
    super(message)
    this.status = status
    this.code = code
    this.problem = problem
  }
}

async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
  if (!bootstrap) throw new ApiError(0, 'NO_SHELL', 'Open this dashboard from the MIRA desktop app.')

  let response: Response
  try {
    response = await fetch(`${bootstrap.apiBase}/api/v1${path}`, {
      method,
      headers: {
        'X-Mira-Admin-Token': bootstrap.token,
        ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
      },
      body: body === undefined ? undefined : JSON.stringify(body),
    })
  } catch {
    throw new ApiError(0, 'SERVER_UNREACHABLE', 'The MIRA server is not responding.')
  }

  if (response.status === 204) return undefined as T
  const text = await response.text()
  const data = text ? JSON.parse(text) : undefined
  if (!response.ok) {
    const problem = data as Problem | undefined
    throw new ApiError(response.status, problem?.code ?? 'ERROR', problem?.detail ?? `Request failed (${response.status}).`, problem)
  }
  return data as T
}

async function blob(path: string): Promise<Blob> {
  if (!bootstrap) throw new ApiError(0, 'NO_SHELL', 'Open this dashboard from the MIRA desktop app.')
  const response = await fetch(`${bootstrap.apiBase}/api/v1${path}`, { headers: { 'X-Mira-Admin-Token': bootstrap.token } })
  if (!response.ok) throw new ApiError(response.status, 'ERROR', `Request failed (${response.status}).`)
  return response.blob()
}

export const api = {
  blob,
  get: <T>(path: string) => request<T>('GET', path),
  post: <T>(path: string, body?: unknown) => request<T>('POST', path, body),
  put: <T>(path: string, body?: unknown) => request<T>('PUT', path, body),
  del: <T = void>(path: string) => request<T>('DELETE', path),
}
