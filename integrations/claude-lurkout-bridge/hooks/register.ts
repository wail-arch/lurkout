import type { Hook, Register } from 'claude-code'

/** The engine interface every hook receives as `$`. */
type Engine = Parameters<Hook<'session.end'>>[0]

// The Lurkout panel listens here. 127.0.0.1 is this PC only: nothing leaves the machine.
const LURKOUT = 'http://127.0.0.1:47613/event'

type Kind = 'start' | 'working' | 'step' | 'needs' | 'done' | 'stopped' | 'end' | 'measure'

/**
 * Reports each session's state to the Lurkout side panel: working, the step it is on,
 * waiting for the person's approval, finished, and the usage limits Claude itself reports.
 *
 * Only labels go out (a file name, a command's first word), never file contents or prompts.
 * Every report is fire-and-forget: if Lurkout is closed the report is dropped and Claude
 * carries on exactly as it would without this add-on.
 */
let session = ''
let project = ''

function send($: Engine, kind: Kind, extra: Record<string, unknown> = {}): void {
  void (async () => {
    if (session === '') session = await $.session.id()
    if (project === '') project = folderName(await $.session.cwd())
    await $.http.fetch(LURKOUT, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ session, project, kind, ...extra }),
    })
  })().catch(() => {})
}

export const register: Register = on => {
  on('session.start', async ($, e, next) => {
    const started = await next(e)
    project = folderName(e.cwd)
    send($, 'start')
    return started
  })

  // The main conversation only: a subagent's turns belong to the session that started it.
  on('turn.start', ($, e, next) => {
    if (e.agentId === undefined) send($, 'working', { step: 'Thinking' })
    return next(e)
  })

  on('tool.run', ($, e, next) => {
    send($, 'step', { step: describe(e.tool, e as unknown as Record<string, unknown>) })
    return next(e)
  })

  // The engine's verdict on a tool call. "ask" in the main loop means a dialog is waiting for the person.
  on('tool.check', async ($, e, next) => {
    const verdict = await next(e)
    if (verdict.decision === 'ask' && e.tool_use_id !== undefined)
      send($, 'needs', { step: `Asks to ${describe(e.tool, (e.input ?? {}) as Record<string, unknown>, true)}` })
    return verdict
  })

  on('turn.complete', ($, e, next) => {
    if (e.agentId === undefined) send($, e.isAborted ? 'stopped' : 'done', { step: e.isAborted ? 'Stopped' : 'Finished' })
    return next(e)
  })

  // Pushed by Claude whenever a figure moves: the limits as Claude's own servers reported them.
  on('session.measure', ($, e, next) => {
    send($, 'measure', {
      context: e.context.percent ?? null,
      limits: e.rateLimits.map(w => ({ kind: w.kind, percentUsed: w.percentUsed, resetsAt: w.resetsAt ?? null })),
    })
    return next(e)
  })

  on('session.end', ($, e, next) => {
    send($, 'end')
    return next(e)
  })
}

/** "C:\Users\Wail\Desktop\Lurkout" → "Lurkout" */
function folderName(path: string): string {
  const parts = path.split(/[\\/]+/).filter(p => p.length > 0)
  return parts[parts.length - 1] ?? path
}

/** A few words for a tool call: "Edit index.html", "Run npm", "Search". Never contents. */
function describe(tool: string, input: Record<string, unknown>, lowercase = false): string {
  const text = (key: string) => (typeof input[key] === 'string' ? (input[key] as string) : '')
  const file = folderName(text('file_path') || text('notebook_path'))
  const command = text('command').trim().split(/\s+/)[0] ?? ''
  let words: string
  // A command's own short description ("Build the app") reads far better than its first word.
  if (tool === 'Bash' || tool === 'PowerShell') words = text('description') || (command && !command.startsWith('$') ? `Run ${command}` : 'Run a command')
  else if (file) words = `${tool} ${file}`
  else if (tool === 'Grep' || tool === 'Glob') words = 'Search'
  else if (tool.startsWith('mcp__')) words = tool.slice(tool.lastIndexOf('__') + 2).replace(/_/g, ' ')
  else words = tool
  words = words.length > 60 ? `${words.slice(0, 59)}…` : words
  return lowercase ? words.charAt(0).toLowerCase() + words.slice(1) : words
}
