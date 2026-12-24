import { useEffect, useMemo, useState, type ReactNode } from 'react'
import { Link, useNavigate } from 'react-router'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import clsx from 'clsx'
import { api } from '../../api/client'
import { BarList } from '../../components/bars'
import { EntryDrawer } from '../../components/EntryDrawer'
import { PathText } from '../../components/PathText'
import { PlanDialog, usePlanAdded, usePlanChoice } from '../../components/PlanDialog'
import { ConfirmButton, Empty, ErrorBox, FilterInput, Loading, Modal, PageTitle, Section, ShareBar, Stat, Tabs } from '../../components/ui'
import { useLocate } from '../../hooks/useLocate'
import { leaveOverlay, useEntryPreview, useUrlEnum, useUrlNumber, useUrlOverlay, useUrlParam, useUrlParams } from '../../hooks/useUrlState'
import { ago, bytes, count, pct } from '../../lib/format'
import { hashCheckText, type HashCheck } from '../../lib/hashCheck'
import { ComparePanel } from './ComparePanel'

type FileState = 'synced' | 'corrupt' | 'missing' | 'unsynced'

const FILE_STATES: { id: FileState; label: string; color: string; hint: string }[] = [
  { id: 'synced', label: 'Synchronized', color: 'var(--accent)', hint: 'The backup has a file at the same path.' },
  { id: 'corrupt', label: 'Corrupted', color: 'var(--danger)', hint: 'In a synchronized folder, but the copy on the backup has another size or content hash.' },
  { id: 'missing', label: 'Missing', color: 'var(--amber)', hint: 'In a synchronized folder, but not on the backup.' },
  { id: 'unsynced', label: 'Not synchronized', color: 'var(--text-muted)', hint: 'Not on the backup, in a folder that is not synchronized.' },
]

interface Target {
  parentPath: string
  localPath: string
  rootId?: number
  relPath?: string
  entryId?: number
  rootName?: string
}

interface Summary {
  snapshot?: {
    syncedAt: string
    parentName: string
    url: string
    info: { version?: string; hashAllFiles: boolean; roots: { path: string; files: number }[] }
    detected: { from: string; to: string }[]
    unmapped: number
    hashesCompared: boolean
  }
  targets?: Target[]
  files: { state: FileState; files: number; size: number }[]
  verified: number
  folders: { total: number; synced: number }
  threshold: number
  local: { hashAllFiles: boolean }
  /** Folder pairs (backup → here) that are never matched. */
  notBackups: { from: string; to: string }[]
}

/** "These folders are not backups of each other": stored with the integration's settings, then compared again. */
function useNotBackup() {
  const qc = useQueryClient()
  return useMutation({
    mutationFn: (pair: { parentPath: string; localPath: string }) => api<{ syncing: boolean }>('/integrations/parent/not-backup', { method: 'POST', json: pair }),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['parent'] })
      qc.invalidateQueries({ queryKey: ['integrations'] })
    },
  })
}

function NotBackupButton({ parentPath, localPath, label = 'Not a backup of this' }: { parentPath: string; localPath: string; label?: string }) {
  const m = useNotBackup()
  if (m.isSuccess) return <span className="text-xs muted">Never matched again{m.data.syncing ? ' — comparing again…' : ' — compare again to apply'}</span>
  return (
    <>
      <ConfirmButton
        className="btn-ghost px-2 py-0.5 text-xs"
        confirmLabel="Never match these folders?"
        disabled={m.isPending}
        onConfirm={() => m.mutate({ parentPath, localPath })}
      >
        {label}
      </ConfirmButton>
      {m.error && <ErrorBox error={m.error} />}
    </>
  )
}

interface FolderRow {
  entryId: number
  name: string
  path: string
  state: 'synced' | 'unsynced'
  children: number
  synced: number
  size: number
}

interface FolderView {
  path: string
  self?: Omit<FolderRow, 'name' | 'path'>
  folders: FolderRow[]
  files: { state: FileState; files: number; size: number }[]
  /** This folder's full path here and where the comparison looks for it on the backup. */
  localPath?: string
  parentPath?: string
}

interface FileRow {
  id: number
  state: FileState
  entryId: number
  relPath: string
  parentPath?: string
  size: number
  parentSize?: number
  verified: boolean
  hashCheck: HashCheck
}

type Tab = 'folders' | 'extras' | FileState

const TABS: Tab[] = ['folders', 'extras', ...FILE_STATES.map((x) => x.id)]

const inTarget = (t: Target, f: { rootId: number; path: string }) =>
  t.rootId === f.rootId && (!t.relPath || f.path === t.relPath || f.path.startsWith(t.relPath + '/'))

/**
 * Backup page of the "ANalyze parent" integration: what of this instance is synchronized to the backup server (the parent).
 * Tab, folder (`?target=&path=`), filters and the file panel are in the URL, so Back steps through them.
 */
export default function BackupPage() {
  const [, setParams] = useUrlParams()
  const [tab, setTab] = useUrlEnum<Tab>('tab', TABS, 'folders')
  const q = useQuery({ queryKey: ['parent', 'summary'], queryFn: () => api<Summary>('/integrations/parent/summary') })
  // Opened from a label in the browser: the folder view at that folder (or the file's folder); `?entry=` becomes `?target=&path=`.
  const located = useLocate<{ rootId: number; path: string }>('parent')
  const focus = located.target
  const shownTargets = useMemo(() => q.data?.targets?.filter((t) => t.entryId), [q.data])
  useEffect(() => {
    if (!focus || !shownTargets) return
    const i = shownTargets.findIndex((t) => inTarget(t, focus))
    setParams({ entry: null, tab: null, target: i > 0 ? i : null, path: i >= 0 ? focus.path : null }, { replace: true })
  }, [focus, shownTargets, setParams])
  const sync = useMutation({ mutationFn: () => api('/integrations/parent/sync', { method: 'POST' }) })
  if (q.isLoading) return <Loading />
  if (q.error) return <ErrorBox error={q.error} />
  const s = q.data!
  const snap = s.snapshot
  if (!snap)
    return (
      <>
        <PageTitle>Backup</PageTitle>
        <Empty>
          Not compared yet. Enter the backup server's URL and token on the <Link to="/integrations" className="link">Integrations</Link> page and sync.
        </Empty>
      </>
    )

  const by = (st: FileState) => s.files.find((x) => x.state === st) ?? { state: st, files: 0, size: 0 }
  const allFiles = s.files.reduce((a, x) => a + x.files, 0)
  const allSize = s.files.reduce((a, x) => a + x.size, 0)
  const onBackup = by('synced').files + by('corrupt').files
  const onBackupSize = by('synced').size + by('corrupt').size
  const threshold = Math.round(s.threshold * 100)

  return (
    <>
      <PageTitle
        subtitle={
          <>
            Backup server <span className="font-mono">{snap.url}</span> · ANalyze {snap.info.version ?? '?'} · compared {ago(snap.syncedAt)}
          </>
        }
        actions={
          <button className="btn-primary" onClick={() => sync.mutate()} disabled={sync.isPending}>
            {sync.isSuccess ? 'Comparing…' : 'Compare now'}
          </button>
        }
      >
        Backup on {snap.parentName}
      </PageTitle>
      {sync.error && <ErrorBox error={sync.error} />}

      <div className="mb-4 space-y-2">
        {(!snap.info.hashAllFiles || !s.local.hashAllFiles || !snap.hashesCompared) && (
          <Notice>
            Corrupted files are found by size only until both instances hash every file (Settings → Integrity &amp; backups → "Hash every file"
            {!snap.info.hashAllFiles ? ' — off on the backup server' : ''}
            {!s.local.hashAllFiles ? ' — off here' : ''}).
          </Notice>
        )}
        {snap.detected.length > 0 && (
          <Notice muted>
            Paths were detected from sample files:{' '}
            {snap.detected.map((m) => (
              <span key={m.from + m.to} className="mr-2 inline-flex flex-wrap items-center gap-1">
                <span className="font-mono">
                  {m.from} → {m.to}
                </span>
                <NotBackupButton parentPath={m.from} localPath={m.to} label="Wrong match" />
              </span>
            ))}
            . Save them as path mappings on the <Link to="/integrations" className="link">Integrations</Link> page to make them permanent.
          </Notice>
        )}
        {s.notBackups?.length > 0 && (
          <Notice muted>
            Never matched (not backups of each other): {s.notBackups.map((m) => `${m.from} ↮ ${m.to}`).join(', ')}. Edit the list on the{' '}
            <Link to="/integrations" className="link">Integrations</Link> page.
          </Notice>
        )}
        {s.targets?.some((t) => !t.entryId) && (
          <Notice>
            Some of the backup's folders match no folder here: {s.targets.filter((t) => !t.entryId).map((t) => t.parentPath).join(', ')}. Add a path mapping.
          </Notice>
        )}
      </div>

      <div className="mb-4 grid grid-cols-2 gap-3 lg:grid-cols-4">
        <Stat label="Files on the backup" value={pct(onBackupSize, allSize)} hint={`${bytes(onBackupSize)} of ${bytes(allSize)} · ${count(onBackup)} of ${count(allFiles)} files`} tone="accent" />
        <Stat label="Synchronized folders" value={`${count(s.folders.synced)} / ${count(s.folders.total)}`} hint={`≥ ${threshold}% of their direct content on the backup, or identical`} />
        <Stat label="Corrupted" value={count(by('corrupt').files)} hint={`${bytes(by('corrupt').size)} · other size or hash on the backup`} tone={by('corrupt').files ? 'amber' : undefined} />
        <Stat label="Missing" value={count(by('missing').files)} hint={`${bytes(by('missing').size)} · in synchronized folders`} tone={by('missing').files ? 'amber' : undefined} />
      </div>

      <div className="mb-4 grid gap-4 lg:grid-cols-2">
        <Section title="Files by state">
          <BarList
            total={allSize}
            items={FILE_STATES.filter((x) => by(x.id).files > 0).map((x) => ({
              key: x.id,
              color: x.color,
              hint: x.hint,
              label: (
                <>
                  {x.label} <span className="text-xs muted">· {count(by(x.id).files)} files</span>
                </>
              ),
              value: by(x.id).size,
              onClick: () => setTab(x.id),
            }))}
          />
          {s.verified > 0 && <p className="mt-2 text-xs muted">{count(s.verified)} synchronized files have the same content hash on both sides.</p>}
        </Section>
        <Section title="Backed-up folders">
          <ul className="space-y-2 text-sm">
            {s.targets?.map((t) => (
              <li key={t.parentPath}>
                <div className="font-mono text-xs">
                  {t.localPath} <span className="muted">→</span> {snap.parentName}:{t.parentPath}
                </div>
                <PathText path={t.localPath} label="ANalyze checks" className="muted" />
                {t.entryId ? (
                  <span className="flex flex-wrap items-center gap-2">
                    <Link to={`/browse/${t.entryId}`} className="link text-xs">
                      Open in Browse
                    </Link>
                    <NotBackupButton parentPath={t.parentPath} localPath={t.localPath} />
                  </span>
                ) : (
                  <span className="text-xs text-amber">Not found here — add a path mapping.</span>
                )}
              </li>
            ))}
          </ul>
        </Section>
      </div>

      <Tabs<Tab>
        value={tab}
        onChange={(t) => setTab(t, { also: { q: null, explain: null } })}
        tabs={[
          { id: 'folders', label: 'Folders' },
          ...FILE_STATES.filter((x) => by(x.id).files > 0).map((x) => ({ id: x.id as Tab, label: `${x.label} (${count(by(x.id).files)})` })),
          { id: 'extras' as Tab, label: 'Only on the backup' },
        ]}
      />
      {tab === 'folders' ? (
        <Folders targets={shownTargets ?? []} threshold={threshold} />
      ) : tab === 'extras' ? (
        <Extras />
      ) : (
        <Files key={tab} state={tab} />
      )}
    </>
  )
}

function Notice({ children, muted }: { children: ReactNode; muted?: boolean }) {
  return <p className={clsx('rounded-md px-3 py-2 text-sm', muted ? 'bg-surface-2 muted' : 'bg-amber-faint text-amber')}>{children}</p>
}

function FolderPill({ state, children, synced }: { state: string; children: number; synced: number }) {
  const share = children ? ` · ${pct(synced, children)}` : ''
  return state === 'synced' ? <span className="chip">Synchronized{share}</span> : <span className="pill-amber">Not synchronized{share}</span>
}

function Folders({ targets, threshold }: { targets: Target[]; threshold: number }) {
  const [params, setParams] = useUrlParams()
  const [targetParam] = useUrlNumber('target')
  const target = targetParam < targets.length ? targetParam : 0
  const path = params.get('path')
  const setPath = (p: string) => setParams({ path: p, explain: null })
  const [preview, open] = useFilePreview()
  const t = targets[target]
  const current = path ?? t?.relPath ?? ''
  const q = useQuery({
    queryKey: ['parent', 'folders', t?.rootId, current],
    queryFn: () => api<FolderView>('/integrations/parent/folders', { query: { rootId: t!.rootId, path: current } }),
    enabled: !!t,
  })
  if (!t) return <Empty>No backed-up folder was found here.</Empty>
  const base = t.relPath ?? ''
  const crumbs = current.length > base.length ? current.slice(base.length).split('/').filter(Boolean) : []
  const max = Math.max(1, ...(q.data?.folders.map((f) => f.size) ?? []))
  const self = q.data?.self
  return (
    <>
      <div className="mb-3 flex flex-wrap items-center gap-1 text-sm">
        {targets.length > 1 && (
          <select
            className="input mr-2 w-auto"
            value={target}
            onChange={(e) => setParams({ target: Number(e.target.value) || null, path: null, explain: null })}
            aria-label="Backed-up folder"
          >
            {targets.map((x, i) => (
              <option key={x.parentPath} value={i}>
                {x.localPath}
              </option>
            ))}
          </select>
        )}
        <button className="link" onClick={() => setPath(base)}>
          {t.rootName}/{base}
        </button>
        {crumbs.map((c, i) => (
          <span key={i} className="flex items-center gap-1">
            <span className="muted">/</span>
            <button className="link" onClick={() => setPath([base, ...crumbs.slice(0, i + 1)].filter(Boolean).join('/'))}>
              {c}
            </button>
          </span>
        ))}
        {self && (
          <span className="ml-2">
            <FolderPill state={self.state} children={self.children} synced={self.synced} />
          </span>
        )}
        <span className="flex-1" />
        {self && (
          <Link className="btn-ghost px-2 py-1 text-xs" to={`/browse/${self.entryId}`}>
            Open in Browse
          </Link>
        )}
      </div>
      {self && (
        <p className="mb-3 flex flex-wrap items-center gap-x-2 text-xs muted">
          <span>
            {count(self.synced)} of {count(self.children)} direct items are on the backup — a folder is synchronized at {threshold}% or when it is identical (same entries, every file the same size and, where both sides calculated it, the same content hash).
            {q.data?.parentPath && (
              <>
                {' '}
                Compared with <span className="font-mono">{q.data.parentPath}</span> on the backup.
              </>
            )}
          </span>
          {q.data?.parentPath && q.data.localPath && (
            <NotBackupButton key={q.data.localPath} parentPath={q.data.parentPath} localPath={q.data.localPath} label="Not a backup of this folder" />
          )}
        </p>
      )}
      {q.isLoading ? (
        <Loading />
      ) : q.error ? (
        <ErrorBox error={q.error} />
      ) : !q.data?.folders.length && !q.data?.files.length ? (
        <Empty>Nothing here.</Empty>
      ) : (
        <>
          {q.data.folders.length > 0 && (
            <div className="card mb-4 divide-y divide-line/60">
              {q.data.folders.map((f) => (
                <button key={f.path} className="flex w-full items-center gap-3 px-3 py-2 text-left hover:bg-accent-faint" onClick={() => setPath(f.path)}>
                  <span className="w-5 shrink-0 text-center">📁</span>
                  <span className="min-w-0 flex-1">
                    <span className="flex flex-wrap items-baseline gap-2">
                      <span className="truncate text-sm font-medium">{f.name}</span>
                      <FolderPill state={f.state} children={f.children} synced={f.synced} />
                    </span>
                    <ShareBar value={f.size} max={max} className="mt-1 max-w-md" />
                  </span>
                  <span className="text-xs muted">{count(f.children)} items</span>
                  <span className="w-20 text-right text-sm font-semibold tabular">{bytes(f.size)}</span>
                </button>
              ))}
            </div>
          )}
          {q.data.files.length > 0 && (
            <Section title="Files directly in this folder">
              <p className="mb-2 text-xs muted">
                {FILE_STATES.filter((x) => q.data!.files.some((f) => f.state === x.id))
                  .map((x) => `${count(q.data!.files.find((f) => f.state === x.id)!.files)} ${x.label.toLowerCase()}`)
                  .join(' · ')}
              </p>
              <FileList rootId={t.rootId!} path={current} direct onOpen={open} />
            </Section>
          )}
        </>
      )}
      {preview}
    </>
  )
}

/** The file panel (in the URL) with the list it was opened from (in memory, for previous/next). */
function useFilePreview() {
  const preview = useEntryPreview()
  const [list, setList] = useState<number[]>()
  const open: OpenFile = (id, ids) => {
    setList(ids)
    preview.open(id)
  }
  return [<EntryDrawer preview={preview} list={list} />, open] as const
}

function detail(f: FileRow) {
  switch (f.state) {
    case 'corrupt':
      return f.parentSize !== undefined && f.parentSize !== f.size ? `backup has ${bytes(f.parentSize)}, here ${bytes(f.size)}` : 'same size, another content hash on the backup'
    case 'missing':
      return `not on the backup${f.parentPath ? ` (${f.parentPath})` : ''}`
    case 'unsynced':
      return 'not on the backup; its folder is not synchronized'
    default:
      return f.parentSize !== undefined && f.parentSize !== f.size ? `on the backup with another size (${bytes(f.parentSize)})` : `on the backup: ${hashCheckText(f.hashCheck)}`
  }
}

const STATE_TONE: Record<FileState, string> = { synced: 'chip', corrupt: 'rounded bg-danger/10 px-1.5 text-xs text-danger', missing: 'pill-amber', unsynced: 'pill-muted' }

/** Opens a file in the drawer, with the list it was opened from (for previous/next). */
type OpenFile = (id: number, list: number[]) => void

function FileList({ state, rootId, path, direct, q, onOpen }: { state?: FileState; rootId?: number; path?: string; direct?: boolean; q?: string; onOpen: OpenFile }) {
  const [pages, setPages] = useState(1)
  const [ticked, setTicked] = useState<ReadonlySet<number>>(new Set())
  const [planning, setPlanning] = useState(false)
  const send = useSend()
  // The open "What happened?" comparison, in the URL so Back closes it.
  const [explainParam, setExplainParam] = useUrlNumber('explain', -1)
  const explain = explainParam < 0 ? null : explainParam
  const setExplain = (id: number | null) => setExplainParam(id ?? -1)
  const parentName = useQuery({ queryKey: ['parent', 'summary'], queryFn: () => api<Summary>('/integrations/parent/summary') }).data?.snapshot?.parentName ?? 'the backup'
  const r = useQuery({
    queryKey: ['parent', 'files', state, rootId, path, direct, q, pages],
    queryFn: () => api<{ total: number; totalSize: number; items: FileRow[] }>('/integrations/parent/files', { query: { state, rootId, path, direct, q, limit: 200 * pages } }),
    placeholderData: keepPreviousData,
  })
  if (r.isLoading) return <Loading />
  if (r.error) return <ErrorBox error={r.error} />
  if (!r.data?.items.length) return <Empty>No files.</Empty>
  const chosen = r.data.items.filter((f) => ticked.has(f.entryId))
  const lacking = chosen.filter((f) => f.parentSize === undefined || f.parentSize === null)
  const restorable = chosen.filter((f) => f.state === 'corrupt').length > 0
  return (
    <>
      <div className="flex min-h-9 flex-wrap items-center gap-2 py-1 text-xs">
        <label className="flex items-center gap-2 muted">
          <input
            type="checkbox"
            className="accent-accent"
            checked={chosen.length === r.data.items.length}
            onChange={(e) => setTicked(new Set(e.target.checked ? r.data!.items.map((f) => f.entryId) : []))}
          />
          {chosen.length ? `${count(chosen.length)} selected · ${bytes(chosen.reduce((n, f) => n + f.size, 0))}` : 'Select all shown'}
        </label>
        <span className="flex-1" />
        {lacking.length > 0 && (
          <button className="btn-secondary px-2.5 py-1 text-xs" disabled={send.isPending} onClick={() => send.mutate({ entryIds: lacking.map((f) => f.entryId) })} title={`Copy these files to ${parentName}`}>
            Send {count(lacking.length)} to the backup
          </button>
        )}
        {chosen.length > 0 && (
          <button className="btn-secondary px-2.5 py-1 text-xs" onClick={() => setPlanning(true)}>
            Plan an action…
          </button>
        )}
      </div>
      {send.isSuccess && <p className="pb-1 text-xs muted">Sending {count(send.data.queued)} files — progress is shown in the sidebar.</p>}
      {send.error && <ErrorBox error={send.error} />}
      {planning && (
        <PlanDialog
          open
          onClose={() => setPlanning(false)}
          entryIds={chosen.map((f) => f.entryId)}
          count={chosen.length}
          size={chosen.reduce((n, f) => n + f.size, 0)}
          defaultOp={restorable ? 'restore' : 'trash'}
        />
      )}
      <div className="divide-y divide-line/60">
        {r.data.items.map((f) => (
          <div key={f.id}>
            <div className="flex items-center gap-2">
              <input type="checkbox" className="accent-accent" checked={ticked.has(f.entryId)} onChange={(e) => setTicked(toggled(ticked, f.entryId, e.target.checked))} aria-label={`Select ${f.relPath}`} />
              <button className="flex min-w-0 flex-1 items-center gap-3 px-1 py-1.5 text-left text-sm hover:bg-accent-faint" onClick={() => onOpen(f.entryId, r.data!.items.map((x) => x.entryId))}>
                <span className="min-w-0 flex-1">
                  <span className="block truncate" title={f.parentPath}>
                    {f.relPath}
                  </span>
                  <span className={clsx('block truncate text-xs', f.state === 'corrupt' ? 'text-danger' : 'muted')}>{detail(f)}</span>
                </span>
                {!state && <span className={STATE_TONE[f.state]}>{FILE_STATES.find((x) => x.id === f.state)?.label}</span>}
                <span className="w-20 text-right tabular">{bytes(f.size)}</span>
              </button>
              {f.state === 'corrupt' && (
                <button
                  className={clsx('btn-ghost shrink-0 px-2 py-1 text-xs', explain === f.entryId && 'bg-accent-faint')}
                  onClick={() => setExplain(explain === f.entryId ? null : f.entryId)}
                  title="Read both copies and explain how they differ"
                >
                  What happened?
                </button>
              )}
            </div>
            {explain === f.entryId && (
              <div className="mx-1 mb-2 rounded-md bg-surface-2 p-3">
                <ComparePanel entryId={f.entryId} parentName={parentName} />
              </div>
            )}
          </div>
        ))}
      </div>
      {r.data.total > r.data.items.length && (
        <button className="btn-ghost mt-2" onClick={() => setPages(pages + 1)}>
          Show more ({count(r.data.total - r.data.items.length)} left)
        </button>
      )}
    </>
  )
}

interface ExtraRow {
  id: number
  rootId: number
  relPath: string
  parentPath?: string
  size: number
}

/** Files only the backup has — deleted or renamed here since — which a plan can bring back. */
function Extras() {
  const [q, setQ] = useUrlParam('q')
  const [pages, setPages] = useState(1)
  const [ticked, setTicked] = useState<ReadonlySet<number>>(new Set())
  const [target, setTarget] = useState(false)
  const r = useQuery({
    queryKey: ['parent', 'extras', q, pages],
    queryFn: () => api<{ total: number; totalSize: number; items: ExtraRow[] }>('/integrations/parent/extras', { query: { q, limit: 200 * pages } }),
    placeholderData: keepPreviousData,
  })
  const items = r.data?.items ?? []
  const chosen = items.filter((f) => ticked.has(f.id))
  return (
    <>
      <p className="mb-3 text-sm muted">On the backup, in a backed-up folder, but not here: deleted, moved or renamed here since it was backed up. Listed at the last comparison.</p>
      <div className="mb-3 flex flex-wrap items-center gap-2">
        <FilterInput className="input max-w-xs" placeholder="Path…" value={q} onChange={(v) => setQ(v, { replace: true })} />
        {r.data && (
          <span className="text-sm muted">
            {count(r.data.total)} files · {bytes(r.data.totalSize)}
          </span>
        )}
        <span className="flex-1" />
        <button className="btn-primary" disabled={!chosen.length} onClick={() => setTarget(true)}>
          Restore {chosen.length ? count(chosen.length) : 'selected'} here…
        </button>
      </div>
      {r.isLoading ? (
        <Loading />
      ) : r.error ? (
        <ErrorBox error={r.error} />
      ) : !items.length ? (
        <Empty>The backup has nothing that is missing here.</Empty>
      ) : (
        <div className="card px-3 py-1">
          <label className="flex items-center gap-2 py-1.5 text-xs muted">
            <input type="checkbox" className="accent-accent" checked={chosen.length === items.length} onChange={(e) => setTicked(new Set(e.target.checked ? items.map((f) => f.id) : []))} />
            Select all {count(items.length)} shown
          </label>
          <div className="divide-y divide-line/60">
            {items.map((f) => (
              <label key={f.id} className="flex cursor-pointer items-center gap-3 px-1 py-1.5 text-sm hover:bg-accent-faint">
                <input type="checkbox" className="accent-accent" checked={ticked.has(f.id)} onChange={(e) => setTicked(toggled(ticked, f.id, e.target.checked))} />
                <span className="min-w-0 flex-1 truncate" title={f.parentPath}>
                  {f.relPath}
                </span>
                <span className="w-20 text-right tabular">{bytes(f.size)}</span>
              </label>
            ))}
          </div>
          {r.data!.total > items.length && (
            <button className="btn-ghost mt-2" onClick={() => setPages(pages + 1)}>
              Show more ({count(r.data!.total - items.length)} left)
            </button>
          )}
        </div>
      )}
      {target && <RestoreExtras files={chosen} onClose={() => setTarget(false)} />}
    </>
  )
}

const toggled = (set: ReadonlySet<number>, id: number, on: boolean) => {
  const next = new Set(set)
  if (on) next.add(id)
  else next.delete(id)
  return next
}

function RestoreExtras({ files, onClose }: { files: ExtraRow[]; onClose: () => void }) {
  const navigate = useNavigate()
  const added = usePlanAdded()
  const { existing, field } = usePlanChoice()
  const create = useMutation({
    mutationFn: () => api<{ id: number }>('/plans/restore-missing', { method: 'POST', json: { ids: files.map((f) => f.id), planId: existing?.id } }),
    onSuccess: (p) => {
      added(p)
      leaveOverlay(navigate, `/actions/${p.id}`)
    },
  })
  return (
    <Modal open onClose={onClose} title={`Restore ${count(files.length)} file${files.length === 1 ? '' : 's'} from the backup`}>
      <div className="space-y-4">
        <p className="text-sm muted">
          Each file ({bytes(files.reduce((n, f) => n + f.size, 0))} together) is created where it was here, checked against the backup’s size and content hash. Nothing that exists is
          overwritten; undo removes the files again.
        </p>
        {field}
        {create.error && <ErrorBox error={create.error} />}
        <div className="flex justify-end gap-2">
          <button className="btn-secondary" onClick={onClose}>
            Cancel
          </button>
          <button className="btn-primary" disabled={create.isPending} onClick={() => create.mutate()}>
            {existing ? `Add to “${existing.name}”` : 'Create plan for review'}
          </button>
        </div>
      </div>
    </Modal>
  )
}

/** Sends files the backup lacks to it, as a job. */
function useSend() {
  return useMutation({ mutationFn: (body: { entryIds?: number[]; allMissing?: boolean }) => api<{ queued: number }>('/integrations/parent/send', { method: 'POST', json: body }) })
}

function Files({ state }: { state: FileState }) {
  const [q, setQParam] = useUrlParam('q')
  const setQ = (v: string) => setQParam(v, { replace: true })
  const [preview, open] = useFilePreview()
  // Every damaged file (corrupt here, or flagged by the integrity check): replaced with the backup's copy, or any other action.
  const plan = useUrlOverlay('plan')
  const sendAll = useSend()
  const totals = useQuery({
    queryKey: ['parent', 'files', state, q, 'totals'],
    queryFn: () => api<{ total: number; totalSize: number }>('/integrations/parent/files', { query: { state, q, limit: 1 } }),
    placeholderData: keepPreviousData,
  })
  return (
    <>
      <p className="mb-3 text-sm muted">{FILE_STATES.find((x) => x.id === state)?.hint}</p>
      <div className="mb-3 flex flex-wrap items-center gap-2">
        <FilterInput className="input max-w-xs" placeholder="Path…" value={q} onChange={setQ} />
        {totals.data && (
          <span className="text-sm muted">
            {count(totals.data.total)} files · {bytes(totals.data.totalSize)}
          </span>
        )}
        {state === 'missing' && (
          <button className="btn-primary ml-auto" disabled={!totals.data?.total || sendAll.isPending || sendAll.isSuccess} onClick={() => sendAll.mutate({ allMissing: true })} title="Copy every missing file to the backup; it must allow that in its settings">
            {sendAll.isSuccess ? 'Sending…' : 'Send all missing to the backup'}
          </button>
        )}
        {state === 'corrupt' && (
          <span className="ml-auto flex flex-wrap gap-2">
            <button className="btn-secondary" disabled={!totals.data?.total} onClick={() => plan.open('other')} title="Trash, move or delete every damaged file">
              Another action for all…
            </button>
            <button
              className="btn-primary"
              disabled={!totals.data?.total}
              onClick={() => plan.open('restore')}
              title="Plans to review: each damaged file is replaced with the backup's copy (checked against its size and hash); the local file is kept aside or trashed"
            >
              🛟 Replace all with the backup's copy…
            </button>
          </span>
        )}
      </div>
      {sendAll.error && <ErrorBox error={sendAll.error} />}
      <p className="mb-3 text-xs muted">Open a file to compare it with the backup and plan an action for it alone; the panel stays open, so ← / → go on with the next file.</p>
      <div className="card px-3 py-1">
        <FileList state={state} q={q} onOpen={open} />
      </div>
      {preview}
      <PlanDialog
        key={plan.value ?? ''}
        open={plan.value !== null}
        onClose={plan.close}
        damaged
        defaultOp={plan.value === 'restore' ? 'restore' : 'trash'}
        title={plan.value === 'restore' ? "Replace every damaged file with the backup's copy" : 'Plan an action for every damaged file'}
      />
    </>
  )
}
