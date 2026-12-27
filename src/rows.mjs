// Feeds the colors in the sidebar of the Claude app (Rows.cs): what is in the chats whose rows it shows right now.
// In, one JSON per line: [{ key, name, isTitle }], the rows from top to bottom. name is the title, or the whole text of
// the row when the title could not be told apart: then it can end with a status, like "Bus Forked from Car".
// Out, one JSON per line and only when something has changed: { key: { title, tokens, usedAt, coldAt, isReady, cold, warm } }.
// cold and warm: percent of the 5-hour limit that the next message takes in that state.
import fs from 'node:fs'
import path from 'node:path'
import readline from 'node:readline'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { rateOf } from './policy.mjs'
import { price } from './usage.mjs'
import { cooling, readEnd } from './chats.mjs'
import { appFolders } from './view.mjs'

const LOOK = 2000 // how often the chats on the screen are checked
const LOOK_AT_ALL = 60_000 // how often the app's whole list of chats is checked
const LOOK_FOR_NEW = 5000 // the same while there is a row nobody knows: a new chat or a new title

const readJson = f => { try { return JSON.parse(fs.readFileSync(f, 'utf8')) } catch { return null } }
const plain = s => String(s ?? '').trim().replace(/\s+/g, ' ')

function listFiles(dir) {
  let list = []
  try { list = fs.readdirSync(dir, { withFileTypes: true }) } catch {}
  return list.flatMap(d => (d.isDirectory() ? listFiles(path.join(dir, d.name)) : /^local_.*\.json$/.test(d.name) ? [path.join(dir, d.name)] : []))
}

// The app's own list of chats, by file. known: what was read before, so that only changed files are opened.
export function readSessions(dirs, known = new Map()) {
  const next = new Map()
  for (const file of dirs.flatMap(listFiles)) {
    const had = known.get(file)
    let time
    try { time = fs.statSync(file).mtimeMs } catch { continue }
    const o = had?.time === time ? null : readJson(file)
    if (o?.sessionId) next.set(file, { time, id: o.sessionId, chat: o.cliSessionId ?? null, title: plain(o.title), model: o.model ?? null, usedAt: Number(o.lastActivityAt) || 0, isArchived: o.isArchived === true })
    else if (had) next.set(file, had) // unchanged, or the app is writing it right now
  }
  return next
}

// Title -> chats with it, the last used first. One chat can be saved under several accounts: the latest copy counts.
export function byTitle(sessions) {
  const chats = new Map(), out = new Map()
  for (const s of sessions) if (!(chats.get(s.id)?.usedAt > s.usedAt)) chats.set(s.id, s)
  for (const s of [...chats.values()].sort((a, b) => b.usedAt - a.usedAt)) {
    if (s.isArchived || !s.title) continue
    if (!out.has(s.title)) out.set(s.title, [])
    out.get(s.title).push(s)
  }
  return out
}

// Which chat each row is: { key: chat }. The app does not tell, so it goes by the title. Rows with the same title are
// taken to be in the order of their last use, which is how the app sorts them.
export function findChats(rows, titles) {
  const seen = new Map(), out = {}
  for (const r of rows) {
    let title = plain(r.name)
    while (title && !titles.has(title)) title = r.isTitle ? '' : title.slice(0, Math.max(0, title.lastIndexOf(' ')))
    if (!title) continue
    const nth = seen.get(title) ?? 0
    seen.set(title, nth + 1)
    const chat = titles.get(title)[nth]
    if (chat) out[r.key] = chat
  }
  return out
}

// Percent of the 5-hour limit for the next message: { cold, warm }, null while the window has not worked out the rates.
export function shares(tokens, model, rates) {
  const rate = rateOf(rates, model) ?? rates?.any, p = price(model)
  if (typeof rate !== 'number') return { cold: null, warm: null }
  return { cold: tokens / 1e6 * rate, warm: tokens / 1e6 * rate * (Array.isArray(p) ? p[3] / p[2] : 0.05) }
}

export function main(args) {
  const data = args[0] ?? path.dirname(fileURLToPath(import.meta.url)), projects = path.join(path.dirname(data), 'projects')
  const dirs = appFolders().map(a => path.join(a, 'claude-code-sessions'))
  let rows = [], sessions = new Map(), titles = new Map(), lookedAt = 0, sent = ''
  const places = new Map(), ends = new Map() // transcript id -> its file; file -> { size, last }

  const findTranscript = id => {
    let best = null
    let names = []
    try { names = fs.readdirSync(projects) } catch {}
    for (const n of names) {
      const file = path.join(projects, n, id + '.jsonl')
      try { const { mtimeMs } = fs.statSync(file); if (!best || mtimeMs > best.time) best = { file, time: mtimeMs } } catch {}
    }
    return best?.file ?? null
  }
  const lastOf = id => {
    if (!places.get(id)) places.set(id, findTranscript(id))
    const file = places.get(id)
    if (!file) return null
    try {
      const { size } = fs.statSync(file)
      if (ends.get(file)?.size !== size) ends.set(file, { size, last: readEnd(file, size) })
      return ends.get(file).last
    } catch { places.delete(id); return null }
  }
  const lookAtAll = now => {
    sessions = readSessions(dirs, sessions)
    titles = byTitle(sessions.values())
    lookedAt = now
    places.clear() // a chat can move to another project folder
  }
  const look = () => {
    if (!rows.length) return
    const now = Date.now()
    if (now - lookedAt > LOOK_AT_ALL) lookAtAll(now)
    let found = findChats(rows, titles)
    if (Object.keys(found).length < rows.length && now - lookedAt > LOOK_FOR_NEW) { lookAtAll(now); found = findChats(rows, titles) }
    const rates = readJson(path.join(data, 'rates.json')), out = {}
    for (const [key, s] of Object.entries(found)) {
      const last = s.chat && lastOf(s.chat)
      if (!last) continue
      const { coldAt, isReady } = cooling(last, readJson(path.join(data, 'chats', s.chat + '.json')), now)
      out[key] = { title: s.title, tokens: last.tokens, usedAt: last.t, coldAt, isReady, ...shares(last.tokens, last.model ?? s.model, rates) }
    }
    const text = JSON.stringify(out)
    if (text !== sent) process.stdout.write((sent = text) + '\n')
  }
  readline.createInterface({ input: process.stdin }).on('line', line => {
    try { rows = JSON.parse(line) } catch { return }
    look()
  }).on('close', () => process.exit(0))
  setInterval(look, LOOK)
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) main(process.argv.slice(2))
