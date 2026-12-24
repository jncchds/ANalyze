import { describe, expect, it } from 'vitest'
import type { CompareRow } from '../components/FolderCompare'
import { folderPlan } from './folderDedupe'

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

describe('folderPlan', () => {
  it('takes proven copies from the folder that is not kept', () => {
    expect(folderPlan(files, 'a', { moved: true })).toMatchObject({ copies: 2, copyBytes: 40, renamed: 1, moves: 0, unproven: 1, stay: 2 })
    expect(folderPlan(files, 'b', { moved: true })).toMatchObject({ copies: 2, copyBytes: 20, renamed: 1, moves: 0, unproven: 1, stay: 3 })
  })

  it('leaves renamed files on request', () => {
    expect(folderPlan(files, 'a', { moved: false })).toMatchObject({ copies: 1, copyBytes: 10, renamed: 0, unproven: 1, stay: 3 })
  })

  it('moves what only the other folder has when merging', () => {
    expect(folderPlan(files, 'b', { moved: true, merge: true })).toMatchObject({ copies: 2, moves: 1, moveBytes: 10, total: 3, stay: 2 })
    expect(folderPlan(files, 'a', { moved: true, merge: true })).toMatchObject({ copies: 2, moves: 0, total: 2 })
  })

  it('can be limited to a subfolder', () => {
    expect(folderPlan(files, 'b', { moved: true, dir: 'x' })).toMatchObject({ copies: 1, copyBytes: 10, unproven: 1, stay: 0 })
  })
})
