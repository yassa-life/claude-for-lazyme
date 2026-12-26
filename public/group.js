// Shared by the page, the server and the tests.
export const GROUPS = ['needs', 'running', 'finished', 'idle'];

export function groupOf(s, seenAt) {
  if (s.pending || s.status === 'waiting') return 'needs';
  if (s.status === 'busy') return 'running';
  if (s.modified > seenAt) return 'finished';
  return 'idle';
}
