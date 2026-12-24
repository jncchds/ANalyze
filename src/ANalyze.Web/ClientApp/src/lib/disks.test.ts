import { describe, expect, it } from 'vitest'
import { freeSpace } from './disks'

const root = (disk: string | undefined, diskFree?: number, diskTotal?: number, missing = false) => ({ disk, diskFree, diskTotal, missing })

describe('freeSpace', () => {
  it('adds up different disks', () => {
    expect(freeSpace([root('/dev/sda1', 10, 100), root('/dev/sdb1', 5, 50)])).toEqual({ free: 15, total: undefined, disks: 2 })
  })

  it('counts a disk with several roots once', () => {
    expect(freeSpace([root('/dev/sda1', 10, 100), root('/dev/sda1', 10, 100)])).toEqual({ free: 10, total: 100, disks: 1 })
  })

  it('takes the pool, not a dataset with a quota', () => {
    expect(freeSpace([root('zfs:main', 3, 5), root('zfs:main', 40, 90)])).toEqual({ free: 40, total: undefined, disks: 1 })
  })

  it('leaves out missing roots and unknown disks', () => {
    expect(freeSpace([root('/dev/sda1', 10, 100), root('/', 7, 70, true), root(undefined)])).toEqual({ free: 10, total: 100, disks: 1 })
    expect(freeSpace([])).toBeUndefined()
  })
})
