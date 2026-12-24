// asset-flow.mjs — live asset reload (assetsync) and HMR-style auto-apply file watcher.
import fs from 'node:fs';
import path from 'node:path';
import { debugSwallow } from '../debug-log.mjs';
import { callerEnv } from '../reqctx.mjs';
import { canWatchRefProject } from '../refcheck.mjs';
import {
  readJson, autoWatchers, autoRunning, autoStatus, registerBridgeHooks,
} from './session-context.mjs';
import { call } from './bridge-rpc.mjs';
import { daemonSpec, hotPost, rememberHotToken } from './project-lifecycle.mjs';
import { compile } from './compile-flow.mjs';

export async function reloadAssets(project, { spine = false, paths = [], force = false } = {}) {
  const t0 = Date.now();
  const r = await call(project, 'assetsync', { body: { paths, spine, ...(force ? { force: true } : {}) }, timeoutMs: 120000 });
  return { ...r, ms: Date.now() - t0 };
}

export function autoApply(project, { onResult } = {}) {
  if (autoWatchers.has(project) || callerEnv('UNITYLAB_AUTOAPPLY') === '0' || !canWatchRefProject(project)) return false;
  let queued = false;
  let running = null;
  const pendingTouched = new Set();
  let again = false;
  const state = { ws: [], stopped: false };
  let timer = null;
  const schedule = () => {
    if (state.stopped || queued) return;
    queued = true;
    timer = setTimeout(() => { queued = false; timer = null; if (!state.stopped) run(); }, 40);
    timer.unref?.();
  };
  const run = () => {
    if (state.stopped) return;
    if (running) { again = true; return; }
    const touched = [...pendingTouched]; pendingTouched.clear();
    running = compile(project, { auto: true, touched })
      .then((r) => onResult?.(r))
      .catch((e) => debugSwallow('asset-flow.autoApply.compile', e))
      .finally(() => {
        running = null;
        autoRunning.delete(project);
        if (again && !state.stopped) { again = false; schedule(); }
      });
    autoRunning.set(project, running);
  };
  const dropProjectWatchers = () => {
    state.stopped = true;
    for (const x of state.ws) { try { x.close(); } catch (e) { debugSwallow('asset-flow.autoApply.close', e); } }
    state.ws.length = 0;
    if (autoWatchers.get(project) === state) autoWatchers.delete(project);
  };
  for (const dir of ['Assets', 'Packages']) {
    const d = path.join(project, dir);
    if (!fs.existsSync(d)) continue;
    try {
      const w = fs.watch(d, { recursive: true }, (ev, f) => {
        if (state.stopped) return;
        if (ev === 'rename' && !fs.existsSync(d)) { dropProjectWatchers(); return; }
        if (!f) { schedule(); return; }
        if (/\.(cs|asmdef|asmref|rsp)$/i.test(String(f))) { pendingTouched.add(path.join(d, String(f))); schedule(); }
      });
      w.on('error', dropProjectWatchers);
      w.unref?.();
      state.ws.push(w);
    } catch (e) {
      debugSwallow('asset-flow.autoApply.watch', e);
    }
  }
  if (!state.ws.length) return false;
  autoWatchers.set(project, state);
  return true;
}

export function stopAutoApply(project) {
  if (!project) {
    for (const st of autoWatchers.values()) {
      st.stopped = true;
      for (const w of st.ws) { try { w.close(); } catch (e) { debugSwallow('asset-flow.stopAutoApply.closeAll', e); } }
    }
    autoWatchers.clear();
    autoRunning.clear();
    autoStatus.clear();
    return;
  }
  const st = autoWatchers.get(project);
  if (st) {
    st.stopped = true;
    for (const w of st.ws) { try { w.close(); } catch (e) { debugSwallow('asset-flow.stopAutoApply.close', e); } }
  }
  autoWatchers.delete(project);
  autoRunning.delete(project);
  autoStatus.delete(project);
  const port = rememberHotToken(readJson(daemonSpec(project).stateFile, null))?.port;
  if (port) hotPost(port, 'autoapply', { on: false }, 3000).catch((e) => debugSwallow('asset-flow.stopAutoApply.post', e));
}

registerBridgeHooks({
  stopAutoApply,
});
