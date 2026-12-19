using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Automation;

namespace WinCuaHelper;

internal sealed class IndexedElement
{
    public required int Index { get; init; }
    public required AutomationElement Element { get; init; }
    public required Rect Bounds { get; init; }
    public required string ControlType { get; init; }
    public required string Name { get; init; }
    public required List<string> Actions { get; init; }
    public required IntPtr SourceWindow { get; init; }
}

internal sealed class UiaEngine
{
    private const int MaxNodes = 450;
    private const int MaxDepth = 14;
    private const int MaxDocumentTextLen = 4000;
    private const int TimeoutMs = 4500;

    private readonly ConcurrentDictionary<long, Dictionary<int, IndexedElement>> _elementCache = new();

    public AccessibilityStateDto CaptureTree(IntPtr targetWindow)
    {
        SafetyGuard.EnsureWindowAllowed(targetWindow);

        var indexMap = new Dictionary<int, IndexedElement>();
        var treeLines = new StringBuilder();
        var selectedElements = new List<string>();
        string? focusedLine = null;
        string? selectedText = null;
        string? documentText = null;
        int nextIndex = 1;
        bool truncated = false;

        var sw = Stopwatch.StartNew();

        var cacheRequest = new CacheRequest
        {
            TreeScope = TreeScope.Element,
            TreeFilter = Automation.ControlViewCondition
        };
        cacheRequest.Add(AutomationElement.ControlTypeProperty);
        cacheRequest.Add(AutomationElement.NameProperty);
        cacheRequest.Add(AutomationElement.AutomationIdProperty);
        cacheRequest.Add(AutomationElement.BoundingRectangleProperty);
        cacheRequest.Add(AutomationElement.IsEnabledProperty);
        cacheRequest.Add(AutomationElement.IsOffscreenProperty);
        cacheRequest.Add(AutomationElement.HasKeyboardFocusProperty);
        cacheRequest.Add(AutomationElement.IsKeyboardFocusableProperty);
        cacheRequest.Add(AutomationElement.IsInvokePatternAvailableProperty);
        cacheRequest.Add(AutomationElement.IsValuePatternAvailableProperty);
        cacheRequest.Add(AutomationElement.IsTogglePatternAvailableProperty);
        cacheRequest.Add(AutomationElement.IsExpandCollapsePatternAvailableProperty);
        cacheRequest.Add(AutomationElement.IsSelectionItemPatternAvailableProperty);
        cacheRequest.Add(AutomationElement.IsScrollPatternAvailableProperty);
        cacheRequest.Add(AutomationElement.IsTextPatternAvailableProperty);
        cacheRequest.Add(ValuePattern.Pattern);
        cacheRequest.Add(ValuePattern.ValueProperty);
        cacheRequest.Add(ValuePattern.IsReadOnlyProperty);
        cacheRequest.Add(TogglePattern.Pattern);
        cacheRequest.Add(TogglePattern.ToggleStateProperty);
        cacheRequest.Add(ExpandCollapsePattern.Pattern);
        cacheRequest.Add(ExpandCollapsePattern.ExpandCollapseStateProperty);
        cacheRequest.Add(SelectionItemPattern.Pattern);
        cacheRequest.Add(SelectionItemPattern.IsSelectedProperty);

        var windowsToInspect = new List<(IntPtr Hwnd, string Label)> { (targetWindow, "") };
        foreach (IntPtr popup in WindowDiscovery.ListOwnedPopupsAndDialogs(targetWindow).Take(3))
        {
            string title = NativeMethods.GetWindowTitle(popup);
            string cls = NativeMethods.GetWindowClass(popup);
            windowsToInspect.Add((popup, string.IsNullOrWhiteSpace(title) ? $"Popup({cls})" : $"Dialog \"{title}\""));
        }

        using (cacheRequest.Activate())
        {
            foreach (var (hwnd, label) in windowsToInspect)
            {
                if (sw.ElapsedMilliseconds > TimeoutMs || nextIndex > MaxNodes)
                {
                    truncated = true;
                    break;
                }

                AutomationElement? root;
                try
                {
                    root = AutomationElement.FromHandle(hwnd);
                }
                catch
                {
                    continue;
                }
                if (root == null) continue;

                if (!string.IsNullOrEmpty(label))
                {
                    treeLines.AppendLine($"--- {label} (windowId={hwnd.ToInt64()}) ---");
                }

                Walk(root, hwnd, 0);
            }
        }

        // Also try querying global focused element if it belongs to this window or its PID
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused != null)
            {
                NativeMethods.GetWindowThreadProcessId(targetWindow, out uint targetPid);
                bool belongsToTarget = focused.Current.ProcessId == (int)targetPid;
                if (!belongsToTarget)
                {
                    // UWP / ApplicationFrameHost hosts child UIA trees in a child app process
                    IntPtr focusedHwnd = new(focused.Current.NativeWindowHandle);
                    if (focusedHwnd != IntPtr.Zero)
                    {
                        IntPtr anc = NativeMethods.GetAncestor(focusedHwnd, NativeMethods.GA_ROOT);
                        if (anc == targetWindow) belongsToTarget = true;
                    }
                    else
                    {
                        var cur = focused;
                        for (int hops = 0; hops < 12 && cur != null; hops++)
                        {
                            try
                            {
                                if (cur.Current.NativeWindowHandle == targetWindow.ToInt32())
                                {
                                    belongsToTarget = true;
                                    break;
                                }
                                cur = TreeWalker.ControlViewWalker.GetParent(cur);
                            }
                            catch { break; }
                        }
                    }
                }

                if (belongsToTarget)
                {
                    if (focusedLine == null)
                    {
                        string ct = ShortControlType(focused.Current.ControlType);
                        string nm = Clean(focused.Current.Name, 80);
                        focusedLine = $"{ct} \"{nm}\" (focused)";
                    }

                    if (selectedText == null && focused.TryGetCurrentPattern(TextPattern.Pattern, out object? tpObj) && tpObj is TextPattern tp)
                    {
                        var sel = tp.GetSelection();
                        if (sel is { Length: > 0 })
                        {
                            string s = sel[0].GetText(500);
                            if (!string.IsNullOrEmpty(s)) selectedText = s;
                        }
                        if (documentText == null)
                        {
                            string doc = tp.DocumentRange.GetText(MaxDocumentTextLen);
                            if (!string.IsNullOrEmpty(doc)) documentText = doc;
                        }
                    }
                    else if (documentText == null && focused.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
                    {
                        string v = vp.Current.Value ?? "";
                        if (!string.IsNullOrEmpty(v))
                        {
                            documentText = v.Length > MaxDocumentTextLen ? v[..MaxDocumentTextLen] + "..." : v;
                        }
                    }
                }
            }
        }
        catch { }

        _elementCache[targetWindow.ToInt64()] = indexMap;

        return new AccessibilityStateDto
        {
            Tree = treeLines.ToString().TrimEnd(),
            FocusedElement = focusedLine,
            SelectedText = selectedText,
            SelectedElements = selectedElements.Count > 0 ? selectedElements : null,
            DocumentText = documentText,
            ElementCount = indexMap.Count,
            Truncated = truncated
        };

        void Walk(AutomationElement el, IntPtr sourceWindow, int depth)
        {
            if (depth > MaxDepth || nextIndex > MaxNodes || sw.ElapsedMilliseconds > TimeoutMs)
            {
                truncated = true;
                return;
            }

            AutomationElement.AutomationElementInformation info;
            try
            {
                info = el.Cached;
            }
            catch
            {
                return;
            }

            bool isOffscreen = false;
            try { isOffscreen = info.IsOffscreen; } catch { }

            Rect bounds = Rect.Empty;
            try { bounds = info.BoundingRectangle; } catch { }
            bool hasValidBounds = !bounds.IsEmpty && !double.IsInfinity(bounds.Width) && !double.IsInfinity(bounds.Height) && bounds.Width >= 1 && bounds.Height >= 1;

            string controlType = ShortControlType(info.ControlType);
            bool isStructural = controlType is "Window" or "Pane" or "Group" or "Custom" or "List" or "Tab" or "MenuBar" or "Menu" or "ToolBar" or "Document" or "Table" or "Tree";

            if (isOffscreen && depth > 0 && !isStructural) return;
            if (!hasValidBounds && depth > 0 && !isStructural) return;
            string name = Clean(info.Name, 100);
            string autoId = Clean(info.AutomationId, 48);
            bool isEnabled = true;
            bool hasFocus = false;
            bool isFocusable = false;
            try { isEnabled = info.IsEnabled; } catch { }
            try { hasFocus = info.HasKeyboardFocus; } catch { }
            try { isFocusable = info.IsKeyboardFocusable; } catch { }

            var actions = new List<string>();
            var attrs = new List<string>();
            string? valueStr = null;

            bool canInvoke = GetCachedBool(el, AutomationElement.IsInvokePatternAvailableProperty);
            bool canValue = GetCachedBool(el, AutomationElement.IsValuePatternAvailableProperty);
            bool canToggle = GetCachedBool(el, AutomationElement.IsTogglePatternAvailableProperty);
            bool canExpand = GetCachedBool(el, AutomationElement.IsExpandCollapsePatternAvailableProperty);
            bool canSelect = GetCachedBool(el, AutomationElement.IsSelectionItemPatternAvailableProperty);
            bool canScroll = GetCachedBool(el, AutomationElement.IsScrollPatternAvailableProperty);
            bool canText = GetCachedBool(el, AutomationElement.IsTextPatternAvailableProperty);

            if (canInvoke) actions.Add("Invoke");
            if (canToggle)
            {
                actions.Add("Toggle");
                if (el.TryGetCachedPattern(TogglePattern.Pattern, out object? p) && p is TogglePattern tp)
                {
                    attrs.Add($"toggle={tp.Cached.ToggleState}");
                }
            }
            if (canExpand)
            {
                if (el.TryGetCachedPattern(ExpandCollapsePattern.Pattern, out object? p) && p is ExpandCollapsePattern ep)
                {
                    var st = ep.Cached.ExpandCollapseState;
                    if (st != ExpandCollapseState.LeafNode)
                    {
                        attrs.Add(st == ExpandCollapseState.Expanded ? "expanded" : "collapsed");
                        actions.Add(st == ExpandCollapseState.Expanded ? "Collapse" : "Expand");
                    }
                }
            }
            if (canSelect)
            {
                actions.Add("Select");
                if (el.TryGetCachedPattern(SelectionItemPattern.Pattern, out object? p) && p is SelectionItemPattern sp)
                {
                    if (sp.Cached.IsSelected) attrs.Add("selected");
                }
            }
            if (canScroll)
            {
                actions.Add("Scroll Up");
                actions.Add("Scroll Down");
            }
            if (canValue)
            {
                if (el.TryGetCachedPattern(ValuePattern.Pattern, out object? p) && p is ValuePattern vp)
                {
                    bool ro = false;
                    try { ro = vp.Cached.IsReadOnly; } catch { }
                    if (!ro) attrs.Add("editable");
                    try
                    {
                        string? rawVal = vp.Cached.Value;
                        if (!string.IsNullOrEmpty(rawVal))
                        {
                            valueStr = Clean(rawVal, 120);
                        }
                    }
                    catch { }
                }
            }
            if (canText && (controlType == "Document" || controlType == "Edit"))
            {
                if (!attrs.Contains("editable")) attrs.Add("editable");
                if (documentText == null)
                {
                    try
                    {
                        if (el.TryGetCurrentPattern(TextPattern.Pattern, out object? tpObj) && tpObj is TextPattern tp)
                        {
                            string doc = tp.DocumentRange.GetText(MaxDocumentTextLen);
                            if (!string.IsNullOrEmpty(doc)) documentText = doc;
                            var sel = tp.GetSelection();
                            if (selectedText == null && sel is { Length: > 0 })
                            {
                                string s = sel[0].GetText(500);
                                if (!string.IsNullOrEmpty(s)) selectedText = s;
                            }
                        }
                    }
                    catch { }
                }
            }

            if (!isEnabled) attrs.Add("disabled");
            if (hasFocus) attrs.Add("focused");

            bool isContainer = controlType is "Pane" or "Group" or "Custom" or "ToolBar" or "Header" or "ScrollBar" or "TitleBar";
            bool isMeaningful =
                depth == 0 ||
                (hasValidBounds && !isOffscreen && (
                    actions.Count > 0 ||
                    hasFocus ||
                    isFocusable ||
                    !string.IsNullOrEmpty(valueStr) ||
                    (!isContainer && !string.IsNullOrEmpty(name))));

            int nextDepth = depth;
            if (isMeaningful)
            {
                int idx = nextIndex++;
                indexMap[idx] = new IndexedElement
                {
                    Index = idx,
                    Element = el,
                    Bounds = bounds,
                    ControlType = controlType,
                    Name = name,
                    Actions = actions,
                    SourceWindow = sourceWindow
                };

                var line = new StringBuilder();
                line.Append(' ', depth * 2);
                line.Append('[').Append(idx).Append("] ").Append(controlType);
                if (!string.IsNullOrEmpty(name))
                {
                    line.Append(" \"").Append(name).Append('"');
                }
                else if (!string.IsNullOrEmpty(autoId))
                {
                    line.Append(" #").Append(autoId);
                }

                if (attrs.Count > 0)
                {
                    line.Append(" (").Append(string.Join(", ", attrs)).Append(')');
                }
                if (valueStr != null)
                {
                    line.Append(" value=\"").Append(valueStr).Append('"');
                }
                if (actions.Count > 0)
                {
                    line.Append(" actions=[").Append(string.Join(", ", actions)).Append(']');
                }

                string formatted = line.ToString();
                treeLines.AppendLine(formatted);

                if (hasFocus) focusedLine = formatted.TrimStart();
                if (attrs.Contains("selected")) selectedElements.Add(formatted.TrimStart());

                nextDepth = depth + 1;
            }

            // Walk children using cached TreeWalker
            AutomationElement? child = null;
            try
            {
                child = TreeWalker.ControlViewWalker.GetFirstChild(el, cacheRequest);
            }
            catch
            {
                return;
            }

            int siblingCount = 0;
            while (child != null)
            {
                if (++siblingCount > 120 || nextIndex > MaxNodes || sw.ElapsedMilliseconds > TimeoutMs)
                {
                    truncated = true;
                    break;
                }

                Walk(child, sourceWindow, nextDepth);

                try
                {
                    child = TreeWalker.ControlViewWalker.GetNextSibling(child, cacheRequest);
                }
                catch
                {
                    break;
                }
            }
        }
    }

    public IndexedElement GetIndexedElement(long windowId, int elementIndex)
    {
        if (!_elementCache.TryGetValue(windowId, out var map) || !map.TryGetValue(elementIndex, out var entry))
        {
            throw new InvalidOperationException(
                $"Element index {elementIndex} is not in the latest cached accessibility tree for window {windowId}. Call get_window_state with include_text=true first.");
        }
        return entry;
    }

    public (int ScreenX, int ScreenY, IntPtr SourceWindow) GetElementClickPoint(long windowId, int elementIndex)
    {
        var entry = GetIndexedElement(windowId, elementIndex);
        SafetyGuard.EnsureWindowAllowed(entry.SourceWindow);

        // Try scrolling into view if supported
        try
        {
            if (entry.Element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out object? sipObj) && sipObj is ScrollItemPattern sip)
            {
                sip.ScrollIntoView();
                Thread.Sleep(60);
            }
        }
        catch { }

        // Prefer live clickable point or live bounding rectangle
        try
        {
            if (entry.Element.TryGetClickablePoint(out System.Windows.Point pt) && !double.IsNaN(pt.X) && !double.IsNaN(pt.Y))
            {
                return ((int)Math.Round(pt.X), (int)Math.Round(pt.Y), entry.SourceWindow);
            }
        }
        catch { }

        Rect bounds = entry.Bounds;
        try
        {
            Rect live = entry.Element.Current.BoundingRectangle;
            if (!live.IsEmpty && !double.IsInfinity(live.Width) && live.Width > 0 && live.Height > 0)
            {
                bounds = live;
            }
        }
        catch { }

        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
        {
            throw new InvalidOperationException($"Element [{elementIndex}] has no valid on-screen bounding rectangle.");
        }

        int cx = (int)Math.Round(bounds.Left + bounds.Width / 2.0);
        int cy = (int)Math.Round(bounds.Top + bounds.Height / 2.0);
        return (cx, cy, entry.SourceWindow);
    }

    public bool TryBackgroundClickElement(long windowId, int elementIndex, out string methodUsed)
    {
        methodUsed = "";
        var entry = GetIndexedElement(windowId, elementIndex);
        SafetyGuard.EnsureWindowAllowed(entry.SourceWindow);

        // Try element itself, then up to 2 ancestor controls (e.g. Text span inside a WebView2/WPF Button)
        AutomationElement? candidate = entry.Element;
        for (int hop = 0; hop < 3 && candidate != null; hop++)
        {
            try
            {
                if (candidate.TryGetCurrentPattern(InvokePattern.Pattern, out object? invObj) && invObj is InvokePattern inv)
                {
                    inv.Invoke();
                    Thread.Sleep(60);
                    methodUsed = hop == 0 ? "uia:Invoke" : "uia:ParentInvoke";
                    return true;
                }
                if (candidate.TryGetCurrentPattern(TogglePattern.Pattern, out object? togObj) && togObj is TogglePattern tog)
                {
                    tog.Toggle();
                    Thread.Sleep(60);
                    methodUsed = hop == 0 ? "uia:Toggle" : "uia:ParentToggle";
                    return true;
                }
                if (candidate.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selObj) && selObj is SelectionItemPattern sel)
                {
                    sel.Select();
                    Thread.Sleep(60);
                    methodUsed = hop == 0 ? "uia:Select" : "uia:ParentSelect";
                    return true;
                }
                if (candidate.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object? expObj) && expObj is ExpandCollapsePattern exp)
                {
                    var st = exp.Current.ExpandCollapseState;
                    if (st == ExpandCollapseState.Collapsed)
                    {
                        exp.Expand();
                        Thread.Sleep(80);
                        methodUsed = "uia:Expand";
                        return true;
                    }
                    if (st == ExpandCollapseState.Expanded)
                    {
                        exp.Collapse();
                        Thread.Sleep(80);
                        methodUsed = "uia:Collapse";
                        return true;
                    }
                }
                candidate = TreeWalker.ControlViewWalker.GetParent(candidate);
            }
            catch
            {
                break;
            }
        }

        return false;
    }

    public int? FindInteractiveElementAtPoint(long windowId, int screenX, int screenY)
    {
        if (!_elementCache.TryGetValue(windowId, out var map)) return null;

        // Pick the smallest (most specific) cached interactive element containing (screenX, screenY)
        int? bestIndex = null;
        double bestArea = double.MaxValue;

        foreach (var kv in map)
        {
            var e = kv.Value;
            if (e.Index == 1 || e.Actions.Count == 0) continue;
            var r = e.Bounds;
            if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) continue;
            if (screenX >= r.Left && screenX <= r.Right && screenY >= r.Top && screenY <= r.Bottom)
            {
                double area = r.Width * r.Height;
                if (area < bestArea)
                {
                    bestArea = area;
                    bestIndex = e.Index;
                }
            }
        }

        return bestIndex;
    }

    public bool TryBackgroundScrollElement(long windowId, int elementIndex, int scrollX, int scrollY)
    {
        var entry = GetIndexedElement(windowId, elementIndex);
        SafetyGuard.EnsureWindowAllowed(entry.SourceWindow);

        try
        {
            if (entry.Element.TryGetCurrentPattern(ScrollPattern.Pattern, out object? spObj) && spObj is ScrollPattern sp)
            {
                ScrollAmount h = scrollX > 0 ? ScrollAmount.SmallIncrement : (scrollX < 0 ? ScrollAmount.SmallDecrement : ScrollAmount.NoAmount);
                ScrollAmount v = scrollY > 0 ? ScrollAmount.SmallIncrement : (scrollY < 0 ? ScrollAmount.SmallDecrement : ScrollAmount.NoAmount);
                sp.Scroll(h, v);
                Thread.Sleep(60);
                return true;
            }
        }
        catch { }
        return false;
    }

    public bool TryAppendValue(long windowId, int elementIndex, string text)
    {
        var entry = GetIndexedElement(windowId, elementIndex);
        SafetyGuard.EnsureWindowAllowed(entry.SourceWindow);

        try
        {
            if (entry.Element.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
            {
                if (!vp.Current.IsReadOnly)
                {
                    string existing = vp.Current.Value ?? "";
                    vp.SetValue(existing + text);
                    Thread.Sleep(50);
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    public bool TrySetValue(long windowId, int elementIndex, string value)
    {
        var entry = GetIndexedElement(windowId, elementIndex);
        SafetyGuard.EnsureWindowAllowed(entry.SourceWindow);

        try
        {
            if (entry.Element.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
            {
                if (!vp.Current.IsReadOnly)
                {
                    vp.SetValue(value);
                    Thread.Sleep(80);
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    public void PerformSecondaryAction(long windowId, int elementIndex, string action)
    {
        var entry = GetIndexedElement(windowId, elementIndex);
        SafetyGuard.EnsureWindowAllowed(entry.SourceWindow);

        string act = action.Trim().ToLowerInvariant();
        var el = entry.Element;

        switch (act)
        {
            case "invoke":
            case "press":
            case "click":
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object? invObj) && invObj is InvokePattern inv)
                {
                    inv.Invoke();
                    Thread.Sleep(100);
                    return;
                }
                throw new InvalidOperationException($"Element [{elementIndex}] does not support Invoke.");

            case "toggle":
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object? togObj) && togObj is TogglePattern tog)
                {
                    tog.Toggle();
                    Thread.Sleep(100);
                    return;
                }
                throw new InvalidOperationException($"Element [{elementIndex}] does not support Toggle.");

            case "expand":
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object? expObj) && expObj is ExpandCollapsePattern exp)
                {
                    exp.Expand();
                    Thread.Sleep(120);
                    return;
                }
                throw new InvalidOperationException($"Element [{elementIndex}] does not support Expand.");

            case "collapse":
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object? colObj) && colObj is ExpandCollapsePattern col)
                {
                    col.Collapse();
                    Thread.Sleep(100);
                    return;
                }
                throw new InvalidOperationException($"Element [{elementIndex}] does not support Collapse.");

            case "select":
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selObj) && selObj is SelectionItemPattern sel)
                {
                    sel.Select();
                    Thread.Sleep(100);
                    return;
                }
                throw new InvalidOperationException($"Element [{elementIndex}] does not support Select.");

            case "scroll up":
                ScrollPatternAction(el, elementIndex, ScrollAmount.NoAmount, ScrollAmount.SmallDecrement);
                return;
            case "scroll down":
                ScrollPatternAction(el, elementIndex, ScrollAmount.NoAmount, ScrollAmount.SmallIncrement);
                return;
            case "scroll left":
                ScrollPatternAction(el, elementIndex, ScrollAmount.SmallDecrement, ScrollAmount.NoAmount);
                return;
            case "scroll right":
                ScrollPatternAction(el, elementIndex, ScrollAmount.SmallIncrement, ScrollAmount.NoAmount);
                return;
            case "page up":
                ScrollPatternAction(el, elementIndex, ScrollAmount.NoAmount, ScrollAmount.LargeDecrement);
                return;
            case "page down":
                ScrollPatternAction(el, elementIndex, ScrollAmount.NoAmount, ScrollAmount.LargeIncrement);
                return;

            case "focus":
                el.SetFocus();
                Thread.Sleep(60);
                return;

            case "raise":
                WindowDiscovery.ActivateWindow(entry.SourceWindow);
                return;

            default:
                throw new InvalidOperationException($"Unsupported secondary action '{action}'. Supported: Invoke, Toggle, Expand, Collapse, Select, Scroll Up/Down/Left/Right, Page Up/Down, Focus, Raise.");
        }
    }

    private static void ScrollPatternAction(AutomationElement el, int idx, ScrollAmount horizontal, ScrollAmount vertical)
    {
        if (el.TryGetCurrentPattern(ScrollPattern.Pattern, out object? obj) && obj is ScrollPattern sp)
        {
            sp.Scroll(horizontal, vertical);
            Thread.Sleep(100);
            return;
        }
        throw new InvalidOperationException($"Element [{idx}] does not support Scroll.");
    }

    private static bool GetCachedBool(AutomationElement el, AutomationProperty prop)
    {
        try
        {
            object? val = el.GetCachedPropertyValue(prop, true);
            return val is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    private static string ShortControlType(ControlType? ct)
    {
        if (ct == null) return "Control";
        string name = ct.ProgrammaticName ?? "Control";
        const string prefix = "ControlType.";
        return name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : name;
    }

    private static string Clean(string? s, int maxLen)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        string single = s.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ").Replace("\t", " ").Trim();
        return single.Length > maxLen ? single[..maxLen] + "..." : single;
    }
}
