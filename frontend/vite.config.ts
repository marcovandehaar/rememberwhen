/// <reference types="vitest/config" />
import react from '@vitejs/plugin-react'
import { execFile } from 'node:child_process'
import { createReadStream, existsSync, mkdirSync, readFileSync, statSync } from 'node:fs'
import type { IncomingMessage, ServerResponse } from 'node:http'
import { tmpdir } from 'node:os'
import { dirname, join, normalize, sep } from 'node:path'
import { defineConfig, type Plugin } from 'vite'

// `npm run dev` has no NAS to fetch catalog.json from, so the app otherwise
// renders a Globe with zero memories (a black screen). This serves a fixture
// Memories from the dev server only. `configureServer` never runs during
// `vite build`, so this cannot reach frontend/dist or ship to the NAS via
// deploy-nas.ps1 — it only exists while `vite dev` is running.

// id, name, date, Destination (null: not a Trip), cover colour — spread over several years so the timeline has pages to swipe.
const FIXTURE_MEMORIES: [string, string, string, string | null, string][] = [
  ['m1', 'Toscane Roadtrip', '2026-06-01', 'Toscane, Italië', '#2a4d69'],
  ['m2', 'Verjaardag Opa', '2026-03-14', null, '#8a5a44'],
  ['m3', 'Zeeland', '2026-08-20', 'Zeeland', '#3f7d6e'],
  ['m4', 'Eerste schooldag', '2025-09-01', null, '#b08d3c'],
  ['m5', 'Zillertal', '2025-02-10', 'Zillertal, Oostenrijk', '#4a6fa5'],
  ['m6', 'Kerst bij oma', '2025-12-25', null, '#9c3d3d'],
  ['m7', 'Barcelona', '2025-05-03', 'Barcelona', '#c26b2e'],
  ['m8', 'Stranddag', '2025-07-19', null, '#4f9bb0'],
  ['m9', 'Nieuwe hond', '2025-04-12', null, '#6d5a8c'],
  ['m10', 'Lissabon', '2023-10-07', 'Lissabon', '#d19a2a'],
  ['m11', 'Verhuizing', '2023-04-09', null, '#5b6b4a'],
  ['m12', 'Schotland', '2021-08-01', 'Schotland', '#46607a'],
  ['m13', 'Bruiloft Anne', '2019-06-22', null, '#a35d7a'],
  ['m14', 'Noorwegen', '2019-07-30', 'Noorwegen', '#2f5d8a'],
]

function devCatalogFixture(): Plugin {
  const catalog = () => ({
    schemaVersion: 2,
    memories: [
      filmstripTestMemory(),
      ...FIXTURE_MEMORIES.map(([id, name, date, destination, color], i) => ({
        id,
        name,
        destination: destination ? { name: destination, coordinate: { lat: 43.77 + i, lon: 11.25 + i } } : null,
        date,
        coverImage: placeholderImage(color),
        chapters: [
          {
            id: `${id}-c1`,
            location: destination ? { lat: 43.77 + i, lon: 11.25 + i } : null,
            mediaItems: [
              { id: `${id}-i1`, mediaRef: placeholderImage(color), type: 'photo', capturedAt: `${date}T10:00:00Z`, storyRect: { x: 0, y: 0, width: 1, height: 1 }, shotDuration: 4 },
              { id: `${id}-i2`, mediaRef: placeholderImage('#6b4f3a'), type: 'photo', capturedAt: `${date}T11:00:00Z`, storyRect: { x: 0, y: 0, width: 1, height: 1 }, shotDuration: 4 },
            ],
          },
        ],
      })),
    ],
  })

  return {
    name: 'dev-catalog-fixture',
    configureServer(server) {
      server.middlewares.use('/catalog.json', (_req, res) => {
        res.setHeader('Content-Type', 'application/json')
        res.end(JSON.stringify(catalog()))
      })
    },
  }
}

function placeholderImage(color: string): string {
  const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="1200" height="1600"><rect width="1200" height="1600" fill="${color}"/></svg>`
  return `data:image/svg+xml;utf8,${encodeURIComponent(svg)}`
}

// --- #81 film strip prototype: dev-only data ----------------------------
//
// Default: one long synthetic Memory ("Filmstrip test", 7 Chapters of
// numbered frames, plus a real test video if ffmpeg is on PATH).
// PROTO_OUTPUT_DIR=<Indexer output folder>: the real catalog.json and media
// from there, read-only, each item given a strip image made on demand by
// ffmpeg into a cache under the OS temp folder — never into the repo (public)
// or the output folder.

const PROTO_CACHE = join(tmpdir(), 'rememberwhen-filmstrip-proto')
const FFMPEG = process.env.PROTO_FFMPEG ?? 'ffmpeg'
const SHORT_SIDE = 240
const STRIP_SCALE = `scale='if(gt(iw,ih),-2,${SHORT_SIDE})':'if(gt(iw,ih),${SHORT_SIDE},-2)'`
let testVideoReady = false

const CHAPTER_LENGTHS = [5, 12, 3, 9, 14, 6, 10]

function frameSvg(chapter: number, index: number, small: boolean): string {
  const hue = (chapter * 47 + index * 9) % 360
  const portrait = (chapter + index) % 5 === 0
  const [w, h] = portrait ? [1200, 1600] : [1600, 1200]
  const scale = small ? 0.15 : 1
  const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="${w * scale}" height="${h * scale}" viewBox="0 0 ${w} ${h}">
    <defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="hsl(${hue},55%,38%)"/><stop offset="1" stop-color="hsl(${(hue + 50) % 360},60%,18%)"/></linearGradient></defs>
    <rect width="${w}" height="${h}" fill="url(#g)"/>
    <circle cx="${w * 0.7}" cy="${h * 0.35}" r="${Math.min(w, h) * 0.18}" fill="hsla(${(hue + 180) % 360},70%,70%,.35)"/>
    <text x="50%" y="56%" text-anchor="middle" font-family="sans-serif" font-weight="700" font-size="${Math.min(w, h) * 0.28}" fill="rgba(255,255,255,.85)">${chapter + 1}·${String(index + 1).padStart(2, '0')}</text>
  </svg>`
  return `data:image/svg+xml;utf8,${encodeURIComponent(svg)}`
}

function filmstripTestMemory() {
  let n = 0
  return {
    id: 'proto-filmstrip',
    name: 'Filmstrip test',
    destination: null,
    date: '2026-07-01',
    coverImage: frameSvg(0, 0, true),
    chapters: CHAPTER_LENGTHS.map((length, c) => ({
      id: `proto-c${c + 1}`,
      location: null,
      mediaItems: Array.from({ length }, (_, i) => {
        n++
        const id = `proto-c${c + 1}-${i + 1}`
        const capturedAt = `2026-07-${String(c + 1).padStart(2, '0')}T${String(9 + i).padStart(2, '0')}:00:00Z`
        // Every 13th item is the test video, when ffmpeg could make one.
        if (testVideoReady && n % 13 === 0) {
          return { id, mediaRef: '/proto-media/test.mp4', type: 'video', capturedAt, storyRect: { x: 0, y: 0, width: 1, height: 1 }, shotDuration: 8, stripImage: '/proto-media/test-strip.jpg' }
        }
        return {
          id,
          mediaRef: frameSvg(c, i, false),
          type: 'photo',
          capturedAt,
          storyRect: { x: 0.2, y: 0.15, width: 0.6, height: 0.6 },
          shotDuration: 4,
          stripImage: frameSvg(c, i, true),
        }
      }),
    })),
  }
}

function runFfmpeg(args: string[]): Promise<void> {
  return new Promise((resolve, reject) =>
    execFile(FFMPEG, ['-hide_banner', '-loglevel', 'error', '-y', ...args], (err) => (err ? reject(err) : resolve())),
  )
}

async function makeTestVideo(): Promise<void> {
  mkdirSync(PROTO_CACHE, { recursive: true })
  const video = join(PROTO_CACHE, 'test.mp4')
  const still = join(PROTO_CACHE, 'test-strip.jpg')
  try {
    if (!existsSync(video)) {
      await runFfmpeg(['-f', 'lavfi', '-i', 'testsrc2=size=1280x720:rate=30', '-t', '8', '-pix_fmt', 'yuv420p', '-c:v', 'libx264', '-movflags', '+faststart', video])
    }
    if (!existsSync(still)) await runFfmpeg(['-ss', '1', '-i', video, '-frames:v', '1', '-vf', STRIP_SCALE, '-q:v', '4', still])
    testVideoReady = true
  } catch {
    // No ffmpeg: the synthetic Memory is photos only.
  }
}

const TYPES: Record<string, string> = { '.jpg': 'image/jpeg', '.jpeg': 'image/jpeg', '.png': 'image/png', '.mp4': 'video/mp4', '.mov': 'video/quicktime' }

// Safari won't play a <video> from a server that ignores Range.
function serveFile(req: IncomingMessage, res: ServerResponse, path: string) {
  const size = statSync(path).size
  const type = TYPES[path.slice(path.lastIndexOf('.')).toLowerCase()] ?? 'application/octet-stream'
  const range = /bytes=(\d*)-(\d*)/.exec(req.headers.range ?? '')
  res.setHeader('Content-Type', type)
  res.setHeader('Accept-Ranges', 'bytes')
  if (range) {
    const start = range[1] ? Number(range[1]) : 0
    const end = range[2] ? Math.min(Number(range[2]), size - 1) : size - 1
    res.statusCode = 206
    res.setHeader('Content-Range', `bytes ${start}-${end}/${size}`)
    res.setHeader('Content-Length', end - start + 1)
    createReadStream(path, { start, end }).pipe(res)
  } else {
    res.setHeader('Content-Length', size)
    createReadStream(path).pipe(res)
  }
}

/** `root` + a URL path, or null if it would escape `root`. */
function inside(root: string, urlPath: string): string | null {
  const full = normalize(join(root, decodeURIComponent(urlPath.split('?')[0])))
  return full.startsWith(normalize(root) + sep) ? full : null
}

// At most two ffmpeg runs at once: gentle on the NAS, and on the laptop.
let running = 0
const waiting: (() => void)[] = []
async function limited<T>(job: () => Promise<T>): Promise<T> {
  if (running >= 2) await new Promise<void>((r) => waiting.push(r))
  running++
  try {
    return await job()
  } finally {
    running--
    waiting.shift()?.()
  }
}
const inflight = new Map<string, Promise<void>>()

function filmstripProto(): Plugin {
  const outputDir = process.env.PROTO_OUTPUT_DIR
  return {
    name: 'filmstrip-proto',
    async configureServer(server) {
      await makeTestVideo()

      server.middlewares.use('/proto-media', (req, res, next) => {
        const path = inside(PROTO_CACHE, req.url ?? '')
        if (!path || !existsSync(path)) return next()
        serveFile(req, res, path)
      })

      if (!outputDir) return

      server.middlewares.use('/catalog.json', (_req, res) => {
        const catalog = JSON.parse(readFileSync(join(outputDir, 'catalog.json'), 'utf8'))
        for (const memory of catalog.memories) {
          for (const chapter of memory.chapters) {
            for (const item of chapter.mediaItems) item.stripImage = `/proto-strip/${item.mediaRef}.jpg`
          }
        }
        res.setHeader('Content-Type', 'application/json')
        res.end(JSON.stringify(catalog))
      })

      server.middlewares.use('/media', (req, res, next) => {
        const path = inside(join(outputDir, 'media'), req.url ?? '')
        if (!path || !existsSync(path)) return next()
        serveFile(req, res, path)
      })

      server.middlewares.use('/proto-strip', (req, res, next) => {
        const rel = (req.url ?? '').replace(/\.jpg$/, '')
        const source = inside(outputDir, rel)
        const cached = inside(join(PROTO_CACHE, 'strip'), req.url ?? '')
        if (!source || !cached || !existsSync(source)) return next()
        let job = inflight.get(cached)
        if (!job && !existsSync(cached)) {
          mkdirSync(dirname(cached), { recursive: true })
          const isVideo = /\.(mp4|mov)$/i.test(source)
          job = limited(() => runFfmpeg([...(isVideo ? ['-ss', '1'] : []), '-i', source, '-frames:v', '1', '-vf', STRIP_SCALE, '-q:v', '4', cached]))
          inflight.set(cached, job)
          job.finally(() => inflight.delete(cached)).catch(() => {})
        }
        Promise.resolve(job)
          .then(() => serveFile(req, res, cached))
          .catch(() => {
            res.statusCode = 404
            res.end()
          })
      })
    },
  }
}

// https://vite.dev/config/
export default defineConfig({
  plugins: [react(), filmstripProto(), devCatalogFixture()],
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/setupTests.ts'],
  },
})
