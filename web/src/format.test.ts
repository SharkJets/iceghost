import { describe, expect, it } from 'vitest'
import { readdirSync, readFileSync, statSync } from 'node:fs'
import { join } from 'node:path'
import { foldersOf, ago, agent, coldCache, commandLabel, contextLabel, tokens, enrollCommand, guessOs, isOffline, matches, parseVer, runnerOutdated, sessionLabel, shortOs, summary, splitAction } from './format'

const now = new Date('2026-10-25T10:05:00Z')
describe('ago', () => {
  it('minutes', () => expect(ago('2026-10-25T10:00:00Z', now)).toBe('5m ago'))
  it('just now', () => expect(ago('2026-10-25T10:04:30Z', now)).toBe('just now'))
  it('days', () => expect(ago('2026-10-24T08:05:00Z', now)).toBe('1d ago'))
  it('hours', () => expect(ago('2026-10-25T07:05:00Z', now)).toBe('3h ago'))
})

function files(d: string): string[] {
  return readdirSync(d).flatMap(f => (statSync(join(d, f)).isDirectory() ? files(join(d, f)) : [join(d, f)]))
}
it('no v-html in src', () => {
  for (const f of files(__dirname).filter(f => !f.endsWith('format.test.ts')))
    expect(readFileSync(f, 'utf8'), f).not.toMatch(/v-html|innerHTML/)
})

describe('commandLabel', () => {
  const n = new Date('2026-10-25T10:10:00Z')
  const run = { status: 'running', startedAt: '2026-10-25T10:00:00Z', heartbeatAt: '2026-10-25T10:09:50Z' }
  it('queued', () => expect(commandLabel({ status: 'queued' }, '', n, false)).toEqual({ text: 'waiting for runner', tone: 'normal' }))
  it('delivered slot', () => expect(commandLabel({ status: 'delivered' }, '', n, false).text).toBe('waiting for a free slot'))
  it('delivered behind', () => expect(commandLabel({ status: 'delivered' }, '', n, true).text).toBe('queued behind previous message'))
  it('not responding', () => expect(commandLabel({ ...run, heartbeatAt: '2026-10-25T10:08:00Z' }, '2026-10-25T10:09:59Z', n, false)).toEqual({ text: 'runner not responding', tone: 'bad' }))
  it('stuck', () => expect(commandLabel(run, '2026-10-25T10:03:00Z', n, false)).toEqual({ text: 'quiet for 7m, may be stuck', tone: 'warn' }))
  it('busy', () => expect(commandLabel(run, '2026-10-25T10:09:30Z', n, false)).toEqual({ text: 'running 10m · last activity 30s ago', tone: 'busy' }))
  it('done/failed', () => {
    expect(commandLabel({ status: 'done' }, '', n, false)).toEqual({ text: 'done', tone: 'normal' })
    expect(commandLabel({ status: 'failed' }, '', n, false).tone).toBe('bad')
  })
})

it('isOffline', () => {
  expect(isOffline(null, now)).toBe(true)
  expect(isOffline('2026-10-25T10:02:00Z', now)).toBe(true)
  expect(isOffline('2026-10-25T10:04:30Z', now)).toBe(false)
})

it('shortOs', () => {
  expect(shortOs('Microsoft Windows 10.0.26200')).toBe('Windows')
  expect(shortOs('Darwin 23.4.0')).toBe('macOS')
  expect(shortOs('macOS 14.4')).toBe('macOS')
  expect(shortOs('Ubuntu 22.04.3 LTS')).toBe('Ubuntu 22.04')
  expect(shortOs('Linux 5.15.0-generic')).toBe('Linux')
  expect(shortOs(null)).toBe('-')
})

it('agent and splitAction', () => {
  expect(agent('claude')).toEqual({ badge: 'C', name: 'Claude Code' })
  expect(agent('pi').badge).toBe('π')
  expect(agent('zed')).toEqual({ badge: 'Z', name: 'zed' })
  expect(splitAction('Bash: dotnet test: x')).toEqual({ verb: 'Bash', arg: 'dotnet test: x' })
  expect(splitAction('thinking')).toEqual({ verb: '', arg: 'thinking' })
})

it('matches and summary', () => {
  const r = { title: 'Fix Bug', cwd: '/srv/app', machine: 'Box', runtime: 'claude', state: 'working' }
  expect(matches(r, '')).toBe(true)
  expect(matches(r, 'fix')).toBe(true)
  expect(matches(r, 'SRV')).toBe(true)
  expect(matches(r, 'box')).toBe(true)
  expect(matches(r, 'claude code')).toBe(true)
  expect(matches(r, 'nope')).toBe(false)
  expect(matches({ ...r, title: null }, 'fix')).toBe(false)
  expect(matches({ ...r, name: 'Payroll' }, 'payroll')).toBe(true)
  expect(summary([r, r, { state: 'done' }])).toEqual({ needsInput: 0, stalled: 0, working: 2, done: 1 })
})

it('guessOs', () => {
  expect(guessOs('Mozilla/5.0 (Windows NT 10.0; Win64; x64)', 'Win32')).toBe('windows')
  expect(guessOs('Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15)', 'MacIntel')).toBe('macos')
  expect(guessOs('Mozilla/5.0 (iPhone; CPU iPhone OS 17_0)')).toBe('macos')
  expect(guessOs('Mozilla/5.0 (X11; Linux x86_64)', 'Linux x86_64')).toBe('linux')
  expect(guessOs('')).toBe('linux')
})
it('enrollCommand', () => {
  const t = 'run --server http://h'
  expect(enrollCommand('windows', 'http://h', 'T')).toBe(`$env:ICEGHOST_TOKEN='T'; .\\iceghost-runner.exe ${t}`)
  expect(enrollCommand('macos', 'http://h', 'T')).toBe(`xattr -d com.apple.quarantine iceghost-runner; chmod +x iceghost-runner && ICEGHOST_TOKEN=T ./iceghost-runner ${t}`)
  expect(enrollCommand('linux', 'http://h', 'T')).toBe(`chmod +x iceghost-runner && ICEGHOST_TOKEN=T ./iceghost-runner ${t}`)
})

describe('sessionLabel', () => {
  it('prefixes folder to title', () => expect(sessionLabel({ title: 'Fix', cwd: '/a/proj' })).toBe('proj · Fix'))
  it('null title', () => expect(sessionLabel({ title: null, cwd: '/a/proj' })).toBe('proj'))
  it('custom name wins', () => expect(sessionLabel({ name: 'Mine', title: 'Fix', cwd: '/a/proj' })).toBe('Mine'))
  it('empty title', () => expect(sessionLabel({ title: '', cwd: '/a/proj/' })).toBe('proj'))
})

describe('versions', () => {
  it('parseVer', () => {
    expect(parseVer('v0.1.16')).toEqual([0, 1, 16])
    expect(parseVer('0.1.16')).toEqual([0, 1, 16])
    expect(parseVer('v0.1.16-2-gabc1234')).toEqual([0, 1, 16])
    for (const v of ['dev', null, undefined, '', 'junk', '1.2']) expect(parseVer(v)).toBeNull()
  })
  it('runnerOutdated', () => {
    expect(runnerOutdated('0.1.12', 'v0.1.16')).toBe(true)
    expect(runnerOutdated('0.1.16', 'v0.1.16')).toBe(false)
    expect(runnerOutdated('0.2.0', 'v0.1.16')).toBe(false)
    expect(runnerOutdated('0.1.9', 'v0.1.10')).toBe(true)
    expect(runnerOutdated('v0.1.16-2-gabc', 'v0.1.16')).toBe(false)
    expect(runnerOutdated(null, 'v0.1.16')).toBe(true)
    expect(runnerOutdated('junk', 'v0.1.16')).toBe(true)
    expect(runnerOutdated('dev', 'v0.1.16')).toBe(false)
    expect(runnerOutdated('0.1.1', 'dev')).toBe(false)
    expect(runnerOutdated(null, 'dev')).toBe(false)
  })
})

describe('context', () => {
  const now = new Date('2026-12-03T12:00:00Z')
  const at = (min: number) => new Date(now.getTime() - min * 60000).toISOString()
  it('formats tokens', () => {
    expect([tokens(950), tokens(194492), tokens(1_200_000)]).toEqual(['950', '194k', '1.2M'])
  })
  it('labels context, warns from 80%', () => {
    expect(contextLabel({ lastActivity: at(0) })).toBeNull()
    expect(contextLabel({ contextTokens: 194000, lastActivity: at(0) })).toEqual({ text: '194k tokens', warn: false })
    expect(contextLabel({ contextTokens: 39000, contextWindow: 475000, lastActivity: at(0) })).toEqual({ text: '39k / 475k tokens (8%)', warn: false })
    expect(contextLabel({ contextTokens: 400000, contextWindow: 475000, lastActivity: at(0) })!.warn).toBe(true)
  })
  it('warns about a cold cache only past the TTL and for big contexts', () => {
    const r = { contextTokens: 194000, cacheTtlMinutes: 60, lastActivity: at(59) }
    expect(coldCache(r, now)).toBeNull()
    expect(coldCache({ ...r, lastActivity: at(180) }, now)).toBe('Cache expired (last turn 3h ago): the next message re-reads ~194k tokens at full price.')
    expect(coldCache({ ...r, contextTokens: 5000, lastActivity: at(180) }, now)).toBeNull()
    expect(coldCache({ ...r, cacheTtlMinutes: null, lastActivity: at(180) }, now)).toBeNull() // Codex: TTL unknown
  })
})
describe('new session', () => {
  it('offers the machine\'s own folders once, latest first, without sessions still starting', () => {
    const r = (machineId: number, cwd: string, lastActivity: string, starting = false) => ({ machineId, cwd, lastActivity, starting })
    expect(foldersOf([r(1, '/a', '2026-01-01'), r(1, '/b', '2026-01-03'), r(1, '/a', '2026-01-02'), r(2, '/c', '2026-01-04'), r(1, '/d', '2026-01-05', true)], 1)).toEqual(['/b', '/a'])
  })
})
