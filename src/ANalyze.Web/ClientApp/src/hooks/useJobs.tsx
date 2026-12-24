import { createContext, useContext, useEffect, useRef, useState, type ReactNode } from 'react'
import { HubConnectionBuilder, LogLevel, type HubConnection } from '@microsoft/signalr'
import { useQueryClient } from '@tanstack/react-query'
import type { JobProgress, LogLine } from '../api/types'

type LogListener = (lines: LogLine[]) => void

const JobsContext = createContext<Record<string, JobProgress>>({})
const LogContext = createContext<(fn: LogListener) => () => void>(() => () => {})

/** While a scan walks, data shown on screen is refreshed this often (the walk stores its results as it goes). */
const LIVE_REFRESH_MS = 10_000

/** Jobs that end together (a scan and the integration syncs after it) cause one refresh, not one each. */
const REFRESH_DELAY_MS = 400

/** Nothing a job does changes these. */
const SETTINGS = new Set(['me', 'config', 'settings', 'release-notes', 'host-paths', 'templates', 'rule-test', 'logs'])
/** Read from the files or folders themselves: refreshed when a job is done, never while one works on the same disks. */
const FROM_DISK = new Set(['disk', 'hex', 'meta', 'archive', 'content', 'content-hex', 'content-text'])
/** What a walk changes while it runs: folders and their sizes. Searches, duplicates and the rest wait until it is done. */
const WALKED = new Set(['entry', 'children', 'tree', 'roots', 'summary', 'overview'])

export type Refresh = 'done' | 'step' | 'walk'

/** Whether a query is refetched when a job ends ('done'), moves to its next phase ('step'), or every few seconds of a walk ('walk'). */
export function refreshes(key: unknown, on: Refresh) {
  if (typeof key !== 'string') return on === 'done'
  if (on === 'walk') return WALKED.has(key)
  return !SETTINGS.has(key) && (on === 'done' || !FROM_DISK.has(key))
}

/** One SignalR connection for the whole app; jobs that finish or move to their next step refresh cached data. */
export function JobsProvider({ children }: { children: ReactNode }) {
  const [jobs, setJobs] = useState<Record<string, JobProgress>>({})
  const qc = useQueryClient()
  const conn = useRef<HubConnection | null>(null)
  const listeners = useRef(new Set<LogListener>())
  const latest = useRef<Record<string, JobProgress>>({})

  useEffect(() => {
    const c = new HubConnectionBuilder().withUrl('/hubs/jobs').withAutomaticReconnect([0, 2000, 5000, 10000, 30000]).configureLogging(LogLevel.Warning).build()
    conn.current = c
    let timer: ReturnType<typeof setTimeout> | undefined
    let pending: Refresh | undefined
    const refresh = (on: Refresh) => {
      pending = pending === 'done' ? 'done' : on
      timer ??= setTimeout(() => {
        const now = pending!
        timer = pending = undefined
        // A request still running is kept, not restarted.
        qc.invalidateQueries({ predicate: (q) => refreshes(q.queryKey[0], now) }, { cancelRefetch: false })
      }, REFRESH_DELAY_MS)
    }
    const apply = (p: JobProgress) => {
      const before = latest.current[p.kind]
      latest.current = { ...latest.current, [p.kind]: p }
      setJobs(latest.current)
      if (!before) return
      // Anything may have changed: sizes, categories, plans, annotations.
      if (before.state !== p.state && (p.state === 'completed' || p.state === 'failed' || p.state === 'cancelled')) refresh('done')
      else if (p.state === 'running' && before.phase !== p.phase) refresh('step')
    }
    c.on('progress', apply)
    c.on('logs', (lines: LogLine[]) => listeners.current.forEach((fn) => fn(lines)))
    // The server recomputed a cached summary in the background ("overview:…", "insights:…", "summary.reclaimable"): fetch it again.
    c.on('refreshed', (key: string) => {
      const name = key.split(/[:.]/)[0]
      qc.invalidateQueries({ queryKey: [name] }, { cancelRefetch: false })
    })
    const load = () =>
      c.invoke<JobProgress[]>('GetStatus').then((all) => {
          latest.current = Object.fromEntries(all.map((j) => [j.kind, j]))
          setJobs(latest.current)
        }).catch(() => {})
    c.onreconnected(load)
    c.start().then(load).catch(() => {})
    return () => {
      clearTimeout(timer)
      c.stop()
    }
  }, [qc])

  const scanRunning = isActive(jobs.scan)
  useEffect(() => {
    if (!scanRunning) return
    // Folders and sizes appear in the index during the walk: keep what is on screen current (only queries in use refetch).
    // A request that has not answered yet (slow disk) is left running instead of being cancelled and sent again.
    const t = setInterval(() => {
      if (!document.hidden) qc.invalidateQueries({ predicate: (q) => refreshes(q.queryKey[0], 'walk') }, { cancelRefetch: false })
    }, LIVE_REFRESH_MS)
    return () => clearInterval(t)
  }, [scanRunning, qc])

  const subscribe = (fn: LogListener) => {
    listeners.current.add(fn)
    return () => {
      listeners.current.delete(fn)
    }
  }

  return (
    <JobsContext.Provider value={jobs}>
      <LogContext.Provider value={subscribe}>{children}</LogContext.Provider>
    </JobsContext.Provider>
  )
}

export function useJobs() {
  return useContext(JobsContext)
}

export function useJob(kind: string): JobProgress | undefined {
  return useContext(JobsContext)[kind]
}

/** Calls <paramref name="fn"/> with each batch of new activity log lines. */
export function useLogStream(fn: LogListener) {
  const subscribe = useContext(LogContext)
  const latest = useRef(fn)
  latest.current = fn
  useEffect(() => subscribe((lines) => latest.current(lines)), [subscribe])
}

export const isActive = (j?: JobProgress) => j?.state === 'running' || j?.state === 'queued'
