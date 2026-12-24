import { useState } from 'react'
import { useNavigate } from 'react-router'
import { useMutation } from '@tanstack/react-query'
import { api } from '../api/client'
import { useRoots } from '../api/hooks'
import { leaveOverlay } from '../hooks/useUrlState'
import { count } from '../lib/format'
import { usePlanAdded, usePlanChoice } from './PlanDialog'
import { ErrorBox, Field, Modal } from './ui'

/** Plans extracting an archive, or some `members` of it, to a folder. */
export function ExtractDialog({ archiveId, name, members, onClose }: { archiveId: number; name: string; members?: string[]; onClose: () => void }) {
  const navigate = useNavigate()
  const added = usePlanAdded()
  const roots = useRoots()
  const { existing, field } = usePlanChoice()
  const [rootId, setRootId] = useState<number | ''>('')
  const [destination, setDestination] = useState('')
  const create = useMutation({
    mutationFn: () =>
      api<{ id: number }>(`/archives/${archiveId}/extract`, {
        method: 'POST',
        json: { rootId: rootId || undefined, destination: destination || undefined, members, planId: existing?.id },
      }),
    onSuccess: (p) => {
      added(p)
      leaveOverlay(navigate, `/actions/${p.id}`)
    },
  })
  const writable = roots.data?.filter((r) => !r.readOnly) ?? []
  return (
    <Modal open onClose={onClose} title={members ? `Extract ${count(members.length)} file${members.length === 1 ? '' : 's'} from ${name}` : `Extract ${name}`}>
      <div className="space-y-4">
        {field}
        {writable.length > 1 && (
          <Field label="Root">
            <select className="input" value={rootId} onChange={(e) => setRootId(e.target.value ? Number(e.target.value) : '')}>
              <option value="">The archive’s own</option>
              {writable.map((r) => (
                <option key={r.id} value={r.id}>
                  {r.name}
                </option>
              ))}
            </select>
          </Field>
        )}
        <Field label="Folder (relative to the root)" hint="Empty: a folder named after the archive, next to it. Files that are there already are left alone.">
          <input className="input font-mono" value={destination} onChange={(e) => setDestination(e.target.value)} placeholder="next to the archive" />
        </Field>
        <p className="text-sm muted">Each file is checked against the size and CRC32 the archive stores for it. Undo removes what was extracted.</p>
        {create.error && <ErrorBox error={create.error} />}
        <div className="flex justify-end gap-2">
          <button className="btn-secondary" onClick={onClose}>
            Cancel
          </button>
          <button className="btn-primary" onClick={() => create.mutate()} disabled={create.isPending || (rootId !== '' && !destination)} title={rootId !== '' && !destination ? 'Name a folder in the other root' : undefined}>
            {existing ? `Add to “${existing.name}”` : 'Create plan for review'}
          </button>
        </div>
      </div>
    </Modal>
  )
}
