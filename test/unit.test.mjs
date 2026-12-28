// Fast checks of the rules, the counting and the estimates: node --test test/unit.test.mjs
process.env.TZ = 'UTC' // days start at local midnight, so the tests need a fixed time zone
import test from 'node:test'
import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { spawn } from 'node:child_process'
import { fileURLToPath } from 'node:url'
import * as P from '../src/policy.mjs'
import * as U from '../src/usage.mjs'
import * as S from '../src/share.mjs'
import * as V from '../src/view.mjs'
import * as G from '../src/settings.mjs'
import * as C from '../src/chats.mjs'
import * as J from '../src/journal.mjs'
import * as R from '../src/rows.mjs'

const H = 3600e3, DAY = 24 * H, T = Date.parse('2026-12-23T08:00:00Z')
const ON = P.cleanConfig({ on: true, five_hour: { on: true, limit: 80 }, seven_day: { on: true, limit: 90 } })
const reading = (five, seven, at = T) => ({ time: at, five_hour: { used: five, resetsAt: T + 2 * H, time: at }, seven_day: { used: seven, resetsAt: T + 48 * H, time: at } })

// --- Pause rules ---

test('waits from the threshold on, not below it', () => {
  assert.equal(P.decide(ON, reading(79.9, 10), T).hold, false)
  assert.equal(P.decide(ON, reading(80, 10), T).hold, true)
  assert.equal(P.decide(ON, reading(10, 90), T).reasons[0].window, 'seven_day')
})
test('with both limits reached it waits for the later reset', () => {
  const d = P.decide(ON, reading(99, 99), T)
  assert.equal(d.reasons.length, 2)
  assert.equal(d.until, T + 48 * H)
})
test('goes on after the reset even without a new reading', () => {
  assert.equal(P.decide(ON, reading(100, 10), T + 2 * H - 1).hold, true)
  assert.equal(P.decide(ON, reading(100, 10), T + 2 * H).hold, false)
})
test('an old reading inside the window still holds the pause', () => {
  assert.equal(P.decide(ON, reading(85, 10, T - 3 * H), T).hold, true)
})
test('never waits without data or when switched off', () => {
  assert.equal(P.decide(ON, null, T).hold, false)
  assert.equal(P.decide(ON, P.cleanReading({ time: T }), T).hold, false)
  assert.equal(P.decide({ ...ON, on: false }, reading(100, 100), T).hold, false)
  assert.equal(P.decide(P.cleanConfig({ ...ON, five_hour: { on: false, limit: 1 } }), reading(100, 10), T).hold, false)
})
test('broken settings never turn the pause on', () => {
  for (const bad of [null, undefined, 'x', 5, [], {}, { on: 'yes' }, { on: 1 }]) assert.equal(P.cleanConfig(bad).on, false)
  assert.equal(P.cleanConfig({ on: true, five_hour: { limit: 900 } }).five_hour.limit, 100)
  assert.equal(P.cleanConfig({ on: true, five_hour: { limit: -4 } }).five_hour.limit, 1)
  assert.equal(P.cleanConfig({ on: true, five_hour: { limit: NaN } }).five_hour.limit, 80)
  assert.equal(P.cleanConfig({ lang: 'xx' }).lang, 'en')
})
test('the Fable limit only holds Fable chats', () => {
  const c = P.cleanConfig({ on: true, seven_day_fable: { on: true, limit: 60 } })
  const r = { ...reading(10, 10), seven_day_fable: { used: 72, resetsAt: T + 48 * H, time: T } }
  assert.equal(P.decide(c, r, T, 'claude-fable-5-2').hold, true)
  assert.equal(P.decide(c, r, T, 'claude-opus-5-6').hold, false)
  assert.equal(P.decide(c, r, T).hold, false)
  assert.equal(P.cleanConfig({ on: true }).seven_day_fable.limit, 95, 'settings saved before Fable was added get a default')
})
test('texts in both languages', () => {
  const c = P.cleanConfig({ on: true, five_hour: { on: true, limit: 80 }, seven_day_fable: { on: true, limit: 60 } })
  const fable = { time: T, seven_day_fable: { used: 72, resetsAt: T + 5 * DAY, time: T } }
  assert.equal(P.explain(P.decide(c, reading(85.25, 1), T), T), '5-hour usage is 85.3%, your threshold is 80%. Resuming at 10:00')
  assert.equal(P.explain(P.decide(c, fable, T, 'claude-fable-5-2'), T), 'weekly Fable usage is 72%, your threshold is 60%. Resuming Mon, Dec 28 at 08:00. Chats on other models keep working')
  assert.equal(P.explain(P.decide(c, reading(85.25, 1), T), T, 'ru'), 'расход за 5 часов 85,3%, порог 80%. Продолжу в 10:00')
  assert.equal(P.clock(T + DAY, T), 'tomorrow at 08:00')
})
test('the app summary: parsing, rounding, early reset', () => {
  const windows = (five, week, fable) => [
    { label: '5-hour limit', percentUsed: five, resetsAt: new Date(T + 2 * H).toISOString() },
    { label: 'Weekly · all models', percentUsed: week, resetsAt: new Date(T + 48 * H).toISOString() },
    { label: 'Weekly · Fable', percentUsed: fable, resetsAt: new Date(T + 48 * H).toISOString() },
  ]
  const text = (...a) => JSON.stringify({ plan: { status: 'ok', windows: windows(...a) } })
  const s = P.parseSummary(text(13, 88, 59), T)
  assert.deepEqual([s.five_hour.used, s.seven_day.used, s.seven_day_fable.used, s.asked], [13, 88, 59, T])
  for (const bad of ['', 'x', '{}', '{"plan":{"status":"unavailable"}}', '{"plan":{"status":"ok","windows":[]}}', '{"plan":{"status":"ok","windows":[{"label":"Weekly · all models","percentUsed":"a lot"}]}}']) assert.equal(P.parseSummary(bad, T), null, bad)
  const exact = reading(79.6, 50.2, T - 60e3)
  const near = P.mergeSummary(exact, P.parseSummary(text(80, 49, 5), T))
  assert.deepEqual([near.five_hour.used, near.seven_day.used, near.seven_day_fable.used], [79.6, 50.2, 5], 'rounding does not replace exact numbers')
  assert.equal(P.mergeSummary(reading(43, 50), P.parseSummary(text(44, 50, 5), T)).five_hour.used, 43, 'one percent apart is the same number rounded differently')
  assert.equal(P.mergeSummary(exact, P.parseSummary(text(84, 50, 5), T)).five_hour.used, 84, 'real growth is accepted')
  assert.equal(P.mergeSummary(exact, P.parseSummary(text(0, 0, 0), T)).seven_day.used, 0, 'an early reset is accepted')
})
test('merging readings keeps the latest value of each window', () => {
  const a = reading(50, 60, T), b = { time: T + 1000, five_hour: { used: 51, resetsAt: T + 2 * H, time: T + 1000 } }
  const m = P.mergeReading(a, b)
  assert.equal(m.five_hour.used, 51)
  assert.equal(m.seven_day.used, 60)
  assert.equal(P.mergeReading(P.mergeReading(null, b), a).five_hour.used, 51)
})

test('a percentage that comes late does not lift the pause and does not look like a reset', () => {
  const at = (used, t, resetsAt = T + 2 * H) => ({ time: t, five_hour: { used, resetsAt, time: t } })
  const known = at(95, T), late = P.mergeReading(known, at(56, T + 60e3))
  assert.deepEqual([late.five_hour.used, late.five_hour.low], [95, T + 60e3], 'a chat that was silent still had 56%')
  assert.equal(P.decide(ON, P.cleanReading(JSON.parse(JSON.stringify(late))), T + 60e3).hold, true)
  assert.equal(P.cleanReading(late).five_hour.low, T + 60e3, 'survives the file')
  assert.equal(P.withoutLate(at(56, T + 60e3), late).five_hour, undefined, 'the history does not get it')
  const back = P.mergeReading(late, at(96, T + 70e3))
  assert.deepEqual([back.five_hour.used, back.five_hour.low], [96, undefined])
  assert.equal(P.withoutLate(at(96, T + 70e3), back).five_hour.used, 96)
  assert.equal(P.mergeReading(known, at(94, T + 60e3)).five_hour.used, 94, 'one percent is rounding')
  assert.equal(P.mergeReading(known, at(3, T + 60e3, T + 7 * H)).five_hour.used, 3, 'a new window')
})
test('a real early reset counts once it has lasted, or at once if the app says so', () => {
  const at = (used, t) => ({ time: t, seven_day: { used, resetsAt: T + 48 * H, time: t } })
  const first = P.mergeReading(at(99, T), at(1, T + 10e3)), second = P.mergeReading(first, at(2, T + 40e3)), third = P.mergeReading(second, at(2, T + 100e3))
  assert.deepEqual([first, second, third].map(r => r.seven_day.used), [99, 99, 2])
  assert.equal(third.seven_day.low, undefined)
  assert.equal(P.mergeReading(at(99, T), at(1, T + 10e3), true).seven_day.used, 1)
  assert.equal(P.mergeSummary({ ...at(99, T), asked: 0 }, { ...at(0, T + 10e3), asked: T + 10e3 }).seven_day.used, 0)
})
test('late readings in the history are not taken for resets', () => {
  const week = T + 5 * DAY, line = (t, five, seven) => ({ t, five_hour: five, seven_day: seven, begins: { five_hour: T - H, seven_day: week - 7 * DAY } })
  const samples = [line(T, 94, 67), line(T + 60e3, 56, 62), line(T + 66e3, 95, 67), line(T + 600e3, 96, 68)]
  assert.deepEqual(V.complete(samples, null).map(s => [s.five_hour, s.seven_day]), [[94, 67], [undefined, undefined], [95, 67], [96, 68]])
  const list = [{ t: T + 30e3, percent: 1 }]
  const h = S.weekHistory({ list, samples: V.complete(samples, null), from: week - 7 * DAY, to: week, now: T + H, used: 68, usedAt: T + 600e3 })
  assert.deepEqual([Math.round(h.total), h.resets], [68, []])
  const reset = [line(T, 100, 100), line(T + 60e3, 14, 14), line(T + 2 * H, 30, 20)]
  assert.deepEqual(V.complete(reset, null).map(s => s.seven_day), [100, 14, 20], 'an early reset stays')
  const next = [line(T, 94, 67), { t: T + 60e3, five_hour: 0, begins: { five_hour: T + 30e3 } }, { t: T + 20 * 60e3, five_hour: 95, begins: { five_hour: T + 30e3 } }]
  assert.deepEqual(V.complete(next, null).map(s => s.five_hour), [94, 0, 95], 'a new window can fill up quickly')
})

// --- Counting ---

const row = (id, t, out, extra = {}) => JSON.stringify({ type: 'assistant', sessionId: extra.sid ?? 's1', timestamp: new Date(t).toISOString(), message: { id, model: extra.model ?? 'claude-opus-5-6', usage: { input_tokens: 1000, output_tokens: out, cache_read_input_tokens: 1e6, cache_creation_input_tokens: 100000, cache_creation: { ephemeral_1h_input_tokens: 60000, ephemeral_5m_input_tokens: 40000 } } } })
const prompt = (t, more = {}) => JSON.stringify({ type: 'user', sessionId: 's1', timestamp: new Date(t).toISOString(), origin: { kind: 'human' }, message: { role: 'user', content: 'text' }, ...more })

test('the cost of a request at official prices', () => {
  const e = U.parseLine(Buffer.from(row('a', T, 2000)))
  // 1,000 x 4 + 40,000 x 5 + 60,000 x 8 + 1,000,000 x 0.2 + 2,000 x 20, all per million
  assert.ok(Math.abs(U.cost(e) - (0.004 + 0.2 + 0.48 + 0.2 + 0.04)) < 1e-9)
  assert.equal(U.price('claude-opus-5-20260715')[0], 5)
  assert.equal(U.price('claude-fable-5-20260601')[0], 10)
  assert.equal(U.price('claude-fable-5-2')[0], 8)
  assert.equal(U.price('claude-opus-6-1')[0], 4, 'an unknown newer model gets the latest price of its family')
  assert.equal(U.price('something else'), null)
})
test('counting: repeats, appended data, an unfinished line, service lines', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'usage ')), root = path.join(dir, 'projects', 'ü папка'), stats = path.join(dir, 'stats')
  fs.mkdirSync(root, { recursive: true })
  const a = path.join(root, 'a.jsonl'), now = T + H
  fs.writeFileSync(a, [row('m1', T, 5), row('m1', T, 5), row('m1', T + 5, 9), prompt(T), prompt(T, { isMeta: true }), '{"type":"custom-title","customTitle":"My chat","sessionId":"s1"}', JSON.stringify({ type: 'assistant', timestamp: new Date(T).toISOString(), message: { id: 'x', model: '<synthetic>', usage: { input_tokens: 0 } } }), 'junk "type":"assistant" "usage":{', ''].join('\n'))
  const run = more => U.update({ roots: [path.join(dir, 'projects')], dir: stats, now, ...more })
  let r = run()
  assert.equal(r.events.filter(e => e.kind === 'q').length, 1)
  assert.equal(r.events.find(e => e.kind === 'q').out, 9)
  assert.equal(r.events.filter(e => e.kind === 'm').length, 1)
  assert.equal(r.titles.s1, 'My chat')
  const line = row('m2', T + 10, 7)
  fs.appendFileSync(a, line.slice(0, 50))
  assert.equal(run().events.length, 2, 'half a line is not counted')
  fs.appendFileSync(a, line.slice(50) + '\n')
  assert.equal(run().events.length, 3, 'the finished line is counted once')
  fs.writeFileSync(path.join(root, 'fork.jsonl'), [row('m1', T, 9, { sid: 's2' }), prompt(T, { sessionId: 's2' }), row('m3', T + 20, 1, { sid: 's2' }), ''].join('\n'))
  r = run()
  assert.equal(r.events.length, 4, 'a forked chat does not count old messages twice')
  assert.deepEqual(run().events, r.events, 'another pass changes nothing')
  fs.writeFileSync(a, [row('m9', T + 30, 3), row('m2', T + 10, 7), row('m1', T, 9), prompt(T), prompt(T + 40), ''].join('\n'))
  assert.equal(run().events.length, 6, 'a rewritten file is read again without repeats')
  fs.rmSync(path.join(stats, 'events.tsv'))
  assert.equal(run().events.length, 6, 'a lost count is rebuilt')
  // While the window is open: what is counted stays in memory, and only files that have changed are looked at.
  const memory = {}, b = path.join(root, 'fork.jsonl'), live = changed => run({ memory, changed }).events.length
  assert.equal(live(null), 6)
  fs.appendFileSync(a, row('m10', T + 50, 1) + '\n')
  assert.equal(live([b]), 6, 'the changed file was not named')
  assert.equal(live([a]), 7)
  assert.equal(run({ memory, changed: [] }).transcripts.length, 2, 'the list of transcripts stays whole')
  fs.appendFileSync(b, row('m11', T + 60, 1, { sid: 's2' }) + '\n')
  assert.equal(live(null), 8, 'a look at all files finds everything')
  fs.rmSync(b)
  assert.deepEqual([live([b]), run({ memory, changed: [] }).transcripts.length], [8, 1], 'a deleted chat stays counted')
  assert.equal(run().events.length, 8, 'and all of it is on the disk')
  fs.rmSync(dir, { recursive: true, force: true })
})

// --- This PC and other devices ---

const each = U.parseLine(Buffer.from(row('z', T, 2000)))
// Work in steps of 6 minutes. percentPrice: dollars per 1%. others: how many percent other devices spend in a step.
function work({ from, steps, model = 'claude-opus-5-6', perStep = 8, percentPrice, others = () => 0, w = 'five_hour', isExact = false }) {
  const events = [], samples = []
  let used = 0
  for (let i = 0; i <= steps; i++) {
    const t = from + i * 6 * 60e3
    samples.push({ t, [w]: isExact ? used : Math.floor(used) })
    for (let k = 0; k < perStep; k++) { const e = { ...each, model, id: `${model}${t}-${k}`, t: t + 1000 + k }; events.push(e); used += U.cost(e) / percentPrice }
    used += others(i)
  }
  return { events, samples, used }
}
const one = (c, w = 'five_hour') => [{ from: -Infinity, prices: { [w]: c } }]
const all = list => list.reduce((a, c) => a + c.percent, 0)
const near = (a, b, part, text) => assert.ok(Math.abs(a - b) <= b * part, `${text}: got ${a}, expected ${b}`)

test('other devices do not distort the price of a percent', () => {
  const from = Date.parse('2026-11-20T10:00:00Z')
  const a = work({ from, steps: 40, percentPrice: 2, others: i => (i >= 20 ? 3 : 0) })
  near(S.calibrate(a.events, a.samples, 'five_hour').prices['claude-opus-5-6'], 2, 0.12, 'price of a percent')
  assert.equal(S.percents(a.events, one({ prices: {}, any: null }), 'five_hour'), null, 'no calibration, no share')
})
test('readings that jump by one percent do not spoil the price of a percent', () => {
  const a = work({ from: Date.parse('2026-11-20T10:00:00Z'), steps: 40, percentPrice: 2, isExact: true })
  const jumpy = a.samples.map((s, i) => ({ ...s, five_hour: Math.max(0, Math.floor(s.five_hour) - (i % 3 === 2 ? 1 : 0)) }))
  near(S.calibrate(a.events, jumpy, 'five_hour').prices['claude-opus-5-6'], 2, 0.2, 'price of a percent')
  // An hour of idling with 43, 44, 43, 44 must not push the start of a stretch forward
  const from = a.samples.at(-1).t, idle = [44, 43, 44, 43].map((v, i) => ({ t: from + (i + 1) * 15 * 60e3, five_hour: v }))
  const before = [{ t: from, five_hour: 40 }], after = [{ t: from + 2 * H, five_hour: 50 }]
  const found = S.segments([{ t: from + 60e3, model: 'm', value: 20 }], [...before, ...idle, ...after], 'five_hour')
  assert.deepEqual(found.map(s => [s.from, s.growth]), [[from, 10]])
})
test('a new 5-hour window that is already above the old one is not taken for the old one', () => {
  const from = Date.parse('2026-11-20T10:00:00Z'), begin = from + 3 * H
  const a = work({ from, steps: 10, percentPrice: 2 }), b = work({ from: begin, steps: 25, percentPrice: 2 })
  const after = b.samples.filter(s => s.t >= begin + 1.9 * H), price = samples => S.calibrate([...a.events, ...b.events], samples, 'five_hour').prices['claude-opus-5-6']
  assert.ok(after[0].five_hour > a.samples.at(-1).five_hour)
  near(price([...a.samples, ...after.map(s => ({ ...s, begins: { five_hour: begin } }))]), 2, 0.12, 'the start of the window is known')
  near(price([...a.samples, ...after]), 2, 0.12, 'it is not known, so growth over a long gap does not count')
})
test('a promotion: a price measured before it still works during it', () => {
  const before = work({ from: Date.parse('2026-12-10T10:00:00Z'), steps: 40, percentPrice: 2 })
  const during = work({ from: Date.parse('2026-12-23T10:00:00Z'), steps: 10, percentPrice: 4 }) // the same money is half as many percent
  const c = S.calibrate(before.events, before.samples, 'five_hour')
  near(all(S.percents(during.events, one(c), 'five_hour')), during.used, 0.12, 'share during the promotion')
})
test('Fable is estimated through the weekly limit while direct readings are few', () => {
  const from = Date.parse('2026-11-20T10:00:00Z')
  const week = work({ from, steps: 60, percentPrice: 12, perStep: 40, w: 'seven_day' })
  const fable = work({ from: from + 10 * H, steps: 3, model: 'claude-fable-5-2', percentPrice: 6 }).events
  const c = S.calibrate([...week.events, ...fable], week.samples, 'seven_day_fable')
  near(c.prices['claude-fable-5-2'], 6, 0.12, 'half of the weekly price')
  near(all(S.percents([...week.events, ...fable], one(c, 'seven_day_fable'), 'seven_day_fable')), fable.reduce((a, e) => a + U.cost(e), 0) / 6, 0.12, 'only Fable requests count')
})
test('days add up to what the account reported, and other devices land on the right day', () => {
  const from = Date.parse('2026-11-20T18:00:00Z')
  const list = [{ t: from + H, percent: 7 }, { t: from + 2 * H, percent: 5 }]
  const samples = [{ t: from + 6 * H, seven_day: 12 }, { t: from + 30 * H, seven_day: 12 }, { t: from + 54 * H, seven_day: 32 }]
  const at = { samples, from, to: from + 7 * DAY, now: from + 61 * H, used: 32, usedAt: from + 60 * H }
  const w = S.weekHistory({ list, ...at })
  assert.equal(w.days.length, 8)
  assert.deepEqual(w.days.map(d => d.isFuture), [false, false, false, false, true, true, true, true])
  near(w.total, 32, 0.001, 'total'); near(w.local, 12, 0.001, 'this PC')
  near(w.days.reduce((a, d) => a + d.local + d.others, 0), 32, 0.001, 'sum of the days')
  near(w.days[0].local, 12, 0.001, 'this PC on the first day')
  assert.ok(w.days[0].others < 0.01 && w.days[1].others < 0.01, 'other devices were idle at first')
  near(w.days[2].others + w.days[3].others, 20, 0.001, 'other devices on days three and four')
  assert.equal(w.days[2].isRough, true, 'a day without readings is marked')
  assert.equal(w.lastAt, null)
  const later = S.weekHistory({ list: [...list, { t: from + 60.5 * H, percent: 9 }], ...at })
  near(later.local, 12, 0.001, 'spending after the last reading is not mixed into the old percentage')
})
test('a past week with a reset in the middle and no readings at the end', () => {
  const from = Date.parse('2026-11-20T18:00:00Z'), base = { from, to: from + 7 * DAY, now: from + 20 * DAY }
  const samples = [{ t: from + DAY, seven_day: 94 }, { t: from + DAY + H, seven_day: 0 }, { t: from + 3 * DAY, seven_day: 40 }]
  const w = S.weekHistory({ list: [{ t: from + 4 * DAY, percent: 3 }], samples, ...base })
  near(w.total, 137, 0.001, '94 before the reset, 40 after it and 3 local after the last reading')
  assert.equal(w.resets.length, 1)
  assert.equal(w.lastAt, from + 3 * DAY)
  assert.ok(w.days.every(d => !d.isFuture))
  assert.equal(S.weekHistory({ list: [], samples: [{ t: from + 5 * DAY, seven_day: 100 }], ...base }).lastAt, null, 'at 100% nothing more can be spent')
})
test('a bigger plan gets its own price, a one-time reset does not', () => {
  const planned = Date.parse('2026-11-30T11:00:00Z'), from = planned + 10 * H
  const w = 'seven_day', isExact = true
  const a = work({ from, steps: 60, percentPrice: 3, w, perStep: 4, isExact })
  const b = work({ from: from + 8 * H, steps: 60, percentPrice: 15, w, perStep: 40, isExact })
  const c = work({ from: from + 16 * H, steps: 60, percentPrice: 15, w, perStep: 40, isExact })
  const events = [...a.events, ...b.events, ...c.events], samples = [...a.samples, ...b.samples, ...c.samples]
  const parts = S.epochs(events, samples, planned + 21 * DAY)
  assert.equal(parts.length, 2)
  near(parts[0].prices.seven_day.any, 3, 0.2, 'old price'); near(parts[1].prices.seven_day.any, 15, 0.2, 'new price')
  const list = S.percents(events, parts, w)
  near(all(list.filter(x => x.t < from + 7 * H)), a.used, 0.25, 'share before the plan changed')
  near(all(list.filter(x => x.t > from + 15.9 * H)), c.used, 0.2, 'share after the one-time reset')
  assert.equal(S.epochs([], [{ t: planned - H, seven_day: 90 }, { t: planned + H, seven_day: 1 }], planned + 7 * DAY).length, 1, 'a planned reset is not a new part')
})
test('after an early reset the current share counts from it', () => {
  const from = T - 60 * H, list = [{ t: T - 30 * H, percent: 40 }, { t: T - 2 * H, percent: 3 }]
  const samples = [{ t: T - 40 * H, seven_day: 50 }, { t: T - 10 * H, seven_day: 88 }, { t: T - 5 * H, seven_day: 1 }, { t: T - 1 * H, seven_day: 4 }]
  assert.equal(S.localShare(list, samples, 'seven_day', from, T), 3)
  assert.equal(S.localShare(list, samples.slice(0, 2), 'seven_day', from, T), 43)
})

// --- Speed ---

const pace = (samples, more = {}) => S.pace({ list: [], samples, w: 'five_hour', anchor: T + DAY, now: samples.at(-1).t, ...more })
const every = (minutes, from, to, value, w = 'five_hour') => { const out = []; for (let t = from; t <= to; t += minutes * 60e3) out.push({ t, [w]: value((t - from) / H) }); return out }
const totals = p => p.bars.map(b => Math.round((b.local ?? 0) + b.others))

test('speed: an hour for the 5-hour limit, a day for the weekly ones', () => {
  const five = [{ t: T - 3 * H, five_hour: 10 }, { t: T - 90 * 60e3, five_hour: 20 }, { t: T - 30 * 60e3, five_hour: 32 }, { t: T, five_hour: 38 }]
  near(pace(five).speed, 12, 0.001, '26% an hour ago, 38% now')
  assert.equal(pace(five, { now: T + H }).speed, null, 'an hour without readings: the speed is unknown')
  const fresh = five.concat({ t: T + 10 * 60e3, five_hour: 37 })
  near(pace(fresh).speed, 10, 0.001, 'a percent less is rounding, not a reset')
  const early = ago => pace([{ t: T, five_hour: 6, begins: { five_hour: T - ago * 60e3 } }]).speed
  near(early(30), 12, 0.001, 'half an hour into the very first window')
  assert.equal(early(5), null, 'five minutes are too few')
  const week = [{ t: T - 30 * H, seven_day: 40 }, { t: T - 24 * H, seven_day: 44 }, { t: T - 2 * H, seven_day: 54 }, { t: T, seven_day: 56 }]
  near(pace(week, { w: 'seven_day' }).speed * 24, 12, 0.001, 'percent a day')
  assert.deepEqual(pace([{ t: T, seven_day: 5 }]), { size: H, bars: [], speed: null }, 'nothing is known about this limit')
})
test('speed charts: 24 hours or 14 days, with the change from the one before', () => {
  // 2% an hour, then 10% an hour for the last three hours, with a reset five hours ago
  const from = T - 40 * H, at = h => (h < 35 ? (h % 5) * 2 : h < 37 ? (h - 35) * 2 : 4 + (h - 37) * 10)
  const p = pace(every(5, from, T, at))
  assert.equal(p.bars.length, 24)
  assert.equal(p.bars.at(-1).to, T)
  assert.deepEqual(totals(p).slice(-6), [2, 2, 2, 10, 10, 10], 'resets do not show up as drops')
  assert.deepEqual(p.bars.map(b => Math.round(b.change) || 0).slice(-6), [0, 0, 0, 8, 0, 0])
  assert.ok(p.bars.every(b => b.change !== null && !b.isRough))
  const days = pace(every(60, T - 16 * DAY, T, h => h / 24 * 5, 'seven_day'), { w: 'seven_day' })
  assert.deepEqual(totals(days), Array(14).fill(5))
  const short = pace(every(10, T - 3.5 * H, T, h => h * 4))
  assert.deepEqual(totals(short), [4, 4, 4], 'only hours that were fully seen')
  assert.deepEqual(short.bars.map(b => b.change === null), [true, false, false])
})
test('speed charts: this PC and other devices', () => {
  const samples = every(5, T - 5 * H, T, h => h * 10), list = [{ t: T - 2.5 * H, percent: 4 }, { t: T - 1.5 * H, percent: 25 }]
  assert.deepEqual(pace(samples, { list }).bars.slice(-3).map(b => [Math.round(b.local), Math.round(b.others)]), [[4, 6], [10, 0], [0, 10]], 'an estimate never exceeds what the account reported')
  assert.equal(pace(samples, { list: null }).bars[0].local, null, 'no calibration, no split')
  // Six hours without readings: this PC's requests stay where they were, the rest is spread evenly and marked
  const gap = pace([{ t: T - 7 * H, five_hour: 0 }, { t: T - 6 * H, five_hour: 0 }, { t: T, five_hour: 32 }], { list: [{ t: T - 90 * 60e3, percent: 20 }] })
  assert.deepEqual(gap.bars.map(b => [Math.round(b.local), Math.round(b.others)]), [[0, 0], [0, 2], [0, 2], [0, 2], [0, 2], [20, 2], [0, 2]])
  assert.deepEqual(gap.bars.map(b => b.isRough), [false, true, true, true, true, true, true])
})
test('speed charts: the end of a window that nobody saw', () => {
  // The app was closed for 6 hours. The 5-hour limit was reset meanwhile, but the weekly one shows what was spent.
  const both = every(15, T - 20 * H, T - 6 * H, h => (h % 5) * 7).map(s => ({ ...s, seven_day: Math.round((s.t - T + 20 * H) / H) }))
  near(S.perWeekly(both), 7, 0.1, 'the 5-hour percent in one weekly percent')
  const begins = { five_hour: T - H }, seen = [...both, { t: T, five_hour: 7, seven_day: both.at(-1).seven_day + 7, begins }]
  const p = pace(seen)
  assert.equal(totals(p).at(-1), 7, 'the new window starts from zero, an hour ago')
  near(totals(p).slice(-6, -1).reduce((a, n) => a + n, 0), 35, 0.08, 'seven weekly percent, less one for rounding and what was seen')
  assert.ok(p.bars.slice(-6, -1).every(b => b.isRough))
  const quiet = pace([...both, { t: T, five_hour: 7, seven_day: both.at(-1).seven_day + 1, begins }])
  assert.deepEqual(totals(quiet).slice(-6), [0, 0, 0, 0, 0, 7], 'one weekly percent may be rounding, nothing is invented')
  assert.equal(S.perWeekly(both.slice(0, 8)), 0, 'too few readings to compare the limits')
  // The weekly limit: a planned reset during a long gap
  const week = [{ t: T - 5 * DAY, seven_day: 98 }, { t: T, seven_day: 9 }]
  assert.deepEqual(totals(pace(week, { w: 'seven_day', anchor: T + 4 * DAY })), [0, 0, 3, 3, 3])
})

// --- The guard hook in settings.json ---

test('the guard is added and removed without touching anything else', () => {
  const guard = 'C:\\Users\\me\\.claude\\limit-pause\\guard.mjs'
  const mine = { matcher: 'Bash', hooks: [{ type: 'command', command: 'echo hi' }] }
  for (const old of [{}, { model: 'opus' }, { hooks: {} }, { hooks: { PostToolBatch: [mine], Stop: [mine] }, env: { A: '1' } }]) {
    const added = G.add(old, guard, 'node.exe')
    assert.equal(added.hooks.UserPromptSubmit.length, 1)
    assert.deepEqual(added.hooks.PostToolBatch.at(-1).hooks[0].args, [guard])
    assert.deepEqual(G.add(added, guard, 'node.exe'), added, 'adding twice changes nothing')
    assert.deepEqual(G.remove(added, guard.toUpperCase()), Object.keys(old.hooks ?? {}).length ? old : (({ hooks, ...rest }) => rest)(old), 'back to what it was')
  }
  assert.deepEqual(G.remove({ hooks: { Stop: [mine] } }, guard), { hooks: { Stop: [mine] } })
})
test('settings.json: formatting is kept, a broken file is left alone', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'settings ')), file = path.join(dir, 'settings.json'), backup = path.join(dir, 'backup.json'), guard = path.join(dir, 'guard.mjs')
  const text = '{\n    "model": "opus",\n    "hooks": {\n        "Stop": []\n    }\n}\n'
  fs.writeFileSync(file, text)
  G.change('add', file, guard, backup)
  assert.match(fs.readFileSync(file, 'utf8'), /^\{\n    "model"[^]*guard\.mjs[^]*\}\n$/)
  assert.equal(fs.readFileSync(backup, 'utf8'), text)
  G.change('remove', file, guard)
  assert.deepEqual(JSON.parse(fs.readFileSync(file, 'utf8')), JSON.parse(text))
  fs.writeFileSync(file, '{ "model": oops')
  assert.throws(() => G.change('add', file, guard, backup))
  assert.equal(fs.readFileSync(file, 'utf8'), '{ "model": oops')
  fs.rmSync(file); G.change('remove', file, guard); assert.equal(fs.existsSync(file), false)
  G.change('add', file, guard); assert.equal(JSON.parse(fs.readFileSync(file, 'utf8')).hooks.PostToolBatch.length, 1)
  assert.deepEqual(fs.readdirSync(dir).sort(), ['backup.json', 'settings.json'], 'no leftovers')
  fs.rmSync(dir, { recursive: true, force: true })
})

// --- What the window gets ---

test('readings saved at the same moment are joined, and all learn when their window started', () => {
  const start = T - 3 * H, r = { time: T, five_hour: { used: 33, resetsAt: start + 5 * H, time: T }, seven_day: { used: 50, resetsAt: null, time: T - H } }
  const samples = [{ t: T - 4 * H, five_hour: 80 }, { t: T - 2 * H, five_hour: 10 }, { t: T - H, five_hour: 20, seven_day: null, begins: {} }]
  assert.deepEqual(V.complete(samples, r), [
    { t: T - 4 * H, begins: {}, five_hour: 80 },
    { t: T - 2 * H, begins: { five_hour: start }, five_hour: 10 },
    { t: T - H, begins: { five_hour: start }, five_hour: 20, seven_day: 50 },
    { t: T, begins: { five_hour: start }, five_hour: 33 },
  ])
  assert.deepEqual(samples[0], { t: T - 4 * H, five_hour: 80 }, 'the originals are left alone')
})
test('what other devices spent does not vanish when two files save the same moment', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'same ')), reset = T + 5 * DAY, line = (t, n) => [t, 1, T + H, n, reset, null, null]
  fs.writeFileSync(path.join(dir, 'marks.json'), JSON.stringify([line(T - 20 * H, 10), line(T - 2 * H, 30)]))
  fs.writeFileSync(path.join(dir, 'recent.json'), JSON.stringify([[T - 2 * H, 1, 30, null]]))
  const samples = V.readSamples(dir, []), r = { time: T, asked: 0, seven_day: { used: 30, resetsAt: reset, time: T } }
  const list = every(6, T - 20 * H, T - 19 * H, () => 0).map((s, i) => ({ ...each, id: 'x' + i, t: s.t }))
  const v = V.build({ data: dir, config: ON, reading: r, samples: [...samples, ...every(30, T - 15 * DAY, T - 14 * DAY, h => h, 'seven_day')], events: [...list.map(e => ({ ...e, t: e.t - 14 * DAY, id: e.id + 'b' })), ...list], titles: {}, now: T })
  const week = v.weeks.at(-1)
  near(week.days.reduce((a, d) => a + d.local + d.others, 0), 30, 0.001, 'the days add up to what the account reported')
  assert.ok(week.days.reduce((a, d) => a + d.others, 0) > 15)
  fs.rmSync(dir, { recursive: true, force: true })
})
test('only chats that reported lately count as connected', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'chats '))
  assert.equal(Object.keys(V.readReports(dir, T)).length, 0)
  fs.mkdirSync(path.join(dir, 'chats'))
  for (const [n, ago] of [['a', 30e3], ['b', 100e3], ['c', 10 * 60e3]]) fs.writeFileSync(path.join(dir, 'chats', n + '.json'), JSON.stringify({ time: T - ago }))
  assert.equal(Object.keys(V.readReports(dir, T)).length, 2)
  fs.rmSync(dir, { recursive: true, force: true })
})

test('finished weeks are archived and shown when the transcripts are gone', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'archive ')), file = path.join(dir, 'weeks.json')
  const done = { from: T - 60 * DAY, to: T - 53 * DAY, isNow: false, total: 50, days: [] }, current = { from: T, isNow: true }
  V.saveArchive(file, {}, [done, current])
  const archive = JSON.parse(fs.readFileSync(file, 'utf8'))
  assert.deepEqual(Object.values(archive), [done], 'the current week is not archived')
  const v = V.build({ data: dir, config: ON, reading: reading(6, 87), samples: [], events: [], titles: {}, archive, now: T })
  assert.equal(v.weeks[0].total, 50)
  fs.rmSync(dir, { recursive: true, force: true })
})
test('nothing is invented without data, and closed chats are not shown as waiting', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'view ')), now = T
  fs.mkdirSync(path.join(dir, 'waiting'))
  fs.writeFileSync(path.join(dir, 'waiting', 's1.json'), JSON.stringify({ time: now - 5000, text: 'waiting', until: now + H }))
  fs.writeFileSync(path.join(dir, 'waiting', 's2.json'), JSON.stringify({ time: now - 10 * 60e3, text: 'old', until: now + H }))
  const e = U.parseLine(Buffer.from(row('a', T - H, 2000)))
  const v = V.build({ data: dir, config: ON, reading: reading(6, 87), samples: [], events: [e], titles: { s1: 'Chat 1' }, now })
  assert.deepEqual(v.waiting.map(w => w.title), ['Chat 1'])
  assert.equal(v.limits.five_hour.local, null, 'no calibration, no share')
  assert.deepEqual(v.limits.five_hour.bars.map(b => b.stats.requests), [0, 0, 1], 'each bar knows what this PC did in that hour')
  assert.equal(v.limits.seven_day_fable.known, false)
  assert.equal(v.limits.seven_day_fable.isAbsent, false, 'the app was not asked yet, Fable may still turn up')
  assert.deepEqual(Object.keys(v.periods).sort(), ['five_hour', 'month', 'seven_day', 'today'])
  assert.equal(v.periods.five_hour.requests, 1)
  assert.equal(V.build({ data: dir, config: ON, reading: { ...reading(6, 87), asked: T }, samples: [], events: [], titles: {}, now }).limits.seven_day_fable.isAbsent, true, 'the plan has no Fable limit')
  assert.equal(V.build({ data: dir, config: ON, reading: null, samples: [], events: [], titles: {}, now }).limits.five_hour.known, false)
  fs.rmSync(dir, { recursive: true, force: true })
})
test('cleaning up only removes old leftovers', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'sweep ')), old = new Date(Date.now() - 2 * H)
  for (const n of ['config.json', 'old.tmp', 'new.tmp']) fs.writeFileSync(path.join(dir, n), '')
  for (const n of ['config.json', 'old.tmp']) fs.utimesSync(path.join(dir, n), old, old)
  V.sweep(dir, Date.now())
  assert.deepEqual(fs.readdirSync(dir).sort(), ['config.json', 'new.tmp'])
  fs.rmSync(dir, { recursive: true, force: true })
})

// --- Chats that have cooled down, electricity ---

const answer = (t, tokens, more = {}) => JSON.stringify({ type: 'assistant', timestamp: new Date(t).toISOString(), isSidechain: false, message: { id: 'm' + t, model: 'claude-opus-5-6', usage: { input_tokens: 1000, cache_read_input_tokens: tokens - 2000, cache_creation_input_tokens: 500, output_tokens: 500, cache_creation: { ephemeral_1h_input_tokens: 500, ephemeral_5m_input_tokens: 0 } } }, ...more })
const compacted = (t, tokens) => JSON.stringify({ type: 'system', subtype: 'compact_boundary', timestamp: new Date(t).toISOString(), isSidechain: false, compactMetadata: { preTokens: 900000, postTokens: tokens } })
const CHAT = '11111111-2222-4333-8444-555555555555'
function chatFolder(files) {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'limit-pause-chats-'))
  return Object.entries(files).map(([name, text]) => {
    const file = path.join(dir, name)
    fs.writeFileSync(file, text)
    return { file, size: fs.statSync(file).size, time: T }
  })
}

test('the last request of a chat: size, time and how long the cache lives', () => {
  const last = C.lastRequest([answer(T - 2 * H, 300000), answer(T - H, 400000), answer(T, 90000, { isSidechain: true }), '{"type":"user"}', 'cut off'])
  assert.deepEqual(last, { t: T - H, model: 'claude-opus-5-6', tokens: 400000, ttl: H, cut: null })
  const short = answer(T, 200000).replace('"ephemeral_1h_input_tokens":500', '"ephemeral_1h_input_tokens":0').replace('"ephemeral_5m_input_tokens":0', '"ephemeral_5m_input_tokens":500')
  assert.equal(C.lastRequest([short]).ttl, 5 * 60e3)
  assert.equal(C.lastRequest([answer(T - H, 900000), compacted(T, 30000)]).tokens, 30000, 'after compaction only the summary is left')
  assert.equal(C.lastRequest([compacted(T - H, 30000), answer(T, 200000)]).tokens, 200000)
  assert.equal(C.lastRequest(['', 'x', '{"type":"user"}']), null)
})
test('a chat that stopped in the middle: a limit, an error, and going on afterwards', () => {
  const error = (t, more) => JSON.stringify({ type: 'assistant', timestamp: new Date(t).toISOString(), isApiErrorMessage: true, message: { id: 'e', model: '<synthetic>', usage: { input_tokens: 0, output_tokens: 0 } }, ...more })
  const limit = error(T, { error: 'rate_limit', apiErrorStatus: 429 }), before = answer(T - H, 300000)
  assert.deepEqual([C.lastRequest([before, limit]).cut, C.lastRequest([before, limit]).tokens], [{ t: T, isLimit: true }, 300000])
  assert.deepEqual(C.lastRequest([before, error(T, { error: 'server_error' })]).cut, { t: T, isLimit: false })
  assert.deepEqual(C.lastRequest([before, limit, '{"type":"user"}']).cut, { t: T, isLimit: true })
  assert.equal(C.lastRequest([before, limit, answer(T + H, 310000)]).cut, null, 'it went on')
  assert.equal(C.lastRequest([before, error(T, { error: 'rate_limit', isSidechain: true })]).cut, null, 'only a subagent')
})
test('a chat cools down an hour after the last request', () => {
  const at = t => C.readChats({ transcripts: chatFolder({ [CHAT + '.jsonl']: answer(t, 300000) + '\n' }), titles: { [CHAT]: 'Bus' }, now: T })[0]
  assert.equal(at(T - H + 1000).isCold, false)
  assert.equal(at(T - H).isCold, true)
  assert.deepEqual([at(T - 2 * H).title, at(T - 2 * H).coldAt], ['Bus', T - H])
})
test('small chats, old chats and subagents are not listed', () => {
  const list = files => C.readChats({ transcripts: chatFolder(files), titles: {}, now: T })
  assert.equal(list({ [CHAT + '.jsonl']: answer(T, 99000) }).length, 0)
  assert.equal(list({ [CHAT + '.jsonl']: answer(T - 8 * DAY, 500000) }).length, 0)
  assert.equal(list({ 'agent-a1b2c3.jsonl': answer(T, 500000) }).length, 0)
  assert.equal(list({ [CHAT + '.jsonl']: answer(T - DAY, 500000) + '\n' + '{"type":"x","pad":"' + 'y'.repeat(300000) + '"}\n' }).length, 1, 'the last request can be far from the end')
})
test('an open chat knows its cache better than the transcript', () => {
  const transcripts = chatFolder({ [CHAT + '.jsonl']: answer(T - 2 * H, 300000) })
  const read = report => C.readChats({ transcripts, reports: { [CHAT]: report }, titles: {}, now: T })
  assert.equal(read({ time: T - 1000, expiresAt: T + H })[0].isCold, false)
  assert.equal(read({ time: T - 10 * 60e3, expiresAt: T + H })[0].isCold, true, 'an old report says nothing')
  assert.equal(read({ time: T - 1000, hasSummary: true }).length, 0, 'a prepared summary makes coming back cheap')
  assert.equal(read({ time: T - 1000 }).length, 1)
})
test('a chat is warm again as soon as somebody came back to it', () => {
  const minute = 60e3, transcripts = chatFolder({ [CHAT + '.jsonl']: answer(T, 300000) }), last = C.lastRequest([answer(T, 300000)])
  // The report was made before the answer: the chat was cold then.
  const before = { time: T - 30e3, expiresAt: T - 3 * H, hasSummary: true }
  assert.deepEqual(C.cooling(last, before, T + 1000), { coldAt: T + H, isReady: false })
  assert.equal(C.readChats({ transcripts, reports: { [CHAT]: before }, titles: {}, now: T + 1000 })[0]?.isCold, false)
  // The next one knows the exact time, also after an answer that took longer than the cache lives.
  assert.equal(C.cooling(last, { time: T + 30e3, expiresAt: T + H - 20e3 }, T + minute).coldAt, T + H - 20e3)
  assert.equal(C.cooling(last, { time: T + 30e3, expiresAt: T - 5000 }, T + minute).coldAt, T)
  // Claude Code has put its summary in place of a cold chat and works on the answer: reports still speak of the old cache.
  const summary = C.lastRequest([answer(T - 3 * H, 450000), compacted(T, 23000)])
  assert.deepEqual(C.cooling(summary, { time: T + 30e3, expiresAt: T - 2 * H, hasSummary: true }, T + minute), { coldAt: T + H, isReady: false })
})
test('coming back to a cold chat costs much more than to a warm one', () => {
  const chat = { model: 'claude-opus-5-6', tokens: 500000, isShort: false }
  const cold = C.priceOf({ ...chat, isCold: true }, null, T), warm = C.priceOf({ ...chat, isCold: false }, null, T)
  assert.ok(Math.abs(cold.cost - 4) < 1e-9 && Math.abs(warm.cost - 0.1) < 1e-9)
  assert.ok(Math.abs(cold.kwh - 0.245) < 1e-9 && Math.abs(warm.kwh - 0.0195) < 1e-9)
  assert.equal(cold.percent, null, 'no percentages until the limit is calibrated')
  assert.equal(C.rates(['claude-opus-5-6', null], null, T), null)
  assert.equal(C.newChat([], null), null)
})
test('the band only warns about a big chat that is cold and has no summary', () => {
  const cache = { expiresAt: T, recacheTokens: 640000 }, rates = { models: { a: 2 }, any: 4 }
  assert.deepEqual(P.coldChat(cache, false, T, rates, 'a'), { tokens: 640000, percent: 1.28 })
  assert.equal(P.coldChat(cache, false, T, rates, 'b').percent, 2.56)
  assert.equal(P.coldChat(cache, false, T, null, 'a').percent, null)
  const real = { models: { 'claude-opus-5': 3, 'claude-opus-5-5': 2.5, 'claude-opus-5-6': 2 }, any: 9 }, percent = model => P.coldChat({ ...cache, recacheTokens: 1e6 }, false, T, real, model).percent
  for (const name of ['claude-opus-5-6', 'claude-opus-5-6[1m]', 'Opus 5.6', 'opus', 'opus[1m]']) assert.equal(percent(name), 2, name)
  assert.equal(percent('Opus 5.5'), 2.5)
  assert.equal(percent('claude-opus-5'), 3)
  for (const name of ['', undefined, 'sonnet']) assert.equal(percent(name), 9, 'an unknown model gets the usual rate')
  assert.equal(P.coldChat({ recacheTokens: 640000 }, false, T, null, 'a').tokens, 640000)
  for (const c of [undefined, {}, { ...cache, expiresAt: T + 1 }, { ...cache, recacheTokens: 99999 }]) assert.equal(P.coldChat(c, false, T, rates, 'a'), null)
  assert.equal(P.coldChat(cache, true, T, rates, 'a'), null)
  assert.equal(P.explainCold({ tokens: 640000, percent: 1.28 }), 'This chat has cooled down. The next message will process 640K tokens again, about 1.3% of the 5-hour limit')
  assert.equal(P.explainCold({ tokens: 640000, percent: 1.28 }, 'ru'), 'Чат остыл. Следующее сообщение заново обработает 640 тыс. токенов, это около 1,3% лимита за 5 часов')
  assert.equal(P.explainCold({ tokens: 640000, percent: null }, 'ru'), 'Чат остыл. Следующее сообщение заново обработает 640 тыс. токенов')
})
test('electricity: from tokens, also for weeks saved by earlier versions', () => {
  assert.ok(Math.abs(U.energy({ in: 1e6, out: 1e6, read: 1e6, write: 1e6 }) - 2.869) < 1e-9)
  const stats = { requests: 1, in: 0, out: 1e6, read: 0, write: 0, cost: 1 }
  const archive = { 5: { from: 5, to: 6, stats, days: [{ from: 5, to: 6, stats }, { from: 6, to: 7, isFuture: true }] } }
  const view = V.build({ data: os.tmpdir(), config: ON, reading: null, samples: [], events: [], titles: {}, archive, now: T })
  assert.equal(view.weeks[0].stats.kwh, 1.95)
  assert.equal(view.weeks[0].days[0].stats.kwh, 1.95)
  assert.equal(archive[5].stats.kwh, undefined, 'the archive that was read stays as it was')
  assert.equal(view.chats, null, 'no list until the transcripts are read')
})
test('the price of a kilowatt-hour is optional', () => {
  assert.equal(P.cleanConfig({ kwhPrice: 5.2 }).kwhPrice, 5.2)
  for (const bad of [undefined, null, 0, -1, '5', NaN]) assert.equal(P.cleanConfig({ kwhPrice: bad }).kwhPrice, null)
  assert.deepEqual([P.cleanConfig({}).currency, P.cleanConfig({}).kwhPrices], [null, {}])
  // A price that was deleted stays deleted, it is not the same as one that was never entered.
  const config = P.cleanConfig({ currency: 'EUR', kwhPrices: { EUR: null, USD: 0.2, RUB: 'five', GBP: -1 } })
  assert.deepEqual([config.currency, config.kwhPrices], ['EUR', { EUR: null, USD: 0.2, RUB: null, GBP: null }])
  for (const bad of [null, 5, 'x', []]) assert.equal(typeof P.cleanConfig({ kwhPrices: bad }).kwhPrices, 'object')
})

// --- Colors in the sidebar of the Claude app ---

test('a row of the sidebar is found by its title', () => {
  const s = (id, title, usedAt, more = {}) => ({ id, chat: 'c' + id, title, usedAt, isArchived: false, ...more })
  const titles = R.byTitle([s('1', 'Bus', 10), s('1', 'Bus', 30, { chat: 'later copy' }), s('2', 'Bus', 20), s('3', 'Bus (site)', 5), s('4', 'Old', 50, { isArchived: true }), s('5', '', 60)])
  assert.deepEqual(titles.get('Bus').map(c => c.chat), ['later copy', 'c2'], 'one chat saved twice is still one chat')
  assert.deepEqual([...titles.keys()].sort(), ['Bus', 'Bus (site)'])
  const find = rows => Object.fromEntries(Object.entries(R.findChats(rows, titles)).map(([k, c]) => [k, c.chat]))
  const rows = [{ key: 'a', name: 'Bus', isTitle: true }, { key: 'b', name: 'Bus (site) Forked from Bus', isTitle: false }, { key: 'c', name: 'Bus', isTitle: true }, { key: 'd', name: 'Bus', isTitle: true }]
  assert.deepEqual(find(rows), { a: 'later copy', b: 'c3', c: 'c2' }, 'same titles go by the last use, an extra row stays without colors')
  assert.deepEqual(find([{ key: 'a', name: 'Bus 2', isTitle: true }]), {}, 'a title that is known for sure is not shortened')
  assert.deepEqual(find([{ key: 'a', name: 'Bus  Running', isTitle: false }]), { a: 'later copy' })
  assert.deepEqual(find([{ key: 'a', name: '', isTitle: false }, { key: 'b', name: 'New', isTitle: false }]), {})
})
test('only changed files of the app are read again', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'limit-pause-rows-')), file = path.join(dir, 'account', 'local_1.json')
  fs.mkdirSync(path.dirname(file))
  const save = (title, time) => { fs.writeFileSync(file, title === null ? '{"sessionId":' : JSON.stringify({ sessionId: 'local_1', cliSessionId: 'x', title, lastActivityAt: 5 })); fs.utimesSync(file, time, time) }
  save(' Bus  2 ', 100)
  fs.writeFileSync(path.join(dir, 'other.json'), '{}')
  const first = R.readSessions([dir, path.join(dir, 'missing')])
  assert.deepEqual([...first.values()].map(s => [s.id, s.chat, s.title, s.usedAt, s.isArchived]), [['local_1', 'x', 'Bus 2', 5, false]])
  assert.equal(R.readSessions([dir], first).get(file), first.get(file), 'unchanged')
  save('Car', 200)
  const second = R.readSessions([dir], first)
  assert.equal(second.get(file).title, 'Car')
  save(null, 300)
  assert.equal(R.readSessions([dir], second).get(file).title, 'Car', 'half a file: the app is writing it')
  fs.rmSync(dir, { recursive: true, force: true })
  assert.equal(R.readSessions([dir], second).size, 0)
})
test('what a chat has spent: each request once, new lines only, a fork without what it has copied', async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'limit-pause-spent-')), file = path.join(dir, 'a.jsonl'), had = R.nothing()
  const total = (begin, h = had) => { const s = R.spent(h, begin); return [s.requests, s.in + s.out + s.read + s.write] }
  fs.writeFileSync(file, answer(T, 1000000) + '\n' + answer(T, 1000000) + '\n' + answer(T + H, 200000) + '\n' + answer(T + 2 * H, 5000).slice(0, 40))
  assert.equal(await R.count([file, path.join(dir, 'missing.jsonl')], had, 0, () => true), true)
  assert.deepEqual(total(0), [2, 1200000])
  assert.deepEqual(total(T + 1), [1, 200000])
  const read = had.files[file]
  fs.writeFileSync(file, fs.readFileSync(file, 'utf8') + answer(T + 2 * H, 5000).slice(40) + '\n')
  assert.equal(await R.count([file], had, 0, () => true), true)
  assert.deepEqual(total(0), [3, 1205000], 'the line that was not finished before')
  assert.ok(had.files[file] > read)
  assert.equal(await R.count([file], R.nothing(), 0, () => false), false, 'the mouse has moved on')
  // A long chat: most requests are settled, and that must not change the sum, not even when a file repeats them.
  const long = Array.from({ length: 700 }, (_, i) => answer(T + i * 1000, 10000 + i)), sumOf = from => long.reduce((a, _, i) => a + (i >= from ? 10000 + i : 0), 0)
  fs.writeFileSync(path.join(dir, 'long.jsonl'), long.join('\n') + '\n')
  fs.writeFileSync(path.join(dir, 'copy.jsonl'), long.slice(0, 300).join('\n') + '\n')
  const big = R.nothing(), fork = R.nothing()
  await R.count([path.join(dir, 'long.jsonl'), path.join(dir, 'copy.jsonl')], big, 0, () => true)
  assert.deepEqual(total(0, big), [700, sumOf(0)])
  assert.ok(big.events.size <= 200 && big.seen.size >= 500)
  assert.deepEqual(total(0, R.unpack(JSON.parse(JSON.stringify(R.pack(big))))), [700, sumOf(0)], 'survives the file')
  await R.count([path.join(dir, 'long.jsonl')], fork, T + 100 * 1000, () => true)
  assert.deepEqual(total(T + 100 * 1000, fork), [600, sumOf(100)])
  assert.equal(R.readSession(path.join(dir, 'missing')), null)
  const copied = path.join(dir, 'local_2.json')
  fs.writeFileSync(copied, JSON.stringify({ sessionId: 'local_2', forkedFromSessionId: 'local_1', createdAt: 77, turnOpenAt: 88 }))
  assert.deepEqual([R.readSession(copied, 5).begin, R.readSession(copied, 5).busySince, R.readSession(copied, 5).time], [77, 88, 5])
  fs.rmSync(dir, { recursive: true, force: true })
})
test('percent for the next message in a cold and in a warm chat', () => {
  const s = R.shares(500000, 'claude-opus-5-6', { models: { 'claude-opus-5-6': 2 }, any: 3 })
  assert.ok(Math.abs(s.cold - 1) < 1e-9 && Math.abs(s.warm - 0.025) < 1e-9)
  assert.equal(R.shares(500000, null, { models: {}, any: 3 }).cold, 1.5)
  assert.deepEqual(R.shares(500000, 'claude-opus-5-6', null), { cold: null, warm: null })
})
test('the feeder answers about the rows, notices changes and ends with its input', async () => {
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'limit-pause-feed-')), at = (...p) => { const f = path.join(home, ...p); fs.mkdirSync(path.dirname(f), { recursive: true }); return f }
  const now = Date.now(), transcript = at('claude', 'projects', 'p', CHAT + '.jsonl')
  fs.writeFileSync(at('app', 'Claude', 'claude-code-sessions', 'a', 'b', 'local_1.json'), JSON.stringify({ sessionId: 'local_1', cliSessionId: CHAT, title: 'Автобус', model: 'claude-opus-5-6', lastActivityAt: now }))
  fs.mkdirSync(path.join(home, 'app', 'Claude', 'local-agent-mode-sessions'))
  fs.writeFileSync(transcript, answer(now - 2 * H, 300000) + '\n')
  fs.writeFileSync(at('claude', 'limit-pause', 'rates.json'), '{"models":{},"any":2}')
  const feeder = spawn(process.execPath, [fileURLToPath(new URL('../src/rows.mjs', import.meta.url)), path.join(home, 'claude', 'limit-pause')], { env: { ...process.env, APPDATA: path.join(home, 'app'), LOCALAPPDATA: home }, stdio: ['pipe', 'pipe', 'inherit'] })
  const ended = new Promise(done => feeder.on('exit', done)), lines = [], waiting = []
  let rest = ''
  feeder.stdout.setEncoding('utf8').on('data', d => { const parts = (rest + d).split('\n'); rest = parts.pop(); for (const p of parts) (waiting.shift() ?? (x => lines.push(x)))(JSON.parse(p)) })
  const next = () => lines.shift() ?? new Promise(done => waiting.push(done)), K = '0 Автобус'
  feeder.stdin.write(JSON.stringify([{ key: K, name: 'Автобус', isTitle: true }, { key: '0 New', name: 'New', isTitle: false }]) + '\n')
  const { rows: first } = await next()
  assert.deepEqual(Object.keys(first), [K])
  assert.deepEqual([first[K].tokens, first[K].coldAt, first[K].lives, first[K].isReady, first[K].isBusy], [300000, now - H, H, false, false])
  assert.ok(Math.abs(first[K].cold - 0.6) < 1e-9)
  let t = Date.now()
  fs.appendFileSync(transcript, answer(now, 310000) + '\n')
  const { rows: second } = await next()
  assert.deepEqual([second[K].tokens, second[K].coldAt], [310000, now + H])
  assert.ok(Date.now() - t < 1500, 'a new answer took ' + (Date.now() - t) + ' ms to be noticed')
  t = Date.now()
  fs.writeFileSync(at('app', 'Claude', 'claude-code-sessions', 'a', 'b', 'local_1.json'), JSON.stringify({ sessionId: 'local_1', cliSessionId: CHAT, title: 'Автобус', turnOpenAt: now, lastActivityAt: now }))
  assert.equal((await next()).rows[K].isBusy, true)
  assert.ok(Date.now() - t < 1500, 'the start of the work took ' + (Date.now() - t) + ' ms to be noticed')
  fs.writeFileSync(at('claude', 'projects', 'p', CHAT, 'subagents', 'agent-1.jsonl'), answer(now + 1, 50000) + '\n')
  feeder.stdin.write(JSON.stringify({ about: K }) + '\n')
  const { about } = await next()
  assert.deepEqual([about.key, about.requests, about.tokens], [K, 3, 660000], 'with the subagent')
  assert.ok(about.cost > 0 && about.kwh > 0)
  feeder.stdin.end()
  assert.equal(await ended, 0)
  assert.equal(JSON.parse(fs.readFileSync(path.join(home, 'claude', 'limit-pause', 'stats', 'spent.json'), 'utf8'))[0][0], CHAT, 'what was counted is saved')
  fs.rmSync(home, { recursive: true, force: true })
})

// --- The journal ---

const chatty = (t, tokens, sid = 's1', model = 'claude-opus-5-6') => ({ kind: 'q', t, id: 'r' + t + sid, model, sid, in: 0, out: 0, read: 0, w5: 0, w1h: tokens, fast: false })
const priceAll = (dollars, from = -Infinity) => [{ from, prices: Object.fromEntries(P.WINDOWS.map(w => [w, { prices: { 'claude-opus-5-6': dollars[w] ?? 1 }, any: dollars[w] ?? 1 }])) }]
const DEAR = { five_hour: 1, seven_day: 8, seven_day_fable: 4 } // dollars for a percent
const LATE = Date.parse('2027-02-10T12:00:00Z') // no promotion
function folders(names) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'journal '))
  return { root, shared: fs.mkdirSync(path.join(root, 'shared'), { recursive: true }), ...Object.fromEntries(names.map(n => [n, path.join(root, n)])) }
}

test('the journal: lines survive the trip to a file, and foreign files are not trusted', () => {
  const used = { hour: LATE, model: 'claude-opus-5-6', requests: 3, messages: 1, in: 10, out: 20, read: 30, w5: 40, w1h: 50, cost: 1.2346, five_hour: 2.5, seven_day: 0.3125, seven_day_fable: 0 }
  const grown = { hour: LATE, five_hour: 7, seven_day: null, seven_day_fable: 0.5, isRough: true }
  assert.deepEqual([J.decodeRow(J.encodeRow(used)), J.decodeRow(J.encodeRow(grown))], [used, grown])
  for (const bad of ['', 'u', 'u\tyesterday\tm' + '\t1'.repeat(11), 'a\t2027-02-10T12:30\t1\t1\t1\t0', 'x\t2027-02-10T12:00\t1\t1\t1\t0', 'u\t2027-02-10T12:00\tm\t1']) assert.equal(J.decodeRow(bad), null, bad)
  const odd = J.decodeRow('u\t2027-02-10T12:00\tm' + '\t-5'.repeat(6) + '\tNaN\tInfinity\tx\t1e999\t')
  assert.ok(Object.entries(odd).every(([k, v]) => k === 'model' || Number.isFinite(v) && v >= 0))
})
test('the journal: hours of this device, in tokens, dollars and percent', () => {
  const events = [chatty(LATE + 60e3, 1e6), chatty(LATE + 50 * 60e3, 0.5e6), chatty(LATE + H, 2e6), { ...chatty(LATE + 5, 0), kind: 'm', model: '' }]
  const rows = J.linesOf({ events, parts: priceAll(DEAR), samples: [], anchor: LATE + 3 * DAY }).filter(r => r.model !== undefined)
  assert.deepEqual(rows.map(r => [(r.hour - LATE) / H, r.requests, r.messages, r.w1h, r.cost, r.five_hour, r.seven_day]), [[0, 2, 0, 1.5e6, 12, 12, 1.5], [1, 1, 0, 2e6, 16, 16, 2], [0, 0, 1, 0, 0, 0, 0]])
  assert.deepEqual(J.linesOf({ events, parts: null, samples: [], anchor: null }).map(r => r.five_hour), [0, 0, 0], 'dollars and tokens count even before the limits are calibrated')
})
test('the journal: nothing that was written is lost when transcripts and readings disappear', () => {
  const line = (hour, out, more) => ({ hour, model: 'm', requests: 1, messages: 0, out, ...more }), grown = (hour, five_hour) => ({ hour, five_hour, seven_day: 0, seven_day_fable: 0 })
  const old = [line(LATE - 40 * DAY, 5), line(LATE - H, 5), grown(LATE - 40 * DAY, 9), grown(LATE - 2 * DAY, 9), grown(LATE - H, 9)]
  const next = J.join(old, [line(LATE - H, 3), line(LATE, 7), grown(LATE - 2 * DAY, 1), grown(LATE - H, 12)], LATE)
  assert.deepEqual(next.map(r => [(r.hour - LATE) / H, r.model ?? 'all', r.out ?? r.five_hour]), [[-960, 'all', 9], [-960, 'm', 5], [-48, 'all', 9], [-1, 'all', 12], [-1, 'm', 5], [0, 'm', 7]])
})
test('the journal: devices that share a folder see each other, and nothing but numbers gets there', () => {
  const at = folders(['one', 'two', 'three']), now = LATE + 2 * H, shared = path.join(at.root, 'shared')
  const run = (dir, device, events, account = 'aaaa1111', when = now) => {
    const config = P.cleanConfig({ device, shared }), book = J.open({ data: dir, config, account, now: when, memory: {} }), parts = priceAll(DEAR)
    J.weigh(book, parts, when)
    J.write(book, { events, titles: { s1: 'Secret plan', s2: 'Other secret' }, parts, samples: [], anchor: LATE + DAY, now: when, isAll: true })
    return book
  }
  run(at.two, 'Laptop', [chatty(LATE, 1e6, 's2')])
  run(at.three, 'Of another account', [chatty(LATE, 9e6)], 'bbbb2222')
  const book = run(at.one, 'Desk', [chatty(LATE, 2e6), chatty(LATE + H, 1e6)])
  assert.deepEqual([book.name, book.devices.map(d => d.name)], ['Desk', ['Laptop']])
  const laptop = book.devices[0]
  assert.deepEqual([J.totals(laptop.rows, LATE, LATE + H).cost, J.totals(laptop.rows, LATE + H).cost], [8, 0])
  near(laptop.lists.five_hour.reduce((a, c) => a + c.percent, 0), 8, 1e-9, 'dollars of the other device in percent')
  const texts = fs.readdirSync(shared).map(f => fs.readFileSync(path.join(shared, f), 'utf8')).join()
  assert.ok(!/secret/i.test(texts) && !fs.readdirSync(shared).some(f => /chats/.test(f)))
  // A copy of the folder on another computer must not write into the files of the first one.
  fs.writeFileSync(path.join(at.one, 'journal/data/device.json'), JSON.stringify({ id: book.id, host: 'another PC' }))
  assert.notEqual(J.open({ data: at.one, config: P.cleanConfig({}), now, memory: {} }).id, book.id)
  assert.equal(J.open({ data: at.one, config: P.cleanConfig({ shared: path.join(at.root, 'gone') }), now, memory: {} }).isLost, true)
  fs.rmSync(at.root, { recursive: true, force: true })
})
test('the journal: broken files of other devices do no harm', () => {
  const at = folders(['one']), shared = path.join(at.root, 'shared')
  for (const [n, text] of [['12345678.json', '{'], ['22345678.json', '[]'], ['32345678.json', JSON.stringify({ id: 'other', time: 1 })], ['42345678.json', JSON.stringify({ id: '42345678', time: LATE, name: 'x'.repeat(500) + '\n', parts: 'none' })], ['42345678 2027-02.tsv', 'rubbish\n\u0000\nu\t1\t2\n'], ['notes.txt', 'hello']]) fs.writeFileSync(path.join(shared, n), text)
  const book = J.open({ data: at.one, config: P.cleanConfig({ shared }), now: LATE, memory: {} })
  assert.deepEqual(book.devices.map(d => [d.id, d.name.length, d.rows.length]), [['42345678', 40, 0]])
  J.weigh(book, S.learn(priceAll(DEAR), book.devices), LATE)
  assert.deepEqual(J.byMonth(book, LATE), [])
  fs.rmSync(at.root, { recursive: true, force: true })
})
test('the journal: a percent is measured best by the device that worked alone', () => {
  const mine = priceAll({ ...DEAR, five_hour: 0.2 }), theirs = S.report(priceAll(DEAR))
  assert.equal(S.learn(mine, [{ parts: theirs }])[0].prices.five_hour.prices['claude-opus-5-6'], 1)
  assert.equal(S.learn(priceAll({ five_hour: 2 }), [{ parts: theirs }])[0].prices.five_hour.any, 2, 'a smaller one says nothing')
  assert.equal(S.learn(priceAll(DEAR), [{ parts: S.report(priceAll({ five_hour: 500 })) }])[0].prices.five_hour.any, 1, 'nonsense is ignored')
  assert.equal(S.learn(priceAll(DEAR), [{ parts: [{ from: 'x', prices: { five_hour: { 'claude-opus-5-6': '9' } } }] }, {}])[0].prices.five_hour.any, 1)
  const changed = [...priceAll({ five_hour: 1 }), ...priceAll({ five_hour: 4 }, LATE)], early = S.learn(priceAll({ five_hour: 0.5 }, -Infinity).concat(priceAll({ five_hour: 3 }, LATE + 60e3)), [{ parts: S.report(changed) }])
  assert.deepEqual(early.map(p => p.prices.five_hour.any), [1, 4], 'each size of the limit is compared with the same one')
})
test('the journal: who spent how much in a month, and the hours add up to it', () => {
  const rows = [], used = (hour, five, week) => rows.push({ hour, model: 'm', requests: 1, messages: 1, in: 0, out: 10, read: 0, w5: 0, w1h: 0, cost: 1, five_hour: five, seven_day: week, seven_day_fable: 0 })
  const grown = (hour, five, week, isRough = false) => rows.push({ hour, five_hour: five, seven_day: week, seven_day_fable: 0, isRough })
  for (let h = 0; h < 48; h++) { const t = LATE + h * H; used(t, 5, 0.5); grown(t, h % 2 ? 3 : 11, h % 2 ? 0 : 1.5) } // the percentages come late: 14 in two hours, 10 of them are ours
  const other = { id: 'b', name: 'Laptop', rows: [{ ...rows[0], five_hour: 1, seven_day: 0.1 }, { hour: LATE, five_hour: 50, seven_day: 5, seven_day_fable: 0, isRough: false }] }
  const book = { id: 'a', name: 'Desk', rows, devices: [other], folder: '', dir: '' }, [m] = J.byMonth(book, LATE + 3 * DAY)
  near(m.total, 24 * 1.5, 1e-9, 'what the account reported'); near(m.local, 24, 1e-9); near(m.devices.b, 0.1, 1e-9); near(m.others, 24 * 1.5 - 24 - 0.1, 1e-9, 'everybody else')
  assert.deepEqual([m.stats.requests, m.stats.devices.b.requests, m.isNow], [48, 1, true])
  const files = J.tables(book, { lang: 'en', chats: () => [{ hour: LATE, title: '=cmd|x', cost: 1 }] }), hourly = files['Journal 2027-02.csv'].split('\r\n').slice(1, -1).map(l => l.split(','))
  const sum = who => hourly.filter(r => r[2] === who).reduce((a, r) => a + +r[5], 0)
  near(sum('Desk'), m.local, 0.2); near(sum('others'), m.others, 0.3, 'the rows of the others add up to the month')
  assert.match(files['Totals by month.csv'], /February 2027,Desk,24,66\.7,48,48,480,48,/)
  assert.ok(files['Journal 2027-02.csv'].includes("'=cmd|x 100%"), 'a title must not become a formula')
  assert.match(J.tables(book, { lang: 'ru' })['Итоги по месяцам.csv'], /февраль 2027;Desk;24;66,7;/)
})
