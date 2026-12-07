// DSL vocabulary and lexical helpers. Mirrors the engine's PipeParser.cs, Template.cs, Expr.cs and the step/function
// registries; the server adds whatever it scrapes from src/**/*.cs at startup (see extendVocab).

export const MODIFIERS = new Set(['when', 'as', 'do', 'then', 'else', 'description', 'status', 'code', 'message', 'trusted', 'hooks', 'on']);
export const BRANCH_KEYS = ['then', 'else', 'do'];

const BASE_STEPS = ['let', 'assign', 'set', 'unset', 'validate', 'fail', 'respond', 'return', 'create', 'update', 'delete', 'foreach',
  'if', 'log', 'request', 'run', 'ignoreQuery', 'http', 'complete', 'answer'];

const BASE_FUNCTIONS = ['startswith', 'endswith', 'contains', 'tolower', 'lower', 'toupper', 'upper', 'trim', 'replace', 'substring',
  'length', 'split', 'join', 'format', 'htmlencode', 'xmlencode', 'xmldecode', 'lines', 'base64', 'unzip', 'zip', 'tostring', 'preview',
  'text', 'concat', 'coalesce', 'iif', 'isnull', 'exists', 'equals', 'int', 'round', 'max', 'min', 'now', 'utcnow', 'today', 'addseconds',
  'addminutes', 'addhours', 'adddays', 'formatdate', 'datetimetimezone', 'fromdatetimetimezone', 'newid', 'guid', 'object', 'array',
  'merge', 'pick', 'count', 'first', 'last', 'at', 'select', 'filterby', 'distinct', 'parsejson', 'tojson', 'append', 'take', 'skipitems',
  'sortby', 'filter', 'mapitems', 'flatten', 'omit', 'prop', 'header', 'keys', 'has', 'matches', 'sum', 'hash', 'uniquestring', 'query',
  'get', 'where', 'lookup', 'botframeworktoken', 'teamsid', 'teamsidvalue', 'teamstext', 'teamshtml', 'teamsmessageid', 'mimeparse',
  'mimeformat', 'base64decode', 'apipaths', 'schemaof', 'armresource', 'armresources', 'armallowed', 'permissionnames', 'kql', 'rank',
  'extracts', 'plaintext'];

// Expression operators and lambda quantifiers: identifiers that may be followed by '(' without being functions.
export const OPERATORS = new Set(['eq', 'ne', 'gt', 'ge', 'lt', 'le', 'and', 'or', 'not', 'add', 'sub', 'mul', 'div', 'mod', 'in']);
const LAMBDAS = new Set(['any', 'all']);

export const vocab = {
  steps: new Map(BASE_STEPS.map(s => [s.toLowerCase(), s])),
  functions: new Set(BASE_FUNCTIONS),
  source: 'built-in list',
};

/** Merges the names the server scraped from the engine source into the vocabulary. */
export function extendVocab(scraped) {
  if (!scraped) return;
  for (const s of scraped.steps ?? []) vocab.steps.set(s.toLowerCase(), s);
  for (const f of scraped.functions ?? []) vocab.functions.add(f.toLowerCase());
  if ((scraped.steps?.length ?? 0) + (scraped.functions?.length ?? 0) > 0) vocab.source = 'engine source';
}

export const isStep = name => vocab.steps.has(String(name).toLowerCase());
export const isFunction = name => vocab.functions.has(String(name).toLowerCase());

/**
 * Splits text on a separator outside single-quoted literals and (), [], {} — the rule PipeParser.Split applies.
 * Returns { parts: [{ text, start }], error } where error is the engine's wording for the first lexical problem.
 */
export function splitTop(text, sep) {
  const parts = [];
  let depth = 0, from = 0, quote = false, error = null;
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (quote) {
      if (c === "'") {
        if (text[i + 1] === "'") i++; else quote = false;
      }
      continue;
    }
    if (c === "'") quote = true;
    else if (c === '(' || c === '[' || c === '{') depth++;
    else if (c === ')' || c === ']' || c === '}') {
      depth--;
      if (depth < 0) { error ??= 'Unbalanced brackets'; depth = 0; }
    } else if (c === sep && depth === 0) {
      parts.push({ text: text.slice(from, i), start: from });
      from = i + 1;
    }
  }
  parts.push({ text: text.slice(from), start: from });
  if (quote) error = 'Unterminated quote';
  else if (depth !== 0) error ??= 'Unbalanced brackets';
  return { parts, error };
}

const STAGE = /^([A-Za-z_][\w.]*)\s*(?:\(([\s\S]*)\))?$/;
const NAMED_ARG = /^([A-Za-z_@$][\w.@$]*)\s*=(?!=)([\s\S]+)$/;

/**
 * Parses a pipe string into stages: [{ name, raw, start, positional: [text], named: Map(key → text), error }].
 * `error` on the result is a lexical error of the whole string; a stage error is a malformed stage.
 */
export function parsePipe(text) {
  const { parts, error } = splitTop(text, '|');
  const stages = parts.map(part => {
    const raw = part.text.trim();
    const stage = { name: '', raw, start: part.start, positional: [], named: new Map(), error: null };
    if (!raw) { stage.error = 'Empty pipe stage'; return stage; }
    const match = STAGE.exec(raw);
    if (!match) { stage.error = 'Expected name or name(args)'; return stage; }
    stage.name = match[1];
    if (match[2] === undefined || !match[2].trim()) return stage;
    const args = splitTop(match[2], ',');
    if (args.error) { stage.error = args.error; return stage; }
    for (const arg of args.parts) {
      const value = arg.text.trim();
      if (!value) { stage.error = 'Empty argument'; continue; }
      const named = NAMED_ARG.exec(value);
      if (named) stage.named.set(named[1], named[2].trim()); else stage.positional.push(value);
    }
    return stage;
  });
  return { stages, error };
}

/** `'text'` → text, with the DSL's doubled-quote escape; anything else is returned unchanged. */
export function unquote(text) {
  return /^'(?:[^']|'')*'$/.test(text) ? text.slice(1, -1).replaceAll("''", "'") : text;
}

/** The `${expr}` templates of a string: [{ expr, start }]; `error` when one is unterminated. `$${` is an escape. */
export function templates(text) {
  const found = [];
  let error = null;
  for (let i = text.indexOf('${'); i >= 0; i = text.indexOf('${', i)) {
    if (text[i - 1] === '$') { i += 2; continue; }
    let depth = 1, j = i + 2, quote = false;
    for (; j < text.length && depth > 0; j++) {
      const c = text[j];
      if (quote) { if (c === "'") { if (text[j + 1] === "'") j++; else quote = false; } }
      else if (c === "'") quote = true;
      else if (c === '{') depth++;
      else if (c === '}') depth--;
    }
    if (depth > 0) { error = "Unterminated '${'"; break; }
    found.push({ expr: text.slice(i + 2, j - 1), start: i + 2 });
    i = j;
  }
  return { found, error };
}

/** Names called as functions in an expression (identifier directly followed by '('), outside quoted literals. */
export function scanCalls(expr) {
  const calls = [];
  const pattern = /'(?:[^']|'')*'|([A-Za-z_][\w.@$/]*)\s*\(/g;
  for (let m = pattern.exec(expr); m; m = pattern.exec(expr)) {
    if (!m[1]) continue;
    const name = m[1].split(/[./]/).pop();
    const qualified = name !== m[1];
    if (OPERATORS.has(name.toLowerCase()) || (qualified && LAMBDAS.has(name.toLowerCase()))) continue;
    // `a.b(` is a member call on a path; only bare identifiers are registry functions.
    if (!qualified) calls.push({ name, index: m.index });
  }
  return calls;
}

/** Lexical balance of an expression: engine wording or null. */
export function balance(expr) {
  return splitTop(expr, '\u0000').error;
}

const TOKEN = /(\s+)|('(?:[^'\n]|'')*')|(\$\{|[{}()[\],|=:])|(\d+(?:\.\d+)?\b)|([A-Za-z_@$][\w.@$/-]*)|(#.*)|([^\s])/y;

/**
 * Tokens for highlighting step text or a YAML snippet holding steps: [{ kind, text }] with kind one of
 * ws, str, punct, num, step, fn, unknown, key, op, const, ident, comment.
 */
export function tokenize(text) {
  const out = [];
  let stageStart = true, lineStart = true, prevSpace = true;
  TOKEN.lastIndex = 0;
  for (let m = TOKEN.exec(text); m; m = TOKEN.exec(text)) {
    const [whole, ws, str, punct, num, ident, comment] = m;
    let kind = 'ident';
    if (ws) {
      kind = 'ws';
      if (whole.includes('\n')) { lineStart = true; stageStart = true; }
    } else if (str) kind = 'str';
    else if (punct) {
      kind = 'punct';
    } else if (num) kind = 'num';
    else if (comment) {
      kind = prevSpace ? 'comment' : 'ident';
      if (!prevSpace) { TOKEN.lastIndex = m.index + 1; out.push({ kind, text: '#' }); continue; }
    } else if (ident) {
      const rest = text.slice(TOKEN.lastIndex);
      const lower = ident.toLowerCase();
      if (/^\s*\(/.test(rest)) {
        const bare = ident.split(/[./]/).pop().toLowerCase();
        if (stageStart && isStep(ident)) kind = 'step';
        else if (isFunction(ident) || LAMBDAS.has(bare) || OPERATORS.has(lower)) kind = 'fn';
        else kind = ident === bare && !isStep(ident) ? 'unknown' : 'fn';
      } else if (/^:(\s|$)/.test(rest) && lineStart) kind = isStep(ident) || MODIFIERS.has(ident) ? 'step' : 'key';
      else if (/^\s*=(?!=)/.test(rest)) kind = 'key';
      else if (OPERATORS.has(lower)) kind = 'op';
      else if (lower === 'true' || lower === 'false' || lower === 'null') kind = 'const';
      else if (stageStart && isStep(ident)) kind = 'step';
    }
    if (!ws) {
      // A stage starts after '|', at a line start, after a list dash and after the quote that opens a step string.
      stageStart = whole === '|' || ((lineStart || stageStart) && (whole === '-' || whole === '"'));
      if (!(whole === '-' || whole === '"')) lineStart = false;
    }
    prevSpace = Boolean(ws) || whole === '"';
    out.push({ kind, text: whole });
  }
  return out;
}

/** Completion candidates for the identifier that ends at `caret`: { from, items: [{ label, kind }] }. */
export function complete(text, caret, programs = []) {
  const before = text.slice(0, caret);
  const word = /[A-Za-z_][\w]*$/.exec(before)?.[0] ?? '';
  if (!word) return { from: caret, items: [] };
  const head = before.slice(0, before.length - word.length);
  const lower = word.toLowerCase();
  const pool = /\brun\s*\(\s*$|\brun:\s*$/.test(head)
    ? programs.map(p => ({ label: p, kind: 'program' }))
    : [...[...vocab.steps.values()].map(s => ({ label: s, kind: 'step' })), ...[...vocab.functions].map(f => ({ label: f, kind: 'fn' }))];
  const rank = item => (item.label.toLowerCase().startsWith(lower) ? 0 : 1);
  const items = pool.filter(item => item.label.toLowerCase().includes(lower) && item.label.toLowerCase() !== lower)
    .sort((a, b) => rank(a) - rank(b) || a.label.localeCompare(b.label)).slice(0, 10);
  return { from: caret - word.length, items };
}
