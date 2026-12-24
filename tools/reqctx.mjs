// reqctx.mjs — ngữ cảnh theo từng yêu cầu CLI (AsyncLocalStorage) để chạy nhiều lệnh song song an toàn trong `unitylab serve`.
import { AsyncLocalStorage } from 'node:async_hooks';
import path from 'node:path';
import util from 'node:util';
import { debugSwallow } from './debug-log.mjs';

export const reqStore = new AsyncLocalStorage();

export const reqCtx = () => reqStore.getStore() || null;
export const callerCwd = () => reqStore.getStore()?.cwd || process.cwd();
// Biến của UnityLab / Unity: trong yêu cầu từ xa (CLI server, ctx.remote) CHỈ môi trường của người gọi được tính. Server mang môi trường của
// tiến trình đã mở nó (UNITYLAB_SESSION, UNITYLAB_NO_WAIT...): đọc từ đó là lấy nhầm của phiên khác.
export const SCOPED_ENV_RE = /^(UNITYLAB_|UNITY_)/i;
const hasOwn = (o, k) => Object.prototype.hasOwnProperty.call(o, k);
// callerEnv('X') -> giá trị; callerEnv() -> cả môi trường người gọi (đối tượng mới, chỉ đọc)
export const callerEnv = (k) => {
  const s = reqStore.getStore();
  if (k === undefined) {
    if (!s?.env || s.env === process.env) return process.env;
    const out = {};
    for (const [key, v] of Object.entries(process.env)) if (!(s.remote && SCOPED_ENV_RE.test(key))) out[key] = v;
    return Object.assign(out, s.env);
  }
  if (s?.env && hasOwn(s.env, k)) return s.env[k];
  if (s?.remote && SCOPED_ENV_RE.test(String(k))) {
    // Windows: tên biến không phân biệt hoa thường
    if (process.platform === 'win32' && s.env) {
      const hit = Object.keys(s.env).find((x) => x.toUpperCase() === String(k).toUpperCase());
      if (hit) return s.env[hit];
    }
    return undefined;
  }
  return process.env[k];
};
export const callerPid = () => reqStore.getStore()?.pid || process.pid;
export const callerPpid = () => reqStore.getStore()?.ppid || process.ppid;
export const callerSession = () => reqStore.getStore()?.session || callerEnv('UNITYLAB_SESSION') || null;
export const isClientDisconnected = () => !!reqStore.getStore()?.disconnected;

export function onClientDisconnect(fn) {
  const s = reqStore.getStore();
  if (!s?.onDisconnect) return () => {};
  if (s.disconnected) {
    try { fn(); } catch (e) { debugSwallow('reqctx.disconnect', e); }
    return () => {};
  }
  s.onDisconnect.add(fn);
  return () => s.onDisconnect.delete(fn);
}

export function emitProgress(progress, total, message) {
  const s = reqStore.getStore();
  if (typeof s?.onProgress === 'function') {
    try { s.onProgress({ progress, total, message: message ? String(message) : undefined }); } catch (e) { debugSwallow('reqctx.progress', e); }
  }
}

export function setExitCode(code) {
  const s = reqStore.getStore();
  if (s) s.exitCode = code;
  else process.exitCode = code;
}

export function getExitCode() {
  const s = reqStore.getStore();
  return s ? (s.exitCode || 0) : (process.exitCode || 0);
}

export function writeOut(text) {
  const s = reqStore.getStore();
  const str = String(text);
  if (s?.writeStdout) s.writeStdout(str);
  else if (stdoutReserved) process.stderr.write(str);
  else process.stdout.write(str);
}

export function writeErr(text) {
  const s = reqStore.getStore();
  const str = String(text);
  if (s?.writeStderr) s.writeStderr(str);
  else process.stderr.write(str);
}

export function rememberResolved(p) {
  const s = reqStore.getStore();
  if (s) s.resolvedProject = p;
  return p;
}

export function getResolved(fallback) {
  const s = reqStore.getStore();
  return s ? s.resolvedProject : fallback;
}

export function resolveFromCwd(p) {
  return path.resolve(callerCwd(), String(p).replace(/^\\\\\?\\/, '')).replace(/[\\/]+$/, '');
}

let routerInstalled = false;
const origConsoleLog = console.log.bind(console);
export const rawConsoleError = console.error.bind(console);
// MCP (stdio): stdout chỉ dành cho JSON-RPC. reserveStdout() đưa mọi console.log / info / debug ngoài yêu cầu sang stderr.
let stdoutReserved = false;
export const isStdoutReserved = () => stdoutReserved;
export const rawConsoleLog = (...xs) => (stdoutReserved ? rawConsoleError(...xs) : origConsoleLog(...xs));
export function reserveStdout() {
  if (stdoutReserved) return;
  stdoutReserved = true;
  const toErr = (...xs) => { try { process.stderr.write(util.format(...xs) + '\n'); } catch (e) { debugSwallow('reqctx.toErr', e); } };
  if (!routerInstalled) console.log = toErr;
  console.info = toErr;
  console.debug = toErr;
}

// Chặn console.log / console.error một lần duy nhất: trong reqStore thì vừa gom dòng lỗi cho usage.jsonl vừa đẩy về socket của đúng yêu cầu
export function installConsoleRouter() {
  if (routerInstalled) return;
  routerInstalled = true;
  const tapCapture = (store, text) => {
    if (!store?.capturedOut) return;
    for (const l of String(text).split(/\r?\n/)) {
      if (!l) continue;
      if (/^\s*✘\s/.test(l)) store.capturedOut.unshift(l.trim());
      else if (store.capturedOut.length < 12) store.capturedOut.push(l);
    }
  };
  console.log = (...xs) => {
    const s = reqStore.getStore();
    if (!s) return rawConsoleLog(...xs);
    const line = util.format(...xs);
    tapCapture(s, line);
    if (s.writeStdout) s.writeStdout(line + '\n');
    else rawConsoleLog(...xs);
  };
  console.error = (...xs) => {
    const s = reqStore.getStore();
    if (!s) return rawConsoleError(...xs);
    const line = util.format(...xs);
    tapCapture(s, line);
    if (s.writeStderr) s.writeStderr(line + '\n');
    else rawConsoleError(...xs);
  };
}
