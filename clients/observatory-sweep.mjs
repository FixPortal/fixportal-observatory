#!/usr/bin/env node
// Observatory local usage sweeper (drop-in).
//
// Rebuilds cumulative daily/model snapshots from eight local CLI stores, then
// POSTs them to `/api/events`. Source ids carry a per-machine suffix
// (`codex-local@<host>`) so machines never share a namespace or tombstone each
// other's history. The state file caches parsed files by path + mtime; server
// inventory makes losing it harmless.
//
// Zero dependencies: Node 24+ only (global fetch, fs/promises, sqlite).

import { readFile, readdir, mkdir, rename, rm, unlink, writeFile, stat } from 'node:fs/promises'
import { createHash, randomUUID } from 'node:crypto'
import { homedir, hostname, tmpdir } from 'node:os'
import { join, dirname, basename } from 'node:path'
import { pathToFileURL } from 'node:url'

const ALL_LOCAL_SOURCES = ['codex', 'copilot', 'claude', 'kimi', 'gemini', 'antigravity', 'grok', 'pi']
// Retired vendor lanes (kimi, grok, pi) stay collectable but are off unless OBSERVATORY_LOCAL_SOURCES names them.
export const DEFAULT_LOCAL_SOURCES = ['codex', 'copilot', 'claude', 'gemini', 'antigravity']
const LOCAL_SOURCE_IDS = {
  codex: 'codex-local',
  copilot: 'copilot-local',
  claude: 'claude-local',
  kimi: 'kimi-local',
  gemini: 'gemini-review-local',
  antigravity: 'antigravity-local',
  grok: 'grok-local',
  pi: 'pi-local',
}
// Bump whenever a parser change invalidates cached records; the wipe re-parses
// every file. Never bump alone: after the wipe an unreadable file has no cached
// records, so scanRecords flags its source incomplete and main withholds that
// source's corrections and tombstones until a complete scan succeeds.
const PARSE_CACHE_VERSION = 12
// Gemini Developer API standard-tier pricing changes above this documented prompt-token threshold.
const GEMINI_LONG_CONTEXT_THRESHOLD = 200_000
// The Grok CLI records each turn's cost as an integer tick count rather than a decimal. The
// scale is undocumented, so it was derived: on the one session turn attributable to a model
// whose API rate x.ai publishes (grok-4.6, $2.00 / $0.50 / $6.00 per 1M), those rates
// reproduce the recorded tick count to seven significant figures at exactly 1e10 ticks per
// USD. The same fit establishes the token convention parseGrok converts below.
// Refuted if a turn priced from published rates disagrees with ticks / 1e10 by more than
// rounding. If that happens, stop posting Grok costs and drop the lane back to notional.
const GROK_COST_TICKS_PER_USD = 1e10

// --- Pure helpers -----------------------------------------------------------

function token(value) {
  return Math.max(0, Number.isFinite(Number(value)) ? Number(value) : 0)
}

// A counter that is present but not a non-negative safe integer is a fault, not a zero: a vendor
// format change must hold its day instead of posting an undercount as an authoritative correction.
// A required counter that is absent is a fault too; an optional one defaults to 0.
function strictCounter(value, fault, required = false) {
  if (value === undefined || value === null) {
    if (required) { fault() }
    return 0
  }
  if (safeTokenCount(value)) { return value }
  fault()
  return 0
}

// Attach a hold to a parser's record array the way parseCodexRecords does.
function withHold(records, tool, holdFrom) {
  if (holdFrom !== undefined) {
    records.incomplete = true
    records.incompleteTool = tool
    records.holdFrom = holdFrom
  }
  return records
}

// Costs are summed as floats, so a day's total carries binary-representation noise that would
// otherwise be posted as spurious sub-attodollar precision. Ten places is finer than the
// smallest rate either CLI reports and coarse enough to erase the noise.
function roundCost(value) {
  return Number.isFinite(value) ? Number(value.toFixed(10)) : 0
}

// A parser's hold names the first UTC day (YYYY-MM-DD) whose keys a fault can affect: '' holds every
// key of the source, undefined holds none. Keys before that day are complete and keep flowing.
// Because undefined means "no hold", every place that turns a fault into a hold defaults a missing
// day to '' (the `?? ''` below) so an absent value fails closed instead of silently releasing keys.
function earlierHold(a, b) {
  if (a === undefined) { return b }
  if (b === undefined) { return a }
  return a < b ? a : b
}

// A source's holds are ranges `{ from, through }` of UTC days: from '' starts before every day and
// through undefined never ends. A file cannot contain usage dated after its own last write, so a
// hold raised from a file ends on that file's last-write day; a record dated later than that (clock
// skew) or a hold day past it extends the range, so a range never ends before what it was raised for.
function fileHoldThrough(file, records, from) {
  const lastWriteMs = file.lastWriteMs ?? file.mtimeMs
  if (!Number.isFinite(lastWriteMs)) { return undefined }
  return records.reduce(
    (day, record) => (typeof record.date === 'string' && record.date > day ? record.date : day),
    [new Date(lastWriteMs).toISOString().slice(0, 10), from].sort().at(-1),
  )
}

function describeHold({ from, through }) {
  if (through === undefined) { return from === '' ? 'every day' : `${from} and later` }
  return from === '' ? `every day through ${through}` : `${from} through ${through}`
}

function isoTimestamp(value) {
  if (value === null || value === undefined || value === '') { return null }
  const date = new Date(value)
  return Number.isNaN(date.valueOf()) ? null : date.toISOString()
}

// Claude usage must observe an explicit, real calendar instant. Keep other CLI
// timestamp conventions (including numeric Kimi time) in isoTimestamp unchanged. Claude rows
// are pinned to the seven fractional digits its tests exercise; Codex rollouts may carry up to
// nine (RFC 3339 nanoseconds), which the Date parse below truncates to milliseconds.
function claudeTimestamp(value, maxFractionDigits = 7) {
    if (typeof value !== "string") {
        return null
    }
    const match =
        /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.(\d+))?(Z|[+-]\d{2}:\d{2})$/.exec(
            value,
        )
    if (!match || (match[7] !== undefined && match[7].length > maxFractionDigits)) {
        return null
    }
    const [, yearText, monthText, dayText, hour, minute, second, , offset] = match
    const year = Number(yearText),
        month = Number(monthText),
        day = Number(dayText)
    if (
        year < 1 ||
        month < 1 ||
        month > 12 ||
        +hour > 23 ||
        +minute > 59 ||
        +second > 59
    ) {
        return null
    }
    const leap = year % 4 === 0 && (year % 100 !== 0 || year % 400 === 0)
    const daysInMonth = [
        31,
        leap ? 29 : 28,
        31,
        30,
        31,
        30,
        31,
        31,
        30,
        31,
        30,
        31,
    ][month - 1]
    if (day < 1 || day > daysInMonth) {
        return null
    }
    if (
        offset !== "Z" &&
        (+offset.slice(1, 3) > 14 ||
            +offset.slice(4) > 59 ||
            (+offset.slice(1, 3) === 14 && +offset.slice(4) !== 0))
    ) {
        return null
    }
    const utc = isoTimestamp(value)
    return utc && /^\d{4}-/.test(utc) && !utc.startsWith("0000-") ? utc : null
}

export function observatoryUrl(value) {
  let url
  try { url = new URL(value) } catch { throw new Error('OBSERVATORY_URL must be an absolute HTTP(S) URL') }
  if (!['http:', 'https:'].includes(url.protocol)) {
    throw new Error('OBSERVATORY_URL must use HTTP or HTTPS')
  }
  if (url.username || url.password || url.search || url.hash) {
    throw new Error('OBSERVATORY_URL must not contain credentials, a query, or a fragment')
  }
  const loopback = ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)
  if (url.protocol === 'http:' && !loopback) {
    throw new Error('OBSERVATORY_URL must use HTTPS unless it targets loopback')
  }
  return url.href.replace(/\/+$/, '')
}

// Test seam: the retry delays run to a minute, so tests replace the sleep and record what was asked for.
export const retryClock = { sleep: ms => new Promise(resolve => setTimeout(resolve, ms)) }

// `mayRetry` is asked before each retry (never before the first attempt); a removal passes its
// sweep-lock check, so a run that lost the lock during the delay sends nothing more.
export async function observatoryFetch(url, apiKey, options = {}, mayRetry = async () => true) {
  let lastError
  let lastResponse
  for (let attempt = 1; attempt <= 3; attempt++) {
    if (attempt > 1 && !await mayRetry()) {
      if (lastResponse) { return lastResponse }
      throw lastError
    }
    let response
    try {
      response = await fetch(url, {
        ...options,
        headers: { ...options.headers, 'X-Observatory-Key': apiKey },
        redirect: 'error',
        signal: AbortSignal.timeout(10_000),
      })
    } catch (error) {
      if (attempt === 3) { throw error }
      lastError = error
      lastResponse = undefined
      await retryClock.sleep(1_000)
      continue
    }
    const retryable = response.status === 429 || response.status >= 500
    if (!retryable || attempt === 3) { return response }
    const retryAfter = response.headers.get('Retry-After')
    const fallbackDelayMs = response.status === 429 ? 61_000 : 1_000
    // Retry-After is honored but capped: an uncapped server hint can stretch one
    // run past the next scheduled start, and that run then refuses to start (see
    // the sweep lock), which is worse than retrying early and being refused again.
    const delayMs = retryAfter && /^\d+$/.test(retryAfter)
      ? Math.min(Number(retryAfter) * 1_000, 61_000)
      : fallbackDelayMs
    await response.body?.cancel()
    lastResponse = response
    await retryClock.sleep(delayMs)
  }
}

/**
 * Parse a Codex rollout into its last cumulative token_count.
 *
 * Compatibility summary for callers needing final session totals. Production
 * daily ingestion uses parseCodexRecords to retain UTC and model boundaries.
 */
export function parseCodex(content) {
  let model = null
  let modelProvider = null
  let total = null
  let reasoning = 0
  let endedAt = null
  for (const line of content.split('\n')) {
    if (!line) { continue }
    let row
    try { row = JSON.parse(line) } catch { continue }
    if (!row || typeof row !== 'object') { continue }
    const payload = row.payload
    if (row.type === 'session_meta' && typeof payload?.model_provider === 'string') { modelProvider = payload.model_provider }
    if (row.type === 'turn_context' && payload?.model) { model = payload.model }
    if (payload?.type === 'token_count' && payload.info?.total_token_usage && isoTimestamp(row.timestamp)) {
      total = payload.info.total_token_usage
      reasoning = token(total.reasoning_output_tokens)
      endedAt = row.timestamp
    }
  }
  if (!total) { return null }
  const cacheRead = token(total.cached_input_tokens)
  return {
    // No named model means no evidence of a vendor: leave it null so the record is unplaced, not guessed.
    model,
    modelProvider,
    cum: {
      input: Math.max(0, token(total.input_tokens) - cacheRead),
      output: token(total.output_tokens),
      cacheRead,
      cacheWrite: 0,
    },
    reasoning,
    endedAt,
  }
}

/** Attribute cumulative increments to their observed UTC day and active model.
 * A counter regression is ambiguous (reset, truncation or correction): withhold
 * this source's replacements rather than guessing additional billable usage.
 */
export function parseCodexRecords(content) {
  const rows = []
  let holdFrom
  let incomplete = false
  // Last UTC day a row was accepted on ('' until one is: a fault then holds the whole source).
  // A fault can leave that day and every later one short.
  let lastDay = ''
  const hold = from => { incomplete = true; holdFrom = earlierHold(holdFrom, from) }
  // One record per UTC date and model: per-increment records only grow the cache and state file.
  const finish = () => {
    const merged = new Map()
    for (const row of rows) {
      const key = `${row.date}\n${row.model}\n${row.modelProvider}`
      const existing = merged.get(key)
      if (!existing) { merged.set(key, { ...row, cum: { ...row.cum } }); continue }
      for (const field of Object.keys(row.cum)) { existing.cum[field] += row.cum[field] }
      existing.thoughtTokens += row.thoughtTokens
      if (row.occurredAtUtc > existing.occurredAtUtc) { existing.occurredAtUtc = row.occurredAtUtc }
    }
    const records = [...merged.values()]
    if (incomplete) { records.incomplete = true; records.incompleteTool = 'codex'; records.holdFrom = holdFrom ?? '' }
    return records
  }
  let model = null
  let modelProvider = null
  let previous = { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, reasoning: 0 }
  for (const line of content.split('\n')) {
    if (!line) { continue }
    let row
    // A skipped line lets the next row absorb its increment across a day or model boundary.
    try { row = JSON.parse(line) } catch { hold(lastDay); continue }
    if (!row || typeof row !== 'object') { continue }
    const payload = row.payload
    if (row.type === 'session_meta' && typeof payload?.model_provider === 'string') { modelProvider = payload.model_provider }
    if (row.type === 'turn_context') {
      model = typeof payload?.model === 'string' && payload.model.trim() ? payload.model : null
    }
    if (payload?.type !== 'token_count') { continue }
    const usage = payload.info?.total_token_usage
    const timestamp = claudeTimestamp(row.timestamp, 9)
    if (usage === undefined || usage === null) { continue }
    const required = ['input_tokens', 'output_tokens']
    const optional = ['cached_input_tokens', 'cache_write_input_tokens', 'reasoning_output_tokens']
    if (typeof usage !== 'object' || Array.isArray(usage) || !timestamp || required.some(key => !safeTokenCount(usage[key])) ||
        optional.some(key => Object.hasOwn(usage, key) && !safeTokenCount(usage[key]))) {
      hold(lastDay)
      return finish()
    }
    const current = {
      input: token(usage.input_tokens), output: token(usage.output_tokens),
      cacheRead: token(usage.cached_input_tokens), cacheWrite: token(usage.cache_write_input_tokens),
      reasoning: token(usage.reasoning_output_tokens),
    }
    // Native nonzero cache writes lack an established overlap/pricing oracle.
    // Do not guess whether these are already included in the input meter.
    if (current.cacheWrite > 0) {
      hold(lastDay)
      return finish()
    }
    const delta =Object.fromEntries(Object.keys(current).map(key => [key, current[key] - previous[key]]))
    if (Object.values(delta).some(value => value < 0) || delta.cacheRead > delta.input || delta.reasoning > delta.output) {
      hold(lastDay)
      return finish()
    }
    previous = current
    lastDay = new Date(timestamp).toISOString().slice(0, 10)
    if (Object.values(delta).every(value => value === 0)) { continue }
    // A later context is not evidence for an earlier increment's model. Keep
    // the unplaced observation for diagnostics, but withhold source replacement.
    if (!model) { hold(lastDay) }
    const occurredAtUtc = row.timestamp
    rows.push({
      tool: 'codex', date: new Date(timestamp).toISOString().slice(0, 10), model, modelProvider, occurredAtUtc,
      cum: { input: delta.input - delta.cacheRead, output: delta.output, cacheRead: delta.cacheRead, cacheWrite: delta.cacheWrite },
      thoughtTokens: delta.reasoning,
    })
  }
  return finish()
}

/**
 * Parse the last cumulative per-model Copilot session.shutdown event.
 *
 * ponytail: the whole session's cumulative per-model totals are bucketed on the
 * shutdown event's day — a session still running across UTC midnight moves its
 * entire total from yesterday's key into today's. Per-day bucketing would need
 * per-event usage rows, which the session-state log does not carry.
 */
export function parseCopilot(content) {
  let shutdown = null
  for (const line of content.split('\n')) {
    if (!line || !line.includes('"session.shutdown"')) { continue }
    try { shutdown = JSON.parse(line) } catch { /* keep last parseable */ }
  }
  const metrics = shutdown?.data?.modelMetrics
  const endedAt = isoTimestamp(shutdown?.timestamp)
  if (!metrics || !endedAt) { return null }
  const perModel = {}
  let incomplete = false
  const fault = () => { incomplete = true }
  for (const [model, value] of Object.entries(metrics)) {
    const usage = value?.usage
    if (!usage) { continue }
    const cacheRead = strictCounter(usage.cacheReadTokens, fault)
    perModel[model] = {
      input: Math.max(0, strictCounter(usage.inputTokens, fault, true) - cacheRead),
      output: strictCounter(usage.outputTokens, fault, true),
      cacheRead,
      cacheWrite: strictCounter(usage.cacheWriteTokens, fault),
      reasoning: strictCounter(usage.reasoningTokens, fault),
    }
  }
  return { endedAt, perModel, incomplete }
}

const CLAUDE_PROMPT_COUNTERS = {
  input: 'input_tokens', read: 'cache_read_input_tokens', creation: 'cache_creation_input_tokens',
}

function safeTokenCount(value) {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
}

function checkedTokenSum(values) {
  let sum = 0
  for (const value of values) {
    if (!safeTokenCount(value) || !Number.isSafeInteger(sum + value)) { return null }
    sum += value
  }
  return sum
}

// Claude Code can log a finished message with every top-level counter at zero while its one entry in
// usage.iterations still carries the real figures (3 of 109,711 messages checked on 2026-12-27; all
// others that had iterations agreed with them). Anything but one complete iteration is left as logged.
function claudeUsage(usage) {
  const keys = [...Object.values(CLAUDE_PROMPT_COUNTERS), 'output_tokens']
  const [iteration, ...others] = Array.isArray(usage.iterations) ? usage.iterations : []
  if (others.length > 0 || iteration?.type !== 'message' || !keys.every(key => usage[key] === 0 && Object.hasOwn(iteration, key))) { return usage }
  const figures = Object.fromEntries([...keys, 'cache_creation'].filter(key => Object.hasOwn(iteration, key)).map(key => [key, iteration[key]]))
  // Without the logged cache split too: it belongs to the zeroed total.
  const { cache_creation: _split, ...rest } = usage
  return { ...rest, ...figures }
}

// Preserve presence separately from the legacy usage counters' zero defaults.
function claudePromptFacts(usage) {
  const facts = {}
  const count = (key, value) => { facts[key] = safeTokenCount(value) ? value : null }
  for (const [key, native] of Object.entries(CLAUDE_PROMPT_COUNTERS)) {
    if (Object.hasOwn(usage, native)) { count(key, usage[native]) }
  }
  const creation = usage.cache_creation
  if (Object.hasOwn(usage, 'cache_creation') && (!creation || typeof creation !== 'object' || Array.isArray(creation))) {
    facts.creation5m = null
  } else if (creation) {
    for (const [key, native] of [['creation5m', 'ephemeral_5m_input_tokens'], ['creation1h', 'ephemeral_1h_input_tokens']]) {
      if (Object.hasOwn(creation, native)) { count(key, creation[native]) }
    }
  }
  return facts
}

function claudeCreationTokens(facts) {
  if (Object.values(facts).some(value => value === null)) { return null }
  const split = Object.hasOwn(facts, 'creation5m') && Object.hasOwn(facts, 'creation1h')
    ? checkedTokenSum([facts.creation5m, facts.creation1h]) : null
  if (Object.hasOwn(facts, 'creation')) {
    if (['creation5m', 'creation1h'].some(key => Object.hasOwn(facts, key) && facts[key] > facts.creation)) { return null }
    if (Object.hasOwn(facts, 'creation5m') && Object.hasOwn(facts, 'creation1h') && split !== facts.creation) { return null }
    return facts.creation
  }
  return split
}

function claudePromptObservation(usage) {
  const facts = claudePromptFacts(usage)
  const creation = claudeCreationTokens(facts)
  const promptTokens = Object.hasOwn(facts, 'input') && Object.hasOwn(facts, 'read') && creation !== null
    ? checkedTokenSum([facts.input, facts.read, creation]) : null
  return { promptTokens, valid: promptTokens !== null }
}

function claudeInvalidCounters(usage, facts) {
  if (Object.values(facts).some(value => value === null)) { return true }
  if (['output_tokens', 'thinking_tokens', 'thinking_output_tokens'].some(key => Object.hasOwn(usage, key) && !safeTokenCount(usage[key]))) { return true }
  const subsets = ['creation5m', 'creation1h'].filter(key => Object.hasOwn(facts, key)).map(key => facts[key])
  const split = checkedTokenSum(subsets)
  if (split === null) { return true }
  // An explicit total is authoritative only when its observed subsets agree.
  // Missing categories remain unknown; contradictory same-row meters are unsafe to post.
  if (Object.hasOwn(facts, 'creation') && claudeCreationTokens(facts) === null) { return true }
  // Check even a partial observation's known sum without inventing its missing categories.
  return checkedTokenSum([
    ...['input', 'read'].filter(key => Object.hasOwn(facts, key)).map(key => facts[key]),
    facts.creation ?? split,
  ]) === null
}

function claudePromptDimensions(message, usage) {
  const dimensions = {}
  for (const [key, source, native] of [
    ['model', message, 'model'], ['tier', usage, 'service_tier'], ['speed', usage, 'speed'], ['geo', usage, 'inference_geo'],
  ]) {
    if (Object.hasOwn(source, native)) {
      const value = source[native]
      dimensions[key] = typeof value === 'string' && value.trim() ? (key === 'model' ? value.toLowerCase() : value) : null
    }
  }
  return dimensions
}

function claudeTieredModel(model) {
  if (typeof model !== 'string') { return false }
  const normalized = model.toLowerCase()
  if (normalized === 'claude-haiku-5-5') { return true }
  const match = /^claude-haiku-5-5-(\d{4})(\d{2})(\d{2})$/.exec(normalized)
  if (!match || match[1] === '0000') { return false }
  const date = `${match[1]}-${match[2]}-${match[3]}`
  const parsed = isoTimestamp(`${date}T00:00:00Z`)
  return parsed?.slice(0, 10) === date
}

function claudeMessageIdentity(record) {
  return typeof record.messageId === 'string' && record.messageId.trim() ? record.messageId : null
}

function claudePromptContext(copies) {
  if (!copies.every(record => claudeMessageIdentity(record) && record.claudePromptFacts && record.claudePromptDimensions)) { return null }
  const candidate = copies.find(record => record.claudePromptObservation?.valid && claudeTieredModel(record.model))
  if (!candidate) { return null }
  const facts = {}
  const dimensions = {}
  // A complete candidate is mandatory. Merging here only rejects disagreements;
  // it must never manufacture completeness from disjoint partial messages.
  for (const record of copies) {
    for (const [observed, agreed] of [[record.claudePromptFacts, facts], [record.claudePromptDimensions, dimensions]]) {
      for (const [key, value] of Object.entries(observed)) {
        if (value === null || (Object.hasOwn(agreed, key) && agreed[key] !== value)) { return null }
        agreed[key] = value
      }
    }
    const creation = claudeCreationTokens(record.claudePromptFacts)
    if (creation !== null && creation !== claudeCreationTokens(candidate.claudePromptFacts)) { return null }
  }
  if (!dimensions.model || dimensions.model !== candidate.model.toLowerCase()) { return null }
  // Compare split-only copies to an explicit total, including complementary
  // partial splits. The candidate, rather than this union, supplies the proof.
  const creation = claudeCreationTokens({ ...facts, creation: claudeCreationTokens(candidate.claudePromptFacts) })
  if (creation === null || facts.input !== candidate.claudePromptFacts.input || facts.read !== candidate.claudePromptFacts.read) { return null }
  return candidate.claudePromptObservation.promptTokens <= 100000 ? 'prompt_le_100000' : 'prompt_gt_100000'
}

// Bytes are decoded one line at a time, so a transcript longer than Node's longest string can be read.
function* transcriptLines(content) {
  if (typeof content === 'string') { yield* content.split('\n'); return }
  for (let start = 0; start < content.length;) {
    const newline = content.indexOf(10, start)
    const end = newline === -1 ? content.length : newline
    yield content.toString('utf8', start, end)
    start = end + 1
  }
}

/** Parse Claude assistant-message usage, from text or raw bytes, for global message.id selection. */
export function parseClaude(content) {
  const records = []
  let incomplete = false
  let holdFrom
  // A row with no usable timestamp can only be placed after the last dated row before it
  // ('' until there is one: the fault then holds the whole source).
  let lastDay = ''
  const hold = from => { incomplete = true; holdFrom = earlierHold(holdFrom, from) }
  for (const line of transcriptLines(content)) {
    if (!line.trim()) { continue }
    let row
    try { row = JSON.parse(line) } catch { hold(lastDay); continue }
    if (!row || typeof row !== 'object') { continue }
    const message = row.type === 'assistant' ? row.message : null
    if (!message || typeof message !== 'object' || !Object.hasOwn(message, 'usage')) { continue }
    const logged = message.usage
    const occurredAtUtc = claudeTimestamp(row.timestamp)
    if (occurredAtUtc) { lastDay = occurredAtUtc.slice(0, 10) }
    if (!logged || typeof logged !== 'object' || Array.isArray(logged) || !occurredAtUtc) { hold(lastDay); continue }
    const usage = claudeUsage(logged)

    const promptFacts = claudePromptFacts(usage)
    const promptObservation = claudePromptObservation(usage)
    const invalidCounters = claudeInvalidCounters(usage, promptFacts)
    const creation = usage.cache_creation ?? {}
    const cacheWrite5mTokens = token(creation.ephemeral_5m_input_tokens)
    const cacheWrite1hTokens = token(creation.ephemeral_1h_input_tokens)
    const cacheWriteTokens = Math.max(
      token(usage.cache_creation_input_tokens),
      cacheWrite5mTokens + cacheWrite1hTokens,
    )
    records.push({
      tool: 'claude',
      ...(message.id ? { messageId: message.id } : {}),
      date: occurredAtUtc.slice(0, 10),
      model: message.model ?? 'unknown',
      occurredAtUtc,
      claudePromptObservation: promptObservation,
      claudePromptFacts: promptFacts,
      claudePromptDimensions: claudePromptDimensions(message, usage),
      claudeInvalidCounters: invalidCounters,
      inputTokens: token(usage.input_tokens),
      outputTokens: token(usage.output_tokens),
      cacheReadTokens: token(usage.cache_read_input_tokens),
      cacheWriteTokens,
      ...(Object.hasOwn(creation, 'ephemeral_1h_input_tokens') ? { cacheWrite1hTokens } : {}),
      ...(Object.hasOwn(creation, 'ephemeral_5m_input_tokens') ? { cacheWrite5mTokens } : {}),
      ...(Object.hasOwn(usage, 'thinking_tokens') || Object.hasOwn(usage, 'thinking_output_tokens')
        ? { thoughtTokens: token(usage.thinking_tokens ?? usage.thinking_output_tokens) }
        : {}),
      ...(typeof usage.service_tier === 'string' && usage.service_tier ? { serviceTier: usage.service_tier } : {}),
      ...(typeof usage.speed === 'string' && usage.speed ? { speed: usage.speed } : {}),
      ...(typeof usage.inference_geo === 'string' && usage.inference_geo ? { inferenceGeo: usage.inference_geo } : {}),
    })
  }
  // updateFileCache persists this diagnostic on the wrapper, because JSON
  // serializing the array alone would lose it on the next matching-mtime scan.
  Object.defineProperty(records, 'incomplete', { value: incomplete })
  Object.defineProperty(records, 'incompleteTool', { value: 'claude' })
  Object.defineProperty(records, 'holdFrom', { value: incomplete ? holdFrom ?? '' : undefined })
  return records
}

/** Parse only Kimi usage.record rows; step.end mirrors are intentionally ignored. */
export function parseKimi(content) {
  const records = []
  let holdFrom
  for (const line of content.split('\n')) {
    if (!line) { continue }
    let row
    try { row = JSON.parse(line) } catch { continue }
    if (!row || typeof row !== 'object') { continue }
    if (row.type !== 'usage.record' || !row.usage) { continue }
    const occurredAtUtc = isoTimestamp(row.time)
    if (!occurredAtUtc) { continue }
    const date = occurredAtUtc.slice(0, 10)
    const fault = () => { holdFrom = earlierHold(holdFrom, date) }
    records.push({
      tool: 'kimi',
      date,
      model: row.model ?? 'kimi-code/kimi-for-coding',
      occurredAtUtc,
      inputTokens: strictCounter(row.usage.inputOther, fault, true),
      outputTokens: strictCounter(row.usage.output, fault, true),
      cacheReadTokens: strictCounter(row.usage.inputCacheRead, fault),
      cacheWriteTokens: strictCounter(row.usage.inputCacheCreation, fault),
    })
  }
  return withHold(records, 'kimi', holdFrom)
}

/**
 * Parse a Grok CLI per-session usage.json into one record per turn and model.
 *
 * Turns are per-turn, not running totals - the session block is exactly their sum - so the
 * turns are summed and the session block ignored, which also avoids counting both.
 *
 * Two conventions differ from the Observatory's and are converted here, both established by
 * the cost derivation documented at GROK_COST_TICKS_PER_USD: `inputTokens` INCLUDES
 * `cachedReadTokens`, where an Observatory event's input excludes them; and `outputTokens`
 * already contains `reasoningTokens`, so reasoning is reported for visibility and must never
 * be added to output again.
 */
export function parseGrok(content) {
  let file
  // An undecodable document says nothing about its days, so it holds the whole source rather
  // than caching as a clean empty that a populated root would then tombstone.
  try { file = JSON.parse(content) } catch { return withHold([], 'grok', '') }
  if (!file || typeof file !== 'object' || !Array.isArray(file.turns)) { return [] }
  const records = []
  let holdFrom
  for (const turn of file.turns) {
    const occurredAtUtc = isoTimestamp(turn?.endedAt)
    if (!occurredAtUtc || !turn.modelUsage || typeof turn.modelUsage !== 'object') { continue }
    const date = occurredAtUtc.slice(0, 10)
    const fault = () => { holdFrom = earlierHold(holdFrom, date) }
    for (const [model, usage] of Object.entries(turn.modelUsage)) {
      if (!usage || typeof usage !== 'object') { continue }
      const cacheReadTokens = strictCounter(usage.cachedReadTokens, fault)
      records.push({
        tool: 'grok',
        date,
        model,
        occurredAtUtc,
        inputTokens: Math.max(0, strictCounter(usage.inputTokens, fault, true) - cacheReadTokens),
        outputTokens: strictCounter(usage.outputTokens, fault, true),
        cacheReadTokens,
        cacheWriteTokens: strictCounter(usage.cacheCreationTokens, fault),
        thoughtTokens: strictCounter(usage.reasoningTokens, fault),
        costUsd: token(usage.costUsdTicks) / GROK_COST_TICKS_PER_USD,
      })
    }
  }
  return withHold(records, 'grok', holdFrom)
}

/**
 * Parse Meta usage out of a PI session transcript.
 *
 * Scope is deliberately the `meta/` ids. PI also drives Anthropic, OpenAI and Google models,
 * and those already arrive through their own vendors' lanes - a second filing under
 * OpenRouter slugs would double-count them. PI records the cost OpenRouter charged, and its
 * `input` already excludes `cacheRead`, so both map straight across.
 */
export function parsePi(content) {
  const records = []
  let holdFrom
  for (const line of content.split('\n')) {
    if (!line || !line.includes('meta/')) { continue }
    let row
    try { row = JSON.parse(line) } catch { continue }
    const message = row?.message
    if (row?.type !== 'message' || message?.role !== 'assistant' || !message.usage) { continue }
    const model = message.model
    if (typeof model !== 'string' || !model.startsWith('meta/')) { continue }
    const occurredAtUtc = isoTimestamp(row.timestamp)
    if (!occurredAtUtc) { continue }
    const date = occurredAtUtc.slice(0, 10)
    const fault = () => { holdFrom = earlierHold(holdFrom, date) }
    records.push({
      tool: 'pi',
      date,
      model,
      occurredAtUtc,
      inputTokens: strictCounter(message.usage.input, fault, true),
      outputTokens: strictCounter(message.usage.output, fault, true),
      cacheReadTokens: strictCounter(message.usage.cacheRead, fault),
      cacheWriteTokens: strictCounter(message.usage.cacheWrite, fault),
      thoughtTokens: strictCounter(message.usage.reasoning, fault),
      costUsd: token(message.usage.cost?.total),
    })
  }
  return withHold(records, 'pi', holdFrom)
}

/** Parse PAYG Gemini review transcripts written by gemini-review.ps1. */
export function parseGeminiReview(content) {
  const records = []
  let holdFrom
  for (const line of content.split('\n')) {
    // Cheap prefilter on the key name only. Filtering on one exact serialisation
    // ('"type":"gemini"') would silently drop valid rows whose producer writes
    // whitespace ('"type": "gemini"'); the parsed type check below is the gate.
    if (!line || !line.includes('gemini')) { continue }
    let row
    try { row = JSON.parse(line) } catch { continue }
    const occurredAtUtc = isoTimestamp(row?.timestamp)
    if (row?.type !== 'gemini' || !row.tokens || !occurredAtUtc) { continue }
    const date = occurredAtUtc.slice(0, 10)
    const fault = () => { holdFrom = earlierHold(holdFrom, date) }
    const cacheReadTokens = strictCounter(row.tokens.cached, fault)
    const promptTokens = strictCounter(row.tokens.input, fault, true)
    records.push({
      tool: 'gemini-review',
      date,
      model: row.model ?? 'unknown',
      occurredAtUtc,
      inputTokens: Math.max(0, promptTokens - cacheReadTokens),
      outputTokens: strictCounter(row.tokens.output, fault, true),
      cacheReadTokens,
      cacheWriteTokens: 0,
      thoughtTokens: strictCounter(row.tokens.thoughts, fault),
      context: promptTokens > GEMINI_LONG_CONTEXT_THRESHOLD ? 'long' : 'short',
    })
  }
  return withHold(records, 'gemini', holdFrom)
}

function decodeVarint(data, start) {
  let value = 0
  let shift = 0
  let index = start
  while (index < data.length) {
    const byte = data[index++]
    value += (byte & 0x7f) * (2 ** shift)
    if (!(byte & 0x80)) { return [value, index] }
    shift += 7
  }
  return [0, data.length]
}

function protobufFields(data) {
  const fields = []
  for (let index = 0; index < data.length;) {
    const [tag, afterTag] = decodeVarint(data, index)
    const field = Math.floor(tag / 8)
    const wire = tag & 7
    index = afterTag
    if (!field) { return [] }
    if (wire === 0) {
      const [value, next] = decodeVarint(data, index)
      fields.push({ field, value })
      index = next
    } else if (wire === 1) {
      index += 8
    } else if (wire === 2) {
      const [length, start] = decodeVarint(data, index)
      const end = start + length
      if (end > data.length) { return [] }
      fields.push({ field, value: data.subarray(start, end) })
      index = end
    } else if (wire === 5) {
      index += 4
    } else {
      return []
    }
  }
  return fields
}

function antigravityTokens(payload) {
  const response = protobufFields(payload).find(field => field.field === 5 && typeof field.value !== 'number')?.value
  const usage = response
    && protobufFields(response).find(field => field.field === 9 && typeof field.value !== 'number')?.value
  if (!usage) { return null }
  const values = new Map(protobufFields(usage).filter(field => typeof field.value === 'number').map(field => [field.field, field.value]))
  const input = values.get(2)
  const output = values.get(3)
  if (input === undefined || output === undefined || input >= 100_000_000 || output >= 1_000_000) { return null }
  return { input, output, thoughts: values.get(6) ?? 0 }
}

function antigravityTranscript(content) {
  let occurredAtUtc = null
  let model = 'unknown'
  const mappings = [
    [/Gemini 3\.1 Pro \(High\)/i, 'gemini-3.1-pro-high'],
    [/Gemini 3\.1 Pro/i, 'gemini-3.1-pro'],
    [/Gemini 3\.1 Flash/i, 'gemini-3.1-flash'],
    [/Gemini 2\.5 Pro/i, 'gemini-2.5-pro'],
    [/Gemini 2\.5 Flash/i, 'gemini-2.5-flash'],
  ]
  let plannerModel = null
  let settingsModel = null
  // PLANNER_RESPONSE rows carry the model and the per-response meters the model actually served.
  const planner = { rows: 0, invalid: false, input: 0, output: 0, cacheRead: 0 }
  for (const line of content.split('\n')) {
    let row
    try { row = JSON.parse(line) } catch { continue }
    const timestamp = isoTimestamp(row?.created_at)
    if (timestamp && (!occurredAtUtc || timestamp > occurredAtUtc)) { occurredAtUtc = timestamp }
    if (row?.type === 'PLANNER_RESPONSE') {
      if (typeof row.model === 'string' && row.model.trim()) { plannerModel = row.model.trim().toLowerCase() }
      if (['input_tokens', 'output_tokens', 'cache_read_tokens'].some(key => Object.hasOwn(row, key))) {
        planner.rows++
        const fault = () => { planner.invalid = true }
        planner.input += strictCounter(row.input_tokens, fault)
        planner.output += strictCounter(row.output_tokens, fault)
        planner.cacheRead += strictCounter(row.cache_read_tokens, fault)
      }
      continue
    }
    const text = typeof row?.content === 'string' ? row.content : ''
    // Only the settings-change sentence names the model actually selected, and only its
    // destination (after `to`). Any other row merely mentioning a model ("compare this with
    // Gemini 2.5 Flash", or a quoted settings sentence) must not re-label the conversation.
    const destination = /^\W*(?:The user changed setting\s+)?`?Model Selection`?\s+from\s+.+?\s+to\s+(.+)$/is.exec(text)?.[1]
    if (destination === undefined) { continue }
    const match = mappings.find(([pattern]) => pattern.test(destination))
    if (match) { settingsModel = match[1] }
  }
  return { occurredAtUtc, model: plannerModel ?? settingsModel ?? model, planner }
}

/**
 * Parse one Antigravity SQLite conversation using its timestamp/model transcript.
 *
 * ponytail: every usage row in the conversation is attributed wholly to the
 * transcript's last day and last selected model — a conversation that crosses
 * UTC midnight or switches model mid-flight is not split per day or per model.
 * Splitting would need per-step timestamps and models, which the steps table
 * does not carry alongside step_type 23 payloads.
 */
export async function parseAntigravityDatabase(path, transcriptContent, report = log) {
  const { occurredAtUtc, model, planner } = antigravityTranscript(transcriptContent)
  if (!occurredAtUtc) { return [] }
  const day = occurredAtUtc.slice(0, 10)
  const { DatabaseSync } = await import('node:sqlite')
  const db = new DatabaseSync(path, { readOnly: true })
  let rows
  try {
    rows = db.prepare('SELECT step_payload FROM steps WHERE step_type = 23 AND step_payload IS NOT NULL ORDER BY idx').all()
  } finally {
    db.close()
  }
  const totals = { input: 0, output: 0, thoughts: 0 }
  let rejected = 0
  for (const row of rows) {
    const parsed = antigravityTokens(row.step_payload)
    if (!parsed) { rejected++; continue }
    totals.input += parsed.input
    totals.output += parsed.output
    totals.thoughts += parsed.thoughts
  }
  if (rejected) {
    report(`Skipped ${rejected} unrecognized Antigravity usage row${rejected === 1 ? '' : 's'} in ${path}`)
  }
  const decoded = totals.input + totals.output + totals.thoughts
  // The transcript's structured meters are the source of truth for input, output and cache reads;
  // the step-23 decoder only adds thinking tokens, which the transcript does not carry.
  const fromTranscript = !planner.invalid && planner.input + planner.output + planner.cacheRead > 0
  // Without transcript meters, a decoder shortfall (rows it rejected, or step rows that decode to
  // nothing) is a fault, not an empty conversation: hold the conversation's day.
  // A malformed planner meter also holds: it switched the transcript meters off for this conversation.
  const shortfall = planner.invalid || (!fromTranscript && (rejected > 0 || (rows.length > 0 && decoded === 0)))
  const withShortfall = records => shortfall ? withHold(records, 'antigravity', day) : records
  if (!fromTranscript && decoded === 0) { return withShortfall([]) }
  return withShortfall([{
    tool: 'antigravity', date: day, model, occurredAtUtc,
    inputTokens: fromTranscript ? planner.input : totals.input,
    outputTokens: fromTranscript ? planner.output : totals.output,
    cacheReadTokens: fromTranscript ? planner.cacheRead : 0, cacheWriteTokens: 0, thoughtTokens: totals.thoughts,
  }])
}

/**
 * Slugify a machine name for the per-machine source-id suffix.
 *
 * ponytail: distinct names can collapse to one slug (`build.example` and
 * `build-example` both become `build-example`), merging two machines into a
 * single source-id namespace where they can tombstone each other's history.
 * The slug rules cannot change without renaming every suffixed source id and
 * re-doubling server history — a worse defect — so the mitigation is
 * operational: set OBSERVATORY_MACHINE to a unique value on a colliding host.
 */
export function machineLabel(value) {
  const label = String(value ?? '').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '')
  return label || 'unknown-machine'
}

/**
 * Namespace a tool's source id per machine so sweeps on different hosts never
 * share a namespace — and therefore never tombstone each other's history.
 */
function localSourceId(tool, machine) {
  return `${LOCAL_SOURCE_IDS[tool]}@${machineLabel(machine)}`
}

const CODEX_PROVIDER_IDS = { openai: 'OpenAI', zai: 'Zai', deepseek: 'DeepSeek' }
const CODEX_MODEL_PREFIXES = [
  ['glm-', 'Zai'], ['deepseek', 'DeepSeek'],
  ['gpt-', 'OpenAI'], ['o1', 'OpenAI'], ['o3', 'OpenAI'], ['o4', 'OpenAI'], ['codex', 'OpenAI'],
]

/** Codex fronts several vendors: trust the session's model_provider; use the model-name prefix only when it is absent. */
export function codexProvider(modelProvider, model) {
  const id = String(modelProvider ?? '').toLowerCase()
  if (id) { return CODEX_PROVIDER_IDS[id] ?? null }
  const normalized = String(model ?? '').toLowerCase()
  return CODEX_MODEL_PREFIXES.find(([prefix]) => normalized.startsWith(prefix))?.[1] ?? null
}

function sourceMetadata(tool, model, machine, modelProvider) {
  switch (tool) {
    case 'codex': {
      const provider = codexProvider(modelProvider, model)
      if (!provider) { return null }
      const costBasis = provider === 'Zai' ? 'notional' : provider === 'DeepSeek' ? 'listPriceEstimate' : undefined
      // DeepSeek is pay-as-you-go API credit, not a subscription.
      const usageScope = provider === 'DeepSeek' ? 'api' : undefined
      return {
        provider, sourceId: localSourceId('codex', machine), runtime: 'codex',
        ...(costBasis ? { costBasis } : {}), ...(usageScope ? { usageScope } : {}),
      }
    }
    case 'copilot': {
      const normalized = model.toLowerCase()
      const provider = ['gpt-5.6-sol', 'gpt-5.4'].some(prefix => normalized.startsWith(prefix))
        ? 'OpenAI'
        : ['claude-opus-4-5', 'claude-opus-4-8', 'claude-sonnet-5', 'claude-opus-5']
            .some(prefix => normalized.startsWith(prefix))
          ? 'Anthropic'
          : 'Copilot'
      return { provider, sourceId: localSourceId('copilot', machine), runtime: 'copilot' }
    }
    case 'claude': return { provider: 'Anthropic', sourceId: localSourceId('claude', machine), runtime: 'claude' }
    case 'kimi': return { provider: 'Moonshot', sourceId: localSourceId('kimi', machine), runtime: 'kimi' }
    case 'gemini-review': return {
      provider: 'Google', sourceId: localSourceId('gemini', machine), runtime: 'gemini',
      usageScope: 'api', costBasis: 'listPriceEstimate',
    }
    case 'antigravity': return { provider: 'Google', sourceId: localSourceId('antigravity', machine), runtime: 'antigravity' }
    // Both CLIs record the cost their own vendor charged, so these rows carry a measured cost
    // and are not re-estimated from a catalog. Meta files under the vendor rather than
    // OpenRouter: the route it was billed through is what the source id already says.
    case 'grok': return {
      provider: 'Xai', sourceId: localSourceId('grok', machine), runtime: 'grok',
      costBasis: 'providerEstimated',
    }
    case 'pi': return {
      provider: 'Meta', sourceId: localSourceId('pi', machine), runtime: 'pi',
      costBasis: 'providerEstimated',
    }
    default: return null
  }
}

function recordTokens(record) {
  const cumulative = record.cum
  return {
    input: token(cumulative?.input ?? record.inputTokens),
    output: token(cumulative?.output ?? record.outputTokens),
    cacheRead: token(cumulative?.cacheRead ?? record.cacheReadTokens),
    cacheWrite: token(cumulative?.cacheWrite ?? record.cacheWriteTokens),
    cacheWrite1h: token(record.cacheWrite1hTokens),
    thought: token(record.thoughtTokens ?? record.reasoning ?? cumulative?.reasoning),
  }
}

// Native counters a copy actually carries outrank its zero-defaulted ones, so a partial streaming
// copy cannot win a tie against the complete one.
function claudeRecordScore(record) {
  return ['serviceTier', 'speed', 'inferenceGeo', 'cacheWrite1hTokens', 'cacheWrite5mTokens', 'thoughtTokens']
    .filter(key => Object.hasOwn(record, key)).length
    + Object.keys(record.claudePromptFacts ?? {}).length
}

function deduplicateClaudeRecords(records) {
  const deduplicated = []
  const indexes = new Map()
  const copies = new Map()
  for (const record of records) {
    const identity = record.tool === 'claude' ? claudeMessageIdentity(record) : null
    if (!identity) {
      deduplicated.push(record.tool === 'claude' ? { ...record, claudePromptContext: null } : record)
      continue
    }
    const index = indexes.get(identity)
    if (index === undefined) {
      indexes.set(identity, deduplicated.length)
      copies.set(identity, [record])
      deduplicated.push(record)
      continue
    }
    copies.get(identity).push(record)
    const existing = deduplicated[index]
    const score = claudeRecordScore(record)
    const existingScore = claudeRecordScore(existing)
    if (score > existingScore || (score === existingScore && record.occurredAtUtc < existing.occurredAtUtc)) {
      deduplicated[index] = record
    }
  }
  for (const [identity, messages] of copies) {
    const index = indexes.get(identity)
    const chosen = deduplicated[index]
    // A counter the chosen copy lacks reads as its zero default, so take the larger value another
    // copy observed. shortcut: a real zero beside a non-zero copy of the same message is not told
    // apart from a missing counter; streaming copies only grow, so the non-zero one is the better evidence.
    const counters = {}
    for (const key of ['inputTokens', 'outputTokens', 'cacheReadTokens']) {
      const best = Math.max(...messages.map(message => message[key]))
      if (chosen[key] === 0 && best > 0) { counters[key] = best }
    }
    let result = { ...chosen, ...counters, claudePromptContext: claudePromptContext(messages) }
    if (chosen.cacheWriteTokens === 0) {
      // The cache-write total and its 5m/1h split come from one copy, so the snapshot's breakdown always sums to its total.
      const donor = messages.reduce((a, b) => b.cacheWriteTokens > a.cacheWriteTokens ? b : a)
      if (donor.cacheWriteTokens > 0) {
        const { cacheWrite1hTokens: _1h, cacheWrite5mTokens: _5m, ...rest } = result
        result = {
          ...rest,
          cacheWriteTokens: donor.cacheWriteTokens,
          ...(Object.hasOwn(donor, 'cacheWrite1hTokens') ? { cacheWrite1hTokens: donor.cacheWrite1hTokens } : {}),
          ...(Object.hasOwn(donor, 'cacheWrite5mTokens') ? { cacheWrite5mTokens: donor.cacheWrite5mTokens } : {}),
        }
      }
    }
    deduplicated[index] = result
  }
  return deduplicated
}

/** Records buildDailySnapshots drops for want of a provider, grouped by tool and model. Counts only; no paths or content. */
export function countUnplaced(records, machine) {
  const counts = new Map()
  for (const record of records) {
    // 'unknown' is the parsers' placeholder for a model that never resolved: truthy, but unplaced.
    if (!record.date || (record.model && record.model !== 'unknown' && sourceMetadata(record.tool, record.model, machine, record.modelProvider))) { continue }
    const model = record.model ?? 'unknown'
    const key = `${record.tool}\n${model}`
    counts.set(key, { tool: record.tool, model, count: (counts.get(key)?.count ?? 0) + 1 })
  }
  return [...counts.values()]
}

/** Rebuild stable cumulative day/model snapshots from cached per-file records. */
export function buildDailySnapshots(records, machine) {
  const groups = new Map()
  // Kept outside each HTTP snapshot. A malformed unselected streaming copy is
  // still unsafe evidence, so inspect the original records before deduplication.
  const holds = new Map()
  const holdSource = (sourceId, from, through) => {
    if (!holds.has(sourceId)) { holds.set(sourceId, []) }
    holds.get(sourceId).push({ from, through })
  }
  if (records.incomplete) {
    // The flag belongs to the tool whose parser set it; an untagged array holds every tool it carries.
    const tools = records.incompleteTool ? [records.incompleteTool] : [...new Set(records.map(record => record.tool))]
    for (const tool of tools) { holdSource(localSourceId(tool, machine), records.holdFrom ?? '') }
  }
  // A record's own fault affects only the days its message lands on: deduplication can carry a
  // counter from any copy of a message into the copy it keeps, which may sit on another day.
  const claudeRecords = records.filter(record => record.tool === 'claude')
  const faultyMessages = new Set(claudeRecords.filter(record => record.claudeInvalidCounters).map(claudeMessageIdentity))
  for (const record of claudeRecords) {
    const identity = claudeMessageIdentity(record)
    if (record.claudeInvalidCounters || (identity && faultyMessages.has(identity))) {
      holdSource(localSourceId('claude', machine), record.date ?? '', record.date)
    }
  }
  for (const record of deduplicateClaudeRecords(records)) {
    const metadata = sourceMetadata(record.tool, record.model, machine, record.modelProvider)
    if (!metadata || !record.date || !record.model) { continue }

    const tier = record.serviceTier ?? 'unknown'
    const speed = record.speed ?? 'unknown'
    const geo = record.inferenceGeo ?? 'unknown'
    const claudeTiered = record.tool === 'claude' && claudeTieredModel(record.model)
    const eventKey = record.tool === 'claude'
      ? `claude:${record.date}:${record.model}:${tier}:${speed}:${geo}${claudeTiered ? `:${record.claudePromptContext ?? 'prompt_unknown'}` : ''}`
      : record.tool === 'gemini-review'
        ? `gemini-review:${record.date}:${record.model}:${record.context}`
        : `${record.tool}:${record.date}:${record.model}`
    let group = groups.get(eventKey)
    if (!group) {
      group = {
        ...metadata,
        tool: record.tool,
        date: record.date,
        model: record.model,
        eventKey,
        serviceTier: record.serviceTier,
        speed: record.speed,
        inferenceGeo: record.inferenceGeo,
        context: claudeTiered ? record.claudePromptContext : record.context,
        claudeTiered,
        input: 0,
        output: 0,
        cacheRead: 0,
        cacheWrite: 0,
        cacheWrite1h: 0,
        cacheWrite5m: 0,
        thought: 0,
        costUsd: 0,
        cacheDurationsObserved: true,
        occurredAtUtc: `${record.date}T00:00:00.000Z`,
      }
      groups.set(eventKey, group)
    }

    const usage = recordTokens(record)
    for (const [key, value] of Object.entries({ ...usage, cacheWrite5m: token(record.cacheWrite5mTokens) })) {
      if (record.tool === 'claude' && checkedTokenSum([group[key], value]) === null) {
        holdSource(metadata.sourceId, record.date, record.date)
      }
      group[key] += value
    }
    if (usage.cacheWrite > 0 && !(Object.hasOwn(record, 'cacheWrite1hTokens') && Object.hasOwn(record, 'cacheWrite5mTokens'))) {
      group.cacheDurationsObserved = false
    }
    group.costUsd += token(record.costUsd)
    const occurredAtUtc = isoTimestamp(record.occurredAtUtc)
    if (occurredAtUtc && occurredAtUtc > group.occurredAtUtc) { group.occurredAtUtc = occurredAtUtc }
  }

  const snapshots = [...groups.values()]
    .filter(group => !isHeld(holds, group.sourceId, group.eventKey) && [group.input, group.output, group.cacheRead, group.cacheWrite, group.thought].some(value => value > 0))
    .sort((a, b) => a.eventKey.localeCompare(b.eventKey))
    .map(group => {
      return {
        provider: group.provider,
        model: group.model,
        inputTokens: group.input,
        outputTokens: group.output,
        cacheReadTokens: group.cacheRead,
        cacheWriteTokens: group.cacheWrite,
        cacheWrite1hTokens: group.cacheWrite1h,
        thoughtTokens: group.thought,
        costUsd: group.costBasis === 'providerEstimated' ? roundCost(group.costUsd) : null,
        eventKey: group.eventKey,
        occurredAtUtc: group.occurredAtUtc,
        sourceId: group.sourceId,
        sourceKind: 'localTelemetry',
        usageScope: group.usageScope ?? 'subscription',
        costBasis: group.costBasis ?? 'notional',
        runtime: group.runtime,
        rawPayload: JSON.stringify({
          source: 'observatory-sweep',
          tool: group.tool,
          machine: machineLabel(machine),
          ...(group.tool === 'codex' ? { processing: 'standard', context: 'short', region: 'global' } : {}),
          ...(group.tool === 'gemini-review' ? { service: 'Gemini Developer API', tier: 'standard', context: group.context } : {}),
          ...(group.claudeTiered ? {
            claude_prompt_context_version: '1',
            claude_prompt_context_basis: 'deduplicated_message_group',
            ...(group.context ? { context: group.context } : {}),
          } : {}),
          ...(group.serviceTier ? { service_tier: group.serviceTier } : {}),
          ...(group.speed ? { speed: group.speed } : {}),
          ...(group.inferenceGeo ? { inference_geo: group.inferenceGeo } : {}),
          thinking_tokens: group.thought,
          ...(group.cacheWrite > 0 && group.cacheDurationsObserved ? { cache_creation: {
            ephemeral_5m_input_tokens: group.cacheWrite5m,
            ephemeral_1h_input_tokens: group.cacheWrite1h,
          } } : {}),
        }),
      }
    })
  Object.defineProperty(snapshots, 'holds', { value: holds })
  return snapshots
}

/** Merge hold maps (sourceId or tool to its held day ranges), keeping every range per key. */
export function mergeHolds(...maps) {
  const merged = new Map()
  for (const map of maps) {
    for (const [key, ranges] of map) {
      if (!merged.has(key)) { merged.set(key, []) }
      merged.get(key).push(...ranges)
    }
  }
  return merged
}

const eventKeyDay = eventKey => /^[^:]+:(\d{4}-\d{2}-\d{2})(?::|$)/.exec(eventKey)?.[1]

// eventKey is `<tool>:<UTC date>:...` for every local-telemetry key. A key with no readable date
// is held whenever its source has any hold, because its day cannot be shown to lie outside it.
function isHeld(holds, sourceId, eventKey) {
  const ranges = holds.get(sourceId) ?? []
  const day = eventKeyDay(eventKey)
  return ranges.some(({ from, through }) =>
    day === undefined || ((from === '' || day >= from) && (through === undefined || day <= through)))
}

function zeroSnapshot(snapshot) {
  return {
    ...snapshot,
    inputTokens: 0,
    outputTokens: 0,
    cacheReadTokens: 0,
    cacheWriteTokens: 0,
    cacheWrite1hTokens: 0,
    thoughtTokens: 0,
    costUsd: null,
    rawPayload: JSON.stringify({
      source: 'observatory-sweep',
      tool: snapshot.runtime,
      tombstone: true,
    }),
  }
}

/** Earliest UTC day per key of `items`, read with `dayOf` (undefined days are skipped). */
function earliestDays(items, keyOf, dayOf) {
  const earliest = new Map()
  for (const item of items) {
    const day = dayOf(item)
    if (typeof day !== 'string') { continue }
    const key = keyOf(item)
    if (!earliest.has(key) || day < earliest.get(key)) { earliest.set(key, day) }
  }
  return earliest
}

/**
 * Plan current snapshots plus zero corrections for server keys that vanished locally.
 * `provableFrom` maps a source to the earliest day its surviving local files still cover. A
 * vanished key dated before that day (or undated, or in a source with no surviving records) may
 * only have aged out of the vendor CLI's own retention, so it is frozen rather than zeroed.
 */
export function planSnapshotSubmissions(
  snapshots, inventory = [], holds = snapshots.holds ?? new Map(),
  provableFrom = earliestDays(snapshots, snapshot => snapshot.sourceId, snapshot => eventKeyDay(snapshot.eventKey)),
) {
  const identity = snapshot => `${snapshot.sourceId}\n${snapshot.eventKey}`
  const currentKeys = new Set(snapshots.map(identity))
  const submissions = snapshots.filter(snapshot => !isHeld(holds, snapshot.sourceId, snapshot.eventKey)).map(snapshot => ({ snapshot, active: true }))
  for (const snapshot of Object.values(inventory)) {
    if (isHeld(holds, snapshot.sourceId, snapshot.eventKey)) { continue }
    const day = eventKeyDay(snapshot.eventKey)
    const floor = provableFrom.get(snapshot.sourceId)
    if (floor === undefined || day === undefined || day < floor) { continue }
    if (!currentKeys.has(identity(snapshot))) {
      // ponytail: /api/events has correction but no deletion. Zero corrections
      // leave a one-request ceiling per removed key; add deletion only if request counts need exact removal.
      submissions.push({ snapshot: zeroSnapshot(snapshot), active: false })
    }
  }
  return submissions.sort((a, b) => {
    if (a.active !== b.active) { return a.active ? -1 : 1 }
    return a.snapshot.sourceId.localeCompare(b.snapshot.sourceId)
      || a.snapshot.eventKey.localeCompare(b.snapshot.eventKey)
  })
}

/** Parse changed files only and return a cache containing exactly the active scan. */
export async function updateFileCache(files, cache, parse, read = path => readFile(path, 'utf8')) {
  const next = {}
  const records = []
  let incomplete = false
  // Held day ranges (one per held file), files that hold, and cache reuses.
  const holds = []
  let heldFiles = 0
  let reusedFiles = 0
  const holdFile = (file, from, fileRecords) => {
    incomplete = true
    heldFiles++
    holds.push({ from, through: fileHoldThrough(file, fileRecords, from) })
  }
  // Invalid Claude counters hold their own day later (buildDailySnapshots); the file counts as held.
  const noteHeld = (file, entry) => {
    if (entry.incomplete) { holdFile(file, entry.holdFrom ?? '', entry.records) }
    else if (entry.records.some(record => record.claudeInvalidCounters)) { heldFiles++ }
  }
  for (const file of files) {
    const cached = cache?.[file.path]
    const unchanged = file.cacheKey === undefined
      ? cached?.mtimeMs === file.mtimeMs
      : cached?.cacheKey === file.cacheKey
    if (unchanged && Array.isArray(cached.records)) {
      next[file.path] = cached
    } else {
      let parsed
      try {
        parsed = await parse(await read(file.path), file)
      } catch (error) {
        // A file rotated or locked mid-scan (TOCTOU ENOENT, SQLITE_BUSY on a live
        // Antigravity conversation) must not abort the whole sweep — and must not
        // be silently skipped either, because a skipped file's keys drop out of
        // the scan and are then tombstoned against server inventory. Reuse the
        // cached records for this path so the key stays exactly as last observed.
        if (cached && Array.isArray(cached.records)) {
          reusedFiles++
          console.error(`Read failed for ${file.path}; reusing cached records (${reusedFiles} reused this scan): ${error.message}`)
          // A failure that lasts until the file changes (an Antigravity database whose transcript
          // is gone) holds the cached days rather than reposting them as fresh observations, and
          // is cached under its new key so later runs restore the same hold.
          const firstDay = cached.records.map(record => record.date).filter(day => typeof day === 'string').sort()[0] ?? ''
          next[file.path] = file.cacheFailure
            ? {
                ...cached, cacheKey: file.cacheKey, incomplete: true,
                holdFrom: cached.incomplete ? earlierHold(cached.holdFrom ?? '', firstDay) : firstDay,
              }
            : cached
          noteHeld(file, next[file.path])
          for (const record of cached.records) { records.push(record) }
        } else {
          // Unreadable with no cached records. "Nothing was ever posted from this
          // file" only holds within one cache generation: a version bump wipes the
          // cache while the file's keys stay live in server inventory, so the scan
          // is incomplete and the source's corrections and tombstones are withheld
          // for every day up to the file's last write.
          holdFile(file, '', [])
          log(`Read failed for ${file.path}; no cached records yet:`, error.message)
          // A failure that lasts until the file changes (an Antigravity database whose transcript
          // is gone) is cached under its key, so later runs restore the same bounded hold.
          if (file.cacheFailure) {
            next[file.path] = { mtimeMs: file.mtimeMs, cacheKey: file.cacheKey, records: [], incomplete: true, holdFrom: '' }
          }
        }
        continue
      }
      next[file.path] = {
        mtimeMs: file.mtimeMs,
        ...(file.cacheKey === undefined ? {} : { cacheKey: file.cacheKey }),
        records: parsed ?? [],
        ...(parsed?.incomplete ? { incomplete: true, holdFrom: parsed.holdFrom ?? '' } : {}),
      }
    }
    noteHeld(file, next[file.path])
    for (const record of next[file.path].records) { records.push(record) }
  }
  return { cache: next, records, incomplete, holds, heldFiles, reusedFiles }
}

export function parseLocalSources(value) {
  if (value === undefined) { return new Set(DEFAULT_LOCAL_SOURCES) }
  const selected = value.split(',').map(x => x.trim().toLowerCase()).filter(Boolean)
  // A typo'd name must abort, not silently shrink the enabled set: an empty or
  // unintended subset changes which sources this run is responsible for.
  const unknown = selected.filter(x => !ALL_LOCAL_SOURCES.includes(x))
  if (unknown.length) {
    throw new Error(`Unknown OBSERVATORY_LOCAL_SOURCES value(s): ${unknown.join(', ')}. Known: ${ALL_LOCAL_SOURCES.join(', ')}`)
  }
  return new Set(selected)
}

// --- IO / orchestration -----------------------------------------------------

const VERBOSE = process.argv.includes('--verbose')
const DRY_RUN = process.argv.includes('--dry-run')
const log = (...args) => { if (VERBOSE) { console.error(...args) } }

// The state is a cache, so a missing or unparseable file starts empty; the latter is said out loud
// so a truncated or oversized file is not mistaken for a first run. An unreadable file (locked,
// permission) aborts instead: starting empty over it would overwrite state we could not read.
async function loadState(path) {
  let text
  try { text = await readFile(path, 'utf8') }
  catch (error) {
    // ENOTDIR is POSIX's "missing" when a parent of the path is a file; Windows reports ENOENT.
    if (error?.code === 'ENOENT' || error?.code === 'ENOTDIR') { return {} }
    throw error
  }
  try { return JSON.parse(text) }
  catch (error) {
    console.error(`State file ${path} is unreadable (${error.message}); starting from an empty cache.`)
    return {}
  }
}

// Sweeps on one machine are serialised: the legacy migration decides from this machine's server
// rows and then writes, so an overlapping sweep could tombstone a counterpart in between. A lock
// whose recorded process is alive is busy however old it is (a reused pid fails closed, and the
// refusal says which file to delete). The exclusive create writes the body just after creating
// the file, so a lock that is empty or unreadable is busy until it has sat unchanged this long;
// the same bound marks a takeover lock whose holder died mid-takeover.
const SWEEP_LOCK_UNREADABLE_GRACE_MS = 60_000

const pidAlive = pid => {
  try { process.kill(pid, 0); return true } catch (error) { return error?.code === 'EPERM' }
}

// 'gone' (removed meanwhile), 'busy' or 'stale', with the text read.
async function sweepLockState(lockPath, nowMs, io, isAlive) {
  let text, stats
  try {
    text = await io.readFile(lockPath, 'utf8')
    stats = await io.stat(lockPath)
  } catch (error) {
    if (error?.code === 'ENOENT') { return { state: 'gone', text: '' } }
    throw error
  }
  let lock
  try { lock = JSON.parse(text) } catch { lock = null }
  if (!Number.isInteger(lock?.pid)) {
    return { state: nowMs - stats.mtimeMs > SWEEP_LOCK_UNREADABLE_GRACE_MS ? 'stale' : 'busy', text }
  }
  return { state: isAlive(lock.pid) ? 'busy' : 'stale', text }
}

/**
 * The sweep lock's path: one lock per user, server and machine, named from a hash of the base URL
 * and machine label, so runs with different OBSERVATORY_STATE files still serialise. It lives in
 * the per-user temp directory unless a test passes `dir`.
 */
export function sweepLockPath(url, machine, dir = tmpdir()) {
  const key = createHash('sha256').update(`${url}\n${machine}`).digest('hex').slice(0, 16)
  return join(dir, `observatory-sweep-${key}.lock`)
}

/**
 * Take the machine's sweep lock, or throw when another sweep holds it.
 * The lock is an exclusive create (`wx`) holding this run's pid and start time. A stale lock is
 * never moved: a start takes it over only while holding `<lock>.takeover` (another exclusive
 * create), deletes it only if it still holds exactly the text judged stale, and then creates its
 * own with `wx`, so a start that beat it in between wins. A state directory that cannot hold the
 * lock at all (the fault a failed state save tolerates) is reported and the run goes ahead
 * unlocked: `locked` is false and the caller skips tombstones and the legacy migration.
 */
export async function acquireSweepLock(lockPath, {
  nowMs = Date.now(), io = { mkdir, writeFile, readFile, stat, unlink }, isAlive = pidAlive,
} = {}) {
  const body = JSON.stringify({ pid: process.pid, startedAt: new Date(nowMs).toISOString() })
  const takeoverPath = `${lockPath}.takeover`
  const busy = text => new Error(`Another sweep is running on this machine (lock ${lockPath}: ${text || 'empty'}); this run exits without posting. If no sweep is running, delete ${lockPath}.`)
  const unlocked = error => {
    console.error(`Sweep lock ${lockPath} could not be created (${error.message}); this run is not serialised against another, so its tombstones and the legacy migration are skipped.`)
    return { locked: false, release: async () => {}, stillHeld: async () => false }
  }
  const create = path => io.writeFile(path, body, { encoding: 'utf8', flag: 'wx' })
  // Remove a lock file only while it still holds `text`.
  const removeIf = async (path, text) => {
    const current = await io.readFile(path, 'utf8').catch(() => null)
    if (current === text) { await io.unlink(path).catch(() => {}) }
  }
  // stillHeld fences each removal: a writer stalled past the grace period can lose the lock to
  // another run, and must then stop removing anything.
  const held = {
    locked: true,
    release: () => removeIf(lockPath, body),
    stillHeld: async () => (await io.readFile(lockPath, 'utf8').catch(() => null)) === body,
  }
  // mkdir reports EEXIST when a parent is a file, so it is checked apart from the lock's own EEXIST.
  try { await io.mkdir(dirname(lockPath), { recursive: true }) } catch (error) { return unlocked(error) }
  for (let attempt = 0; attempt < 2; attempt++) {
    try {
      await create(lockPath)
      return held
    } catch (error) {
      if (error?.code !== 'EEXIST') { return unlocked(error) }
    }
    const { state, text } = await sweepLockState(lockPath, nowMs, io, isAlive)
    if (state === 'gone') { continue }
    if (state === 'busy') { throw busy(text) }
    try {
      await create(takeoverPath)
    } catch (error) {
      if (error?.code !== 'EEXIST') { throw error }
      // Another start is taking over; one whose takeover lock outlived the grace period died doing it.
      const takeoverText = await io.readFile(takeoverPath, 'utf8').catch(() => null)
      const stuck = await io.stat(takeoverPath).then(stats => nowMs - stats.mtimeMs > SWEEP_LOCK_UNREADABLE_GRACE_MS, () => false)
      if (stuck && takeoverText !== null) { await removeIf(takeoverPath, takeoverText) }
      continue
    }
    try {
      const current = await io.readFile(lockPath, 'utf8').catch(error => {
        if (error?.code === 'ENOENT') { return null }
        throw error
      })
      if (current !== null && current !== text) { throw busy(current) }
      if (current === text) { await io.unlink(lockPath).catch(() => {}) }
      try {
        await create(lockPath)
        return held
      } catch (error) {
        if (error?.code !== 'EEXIST') { return unlocked(error) }
        throw busy(await io.readFile(lockPath, 'utf8').catch(() => ''))
      }
    } finally {
      await removeIf(takeoverPath, body)
    }
  }
  throw busy(await io.readFile(lockPath, 'utf8').catch(() => ''))
}

// A failed save loses only the cache, never server data, so it must not stop the sweep posting.
// The state is written to a temp file beside it and renamed over it, so a crash or failed write
// leaves the previous file whole rather than torn.
export async function saveState(path, state, io = { mkdir, writeFile, rename, rm }) {
  if (DRY_RUN) { return }
  const temp = `${path}.${process.pid}.tmp`
  try {
    await io.mkdir(dirname(path), { recursive: true })
    await io.writeFile(temp, JSON.stringify(state), 'utf8')
    await io.rename(temp, path)
  } catch (error) {
    await io.rm(temp, { force: true }).catch(() => {})
    console.error(`State file ${path} could not be saved (${error.message}); the next run re-reads every file.`)
  }
}

async function postEvent(url, apiKey, body, mayRetry) {
  if (DRY_RUN) { log('DRYRUN would post:', JSON.stringify(body)); return true }
  try {
    const response = await observatoryFetch(`${url}/api/events`, apiKey, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    }, mayRetry)
    // The body is never read; cancel it so the socket frees up now instead of
    // whenever GC gets around to it.
    await response.body?.cancel()
    if (!response.ok) { log(`POST ${response.status} for ${body.eventKey}`); return false }
    return true
  } catch (error) {
    log(`POST failed for ${body.eventKey}:`, error.message)
    return false
  }
}

const SWEEP_STATUS_MAX_ENTRIES = 200

/**
 * Server-safe entries: a model id the server would reject must not suppress the whole report, so
 * ids are sanitised first and entries that then collide are summed. Beyond the server's cap the
 * remainder folds into one `other` entry so the total never understates.
 */
export function sweepStatusEntries(unplaced) {
  const merged = new Map()
  for (const { tool, model, count } of unplaced) {
    const safe = model.replace(/[^A-Za-z0-9._:/-]/g, '_').slice(0, 80)
    const key = `${tool}\n${safe}`
    merged.set(key, { tool, model: safe, count: (merged.get(key)?.count ?? 0) + count })
  }
  const entries = [...merged.values()].sort((a, b) => b.count - a.count)
  if (entries.length <= SWEEP_STATUS_MAX_ENTRIES) { return entries }
  const kept = entries.slice(0, SWEEP_STATUS_MAX_ENTRIES - 1)
  const rest = entries.slice(SWEEP_STATUS_MAX_ENTRIES - 1)
  return [...kept, { tool: 'other', model: 'other', count: rest.reduce((sum, e) => sum + e.count, 0) }]
}

/**
 * Reports unplaced-session counts so the server can show them as a source warning. Best effort.
 * `attemptedAt` is the run's start instant: built into the body once, so every retry carries the
 * same value and the server can count one sweep once and ignore a stale report.
 */
export async function postSweepStatus(url, apiKey, machine, unplaced, heldFiles = 0, attemptedAt, reviewHeld) {
  try {
    const response = await observatoryFetch(`${url}/api/sources/sweep-status`, apiKey, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ machine: machineLabel(machine).slice(0, 64), unplaced: sweepStatusEntries(unplaced), heldFiles, attemptedAt, reviewHeld }),
    })
    if (response.ok) { await response.body?.cancel(); return }
    // Always printed: a refused report (a clock ahead of the server, say) would otherwise drop the
    // held and unplaced warnings silently. Only the status and the server's own text are shown.
    const message = (await response.text().catch(() => '')).replace(/\s+/g, ' ').trim().slice(0, 300)
    console.error(`sweep-status POST ${response.status}${message ? `: ${message}` : ''}; held and unplaced counts were not reported.`)
  } catch (error) {
    log('sweep-status POST failed:', error.message)
  }
}

async function fetchSnapshotInventory(url, apiKey, enabled, machine) {
  const inventory = []
  const failedSources = new Set()
  for (const tool of ALL_LOCAL_SOURCES) {
    // Only the current scan's sources: fetching every source's inventory would
    // plan zero tombstones for snapshots this run is not responsible for.
    if (!enabled.has(tool)) { continue }
    const sourceId = localSourceId(tool, machine)
    try {
      const response = await observatoryFetch(
        `${url}/api/events/local-snapshots?sourceId=${encodeURIComponent(sourceId)}`,
        apiKey,
      )
      if (!response.ok) {
        await response.body?.cancel()
        throw new Error(`Inventory GET ${response.status} for ${sourceId}`)
      }
      const snapshots = await response.json()
      if (!Array.isArray(snapshots)
        || snapshots.some(snapshot => !snapshot || typeof snapshot !== 'object'
          || snapshot.sourceId !== sourceId || typeof snapshot.eventKey !== 'string')) {
        throw new Error(`Invalid inventory response for ${sourceId}`)
      }
      inventory.push(...snapshots)
    } catch (error) {
      // One source's inventory failure must not abort the other collectors.
      // Continue with an empty inventory for it — but suppress that source's
      // tombstones for the run, otherwise an unreadable inventory reads as
      // "nothing on the server" and the reconciliation zeroes real history.
      console.error(`Inventory unavailable for ${sourceId} (${error.message}); its tombstones are suppressed this run.`)
      failedSources.add(sourceId)
    }
  }
  return { inventory, failedSources }
}

const COVERED_TOKEN_FIELDS = ['inputTokens', 'outputTokens', 'cacheReadTokens', 'cacheWriteTokens', 'cacheWrite1hTokens', 'thoughtTokens']

/**
 * Whether this machine's per-machine snapshot with the same event key provably contains a legacy
 * snapshot: true when every figure the legacy key carries is at most this machine's; false when
 * one exceeds it, there is no counterpart, a token figure is present but not a number, or the row
 * has a cost listed as null (it can never be shown to be contained, so it is kept for good);
 * undefined when a figure property is absent from the legacy row (a server too old to list
 * figures) or this machine's counterpart lacks a figure, both of which a later run can supply.
 * A present-null token figure reads as 0: older clients posted null for a counter the vendor did
 * not report.
 */
function coversLegacy(mine, legacy) {
  if (mine === undefined) { return false }
  const legacyHasCost = Number.isFinite(legacy.costUsd)
  if (COVERED_TOKEN_FIELDS.some(field => !Object.hasOwn(legacy, field)) || (legacy.hasCost === true && !Object.hasOwn(legacy, 'costUsd'))) {
    return undefined
  }
  const legacyTokens = Object.fromEntries(COVERED_TOKEN_FIELDS.map(field => [field, legacy[field] === null ? 0 : legacy[field]]))
  if (Object.values(legacyTokens).some(value => !Number.isFinite(value)) || (legacy.hasCost === true && !legacyHasCost)) {
    return false
  }
  if (COVERED_TOKEN_FIELDS.some(field => !Number.isFinite(mine[field])) || (legacyHasCost && mine.costUsd === undefined)) {
    return undefined
  }
  // Only a cost the legacy key carries must be contained; a server-rated (null) cost carries none.
  return COVERED_TOKEN_FIELDS.every(field => mine[field] >= legacyTokens[field])
    && (!legacyHasCost || (Number.isFinite(mine.costUsd) && mine.costUsd >= legacy.costUsd))
}

/**
 * A posted snapshot as legacy coverage. A server-priced snapshot posts `costUsd: null` while the
 * server stores the cost it rated, so the cost is taken from the stored row when that row has
 * exactly the posted token figures; otherwise the stored cost is unknown (undefined), and a
 * legacy key with a cost stays pending until a later run reads the stored row.
 */
function withStoredCost(posted, stored) {
  if (Number.isFinite(posted.costUsd)) { return posted }
  // The server re-prices a key whose provider changes, so a stored cost from another provider is stale.
  // It serialises providers camelCase (`openAI`) while the client posts `OpenAI`.
  const sameRow = stored !== undefined
    && String(stored.provider).toLowerCase() === String(posted.provider).toLowerCase()
    && COVERED_TOKEN_FIELDS.every(field => stored[field] === posted[field])
  return { ...posted, costUsd: sameRow ? stored.costUsd : undefined }
}

// One-shot migration for the per-machine namespace: snapshots posted before source ids
// carried the @<machine> suffix still sit under the bare ids (codex-local etc.), so the
// first post-upgrade run would otherwise double all pre-upgrade history beside the new
// series. A bare id is shared by every machine, so a legacy key is zeroed only when this
// machine's own per-machine snapshot with the same event key (posted this run, or already on
// the server from an earlier run) provably contains it; every other legacy key is kept.
// The marker is recorded only once every legacy key was zeroed or kept by that rule: a failed
// fetch or post, or a counterpart whose figures are not known yet, leaves it unset for a retry.
// A legacy key on a day this machine holds is decided only when this machine already covers it.
async function migrateLegacySourceIds(url, apiKey, enabled, state, observedAtUtc, replacementVerified, replacements, isDayHeld, mayRemove) {
  state.legacySourceMigration ??= {}
  for (const tool of enabled) {
    if (state.legacySourceMigration[tool]) { continue }
    // The legacy series is zeroed only once this machine's replacement is verified: its
    // active posts succeeded, or a clean scan proved an empty local history.
    if (!replacementVerified(tool)) { continue }
    const legacyId = LOCAL_SOURCE_IDS[tool]
    let legacyInventory
    try {
      const response = await observatoryFetch(
        `${url}/api/events/local-snapshots?sourceId=${encodeURIComponent(legacyId)}`,
        apiKey,
      )
      if (!response.ok) {
        await response.body?.cancel()
        throw new Error(`Inventory GET ${response.status} for ${legacyId}`)
      }
      legacyInventory = await response.json()
      if (!Array.isArray(legacyInventory)
        || legacyInventory.some(snapshot => !snapshot || typeof snapshot !== 'object'
          || snapshot.sourceId !== legacyId || typeof snapshot.eventKey !== 'string')) {
        throw new Error(`Invalid inventory response for ${legacyId}`)
      }
    } catch (error) {
      console.error(`Legacy inventory unavailable for ${legacyId} (${error.message}); the migration is retried next run.`)
      continue
    }
    const mine = replacements(tool)
    // On a held day only a covering verdict is final: the server already holds at least the legacy
    // figures under this machine's id. Anything else stays pending, as the day may post more once released.
    const verdicts = legacyInventory.map(snapshot => {
      const verdict = coversLegacy(mine.get(snapshot.eventKey), snapshot)
      return verdict !== true && isDayHeld(tool, snapshot.eventKey) ? undefined : verdict
    })
    const superseded = legacyInventory.filter((_, index) => verdicts[index] === true)
    const unknown = verdicts.filter(verdict => verdict === undefined).length
    let completed = unknown === 0
    for (const snapshot of superseded) {
      if (!await mayRemove()) { return }
      if (!await postEvent(url, apiKey, { ...zeroSnapshot(snapshot), observedAtUtc }, mayRemove)) {
        completed = false
      }
    }
    if (superseded.length > 0) {
      console.error(`Tombstoned ${superseded.length} legacy ${legacyId} key(s) this machine's per-machine series contains; ${legacyInventory.length - superseded.length} kept.`)
    }
    if (unknown > 0) {
      console.error(`${unknown} legacy ${legacyId} key(s) cannot be compared yet (their day is held, the server lists no figures for them, or this machine's matching key lacks one) and are kept; the migration is retried next run.`)
    }
    if (!completed) {
      console.error(`Legacy migration for ${legacyId} did not finish; it is retried next run.`)
      continue
    }
    state.legacySourceMigration[tool] = observedAtUtc
  }
}

async function listMatching(dir, matches, out = [], io = { readdir, stat }, topLevel = true) {
  let entries
  try { entries = await io.readdir(dir, { withFileTypes: true }) }
  catch (error) {
    if (topLevel && error?.code === 'ENOENT') { return out }
    throw error
  }
  for (const entry of entries) {
    const full = join(dir, entry.name)
    if (entry.isDirectory()) { await listMatching(full, matches, out, io, false) }
    else if (matches(entry.name)) {
      const details = await io.stat(full)
      out.push({ path: full, mtimeMs: details.mtimeMs })
    }
  }
  return out
}

export const listJsonl = (dir, out = [], io = { readdir, stat }, topLevel = true) =>
  listMatching(dir, name => name.endsWith('.jsonl'), out, io, topLevel)

const listDatabases = dir => listMatching(dir, name => name.endsWith('.db'))

const listUsageJson = dir => listMatching(dir, name => name === 'usage.json')

// A discovery root that is missing or holds no entries at all proves nothing
// about the source's history: the home may be unmounted (an empty mount point
// lists exactly like this) or a *_HOME override may be mistyped. Only a
// populated root makes an empty scan authoritative.
async function discoveryRootPopulated(dir, accept = () => true) {
  try { return (await readdir(dir, { withFileTypes: true })).some(accept) }
  catch { return false }
}

// The Gemini review lane shares ~/.gemini/tmp with every other Gemini CLI project, so only a
// gem-review-* directory shows that the review history is mounted.
const geminiReviewEntry = entry => entry.isDirectory() && entry.name.toLowerCase().startsWith('gem-review-')

/**
 * Scan every enabled source and return its records plus two disjoint source
 * sets. `incompleteSources` hold days (`holds`) whose corrections and
 * tombstones are withheld. `emptySources` scanned cleanly and found no records
 * under a populated discovery root, so their empty history is verified for the
 * legacy migration. A source whose root is missing or entry-less (unmounted
 * home, mistyped *_HOME) lands in neither set. `provableFrom` is each tool's
 * earliest record day; older server keys are never tombstoned.
 */
export async function scanRecords(cfg, state, enabled, discover = listJsonl) {
  const records = []
  const incompleteSources = new Set()
  const emptySources = new Set()
  const holds = new Map()
  const heldFiles = new Map()
  // Earliest day any surviving local file of the tool records usage on.
  const provableFrom = new Map()
  const noteScan = async (tool, root, result, accept) => {
    if (result.heldFiles > 0) { heldFiles.set(tool, result.heldFiles) }
    const earliest = earliestDays(result.records, () => tool, record => record.date).get(tool)
    if (earliest !== undefined) { provableFrom.set(tool, earliest) }
    if (result.incomplete) {
      incompleteSources.add(tool)
      holds.set(tool, result.holds)
    }
    else if (result.records.length === 0 && await discoveryRootPopulated(root, accept)) { emptySources.add(tool) }
  }
  if (state.parseCacheVersion !== PARSE_CACHE_VERSION) {
    state.files = {}
    state.parseCacheVersion = PARSE_CACHE_VERSION
  }
  state.files ??= {}

  if (enabled.has('codex')) {
    const root = join(cfg.codexHome, 'sessions')
    const files = await discover(root)
    const result = await updateFileCache(files, state.files.codex, parseCodexRecords)
    state.files.codex = result.cache
    await noteScan('codex', root, result)
    for (const record of result.records) { records.push(record) }
  }

  if (enabled.has('copilot')) {
    const root = join(cfg.copilotHome, 'session-state')
    const files = (await discover(root))
      .filter(file => basename(file.path) === 'events.jsonl')
    const result = await updateFileCache(files, state.files.copilot, content => {
      const parsed = parseCopilot(content)
      if (!parsed) { return [] }
      const occurredAtUtc = parsed.endedAt
      return withHold(Object.entries(parsed.perModel).map(([model, cum]) => ({
        tool: 'copilot',
        date: occurredAtUtc.slice(0, 10),
        model,
        occurredAtUtc,
        cum,
        thoughtTokens: cum.reasoning,
      })), 'copilot', parsed.incomplete ? occurredAtUtc.slice(0, 10) : undefined)
    })
    state.files.copilot = result.cache
    await noteScan('copilot', root, result)
    for (const record of result.records) { records.push(record) }
  }

  if (enabled.has('claude')) {
    const root = join(cfg.claudeHome, 'projects')
    const files = await discover(root)
    const result = await updateFileCache(files, state.files.claude, content => parseClaude(content), path => readFile(path))
    state.files.claude = result.cache
    await noteScan('claude', root, result)
    for (const record of result.records) { records.push(record) }
  }

  if (enabled.has('kimi')) {
    const root = join(cfg.kimiHome, 'sessions')
    const files = (await discover(root))
      .filter(file => basename(file.path) === 'wire.jsonl')
    const result = await updateFileCache(files, state.files.kimi, content => parseKimi(content))
    state.files.kimi = result.cache
    await noteScan('kimi', root, result)
    for (const record of result.records) { records.push(record) }
  }

  if (enabled.has('gemini')) {
    const root = join(cfg.geminiHome, 'tmp')
    const files = (await discover(root))
      .filter(file => /[\\/]gem-review-[^\\/]+[\\/]chats[\\/]session-[^\\/]+\.jsonl$/i.test(file.path))
    const result = await updateFileCache(files, state.files.gemini, content => parseGeminiReview(content))
    state.files.gemini = result.cache
    await noteScan('gemini', root, result, geminiReviewEntry)
    for (const record of result.records) { records.push(record) }
  }

  if (enabled.has('antigravity')) {
    const conversationRoot = join(cfg.geminiHome, 'antigravity-cli')
    const root = join(conversationRoot, 'conversations')
    const files = []
    for (const file of await listDatabases(root)) {
      const sessionId = basename(file.path, '.db')
      const transcriptPath = join(conversationRoot, 'brain', sessionId, '.system_generated', 'logs', 'transcript.jsonl')
      try {
        const transcript = await stat(transcriptPath)
        files.push({ ...file, transcriptPath, lastWriteMs: Math.max(file.mtimeMs, transcript.mtimeMs), cacheKey: `${file.mtimeMs}:${transcript.mtimeMs}` })
      } catch (error) {
        if (error?.code !== 'ENOENT') { throw error }
        // A database whose transcript is gone is not an absent conversation: keep it in
        // the scan under a key no parsed entry carries, so the parse's read fails and
        // updateFileCache reuses the cached records, or else caches a hold through the
        // database's last-write day under this key.
        files.push({ ...file, transcriptPath, cacheKey: `${file.mtimeMs}:no-transcript`, cacheFailure: true })
      }
    }
    const result = await updateFileCache(
      files,
      state.files.antigravity,
      async (_path, file) => parseAntigravityDatabase(file.path, await readFile(file.transcriptPath, 'utf8')),
      path => path,
    )
    state.files.antigravity = result.cache
    await noteScan('antigravity', root, result)
    for (const record of result.records) { records.push(record) }
  }

  if (enabled.has('grok')) {
    const root = join(cfg.grokHome, 'sessions')
    const files = await listUsageJson(root)
    const result = await updateFileCache(files, state.files.grok, content => parseGrok(content))
    state.files.grok = result.cache
    await noteScan('grok', root, result)
    for (const record of result.records) { records.push(record) }
  }

  if (enabled.has('pi')) {
    const root = join(cfg.piHome, 'sessions')
    const files = await discover(root)
    const result = await updateFileCache(files, state.files.pi, content => parsePi(content))
    state.files.pi = result.cache
    await noteScan('pi', root, result)
    for (const record of result.records) { records.push(record) }
  }

  return { records, incompleteSources, emptySources, holds, heldFiles, provableFrom }
}

// Only the typed journal may enter the automated lane. Historical imports
// require an explicit send. Preserve the original wire decimals after validation.
const reviewLabels = ['service', 'producer', 'runId', 'actor', 'vendor', 'role', 'phase', 'chunk', 'funding', 'status', 'reason']
const reviewMoney = ['clientUsd', 'providerUsd', 'billedUsd', 'heuristicUsd']
const reviewCounters = ['input', 'output', 'read', 'write', 'write1h']
const reviewKeys = new Set([...reviewLabels, ...reviewMoney, 'expectedRoles', 'expectedRunRoles', 'invocationId', 'planId', 'planSize', 'models', 'occurredAt', 'evidenceKey'])
const reviewModelKeys = new Set(['model', 'context', ...reviewCounters])
const reviewUuid = /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/
const reviewLabel = value => typeof value === 'string' && /^[a-zA-Z0-9_.:+-][a-zA-Z0-9_.:/+-]{0,199}$/.test(value) && !value.includes(':/')
const optionalCount = n => n == null || (Number.isSafeInteger(n) && n >= 0 && n <= 1e12)

function validReviewRecord(call, id) {
  return call?.producer === 'review-driver' && call.invocationId === id &&
    Object.keys(call).every(key => reviewKeys.has(key)) &&
    ['planned','incomplete','completed','failed','skipped'].includes(call.status) &&
    (call.service == null || (call.service === 'gemini-developer-api' && typeof call.vendor === 'string' && call.vendor.toLowerCase() === 'google')) &&
    reviewLabels.every(k => call[k] == null || reviewLabel(call[k])) &&
    [call.expectedRoles, call.expectedRunRoles].every(roles =>
      roles == null || (Array.isArray(roles) && roles.length <= 32 && roles.every(reviewLabel))) &&
    reviewMoney.every(k => call[k] == null || (Number.isFinite(call[k]) && call[k] >= 0 && call[k] <= 1e9)) &&
    (call.evidenceKey == null || (typeof call.evidenceKey === 'string' && /^[a-f0-9]{64}$/.test(call.evidenceKey))) &&
    typeof call.occurredAt === 'string' && /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|\+00:00)$/.test(call.occurredAt) &&
    typeof call.planId === 'string' && reviewUuid.test(call.planId) && Number.isInteger(call.planSize) && call.planSize > 0 &&
    Array.isArray(call.models) && call.models.length <= 32 && call.models.every(m =>
      m && Object.keys(m).every(k => reviewModelKeys.has(k)) && reviewLabel(m.model) &&
      (m.context == null || ['short','long','prompt_le_100000','prompt_gt_100000'].includes(m.context)) && reviewCounters.every(k => optionalCount(m[k])))
}

const isQueuedReview = entry => entry.isFile() && reviewUuid.test(entry.name.split('.')[0]) &&
  /\.(sending[12]?|json|held)$/.test(entry.name)

// Report possible spelling/configuration drift locally only. Never disclose
// the existence, size or contents of another destination's queue to a server.
async function warnOtherReviewQueues(root, active) {
  try {
    const dirs = await readdir(root, { withFileTypes: true })
    for (const entry of dirs) {
      if (!entry.isDirectory() || !/^[a-f0-9]{64}$/.test(entry.name) || entry.name === active) continue
      const files = await readdir(join(root,entry.name), { withFileTypes: true })
      if (files.some(isQueuedReview)) {
        console.error('Review evidence is waiting for another destination. Check that OBSERVATORY_URL matches the producer exactly, including the host name.')
        return
      }
    }
  } catch (error) {
    if (error.code !== 'ENOENT') console.error('Unable to inspect other review queues. Check local access.')
  }
}

// The machine sweep lock protects snapshots, but different machine labels
// can share an outbox. Serialize claims by the destination directory. The producer
// publishes by atomic replace. Claim before reading so a terminal result
// written during an HTTP request cannot be removed by that request's ACK.
export async function drainReviewOutbox(root, destination, apiKey, stillHeld, post = observatoryFetch) {
  const url = observatoryUrl(destination)
  const active = createHash('sha256').update(url).digest('hex')
  const dir = join(root, active)
  await warnOtherReviewQueues(root, active)
  try { await stat(dir) }
  catch (error) { if (error.code === 'ENOENT') return { acknowledged: 0, held: 0 }; throw error }
  const queueLock = await acquireSweepLock(join(root, active+'.lock'))
  try {
    if (!queueLock.locked) throw new Error('Review queue lock unavailable')
    return await drainPartition(dir, url, apiKey, async () => await stillHeld() && await queueLock.stillHeld(), post)
  } finally { await queueLock.release() }
}

async function drainPartition(dir, url, apiKey, stillHeld, post) {
  const result = { acknowledged: 0, held: 0 }
  const entries = await readdir(dir, { withFileTypes: true })
  const files = entries.filter(e => e.isFile() && /\.(sending[12]?|json)$/.test(e.name))
    .map(e => e.name).sort().reverse()
  const attempted = new Set()
  for (const name of files) {
    const id = name.split('.')[0]
    if (!reviewUuid.test(id) || name.split('.').length !== 2) continue
    if (!await stillHeld()) break
    const claim = name.endsWith('.json') ? id+'.sending' : name
    const path = join(dir, claim)
    // One claim per invocation per sweep. An older .sending* sorts ahead
    // of .json. Leave every later version untouched even on a rejected receipt.
    if (attempted.has(id)) continue
    attempted.add(id)
    // Keep permanent rejections for inspection without starving newer versions.
    // Only rename the claimed file, never the producer's newer .json.
    const reject = async () => {
      if (!await stillHeld()) return
      const suffix = claim.endsWith('2') ? randomUUID()+'.held' : claim.endsWith('1') ? 'sending2' : 'sending1'
      await rename(path, join(dir, id+'.'+suffix))
    }
    try {
      if (name.endsWith('.json')) await rename(join(dir, name), path)
      if ((await stat(path)).size > 32768) { await reject(); continue }
      const body = await readFile(path, 'utf8')
      let call
      try { call = JSON.parse(body) } catch { await reject(); continue }
      if (!validReviewRecord(call, id)) { await reject(); continue }
      const response = await post(url+'/api/adversarial-review/invocations', apiKey, {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body,
      }, stillHeld)
      if (!response.ok) {
        // The status is authoritative even if the connection closed mid-body.
        try { await response.body?.cancel() } catch { /* best-effort cleanup */ }
        if ([400,409,413,422].includes(response.status)) await reject()
        if ([401,403,404,429].includes(response.status) || response.status >= 500) break
        continue
      }
      const receipt = await response.json()
      if (receipt.invocationId !== id || !Number.isSafeInteger(receipt.revision) || receipt.revision < 1) throw new Error('bad receipt')
      if (!await stillHeld()) break
      await unlink(path)
      result.acknowledged++
    } catch {
      // A timeout or invalid receipt leaves delivery uncertain. Stop here so
      // a large backlog cannot delay all other telemetry for hours.
      break
    }
  }
  // Include untouched files after a credential error or lock loss, plus quarantine.
  result.held = (await readdir(dir, { withFileTypes: true })).filter(isQueuedReview).length
  return result
}

export async function main(options = {}) {
  if (!process.env.OBSERVATORY_API_KEY) { console.error('OBSERVATORY_API_KEY not set; nothing to do.'); process.exit(0) }
  const statePath = process.env.OBSERVATORY_STATE ?? join(homedir(), '.ai-observatory', 'sweep-state.json')
  // A dry run writes nothing, so it neither needs nor blocks the lock.
  const lock = DRY_RUN
    ? { locked: true, release: async () => {}, stillHeld: async () => true }
    : await acquireSweepLock(sweepLockPath(
      observatoryUrl(process.env.OBSERVATORY_URL ?? 'http://localhost:5039'),
      machineLabel(process.env.OBSERVATORY_MACHINE ?? hostname()),
      options.lockDir,
    ))
  try {
    await sweepOnce(options, statePath, lock)
  } finally { await lock.release() }
}

async function reviewDeliveryStatus(lock, url, apiKey) {
  const root = process.env.OBSERVATORY_REVIEW_OUTBOX ?? join(homedir(), '.ai-observatory', 'review-outbox')
  try {
    if (!process.env.OBSERVATORY_URL) {
      const dirs = await readdir(root, { withFileTypes: true })
      if (dirs.some(d => d.isDirectory() && /^[a-f0-9]{64}$/.test(d.name))) {
        console.error('Review delivery disabled. Set OBSERVATORY_URL to the producer destination.')
      }
      return
    }
    if (!lock.locked || !await lock.stillHeld()) return
    const receipt = await drainReviewOutbox(root, url, apiKey, () => lock.stillHeld())
    if (receipt.held) console.error('Review delivery incomplete: '+receipt.held+' pending or quarantined evidence files.')
    return receipt.held
  } catch (error) {
    if (error.code !== 'ENOENT') console.error('Unable to inspect the review outbox. Check access and sweep configuration.')
  }
}

async function sweepOnce({ discover = listJsonl, now = () => new Date() }, statePath, lock) {
  const { locked } = lock
  // Checked before every removal; once the lock is lost, no removal follows for the rest of the run.
  let lockLost = false
  const mayRemove = async () => {
    if (!lockLost && !await lock.stillHeld()) {
      lockLost = true
      console.error('This run lost the sweep lock to another run; skipped removals (tombstones, legacy zeroes and the final state save).')
    }
    return !lockLost
  }
  const url = observatoryUrl(process.env.OBSERVATORY_URL ?? 'http://localhost:5039')
  const apiKey = process.env.OBSERVATORY_API_KEY
  const observedAtUtc = now().toISOString()

  const cfg = {
    codexHome: process.env.CODEX_HOME ?? join(homedir(), '.codex'),
    copilotHome: process.env.COPILOT_HOME ?? join(homedir(), '.copilot'),
    claudeHome: process.env.CLAUDE_HOME ?? join(homedir(), '.claude'),
    kimiHome: process.env.KIMI_HOME ?? join(homedir(), '.kimi-code'),
    geminiHome: process.env.GEMINI_HOME ?? join(homedir(), '.gemini'),
    grokHome: process.env.GROK_HOME ?? join(homedir(), '.grok'),
    piHome: process.env.PI_HOME ?? join(homedir(), '.pi', 'agent'),
  }
  const state = await loadState(statePath)
  delete state.emitted
  const enabled = parseLocalSources(process.env.OBSERVATORY_LOCAL_SOURCES)
  const machine = machineLabel(process.env.OBSERVATORY_MACHINE ?? hostname())
  // A dry run previews without touching the server: no inventory reads either,
  // so the preview also works offline.
  const { inventory, failedSources } = DRY_RUN
    ? { inventory: [], failedSources: new Set() }
    : await fetchSnapshotInventory(url, apiKey, enabled, machine)
  const { records, emptySources, holds: scanHolds, heldFiles, provableFrom } = await scanRecords(cfg, state, enabled, discover)
  const snapshots = buildDailySnapshots(records, machine)
  const unplaced = countUnplaced(records, machine)
  for (const { tool, model, count } of unplaced) {
    console.error(`UNPLACED ${tool} model=${model} sessions=${count}`)
  }
  // Incomplete sources can be removed before submission planning. Report them once
  // before any POST, including incompleteness restored from the parse cache.
  const holds = mergeHolds(
    new Map([...scanHolds].map(([tool, ranges]) => [localSourceId(tool, machine), ranges])),
    snapshots.holds,
  )
  for (const [sourceId, ranges] of holds) {
    const scope = ranges.map(describeHold).join(', ')
    console.error(`Scan incomplete for ${sourceId} (possible causes: unreadable file, malformed JSONL, malformed assistant usage or timestamp, or invalid or overflowed counters); keys for ${scope} are held until the affected file(s) parse cleanly or are deleted, which can be many runs; keys for other days are unaffected.`)
  }
  const heldFileCount = [...heldFiles.values()].reduce((sum, count) => sum + count, 0)
  // Always posted: a held scan reports its held file count, so it never reads as a clean sweep.
  if (!DRY_RUN) {
    const reviewHeld = await reviewDeliveryStatus(lock, url, apiKey)
    await postSweepStatus(url, apiKey, machine, unplaced, heldFileCount, observedAtUtc, reviewHeld)
  }
  const submissions = planSnapshotSubmissions(
    snapshots, inventory, holds,
    new Map([...provableFrom].map(([tool, day]) => [localSourceId(tool, machine), day])),
  )
  await saveState(statePath, state)

  let posted = 0
  const activeSucceeded = new Map()
  // This machine's per-machine snapshot per source and event key, for the legacy migration: what
  // the server already holds from earlier runs, updated by this run's successful posts, so a key
  // replaced before its local file aged out still counts as replaced.
  const replacements = new Map()
  const replacementsOf = sourceId => {
    if (!replacements.has(sourceId)) { replacements.set(sourceId, new Map()) }
    return replacements.get(sourceId)
  }
  for (const snapshot of inventory) { replacementsOf(snapshot.sourceId).set(snapshot.eventKey, snapshot) }
  // A source whose clean scan verified an empty local history (populated
  // discovery root, no read failures, no records) has nothing left to replace:
  // seed success for the legacy migration below. It plans no tombstones (no
  // surviving file covers a day; see planSnapshotSubmissions). Every other
  // source without active submissions stays unseeded and keeps suppressing.
  for (const tool of emptySources) {
    activeSucceeded.set(localSourceId(tool, machine), true)
  }
  for (const submission of submissions.filter(item => item.active)) {
    const succeeded = await postEvent(
      url,
      apiKey,
      { ...submission.snapshot, observedAtUtc },
    )
    activeSucceeded.set(
      submission.snapshot.sourceId,
      (activeSucceeded.get(submission.snapshot.sourceId) ?? true) && succeeded,
    )
    if (succeeded) {
      posted++
      replacementsOf(submission.snapshot.sourceId).set(submission.snapshot.eventKey, withStoredCost(
        submission.snapshot, replacementsOf(submission.snapshot.sourceId).get(submission.snapshot.eventKey),
      ))
    }
  }
  for (const submission of submissions.filter(item => !item.active)) {
    // A key selected for removal never covers a legacy key, whether or not its tombstone posts:
    // a failed tombstone is retried next run, and the legacy copy must outlive it.
    replacementsOf(submission.snapshot.sourceId).delete(submission.snapshot.eventKey)
    // A source whose inventory could not be read this run must not be
    // tombstoned: its empty inventory is a fetch failure, not server truth.
    if (failedSources.has(submission.snapshot.sourceId)) { continue }
    // An unlocked run cannot rule out an overlapping sweep, so it only adds and never removes.
    if (!locked) { continue }
    if (!await mayRemove()) { break }
    // Held keys were already left out of the plan (planSnapshotSubmissions): a held key may
    // only have vanished from the scan, not from disk.
    // Tombstones post only for a source whose replacement is verified: its
    // active submissions all succeeded this run. `false` (a replacement exhausted
    // retries) and `undefined` (a disabled, incompletely scanned, or
    // unverifiable source) both suppress, so a partial or disabled run can
    // never zero server history.
    if (activeSucceeded.get(submission.snapshot.sourceId) !== true) { continue }
    // Server inventory is the durable retry marker: a failed tombstone remains
    // visible and is compensated by the next scheduled reconciliation.
    if (await postEvent(url, apiKey, { ...submission.snapshot, observedAtUtc }, mayRemove)) {
      posted++
    }
  }

  if (!DRY_RUN && locked) {
    await migrateLegacySourceIds(
      url, apiKey, enabled, state, observedAtUtc,
      // An unreadable per-machine inventory hides earlier replacements, so it waits.
      tool => activeSucceeded.get(localSourceId(tool, machine)) === true && !failedSources.has(localSourceId(tool, machine)),
      tool => replacementsOf(localSourceId(tool, machine)),
      // A held source posted only its unheld days, so a legacy key on a held day that this
      // machine does not already cover stays pending (the marker waits) while other days migrate.
      (tool, eventKey) => isHeld(holds, localSourceId(tool, machine), eventKey),
      mayRemove,
    )
    // The state now carries the migration marker; another run that owns the lock owns the state.
    if (await mayRemove()) { await saveState(statePath, state) }
  }

  log(`Sweep complete: ${posted} event(s) ${DRY_RUN ? 'would be ' : ''}posted.`)
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  main().catch(error => { console.error(error); process.exit(1) })
}
