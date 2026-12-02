import { expect, test } from 'vitest'
import type { Chapter } from '../catalog/types'
import type { Beat } from './beats'
import { opacityAt } from './kenBurns'
import { buildPlan, type PlanEntry } from './plan'
import { layoutFrames, nearestIndex, offsetToProgress, progressToOffset, snapAnchors } from './stripGeometry'

const rect = { x: 0, y: 0, width: 0.9, height: 0.9 }
const chapter = (id: string): Chapter => ({ id, location: null, mediaItems: [] })

function beat(i: number, shotDuration = 4, chapterStart: Chapter | null = null): Beat {
  return { i, chapterStart, item: { id: `${i}`, mediaRef: `${i}.jpg`, type: 'photo', capturedAt: null, storyRect: rect, shotDuration, stripImage: null } }
}

const planOf = (...beats: Beat[]) => buildPlan(beats).entries

/** How opaque each shot is at a given progress — what is actually on screen. */
function opacities(plan: PlanEntry[], progress: number): number[] {
  return plan.map(({ start, end, first, last }) => {
    if (progress < start || progress > end) return 0
    return opacityAt(end > start ? (progress - start) / (end - start) : 1, first, last)
  })
}

test('the first frame rests where the Story opens, and the last where it ends', () => {
  const anchors = snapAnchors(planOf(beat(0), beat(1), beat(2), beat(3)))

  expect(anchors[0]).toBe(0)
  expect(anchors[3]).toBe(1)
})

test('a frame in between rests where only its own shot is visible — not mid cross-fade', () => {
  const plan = planOf(beat(0), beat(1), beat(2), beat(3), beat(4))
  const anchors = snapAnchors(plan)

  for (const i of [1, 2, 3]) {
    const seen = opacities(plan, anchors[i])
    expect(seen[i]).toBe(1)
    expect(seen.filter((o, j) => j !== i && o > 0)).toEqual([])
  }
})

test('anchors keep increasing even when a long video squeezes a photo between it and the next shot', () => {
  const anchors = snapAnchors(planOf(beat(0), beat(1, 30), beat(2, 4), beat(3, 30), beat(4)))

  for (let i = 1; i < anchors.length; i++) expect(anchors[i]).toBeGreaterThan(anchors[i - 1])
})

test('frames sit a frame and a gap apart, with the wider gap before a Chapter', () => {
  const plan = planOf(beat(0, 4, chapter('c1')), beat(1), beat(2, 4, chapter('c2')), beat(3))

  expect(layoutFrames(plan, 64, 6, 22)).toEqual([0, 70, 156, 226])
})

test('progress and strip offset map onto each other both ways, with each anchor on its frame', () => {
  const plan = planOf(beat(0), beat(1), beat(2, 8), beat(3), beat(4))
  const anchors = snapAnchors(plan)
  const xs = layoutFrames(plan, 64, 6, 22)

  anchors.forEach((a, i) => expect(progressToOffset(a, anchors, xs)).toBeCloseTo(xs[i], 6))
  for (const p of [0, 0.1, 0.37, 0.5, 0.81, 1]) {
    expect(offsetToProgress(progressToOffset(p, anchors, xs), anchors, xs)).toBeCloseTo(p, 6)
  }
})

test('dragging past either end of the strip never takes the Story past its own ends', () => {
  const plan = planOf(beat(0), beat(1), beat(2))
  const anchors = snapAnchors(plan)
  const xs = layoutFrames(plan, 64, 6, 22)

  expect(offsetToProgress(-500, anchors, xs)).toBe(0)
  expect(offsetToProgress(xs[2] + 500, anchors, xs)).toBe(1)
})

test('a release snaps to the nearest frame', () => {
  const xs = [0, 70, 140, 226]

  expect(nearestIndex(-30, xs)).toBe(0)
  expect(nearestIndex(100, xs)).toBe(1)
  expect(nearestIndex(190, xs)).toBe(3)
})
