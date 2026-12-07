// Line-based unified diff (Myers O(ND)), used for the save preview.

function editScript(a, b) {
  const n = a.length, m = b.length, max = n + m;
  const trace = [];
  let v = new Map([[1, 0]]);
  for (let d = 0; d <= max; d++) {
    trace.push(new Map(v));
    for (let k = -d; k <= d; k += 2) {
      let x = k === -d || (k !== d && (v.get(k - 1) ?? -1) < (v.get(k + 1) ?? -1)) ? v.get(k + 1) ?? 0 : (v.get(k - 1) ?? 0) + 1;
      let y = x - k;
      while (x < n && y < m && a[x] === b[y]) { x++; y++; }
      v.set(k, x);
      if (x >= n && y >= m) return backtrack(trace, a, b, d);
    }
  }
  return [];
}

function backtrack(trace, a, b, depth) {
  const ops = [];
  let x = a.length, y = b.length;
  for (let d = depth; d > 0; d--) {
    const v = trace[d];
    const k = x - y;
    const prevK = k === -d || (k !== d && (v.get(k - 1) ?? -1) < (v.get(k + 1) ?? -1)) ? k + 1 : k - 1;
    const prevX = v.get(prevK) ?? 0, prevY = prevX - prevK;
    while (x > prevX && y > prevY) { x--; y--; ops.push({ op: ' ', a: x, b: y }); }
    if (x === prevX) { y--; ops.push({ op: '+', b: y }); } else { x--; ops.push({ op: '-', a: x }); }
  }
  while (x > 0 && y > 0) { x--; y--; ops.push({ op: ' ', a: x, b: y }); }
  return ops.reverse();
}

/**
 * Unified diff of two texts: { hunks: [{ header, lines: [{ op, text, a, b }] }], added, removed }.
 * `a`/`b` are 1-based line numbers in the old/new text.
 */
export function unifiedDiff(before, after, context = 3) {
  const a = before.split('\n'), b = after.split('\n');
  // Only the changed middle goes through Myers; the common head and tail are equal by construction.
  let head = 0, tail = 0;
  while (head < a.length && head < b.length && a[head] === b[head]) head++;
  while (tail < a.length - head && tail < b.length - head && a[a.length - 1 - tail] === b[b.length - 1 - tail]) tail++;
  const shift = op => ({ op: op.op, a: op.a === undefined ? undefined : op.a + head, b: op.b === undefined ? undefined : op.b + head });
  const ops = [
    ...Array.from({ length: head }, (_, i) => ({ op: ' ', a: i, b: i })),
    ...editScript(a.slice(head, a.length - tail), b.slice(head, b.length - tail)).map(shift),
    ...Array.from({ length: tail }, (_, i) => ({ op: ' ', a: a.length - tail + i, b: b.length - tail + i })),
  ];
  const changed = ops.map((op, i) => (op.op === ' ' ? -1 : i)).filter(i => i >= 0);
  const hunks = [];
  let added = 0, removed = 0;
  for (let c = 0; c < changed.length;) {
    let from = Math.max(0, changed[c] - context), to = changed[c];
    while (c + 1 < changed.length && changed[c + 1] - to <= context * 2 + 1) to = changed[++c];
    c++;
    to = Math.min(ops.length - 1, to + context);
    const lines = ops.slice(from, to + 1).map(op => ({
      op: op.op, text: op.op === '+' ? b[op.b] : a[op.a], a: op.a === undefined ? null : op.a + 1, b: op.b === undefined ? null : op.b + 1,
    }));
    const firstA = lines.find(l => l.a)?.a ?? 0, firstB = lines.find(l => l.b)?.b ?? 0;
    const countA = lines.filter(l => l.op !== '+').length, countB = lines.filter(l => l.op !== '-').length;
    added += lines.filter(l => l.op === '+').length;
    removed += lines.filter(l => l.op === '-').length;
    hunks.push({ header: `@@ -${firstA},${countA} +${firstB},${countB} @@`, lines });
  }
  return { hunks, added, removed };
}
