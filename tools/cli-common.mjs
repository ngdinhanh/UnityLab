// cli-common.mjs — lightweight shared CLI helpers (boolean flags, arg parser, server key/pipe/token, env forwarding).
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { unitylabHome } from './state-file.mjs';
import { SCOPED_ENV_RE } from './reqctx.mjs';
import { debugSwallow } from './debug-log.mjs';

export const BOOL_FLAGS = new Set([
  'help', 'raw', 'dev', 'force', 'wait', 'fresh', 'continue', 'reset', 'reuse', 'changes', 'prune', 'open', 'init', 'keep',
  'render', 'update', 'stack', 'clear', 'all', 'uses', 'pause', 'resume', 'play', 'import', 'release', 'worker', 'legacy-bridge',
  'keep-playing', 'no-keep', 'stop-on-fail', 'no-auto-shot', 'no-overlay', 'keep-up', 'no-hot', 'force-hot', 'restart-play', 'no-restart-play', 'no-reenable', 'no-keep-running', 'on-save',
  'no-args', 'no-diff', 'no-sync', 'no-up', 'no-spare', 'no-open-spare', 'keep-open-spare', 'code-only', 'onto-head', 'rebuild-template',
  'no-serve', 'no-wait', 'full-packages', 'quiet', 'auto-open', 'stale', 'daemon', 'status', 'stop',
  'strict', 'no-analyze', 'protected', 'pack-test', 'full', 'no-agent-docs', 'no-pack', 'refresh-only', 'annotate', 'only-interactive', 'physics', 'live', 'burst-fallback', 'contact-sheet', 'overrides',
  'is2D', 'crash', 'includeBuiltin', 'shots', 'brokenOnly', 'triggers', 'enable',
  'check', 'download', 'apply', 'force-git', 'no-refresh', 'allow-play', 'dry-run', 'init-key', 'rebuild', 'no-license', 'with-license',
  'if-headless', 'non-interactive', 'no-prompt', 'slim', 'no-tools',
]);

export const SERVE_CMDS = new Set([
  'eval', 'compile', 'play', 'stop', 'shot', 'status', 'call', 'logs', 'tree', 'get', 'set', 'edit', 'check', 'reload',
  'input', 'time', 'ui', 'hit', 'probe', 'settings', 'spy', 'editor', 'code', 'spatial', 'verify', 'recorder',
  'profile', 'trace', 'scenario', 'refs', 'overview', 'dialog',
  'usage', 'hotstats', 'warm', 'wait', 'queue', 'who', 'release', 'list', 'help',
]);

export const DIRECT_ONLY_CMDS = new Set([
  'new', 'install', 'sync', 'uninstall', 'agents', 'up', 'down', 'worker', 'lab', 'import', 'errors',
  'selftest', 'difftest', 'bench', 'playcheck', 'survey', 'hrcompare', 'replay', 'stress',
  'publish', 'rollback', 'meta', 'pack', 'serve', 'test', 'watch', 'update', 'register', 'gh-release',
]);

export const IDEMPOTENT_CMDS = new Set([
  'status', 'logs', 'tree', 'get', 'check', 'ui', 'hit', 'probe', 'spy', 'code', 'spatial', 'recorder',
  'refs', 'overview', 'usage', 'hotstats', 'queue', 'who', 'list', 'help',
]);

export function parseArgs(argv) {
  const args = { _: [] };
  let cmdName = '';
  for (let i = 0; i < argv.length; i++) {
    const t = argv[i];
    if (t === '-h') continue;
    if (t.startsWith('--')) {
      if (t.includes('=')) continue;
      const k = t.slice(2);
      const next = argv[i + 1];
      if (BOOL_FLAGS.has(k)) {
        if (next === 'true' || next === 'false') i++;
      } else if (next !== undefined && !next.startsWith('--') && next !== '-h') {
        i++;
      }
      continue;
    }
    cmdName = t;
    break;
  }
  const isBoolFlag = (key) => BOOL_FLAGS.has(key) && !(cmdName === 'settings' && key === 'render');
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '-h') {
      args.help = true;
    } else if (a.startsWith('--')) {
      const eq = a.indexOf('=');
      if (eq !== -1) {
        const key = a.slice(2, eq);
        const val = a.slice(eq + 1);
        args[key] = isBoolFlag(key) && (val === 'true' || val === 'false') ? val === 'true' : val;
      } else {
        const key = a.slice(2);
        const next = argv[i + 1];
        if (isBoolFlag(key)) {
          if (next === 'true' || next === 'false') { args[key] = next === 'true'; i++; }
          else args[key] = true;
        } else if (next === undefined || next.startsWith('--') || next === '-h') {
          args[key] = true;
        } else {
          args[key] = next;
          i++;
        }
      }
    } else args._.push(a);
  }
  return args;
}

export const isFrameWatchArgs = (args) =>
  !args.pid && !args['on-save'] &&
  (args._.length > 1 || args.exprs !== undefined || args.expr !== undefined || args.until !== undefined || args.frames !== undefined || args.seconds !== undefined);

export function canUseServe(args) {
  if (args['no-serve'] || process.env.UNITYLAB_NO_SERVE === '1') return false;
  const cmd = args._[0];
  if (!cmd) return true;
  if (args.help && cmd !== 'serve') return true;
  if (cmd === 'status' && args.scan) return false;
  if (SERVE_CMDS.has(cmd)) return true;
  if (cmd === 'test' && !args.init) return true;
  if (cmd === 'watch' && isFrameWatchArgs(args)) return true;
  if (DIRECT_ONLY_CMDS.has(cmd)) return false;
  return true;
}

function realKey(p) {
  const abs = path.resolve(String(p).replace(/^\\\\\?\\/, ''));
  let r = abs;
  try {
    r = fs.realpathSync.native(abs);
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('cli-common.realKey', e);
  }
  return r.replace(/^\\\\\?\\/, '').replace(/[\\/]+$/, '').toLowerCase();
}

export function serverKey(root, project) {
  const r = realKey(root);
  const p = project ? realKey(project) : '__global__';
  const home = path.resolve(unitylabHome()).toLowerCase();
  return crypto.createHash('sha1').update(`${r}|${p}|${home}`).digest('hex').slice(0, 12);
}

export function pipeNameFor(root, project) {
  const id = serverKey(root, project);
  return process.platform === 'win32' ? `\\\\.\\pipe\\unitylab-cli-${id}` : path.join(os.tmpdir(), `unitylab-cli-${id}.sock`);
}

export function serverTokenFile(home, id) {
  return path.join(home || unitylabHome(), 'cli-servers', `${id}.tok`);
}

// Supports both readServerToken(home, id) and readServerToken(root, project)
export function readServerToken(homeOrRoot, idOrProject) {
  let file;
  if (typeof idOrProject === 'string' && /^[0-9a-f]{12}$/i.test(idOrProject) && !fs.existsSync(path.join(idOrProject, 'Assets'))) {
    file = serverTokenFile(homeOrRoot, idOrProject);
  } else {
    file = serverTokenFile(unitylabHome(), serverKey(homeOrRoot, idOrProject));
  }
  try {
    const tok = fs.readFileSync(file, 'utf8').trim();
    return tok || null;
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('cli-common.readServerToken', e);
    return null;
  }
}

export function forwardedEnv(env = process.env) {
  const out = {};
  for (const [k, v] of Object.entries(env)) if (v !== undefined && SCOPED_ENV_RE.test(k)) out[k] = v;
  return out;
}
