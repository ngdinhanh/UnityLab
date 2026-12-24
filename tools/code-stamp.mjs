// code-stamp.mjs — hashes runtime Node tool files (tools/*.mjs, tools/client/*.mjs, tools/cli/*.mjs) + HotPatch.dll
// so cliserve & unitylab.exe invalidate cleanly whenever any runtime CLI/client/HotPatch code changes.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { debugSwallow } from './debug-log.mjs';

const TOOLS = path.dirname(fileURLToPath(import.meta.url));
const SKIP_DEV_SCRIPTS = /^(?:pack.*\.mjs|release.*\.mjs|selftest\.mjs)$/i;

function hashDir(h, dir, prefix, skipRe = null) {
  let names;
  try {
    names = fs.readdirSync(dir).sort();
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('code-stamp.readdir', e);
    return;
  }
  for (const n of names) {
    if (!/\.(mjs|cjs|js|jsc)$/i.test(n)) continue;
    if (skipRe && skipRe.test(n)) continue;
    try {
      const st = fs.statSync(path.join(dir, n));
      h.update(`${prefix}${n}:${st.size}:${Math.floor(st.mtimeMs)}\n`);
    } catch (e) {
      debugSwallow('code-stamp.stat', e);
      h.update(`${prefix}${n}:?\n`);
    }
  }
}

export function codeStamp() {
  const h = crypto.createHash('sha1');
  try {
    hashDir(h, TOOLS, '', SKIP_DEV_SCRIPTS);
    const clientDir = path.join(TOOLS, 'client');
    if (fs.existsSync(clientDir)) hashDir(h, clientDir, 'client/');
    const cliDir = path.join(TOOLS, 'cli');
    if (fs.existsSync(cliDir)) hashDir(h, cliDir, 'cli/');
    const hotDll = path.join(TOOLS, 'hotpatch', 'bin', 'HotPatch.dll');
    if (fs.existsSync(hotDll)) {
      try {
        const st = fs.statSync(hotDll);
        h.update(`hotpatch/bin/HotPatch.dll:${st.size}:${Math.floor(st.mtimeMs)}\n`);
      } catch (e) {
        debugSwallow('code-stamp.hotDll', e);
        h.update('hotpatch/bin/HotPatch.dll:?\n');
      }
    }
  } catch (e) {
    debugSwallow('code-stamp', e);
    return null;
  }
  return h.digest('hex').slice(0, 16);
}
