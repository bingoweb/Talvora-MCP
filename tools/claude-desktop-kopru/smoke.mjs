// Smoke test of a built bridge against the running Talvora service, over stdio like Claude Desktop:
// initialize, tools/list, one read-only tool call. Usage: node smoke.mjs <bundle-dir>. Exit 0 = ready.
import { spawn } from 'node:child_process';
import path from 'node:path';

const bundle = path.resolve(process.argv[2] ?? '.');
const child = spawn(process.execPath, [path.join(bundle, 'server', 'index.cjs')], { stdio: ['pipe', 'pipe', 'pipe'] });
let stdout = '';
let stderr = '';
const pending = new Map();
child.stderr.on('data', (chunk) => { stderr += chunk; });
child.stdout.on('data', (chunk) => {
  stdout += chunk;
  for (let end = stdout.indexOf('\n'); end >= 0; end = stdout.indexOf('\n')) {
    const line = stdout.slice(0, end).trim();
    stdout = stdout.slice(end + 1);
    if (!line) continue;
    let message;
    try { message = JSON.parse(line); } catch { stderr += `non-JSON stdout: ${line}\n`; continue; }
    pending.get(message.id)?.(message);
    pending.delete(message.id);
  }
});
// A bridge that dies fails every waiting request at once instead of after the timeout.
child.on('exit', (code) => {
  for (const settle of pending.values()) settle({ error: { message: `bridge exited with ${code}` } });
  pending.clear();
});

let nextId = 0;
function request(method, params) {
  const id = ++nextId;
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error(`timeout: ${method}`)), 40000);
    pending.set(id, (message) => { clearTimeout(timer); resolve(message); });
    child.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', id, method, params })}\n`);
  });
}

let failure = null;
try {
  const init = await request('initialize', {
    protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'talvora-bridge-smoke', version: '1' },
  });
  if (init.result?.serverInfo?.name !== 'Talvora') throw new Error(`unexpected server: ${JSON.stringify(init)}`);
  child.stdin.write(`${JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' })}\n`);
  const tools = await request('tools/list', {});
  const count = tools.result?.tools?.length ?? 0;
  if (count === 0) throw new Error('tools/list returned no tools');
  const call = await request('tools/call', { name: 'talvora_path_info', arguments: { path: bundle } });
  if (call.error || call.result?.isError) throw new Error(`tool call failed: ${JSON.stringify(call).slice(0, 400)}`);
  if (!stderr.includes('OAuth disabled')) throw new Error('mcp-remote did not confirm --no-oauth');
  console.log(`BRIDGE_SMOKE_GREEN tools=${count}`);
} catch (error) {
  failure = error;
}
child.kill();
if (failure) {
  console.error(`BRIDGE_SMOKE_RED ${failure.message}`);
  console.error(stderr.slice(-2000));
  process.exitCode = 1;
}
