// Which chats are still warm and which have cooled down, and what it costs to come back to each of them.
// Claude keeps a chat in the prompt cache for a while after its last request. Until then the next message reads the chat
// from the cache for a small part of the price, after that it processes everything again.
import fs from 'node:fs'
import path from 'node:path'
import { BIG_CHAT } from './policy.mjs'
import { percents } from './share.mjs'
import { cost, energy } from './usage.mjs'

const MINUTE = 60e3, HOUR = 60 * MINUTE, DAY = 24 * HOUR
export const SHOW_DAYS = 7
const FIRST_LOOK = 64 << 10, LAST_LOOK = 16 << 20 // how much of the end of a transcript is read
const MAIN_CHAT = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\.jsonl$/i // transcripts of subagents are named differently

const n = v => (typeof v === 'number' && Number.isFinite(v) && v > 0 ? v : 0)

// The last request of the main conversation: { t, model, tokens, ttl, cut }. tokens is what the next request sends again.
// cut: Claude stopped in the middle after it, { t, isLimit }: a limit was reached or there was an error. null: it did not.
// Lines go from old to new. Nothing suitable -> null.
export function lastRequest(lines) {
  let found = null, cut = null
  for (let i = lines.length - 1; i >= 0; i--) {
    const line = lines[i]
    const isAnswer = line.includes('"type":"assistant"') && line.includes('"usage":{')
    if (!isAnswer && (found || !line.includes('"subtype":"compact_boundary"'))) continue
    let o
    try { o = JSON.parse(line) } catch { continue }
    if (o.isSidechain) continue
    if (o.type === 'system' && o.subtype === 'compact_boundary') {
      // Compacted after the last answer: only the summary is left.
      return { t: Date.parse(o.timestamp), model: null, tokens: n(o.compactMetadata?.postTokens), ttl: HOUR, cut }
    }
    const m = o.message, u = m?.usage
    // Such an end is written down like an answer, only without a model.
    if (!found && o.type === 'assistant' && o.isApiErrorMessage === true) cut ??= { t: Date.parse(o.timestamp), isLimit: o.error === 'rate_limit' || o.apiErrorStatus === 429 }
    if (o.type !== 'assistant' || !u || !m.model || m.model === '<synthetic>') continue
    const long = n(u.cache_creation?.ephemeral_1h_input_tokens), short = n(u.cache_creation?.ephemeral_5m_input_tokens)
    found ??= { t: Date.parse(o.timestamp), model: m.model, tokens: n(u.input_tokens) + n(u.cache_read_input_tokens) + n(u.cache_creation_input_tokens) + n(u.output_tokens), ttl: 0, cut }
    // An answer that added nothing to the cache does not say how long it lives, an earlier one does.
    if (long || short) { found.ttl = long ? HOUR : 5 * MINUTE; break }
  }
  if (found && !found.ttl) found.ttl = HOUR
  return found && Number.isFinite(found.t) ? found : null
}

// The last request of a transcript, read from its end.
export function readEnd(file, size) {
  const fd = fs.openSync(file, 'r')
  try {
    for (let look = FIRST_LOOK; ; look *= 4) {
      const from = Math.max(0, size - look), b = Buffer.alloc(size - from)
      const lines = b.toString('utf8', 0, fs.readSync(fd, b, 0, b.length, from)).split('\n')
      if (from > 0) lines.shift() // the first line is cut
      const last = lastRequest(lines)
      if (last || from === 0 || look >= LAST_LOOK) return last
    }
  } finally { fs.closeSync(fd) }
}

// When a chat cools down. An open chat with the mod knows that better than its transcript, but it reports only once a
// minute: a report from before the last request does not know that the chat is warm again.
// isReady: Claude Code has already prepared a summary for the next message, so coming back is cheap even when it is cold.
export function cooling(last, report, now) {
  const isKnown = Boolean(report) && now - report.time < 3 * MINUTE && report.time >= last.t
  const expiresAt = isKnown ? n(report.expiresAt) : 0
  // Just compacted and not answered yet: the summary is used up, and the report still speaks of the chat as it was before.
  if (last.model === null) return { coldAt: Math.max(expiresAt, last.t + last.ttl), isReady: false }
  return { coldAt: expiresAt ? Math.max(expiresAt, last.t) : last.t + last.ttl, isReady: isKnown && report.hasSummary === true }
}

// Big chats of the last days, the latest first. reports: what open chats with the mod say about themselves, by chat id.
// ends: a map to keep between calls, then only transcripts that have grown are opened again.
export function readChats({ transcripts, reports = {}, titles, now, ends = new Map() }) {
  const out = new Map()
  for (const { file, size, time } of transcripts) {
    const name = path.basename(file), id = name.slice(0, -6)
    if (now - time > SHOW_DAYS * DAY || !MAIN_CHAT.test(name)) continue
    if (ends.get(file)?.size !== size) try { ends.set(file, { size, last: readEnd(file, size) }) } catch { continue } // busy or deleted: it will be there next time
    const { last } = ends.get(file)
    if (!last || now - last.t > SHOW_DAYS * DAY || last.tokens < BIG_CHAT || (out.get(id)?.usedAt ?? 0) > last.t) continue
    const { coldAt, isReady } = cooling(last, reports[id], now), isCold = now >= coldAt
    if (isCold && isReady) { out.delete(id); continue }
    out.set(id, { id, title: titles[id] ?? null, model: last.model, tokens: last.tokens, usedAt: last.t, coldAt, isCold, isShort: last.ttl < HOUR })
  }
  return [...out.values()].sort((a, b) => b.usedAt - a.usedAt)
}

const request = (model, now, tokens) => ({ kind: 'q', t: now, model, in: 0, out: 0, read: 0, w5: 0, w1h: 0, fast: false, ...tokens })

// What reading the chat costs with the next message. percent: of the 5-hour limit, null while the limit is not calibrated.
export function priceOf(chat, parts, now) {
  const e = request(chat.model, now, !chat.isCold ? { read: chat.tokens } : chat.isShort ? { w5: chat.tokens } : { w1h: chat.tokens })
  return { cost: cost(e), percent: parts && percents([e], parts, 'five_hour')?.[0]?.percent || null, kwh: energy({ in: 0, out: 0, read: e.read, write: e.w5 + e.w1h }) }
}

const middle = list => (list.length ? [...list].sort((a, b) => a - b)[list.length >> 1] : null)

// What a new chat costs before any work: instructions and tools. The usual first request of the last chats.
export function newChat(events, parts) {
  const first = new Map()
  for (const e of events) if (e.kind === 'q' && !first.has(e.sid)) first.set(e.sid, e)
  const last = [...first.values()].slice(-40)
  if (last.length < 5) return null
  return { tokens: middle(last.map(e => e.in + e.read + e.w5 + e.w1h)), cost: middle(last.map(cost)), percent: middle((parts && percents(last, parts, 'five_hour') || []).map(p => p.percent)) }
}

// Percent of the 5-hour limit for processing a million tokens again, by model: the mod shows it in the chat.
export function rates(models, parts, now) {
  const of = model => (parts && percents([request(model, now, { w1h: 1e6 })], parts, 'five_hour')?.[0]?.percent) || null
  const known = Object.fromEntries([...new Set(models)].filter(Boolean).map(m => [m, of(m)]).filter(([, v]) => v))
  return Object.keys(known).length ? { time: now, models: known, any: middle(Object.values(known)) } : null
}
