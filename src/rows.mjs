// Feeds the sidebar of the Claude app (Rows.cs): what is in the chats whose rows it shows right now.
// In, one JSON per line:
//   [{ key, name, isTitle }]   the rows from top to bottom. name is the title, or the whole text of the row when the
//                              title could not be told apart: then it can end with a status, like "Bus Forked from Car".
//   { about: key }             the row under the mouse, null when there is none.
// Out, one JSON per line and only when something has changed:
//   { rows: { key: { tokens, usedAt, coldAt, lives, isReady, isBusy, cut, isLimit, cold, warm } } }
//        lives: how long the cache lasts. cut: when Claude stopped in the middle, 0 if it did not, and isLimit: because of
//        a limit. cold, warm: percent of the 5-hour limit that the next message takes in that state.
//   { about: { key, requests, messages, tokens, cost, kwh } }   what the chat has spent since it began, with its subagents.
import fs from 'node:fs'
import path from 'node:path'
import readline from 'node:readline'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { rateOf } from './policy.mjs'
import { parseLine, price, sum, writeAtomic } from './usage.mjs'
import { cooling, readEnd } from './chats.mjs'
import { appFolders } from './view.mjs'

const HOUR = 3600e3
const REMIND = 7 * 24 * HOUR // for so long a chat that stopped in the middle stands out
const LOOK = 1000 // how often the chats on the screen are checked, even if no file seems to have changed
const PAUSE = 150 // between two checks when files change all the time
const LOOK_AT_ALL = 60_000 // how often the app's whole list of chats is checked
const LOOK_FOR_NEW = 3000 // the same while there is a row nobody knows: a new chat or a new title
const OPEN = 50 // so many last requests of a chat can still be repeated in its transcript with more tokens
const KEPT = 300 // for how many chats the spending is remembered
const SAVE = 20_000 // how often it is saved
const PAUSE_BEHIND = 15 // milliseconds after each piece while chats are counted ahead of time, to leave the disk to others

const readJson = f => { try { return JSON.parse(fs.readFileSync(f, 'utf8')) } catch { return null } }
const timeOf = f => { try { return fs.statSync(f).mtimeMs } catch { return 0 } }
const plain = s => String(s ?? '').trim().replace(/\s+/g, ' ')

function listFiles(dir, name) {
  let list = []
  try { list = fs.readdirSync(dir, { withFileTypes: true }) } catch {}
  return list.flatMap(d => (d.isDirectory() ? listFiles(path.join(dir, d.name), name) : name.test(d.name) ? [path.join(dir, d.name)] : []))
}

// One chat as the app has saved it. Nothing usable -> null.
export function readSession(file, time) {
  const o = readJson(file)
  if (!o?.sessionId) return null
  return {
    file, time, id: o.sessionId, chat: o.cliSessionId ?? null, title: plain(o.title), model: o.model ?? null,
    usedAt: Number(o.lastActivityAt) || 0, isArchived: o.isArchived === true,
    busySince: Number(o.turnOpenAt) || 0, // the app writes it down when Claude starts to work and removes it at the end
    begin: o.forkedFromSessionId ? Number(o.createdAt) || 0 : 0, // a fork starts with a copy of messages the other chat has paid for
  }
}

// The app's own list of chats, by file. known: what was read before, so that only changed files are opened.
export function readSessions(dirs, known = new Map()) {
  const next = new Map()
  for (const file of dirs.flatMap(d => listFiles(d, /^local_.*\.json$/))) {
    const had = known.get(file), time = timeOf(file)
    const s = !time || had?.time === time ? had : readSession(file, time) ?? had // had: unchanged, or the app is writing it right now
    if (s) next.set(file, s)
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

// What is known about the spending of a chat. files: how far each transcript has been read. total: everything settled,
// seen: the ends of the ids of those requests. events: the last ones, which are not settled yet.
export const nothing = () => ({ files: {}, total: {}, seen: new Set(), events: new Map() })
export const pack = had => ({ ...had, seen: [...had.seen].join(' '), events: [...had.events.values()] })
export const unpack = o => ({ files: o.files, total: o.total, seen: new Set(o.seen ? o.seen.split(' ') : []), events: new Map(o.events.map(e => [e.id, e])) })
const tail = id => id.slice(-9)

export function spent(had, begin) {
  const last = sum([...had.events.values()], begin)
  return Object.fromEntries(Object.entries(last).map(([k, v]) => [k, v + (had.total[k] ?? 0)]))
}

function settle(had, begin) {
  const done = [...had.events.values()].slice(0, Math.max(0, had.events.size - OPEN))
  if (!done.length) return
  for (const [k, v] of Object.entries(sum(done, begin))) had.total[k] = (had.total[k] ?? 0) + v
  for (const e of done) { had.seen.add(tail(e.id)); had.events.delete(e.id) }
}

// Counts requests in transcripts, only the new part of each file, and adds them to had. begin: requests before it do not count.
// The biggest chats have gigabytes of them, so other work goes on in between. Not wanted any more -> false, the rest later.
export async function count(files, had, begin, isWanted, pause = 0) {
  const chunk = Buffer.allocUnsafe(4 << 20)
  for (const file of files) {
    let handle
    try { handle = await fs.promises.open(file, 'r') } catch { continue }
    try {
      let at = had.files[file] ?? 0, rest = null
      for (;;) {
        const { bytesRead } = await handle.read(chunk, 0, chunk.length, at + (rest?.length ?? 0))
        if (!isWanted()) return false
        if (!bytesRead) break
        const b = rest ? Buffer.concat([rest, chunk.subarray(0, bytesRead)]) : chunk.subarray(0, bytesRead)
        let start = 0
        for (let i; (i = b.indexOf(10, start)) >= 0; start = i + 1) {
          const e = parseLine(b.subarray(start, i))
          // The same reply is written several times: the record with the most output tokens is the complete one.
          if (e && e.kind !== 't' && !(had.events.get(e.id)?.out >= e.out) && !had.seen.has(tail(e.id))) had.events.set(e.id, e)
        }
        at += start
        rest = Buffer.from(b.subarray(start))
        had.files[file] = at
        if (had.events.size > OPEN * 4) settle(had, begin)
        if (pause) await new Promise(done => setTimeout(done, pause))
      }
    } catch {} finally { await handle.close() }
  }
  return true
}

export function main(args) {
  const data = args[0] ?? path.dirname(fileURLToPath(import.meta.url)), projects = path.join(path.dirname(data), 'projects')
  const dirs = appFolders().map(a => path.join(a, 'claude-code-sessions'))
  let rows = [], found = {}, sessions = new Map(), titles = new Map(), lookedAtAll = 0, lookedAt = 0, timer = null, sent = ''
  const places = new Map(), ends = new Map() // transcript id -> its file; file -> { size, last }
  let pointed = null, isCounting = false, told = '', savedAt = Date.now(), isSaved = true
  const saved = path.join(data, 'stats', 'spent.json'), counted = new Map() // transcript id -> what count() knows
  try { for (const [id, o] of JSON.parse(fs.readFileSync(saved, 'utf8'))) counted.set(id, unpack(o)) } catch {}

  const say = o => process.stdout.write(JSON.stringify(o) + '\n')
  const findTranscript = id => {
    let best = null, names = []
    try { names = fs.readdirSync(projects) } catch {}
    for (const n of names) {
      const file = path.join(projects, n, id + '.jsonl'), time = timeOf(file)
      if (time > (best?.time ?? 0)) best = { file, time }
    }
    return best?.file ?? null
  }
  const placeOf = id => {
    if (!places.get(id)) places.set(id, findTranscript(id))
    return places.get(id)
  }
  const lastOf = id => {
    const file = placeOf(id)
    if (!file) return null
    try {
      const { size, mtimeMs } = fs.statSync(file)
      if (ends.get(file)?.size !== size) ends.set(file, { size, last: readEnd(file, size) })
      const { last } = ends.get(file)
      return last && { ...last, writtenAt: mtimeMs }
    } catch { places.delete(id); return null }
  }
  const lookAtAll = now => {
    sessions = readSessions(dirs, sessions)
    titles = byTitle(sessions.values())
    lookedAtAll = now
    places.clear() // a chat can move to another project folder
  }
  // Between two looks at the whole list only the chats on the screen are read again.
  const refresh = chats => {
    let isNew = false
    for (const s of chats) {
      const time = timeOf(s.file)
      if (!time || time === s.time) continue
      const next = readSession(s.file, time)
      if (next) { sessions.set(s.file, next); isNew = true }
    }
    if (isNew) titles = byTitle(sessions.values())
    return isNew
  }

  const look = () => {
    timer = null
    if (!rows.length) return
    const now = lookedAt = Date.now()
    if (now - lookedAtAll > LOOK_AT_ALL) lookAtAll(now)
    found = findChats(rows, titles)
    if (refresh(Object.values(found))) found = findChats(rows, titles)
    if (Object.keys(found).length < rows.length && now - lookedAtAll > LOOK_FOR_NEW) { lookAtAll(now); found = findChats(rows, titles) }
    const rates = readJson(path.join(data, 'rates.json')), out = {}
    for (const [key, s] of Object.entries(found)) {
      const last = s.chat && lastOf(s.chat)
      if (!last) continue
      const { coldAt, isReady } = cooling(last, readJson(path.join(data, 'chats', s.chat + '.json')), now)
      // If the app was closed in the middle of the work, nobody removed the mark.
      const isBusy = s.busySince > 0 && now - Math.max(s.busySince, last.writtenAt) < HOUR
      const cut = !isBusy && last.cut && now - last.cut.t < REMIND ? last.cut : null
      out[key] = { tokens: last.tokens, usedAt: last.t, coldAt, lives: last.ttl, isReady, isBusy, cut: cut?.t ?? 0, isLimit: cut?.isLimit ?? false, ...shares(last.tokens, last.model ?? s.model, rates) }
    }
    const text = JSON.stringify(out)
    if (text !== sent) { sent = text; say({ rows: out }) }
    tellAbout()
    if (!isSaved && now - savedAt > SAVE) save()
  }
  const lookSoon = () => { timer ??= setTimeout(look, Math.max(10, PAUSE - (Date.now() - lookedAt))) }

  // The spending of the chat under the mouse, brought up to date while the mouse stays there. While there is none, the
  // chats on the screen are counted ahead of time, so that the numbers are ready.
  const filesOf = id => {
    const file = placeOf(id)
    return file ? [file, ...listFiles(path.join(path.dirname(file), id), /\.jsonl$/)] : []
  }
  const ahead = new Set() // counted since the start
  const tellAbout = async () => {
    if (isCounting) return
    const key = pointed, s = key === null ? Object.values(found).find(c => c.chat && !ahead.has(c.chat)) : found[key]
    if (!s?.chat) return
    isCounting = true
    try {
      const had = counted.get(s.chat) ?? nothing()
      counted.delete(s.chat) // the last used go to the end
      counted.set(s.chat, had)
      if (counted.size > KEPT) counted.delete(counted.keys().next().value)
      const before = JSON.stringify(had.files)
      const isDone = await count(filesOf(s.chat), had, s.begin, () => pointed === key, key === null ? PAUSE_BEHIND : 0)
      if (JSON.stringify(had.files) !== before) isSaved = false
      if (!isDone) return
      ahead.add(s.chat)
      if (key === null) return
      const t = spent(had, s.begin), about = { key, requests: t.requests, messages: t.messages, tokens: t.in + t.out + t.read + t.write, cost: t.cost, kwh: t.kwh }
      const text = JSON.stringify(about)
      if (pointed === key && text !== told) { told = text; say({ about }) }
    } finally {
      isCounting = false
      if (pointed !== key || key === null) setTimeout(tellAbout, 0)
    }
  }
  const save = () => {
    savedAt = Date.now()
    isSaved = true
    try { fs.mkdirSync(path.dirname(saved), { recursive: true }); writeAtomic(saved, JSON.stringify([...counted].map(([id, had]) => [id, pack(had)]))) } catch {}
  }

  // Windows tells when files change. If it does not, the timer below still looks once a second.
  for (const dir of [projects, path.join(data, 'chats'), ...dirs]) {
    try { fs.watch(dir, { recursive: true }, lookSoon).on('error', () => {}) } catch {}
  }
  readline.createInterface({ input: process.stdin }).on('line', line => {
    let given
    try { given = JSON.parse(line) } catch { return }
    if (Array.isArray(given)) { rows = given; look(); return }
    pointed = given?.about ?? null
    told = ''
    tellAbout()
  }).on('close', () => { if (!isSaved) save(); process.exit(0) })
  setInterval(lookSoon, LOOK)
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) main(process.argv.slice(2))
