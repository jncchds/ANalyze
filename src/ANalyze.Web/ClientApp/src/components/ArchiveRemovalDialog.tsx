import { useState } from 'react'
import { useNavigate } from 'react-router'
import { useMutation } from '@tanstack/react-query'
import { api } from '../api/client'
import { leaveOverlay } from '../hooks/useUrlState'
import { usePlanAdded, usePlanChoice } from './PlanDialog'
import { ErrorBox, Field, Modal } from './ui'

/** Plans removing an archive, or extracted copies of one: `url` and `body` as the server wants them, `warnings` what to know before. */
export function ArchiveRemovalDialog({ title, what, url, body, warnings, onClose }: {
  title: string
  what: string
  url: string
  body: Record<string, unknown>
  warnings: string[]
  onClose: () => void
}) {
  const navigate = useNavigate()
  const added = usePlanAdded()
  const { existing, field } = usePlanChoice()
  const [op, setOp] = useState<'trash' | 'delete'>('trash')
  const create = useMutation({
    mutationFn: () => api<{ id: number }>(url, { method: 'POST', json: { ...body, op, planId: existing?.id } }),
    onSuccess: (p) => {
      added(p)
      leaveOverlay(navigate, `/actions/${p.id}`)
    },
  })
  return (
    <Modal open onClose={onClose} title={title}>
      <div className="space-y-4">
        <p className="text-sm">{what}</p>
        {warnings.map((w) => (
          <p key={w} className="rounded-md bg-amber-faint px-3 py-2 text-sm text-amber">
            {w}
          </p>
        ))}
        {field}
        <Field label="Action">
          <select className="input" value={op} onChange={(e) => setOp(e.target.value as 'trash' | 'delete')}>
            <option value="trash">Move to trash (undoable)</option>
            <option value="delete">Delete permanently</option>
          </select>
        </Field>
        <p className="text-sm muted">You review the plan before anything happens. Right before a file is removed, what replaces it is checked again; if that is gone or changed, the file stays.</p>
        {create.error && <ErrorBox error={create.error} />}
        <div className="flex justify-end gap-2">
          <button className="btn-secondary" onClick={onClose}>
            Cancel
          </button>
          <button className="btn-primary" onClick={() => create.mutate()} disabled={create.isPending}>
            {existing ? `Add to “${existing.name}”` : 'Create plan for review'}
          </button>
        </div>
      </div>
    </Modal>
  )
}
