import { useMemo, useState } from 'react'
import { useNavigate } from 'react-router'
import { useMutation } from '@tanstack/react-query'
import { api } from '../api/client'
import { leaveOverlay } from '../hooks/useUrlState'
import { bytes, count } from '../lib/format'
import { folderPlan, type Differing } from '../lib/folderDedupe'
import type { CompareRow } from './FolderCompare'
import { DEFAULT_KEEP, DedupeOpField, usePlanAdded, usePlanChoice, type DedupeOp } from './PlanDialog'
import { ErrorBox, Field, Modal } from './ui'

export interface DedupeSide {
  id: number
  rootId: number
  name: string
}

const OP_DONE: Record<DedupeOp, string> = { trash: 'moved to the trash', hardlink: 'replaced with hard links', delete: 'deleted permanently' }

/**
 * Deduplicates two compared folders: one keeps its files, their copies in the other go (or become hard links); merging also moves the
 * files only the other one has into the kept one. Creates a draft plan for review, or adds to one. `dir` is the folder chosen in the comparison,
 * `only` the files ticked in it.
 */
export function FolderDedupeDialog({ files, a, b, dir, only, onClose }: { files: CompareRow[]; a: DedupeSide; b: DedupeSide; dir: string; only?: CompareRow[]; onClose: () => void }) {
  const navigate = useNavigate()
  const added = usePlanAdded()
  const { existing, field } = usePlanChoice()
  const [keep, setKeep] = useState<'a' | 'b'>('a')
  const [op, setOp] = useState<DedupeOp>('trash')
  const [moved, setMoved] = useState(true)
  const [merge, setMerge] = useState(false)
  const [onlyDir, setOnlyDir] = useState(dir !== '')
  const [differing, setDiffering] = useState<Differing>('leave')
  const [keepReplaced, setKeepReplaced] = useState(false)
  const paths = useMemo(() => (only ? new Set(only.map((f) => f.path)) : undefined), [only])
  const scope = onlyDir && !only ? dir : ''
  const result = useMemo(() => folderPlan(files, keep, { dir: scope, moved, merge, differing, only: paths }), [files, keep, scope, moved, merge, differing, paths])
  const all = useMemo(() => folderPlan(files, keep, { dir: scope, moved: true, merge: true, only: paths }), [files, keep, scope, paths])
  const [kept, other] = keep === 'a' ? [a, b] : [b, a]
  const create = useMutation({
    mutationFn: () =>
      api<{ id: number }>('/duplicates/compare/plan', {
        method: 'POST',
        json: {
          keep: kept.id,
          other: other.id,
          op,
          dir: scope || undefined,
          paths: paths && [...paths],
          moved,
          merge,
          differing,
          keepReplaced: keepReplaced ? DEFAULT_KEEP : undefined,
          planId: existing?.id,
        },
      }),
    onSuccess: (p) => {
      added(p)
      leaveOverlay(navigate, `/actions/${p.id}`)
    },
  })

  return (
    <Modal open onClose={onClose} title={only ? `Dedupe or merge ${count(only.length)} selected file${only.length === 1 ? '' : 's'}` : 'Dedupe or merge these folders'}>
      <div className="space-y-4">
        {field}
        <Field label="Keep the files in">
          <div className="space-y-1.5">
            {([['a', a], ['b', b]] as const).map(([k, s]) => (
              <label key={k} className="flex cursor-pointer items-center gap-2 text-sm">
                <input type="radio" name="keep" className="accent-accent" checked={keep === k} onChange={() => setKeep(k)} />
                <span className="pill-muted font-semibold">{k.toUpperCase()}</span>
                <span className="min-w-0 truncate font-mono text-xs" title={s.name}>
                  {s.name}
                </span>
              </label>
            ))}
          </div>
        </Field>
        <DedupeOpField op={op} setOp={setOp} label={`Their copies in ${keep === 'a' ? 'B' : 'A'}`} />
        {((dir && !only) || all.renamed > 0 || all.moves > 0) && (
          <div className="space-y-1.5 text-sm">
            {dir && !only && (
              <label className="flex items-center gap-2">
                <input type="checkbox" className="accent-accent" checked={onlyDir} onChange={(e) => setOnlyDir(e.target.checked)} />
                <span className="min-w-0 truncate">
                  Only in the chosen folder <span className="font-mono text-xs">{dir}/</span>
                </span>
              </label>
            )}
            {all.renamed > 0 && (
              <label className="flex items-center gap-2">
                <input type="checkbox" className="accent-accent" checked={moved} onChange={(e) => setMoved(e.target.checked)} />
                Also {count(all.renamed)} file{all.renamed === 1 ? '' : 's'} kept under another name or path
              </label>
            )}
            {all.moves > 0 && (
              <label className="flex items-center gap-2">
                <input type="checkbox" className="accent-accent" checked={merge} onChange={(e) => setMerge(e.target.checked)} />
                <span>
                  Merge: move the {count(all.moves)} file{all.moves === 1 ? '' : 's'} ({bytes(all.moveBytes)}) only {keep === 'a' ? 'B' : 'A'} has into {keep === 'a' ? 'A' : 'B'}, at the same path
                  {a.rootId !== b.rootId && ' (copied to the other root, checked, then removed)'}
                </span>
              </label>
            )}
          </div>
        )}
        {all.versions > 0 && (
          <Field
            label={`${count(all.versions)} file${all.versions === 1 ? '' : 's'} at the same path with other content`}
            hint="The version not chosen goes to the trash (or is deleted when copies are)."
          >
            <select className="input" value={differing} onChange={(e) => setDiffering(e.target.value as Differing)}>
              <option value="leave">Leave both where they are</option>
              <option value="newer">Keep the newer version</option>
              <option value="larger">Keep the larger version</option>
              <option value="keep">Keep the version in {keep === 'a' ? 'A' : 'B'}</option>
              <option value="other">Keep the version in {keep === 'a' ? 'B' : 'A'}</option>
              <option value="both">Keep both: the one in {keep === 'a' ? 'B' : 'A'} moves in as “name (2)”</option>
            </select>
          </Field>
        )}
        {result.replacing > 0 && (
          <label className="flex items-center gap-2 text-sm">
            <input type="checkbox" className="accent-accent" checked={keepReplaced} onChange={(e) => setKeepReplaced(e.target.checked)} />
            <span>
              Keep replaced versions next to the new ones as <span className="font-mono text-xs">~name</span>, not in the trash
            </span>
          </label>
        )}
        <div className="rounded-md bg-surface-2 p-3 text-sm">
          {result.copies > 0 && (
            <p>
              <b>
                {count(result.copies)} cop{result.copies === 1 ? 'y' : 'ies'} · {bytes(result.copyBytes)}
              </b>{' '}
              in <span className="font-mono text-xs break-all">{other.name}</span> will be {OP_DONE[op]}.
            </p>
          )}
          {result.moves > 0 && (
            <p>
              <b>
                {count(result.moves)} file{result.moves === 1 ? '' : 's'} · {bytes(result.moveBytes)}
              </b>{' '}
              will move into <span className="font-mono text-xs break-all">{kept.name}</span>.
            </p>
          )}
          {result.dropped > 0 && (
            <p>
              <b>{count(result.dropped)}</b> other version{result.dropped === 1 ? '' : 's'} in <span className="font-mono text-xs break-all">{other.name}</span> will be {OP_DONE[op === 'delete' ? 'delete' : 'trash']}.
            </p>
          )}
          {result.replacing > 0 && (
            <p>
              <b>{count(result.replacing)}</b> version{result.replacing === 1 ? '' : 's'} from <span className="font-mono text-xs break-all">{other.name}</span> will replace the kept folder’s.
            </p>
          )}
          {result.both > 0 && (
            <p>
              <b>{count(result.both)}</b> version{result.both === 1 ? '' : 's'} will move in next to the kept folder’s.
            </p>
          )}
          {result.total === 0 && <p>Nothing to do with these choices.</p>}
          {result.stay > 0 && <p className="mt-1 text-xs muted">{result.stay === 1 ? '1 other file there stays' : `${count(result.stay)} other files there stay`}: different, not in the kept folder, empty, or a hard link to it.</p>}
          {result.unproven > 0 && (
            <p className="mt-1 text-xs text-amber">
              {count(result.unproven)} with the same name and size left out: without a content hash nothing proves the content is the same (“Hash now” on the comparison does).
            </p>
          )}
        </div>
        <p className="text-sm muted">You review the plan before anything happens. Both copies are read again right before one is removed, so files changed since the scan are skipped.</p>
        {create.error && <ErrorBox error={create.error} />}
        <div className="flex justify-end gap-2">
          <button className="btn-secondary" onClick={onClose}>
            Cancel
          </button>
          <button className="btn-primary" onClick={() => create.mutate()} disabled={create.isPending || result.total === 0}>
            {existing ? `Add to “${existing.name}”` : 'Create plan for review'}
          </button>
        </div>
      </div>
    </Modal>
  )
}
