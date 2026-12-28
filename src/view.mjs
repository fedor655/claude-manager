// Prepares everything the window shows: settings, limits, waiting chats, what this PC spent and past weeks.
// Prints one JSON per line: first what is already counted, then fresh data after reading the transcripts.
import crypto from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'
import readline from 'node:readline'
import { fileURLToPath } from 'node:url'
import { cleanConfig, cleanReading, LENGTH_MS, WINDOWS, windowState } from './policy.mjs'
import { by, energy, KEEP_DAYS, sum, update, writeAtomic } from './usage.mjs'
import { newChat, priceOf, rates, readChats } from './chats.mjs'
import * as journal from './journal.mjs'
import { epochs, learn, localShare, pace, percents, RESET, weekHistory } from './share.mjs'

const DAY = 86400e3, WEEK = LENGTH_MS.seven_day
const WEEKS_SHOWN = 12
const LOOK = 3000, LOOK_ANYWAY = 15_000, LOOK_AT_ALL = 60_000 // while the window is open: if something has changed, even if not, and at every file
const readJson = f => { try { return JSON.parse(fs.readFileSync(f, 'utf8').replace(/^\uFEFF/, '')) } catch { return null } }

// Percentages over time: the mod's marks and recent readings, and the history kept by the Claude app itself.
export function readSamples(data, appDirs) {
  const out = []
  for (const m of readJson(path.join(data, 'marks.json')) ?? []) {
    if (!Array.isArray(m)) continue
    const s = { t: m[0], begins: {} }
    WINDOWS.forEach((w, i) => { s[w] = m[1 + 2 * i]; if (typeof m[2 + 2 * i] === 'number') s.begins[w] = m[2 + 2 * i] - LENGTH_MS[w] })
    out.push(s)
  }
  for (const r of readJson(path.join(data, 'recent.json')) ?? []) {
    if (Array.isArray(r)) out.push({ t: r[0], five_hour: r[1], seven_day: r[2], seven_day_fable: r[3] })
  }
  for (const dir of appDirs) {
    const list = readJson(path.join(dir, 'plan-usage-history.json'))?.samples
    if (!Array.isArray(list) || !list.length) continue
    const org = list.at(-1).org
    for (const s of list) if (s.org === org) out.push({ t: s.t, five_hour: s.u?.fh, seven_day: s.u?.sd })
  }
  return out.filter(s => Number.isFinite(s.t)).sort((a, b) => a.t - b.t)
}

// Readings that came late: from a slow reply, or from a chat that was silent for hours and still had its old percentages.
// Such a reading looks like an early reset, but a moment later the percentage is back where it was. Taken for a reset,
// everything spent before would be counted again, and as spent by other devices.
const BACK = 30 * 60e3
export function dropLate(samples) {
  for (const w of WINDOWS) {
    let prev = null
    samples.forEach((s, i) => {
      if (typeof s[w] !== 'number') return
      const isSame = x => prev.begin === undefined || x.begins[w] === undefined || x.begins[w] === prev.begin
      if (prev && s[w] < prev.v - RESET && isSame(s)) {
        for (let k = i + 1; k < samples.length && samples[k].t - s.t <= BACK && isSame(samples[k]); k++) if (samples[k][w] >= prev.v - RESET) { delete s[w]; return }
      }
      prev = { v: s[w], begin: s.begins[w] }
    })
  }
  return samples
}

// Adds the latest reading and joins what was saved at the same moment. Only that reading and the marks know when
// a window started, so the others learn it from them.
export function complete(samples, reading) {
  const latest = WINDOWS.filter(w => reading?.[w]).map(w => {
    const { used, resetsAt, time } = reading[w]
    return { t: time, [w]: used, begins: resetsAt ? { [w]: resetsAt - LENGTH_MS[w] } : {} }
  })
  const out = []
  for (const s of [...samples, ...latest].sort((a, b) => a.t - b.t)) {
    if (out.at(-1)?.t !== s.t) out.push({ t: s.t, begins: {} })
    Object.assign(out.at(-1).begins, s.begins)
    for (const w of WINDOWS) if (typeof s[w] === 'number') out.at(-1)[w] = s[w]
  }
  for (const w of WINDOWS) {
    const begins = [...new Set(out.map(s => s.begins[w]).filter(Number.isFinite))].sort((a, b) => a - b)
    for (const s of out) {
      const begin = begins.findLast(b => b <= s.t)
      if (begin !== undefined && s.t < begin + LENGTH_MS[w]) s.begins[w] ??= begin
    }
  }
  return dropLate(out)
}

export function readWaiting(data, titles, now) {
  const dir = path.join(data, 'waiting')
  let names = []
  try { names = fs.readdirSync(dir).filter(n => n.endsWith('.json')) } catch {}
  const out = []
  for (const n of names) {
    const w = readJson(path.join(dir, n))
    // A waiting chat refreshes its mark every 10 to 30 seconds. An old mark means the chat was closed.
    if (w && now - w.time < 90e3) out.push({ title: titles[n.slice(0, -5)] ?? null, text: w.text, until: w.until })
  }
  return out
}

// Chats that have the mod report every minute. They supply the percentages for everyone and know their own cache.
export function readReports(data, now) {
  const dir = path.join(data, 'chats')
  let names = []
  try { names = fs.readdirSync(dir).filter(n => n.endsWith('.json')) } catch {}
  const all = names.map(n => [n.slice(0, -5), readJson(path.join(dir, n))])
  return Object.fromEntries(all.filter(([, r]) => now - (r?.time ?? 0) < 180e3))
}

// What this PC spent in a period: numbers and the most expensive chats. Events are sorted by time.
// devices: other devices of the account, from the journal. Of them only the numbers are known.
function summary(events, titles, from, to = Infinity, devices = []) {
  const first = t => { let a = 0, b = events.length; while (a < b) { const m = (a + b) >> 1; if (events[m].t < t) a = m + 1; else b = m } return a }
  const part = events.slice(first(from), first(to))
  const chats = new Map()
  for (const c of by(part, 'sid', from, to)) {
    const title = titles[c.key] ?? null
    const had = chats.get(title)
    if (had) { had.cost += c.cost; had.requests += c.requests; had.messages += c.messages }
    else chats.set(title, { title, cost: c.cost, requests: c.requests, messages: c.messages })
  }
  const theirs = devices.length ? { devices: Object.fromEntries(devices.map(d => [d.id, journal.totals(d.rows, from, to)])) } : {}
  return { ...sum(part, from, to), chats: [...chats.values()].filter(c => c.requests).sort((a, b) => b.cost - a.cost).slice(0, 6), ...theirs }
}

// Weeks saved by earlier versions have tokens, but no electricity.
function withEnergy(week) {
  const add = x => (x?.stats && x.stats.kwh === undefined ? { ...x, stats: { ...x.stats, kwh: energy(x.stats) } } : x)
  return { ...add(week), days: (week.days ?? []).map(add) }
}

export function build({ data, config, reading, samples: saved, events, titles, transcripts = null, archive = {}, now, memory = {}, book = null }) {
  const samples = memory.samples = complete(saved, reading)
  const midnight = new Date(now); midnight.setHours(0, 0, 0, 0)
  const periods = { today: { from: +midnight }, month: { from: now - 30 * DAY } }

  // The next weekly reset. Past weeks are counted back from it.
  let anchor = reading?.seven_day?.resetsAt ?? null
  while (anchor && anchor <= now) anchor += WEEK
  // The price of a percent takes the longest to work out and hardly changes.
  if (memory.anchor !== anchor || !(now - memory.pricedAt < 60e3)) Object.assign(memory, { anchor, pricedAt: now, parts: anchor ? learn(epochs(events, samples, anchor), book?.devices ?? []) : null })
  const { parts } = memory, devices = book?.devices ?? []
  if (book) journal.weigh(book, parts, now)

  const limits = {}
  for (const w of WINDOWS) {
    const s = windowState(reading, w, now)
    const from = (s.resetsAt ?? now) - LENGTH_MS[w]
    if (w !== 'seven_day_fable') periods[w] = { from }
    const list = parts && percents(events, parts, w), more = Object.fromEntries(devices.map(d => [d.id, d.lists[w]]))
    let local = null, theirs = {}
    if (list && s.known && s.resetsAt) {
      const own = Object.entries({ local: list, ...more }).map(([k, l]) => [k, localShare(l, samples, w, from, s.time)]), all = own.reduce((a, [, v]) => a + v, 0)
      const shares = Object.fromEntries(own.map(([k, v]) => [k, all > s.used ? v * s.used / all : v])) // an estimate never exceeds what the account reported
      ;({ local, ...theirs } = shares)
    }
    limits[w] = { known: s.known, used: s.used, resetsAt: s.resetsAt, time: s.time ?? null, local, ...(devices.length ? { devices: theirs } : {}), ...pace({ list, samples, w, anchor, now, more }) }
    for (const b of limits[w].bars) b.stats = summary(events, titles, b.from, b.to, devices)
  }
  // The app was asked and did not mention Fable: this plan has no separate Fable limit.
  limits.seven_day_fable.isAbsent = !reading?.seven_day_fable && (reading?.asked ?? 0) > 0
  for (const p of Object.values(periods)) Object.assign(p, summary(events, titles, p.from, Infinity, devices))

  // Weeks that are still fully counted are worked out again. Older ones come from the archive.
  const weeks = Object.fromEntries(Object.entries(archive).map(([from, w]) => [from, withEnergy(w)]))
  const list = parts && percents(events, parts, 'seven_day'), more = Object.fromEntries(devices.map(d => [d.id, d.lists.seven_day]))
  for (let from = anchor - WEEK; list && from >= now - KEEP_DAYS * DAY; from -= WEEK) {
    const to = from + WEEK, isNow = to > now
    if (!isNow && !samples.some(s => typeof s.seven_day === 'number' && s.t > from && s.t <= to)) continue
    const week = weekHistory({ list, samples, from, to, now, used: isNow ? limits.seven_day.used : null, usedAt: limits.seven_day.time, more })
    for (const d of week.days) if (!d.isFuture) d.stats = summary(events, titles, d.from, d.to, devices)
    weeks[from] = { ...week, isNow, stats: summary(events, titles, from, to, devices) }
  }

  // null: the transcripts have not been looked at yet.
  const reports = readReports(data, now)
  const chats = transcripts && readChats({ transcripts, reports, titles, now, ends: (memory.ends ??= new Map()) }).map(c => ({ ...c, ...priceOf(c, parts, now) }))
  return {
    now, config, connected: Object.keys(reports).length, limits, periods,
    weeks: Object.values(weeks).sort((a, b) => a.from - b.from), waiting: readWaiting(data, titles, now),
    chats: chats && { list: chats, start: newChat(events, parts) },
    rates: chats && rates(chats.map(c => c.model), parts, now),
  }
}

export function appFolders() {
  const out = []
  const root = path.join(process.env.LOCALAPPDATA ?? '', 'Claude-Data')
  try { for (const n of fs.readdirSync(root)) out.push(path.join(root, n)) } catch {}
  if (process.env.APPDATA) out.push(path.join(process.env.APPDATA, 'Claude'))
  return out.filter(d => fs.existsSync(path.join(d, 'plan-usage-history.json')) || fs.existsSync(path.join(d, 'local-agent-mode-sessions')))
}

// Tells the journals of different accounts apart without giving the account away.
function accountOf(dirs) {
  const org = dirs.map(d => readJson(path.join(d, 'plan-usage-history.json'))?.samples?.at(-1)).filter(s => s?.org).sort((a, b) => a.t - b.t).at(-1)?.org
  return org ? crypto.createHash('sha256').update('claude-manager ' + org).digest('hex').slice(0, 8) : null
}

// A chat can be closed in the middle of a pause or a write. This removes what it left behind.
export function sweep(data, now) {
  for (const dir of [data, path.join(data, 'waiting'), path.join(data, 'chats')]) {
    let names = []
    try { names = fs.readdirSync(dir) } catch {}
    for (const n of names) {
      const isLeft = n.endsWith('.tmp') || (dir !== data && n.endsWith('.json'))
      const f = path.join(dir, n)
      try { if (isLeft && now - fs.statSync(f).mtimeMs > 3600e3) fs.unlinkSync(f) } catch {}
    }
  }
}

// Finished weeks are kept forever: transcripts and the app's history are deleted over time.
export function saveArchive(file, old, weeks) {
  const next = JSON.stringify(Object.fromEntries(weeks.filter(w => !w.isNow).map(w => [w.from, w])))
  if (next !== JSON.stringify(old)) writeAtomic(file, next)
}

export function main(args) {
  const data = args.find(a => !a.startsWith('--')) ?? path.dirname(fileURLToPath(import.meta.url))
  const claude = path.dirname(data), apps = appFolders(), file = path.join(data, 'stats', 'weeks.json')
  const roots = [path.join(claude, 'projects'), ...apps.map(a => path.join(a, 'local-agent-mode-sessions'))]
  const counted = {}, worked = {}, noted = {} // kept between two looks
  const print = (cachedOnly, changed = null, isSilent = false) => {
    const now = Date.now()
    try { fs.writeFileSync(path.join(data, 'wanted'), '') } catch {} // asks chats with the mod for fresh percentages
    const { events, titles, transcripts } = update({ roots, dir: path.join(data, 'stats'), now, cachedOnly, memory: counted, changed })
    const config = cleanConfig(readJson(path.join(data, 'config.json')))
    const reading = cleanReading(readJson(path.join(data, 'limits.json')))
    const archive = readJson(file) ?? {}
    const book = journal.open({ data, config, account: accountOf(apps), now, memory: noted })
    const { rates: prices, ...view } = build({ data, config, reading, samples: readSamples(data, apps), events, titles, transcripts, archive, now, memory: cachedOnly ? {} : worked, book })
    if (!cachedOnly) {
      saveArchive(file, archive, view.weeks)
      const settings = `${config.shared}|${config.device}|${config.lang}` // a change of these is not put off
      if (!(now - noted.writtenAt < journal.EVERY) || noted.settings !== settings) {
        const isAll = !isSilent && !noted.writtenAt || !book.rows.length
        Object.assign(noted, { writtenAt: now, settings })
        journal.write(book, { ...worked, events, titles, now, isAll })
        journal.publish(book, { lang: config.lang, now, isAll })
      }
    }
    if (prices) try { writeAtomic(path.join(data, 'rates.json'), JSON.stringify(prices)) } catch {} // for the mod
    if (isSilent) return
    // The months hardly change from one look to the next.
    const seen = `${noted.writtenAt}|${book.devices.map(d => d.seenAt)}`
    if (noted.seen !== seen) Object.assign(noted, { seen, months: journal.byMonth(book, now, month => journal.chatsIn(book, month)).slice(-WEEKS_SHOWN) })
    process.stdout.write(JSON.stringify({
      ...view, weeks: view.weeks.slice(-WEEKS_SHOWN), months: noted.months, isFresh: !cachedOnly,
      journal: { folder: book.folder, name: book.name, since: book.rows[0]?.hour ?? null, isLost: book.isLost },
      devices: book.devices.map(({ id, name, seenAt }) => ({ id, name, seenAt })),
    }) + '\n')
  }
  if (args.includes('--journal')) return print(false, null, true) // from a chat with the mod, while no window is open
  if (!args.includes('--fresh')) { sweep(data, Date.now()); print(true) }
  print(false)
  if (args.includes('--watch')) watch(roots, data, print)
}

// Goes on for as long as the window is open and prints again soon after something has changed.
// The window writes "pause" when it is minimized and "go" when it is back.
function watch(roots, data, print) {
  const changed = new Set(), timeOf = f => { try { return fs.statSync(f).mtimeMs } catch { return 0 } }
  const stateOf = () => ['limits.json', 'recent.json', 'marks.json', 'config.json', 'waiting'].map(f => timeOf(path.join(data, f))).join()
  let isBlind = false // Windows does not tell about changes, so every look is at all files
  let isPaused = false, printedAt = Date.now(), allAt = printedAt, state = stateOf()
  for (const root of roots) {
    if (!fs.existsSync(root)) continue
    try {
      fs.watch(root, { recursive: true }, (_, name) => { if (!name) allAt = 0; else if (name.endsWith('.jsonl')) changed.add(path.join(root, name)) }).on('error', () => { isBlind = true })
    } catch { isBlind = true }
  }
  const look = () => {
    const now = Date.now(), next = stateOf(), isAll = isBlind || now - allAt > LOOK_AT_ALL
    if (isPaused || !changed.size && next === state && now - printedAt < LOOK_ANYWAY) return
    const files = isAll ? null : [...changed]
    changed.clear()
    state = next
    printedAt = now
    if (isAll) allAt = now
    print(false, files)
  }
  setInterval(look, LOOK)
  readline.createInterface({ input: process.stdin }).on('line', line => {
    isPaused = line === 'pause'
    if (!isPaused) look()
  }).on('close', () => process.exit(0))
}
