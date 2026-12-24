import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api, fileUrl } from '../api/client'
import type { Entry } from '../api/types'
import { ContentCompare, type ContentKind } from './ContentCompare'

/** URL of the backup's copy of a local file (streamed through this instance from the parent ANalyze). */
export const backupUrl = (id: number) => `/api/v1/integrations/parent/content?entryId=${id}`

const KIND: Partial<Record<string, ContentKind>> = { image: 'image', video: 'video', audio: 'audio', pdf: 'pdf', text: 'text', code: 'text' }

/** This file next to its copy on the backup server. */
export function BackupCompareView({ entry }: { entry: Entry }) {
  const summary = useQuery({ queryKey: ['parent', 'summary'], queryFn: () => api<{ snapshot?: { parentName: string } }>('/integrations/parent/summary') })
  // Ranges from a finished "What happened?" comparison, as shortcuts.
  const report = useQueryClient().getQueryData<{ report?: { ranges: { offset: number; length: number }[] } }>(['parent', 'compare', entry.id])
  return (
    <ContentCompare
      a={{ label: 'Here', url: fileUrl(entry.id, 'content'), size: entry.size }}
      b={{ label: summary.data?.snapshot?.parentName ?? 'Backup', url: backupUrl(entry.id), size: 0 }}
      kind={KIND[entry.kind] ?? 'other'}
      ranges={report?.report?.ranges}
    />
  )
}
