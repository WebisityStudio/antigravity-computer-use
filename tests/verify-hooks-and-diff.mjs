import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { AxTreeDiffer } from "../server/ax-diff.mjs";
import { PersistentJsRepl } from "../server/repl-runtime.mjs";
import { ComputerUseEngine } from "../server/cua-api.mjs";
import { transformForPersistentRepl } from "../server/hoist.mjs";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.resolve(__dirname, "..");

function runNodeScript(scriptPath, stdinText = "", envOverrides = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [scriptPath], {
      cwd: ROOT,
      stdio: ["pipe", "pipe", "pipe"],
      env: { ...process.env, ...envOverrides },
    });
    let stdout = "";
    let stderr = "";
    child.stdout.on("data", (d) => (stdout += d));
    child.stderr.on("data", (d) => (stderr += d));
    child.on("close", (code) => {
      if (code !== 0) reject(new Error(`${scriptPath} exited ${code}: ${stderr}`));
      else resolve(stdout.trim());
    });
    child.stdin.end(stdinText);
  });
}

async function testAxDiffer() {
  const differ = new AxTreeDiffer();
  const baseTree = [
    '  [1] Window "Mail"',
    '  [2] Edit "Search"',
    '  [3] Button "Send"',
    '  [4] Button "Archive"',
    '  [5] Button "Reply"',
    '  [6] Button "Delete"',
    '  [7] Button "Forward"',
    '  [8] Button "Flag"',
    '  [9] Button "Spam"',
    '  [10] Button "Move"',
    '  [11] Button "Print"',
    '  [12] StaticText "Ready"',
  ].join("\n");

  const full = differ.format(100, { tree: baseTree, element_count: 12 });
  assert.match(full, /Accessibility Tree \(12 elements\):/);

  const unchanged = differ.format(100, { tree: baseTree, element_count: 12 });
  assert.equal(unchanged, "No accessibility changes since previous snapshot.");

  // In-place text change at the SAME index produces a compact diff
  const inPlace = baseTree.replace('StaticText "Ready"', 'StaticText "Sent"');
  const diff = differ.format(100, { tree: inPlace, element_count: 12 });
  assert.match(diff, /Accessibility Tree Diff/);
  assert.match(diff, /-   \[12\] StaticText "Ready"/);
  assert.match(diff, /\+   \[12\] StaticText "Sent"/);

  // Item 3 regression: inserting one element shifts [4]..[12] to [5]..[13] -> MUST emit full tree!
  const insertedLines = [
    '  [1] Window "Mail"',
    '  [2] Edit "Search"',
    '  [3] Button "Draft"',
    '  [4] Button "Send"',
    '  [5] Button "Archive"',
    '  [6] Button "Reply"',
    '  [7] Button "Delete"',
    '  [8] Button "Forward"',
    '  [9] Button "Flag"',
    '  [10] Button "Spam"',
    '  [11] Button "Move"',
    '  [12] Button "Print"',
    '  [13] StaticText "Sent"',
  ].join("\n");
  const shiftedOut = differ.format(100, { tree: insertedLines, element_count: 13 });
  assert.match(shiftedOut, /full tree emitted because element indexes shifted/i);
  assert.match(shiftedOut, /\[5\] Button "Archive"/);
  assert.match(shiftedOut, /\[7\] Button "Delete"/);

  // Item 3 regression: explicit truncation notice when >120 added lines are omitted
  const bigBase = Array.from({ length: 400 }, (_, i) => `  [${i + 1}] Button "Row ${i + 1}"`).join("\n");
  differ.format(200, { tree: bigBase, element_count: 400 });
  const bigNext = [
    bigBase,
    ...Array.from({ length: 135 }, (_, i) => `  [${401 + i}] Button "Extra ${i + 1}"`),
  ].join("\n");
  const truncatedDiff = differ.format(200, { tree: bigNext, element_count: 535 });
  assert.match(truncatedDiff, /\[Diff truncated: 15 added lines omitted; pass \{ disableDiffing: true \} for full tree\]/);

  // Medium regression: updateBaseline: false must NOT advance the diff baseline
  const snapTree = '  [1] Window "Test"\n  [2] Button "A"';
  differ.format(300, { tree: snapTree, element_count: 2 });
  const modifiedTree = '  [1] Window "Test"\n  [2] Button "B"';
  differ.format(300, { tree: modifiedTree, element_count: 2 }, { updateBaseline: false });
  const stillUnchanged = differ.format(300, { tree: snapTree, element_count: 2 });
  assert.equal(stillUnchanged, "No accessibility changes since previous snapshot.");

  console.log("PASS: AxTreeDiffer (renumber full-tree fallback, truncation notice, updateBaseline:false)");
}

async function testHoistingAndReplSandbox() {
  // Unit-check transformForPersistentRepl covers let a;, destructuring, functions, classes
  const t = transformForPersistentRepl(
    'let uninit; const { a, b: alias = 9 } = { a: 1 }; const [first, ...rest] = [10, 20, 30]; function add(x, y) { return x + y; } class Box { constructor(v){ this.v=v; } }'
  );
  for (const name of ["uninit", "a", "alias", "first", "rest", "add", "Box"]) {
    assert.ok(t.names.includes(name), `Expected '${name}' to be persisted`);
  }

  let axCallCount = 0;
  let lastActivateParams = null;
  let lastScrollParams = null;
  const mockWindows = [
    {
      id: 10,
      processName: "msedge",
      title: "How to use Character Map - Microsoft Edge",
      app: "C:\\Program Files\\Edge\\msedge.exe",
      bounds: { x: 0, y: 0, width: 1000, height: 700 },
      isMinimized: false,
      isForeground: true,
      dpiScale: 1,
    },
    {
      id: 20,
      processName: "Notepad",
      title: "Doc1 - Notepad",
      app: "C:\\Windows\\notepad.exe",
      bounds: { x: 10, y: 10, width: 600, height: 400 },
      isMinimized: false,
      isForeground: false,
      dpiScale: 1,
    },
    {
      id: 21,
      processName: "Notepad",
      title: "Doc2 - Notepad",
      app: "C:\\Windows\\notepad.exe",
      bounds: { x: 20, y: 20, width: 600, height: 400 },
      isMinimized: false,
      isForeground: false,
      dpiScale: 1,
    },
    {
      id: 30,
      processName: "calc",
      title: "Calculator",
      app: "C:\\Windows\\calc.exe",
      bounds: { x: 30, y: 30, width: 320, height: 500 },
      isMinimized: false,
      isForeground: false,
      dpiScale: 1,
    },
  ];

  const mockHelper = {
    async request(method, params) {
      if (method === "list_windows") return mockWindows;
      if (method === "get_window") return mockWindows.find((w) => w.id === params.windowId) || mockWindows[3];
      if (method === "activate_window") {
        lastActivateParams = params;
        return { ok: true };
      }
      if (method === "scroll") {
        lastScrollParams = params;
        return { ok: true };
      }
      if (method === "launch_app") {
        throw new Error(`MOCK_LAUNCH:${params.app}`);
      }
      if (method === "get_window_state") {
        axCallCount++;
        return {
          window: mockWindows[3],
          accessibility: {
            tree: `  [1] Window "Calculator"\n  [2] StaticText "Display ${axCallCount}"\n  [3] Button "1"\n  [4] Button "2"\n  [5] Button "3"\n  [6] Button "4"\n  [7] Button "5"\n  [8] Button "6"\n  [9] Button "7"`,
            element_count: 9,
            truncated: false,
          },
          screenshots: [
            {
              id: "shot_30_1",
              zIndex: 0,
              originX: 30,
              originY: 30,
              width: 320,
              height: 500,
              captureWidth: 320,
              captureHeight: 500,
              windowId: 30,
              mimeType: "image/jpeg",
              base64: "B".repeat(1500),
            },
          ],
        };
      }
      return { ok: true };
    },
  };

  const axDiffer = new AxTreeDiffer();
  const engine = new ComputerUseEngine(mockHelper, axDiffer);
  const repl = new PersistentJsRepl(engine);

  try {
    // Medium regression: let a;, destructuring, function, class persist across calls
    await repl.execute(
      'let uninit; const { x, y: renamed } = { x: 10, y: 32 }; const [head, ...tail] = [1, 2, 3]; function sum(a, b) { return a + b; } class Pair { constructor(k){ this.k=k; } }'
    );
    const out = await repl.execute(
      'uninit = 5; repl.write([uninit, sum(x, renamed), head, tail.length, new Pair("ok").k].join(":"));'
    );
    assert.equal(out[0].text, "5:42:1:2:ok");

    // Medium regression: console.log strips huge base64 strings
    const shotOut = await repl.execute('console.log([{ id: "s1", base64: "A".repeat(1200) }]);');
    assert.match(shotOut[0].text, /<base64 omitted: 1200 chars>/);
    assert.ok(!shotOut[0].text.includes("A".repeat(300)), "base64 must not be dumped raw");

    // Medium regression: openApp("Character Map") must NOT bind to Edge tab "How to use Character Map - Microsoft Edge"
    await assert.rejects(
      () => repl.execute('await cua.openApp("Character Map");'),
      /MOCK_LAUNCH:Character Map/
    );

    // Medium regression: openApp("Notepad") with 2 Notepad windows must throw disambiguation error
    await assert.rejects(
      () => repl.execute('await cua.openApp("Notepad");'),
      /Multiple open windows matched/
    );

    // Medium regression: openApp("Calculator", { foreground: true }) passes force: true to activate_window!
    await repl.execute('let calc = await cua.openApp("Calculator", { foreground: true });');
    assert.equal(lastActivateParams?.force, true, "openApp({ foreground: true }) must pass force: true");

    // Small regression: app.scroll(..., { pages: 1 }) scales pages (480) instead of 1 wheel notch (120)
    await repl.execute('await calc.scroll(1, "down", { pages: 1 });');
    assert.equal(lastScrollParams?.scrollY, 480);

    // Medium regression: getAXState({ emit: false }) does NOT advance displayed AX diff baseline
    const beforeSnap = axDiffer.snapshot();
    await repl.execute('await calc.getAXState({ emit: false });');
    const afterEmitFalseSnap = axDiffer.snapshot();
    assert.deepEqual(afterEmitFalseSnap, beforeSnap, "emit:false must not mutate AX diff baseline");

    // Medium regression: partial output written before error is preserved AND AX diff baseline rolls back!
    let caughtErr = null;
    try {
      await repl.execute('repl.write("partial-line"); await calc.getAXState(); throw new Error("boom-after-ax");');
    } catch (e) {
      caughtErr = e;
    }
    assert.ok(caughtErr, "Expected cua_js to throw");
    assert.match(caughtErr.message, /boom-after-ax/);
    assert.ok(
      caughtErr.partialContent?.some((c) => c.type === "text" && c.text === "partial-line"),
      "Partial output before error must be preserved"
    );
    assert.deepEqual(axDiffer.snapshot(), beforeSnap, "AX diff baseline must roll back on error");

    // Item 8 regression: sandbox escape via setTimeout.constructor("return process")() MUST FAIL!
    await assert.rejects(
      () => repl.execute('const p = setTimeout.constructor("return process")(); repl.write(String(p.pid));'),
      /Code generation from strings disallowed|EvalError/i
    );
    // Split string bypass attempt MUST ALSO FAIL!
    await assert.rejects(
      () => repl.execute('const fn = (()=>{})["const"+"ructor"]("return pro"+"cess"); fn();'),
      /Code generation from strings disallowed|EvalError/i
    );
    await assert.rejects(() => repl.execute("const x = child_process;"), /SAFETY_DENY/);
    await assert.rejects(() => repl.execute('const x = "powershell.exe";'), /SAFETY_DENY/);

    // Item 10 regression: infinite loop `await sleep(5); while (true) {}` is killed cleanly on timeout,
    // and the worker respawns cleanly for subsequent calls!
    const t0 = Date.now();
    await assert.rejects(
      () => repl.execute("await sleep(5); while (true) {}", { timeoutMs: 600 }),
      /timed out/i
    );
    assert.ok(Date.now() - t0 < 4000, "Infinite loop must be killed quickly");
    const recovered = await repl.execute('repl.write("worker-recovered");');
    assert.equal(recovered[0].text, "worker-recovered");

    console.log("PASS: Sandboxed PersistentJsRepl (hoisting, Item 8 escape blocked, Item 10 infinite-loop kill, Medium fixes)");
  } finally {
    repl.dispose();
  }
}

async function testHooks() {
  const safetyScript = path.join(ROOT, "hooks", "safety-gate.mjs");
  const stopScript = path.join(ROOT, "hooks", "on-stop.mjs");

  // Verify hooks.json matcher matches Antigravity's mcp_tool, call_mcp_tool, and direct cua_*
  const hooksJson = JSON.parse(fs.readFileSync(path.join(ROOT, "plugin", "hooks.json"), "utf8"));
  const matcherRe = new RegExp(hooksJson["computer-use-safety"].PreToolUse[0].matcher);
  assert.ok(matcherRe.test("mcp_tool"), "hooks.json matcher must match mcp_tool");
  assert.ok(matcherRe.test("call_mcp_tool"), "hooks.json matcher must match call_mcp_tool");
  assert.ok(matcherRe.test("cua_js"), "hooks.json matcher must match cua_js");

  // Item 9 regression: fail CLOSED on empty or malformed JSON!
  const emptyRes = JSON.parse(await runNodeScript(safetyScript, ""));
  assert.equal(emptyRes.decision, "deny", "Empty hook input must fail closed");

  const badJsonRes = JSON.parse(await runNodeScript(safetyScript, "{not valid json"));
  assert.equal(badJsonRes.decision, "deny", "Invalid JSON hook input must fail closed");

  // Item 9 regression: unwrap Antigravity { ServerName, ToolName, Arguments } shape!
  const wrappedWinKey = JSON.parse(
    await runNodeScript(
      safetyScript,
      JSON.stringify({
        toolCall: {
          name: "call_mcp_tool",
          args: {
            ServerName: "computer-use_cua",
            ToolName: "cua_press_key",
            Arguments: { windowId: 1, key: "Win+r" },
          },
        },
      })
    )
  );
  assert.equal(wrappedWinKey.decision, "deny", "Wrapped Win+r must be denied");

  const wrappedPsLaunch = JSON.parse(
    await runNodeScript(
      safetyScript,
      JSON.stringify({
        toolCall: {
          name: "mcp_tool",
          args: {
            ServerName: "computer-use_cua",
            ToolName: "cua_launch_app",
            Arguments: { app: "powershell.exe" },
          },
        },
      })
    )
  );
  assert.equal(wrappedPsLaunch.decision, "deny", "Wrapped PowerShell launch must be denied");

  const wrappedBatLaunch = JSON.parse(
    await runNodeScript(
      safetyScript,
      JSON.stringify({
        toolCall: {
          name: "mcp_tool",
          args: {
            ServerName: "computer-use_cua",
            ToolName: "cua_launch_app",
            Arguments: JSON.stringify({ app: "C:\\temp\\run.bat" }),
          },
        },
      })
    )
  );
  assert.equal(wrappedBatLaunch.decision, "deny", "Wrapped .bat launch must be denied");

  const unrelatedMcp = JSON.parse(
    await runNodeScript(
      safetyScript,
      JSON.stringify({
        toolCall: {
          name: "call_mcp_tool",
          args: {
            ServerName: "github_mcp",
            ToolName: "create_issue",
            Arguments: { title: "Win+r bug" },
          },
        },
      })
    )
  );
  assert.equal(unrelatedMcp.decision, "allow", "Unrelated MCP server must be allowed");

  // Item 9 regression: catch app.pressKey("Win+r") AND allow harmless `const win = ...` near pressKey!
  const jsWinKey = JSON.parse(
    await runNodeScript(
      safetyScript,
      JSON.stringify({
        toolCall: {
          name: "call_mcp_tool",
          args: {
            ServerName: "computer-use_cua",
            ToolName: "cua_js",
            Arguments: { code: 'await app.pressKey("Win+r");' },
          },
        },
      })
    )
  );
  assert.equal(jsWinKey.decision, "deny", 'app.pressKey("Win+r") inside cua_js must be denied');

  const harmlessWinVar = JSON.parse(
    await runNodeScript(
      safetyScript,
      JSON.stringify({
        toolCall: {
          name: "call_mcp_tool",
          args: {
            ServerName: "computer-use_cua",
            ToolName: "cua_js",
            Arguments: { code: 'const win = await cua.getState(); await app.pressKey("Return");' },
          },
        },
      })
    )
  );
  assert.equal(harmlessWinVar.decision, "allow", "Harmless `const win = ...` near pressKey must be allowed");

  // Item 11 + Small regression: test on-stop.mjs using an ISOLATED test pipe/socket (never touches live helpers!)
  const testPipeName =
    process.platform === "win32"
      ? `antigravity-cua-test-stop-${process.pid}-${Date.now()}`
      : path.join(os.tmpdir(), `antigravity-cua-test-stop-${process.pid}-${Date.now()}.sock`);
  const endpoint = process.platform === "win32" ? `\\\\.\\pipe\\${testPipeName}` : testPipeName;

  let receivedPayload = "";
  const server = net.createServer((conn) => {
    conn.on("data", (d) => (receivedPayload += d.toString("utf8")));
  });
  await new Promise((resolve) => server.listen(endpoint, resolve));
  try {
    const stopOut = await runNodeScript(stopScript, JSON.stringify({ hookEventName: "Stop" }), {
      AGY_CUA_CONTROL_PIPE: testPipeName,
    });
    assert.equal(stopOut, "{}");
    await new Promise((r) => setTimeout(r, 80));
    const parsed = JSON.parse(receivedPayload.trim());
    assert.equal(parsed.action, "turn_ended");
    assert.equal(parsed.source, "stop_hook");
  } finally {
    await new Promise((r) => server.close(r));
    if (process.platform !== "win32") {
      try {
        fs.unlinkSync(testPipeName);
      } catch {}
    }
  }

  console.log("PASS: Lifecycle hooks (Item 9 wrapped unwrapping + fail-closed + accurate pressKey, Item 11 isolated stop pipe)");
}

async function testMcpServerCancelPingAndSchemas() {
  const serverPath = path.join(ROOT, "server", "mcp-server.mjs");
  const child = spawn(process.execPath, [serverPath], {
    cwd: ROOT,
    stdio: ["pipe", "pipe", "pipe"],
    env: { ...process.env, AGY_CUA_REPL_TIMEOUT_MS: "2500" },
  });

  const responses = new Map();
  const waiters = new Map();
  let buf = "";

  child.stdout.on("data", (chunk) => {
    buf += chunk.toString("utf8");
    const lines = buf.split(/\r?\n/);
    buf = lines.pop() || "";
    for (const line of lines) {
      if (!line.trim()) continue;
      const msg = JSON.parse(line);
      if (msg.id != null) {
        responses.set(msg.id, msg);
        const w = waiters.get(msg.id);
        if (w) {
          waiters.delete(msg.id);
          w(msg);
        }
      }
    }
  });

  const waitForId = (id, ms = 5000) => {
    if (responses.has(id)) return Promise.resolve(responses.get(id));
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        waiters.delete(id);
        reject(new Error(`Timed out waiting for MCP response id=${id}`));
      }, ms);
      waiters.set(id, (msg) => {
        clearTimeout(timer);
        resolve(msg);
      });
    });
  };

  const send = (obj) => child.stdin.write(JSON.stringify(obj) + "\n");

  try {
    send({
      jsonrpc: "2.0",
      id: 1,
      method: "initialize",
      params: { protocolVersion: "2025-03-26", capabilities: {}, clientInfo: { name: "ci", version: "1.0" } },
    });
    const initRes = await waitForId(1);
    assert.equal(initRes.result.serverInfo.name, "antigravity-computer-use");

    send({ jsonrpc: "2.0", id: 2, method: "tools/list", params: {} });
    const listRes = await waitForId(2);
    assert.equal(listRes.result.tools.length, 16);

    // Small regression: verify foreground & restore_focus exist on paste, scroll, drag, set_value schemas
    for (const toolName of ["cua_paste", "cua_scroll", "cua_drag", "cua_set_value"]) {
      const tool = listRes.result.tools.find((t) => t.name === toolName);
      assert.ok(tool, `Tool ${toolName} missing`);
      assert.ok(tool.inputSchema.properties.foreground, `${toolName} missing foreground schema`);
      assert.ok(tool.inputSchema.properties.restore_focus, `${toolName} missing restore_focus schema`);
    }

    // Item 10 regression: start a slow cua_js loop, send ping (must reply immediately!), then cancel!
    send({
      jsonrpc: "2.0",
      id: 3,
      method: "tools/call",
      params: {
        name: "cua_js",
        arguments: {
          code: 'for (let i = 0; i < 40; i++) { repl.write("step-" + i); await sleep(80); }',
        },
      },
    });

    await new Promise((r) => setTimeout(r, 180));

    // Ping MUST answer immediately while id=3 is still running!
    const pingStart = Date.now();
    send({ jsonrpc: "2.0", id: 4, method: "ping", params: {} });
    const pingRes = await waitForId(4, 1000);
    assert.deepEqual(pingRes.result, {});
    assert.ok(Date.now() - pingStart < 800, "ping must not wait behind running cua_js");
    assert.ok(!responses.has(3), "cua_js id=3 should still be running when ping completes");

    // Cancel id=3 out-of-band!
    send({
      jsonrpc: "2.0",
      method: "notifications/cancelled",
      params: { requestId: 3, reason: "user_stop" },
    });
    const cancelRes = await waitForId(3, 2000);
    assert.equal(cancelRes.result.isError, true);
    const texts = cancelRes.result.content.map((c) => c.text).join("\n");
    assert.match(texts, /REQUEST_CANCELLED/i);
    assert.ok(!texts.includes("step-39"), "Cancelled script must stop before finishing all iterations");

    // Server stays responsive after cancellation!
    send({
      jsonrpc: "2.0",
      id: 5,
      method: "tools/call",
      params: { name: "cua_js", arguments: { code: 'repl.write("post-cancel-ok");' } },
    });
    const okRes = await waitForId(5, 3000);
    assert.ok(!okRes.result.isError);
    assert.equal(okRes.result.content[0].text, "post-cancel-ok");

    console.log("PASS: MCP server (out-of-band ping, instant cancellation, tool schemas)");
  } finally {
    child.stdin.end();
    await new Promise((resolve) => {
      const t = setTimeout(() => {
        try {
          child.kill("SIGKILL");
        } catch {}
        resolve();
      }, 1500);
      child.once("close", () => {
        clearTimeout(t);
        resolve();
      });
    });
  }
}

await testAxDiffer();
await testHoistingAndReplSandbox();
await testHooks();
await testMcpServerCancelPingAndSchemas();
console.log("\nAll cross-platform regression tests passed!");
