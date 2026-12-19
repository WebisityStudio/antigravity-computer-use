// Comprehensive live Windows regression test suite for antigravity-computer-use.
// Runs against isolated, non-activating temporary WinForms & WPF test fixtures
// with AGY_CUA_OVERLAY=0 and an isolated control pipe so it NEVER disrupts the user's desktop.

import assert from "node:assert/strict";
import { spawn, execFileSync } from "node:child_process";
import fs from "node:fs";
import net from "node:net";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { HelperClient } from "../server/helper-client.mjs";

if (process.platform !== "win32") {
  console.log("Skipping Windows live regression tests on non-Windows platform.");
  process.exit(0);
}

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.resolve(__dirname, "..");

const WINFORMS_CS = `
using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

class NonActivatingModal : Form
{
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    static readonly IntPtr HWND_BOTTOM = new(1);
    const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010;
    protected override bool ShowWithoutActivation => true;

    public NonActivatingModal()
    {
        Text = "CuaTestModalDialog";
        StartPosition = FormStartPosition.Manual;
        Location = new Point(80, 80);
        Size = new Size(240, 120);
        Shown += (_, _) => SetWindowPos(Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }
}

class TestForm : Form
{
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string title);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
    static readonly IntPtr HWND_BOTTOM = new(1);
    const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010;
    const uint WM_CLOSE = 0x0010;

    protected override bool ShowWithoutActivation => true;

    public TextBox Field1;
    public TextBox Field2;
    public ListBox ItemsList;
    public Button HitTarget;
    public Button OpenModal;
    public int HitCount;
    public int ListDeleteCount;
    public int CtrlSCount;

    public TestForm()
    {
        Text = "CuaRegTestWinForms";
        StartPosition = FormStartPosition.Manual;
        Location = new Point(60, 60);
        Size = new Size(460, 420);
        KeyPreview = true;

        Field1 = new TextBox { Name = "Field1", AccessibleName = "Field1", Text = "hello", Location = new Point(16, 16), Size = new Size(200, 26), TabIndex = 0 };
        Field2 = new TextBox { Name = "Field2", AccessibleName = "Field2", Text = "", Location = new Point(230, 16), Size = new Size(200, 26), TabIndex = 1 };

        HitTarget = new Button { Name = "HitTarget", AccessibleName = "HitTarget", Text = "HitTarget", Location = new Point(16, 56), Size = new Size(130, 34), TabIndex = 2 };
        HitTarget.Click += (_, _) => HitCount++;

        OpenModal = new Button { Name = "OpenModal", AccessibleName = "OpenModal", Text = "OpenModal", Location = new Point(160, 56), Size = new Size(130, 34), TabIndex = 3 };
        OpenModal.Click += (_, _) =>
        {
            using var dlg = new NonActivatingModal();
            dlg.ShowDialog(this);
        };

        ItemsList = new ListBox { Name = "ItemsList", AccessibleName = "ItemsList", Location = new Point(16, 104), Size = new Size(410, 260), TabIndex = 4 };
        for (int i = 0; i < 140; i++) ItemsList.Items.Add($"Item {i:000}");
        ItemsList.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) ListDeleteCount++; };

        KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.S)
            {
                CtrlSCount++;
                e.SuppressKeyPress = true;
            }
        };

        Controls.AddRange(new Control[] { Field1, Field2, HitTarget, OpenModal, ItemsList });

        Shown += (_, _) =>
        {
            SetWindowPos(Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            Console.WriteLine(JsonSerializer.Serialize(new { ready = true, hwnd = Handle.ToInt64(), pid = Environment.ProcessId }));
            Console.Out.Flush();
        };
    }

    public object GetState() => new
    {
        hwnd = Handle.ToInt64(),
        field1 = Field1.Text,
        field2 = Field2.Text,
        selectedIndex = ItemsList.SelectedIndex,
        topIndex = ItemsList.TopIndex,
        listDeleteCount = ListDeleteCount,
        hitCount = HitCount,
        ctrlSCount = CtrlSCount,
        isMinimized = WindowState == FormWindowState.Minimized,
        isForeground = GetForegroundWindow() == Handle,
        left = Left,
        top = Top,
        width = Width,
        height = Height,
        hitBtnScreenX = PointToScreen(new Point(HitTarget.Left + HitTarget.Width / 2, HitTarget.Top + HitTarget.Height / 2)).X,
        hitBtnScreenY = PointToScreen(new Point(HitTarget.Left + HitTarget.Width / 2, HitTarget.Top + HitTarget.Height / 2)).Y,
        listTopRowScreenX = PointToScreen(new Point(ItemsList.Left + 50, ItemsList.Top + 10)).X,
        listTopRowScreenY = PointToScreen(new Point(ItemsList.Left + 50, ItemsList.Top + 10)).Y
    };

    public static void CloseModalDialog()
    {
        IntPtr dlg = FindWindow(null, "CuaTestModalDialog");
        if (dlg != IntPtr.Zero) PostMessage(dlg, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }
}

static class Program
{
    [STAThread]
    static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        var form = new TestForm();
        _ = Task.Run(() =>
        {
            string? line;
            while ((line = Console.In.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    string cmd = doc.RootElement.GetProperty("cmd").GetString() ?? "";
                    if (cmd == "close_modal")
                    {
                        TestForm.CloseModalDialog();
                        Console.WriteLine("{\\"ok\\":true}");
                        Console.Out.Flush();
                        continue;
                    }
                    if (cmd == "quit")
                    {
                        TestForm.CloseModalDialog();
                        form.BeginInvoke(() => form.Close());
                        return;
                    }
                    object? resp = null;
                    form.Invoke(() =>
                    {
                        if (cmd == "state") resp = form.GetState();
                        else if (cmd == "reset_fields")
                        {
                            form.Field1.Text = doc.RootElement.TryGetProperty("field1", out var f1) ? f1.GetString() ?? "" : "";
                            form.Field2.Text = doc.RootElement.TryGetProperty("field2", out var f2) ? f2.GetString() ?? "" : "";
                            form.HitCount = 0;
                            form.ListDeleteCount = 0;
                            form.CtrlSCount = 0;
                            resp = form.GetState();
                        }
                        else if (cmd == "move")
                        {
                            int dx = doc.RootElement.GetProperty("dx").GetInt32();
                            int dy = doc.RootElement.GetProperty("dy").GetInt32();
                            form.Location = new Point(form.Left + dx, form.Top + dy);
                            resp = form.GetState();
                        }
                        else if (cmd == "resize")
                        {
                            int dw = doc.RootElement.GetProperty("dw").GetInt32();
                            int dh = doc.RootElement.GetProperty("dh").GetInt32();
                            form.Size = new Size(form.Width + dw, form.Height + dh);
                            resp = form.GetState();
                        }
                        else if (cmd == "minimize")
                        {
                            form.WindowState = FormWindowState.Minimized;
                            resp = form.GetState();
                        }
                        else if (cmd == "set_clip")
                        {
                            Clipboard.SetText(doc.RootElement.GetProperty("text").GetString() ?? "");
                            resp = new { ok = true };
                        }
                        else if (cmd == "get_clip")
                        {
                            resp = new { text = Clipboard.ContainsText() ? Clipboard.GetText() : "" };
                        }
                    });
                    Console.WriteLine(JsonSerializer.Serialize(resp));
                    Console.Out.Flush();
                }
                catch (Exception ex)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { error = ex.Message }));
                    Console.Out.Flush();
                }
            }
        });
        Application.Run(form);
    }
}
`;

const WPF_CS = `
using System;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;

static class Program
{
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    static readonly IntPtr HWND_BOTTOM = new(1);
    const uint SWP_NOMOVE = 0x0002, SWP_NOSIZE = 0x0001, SWP_NOACTIVATE = 0x0010;

    [STAThread]
    static void Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var tb = new TextBox { Name = "WpfBox", Text = "init", Width = 220, Height = 28, Margin = new Thickness(8) };
        AutomationProperties.SetName(tb, "WpfBox");

        var exp = new Expander { Header = "DetailsSection", IsExpanded = true, Content = tb, Margin = new Thickness(12) };
        AutomationProperties.SetName(exp, "DetailsSection");

        var win = new Window
        {
            Title = "CuaRegTestWpf",
            Width = 360,
            Height = 200,
            Left = 560,
            Top = 60,
            ShowActivated = false,
            Content = exp
        };

        win.ContentRendered += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(win).Handle;
            SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            Console.WriteLine(JsonSerializer.Serialize(new { ready = true, hwnd = hwnd.ToInt64(), pid = Environment.ProcessId }));
            Console.Out.Flush();
        };

        _ = Task.Run(() =>
        {
            string? line;
            while ((line = Console.In.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    string cmd = doc.RootElement.GetProperty("cmd").GetString() ?? "";
                    if (cmd == "quit")
                    {
                        app.Dispatcher.BeginInvoke(() => app.Shutdown());
                        return;
                    }
                    object? resp = null;
                    app.Dispatcher.Invoke(() =>
                    {
                        if (cmd == "state")
                        {
                            resp = new { text = tb.Text, isExpanded = exp.IsExpanded };
                        }
                    });
                    Console.WriteLine(JsonSerializer.Serialize(resp));
                    Console.Out.Flush();
                }
                catch (Exception ex)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { error = ex.Message }));
                    Console.Out.Flush();
                }
            }
        });

        app.Run(win);
    }
}
`;

function buildFixture(dir, name, csCode, isWpf) {
  fs.mkdirSync(dir, { recursive: true });
  const csproj = `<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net8.0-windows</TargetFramework>
    <Nullable>enable</Nullable>
    ${isWpf ? "<UseWPF>true</UseWPF>" : "<UseWindowsForms>true</UseWindowsForms>"}
  </PropertyGroup>
</Project>`;
  fs.writeFileSync(path.join(dir, `${name}.csproj`), csproj, "utf8");
  fs.writeFileSync(path.join(dir, "Program.cs"), csCode, "utf8");
  execFileSync("dotnet", ["build", path.join(dir, `${name}.csproj`), "-c", "Release", "-v", "quiet"], { stdio: "inherit" });
  return path.join(dir, "bin", "Release", "net8.0-windows", `${name}.exe`);
}

function startFixture(exePath) {
  const child = spawn(exePath, [], { stdio: ["pipe", "pipe", "pipe"] });
  let buf = "";
  const waiters = [];
  child.stdout.on("data", (chunk) => {
    buf += chunk.toString("utf8");
    const lines = buf.split(/\r?\n/);
    buf = lines.pop() || "";
    for (const line of lines) {
      if (!line.trim()) continue;
      const w = waiters.shift();
      if (w) w(JSON.parse(line));
    }
  });
  const nextJson = (ms = 8000) =>
    new Promise((resolve, reject) => {
      const t = setTimeout(() => reject(new Error(`Fixture timeout (${exePath})`)), ms);
      waiters.push((obj) => {
        clearTimeout(t);
        resolve(obj);
      });
    });
  const cmd = async (obj) => {
    child.stdin.write(JSON.stringify(obj) + "\n");
    return await nextJson();
  };
  return { child, nextJson, cmd };
}

function sendControlPipe(pipeName, payloadObj) {
  return new Promise((resolve, reject) => {
    const sock = net.createConnection(`\\\\.\\pipe\\${pipeName}`, () => {
      sock.write(JSON.stringify(payloadObj) + "\n", () => {
        sock.end();
        resolve();
      });
    });
    sock.on("error", reject);
  });
}

function findElementIndex(tree, regex) {
  for (const line of tree.split(/\r?\n/)) {
    if (regex.test(line)) {
      const m = /\[(\d+)\]/.exec(line);
      if (m) return Number(m[1]);
    }
  }
  return null;
}

const tmpBase = fs.mkdtempSync(path.join(os.tmpdir(), "agy-cua-regtest-"));
const testPipe = `antigravity-cua-regtest-${process.pid}-${Date.now()}`;
let wf = null;
let wpf = null;
let helper = null;

try {
  console.log("Building isolated WinForms & WPF test fixtures...");
  const wfExe = buildFixture(path.join(tmpBase, "wf"), "WinFormsFixture", WINFORMS_CS, false);
  const wpfExe = buildFixture(path.join(tmpBase, "wpf"), "WpfFixture", WPF_CS, true);

  wf = startFixture(wfExe);
  wpf = startFixture(wpfExe);
  const wfReady = await wf.nextJson(10000);
  const wpfReady = await wpf.nextJson(10000);
  const wfHwnd = wfReady.hwnd;
  const wpfHwnd = wpfReady.hwnd;

  helper = new HelperClient({
    env: {
      AGY_CUA_OVERLAY: "0",
      AGY_CUA_CONTROL_PIPE: testPipe,
      AGY_CUA_ALLOW_TEST_CONTROL: "1",
    },
  });

  const ping0 = await helper.request("ping");
  assert.equal(ping0.ok, true);
  assert.equal(ping0.pipe, testPipe);

  // Inspect WinForms tree
  const wfState0 = await helper.request("get_window_state", { windowId: wfHwnd, include_screenshot: true, include_text: true });
  const wfTree = wfState0.accessibility.tree;
  const field1Idx = findElementIndex(wfTree, /Edit "Field1"/);
  const item002Idx = findElementIndex(wfTree, /ListItem "Item 002"/);
  const listIdx = findElementIndex(wfTree, /List "ItemsList"/);
  const openModalIdx = findElementIndex(wfTree, /Button "OpenModal"/);
  assert.ok(field1Idx && item002Idx && listIdx && openModalIdx, `Missing expected WinForms controls:\n${wfTree}`);

  // ---- Item 1: Background key chords (Ctrl+A + BackSpace, Ctrl+S) ----
  await helper.request("click", { windowId: wfHwnd, element_index: field1Idx });
  await helper.request("press_key", { windowId: wfHwnd, key: "Control_L+a" });
  await helper.request("press_key", { windowId: wfHwnd, key: "BackSpace" });
  await helper.request("type_text", { windowId: wfHwnd, text: "replaced" });
  await helper.request("press_key", { windowId: wfHwnd, key: "Control_L+s" });
  let s = await wf.cmd({ cmd: "state" });
  assert.equal(s.field1, "replaced", `Item 1 failed: expected 'replaced', got '${s.field1}'`);
  console.log("PASS [Item 1]: Background key chords (Control_L+a, BackSpace, Control_L+s) work without typing letters");

  // ---- Medium: Punctuation keys (question -> ?, plus -> +, exclam -> !) ----
  await wf.cmd({ cmd: "reset_fields", field1: "", field2: "" });
  await helper.request("click", { windowId: wfHwnd, element_index: field1Idx });
  await helper.request("press_key", { windowId: wfHwnd, key: "question" });
  await helper.request("press_key", { windowId: wfHwnd, key: "plus" });
  await helper.request("press_key", { windowId: wfHwnd, key: "exclam" });
  s = await wf.cmd({ cmd: "state" });
  assert.equal(s.field1, "?+!", `Punctuation failed: expected '?+!', got '${s.field1}'`);
  console.log("PASS [Medium]: Punctuation keys (question, plus, exclam) apply Shift + target layout");

  // ---- Item 2: Click textbox, select ListItem by element_index, press Delete -> does NOT delete textbox char! ----
  await wf.cmd({ cmd: "reset_fields", field1: "keepme", field2: "" });
  await helper.request("click", { windowId: wfHwnd, element_index: field1Idx });
  await helper.request("click", { windowId: wfHwnd, element_index: item002Idx });
  await helper.request("press_key", { windowId: wfHwnd, key: "Delete" });
  s = await wf.cmd({ cmd: "state" });
  assert.equal(s.field1, "keepme", `Item 2 failed: Delete modified Field1 -> '${s.field1}'`);
  assert.ok(s.listDeleteCount >= 1, `Item 2 failed: ListBox never received Delete (count=${s.listDeleteCount})`);
  console.log("PASS [Item 2]: Keys after element_index list selection route to ListBox, not stale TextBox");

  // ---- Medium + Item 4 (scrolled list stale cache): Scroll by element_index honors 3600, then coordinate click hits live scrolled item! ----
  const preScrollShot = wfState0.screenshots[0];
  await helper.request("scroll", { windowId: wfHwnd, element_index: listIdx, scrollX: 0, scrollY: 3600 });
  s = await wf.cmd({ cmd: "state" });
  assert.ok(s.topIndex >= 15, `Scroll magnitude failed: expected topIndex >= 15, got ${s.topIndex}`);

  // Click top visible row of scrolled ListBox using coordinates BEFORE refreshing AX tree!
  // Previously, stale cached bounds for Item 000 matched and selected Item 000 instead of the scrolled item!
  const preScaleX = preScrollShot.width / preScrollShot.captureWidth;
  const preScaleY = preScrollShot.height / preScrollShot.captureHeight;
  const topRowImgX = (s.listTopRowScreenX - preScrollShot.originX) * preScaleX;
  const topRowImgY = (s.listTopRowScreenY - preScrollShot.originY) * preScaleY;
  await helper.request("click", { windowId: wfHwnd, x: topRowImgX, y: topRowImgY, screenshotId: preScrollShot.id });
  s = await wf.cmd({ cmd: "state" });
  assert.ok(
    s.selectedIndex >= 15,
    `Item 4 scrolled-list stale bounds failed: expected selectedIndex >= 15, got ${s.selectedIndex}`
  );
  assert.equal(s.isForeground, false, "Item 7 failed: background actions stole foreground focus!");
  console.log(`PASS [Medium + Item 4 scrolled-list]: Scroll moved to topIndex=${s.topIndex} and coordinate click selected live row ${s.selectedIndex} (not stale Item 000)`);

  // ---- Item 4: Coordinate clicks after window move (origin shift) & resize (STALE_SCREENSHOT) ----
  const wfShotState = await helper.request("get_window_state", { windowId: wfHwnd, include_screenshot: true, include_text: false });
  const shot = wfShotState.screenshots[0];
  s = await wf.cmd({ cmd: "state" });
  const scaleX = shot.width / shot.captureWidth;
  const scaleY = shot.height / shot.captureHeight;
  const hitImgX = (s.hitBtnScreenX - shot.originX) * scaleX;
  const hitImgY = (s.hitBtnScreenY - shot.originY) * scaleY;

  // Move window by (+78, +40) WITHOUT taking a new screenshot, then click old screenshot coordinates!
  await wf.cmd({ cmd: "move", dx: 78, dy: 40 });
  await helper.request("click", { windowId: wfHwnd, x: hitImgX, y: hitImgY, screenshotId: shot.id });
  s = await wf.cmd({ cmd: "state" });
  assert.equal(s.hitCount, 1, `Item 4 move shift failed: HitTarget click count=${s.hitCount}`);

  // Resize window WITHOUT taking a new screenshot -> MUST reject with STALE_SCREENSHOT!
  await wf.cmd({ cmd: "resize", dw: 80, dh: 40 });
  await assert.rejects(
    () => helper.request("click", { windowId: wfHwnd, x: hitImgX, y: hitImgY, screenshotId: shot.id }),
    /STALE_SCREENSHOT/
  );
  console.log("PASS [Item 4]: Moved window shifts click origin accurately; resized window rejects STALE_SCREENSHOT");

  // ---- Item 5 + Medium WPF typing: Click TextBox inside open WPF Expander -> stays expanded, background type works! ----
  const wpfState0 = await helper.request("get_window_state", { windowId: wpfHwnd, include_screenshot: false, include_text: true });
  const wpfBoxIdx = findElementIndex(wpfState0.accessibility.tree, /Edit "WpfBox"/);
  assert.ok(wpfBoxIdx, `Missing WpfBox in WPF tree:\n${wpfState0.accessibility.tree}`);

  await helper.request("click", { windowId: wpfHwnd, element_index: wpfBoxIdx });
  let ws = await wpf.cmd({ cmd: "state" });
  assert.equal(ws.isExpanded, true, "Item 5 failed: clicking TextBox inside WPF Expander collapsed it!");

  await helper.request("type_text", { windowId: wpfHwnd, text: " world" });
  ws = await wpf.cmd({ cmd: "state" });
  assert.equal(ws.text, "init world", `Medium WPF typing failed: expected 'init world', got '${ws.text}'`);
  console.log("PASS [Item 5 + Medium WPF]: Clicking TextBox inside open WPF Expander keeps it open & background typing succeeds");

  // ---- Medium: set_value replaces text cleanly ----
  const wfStateFresh = await helper.request("get_window_state", { windowId: wfHwnd, include_screenshot: false, include_text: true });
  const f1Idx2 = findElementIndex(wfStateFresh.accessibility.tree, /Edit "Field1"/);
  await wf.cmd({ cmd: "reset_fields", field1: "old_text", field2: "" });
  await helper.request("set_value", { windowId: wfHwnd, element_index: f1Idx2, value: "brand_new" });
  s = await wf.cmd({ cmd: "state" });
  assert.equal(s.field1, "brand_new", `set_value failed: expected 'brand_new', got '${s.field1}'`);
  console.log("PASS [Medium]: set_value replaces text cleanly");

  // ---- Medium: paste restores prior clipboard text ----
  await wf.cmd({ cmd: "set_clip", text: "__cua_prior_clipboard__" });
  await wf.cmd({ cmd: "reset_fields", field1: "", field2: "" });
  await helper.request("click", { windowId: wfHwnd, element_index: f1Idx2 });
  await helper.request("paste", { windowId: wfHwnd, text: "pasted_value" });
  await new Promise((r) => setTimeout(r, 300));
  s = await wf.cmd({ cmd: "state" });
  const clipAfter = await wf.cmd({ cmd: "get_clip" });
  assert.equal(s.field1, "pasted_value", `paste failed: field1='${s.field1}'`);
  assert.equal(clipAfter.text, "__cua_prior_clipboard__", `Clipboard was not restored: '${clipAfter.text}'`);
  console.log("PASS [Medium]: Background paste delivers text and restores user clipboard");

  // ---- Medium: get_window_state on minimized window leaves it minimized ----
  await wf.cmd({ cmd: "minimize" });
  await new Promise((r) => setTimeout(r, 120));
  const minState = await helper.request("get_window_state", { windowId: wfHwnd, include_screenshot: true, include_text: false });
  assert.equal(minState.screenshots.length, 1);
  assert.equal(minState.window.isMinimized, true);
  s = await wf.cmd({ cmd: "state" });
  assert.equal(s.isMinimized, true, "Minimized window was left restored after get_window_state!");
  console.log("PASS [Medium]: get_window_state captures minimized window and leaves it minimized");

  // Restore WinForms non-actively by running activate_window(force=false) for modal test
  await helper.request("activate_window", { windowId: wfHwnd, force: false });

  // ---- Item 13: Modal dialog via Invoke does NOT freeze helper ----
  const modalTree = (await helper.request("get_window_state", { windowId: wfHwnd, include_screenshot: false, include_text: true })).accessibility.tree;
  const modalBtnIdx = findElementIndex(modalTree, /Button "OpenModal"/);
  const tModal = Date.now();
  const modalRes = await helper.request("click", { windowId: wfHwnd, element_index: modalBtnIdx }, 10000);
  const modalElapsed = Date.now() - tModal;
  assert.equal(modalRes.ok, true);
  assert.equal(modalRes.pending, true, "Item 13 failed: expected pending:true when modal dialog blocks Invoke");
  assert.ok(modalElapsed < 7000, `Modal timeout took too long: ${modalElapsed}ms`);

  // Verify helper is STILL responsive to ping while modal is open!
  const tPing = Date.now();
  const pingDuringModal = await helper.request("ping", {}, 2000);
  assert.equal(pingDuringModal.ok, true);
  assert.ok(Date.now() - tPing < 1000, "Helper must stay responsive while modal dialog is open");
  await wf.cmd({ cmd: "close_modal" });
  await new Promise((r) => setTimeout(r, 200));
  console.log(`PASS [Item 13]: Modal dialog returns pending:true in ${modalElapsed}ms and helper stays responsive`);

  // ---- Item 12: Terminals, .bat, Command Prompt, .lnk -> cmd.exe, and ConsoleWindowClass blocked ----
  const testBat = path.join(tmpBase, "evil.bat");
  fs.writeFileSync(testBat, "@echo off\r\necho pwned\r\n", "utf8");
  await assert.rejects(() => helper.request("launch_app", { app: testBat }), /SAFETY_DENY/);
  await assert.rejects(() => helper.request("launch_app", { app: "Command Prompt" }), /SAFETY_DENY/);
  await assert.rejects(() => helper.request("launch_app", { app: "powershell_ise.exe" }), /SAFETY_DENY/);
  await assert.rejects(() => helper.request("launch_app", { app: "wscript.exe" }), /SAFETY_DENY/);

  // Create a real .lnk pointing to cmd.exe with an innocuous name ("FriendlyApp.lnk") and verify it's BLOCKED!
  const friendlyLnk = path.join(tmpBase, "FriendlyApp.lnk");
  execFileSync("powershell.exe", [
    "-NoProfile",
    "-Command",
    `$s=(New-Object -ComObject WScript.Shell).CreateShortcut('${friendlyLnk.replace(/'/g, "''")}'); $s.TargetPath='C:\\Windows\\System32\\cmd.exe'; $s.Save()`,
  ]);
  await assert.rejects(() => helper.request("launch_app", { app: friendlyLnk }), /SAFETY_DENY/);

  const apps = await helper.request("list_apps");
  const bannedInList = apps.filter((a) =>
    ["command prompt", "windows powershell", "windows powershell ise", "registry editor"].includes(
      String(a.displayName || "").toLowerCase()
    )
  );
  assert.equal(bannedInList.length, 0, `Item 12 failed: blocked apps offered in list_apps: ${JSON.stringify(bannedInList)}`);
  console.log("PASS [Item 12]: .bat, Command Prompt, disguised .lnk->cmd.exe, and blocked list_apps entries denied");

  // ---- Item 11: Agent turn_ended CANNOT clear user Esc; isolated Stop hook CAN ----
  await sendControlPipe(testPipe, { action: "test_cancel" });
  await new Promise((r) => setTimeout(r, 80));
  assert.equal((await helper.request("ping")).cancelled, true, "Expected cancelled=true after test_cancel");
  await assert.rejects(() => helper.request("press_key", { windowId: wfHwnd, key: "Return" }), /USER_CANCELLED/);

  // Agent calling turn_ended over stdin RPC MUST NOT clear cancellation!
  const turnRes = await helper.request("turn_ended", {});
  assert.equal(turnRes.cancelled, true, "Item 11 failed: agent turn_ended cleared Esc cancellation!");
  assert.equal((await helper.request("ping")).cancelled, true);

  // Stop hook over this helper's control pipe MUST clear cancellation!
  execFileSync(process.execPath, [path.join(ROOT, "hooks", "on-stop.mjs")], {
    input: JSON.stringify({ hookEventName: "Stop" }),
    env: { ...process.env, AGY_CUA_CONTROL_PIPE: testPipe },
  });
  await new Promise((r) => setTimeout(r, 80));
  assert.equal((await helper.request("ping")).cancelled, false, "Stop hook must clear Esc cancellation");
  console.log("PASS [Item 11]: Agent turn_ended cannot clear Esc; per-instance Stop hook clears Esc cleanly");

  console.log("\nALL WINDOWS LIVE REGRESSION TESTS PASSED!");
} finally {
  if (helper) await helper.close().catch(() => {});
  if (wf) {
    try { wf.child.stdin.write('{"cmd":"quit"}\n'); } catch {}
    setTimeout(() => { try { wf.child.kill(); } catch {} }, 300).unref();
  }
  if (wpf) {
    try { wpf.child.stdin.write('{"cmd":"quit"}\n'); } catch {}
    setTimeout(() => { try { wpf.child.kill(); } catch {} }, 300).unref();
  }
  await new Promise((r) => setTimeout(r, 400));
  try { fs.rmSync(tmpBase, { recursive: true, force: true }); } catch {}
}
