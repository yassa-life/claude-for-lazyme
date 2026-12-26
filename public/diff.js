// Line diff for the edit view. Returns [mark, line] pairs, where mark is ' ', '-' or '+'.
export function diffLines(before, after) {
  const [a, b] = [before, after].map(s => s ? s.split('\n') : []);
  let head = 0, tail = 0;
  while (head < a.length && head < b.length && a[head] === b[head]) head++;
  while (tail < a.length - head && tail < b.length - head && a[a.length - 1 - tail] === b[b.length - 1 - tail]) tail++;
  const x = a.slice(head, a.length - tail), y = b.slice(head, b.length - tail);
  const same = list => list.map(s => [' ', s]);
  return [...same(a.slice(0, head)), ...middle(x, y), ...same(a.slice(a.length - tail))];
}

function middle(x, y) {
  // shortcut: very large edits show as all removed then all added, use a linear-space diff if that gets hard to read.
  if (x.length * y.length > 1e6) return [...x.map(s => ['-', s]), ...y.map(s => ['+', s])];
  const w = y.length + 1;
  const len = new Uint32Array((x.length + 1) * w);
  for (let i = x.length - 1; i >= 0; i--) for (let j = y.length - 1; j >= 0; j--) len[i * w + j] = x[i] === y[j] ? len[(i + 1) * w + j + 1] + 1 : Math.max(len[(i + 1) * w + j], len[i * w + j + 1]);
  const out = [];
  let i = 0, j = 0;
  while (i < x.length || j < y.length) {
    if (i < x.length && j < y.length && x[i] === y[j]) { out.push([' ', x[i++]]); j++; }
    else if (i < x.length && (j === y.length || len[(i + 1) * w + j] >= len[i * w + j + 1])) out.push(['-', x[i++]]);
    else out.push(['+', y[j++]]);
  }
  return out;
}

export function changeOf(name, input) {
  if (name === 'Edit' && typeof input.old_string === 'string' && typeof input.new_string === 'string') {
    return { file: input.file_path, note: input.replace_all ? 'Changes every match in the file' : '', lines: diffLines(input.old_string, input.new_string) };
  }
  if (name === 'Write' && typeof input.content === 'string') {
    return { file: input.file_path, note: 'Full new contents, replacing the file if it exists', lines: input.content.replace(/\n$/, '').split('\n').map(s => ['+', s]) };
  }
  return null;
}
