// The server API (see .tools/pack_studio.py). Same origin only; mutating calls carry the X-Pack-Studio header.

async function call(method, url, body) {
  const response = await fetch(url, {
    method,
    headers: body === undefined ? {} : { 'Content-Type': 'application/json', 'X-Pack-Studio': '1' },
    body: body === undefined ? undefined : JSON.stringify(body),
    cache: 'no-store',
  });
  const data = await response.json().catch(() => ({ error: 'bad-response', message: `HTTP ${response.status}` }));
  if (!response.ok) throw Object.assign(new Error(data.message ?? data.error ?? `HTTP ${response.status}`), { status: response.status, data });
  return data;
}

const fileUrl = path => '/api/file?path=' + encodeURIComponent(path);

export const api = {
  info: () => call('GET', '/api/info'),
  files: () => call('GET', '/api/files'),
  file: path => call('GET', fileUrl(path)),
  engine: () => call('GET', '/api/engine'),
  /** files: [{ path, text }] → { ok, validation, output, counts } */
  validate: files => call('POST', '/api/validate', { files }),
  /** files: [{ path, sha256, text }] → { ok, files: [{ path, sha256, size, mtime, backup }], validation } */
  save: files => (files.length === 1
    ? call('PUT', fileUrl(files[0].path), { sha256: files[0].sha256, text: files[0].text })
    : call('POST', '/api/save', { files })),
};
