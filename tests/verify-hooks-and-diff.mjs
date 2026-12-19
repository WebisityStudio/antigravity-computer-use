import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { AxTreeDiffer } from "../server/ax-diff.mjs";
import { PersistentJsRepl } from "../server/repl-runtime.mjs";
import { ComputerUseEngine } from "../server/cua-api.mjs";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.resolve(__dirname, "..");

function runNodeScript(scriptPath, stdinObj = null) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [scriptPath], { cwd: ROOT, stdio: ["pipe", "pipe", "pipe"] });
    let stdout = "";
    let stderr = "";
    child.stdout.on("data", (d) => (stdout += d));
    child.stderr.on("data", (d) => (stderr += d));
    child.on("close", (code) => {
      if (code !== 0) reject(new Error(`${scriptPath} exited ${code}: ${stderr}`));
      else resolve(stdout.trim());
    });
    child.stdin.end(stdinObj ? JSON.stringify(stdinObj) : "");
  });
}

async function testAxDiffer() {
  const differ = new AxTreeDiffer();
  const baseTree = Array.from({ length: 12 }, (_, i) => `  [${i + 1}] Button "Item ${i + 1}"`).join("\n");
  const full = differ.format(100, { tree: baseTree, element_count: 12 });
  assert.match(full, /Accessibility Tree \(12 elements\):/);

  const unchanged = differ.format(100, { tree: baseTree, element_count: 12 });
  assert.equal(unchanged, "No accessibility changes since previous snapshot.");

  const changedTree = baseTree.replace('Button "Item 3"', 'Button "Item 3 (updated)"');
  const diff = differ.format(100, { tree: changedTree, element_count: 12 });
  assert.match(diff, /Accessibility Tree Diff/);
  assert.match(diff, /-   \[3\] Button "Item 3"/);
  assert.match(diff, /\+   \[3\] Button "Item 3 \(updated\)"/);
  console.log("PASS: AxTreeDiffer (full, unchanged, compact diff)");
}

async function testReplPersistenceAndSandbox() {
  const mockHelper = {
    async request(method) {
      if (method === "list_windows") return [{ id: 42, processName: "Demo", title: "Demo", app: "Demo", bounds: { x: 0, y: 0, width: 800, height: 600 }, isMinimized: false, isForeground: true, dpiScale: 1 }];
      return { ok: true };
    },
  };
  const engine = new ComputerUseEngine(mockHelper, new AxTreeDiffer());
  const repl = new PersistentJsRepl(engine);

  const out1 = await repl.execute('let a = 21; const b = 2; repl.write("set");');
  assert.equal(out1[0].text, "set");

  const out2 = await repl.execute('repl.write("product=" + (a * b));');
  assert.equal(out2[0].text, "product=42");

  await assert.rejects(() => repl.execute("const x = child_process;"), /SAFETY_DENY/);
  await assert.rejects(() => repl.execute('const x = "powershell.exe";'), /SAFETY_DENY/);
  console.log("PASS: PersistentJsRepl (multi-statement hoisting + safety denies)");
}

async function testHooks() {
  const safetyScript = path.join(ROOT, "hooks", "safety-gate.mjs");
  const stopScript = path.join(ROOT, "hooks", "on-stop.mjs");

  const winDeny = JSON.parse(
    await runNodeScript(safetyScript, { toolCall: { name: "cua_press_key", args: { key: "Win+r" } } })
  );
  assert.equal(winDeny.decision, "deny");

  const termDeny = JSON.parse(
    await runNodeScript(safetyScript, { toolCall: { name: "cua_launch_app", args: { app: "Terminal.app" } } })
  );
  assert.equal(termDeny.decision, "deny");

  const safeAllow = JSON.parse(
    await runNodeScript(safetyScript, { toolCall: { name: "cua_js", args: { code: 'await cua.openApp("Calculator");' } } })
  );
  assert.equal(safeAllow.decision, "allow");

  const stopOut = await runNodeScript(stopScript, { hookEventName: "Stop" });
  assert.equal(stopOut, "{}");
  console.log("PASS: Lifecycle hooks (safety-gate.mjs + on-stop.mjs)");
}

async function testMcpServerInitializeAndListTools() {
  const serverPath = path.join(ROOT, "server", "mcp-server.mjs");
  const reqs = [
    JSON.stringify({ jsonrpc: "2.0", id: 1, method: "initialize", params: { protocolVersion: "2025-03-26", capabilities: {}, clientInfo: { name: "ci", version: "1.0" } } }),
    JSON.stringify({ jsonrpc: "2.0", id: 2, method: "tools/list", params: {} }),
  ].join("\n") + "\n";

  const stdout = await new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [serverPath], { cwd: ROOT, stdio: ["pipe", "pipe", "pipe"] });
    let out = "";
    let err = "";
    child.stdout.on("data", (d) => (out += d));
    child.stderr.on("data", (d) => (err += d));
    child.on("close", (code) => {
      if (code !== 0) reject(new Error(`mcp-server exited ${code}: ${err}`));
      else resolve(out.trim());
    });
    child.stdin.end(reqs);
  });

  const lines = stdout.split(/\r?\n/).map((l) => JSON.parse(l));
  assert.equal(lines.length, 2);
  assert.equal(lines[0].result.serverInfo.name, "antigravity-computer-use");
  assert.equal(lines[1].result.tools.length, 16);
  console.log("PASS: MCP server initialize & tools/list (16 tools)");
}

await testAxDiffer();
await testReplPersistenceAndSandbox();
await testHooks();
await testMcpServerInitializeAndListTools();
console.log("\nAll cross-platform tests passed!");
