// Token-efficient accessibility tree diffing per windowId (Codex-style).
// Tracks previous tree snapshots and returns compact added/removed diffs when safe,
// automatically falling back to the full tree whenever any surviving element's [N] index
// shifted (Item 3), changes are large, or diffing is disabled.

const MAX_REMOVED_DIFF_LINES = 60;
const MAX_ADDED_DIFF_LINES = 120;

function parseIndexedLine(line) {
  const m = /^(\s*)\[(\d+)\]\s+(.*)$/.exec(line);
  if (!m) {
    return { raw: line, idx: null, semantic: line };
  }
  return {
    raw: line,
    idx: Number(m[2]),
    semantic: `${m[1]}${m[3]}`,
  };
}

export class AxTreeDiffer {
  constructor() {
    this.previousByWindow = new Map();
  }

  reset(windowId = null) {
    if (windowId == null) {
      this.previousByWindow.clear();
    } else {
      this.previousByWindow.delete(String(windowId));
    }
  }

  snapshot() {
    const copy = new Map();
    for (const [k, v] of this.previousByWindow.entries()) {
      copy.set(k, { ...v });
    }
    return copy;
  }

  restore(snap) {
    this.previousByWindow = new Map();
    if (snap instanceof Map) {
      for (const [k, v] of snap.entries()) {
        this.previousByWindow.set(k, { ...v });
      }
    }
  }

  format(windowId, axState, options = {}) {
    if (!axState) return "";

    const key = String(windowId);
    const fullTree = axState.tree || "";
    const disableDiffing = Boolean(options.disableDiffing);
    const updateBaseline = options.updateBaseline !== false;

    const headerParts = [];
    if (axState.focused_element) {
      headerParts.push(`Focused: ${axState.focused_element}`);
    }
    if (axState.selected_text) {
      headerParts.push(`Selected text: ${JSON.stringify(axState.selected_text)}`);
    }
    if (axState.selected_elements && axState.selected_elements.length > 0) {
      headerParts.push(`Selected elements: ${axState.selected_elements.slice(0, 8).join(" | ")}`);
    }
    if (axState.document_text) {
      const preview =
        axState.document_text.length > 1200
          ? axState.document_text.slice(0, 1200) + "...[truncated]"
          : axState.document_text;
      headerParts.push(`Document text:\n${preview}`);
    }

    const prev = this.previousByWindow.get(key);
    if (updateBaseline) {
      this.previousByWindow.set(key, {
        tree: fullTree,
        focused: axState.focused_element || null,
        selectedText: axState.selected_text || null,
        documentText: axState.document_text || null,
      });
    }

    const header = headerParts.length > 0 ? headerParts.join("\n") + "\n\n" : "";
    const truncNote = axState.truncated ? "\n[Note: accessibility tree truncated at node/time limit]" : "";

    if (disableDiffing || !prev) {
      return `${header}Accessibility Tree (${axState.element_count || 0} elements):\n${fullTree}${truncNote}`;
    }

    if (prev.tree === fullTree) {
      const metaChanged =
        prev.focused !== (axState.focused_element || null) ||
        prev.selectedText !== (axState.selected_text || null) ||
        prev.documentText !== (axState.document_text || null);
      if (!metaChanged) {
        return "No accessibility changes since previous snapshot.";
      }
      return `${header}(Accessibility tree structure unchanged; metadata updated above.)`;
    }

    const oldLines = prev.tree ? prev.tree.split("\n") : [];
    const newLines = fullTree ? fullTree.split("\n") : [];

    // Item 3 fix: Compare WITH [N] indexes intact!
    // If ANY unchanged semantic element shifted its [N] index, we MUST emit the full tree
    // so the caller never clicks stale element indexes!
    const exactNewCounts = new Map();
    for (const l of newLines) {
      exactNewCounts.set(l, (exactNewCounts.get(l) || 0) + 1);
    }
    const exactOldCounts = new Map();
    for (const l of oldLines) {
      exactOldCounts.set(l, (exactOldCounts.get(l) || 0) + 1);
    }

    const unmatchedOld = [];
    const remNew = new Map(exactNewCounts);
    for (const l of oldLines) {
      const c = remNew.get(l) || 0;
      if (c > 0) {
        remNew.set(l, c - 1);
      } else {
        unmatchedOld.push(parseIndexedLine(l));
      }
    }

    const unmatchedNew = [];
    const remOld = new Map(exactOldCounts);
    for (const l of newLines) {
      const c = remOld.get(l) || 0;
      if (c > 0) {
        remOld.set(l, c - 1);
      } else {
        unmatchedNew.push(parseIndexedLine(l));
      }
    }

    // Detect whether any unchanged line's [N] index shifted
    const unmatchedNewSemantics = new Map();
    for (const item of unmatchedNew) {
      if (item.idx != null) {
        let idxs = unmatchedNewSemantics.get(item.semantic);
        if (!idxs) {
          idxs = new Set();
          unmatchedNewSemantics.set(item.semantic, idxs);
        }
        idxs.add(item.idx);
      }
    }

    let anyElementRenumbered = false;
    for (const item of unmatchedOld) {
      if (item.idx != null) {
        const newIdxs = unmatchedNewSemantics.get(item.semantic);
        if (newIdxs && newIdxs.size > 0) {
          // Same semantic element exists in unmatchedNew with a different [N] index!
          anyElementRenumbered = true;
          break;
        }
      }
    }

    if (anyElementRenumbered) {
      return `${header}Accessibility Tree (${axState.element_count || 0} elements; full tree emitted because element indexes shifted):\n${fullTree}${truncNote}`;
    }

    const removed = unmatchedOld.map((x) => `- ${x.raw}`);
    const added = unmatchedNew.map((x) => `+ ${x.raw}`);

    const changeRatio = (added.length + removed.length) / Math.max(1, newLines.length);
    if (changeRatio > 0.45 || (added.length === 0 && removed.length === 0)) {
      return `${header}Accessibility Tree (${axState.element_count || 0} elements):\n${fullTree}${truncNote}`;
    }

    const omittedRemoved = Math.max(0, removed.length - MAX_REMOVED_DIFF_LINES);
    const omittedAdded = Math.max(0, added.length - MAX_ADDED_DIFF_LINES);

    const diffLines = [
      `Accessibility Tree Diff (pass { disableDiffing: true } for full tree; latest element_count=${axState.element_count || 0}):`,
      ...removed.slice(0, MAX_REMOVED_DIFF_LINES),
      ...added.slice(0, MAX_ADDED_DIFF_LINES),
    ];

    if (omittedRemoved > 0 || omittedAdded > 0) {
      const parts = [];
      if (omittedRemoved > 0) parts.push(`${omittedRemoved} removed`);
      if (omittedAdded > 0) parts.push(`${omittedAdded} added`);
      diffLines.push(`[Diff truncated: ${parts.join(" and ")} lines omitted; pass { disableDiffing: true } for full tree]`);
    }

    return `${header}${diffLines.join("\n")}${truncNote}`;
  }
}
