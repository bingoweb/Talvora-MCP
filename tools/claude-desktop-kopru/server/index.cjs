'use strict';
// Talvora Chat: Claude Desktop's local bridge to the Talvora MCP Windows service.
// Runs mcp-remote inside the MCPB-provided Node runtime, no subprocess:
// in Claude Desktop's built-in Node mode process.execPath can equal Claude.exe,
// so spawning process.execPath is not safe or valid.
const path = require('node:path');
const fs = require('node:fs');
const { setTimeout: delay } = require('node:timers/promises');
const { pathToFileURL } = require('node:url');

const SERVICE = 'http://127.0.0.1:7676';
// At sign-in Claude Desktop can start before the Talvora service listens; without this
// wait the bridge exits at once and stays off until Desktop restarts. Stdin stays
// buffered in the pipe until mcp-remote reads it, so Desktop's initialize is not lost.
const READY_WAIT_MS = 20000;

const proxy = path.resolve(__dirname, '..', 'node_modules', 'mcp-remote', 'dist', 'proxy.js');
if (!fs.existsSync(proxy)) {
  process.stderr.write('Talvora Chat extension: bundled MCP proxy missing\n');
  process.exit(1);
}

const healthy = () => fetch(`${SERVICE}/healthz`, { signal: AbortSignal.timeout(1000) })
  .then(async (response) => { await response.body?.cancel(); return response.status === 200; }, () => false);

async function waitForService() {
  const deadline = Date.now() + READY_WAIT_MS;
  while (!(await healthy())) {
    if (Date.now() >= deadline) {
      // Start anyway: mcp-remote reports the connection error to Claude Desktop.
      process.stderr.write(`Talvora Chat extension: Talvora service not ready after ${READY_WAIT_MS} ms\n`);
      return;
    }
    await delay(500);
  }
}

async function main() {
  // Before the health check too: a system proxy must never see loopback traffic.
  process.env.NO_PROXY = '127.0.0.1,localhost';
  await waitForService();
  process.argv.splice(1, process.argv.length - 1,
    proxy,
    `${SERVICE}/mcp`,
    '--allow-http',
    '--transport', 'http-only',
    // The local service has no sign-in: report a 401 as an error, never start OAuth or open a browser.
    '--no-oauth',
    // Names the caller for Talvora: the Control Center and the worklog show "Claude" (Talvora card D41).
    '--header', 'X-Talvora-Client:Claude'
  );
  await import(pathToFileURL(proxy).href);
}

main().catch((error) => {
  process.stderr.write(`Talvora Chat extension startup failed: ${String(error)}\n`);
  process.exitCode = 1;
});
