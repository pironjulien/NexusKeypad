// Claude's usage module (connecteurs/hooks/quota.ts and its public mod claude-quota/.../register.ts): a usage that
// cannot be read or written never rejects the session's own handlers. Loaded as written, by Node's type stripping;
// skipped on a Node that cannot load TypeScript.
const test = require('node:test')
const assert = require('node:assert')
const path = require('node:path')
const { pathToFileURL } = require('node:url')

const modules = [
  ['connecteurs/hooks/quota.ts', 'quotaAtStart', 'quotaMeasure'],
  ['claude-quota/nexuskeypad-quota/hooks/register.ts', 'quotaAuDemarrage', 'quotaMesure'],
]
const typescript = process.features.typescript ? false : 'this Node does not load TypeScript files'

function engine({ usage, write }) {
  return {
    plugin: { root: 'C:\\Users\\u\\.claude\\plugins\\cache\\x' },
    session: { usage, id: async () => 'session-1' },
    fs: { write },
  }
}

for (const [file, start, measure] of modules) {
  const load = () => import(pathToFileURL(path.join(__dirname, '..', file)).href)

  test(`${file}: an unreadable usage does not reject the start`, { skip: typescript }, async () => {
    const quota = await load()
    await quota[start](engine({ usage: async () => { throw new Error('usage unavailable') }, write: async () => undefined }))
    await quota[start](engine({ usage: async () => undefined, write: async () => undefined }))
  })

  test(`${file}: a refused write does not reject the start or the measure`, { skip: typescript }, async () => {
    const quota = await load()
    const windows = [{ kind: 'five_hour', percentUsed: 12, resetsAt: '2026-12-01T10:00:00Z' }]
    const refused = engine({ usage: async () => ({ rateLimits: windows }), write: async () => { throw new Error('disk full') } })
    await quota[start](refused)
    await quota[measure](refused, { changed: ['rateLimits'], rateLimits: windows })
    await quota[measure](refused, { changed: null })
  })

  test(`${file}: the measured windows are written for the pad`, { skip: typescript }, async () => {
    const quota = await load()
    const written = []
    const $ = engine({
      usage: async () => ({ rateLimits: [{ kind: 'five_hour', percentUsed: 12, resetsAt: 'R' }, { kind: 'seven_day', percentUsed: 40 }] }),
      write: async (file, text) => { written.push([file, JSON.parse(text)]) },
    })
    await quota[start]($)
    assert.strictEqual(written.length, 1)
    assert.strictEqual(written[0][0], 'C:/Users/u/.nexus/trinite/quota-claude.json')
    assert.deepStrictEqual(written[0][1].cinq, { pourcent: 12, remise: 'R' })
    assert.deepStrictEqual(written[0][1].semaine, { pourcent: 40, remise: null })
    assert.strictEqual(written[0][1].session, 'session-1')
  })
}
