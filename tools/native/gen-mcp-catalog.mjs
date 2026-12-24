// Generates tools/native/mcp_catalog.json directly from tools/mcp.mjs so the Native Rust
// MCP server (unitylab.exe mcp) shares 100% byte-identical tool schemas, compact/full profiles,
// annotations, outputSchemas, resources, templates, prompts, instructions, and offline help docs.
// Run: node tools/native/gen-mcp-catalog.mjs
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const MCP = path.join(ROOT, 'tools', 'mcp.mjs');
const OUT = path.join(ROOT, 'tools', 'native', 'mcp_catalog.json');

function runSession(profile, requests) {
  return new Promise((resolve, reject) => {
    const home = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-gen-mcp-'));
    const child = spawn(process.execPath, [MCP], {
      cwd: os.tmpdir(),
      env: { ...process.env, UNITYLAB_PREWARM: '0', UNITYLAB_AUTOUP: '0', UNITYLAB_HOME: home, UNITYLAB_MCP_PROFILE: profile },
      stdio: ['pipe', 'pipe', 'pipe'],
      windowsHide: true,
    });
    const responses = new Map();
    let buf = '';
    let stderr = '';
    child.stderr.on('data', (c) => { stderr += c.toString('utf8'); });
    const wantIds = new Set(requests.map((r) => r.id));
    const timer = setTimeout(() => {
      try { child.kill(); } catch {}
      fs.rmSync(home, { recursive: true, force: true });
      reject(new Error(`gen-mcp-catalog timeout (${profile}): ${stderr}`));
    }, 10000);
    child.stdout.on('data', (c) => {
      buf += c.toString('utf8');
      let nl;
      while ((nl = buf.indexOf('\n')) >= 0) {
        const line = buf.slice(0, nl).trim();
        buf = buf.slice(nl + 1);
        if (!line) continue;
        try {
          const msg = JSON.parse(line);
          if (msg.id !== undefined && wantIds.has(msg.id)) {
            responses.set(msg.id, msg);
            if (responses.size === wantIds.size) {
              clearTimeout(timer);
              try { child.stdin.end(); } catch {}
              child.once('exit', () => {
                fs.rmSync(home, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
                resolve(responses);
              });
            }
          }
        } catch {}
      }
    });
    for (const req of requests) {
      child.stdin.write(JSON.stringify(req) + '\n');
    }
  });
}

const initReq = { jsonrpc: '2.0', id: 1, method: 'initialize', params: { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'gen', version: '1' } } };

const fullRes = await runSession('full', [
  initReq,
  { jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} },
  { jsonrpc: '2.0', id: 3, method: 'resources/list', params: {} },
  { jsonrpc: '2.0', id: 4, method: 'resources/templates/list', params: {} },
  { jsonrpc: '2.0', id: 5, method: 'prompts/list', params: {} },
  { jsonrpc: '2.0', id: 6, method: 'resources/read', params: { uri: 'unity://help/scenario' } },
  { jsonrpc: '2.0', id: 7, method: 'resources/read', params: { uri: 'unity://help/edit' } },
  { jsonrpc: '2.0', id: 8, method: 'resources/read', params: { uri: 'unity://help/hot-reload' } },
]);

const compactRes = await runSession('compact', [
  initReq,
  { jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} },
  { jsonrpc: '2.0', id: 3, method: 'tools/call', params: { name: 'unity_tools', arguments: { action: 'enable', group: 'multi_session' } } },
  { jsonrpc: '2.0', id: 4, method: 'tools/list', params: {} },
]);

const toolGroups = {
  time_input: ['unity_time'],
  trace_watch: ['unity_watch', 'unity_trace', 'unity_spy', 'unity_check'],
  profiler_spatial: ['unity_profile', 'unity_spatial'],
  editor_ops: ['unity_up', 'unity_dialog', 'unity_settings', 'unity_editor', 'unity_reload', 'unity_cmd', 'unity_playcheck'],
  multi_session: ['unity_worker', 'unity_lab', 'unity_queue'],
};

const compactTools = compactRes.get(2).result.tools;
const compactCoreNames = new Set(compactTools.map((t) => t.name));
const compactToolsWithShared = compactRes.get(4).result.tools.filter((t) => compactCoreNames.has(t.name));

const catalog = {
  instructions: fullRes.get(1).result.instructions,
  fullTools: fullRes.get(2).result.tools,
  compactTools,
  compactToolsWithShared,
  toolGroups,
  resources: fullRes.get(3).result.resources,
  resourceTemplates: fullRes.get(4).result.resourceTemplates,
  prompts: fullRes.get(5).result.prompts,
  helpDocs: {
    'unity://help/scenario': fullRes.get(6).result.contents[0].text,
    'unity://help/edit': fullRes.get(7).result.contents[0].text,
    'unity://help/hot-reload': fullRes.get(8).result.contents[0].text,
  },
};

const json = JSON.stringify(catalog);
fs.writeFileSync(OUT, json, 'utf8');
console.log(`✔ Wrote ${OUT} (${(Buffer.byteLength(json, 'utf8') / 1024).toFixed(1)} KB, compact=${catalog.compactTools.length}, full=${catalog.fullTools.length})`);
