import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import type { Memory } from '../catalog/types'
import { Story } from './Story'

afterEach(cleanup)

const item = { id: 'i1', mediaRef: 'a.jpg', type: 'photo' as const, capturedAt: '2023-05-14T10:00:00Z', storyRect: { x: 0, y: 0, width: 1, height: 1 }, shotDuration: 4, stripImage: null }
const memory: Memory = {
  id: 'm',
  name: 'Onze nieuwe hond',
  destination: null,
  date: '2023-05-14',
  coverImage: 'a.jpg',
  chapters: [{ id: 'c1', location: null, mediaItems: [item] }],
}

test('the back button of a Story opened from the timeline says it goes back to the timeline', () => {
  render(<Story memory={memory} from="timeline" onOpenItem={() => {}} onBack={() => {}} />)

  expect(screen.getByRole('button', { name: 'Terug naar de tijdlijn' })).toBeInTheDocument()
})

test('the back button of a Story opened from the globe says it goes back to the globe', () => {
  render(<Story memory={memory} from="globe" onOpenItem={() => {}} onBack={() => {}} />)

  expect(screen.getByRole('button', { name: 'Terug naar de globe' })).toBeInTheDocument()
})

test('the Story of a Memory that is not a Trip is titled with its name, and its date as the subtitle', () => {
  render(<Story memory={memory} from="timeline" onOpenItem={() => {}} onBack={() => {}} />)

  // The title style is picked at random, and one of them puts each letter in its own span,
  // so match the name on an element's whole text rather than on a single text node.
  const showsName = (_: string, el: Element | null) => el?.textContent?.replace(/\s+/g, ' ') === 'Onze nieuwe hond'
  expect(screen.getByText(showsName)).toBeInTheDocument()
  expect(screen.getByText('14 mei 2023')).toBeInTheDocument()
})

// ---- the film strip (#83)

const shot = (id: string, strip: string | null) => ({ ...item, id, mediaRef: `${id}.jpg`, stripImage: strip })
const longMemory: Memory = {
  ...memory,
  chapters: [
    { id: 'c1', location: null, mediaItems: [shot('a', 'a-strip.jpg'), shot('b', 'b-strip.jpg')] },
    { id: 'c2', location: null, mediaItems: [shot('c', null), shot('d', 'd-strip.jpg')] },
  ],
}

function openStrip(onOpenItem = () => {}) {
  const view = render(<Story memory={longMemory} from="timeline" onOpenItem={onOpenItem} onBack={() => {}} />)
  fireEvent.click(screen.getByRole('button', { name: 'Snel scrollen' }))
  return view
}

test('the film strip opens from its button with a frame per Media Item, a dark tile where there is no strip image', () => {
  openStrip()

  const strip = screen.getByTestId('film-strip')
  expect([...strip.querySelectorAll('img')].map((i) => i.getAttribute('src'))).toEqual(['a-strip.jpg', 'b-strip.jpg', 'd-strip.jpg'])
})

test('a tap on the photo closes the film strip without opening the Lightbox', async () => {
  const onOpenItem = vi.fn()
  const { container } = openStrip(onOpenItem)

  fireEvent.click(container.querySelector('#shot-0')!)

  await waitFor(() => expect(screen.queryByTestId('film-strip')).not.toBeInTheDocument())
  expect(onOpenItem).not.toHaveBeenCalled()
})

test('the film strip stays open while the Story scrolls', () => {
  openStrip()

  fireEvent.scroll(window)

  expect(screen.getByTestId('film-strip')).toBeInTheDocument()
})

test('a swipe down on the film strip closes it', async () => {
  openStrip()
  const strip = screen.getByTestId('film-strip')

  fireEvent.pointerDown(strip, { pointerId: 1, clientX: 300, clientY: 700 })
  fireEvent.pointerMove(strip, { pointerId: 1, clientX: 302, clientY: 730 })
  fireEvent.pointerMove(strip, { pointerId: 1, clientX: 303, clientY: 770 })
  fireEvent.pointerUp(strip, { pointerId: 1, clientX: 303, clientY: 770 })

  await waitFor(() => expect(screen.queryByTestId('film-strip')).not.toBeInTheDocument())
})

const pause = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms))

test('a small, slow swipe down springs back instead of closing', async () => {
  openStrip()
  const strip = screen.getByTestId('film-strip')

  fireEvent.pointerDown(strip, { pointerId: 1, clientX: 300, clientY: 700 })
  fireEvent.pointerMove(strip, { pointerId: 1, clientX: 300, clientY: 715 })
  await pause(150) // held still before letting go: no flick velocity left
  fireEvent.pointerUp(strip, { pointerId: 1, clientX: 300, clientY: 715 })
  await pause(400) // longer than the close animation

  expect(screen.getByTestId('film-strip')).toBeInTheDocument()
})
