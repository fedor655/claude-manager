import { expect, mock, test } from 'claude-code/testing'

const BAND = {
  plugin: 'limit-pause',
  component: 'AbovePrompt',
  requestId: 'band',
  props: {
    hasSurvey: false,
    isCollapsed: false,
    isWorking: true,
    maxRows: 10,
    bodyColumns: 100,
    scroll: { offset: 0, bodyRows: 10 },
    view: {},
  },
} as const

const TEXT = '5-hour usage is 85%, your threshold is 80%. Resuming at 18:00'

test('a paused chat shows the reason and a button', async ($, on) => {
  on('state.get', ($, e) => ({ value: { value: e.key === 'hold' ? { text: TEXT, until: 1, lang: 'en' } : null, version: 1 } }))
  for (const surface of ['desktop', 'terminal', 'vscode', 'mobile'] as const) {
    const ui = await $.ui.mount({ ...BAND, surface })
    expect((await ui.find({ type: 'Text', text: /Claude Manager/ }))?.text).toBe(`Claude Manager: ${TEXT}`)
    expect(await ui.find({ key: 'continue' })).toBeDefined()
    await ui.press({ key: 'continue' })
    await ui.unmount()
  }
})

test('there is no band without a pause', async ($, on) => {
  on('state.get', () => ({ value: { value: null, version: 1 } }))
  for (const surface of ['desktop', 'terminal'] as const) {
    const ui = await $.ui.mount({ ...BAND, surface })
    expect(await ui.find({ key: 'continue' })).toBeUndefined()
    await ui.unmount()
  }
})

test('a chat that has cooled down says what the next message costs, but not while it works', async ($, on) => {
  const text = 'This chat has cooled down.'
  on('state.get', ($, e) => ({ value: { value: e.key === 'cold' ? { text, lang: 'en' } : null, version: 1 } }))
  for (const surface of ['desktop', 'terminal'] as const) {
    const ui = await $.ui.mount({ ...BAND, props: { ...BAND.props, isWorking: false }, surface })
    expect((await ui.find({ type: 'Text', text: /cooled down/ }))?.text).toBe(text)
    expect(await ui.find({ key: 'hide' })).toBeDefined()
    await ui.unmount()
    const busy = await $.ui.mount({ ...BAND, surface })
    expect(await busy.find({ key: 'hide' })).toBeUndefined()
    await busy.unmount()
  }
})

const NOW = 1_800_000_000_000

test('the mod notices by itself that the chat has cooled down and reports it to the window', async ($, on) => {
  const caches = [
    { cache: { isWarm: false, expiresAt: NOW - 1000, ttl: '1h', recacheTokens: 640_000 }, isCold: true },
    { cache: { isWarm: true, expiresAt: NOW + 1000, ttl: '1h', recacheTokens: 640_000 }, isCold: false },
    { cache: { isWarm: false, expiresAt: NOW - 1000, ttl: '1h', recacheTokens: 40_000 }, isCold: false },
    { cache: undefined, isCold: false },
  ] as const
  let promptCache: (typeof caches)[number]['cache']
  let band: unknown = null
  const files: Record<string, string> = {}
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('session.usage', () => ({ value: { startedAt: NOW, context: { window: 1_000_000 }, rateLimits: [], promptCache } }))
  on('session.id', () => ({ value: 'chat' }))
  on('session.model', () => ({ value: 'Opus 5.6' }))
  on('clock.now', () => ({ value: NOW }))
  on('clock.every', () => ({ value: undefined }))
  on('clock.after', () => ({ value: undefined }))
  on('fs.read', (_, e) => {
    if (e.path.endsWith('rates.json')) return { value: '{"models":{"claude-opus-5-6":2},"any":4}' }
    if (e.path.endsWith('config.json')) return { value: '{"lang":"ru"}' }
    throw new Error('no such file')
  })
  on('fs.write', (_, e) => {
    files[e.path.replace(/\\/g, '/').replace(/^.*limit-pause\//, '')] = String(e.text)
    return { value: undefined }
  })
  on('fs.rename', () => ({ value: undefined }))
  on('state.get', () => ({ value: { value: null, version: 1 } }))
  on('state.set', (_, e) => {
    if (e.key === 'cold') band = e.value
    return { value: { isSet: true, version: 2 } }
  })
  for (const c of caches) {
    promptCache = c.cache
    band = null
    await $.session.start({ cwd: '/', surface: 'desktop', isInteractive: true })
    const text = JSON.stringify(band) ?? ''
    expect(text.includes('Чат остыл. Следующее сообщение заново обработает 640 тыс. токенов, это около 1,3% лимита за 5 часов')).toBe(c.isCold)
  }
  const report = Object.entries(files).find(([name]) => name.startsWith('chats/chat.json'))?.[1]
  expect(JSON.parse(report ?? '{}')).toEqual({ time: NOW, expiresAt: NOW - 1000, hasSummary: false, model: 'Opus 5.6' })
})

test('without a window one chat keeps the journal going, and not more often than needed', async ($, on) => {
  const clock = mock.clock(on, { now: NOW })
  const runs: string[] = []
  let writtenAt = NOW - 60_000 // a window has just been closed
  on('session.start', (_, e) => ({ cwd: e.cwd }))
  on('session.usage', () => ({ value: { startedAt: NOW, context: { window: 1_000_000 }, rateLimits: [], promptCache: undefined } }))
  on('session.id', () => ({ value: 'chat' }))
  on('session.model', () => ({ value: 'Opus 5.6' }))
  on('state.get', () => ({ value: { value: null, version: 1 } }))
  on('state.set', () => ({ value: { isSet: true, version: 2 } }))
  on('fs.rename', () => ({ value: undefined }))
  on('fs.read', (_, e) => {
    if (e.path.endsWith('node.txt')) return { value: 'C:\\node\\node.exe\r\n' }
    throw new Error('no such file')
  })
  on('fs.stat', (_, e) => {
    if (e.path.replace(/\\/g, '/').endsWith('journal/at')) return { value: { kind: 'file', size: 0, mtimeMs: writtenAt } }
    throw new Error('no such file')
  })
  on('fs.write', (_, e) => {
    if (e.path.replace(/\\/g, '/').endsWith('journal/at')) writtenAt = clock.now()
    return { value: undefined }
  })
  on('process.run', (_, e) => {
    runs.push(e.argv.map(a => a.replace(/^.*[\\/]/, '')).join(' '))
    return { value: { exitCode: 0, stdout: '', stderr: '' } }
  })
  await $.session.start({ cwd: '/', surface: 'desktop', isInteractive: true })
  await clock.advance(5 * 60_000)
  expect(runs).toEqual([])
  await clock.advance(6 * 60_000)
  expect(runs).toEqual(['node.exe collect.mjs --journal'])
  await clock.advance(5 * 60_000)
  expect(runs.length).toBe(1)
  await clock.advance(6 * 60_000)
  expect(runs.length).toBe(2)
})
