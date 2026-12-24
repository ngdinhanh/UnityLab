// debug-log.mjs — zero-dependency debug logging leaf for swallowed errors.
// Only writes to process.stderr when UNITYLAB_DEBUG === '1'; never writes to stdout and never throws.

export function debugSwallow(tag, err) {
  try {
    if (process.env.UNITYLAB_DEBUG !== '1') return;
    const label = tag ? String(tag) : 'swallow';
    let detail = '';
    if (err instanceof Error) {
      const code = err.code ? ` [${err.code}]` : '';
      detail = `${err.name || 'Error'}${code}: ${err.message || ''}`;
    } else if (err !== undefined && err !== null) {
      detail = String(err);
    }
    process.stderr.write(`[unitylab:debug] ${label}${detail ? ': ' + detail : ''}\n`);
  } catch {
    // never throw from debug logging
  }
}
