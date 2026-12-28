// Pause rules shared by the mod inside Claude Code and the desktop window.
// Pure functions only: no files, no network, no clock.

const HOUR = 3600e3
export const WINDOWS = ['five_hour', 'seven_day', 'seven_day_fable']
export const LENGTH_MS = { five_hour: 5 * HOUR, seven_day: 168 * HOUR, seven_day_fable: 168 * HOUR }

export const DEFAULTS = {
  on: false,
  five_hour: { on: true, limit: 80 },
  seven_day: { on: true, limit: 95 },
  seven_day_fable: { on: true, limit: 95 },
}

const num = v => typeof v === 'number' && Number.isFinite(v)

export const isFable = model => /fable/i.test(model ?? '')

// The Fable limit only stops requests to Fable, other models are not affected.
export const applies = (w, model) => w !== 'seven_day_fable' || isFable(model)

// Broken or partial settings become usable ones. A value we do not understand never turns the pause on.
export function cleanConfig(raw) {
  const price = v => (num(v) && v > 0 ? v : null)
  const out = {
    on: raw?.on === true, lang: raw?.lang === 'ru' ? 'ru' : 'en', rows: raw?.rows === 'fill' ? 'fill' : raw?.rows ? 'lights' : null,
    // Of a kilowatt-hour, by currency. kwhPrice is from before version 2.7, when there was only one.
    currency: typeof raw?.currency === 'string' ? raw.currency : null, kwhPrice: price(raw?.kwhPrice),
    kwhPrices: Object.fromEntries(Object.entries(raw?.kwhPrices ?? {}).map(([code, v]) => [code, price(v)])),
    // How this PC is called in the journal, and the folder where the devices of the account put their journals.
    device: typeof raw?.device === 'string' && raw.device.trim() ? raw.device.trim() : null, shared: typeof raw?.shared === 'string' && raw.shared.trim() ? raw.shared.trim() : null,
  }
  for (const w of WINDOWS) {
    const given = raw?.[w]
    const limit = num(given?.limit) ? Math.round(given.limit) : DEFAULTS[w].limit
    out[w] = {
      on: typeof given?.on === 'boolean' ? given.on : DEFAULTS[w].on,
      limit: Math.min(100, Math.max(1, limit)),
    }
  }
  return out
}

// A reading: { time, asked, five_hour: { used, resetsAt, time }, ... }, times in milliseconds.
// asked: when the Claude app was last asked for its summary, the only place that reports Fable.
// low, in a window: since when lower percentages have been arriving that do not count yet, see mergeReading.
export function cleanReading(raw) {
  if (!raw || !num(raw.time)) return null
  const out = { time: raw.time, asked: num(raw.asked) ? raw.asked : 0 }
  for (const w of WINDOWS) {
    const r = raw[w]
    if (r && num(r.used) && r.used >= 0) {
      out[w] = { used: r.used, resetsAt: num(r.resetsAt) ? r.resetsAt : null, time: num(r.time) ? r.time : raw.time }
      if (num(r.low)) out[w].low = r.low
    }
  }
  return out
}

// What is known about a limit window right now.
// Usage only grows inside a window, so an old reading stays a lower bound until the reset.
export function windowState(reading, w, now) {
  const r = reading?.[w]
  if (!r) return { known: false, used: null, resetsAt: null }
  const resetsAt = r.resetsAt ?? r.time + LENGTH_MS[w]
  if (now >= resetsAt) return { known: true, used: 0, resetsAt: null, wasReset: true }
  return { known: true, used: r.used, resetsAt, time: r.time }
}

// Wait or go on. No data means go on, so that a chat never hangs without a reason.
export function decide(config, reading, now, model) {
  const reasons = []
  if (config.on) {
    for (const w of WINDOWS) {
      if (!config[w].on || !applies(w, model)) continue
      const s = windowState(reading, w, now)
      if (s.known && s.used >= config[w].limit) {
        reasons.push({ window: w, used: s.used, limit: config[w].limit, resetsAt: s.resetsAt })
      }
    }
  }
  return { hold: reasons.length > 0, reasons, until: reasons.length ? Math.max(...reasons.map(r => r.resetsAt)) : null }
}

const ROUNDING = 1, SAME_WINDOW = 5 * 60e3
export const isSameWindow = (a, b) => Math.abs((a.resetsAt ?? 0) - (b.resetsAt ?? 0)) < SAME_WINDOW

// Merges a new reading into the previous one: each window keeps its latest value.
// Usage only grows inside a window. So a lower percentage is mostly an old one that comes late: with a slow reply, or
// from a chat that was silent for hours. But limits are sometimes reset early as well. That is why a drop has to last
// for a while before it counts, unless isCertain: the Claude app itself says so.
const LASTS = 90e3
export function mergeReading(old, fresh, isCertain = false) {
  const out = { time: Math.max(old?.time ?? 0, fresh.time), asked: Math.max(old?.asked ?? 0, fresh.asked ?? 0) }
  for (const w of WINDOWS) {
    const a = old?.[w], b = fresh[w]
    if (!a || !b) { if (a || b) out[w] = a ?? b; continue }
    const time = b.time ?? fresh.time
    if (time < (a.time ?? old.time)) out[w] = a
    else if (isCertain || !isSameWindow(a, b) || b.used >= a.used - ROUNDING || time - (a.low ?? time) >= LASTS) out[w] = b
    else out[w] = { ...a, low: a.low ?? time }
  }
  return out
}

// What of a new reading counts, for the history. merged: the result of merging it.
export function withoutLate(fresh, merged) {
  const out = { ...fresh }
  for (const w of WINDOWS) if (fresh[w] && merged[w]?.low !== undefined) delete out[w]
  return out
}

// The Claude app's summary (its get_usage tool) -> a reading. An answer we do not understand -> null.
const LABELS = [['seven_day_fable', /fable/i], ['five_hour', /5.?(hour|h|час|ч)/i], ['seven_day', /all|все/i]]
export function parseSummary(text, now) {
  let plan
  try { plan = JSON.parse(text)?.plan } catch { return null }
  if (plan?.status !== 'ok' || !Array.isArray(plan.windows)) return null
  const raw = { time: now, asked: now }
  for (const x of plan.windows) {
    const w = LABELS.find(([, re]) => re.test(x?.label ?? ''))?.[0]
    const resetsAt = Date.parse(x?.resetsAt ?? '')
    if (w && !raw[w]) raw[w] = { used: x.percentUsed, resetsAt: Number.isFinite(resetsAt) ? resetsAt : null }
  }
  const reading = cleanReading(raw)
  return WINDOWS.some(w => reading[w]) ? reading : null
}

// The summary can lag by a few minutes and is rounded differently from the numbers that come with replies:
// 44% in the app and 43% in a reply mean the same. So a value close to the known one is ignored.
// A big drop means the limit was reset early.
const REAL_DROP = 5
export function mergeSummary(old, summary) {
  const fresh = { ...summary }
  for (const w of ['five_hour', 'seven_day']) {
    const a = old?.[w], b = summary[w]
    if (a && b && isSameWindow(a, b) && b.used - a.used <= ROUNDING && a.used - b.used < REAL_DROP) delete fresh[w]
  }
  return mergeReading(old, fresh, true)
}

// --- Chats that have cooled down ---

// Claude keeps a chat in the prompt cache for an hour after its last request, or for five minutes on some plans.
// After that the next message processes the whole chat again, which costs many times more than reading it from the cache.
// Coming back to a smaller chat than this is cheap, so nobody needs a warning.
export const BIG_CHAT = 100_000

// The rate of a model by its id or by the name people see: "claude-opus-5-6", "claude-opus-5-6[1m]" or "Opus 5.6".
const plain = s => String(s ?? '').toLowerCase().replace(/\[.*?\]/g, '').replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '')
export function rateOf(rates, model) {
  const all = rates?.models ?? {}, name = plain(model)
  if (!name) return undefined
  return all[name] ?? all[Object.keys(all).filter(id => `${plain(id)}-`.includes(`-${name}-`)).sort().at(-1)]
}

// What the mod knows about its own chat -> what the band shows, or null.
// cache: { expiresAt, recacheTokens }; hasSummary: Claude Code has already prepared a short summary for the next message.
// rates: { models: { model: percent of the 5-hour limit per million tokens }, any }, the window works them out.
export function coldChat(cache, hasSummary, now, rates, model) {
  const tokens = cache?.recacheTokens
  if (!num(tokens) || tokens < BIG_CHAT || hasSummary || (cache.expiresAt ?? 0) > now) return null
  const rate = rateOf(rates, model) ?? rates?.any
  return { tokens, percent: num(rate) ? tokens / 1e6 * rate : null }
}

// --- Texts the mod shows in a chat ---

const two = n => String(n).padStart(2, '0')
const TEXT = {
  en: {
    names: { five_hour: '5-hour usage', seven_day: 'weekly usage', seven_day_fable: 'weekly Fable usage' },
    reason: (name, used, limit) => `${name} is ${used}%, your threshold is ${limit}%`,
    resume: when => `Resuming ${when}`,
    others: 'Chats on other models keep working',
    at: time => `at ${time}`,
    tomorrow: at => `tomorrow ${at}`,
    date: (d, at) => `${['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'][d.getDay()]}, ${['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'][d.getMonth()]} ${d.getDate()} ${at}`,
    number: n => String(n),
    cold: (tokens, percent) => `This chat has cooled down. The next message will process ${tokens}K tokens again${percent ? `, about ${percent}% of the 5-hour limit` : ''}`,
  },
  ru: {
    names: { five_hour: 'за 5 часов', seven_day: 'за неделю', seven_day_fable: 'Fable за неделю' },
    reason: (name, used, limit) => `расход ${name} ${used}%, порог ${limit}%`,
    resume: when => `Продолжу ${when}`,
    others: 'Чаты на других моделях работают',
    at: time => `в ${time}`,
    tomorrow: at => `завтра ${at}`,
    date: (d, at) => `${two(d.getDate())}.${two(d.getMonth() + 1)} (${['вс', 'пн', 'вт', 'ср', 'чт', 'пт', 'сб'][d.getDay()]}) ${at}`,
    number: n => String(n).replace('.', ','),
    cold: (tokens, percent) => `Чат остыл. Следующее сообщение заново обработает ${tokens} тыс. токенов${percent ? `, это около ${percent}% лимита за 5 часов` : ''}`,
  },
}

export function clock(ms, now, lang = 'en') {
  const t = TEXT[lang], d = new Date(ms), at = t.at(`${two(d.getHours())}:${two(d.getMinutes())}`)
  const tomorrow = new Date(now); tomorrow.setDate(tomorrow.getDate() + 1)
  if (d.toDateString() === new Date(now).toDateString()) return at
  return d.toDateString() === tomorrow.toDateString() ? t.tomorrow(at) : t.date(d, at)
}

export function explain(decision, now, lang = 'en') {
  if (!decision.hold) return ''
  const t = TEXT[lang]
  const parts = decision.reasons.map(r => t.reason(t.names[r.window], t.number(+r.used.toFixed(1)), r.limit))
  const isOnlyFable = decision.reasons.every(r => r.window === 'seven_day_fable')
  return `${parts.join('; ')}. ${t.resume(clock(decision.until, now, lang))}${isOnlyFable ? `. ${t.others}` : ''}`
}

export function explainCold(cold, lang = 'en') {
  const t = TEXT[lang] ?? TEXT.en, p = cold.percent
  return t.cold(Math.round(cold.tokens / 1000), p === null ? '' : t.number(+p.toFixed(p < 10 ? 1 : 0)))
}
