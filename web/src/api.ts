import { useEffect, useState } from 'react'

export type Status = 'Queued' | 'Running' | 'Completed' | 'Failed' | 'Cancelled' | 'Interrupted'
export type Trigger = 'Manual' | 'Scheduled' | 'Event'
export type Run = {
  id: string; automationId: string; automationName: string; status: Status; trigger: Trigger;
  eventSource: string | null; eventType: string | null; queuedAt: string; startedAt: string | null;
  finishedAt: string | null; queueDurationMs: number | null; executionDurationMs: number | null;
  retryCount: number; scheduledFor: string | null;
}
export type Details = {
  run: Run; model: string | null; error: string | null; response: string | null; usage: unknown;
  attempt: number; incomingEventId: string | null; cancelRequested: boolean;
  logs: { timestamp: string; message: string; level: string }[];
}
export type AutomationInput = {
  name: string; description: string; instructions: string; trigger: Trigger; cron: string | null;
  eventSource: string | null; eventType: string | null; enabled: boolean; timeoutSeconds: number; maxRetries: number;
}
export type Automation = AutomationInput & {
  id: string; kind: 'Report' | 'GitHubActivity'; nextRunAt: string | null; createdAt: string; updatedAt: string;
}
export type AutomationRow = { automation: Automation; lastStatus: Status | null }
export type Page<T> = { page: number; size: number; total: number; items: T[] }
export type EventRow = {
  id: string; source: string; type: string; externalId: string; timestamp: string; receivedAt: string; processedAt: string;
  payload: unknown; executions: Pick<Run, 'id' | 'automationName' | 'status'>[];
}
export type Receipt = { id: string; duplicate: boolean; executionIds: string[] }
export type Overview = {
  completed: number; failed: number; successRate: number | null; running: number; queued: number;
  recent: { id: string; automationName: string; finishedAt: string; summary: string | null }[];
  upcoming: { id: string; name: string; nextRunAt: string }[];
  chart: { date: string; completed: number; failed: number; total: number }[];
}
export type System = {
  backend: boolean; hermes: { connected: boolean; restricted: boolean; detail: string };
  ollama: { connected: boolean; version?: string; models: { name: string; contextLength: number | null; vramBytes: number | null }[] };
  worker: string; uptimeSeconds: number;
  gpu: { name: string; utilization: number | null; usedMiB: number | null; totalMiB: number | null; vramUtilization: number | null } | null;
  memory: { utilization: number; usedBytes: number; totalBytes: number } | null;
}

export class ApiError extends Error {
  constructor(message: string, public status: number) { super(message) }
}

export async function api<T>(path: string, method = 'GET', data?: unknown, signal?: AbortSignal): Promise<T> {
  const response = await fetch('/api' + path, {
    method, signal, headers: method === 'GET' ? {} : { 'Content-Type': 'application/json', 'X-Orion-Request': '1' },
    body: data === undefined ? undefined : JSON.stringify(data),
  })
  if (!response.ok) {
    if (response.status === 401 && path !== '/session') window.dispatchEvent(new Event('orion-signout'))
    const problem = await response.json().catch(() => ({}))
    throw new ApiError(problem.detail || ({401: 'The access key was rejected.', 409: 'The execution is no longer active.',
      429: 'Too many requests. Try again shortly.'} as Record<number, string>)[response.status] || `Request failed (HTTP ${response.status}).`,
    response.status)
  }
  return response.status === 204 || !response.headers.get('content-type')?.includes('json')
    ? undefined as T : response.json()
}

export function useData<T>(path: string | null, version: number, interval = 0) {
  const [state, setState] = useState<{path: string; data?: T; error?: string}>()
  useEffect(() => {
    if (!path) return
    let controller: AbortController
    const load = () => {
      controller?.abort()
      controller = new AbortController()
      const { signal } = controller
      api<T>(path, 'GET', undefined, signal).then(data => setState({ path, data })).catch((error: Error) => {
        if (!signal.aborted) setState(previous => ({path, data: previous?.path === path ? previous.data : undefined,
          error: error.message === 'Failed to fetch' ? 'The backend is unreachable.' : error.message}))
      })
    }
    load()
    const timer = interval ? window.setInterval(load, interval) : undefined
    return () => { controller?.abort(); window.clearInterval(timer) }
  }, [path, version, interval])
  return state?.path === path ? state : undefined
}

const displayTime = new Intl.DateTimeFormat('en-AU', {
  timeZone: 'Australia/Sydney', day: 'numeric', month: 'short', hour: 'numeric', minute: '2-digit',
})
export const date = (value: string | null | undefined) => value ? displayTime.format(new Date(value)) : '—'
export const duration = (ms: number | null) => ms === null ? '—' : ms >= 60_000
  ? `${Math.floor(ms / 60_000)}m ${Math.floor(ms / 1_000) % 60}s` : ms >= 1_000 ? `${(ms / 1_000).toFixed(1)}s` : `${ms}ms`
export const gib = (value: number) => `${(value / 1024 ** 3).toFixed(1)} GB`
export const statuses: Status[] = ['Queued', 'Running', 'Completed', 'Failed', 'Cancelled', 'Interrupted']
export const triggers: Trigger[] = ['Manual', 'Scheduled', 'Event']
