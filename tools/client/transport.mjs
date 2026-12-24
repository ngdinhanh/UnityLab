// transport.mjs — pooled HTTP keepAlive & persistent binary TCP (ULB1) transport for UnityLab bridge & HotPatch daemon.
import http from 'node:http';
import net from 'node:net';
import { debugSwallow } from '../debug-log.mjs';

export function isNetDisconnect(err) {
  const code = err?.cause?.code || err?.code;
  const msg = String(err?.cause?.message ?? err?.message ?? '');
  return !!err?.reloading
    || code === 'ECONNREFUSED' || code === 'ECONNRESET' || code === 'EPIPE' || code === 'ECONNABORTED'
    || /ECONNREFUSED|ECONNRESET|socket hang up|premature close/i.test(msg);
}

const keepAlive = new http.Agent({ keepAlive: true, maxSockets: 16 });

function isSafeHttpRetry(opts) {
  const method = String(opts?.method || 'GET').toUpperCase();
  if (opts?.idempotent === true || method === 'GET' || method === 'HEAD') return true;
  return Boolean(opts?.reqId || opts?.headers?.['X-UnityLab-Request']);
}

export function httpJson(port, pathPart, opts = {}) {
  return httpJsonOnce(port, pathPart, opts).catch((e) => {
    if (e?.reusedSocket && isNetDisconnect(e) && isSafeHttpRetry(opts)) {
      return httpJsonOnce(port, pathPart, opts);
    }
    throw e;
  });
}

const binPools = new Map(); // binPort -> { idle: net.Socket[] }
export const binRpcFallback = new Set(); // "port:binPort" -> bridge without rpc1 (op=4/5)
const ULB1_MAGIC = Buffer.from('ULB1', 'ascii');

export function dropBinPool(port) {
  const pool = binPools.get(port);
  if (!pool) return;
  binPools.delete(port);
  for (const s of pool.idle) {
    try { s.destroy(); } catch (e) { debugSwallow('transport.dropBinPool', e); }
  }
}

function acquireBinSocket(port) {
  const pool = binPools.get(port);
  while (pool && pool.idle.length > 0) {
    const s = pool.idle.pop();
    if (pool.idle.length === 0) binPools.delete(port);
    if (s && !s.destroyed && s.writable && s.readable && s.readableLength === 0) {
      s.ref?.();
      return { sock: s, reused: true };
    }
    try { s?.destroy(); } catch (e) { debugSwallow('transport.acquireBinSocket', e); }
  }
  const s = net.createConnection({ host: '127.0.0.1', port });
  s.setNoDelay(true);
  return { sock: s, reused: false };
}

function releaseBinSocket(port, sock) {
  if (!sock || sock.destroyed || !sock.writable || !sock.readable || sock.readableLength > 0) {
    try { sock?.destroy(); } catch (e) { debugSwallow('transport.releaseBinSocket.destroy', e); }
    return;
  }
  let pool = binPools.get(port);
  if (!pool) { pool = { idle: [] }; binPools.set(port, pool); }
  if (pool.idle.length >= 4) {
    try { sock.destroy(); } catch (e) { debugSwallow('transport.releaseBinSocket.cap', e); }
    return;
  }
  const onIdleEnd = () => {
    const idx = pool.idle.indexOf(sock);
    if (idx >= 0) pool.idle.splice(idx, 1);
    if (pool.idle.length === 0 && binPools.get(port) === pool) binPools.delete(port);
    try { sock.destroy(); } catch (e) { debugSwallow('transport.onIdleEnd', e); }
  };
  sock.once('end', onIdleEnd);
  sock.once('close', onIdleEnd);
  sock.once('error', onIdleEnd);
  sock.once('data', onIdleEnd);
  sock._ulbIdleCleanup = () => {
    sock.removeListener('end', onIdleEnd);
    sock.removeListener('close', onIdleEnd);
    sock.removeListener('error', onIdleEnd);
    sock.removeListener('data', onIdleEnd);
  };
  sock.unref?.();
  pool.idle.push(sock);
}

export function binRpcOnce(port, tokenBuf, op, metaBuf, b1Buf, { timeoutMs = 5000, signal } = {}) {
  if (signal?.aborted) return Promise.reject(signal.reason || new Error('aborted'));
  const tokLen = tokenBuf ? tokenBuf.length : 0;
  const metaLen = metaBuf ? metaBuf.length : 0;
  const b1Len = b1Buf ? b1Buf.length : 0;
  const total = 5 + 4 + tokLen + 4 + metaLen + 4 + b1Len + 4;
  const frame = Buffer.allocUnsafe(total);
  let pos = 0;
  ULB1_MAGIC.copy(frame, pos); pos += 4;
  frame[pos++] = op;
  frame.writeInt32LE(tokLen, pos); pos += 4;
  if (tokLen > 0) { tokenBuf.copy(frame, pos); pos += tokLen; }
  frame.writeInt32LE(metaLen, pos); pos += 4;
  if (metaLen > 0) { metaBuf.copy(frame, pos); pos += metaLen; }
  frame.writeInt32LE(b1Len, pos); pos += 4;
  if (b1Len > 0) { b1Buf.copy(frame, pos); pos += b1Len; }
  frame.writeInt32LE(0, pos);

  return new Promise((resolve, reject) => {
    const { sock, reused } = acquireBinSocket(port);
    if (sock._ulbIdleCleanup) { sock._ulbIdleCleanup(); sock._ulbIdleCleanup = null; }
    let settled = false;
    let chunks = [];
    let totalBytes = 0;
    let headerParsed = false;
    let statusCode = 0;
    let bodyLen = 0;
    let timer = null;

    const cleanupListeners = () => {
      if (timer) { clearTimeout(timer); timer = null; }
      sock.removeListener('data', onData);
      sock.removeListener('error', onError);
      sock.removeListener('close', onClose);
      sock.removeListener('end', onEnd);
      if (signal) signal.removeEventListener('abort', onAbort);
    };

    const fail = (err, destroy = true) => {
      if (settled) return;
      settled = true;
      cleanupListeners();
      if (destroy) { try { sock.destroy(); } catch (e) { debugSwallow('transport.binRpcOnce.failDestroy', e); } }
      reject(err);
    };

    const onAbort = () => {
      fail(signal.reason || new Error('aborted'), true);
    };

    const onError = (e) => {
      fail(e?.name === 'TimeoutError' || e?.stalled || e?.busy ? e : Object.assign(new Error('fetch failed: ' + e.message), { cause: e, reusedSocket: reused }), true);
    };

    const onEnd = () => {
      const ce = Object.assign(new Error('premature close'), { code: 'ECONNRESET' });
      fail(Object.assign(new Error('fetch failed: premature close'), { cause: ce, reusedSocket: reused }), true);
    };

    const onClose = () => {
      const ce = Object.assign(new Error('premature close'), { code: 'ECONNRESET' });
      fail(Object.assign(new Error('fetch failed: premature close'), { cause: ce, reusedSocket: reused }), true);
    };

    const onData = (chunk) => {
      chunks.push(chunk);
      totalBytes += chunk.length;
      if (!headerParsed) {
        if (totalBytes < 10) return;
        const buf = chunks.length === 1 ? chunks[0] : Buffer.concat(chunks, totalBytes);
        chunks = [buf];
        if (buf[0] !== 0x55 || buf[1] !== 0x4c || buf[2] !== 0x42 || buf[3] !== 0x31) {
          const cause = reused ? Object.assign(new Error('invalid ULB1 header'), { code: 'ECONNRESET' }) : new Error('invalid ULB1 header');
          fail(Object.assign(new Error('ULB1 protocol error: invalid header'), { cause, reusedSocket: reused }), true);
          return;
        }
        statusCode = buf.readUInt16LE(4);
        bodyLen = buf.readInt32LE(6);
        if (bodyLen < 0 || bodyLen > 32 * 1024 * 1024) {
          const cause = reused ? Object.assign(new Error('invalid ULB1 length'), { code: 'ECONNRESET' }) : new Error('invalid ULB1 length');
          fail(Object.assign(new Error('ULB1 protocol error: invalid frame length'), { cause, reusedSocket: reused }), true);
          return;
        }
        headerParsed = true;
      }
      if (totalBytes < 10 + bodyLen) return;
      settled = true;
      cleanupListeners();
      const full = chunks.length === 1 ? chunks[0] : Buffer.concat(chunks, totalBytes);
      let data = {};
      if (bodyLen > 0) {
        try { data = JSON.parse(full.subarray(10, 10 + bodyLen).toString('utf8')); } catch (e) { debugSwallow('transport.binRpcOnce.json', e); }
      }
      if (statusCode === 503 || statusCode === 401 || totalBytes !== 10 + bodyLen) {
        try { sock.destroy(); } catch (e) { debugSwallow('transport.binRpcOnce.closeNonReuse', e); }
      } else {
        releaseBinSocket(port, sock);
      }
      resolve({ status: statusCode, data });
    };

    if (signal) signal.addEventListener('abort', onAbort, { once: true });
    if (timeoutMs > 0) {
      timer = setTimeout(() => {
        const e = new Error('The operation was aborted due to timeout');
        e.name = 'TimeoutError';
        fail(e, true);
      }, timeoutMs);
      timer.unref?.();
    }
    sock.on('data', onData);
    sock.on('error', onError);
    sock.on('end', onEnd);
    sock.on('close', onClose);
    sock.write(frame);
  });
}

function isSafeBinRetry(op, opts) {
  if (opts?.idempotent === true || op === 3 || op === 5) return true;
  return Boolean(opts?.reqId);
}

export function binRpc(port, tokenBuf, op, metaBuf, b1Buf, opts = {}) {
  return binRpcOnce(port, tokenBuf, op, metaBuf, b1Buf, opts).catch((e) => {
    if (e?.reusedSocket && isNetDisconnect(e) && isSafeBinRetry(op, opts)) {
      return binRpcOnce(port, tokenBuf, op, metaBuf, b1Buf, opts);
    }
    throw e;
  });
}

export function httpJsonOnce(port, pathPart, { method = 'GET', headers = {}, body, timeoutMs = 5000, signal } = {}) {
  if (signal?.aborted) return Promise.reject(signal.reason || new Error('aborted'));
  return new Promise((resolve, reject) => {
    const payload = body === undefined ? undefined : Buffer.from(body, 'utf8');
    const req = http.request({ host: '127.0.0.1', port, path: '/' + pathPart, method, agent: keepAlive,
      headers: { ...headers, ...(payload ? { 'Content-Length': payload.length } : {}) } }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => {
        if (!res.complete) {
          const ce = Object.assign(new Error('premature close'), { code: 'ECONNRESET' });
          reject(Object.assign(new Error('fetch failed: premature close'), { cause: ce, reusedSocket: !!req.reusedSocket }));
          return;
        }
        let data = {};
        try { data = JSON.parse(Buffer.concat(chunks).toString('utf8')); } catch (e) { debugSwallow('transport.httpJsonOnce.json', e); }
        resolve({ status: res.statusCode, data });
      });
      res.on('error', (e) => reject(e?.name === 'TimeoutError' || e?.stalled || e?.busy ? e : Object.assign(new Error('fetch failed: ' + e.message), { cause: e, reusedSocket: !!req.reusedSocket })));
    });
    if (signal) {
      const onAbort = () => req.destroy(signal.reason || new Error('aborted'));
      signal.addEventListener('abort', onAbort, { once: true });
      req.on('close', () => signal.removeEventListener('abort', onAbort));
    }
    req.setTimeout(timeoutMs, () => { const e = new Error('The operation was aborted due to timeout'); e.name = 'TimeoutError'; req.destroy(e); });
    req.on('error', (e) => reject(e?.name === 'TimeoutError' || e?.stalled || e?.busy ? e : Object.assign(new Error('fetch failed: ' + e.message), { cause: e, reusedSocket: !!req.reusedSocket })));
    if (payload) req.write(payload);
    req.end();
  });
}
