using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Automation;

namespace WinCuaHelper;

internal enum PatternCallStatus
{
    Completed,
    PendingTimeout,
    Failed
}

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
    private const int PatternTimeoutMs = 3000;

    private readonly ConcurrentDictionary<long, Dictionary<int, IndexedElement>> _elementCache = new();
    private readonly ConcurrentDictionary<long, AutomationElement> _lastTargetElement = new();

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
            if (focused != null && ElementBelongsToWindow(focused, targetWindow))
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

    public void RememberClickedElement(long windowId, int elementIndex)
    {
        if (_elementCache.TryGetValue(windowId, out var map) && map.TryGetValue(elementIndex, out var entry))
        {
            _lastTargetElement[windowId] = entry.Element;
        }
    }

    public void RememberClickedElementAtPoint(long windowId, IntPtr rootWindow, int screenX, int screenY)
    {
        AutomationElement? best = null;
        double bestArea = double.MaxValue;

        if (_elementCache.TryGetValue(windowId, out var map))
        {
            foreach (var kv in map)
            {
                var e = kv.Value;
                if (e.Index == 1) continue;
                if (!TryGetLiveVisibleBounds(e.Element, out Rect r)) continue;
                if (screenX >= r.Left && screenX <= r.Right && screenY >= r.Top && screenY <= r.Bottom)
                {
                    double area = r.Width * r.Height;
                    if (area < bestArea)
                    {
                        bestArea = area;
                        best = e.Element;
                    }
                }
            }
        }

        if (best == null)
        {
            // Fallback: inspect live Edit/Document descendants (helpful for WPF before getAXState is called)
            try
            {
                var root = AutomationElement.FromHandle(rootWindow);
                if (root != null)
                {
                    var cond = new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                    var edits = root.FindAll(TreeScope.Descendants, cond);
                    for (int i = 0; i < edits.Count; i++)
                    {
                        var el = edits[i];
                        if (!TryGetLiveVisibleBounds(el, out Rect r)) continue;
                        if (screenX >= r.Left && screenX <= r.Right && screenY >= r.Top && screenY <= r.Bottom)
                        {
                            double area = r.Width * r.Height;
                            if (area < bestArea)
                            {
                                bestArea = area;
                                best = el;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        if (best != null)
        {
            _lastTargetElement[windowId] = best;
        }
    }

    public (int ScreenX, int ScreenY, IntPtr SourceWindow) GetElementClickPoint(long windowId, int elementIndex)
    {
        var entry = GetIndexedElement(windowId, elementIndex);
        SafetyGuard.EnsureWindowAllowed(entry.SourceWindow);

        // Try scrolling into view if supported (with modal/hang timeout)
        try
        {
            if (entry.Element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out object? sipObj) && sipObj is ScrollItemPattern sip)
            {
                RunPatternWithTimeout(() => sip.ScrollIntoView(), out _, 1500);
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

    // Items 2, 5, 13 fix:
    // - Never run click patterns on Edit/Document elements (they need a normal mouse click to focus/position caret).
    // - On ancestor hops (hop > 0), ONLY try InvokePattern (never ExpandCollapse/Toggle/Select!).
    // - Run pattern calls on a worker thread with 3s timeout so modal dialogs never deadlock the helper.
    // - Return nearest native HWND so background key/Delete routing targets the selected control.
    public bool TryBackgroundClickElement(
        long windowId,
        int elementIndex,
        out string methodUsed,
        out bool pending,
        out IntPtr elementHwnd)
    {
        methodUsed = "";
        pending = false;
        elementHwnd = IntPtr.Zero;

        var entry = GetIndexedElement(windowId, elementIndex);
        SafetyGuard.EnsureWindowAllowed(entry.SourceWindow);
        _lastTargetElement[windowId] = entry.Element;

        // Item 5: Edit and Document controls must receive normal clicks, never ancestor/pattern actions.
        if (entry.ControlType is "Edit" or "Document")
        {
            return false;
        }

        elementHwnd = FindNearestNativeHwnd(entry.Element, entry.SourceWindow);

        AutomationElement? candidate = entry.Element;
        for (int hop = 0; hop < 3 && candidate != null; hop++)
        {
            try
            {
                if (candidate.TryGetCurrentPattern(InvokePattern.Pattern, out object? invObj) && invObj is InvokePattern inv)
                {
                    var st = RunPatternWithTimeout(() => inv.Invoke(), out _, PatternTimeoutMs);
                    if (st == PatternCallStatus.PendingTimeout)
                    {
                        pending = true;
                        methodUsed = hop == 0 ? "uia:Invoke" : "uia:ParentInvoke";
                        return true;
                    }
                    if (st == PatternCallStatus.Completed)
                    {
                        Thread.Sleep(60);
                        methodUsed = hop == 0 ? "uia:Invoke" : "uia:ParentInvoke";
                        return true;
                    }
                }

                // Item 5: On ancestors (hop > 0), ONLY try InvokePattern — never Toggle/Select/ExpandCollapse!
                if (hop == 0)
                {
                    if (candidate.TryGetCurrentPattern(TogglePattern.Pattern, out object? togObj) && togObj is TogglePattern tog)
                    {
                        var st = RunPatternWithTimeout(() => tog.Toggle(), out _, PatternTimeoutMs);
                        if (st == PatternCallStatus.PendingTimeout)
                        {
                            pending = true;
                            methodUsed = "uia:Toggle";
                            return true;
                        }
                        if (st == PatternCallStatus.Completed)
                        {
                            Thread.Sleep(60);
                            methodUsed = "uia:Toggle";
                            return true;
                        }
                    }

                    if (candidate.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selObj) && selObj is SelectionItemPattern sel)
                    {
                        var st = RunPatternWithTimeout(() => sel.Select(), out _, PatternTimeoutMs);
                        if (st == PatternCallStatus.PendingTimeout)
                        {
                            pending = true;
                            methodUsed = "uia:Select";
                            return true;
                        }
                        if (st == PatternCallStatus.Completed)
                        {
                            Thread.Sleep(60);
                            methodUsed = "uia:Select";
                            return true;
                        }
                    }

                    if (candidate.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object? expObj) && expObj is ExpandCollapsePattern exp)
                    {
                        var curState = exp.Current.ExpandCollapseState;
                        if (curState == ExpandCollapseState.Collapsed)
                        {
                            var st = RunPatternWithTimeout(() => exp.Expand(), out _, PatternTimeoutMs);
                            if (st == PatternCallStatus.PendingTimeout)
                            {
                                pending = true;
                                methodUsed = "uia:Expand";
                                return true;
                            }
                            if (st == PatternCallStatus.Completed)
                            {
                                Thread.Sleep(80);
                                methodUsed = "uia:Expand";
                                return true;
                            }
                        }
                        else if (curState == ExpandCollapseState.Expanded)
                        {
                            var st = RunPatternWithTimeout(() => exp.Collapse(), out _, PatternTimeoutMs);
                            if (st == PatternCallStatus.PendingTimeout)
                            {
                                pending = true;
                                methodUsed = "uia:Collapse";
                                return true;
                            }
                            if (st == PatternCallStatus.Completed)
                            {
                                Thread.Sleep(80);
                                methodUsed = "uia:Collapse";
                                return true;
                            }
                        }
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

    // Item 4 fix: ALWAYS verify live BoundingRectangle before matching a cached element!
    public int? FindInteractiveElementAtPoint(long windowId, int screenX, int screenY)
    {
        if (!_elementCache.TryGetValue(windowId, out var map)) return null;

        int? bestIndex = null;
        double bestArea = double.MaxValue;

        foreach (var kv in map)
        {
            var e = kv.Value;
            if (e.Index == 1 || e.Actions.Count == 0) continue;
            if (e.ControlType is "Edit" or "Document") continue;

            // Only trust the cached element if its LIVE BoundingRectangle contains (screenX, screenY)
            if (!TryGetLiveVisibleBounds(e.Element, out Rect r)) continue;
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

    // Medium fix: honor scroll magnitude proportionally instead of moving only 1 small step!
    public bool TryBackgroundScrollElement(long windowId, int elementIndex, int scrollX, int scrollY, out bool pending)
    {
        pending = false;
        var entry = GetIndexedElement(windowId, elementIndex);
        SafetyGuard.EnsureWindowAllowed(entry.SourceWindow);

        try
        {
            if (!entry.Element.TryGetCurrentPattern(ScrollPattern.Pattern, out object? spObj) || spObj is not ScrollPattern sp)
            {
                return false;
            }

            bool wantV = scrollY != 0;
            bool wantH = scrollX != 0;
            if (wantV && !sp.Current.VerticallyScrollable && !wantH) return false;
            if (wantH && !sp.Current.HorizontallyScrollable && !wantV) return false;

            var sw = Stopwatch.StartNew();
            bool movedAny = false;

            if (wantV && sp.Current.VerticallyScrollable)
            {
                ScrollAmount vAmt = scrollY > 0 ? ScrollAmount.SmallIncrement : ScrollAmount.SmallDecrement;
                // 120 units = 1 wheel notch (~3 small lines on standard Windows settings)
                int notches = Math.Max(1, (int)Math.Round(Math.Abs(scrollY) / 120.0));
                int steps = Math.Clamp(Math.Abs(scrollY) < 120 ? 1 : notches * 3, 1, 150);

                for (int i = 0; i < steps; i++)
                {
                    if (sw.ElapsedMilliseconds > 2500) break;
                    double beforePct = -1;
                    try { beforePct = sp.Current.VerticalScrollPercent; } catch { }

                    var st = RunPatternWithTimeout(() => sp.Scroll(ScrollAmount.NoAmount, vAmt), out _, PatternTimeoutMs);
                    if (st == PatternCallStatus.PendingTimeout)
                    {
                        pending = true;
                        return true;
                    }
                    if (st == PatternCallStatus.Failed) break;
                    movedAny = true;

                    double afterPct = -1;
                    try { afterPct = sp.Current.VerticalScrollPercent; } catch { }
                    if (beforePct >= 0 && afterPct >= 0 && Math.Abs(afterPct - beforePct) < 0.0001)
                    {
                        break; // Reached top or bottom boundary
                    }
                }
            }

            if (wantH && sp.Current.HorizontallyScrollable)
            {
                ScrollAmount hAmt = scrollX > 0 ? ScrollAmount.SmallIncrement : ScrollAmount.SmallDecrement;
                int notches = Math.Max(1, (int)Math.Round(Math.Abs(scrollX) / 120.0));
                int steps = Math.Clamp(Math.Abs(scrollX) < 120 ? 1 : notches * 3, 1, 150);

                for (int i = 0; i < steps; i++)
                {
                    if (sw.ElapsedMilliseconds > 2500) break;
                    double beforePct = -1;
                    try { beforePct = sp.Current.HorizontalScrollPercent; } catch { }

                    var st = RunPatternWithTimeout(() => sp.Scroll(hAmt, ScrollAmount.NoAmount), out _, PatternTimeoutMs);
                    if (st == PatternCallStatus.PendingTimeout)
                    {
                        pending = true;
                        return true;
                    }
                    if (st == PatternCallStatus.Failed) break;
                    movedAny = true;

                    double afterPct = -1;
                    try { afterPct = sp.Current.HorizontalScrollPercent; } catch { }
                    if (beforePct >= 0 && afterPct >= 0 && Math.Abs(afterPct - beforePct) < 0.0001)
                    {
                        break;
                    }
                }
            }

            if (movedAny)
            {
                Thread.Sleep(50);
                return true;
            }
        }
        catch { }
        return false;
    }

    public bool TrySetValue(long windowId, int elementIndex, string value, out bool pending)
    {
        pending = false;
        var entry = GetIndexedElement(windowId, elementIndex);
        SafetyGuard.EnsureWindowAllowed(entry.SourceWindow);
        _lastTargetElement[windowId] = entry.Element;

        try
        {
            if (entry.Element.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
            {
                if (!vp.Current.IsReadOnly)
                {
                    var st = RunPatternWithTimeout(() => vp.SetValue(value), out _, PatternTimeoutMs);
                    if (st == PatternCallStatus.PendingTimeout)
                    {
                        pending = true;
                        return true;
                    }
                    if (st == PatternCallStatus.Completed)
                    {
                        Thread.Sleep(80);
                        return true;
                    }
                }
            }
        }
        catch { }

        return false;
    }

    // Medium fix: snapshot & fallback for background typing into WPF / HWND-less editable controls
    public bool TryReadActiveEditableText(
        IntPtr rootWindow,
        out AutomationElement? editElement,
        out string? textValue,
        out bool canUseValuePattern,
        out bool isPassword)
    {
        editElement = null;
        textValue = null;
        canUseValuePattern = false;
        isPassword = false;

        AutomationElement? candidate = FindActiveEditableElement(rootWindow);
        if (candidate == null) return false;

        try
        {
            isPassword = candidate.Current.IsPassword;
        }
        catch { }

        editElement = candidate;
        if (isPassword) return true;

        try
        {
            if (candidate.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
            {
                textValue = vp.Current.Value ?? "";
                canUseValuePattern = !vp.Current.IsReadOnly;
                return true;
            }
        }
        catch { }

        try
        {
            if (candidate.TryGetCurrentPattern(TextPattern.Pattern, out object? tpObj) && tpObj is TextPattern tp)
            {
                textValue = tp.DocumentRange.GetText(MaxDocumentTextLen) ?? "";
                canUseValuePattern = false;
                return true;
            }
        }
        catch { }

        return false;
    }

    public static bool TryReadElementText(AutomationElement element, out string? textValue)
    {
        textValue = null;
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
            {
                textValue = vp.Current.Value ?? "";
                return true;
            }
        }
        catch { }

        try
        {
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out object? tpObj) && tpObj is TextPattern tp)
            {
                textValue = tp.DocumentRange.GetText(MaxDocumentTextLen) ?? "";
                return true;
            }
        }
        catch { }

        return false;
    }

    public static bool TryAppendValueToElement(AutomationElement element, string text, out bool pending)
    {
        pending = false;
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
            {
                if (!vp.Current.IsReadOnly)
                {
                    string existing = vp.Current.Value ?? "";
                    var st = RunPatternWithTimeout(() => vp.SetValue(existing + text), out _, PatternTimeoutMs);
                    if (st == PatternCallStatus.PendingTimeout)
                    {
                        pending = true;
                        return true;
                    }
                    if (st == PatternCallStatus.Completed)
                    {
                        Thread.Sleep(50);
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    public bool PerformSecondaryAction(long windowId, int elementIndex, string action)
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
                    return RunRequiredPattern(() => inv.Invoke(), 100);
                }
                throw new InvalidOperationException($"Element [{elementIndex}] does not support Invoke.");

            case "toggle":
                if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object? togObj) && togObj is TogglePattern tog)
                {
                    return RunRequiredPattern(() => tog.Toggle(), 100);
                }
                throw new InvalidOperationException($"Element [{elementIndex}] does not support Toggle.");

            case "expand":
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object? expObj) && expObj is ExpandCollapsePattern exp)
                {
                    return RunRequiredPattern(() => exp.Expand(), 120);
                }
                throw new InvalidOperationException($"Element [{elementIndex}] does not support Expand.");

            case "collapse":
                if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out object? colObj) && colObj is ExpandCollapsePattern col)
                {
                    return RunRequiredPattern(() => col.Collapse(), 100);
                }
                throw new InvalidOperationException($"Element [{elementIndex}] does not support Collapse.");

            case "select":
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selObj) && selObj is SelectionItemPattern sel)
                {
                    return RunRequiredPattern(() => sel.Select(), 100);
                }
                throw new InvalidOperationException($"Element [{elementIndex}] does not support Select.");

            case "scroll up":
                return ScrollPatternAction(el, elementIndex, ScrollAmount.NoAmount, ScrollAmount.SmallDecrement);
            case "scroll down":
                return ScrollPatternAction(el, elementIndex, ScrollAmount.NoAmount, ScrollAmount.SmallIncrement);
            case "scroll left":
                return ScrollPatternAction(el, elementIndex, ScrollAmount.SmallDecrement, ScrollAmount.NoAmount);
            case "scroll right":
                return ScrollPatternAction(el, elementIndex, ScrollAmount.SmallIncrement, ScrollAmount.NoAmount);
            case "page up":
                return ScrollPatternAction(el, elementIndex, ScrollAmount.NoAmount, ScrollAmount.LargeDecrement);
            case "page down":
                return ScrollPatternAction(el, elementIndex, ScrollAmount.NoAmount, ScrollAmount.LargeIncrement);

            case "focus":
                return RunRequiredPattern(() => el.SetFocus(), 60);

            case "raise":
                if (!WindowDiscovery.ActivateWindow(entry.SourceWindow))
                {
                    throw new InvalidOperationException($"ACTIVATION_FAILED: Could not raise window {entry.SourceWindow.ToInt64()} to the foreground.");
                }
                return false;

            default:
                throw new InvalidOperationException($"Unsupported secondary action '{action}'. Supported: Invoke, Toggle, Expand, Collapse, Select, Scroll Up/Down/Left/Right, Page Up/Down, Focus, Raise.");
        }
    }

    private static bool RunRequiredPattern(Action action, int settleMs)
    {
        var st = RunPatternWithTimeout(action, out Exception? err, PatternTimeoutMs);
        if (st == PatternCallStatus.PendingTimeout)
        {
            return true; // pending!
        }
        if (st == PatternCallStatus.Failed && err != null)
        {
            throw err;
        }
        Thread.Sleep(settleMs);
        return false;
    }

    private static bool ScrollPatternAction(AutomationElement el, int idx, ScrollAmount horizontal, ScrollAmount vertical)
    {
        if (el.TryGetCurrentPattern(ScrollPattern.Pattern, out object? obj) && obj is ScrollPattern sp)
        {
            return RunRequiredPattern(() => sp.Scroll(horizontal, vertical), 100);
        }
        throw new InvalidOperationException($"Element [{idx}] does not support Scroll.");
    }

    // Item 13 fix: isolate UIA pattern calls on a dedicated MTA worker thread so modal dialogs never freeze the helper!
    private static PatternCallStatus RunPatternWithTimeout(Action action, out Exception? error, int timeoutMs = PatternTimeoutMs)
    {
        var tcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                action();
                tcs.TrySetResult(null);
            }
            catch (Exception ex)
            {
                tcs.TrySetResult(ex);
            }
        })
        {
            IsBackground = true,
            Name = "WinCuaUiaPattern"
        };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();

        if (!tcs.Task.Wait(timeoutMs))
        {
            error = null;
            return PatternCallStatus.PendingTimeout;
        }

        error = tcs.Task.Result;
        return error == null ? PatternCallStatus.Completed : PatternCallStatus.Failed;
    }

    private AutomationElement? FindActiveEditableElement(IntPtr rootWindow)
    {
        long winId = rootWindow.ToInt64();

        // 1. Check currently focused UIA element if it belongs to this window and is editable
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused != null && ElementBelongsToWindow(focused, rootWindow) && IsEditableElement(focused))
            {
                return focused;
            }
        }
        catch { }

        // 2. Check last clicked/targeted element in this window
        if (_lastTargetElement.TryGetValue(winId, out var lastEl))
        {
            try
            {
                if (IsEditableElement(lastEl) && ElementBelongsToWindow(lastEl, rootWindow))
                {
                    return lastEl;
                }
            }
            catch { }
        }

        // 3. Check cached tree for a focused editable element, or a single editable element in WPF windows
        if (_elementCache.TryGetValue(winId, out var map))
        {
            AutomationElement? singleEdit = null;
            int editCount = 0;
            foreach (var kv in map)
            {
                var e = kv.Value;
                if (e.ControlType is not ("Edit" or "Document")) continue;
                try
                {
                    if (e.Element.Current.HasKeyboardFocus && IsEditableElement(e.Element))
                    {
                        return e.Element;
                    }
                    if (IsEditableElement(e.Element))
                    {
                        editCount++;
                        singleEdit = e.Element;
                    }
                }
                catch { }
            }
            if (editCount == 1 && singleEdit != null && IsHwndlessWpfWindow(rootWindow))
            {
                return singleEdit;
            }
        }

        // 4. Live WPF fallback if CaptureTree wasn't called yet
        if (IsHwndlessWpfWindow(rootWindow))
        {
            try
            {
                var root = AutomationElement.FromHandle(rootWindow);
                if (root != null)
                {
                    var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
                    var edits = root.FindAll(TreeScope.Descendants, cond);
                    AutomationElement? single = null;
                    int count = 0;
                    for (int i = 0; i < edits.Count; i++)
                    {
                        var el = edits[i];
                        if (!IsEditableElement(el)) continue;
                        if (el.Current.HasKeyboardFocus) return el;
                        count++;
                        single = el;
                    }
                    if (count == 1) return single;
                }
            }
            catch { }
        }

        return null;
    }

    public static bool IsHwndlessWpfWindow(IntPtr hwnd)
    {
        string cls = NativeMethods.GetWindowClass(hwnd);
        if (!cls.StartsWith("HwndWrapper[", StringComparison.OrdinalIgnoreCase)) return false;

        bool hasChild = false;
        NativeMethods.EnumChildWindows(hwnd, (_, _) =>
        {
            hasChild = true;
            return false;
        }, IntPtr.Zero);
        return !hasChild;
    }

    private static bool IsEditableElement(AutomationElement el)
    {
        try
        {
            var ct = el.Current.ControlType;
            if (ct == ControlType.Edit || ct == ControlType.Document) return true;
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object? vpObj) && vpObj is ValuePattern vp)
            {
                return !vp.Current.IsReadOnly;
            }
        }
        catch { }
        return false;
    }

    private static bool ElementBelongsToWindow(AutomationElement el, IntPtr targetWindow)
    {
        try
        {
            NativeMethods.GetWindowThreadProcessId(targetWindow, out uint targetPid);
            if (el.Current.ProcessId == (int)targetPid)
            {
                int nh = el.Current.NativeWindowHandle;
                if (nh != 0)
                {
                    IntPtr h = new(nh);
                    return h == targetWindow || NativeMethods.IsChild(targetWindow, h) ||
                           NativeMethods.GetAncestor(h, NativeMethods.GA_ROOT) == targetWindow;
                }
                // HWND-less (e.g. WPF) element in same PID: walk up to root window
                var cur = el;
                for (int hops = 0; hops < 24 && cur != null; hops++)
                {
                    int curH = cur.Current.NativeWindowHandle;
                    if (curH != 0)
                    {
                        IntPtr h = new(curH);
                        return h == targetWindow || NativeMethods.IsChild(targetWindow, h) ||
                               NativeMethods.GetAncestor(h, NativeMethods.GA_ROOT) == targetWindow;
                    }
                    cur = TreeWalker.ControlViewWalker.GetParent(cur);
                }
                return true;
            }

            // UWP / ApplicationFrameHost hosts child UIA trees in a child app process
            IntPtr focusedHwnd = new(el.Current.NativeWindowHandle);
            if (focusedHwnd != IntPtr.Zero)
            {
                IntPtr anc = NativeMethods.GetAncestor(focusedHwnd, NativeMethods.GA_ROOT);
                if (anc == targetWindow) return true;
            }
            else
            {
                var cur = el;
                for (int hops = 0; hops < 12 && cur != null; hops++)
                {
                    if (cur.Current.NativeWindowHandle == targetWindow.ToInt32()) return true;
                    cur = TreeWalker.ControlViewWalker.GetParent(cur);
                }
            }
        }
        catch { }
        return false;
    }

    private static IntPtr FindNearestNativeHwnd(AutomationElement el, IntPtr fallbackRoot)
    {
        try
        {
            AutomationElement? cur = el;
            for (int hops = 0; hops < 12 && cur != null; hops++)
            {
                int nh = cur.Current.NativeWindowHandle;
                if (nh != 0)
                {
                    IntPtr h = new(nh);
                    if (h == fallbackRoot || NativeMethods.IsChild(fallbackRoot, h))
                    {
                        return h;
                    }
                }
                cur = TreeWalker.ControlViewWalker.GetParent(cur);
            }
        }
        catch { }
        return fallbackRoot;
    }

    private static bool TryGetLiveVisibleBounds(AutomationElement el, out Rect bounds)
    {
        bounds = Rect.Empty;
        try
        {
            if (el.Current.IsOffscreen) return false;
            Rect r = el.Current.BoundingRectangle;
            if (r.IsEmpty || double.IsInfinity(r.Width) || double.IsInfinity(r.Height) || r.Width <= 0 || r.Height <= 0)
            {
                return false;
            }
            bounds = r;
            return true;
        }
        catch
        {
            return false;
        }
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
