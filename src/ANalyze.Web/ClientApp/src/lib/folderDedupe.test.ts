import { describe, expect, it } from 'vitest'
import type { CompareRow } from '../components/FolderCompare'
import { duplicatesToRemove } from './folderDedupe'

const row = (path: string, state: CompareRow['state'], more: Partial<CompareRow> = {}): CompareRow => ({ path, size: 10, state, checkable: true, ...more })

const files = [
  row('x/same.jpg', 'matched', { crc: 'match' }),
  row('x/unhashed.jpg', 'matched', { crc: 'unchecked' }),
  row('linked.jpg', 'matched', { crc: 'match', linked: true }),
  row('changed.jpg', 'corrupt'),
  row('only-a.jpg', 'missing'),
  row('renamed-a.jpg', 'missing', { elsewhereId: 5 }),
  row('x/renamed-b.jpg', 'extra', { elsewhereId: 6, size: 30 }),
]

describe('duplicatesToRemove', () => {
  it('takes proven copies from the folder that is not kept', () => {
    expect(duplicatesToRemove(files, 'a', { moved: true })).toEqual({ files: 2, bytes: 40, moved: 1, unproven: 1, stay: 2 })
    expect(duplicatesToRemove(files, 'b', { moved: true })).toEqual({ files: 2, bytes: 20, moved: 1, unproven: 1, stay: 3 })
  })

  it('leaves renamed files on request', () => {
    expect(duplicatesToRemove(files, 'a', { moved: false })).toEqual({ files: 1, bytes: 10, moved: 0, unproven: 1, stay: 3 })
  })

  it('can be limited to a subfolder', () => {
    expect(duplicatesToRemove(files, 'b', { moved: true, dir: 'x' })).toEqual({ files: 1, bytes: 10, moved: 0, unproven: 1, stay: 0 })
  })
})
