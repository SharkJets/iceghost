type Cmd = { id: number; status: string; createdAt: string; output?: string | null; keepFailed?: boolean }

const isPending = (s: string) => s === 'queued' || s === 'delivered' || s === 'running'

// pending always; failed until dismissed (rows from before keepFailed existed: only if newer than the newest transcript entry); newest first
export function visibleCommands<T extends Cmd>(commands: T[], newestTailAt?: string | null): T[] {
  const cut = newestTailAt ? Date.parse(newestTailAt) : NaN
  return commands
    .filter(c => isPending(c.status) || (c.status === 'failed' && c.output !== 'dismissed' && (c.keepFailed || !(Date.parse(c.createdAt) <= cut))))
    .sort((a, b) => b.id - a.id)
}
