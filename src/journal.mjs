// The journal: what each device of the account spent, hour by hour, kept for good. Transcripts and percentages are gone after
// about a month, the journal stays. It goes on while the window or at least one chat with the mod is open.
// In the folder "journal/data", and in the shared folder if one is chosen:
//   a1b2c3d4 2026-12.tsv        what the device spent and how much the limits of the account grew, one file a month
//   a1b2c3d4.json               the device as it is now: its name and what a percent costs by its reckoning
//   a1b2c3d4 2026-12 chats.tsv  the chats behind it, with their titles. Never in the shared folder
// In the folder "journal", for people: Journal 2026-12.csv, Totals by month.csv, all devices together.
// Every device writes only its own files, so they cannot collide. Titles and texts never get into the shared folder.
import crypto from 'node:crypto'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { WINDOWS } from './policy.mjs'
import { hourly, measured, percents, report } from './share.mjs'
import { cost, energy, KEEP_DAYS, writeAtomic } from './usage.mjs'

const MINUTE = 60e3, HOUR = 60 * MINUTE, DAY = 24 * HOUR
export const EVERY = 5 * MINUTE // how often it is written while something is going on
const SETTLED = DAY // the growth of older hours is not worked out again: by then most of the readings are gone
const SPREAD = 6 // points for each hour of another device
const TOP = 3 // chats and models that are named for an hour
const MONTH_FILE = /^([0-9a-f]{8}) (\d{4}-\d{2})\.tsv$/

const readText = f => { try { return fs.readFileSync(f, 'utf8') } catch { return null } }
const readJson = f => { try { return JSON.parse(readText(f)) } catch { return null } }
const num = v => (Number.isFinite(+v) && +v > 0 ? +v : 0)
const round = (v, digits) => +v.toFixed(digits)
// Map.groupBy is missing before Node 21.
const group = (list, key) => { const m = new Map(); for (const x of list) { const k = key(x); if (m.has(k)) m.get(k).push(x); else m.set(k, [x]) } return m }
const monthOf = t => { const d = new Date(t); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}` }

// --- One line of a file ---
// u: hour, model, requests, messages, tokens in, out, read, written for 5 minutes and for an hour, dollars, percent of each limit
// a: hour, how much each limit of the account grew, by all devices together, and 1 if there were hardly any readings

const USED = ['requests', 'messages', 'in', 'out', 'read', 'w5', 'w1h', 'cost', ...WINDOWS]
export const encodeRow = r => (r.model === undefined
  ? ['a', new Date(r.hour).toISOString().slice(0, 16), ...WINDOWS.map(w => (r[w] === null ? '' : round(r[w], 2))), r.isRough ? 1 : 0]
  : ['u', new Date(r.hour).toISOString().slice(0, 16), r.model, ...USED.map(k => round(r[k], 4))]).join('\t')

// Files of other devices come from outside, so nothing in them is taken for granted.
export function decodeRow(line) {
  const a = line.split('\t'), hour = Date.parse(a[1] + 'Z')
  if (!Number.isFinite(hour) || hour % HOUR) return null
  if (a[0] === 'a' && a.length === 3 + WINDOWS.length) return { hour, ...Object.fromEntries(WINDOWS.map((w, i) => [w, a[2 + i] === '' ? null : num(a[2 + i])])), isRough: a.at(-1) === '1' }
  if (a[0] === 'u' && a.length === 3 + USED.length) return { hour, model: a[2].slice(0, 80), ...Object.fromEntries(USED.map((k, i) => [k, num(a[3 + i])])) }
  return null
}
const keyOf = r => (r.model === undefined ? 'a' : 'u' + r.model) + r.hour

// --- What this device writes ---

// This device's lines from its own requests and readings. Percent: null until the limits are calibrated.
export function linesOf({ events, parts, samples, anchor, lists = {}, from = 0 }) {
  const rows = new Map(), at = t => Math.floor(t / HOUR) * HOUR
  const row = (t, model) => {
    const k = at(t) + model
    if (!rows.has(k)) rows.set(k, { hour: at(t), model, ...Object.fromEntries(USED.map(k => [k, 0])) })
    return rows.get(k)
  }
  const recent = events.filter(e => e.t >= from)
  for (const e of recent) {
    const r = row(e.t, e.model)
    if (e.kind === 'm') { r.messages++; continue }
    r.requests++
    for (const k of ['in', 'out', 'read', 'w5', 'w1h']) r[k] += e[k]
    r.cost += cost(e)
  }
  const growth = new Map()
  for (const w of WINDOWS) {
    const own = parts ? percents(events, parts, w) : null
    for (const c of own ?? []) if (c.t >= from) row(c.t, c.model)[w] += c.percent
    for (const b of parts ? hourly({ lists: { local: own ?? [], ...lists[w] }, samples, w, anchor }) : []) {
      if (b.from < at(from)) continue
      if (!growth.has(b.from)) growth.set(b.from, { hour: b.from, ...Object.fromEntries(WINDOWS.map(w => [w, null])), isRough: b.unsure > b.total / 2 })
      growth.get(b.from)[w] = b.total
    }
  }
  return [...rows.values(), ...growth.values()]
}

// The chats of each hour, for this device only: [{ hour, title, requests, cost }].
export function chatsOf(events, titles, from = 0) {
  const rows = new Map()
  for (const e of events) {
    if (e.t < from || e.kind !== 'q') continue
    const hour = Math.floor(e.t / HOUR) * HOUR, title = String(titles[e.sid] ?? '').replace(/\s+/g, ' ').trim(), k = hour + title
    if (!rows.has(k)) rows.set(k, { hour, title, requests: 0, cost: 0 })
    rows.get(k).requests++
    rows.get(k).cost += cost(e)
  }
  return [...rows.values()]
}

// What was written before and what is known now. A line never loses anything: transcripts and readings disappear with time.
export function join(old, fresh, now) {
  const out = new Map(old.map(r => [keyOf(r), r]))
  for (const r of fresh) {
    const had = out.get(keyOf(r))
    if (!had || (r.model === undefined ? now - r.hour < SETTLED : r.out >= had.out && r.messages >= had.messages)) out.set(keyOf(r), r)
  }
  const name = r => (r.model === undefined ? '' : ' ' + r.model)
  return [...out.values()].sort((a, b) => a.hour - b.hour || (name(a) < name(b) ? -1 : 1))
}

// --- Devices ---

// Who this is. A copy of the folder on another PC becomes a device of its own.
function identity(dir) {
  const file = path.join(dir, 'device.json'), saved = readJson(file), host = os.hostname()
  if (/^[0-9a-f]{8}$/.test(saved?.id ?? '') && saved.host === host) return saved.id
  const id = crypto.randomBytes(4).toString('hex')
  writeAtomic(file, JSON.stringify({ id, host }))
  return id
}

const cleanName = v => String(v ?? '').replace(/[\u0000-\u001f]/g, ' ').trim().slice(0, 40)

function readRows(dir, id, cache) {
  const out = []
  let names = []
  try { names = fs.readdirSync(dir) } catch {}
  for (const n of names) if (MONTH_FILE.exec(n)?.[1] === id) for (const r of cached(path.join(dir, n), cache, decodeRow)) out.push(r)
  return out
}

// Its spending as points in time, so that it can be counted like the requests of this PC.
export function pointsOf(rows, seenAt) {
  const lists = Object.fromEntries(WINDOWS.map(w => [w, []]))
  for (const r of [...rows].sort((a, b) => a.hour - b.hour)) {
    if (r.model === undefined) continue
    const long = Math.min(HOUR, Math.max(MINUTE, seenAt - r.hour)) // the last hour is not over yet
    for (const w of WINDOWS) for (let i = 0; r[w] > 0 && i < SPREAD; i++) lists[w].push({ t: r.hour + (i + 0.5) * long / SPREAD, percent: r[w] / SPREAD })
  }
  for (const w of WINDOWS) lists[w].sort((a, b) => a.t - b.t)
  return lists
}

// Everything the other parts need: this device and the others that share the folder. memory: an object to keep between calls.
export function open({ data, config, account = null, now, memory = {} }) {
  const folder = path.join(data, 'journal'), dir = path.join(folder, 'data'), cache = (memory.cache ??= new Map())
  fs.mkdirSync(dir, { recursive: true })
  memory.id ??= identity(dir)
  const id = memory.id, shared = config.shared && fs.existsSync(config.shared) ? config.shared : null
  const devices = []
  let names = []
  if (shared) try { names = fs.readdirSync(shared) } catch {}
  for (const n of names) {
    const other = /^([0-9a-f]{8})\.json$/.exec(n)?.[1]
    if (!other || other === id) continue
    const s = readJson(path.join(shared, n))
    if (!s || s.id !== other || !Number.isFinite(s.time)) continue
    if (s.account && account && s.account !== account) continue // another account, its spending does not count here
    const rows = readRows(shared, other, cache)
    devices.push({ id: other, name: cleanName(s.name) || other, seenAt: Math.min(s.time, now), parts: s.parts, rows })
  }
  devices.sort((a, b) => a.id.localeCompare(b.id))
  const own = cleanName(config.device) || cleanName(os.hostname())
  return { folder, dir, shared, isLost: Boolean(config.shared) && !shared, id, name: own, account, devices, rows: readRows(dir, id, cache), cache }
}

// The spending of the last weeks in percent, for all devices by the same measure: the best one that any of them has found.
export function weigh(journal, parts, now) {
  const since = now - KEEP_DAYS * DAY
  for (const d of [journal, ...journal.devices]) d.rows = measured(d.rows, parts, since)
  for (const d of journal.devices) d.lists = pointsOf(d.rows.filter(r => r.hour > since), d.seenAt)
}

// Writes what is new. isAll: goes through everything that is still known, otherwise only the last two days.
export function write(journal, { events, titles, parts, samples, anchor, now, isAll }) {
  const { dir, shared, id, cache } = journal, from = isAll ? 0 : Math.floor((now - 2 * DAY) / HOUR) * HOUR
  const lists = Object.fromEntries(WINDOWS.map(w => [w, Object.fromEntries(journal.devices.map(d => [d.id, d.lists[w]]))]))
  const rows = join(journal.rows, linesOf({ events, parts, samples, anchor, lists, from }), now)
  journal.rows = rows
  const months = group(rows, r => monthOf(r.hour))
  for (const [month, list] of months) {
    if (list.at(-1).hour < from) continue
    put(path.join(dir, `${id} ${month}.tsv`), list.map(encodeRow).join('\n') + '\n', cache)
  }
  // The chats: a finished month is only read again when its requests are.
  const chats = group(chatsOf(events, titles, from), r => monthOf(r.hour))
  for (const [month, list] of chats) {
    const file = path.join(dir, `${id} ${month} chats.tsv`), all = new Map(readChats(file, cache).map(r => [r.hour + r.title, r]))
    for (const r of list) if (!(all.get(r.hour + r.title)?.cost > r.cost)) all.set(r.hour + r.title, r)
    put(file, [...all.values()].sort((a, b) => a.hour - b.hour || b.cost - a.cost).map(r => [new Date(r.hour).toISOString().slice(0, 16), r.requests, round(r.cost, 4), r.title].join('\t')).join('\n') + '\n', cache)
  }
  if (shared) {
    for (const n of fs.readdirSync(dir)) if (MONTH_FILE.exec(n)?.[1] === id) put(path.join(shared, n), readText(path.join(dir, n)) ?? '', cache)
    put(path.join(shared, id + '.json'), JSON.stringify({ id, name: journal.name, time: now, account: journal.account, parts: parts && report(parts) }), cache)
  }
  try { fs.writeFileSync(path.join(journal.folder, 'at'), '') } catch {} // tells chats with the mod that somebody takes care of it
}

// Replaces a file only if it is different. A failure is not a problem: the next time is in a few minutes.
function put(file, text, cache) {
  const known = 'text ' + file, hash = crypto.createHash('sha1').update(text).digest('hex')
  if (cache.get(known) === hash && fs.existsSync(file)) return
  try {
    if (readText(file) !== text) writeAtomic(file, text)
    cache.set(known, hash)
  } catch {}
}

// Reads a file again only if it has changed.
function cached(file, cache, parse) {
  try {
    const { size, mtimeMs } = fs.statSync(file), had = cache.get(file)
    if (had?.size !== size || had.mtimeMs !== mtimeMs) cache.set(file, { size, mtimeMs, rows: fs.readFileSync(file, 'utf8').split('\n').map(l => l && parse(l)).filter(Boolean) })
    return cache.get(file).rows
  } catch { return [] } // not there yet, being replaced or not downloaded: it will be there next time
}

const readChats = (file, cache) => cached(file, cache, l => {
  const [at, requests, cost, ...title] = l.split('\t'), hour = Date.parse(at + 'Z')
  return Number.isFinite(hour) ? { hour, requests: num(requests), cost: num(cost), title: title.join(' ') } : null
})
export const chatsIn = (journal, month) => readChats(path.join(journal.dir, `${journal.id} ${month} chats.tsv`), journal.cache)

// --- What it says ---

const ZERO = () => ({ requests: 0, messages: 0, in: 0, out: 0, read: 0, write: 0, cost: 0, kwh: 0 })
// Lines of a device in a period -> the same numbers as sum() in usage.mjs. An hour counts where its middle is.
export function totals(rows, from, to = Infinity) {
  const s = ZERO()
  for (const r of rows) {
    if (r.model === undefined || r.hour + HOUR / 2 < from || r.hour + HOUR / 2 >= to) continue
    for (const k of ['requests', 'messages', 'in', 'out', 'read', 'cost']) s[k] += r[k]
    s.write += r.w5 + r.w1h
  }
  s.kwh = energy(s)
  return s
}

const zeros = () => Object.fromEntries(WINDOWS.map(w => [w, 0]))
const add = (list, f) => list.reduce((a, x) => a + f(x), 0)

// Every hour with what each device spent and what is left for everybody else, in percent of each limit:
// [{ hour, by: { device: { five_hour, seven_day, seven_day_fable } }, others: the same, null if nobody had readings }].
// If several devices have watched the account in that hour, one that had enough readings counts, first of all this one.
export function hours(journal) {
  const all = new Map(), at = hour => { if (!all.has(hour)) all.set(hour, { hour, by: {}, growth: null, others: zeros() }); return all.get(hour) }
  for (const { id, rows } of [journal, ...journal.devices]) for (const r of rows) {
    const h = at(r.hour)
    if (r.model === undefined) { if (!h.growth || h.growth.isRough && !r.isRough) h.growth = r } else for (const w of WINDOWS) (h.by[id] ??= zeros())[w] += r[w]
  }
  const list = [...all.values()].sort((a, b) => a.hour - b.hour)
  // Percentages arrive a little later than the requests behind them, so the rest of a single hour jumps around zero. For a month
  // it is right. So the rest of each day goes to the hours that have some, and the days are fitted to the month.
  for (const month of group(list, h => monthOf(h.hour)).values()) for (const w of WINDOWS) {
    const own = h => add(Object.values(h.by), x => x[w]), left = new Map(month.map(h => [h, typeof h.growth?.[w] === 'number' ? h.growth[w] - own(h) : null]))
    const mine = add(month, own), rest = add(month, h => left.get(h) ?? 0), kept = rest < 0 && mine > 0 ? Math.max(0, mine + rest) / mine : 1
    const days = [...group(month, h => new Date(h.hour).toDateString()).values()].map(d => ({ d, rest: Math.max(0, add(d, h => left.get(h) ?? 0)), some: add(d, h => Math.max(0, left.get(h) ?? 0)) }))
    const fit = Math.min(1, Math.max(0, rest) / (add(days, x => x.rest) || 1))
    for (const { d, rest, some } of days) for (const h of d) {
      h.others[w] = left.get(h) === null ? null : some ? Math.max(0, left.get(h)) * rest / some * fit : 0
      for (const x of Object.values(h.by)) x[w] *= kept
    }
  }
  return list
}

// Months for the chart: percent of the weekly limit by device, 100 is one whole weekly limit.
export function byMonth(journal, now, chats = () => []) {
  return [...group(hours(journal), h => monthOf(h.hour))].map(([month, list]) => {
    const [y, m] = month.split('-').map(Number), from = +new Date(y, m - 1, 1), to = +new Date(y, m, 1), share = id => add(list, h => h.by[id]?.seven_day ?? 0)
    const local = share(journal.id), devices = Object.fromEntries(journal.devices.map(d => [d.id, share(d.id)])), others = add(list, h => h.others.seven_day ?? 0)
    const titles = new Map()
    for (const c of chats(month)) { const t = titles.get(c.title) ?? { title: c.title || null, cost: 0, requests: 0 }; t.cost += c.cost; t.requests += c.requests; titles.set(c.title, t) }
    return {
      from, to, since: list[0].hour, isNow: to > now, total: local + others + add(Object.values(devices), v => v), local, devices, others,
      stats: { ...totals(journal.rows, from, to), chats: [...titles.values()].sort((a, b) => b.cost - a.cost).slice(0, 6), devices: Object.fromEntries(journal.devices.map(d => [d.id, totals(d.rows, from, to)])) },
    }
  })
}

// --- Files for people ---

const TEXT = {
  en: {
    journal: 'Journal', totals: 'Totals by month', others: 'others', month: d => d.toLocaleDateString('en-US', { month: 'long', year: 'numeric' }), day: d => d.toLocaleDateString('en-US'),
    head: ['Date', 'Hour', 'Who', 'Speed: % of the 5-hour limit in this hour', 'Acceleration: change from the hour before, %', '% of the weekly limit', '% of the weekly Fable limit', 'Messages', 'Requests', 'Tokens', 'Tokens in replies', 'At API prices, $', 'kWh', 'Models', 'Chats'],
    sums: ['Month', 'Who', '% of weekly limits (100 = one whole limit)', 'Part of everything, %', 'Messages', 'Requests', 'Tokens', 'At API prices, $', 'kWh', 'Hours with work', 'Usual speed, % an hour', 'Highest speed, % an hour'],
  },
  ru: {
    journal: 'Журнал', totals: 'Итоги по месяцам', others: 'остальные', month: d => d.toLocaleDateString('ru-RU', { month: 'long', year: 'numeric' }).replace(' г.', ''), day: d => d.toLocaleDateString('ru-RU'),
    head: ['Дата', 'Час', 'Кто', 'Скорость: % лимита 5 часов за этот час', 'Ускорение: разница с прошлым часом, %', '% недельного лимита', '% недельного лимита Fable', 'Сообщений', 'Запросов', 'Токенов', 'Токенов в ответах', 'По ценам API, $', 'кВт·ч', 'Модели', 'Чаты'],
    sums: ['Месяц', 'Кто', '% недельных лимитов (100 = один целый лимит)', 'Доля от всего, %', 'Сообщений', 'Запросов', 'Токенов', 'По ценам API, $', 'кВт·ч', 'Часов с работой', 'Обычная скорость, % в час', 'Самая высокая скорость, % в час'],
  },
}

// Excel expects the separators of the language: a semicolon and a decimal comma for Russian. A cell that begins like a formula
// is only text: titles and names can be anything.
export function csv(table, lang) {
  const isRu = lang === 'ru', cell = v => {
    if (v === null || v === undefined) return ''
    if (typeof v === 'number') return isRu ? String(v).replace('.', ',') : String(v)
    const s = /^[=+\-@\t]/.test(v) ? "'" + v : v
    return /[";,\n]/.test(s) ? `"${s.replaceAll('"', '""')}"` : s
  }
  return '\uFEFF' + table.map(r => r.map(cell).join(isRu ? ';' : ',')).join('\r\n') + '\r\n'
}

const shortModel = m => m.replace(/^claude-/, '').replace(/-(\d+)-(\d+).*$/, ' $1.$2')

export function tables(journal, { lang, chats = () => [], months = null }) {
  const t = TEXT[lang] ?? TEXT.en, out = {}, names = new Map([journal, ...journal.devices].map(d => [d.id, d.name]))
  const every = hours(journal), before = new Map(every.map(h => [h.hour, h])), rowsAt = new Map([journal, ...journal.devices].map(d => [d.id, group(d.rows.filter(r => r.model !== undefined), r => r.hour)]))
  const named = list => { const all = list.reduce((a, x) => a + x.cost, 0); return all ? list.sort((a, b) => b.cost - a.cost).slice(0, TOP).filter(x => x.name && x.cost >= all / 100).map(x => `${x.name} ${Math.round(x.cost / all * 100)}%`).join(', ') : '' }
  const sums = []
  for (const [month, list] of group(every, h => monthOf(h.hour))) {
    const table = [t.head], first = new Date(list[0].hour), byHour = months && !months.has(month) ? null : group(chats(month), c => c.hour)
    for (const h of list) {
      const d = new Date(h.hour), last = before.get(h.hour - HOUR), time = `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`
      const change = (now, then) => round(now - (then ?? 0), 1)
      for (const [id, share] of Object.entries(h.by)) {
        const rows = rowsAt.get(id).get(h.hour), s = totals(rows, 0)
        table.push([t.day(d), time, names.get(id), round(share.five_hour, 1), change(share.five_hour, last?.by[id]?.five_hour), round(share.seven_day, 2), round(share.seven_day_fable, 2),
          s.messages, s.requests, s.in + s.out + s.read + s.write, s.out, round(s.cost, 2), round(s.kwh, 3),
          named(rows.filter(r => r.model).map(r => ({ name: shortModel(r.model), cost: r.cost }))), id === journal.id ? named((byHour?.get(h.hour) ?? []).map(c => ({ name: c.title, cost: c.cost }))) : ''])
      }
      if (h.others.five_hour >= 0.1 || h.others.seven_day >= 0.01) table.push([t.day(d), time, t.others, round(h.others.five_hour ?? 0, 1), change(h.others.five_hour, last?.others.five_hour), round(h.others.seven_day ?? 0, 2), round(h.others.seven_day_fable ?? 0, 2)])
    }
    if (byHour) out[`${t.journal} ${month}.csv`] = csv(table, lang)

    const [m] = byMonth({ ...journal, rows: journal.rows.filter(r => monthOf(r.hour) === month), devices: journal.devices.map(d => ({ ...d, rows: d.rows.filter(r => monthOf(r.hour) === month) })) }, Infinity)
    const parts = [[journal.id, m.local], ...Object.entries(m.devices)]
    const speeds = f => { const v = list.map(f).filter(x => x > 0.05).sort((a, b) => a - b); return v.length ? [v.length, round(v[v.length >> 1], 1), round(v.at(-1), 1)] : [0, null, null] }
    for (const [id, percent] of parts) {
      const s = id === journal.id ? m.stats : m.stats.devices[id]
      if (s.requests) sums.push([t.month(first), names.get(id), round(percent, 1), m.total ? round(percent / m.total * 100, 1) : null, s.messages, s.requests, s.in + s.out + s.read + s.write, round(s.cost, 2), round(s.kwh, 2), ...speeds(h => h.by[id]?.five_hour)])
    }
    if (m.others >= 0.5) sums.push([t.month(first), t.others, round(m.others, 1), round(m.others / m.total * 100, 1), null, null, null, null, null, ...speeds(h => (h.others.five_hour >= 0.5 ? h.others.five_hour : 0))])
  }
  out[`${t.totals}.csv`] = csv([t.sums, ...sums], lang)
  return out
}

// Writes them: everything, or only what can have changed or is missing. Excel keeps an open file to itself, then it is written
// the next time.
export function publish(journal, { lang, now, isAll }) {
  const isThere = month => fs.existsSync(path.join(journal.folder, `${(TEXT[lang] ?? TEXT.en).journal} ${month}.csv`))
  const months = isAll ? null : new Set([monthOf(now), monthOf(now - DAY), ...journal.rows.map(r => monthOf(r.hour)).filter((m, i, all) => m !== all[i - 1] && !isThere(m))])
  const files = tables(journal, { lang, months, chats: month => chatsIn(journal, month) })
  for (const [name, text] of Object.entries(files)) put(path.join(journal.folder, name), text, journal.cache)
  return Object.keys(files)
}
