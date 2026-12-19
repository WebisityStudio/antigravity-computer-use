// Token-efficient accessibility tree diffing per windowId (Codex-style).
// Tracks previous tree snapshots and returns compact added/removed diffs when small,
// or automatically returns the full tree when changes are large or diffing is disabled.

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

  format(windowId, axState, options = {}) {
    if (!axState) return "";

    const key = String(windowId);
    const fullTree = axState.tree || "";
    const disableDiffing = Boolean(options.disableDiffing);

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
    this.previousByWindow.set(key, {
      tree: fullTree,
      focused: axState.focused_element || null,
      selectedText: axState.selected_text || null,
      documentText: axState.document_text || null,
    });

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

    // Strip leading "[N] " when comparing semantic content so renumbering doesn't explode diffs,
    // while always showing the NEW "[N]" index on added/changed lines!
    const normalize = (line) => line.replace(/^(\s*)\[\d+\]\s+/, "$1");

    const oldSet = new Map();
    for (const l of oldLines) {
      const norm = normalize(l);
      oldSet.set(norm, (oldSet.get(norm) || 0) + 1);
    }

    const newSet = new Map();
    for (const l of newLines) {
      const norm = normalize(l);
      newSet.set(norm, (newSet.get(norm) || 0) + 1);
    }

    const removed = [];
    const remainingNew = new Map(newSet);
    for (const l of oldLines) {
      const norm = normalize(l);
      const count = remainingNew.get(norm) || 0;
      if (count > 0) {
        remainingNew.set(norm, count - 1);
      } else {
        removed.push(`- ${l}`);
      }
    }

    const added = [];
    const remainingOld = new Map(oldSet);
    for (const l of newLines) {
      const norm = normalize(l);
      const count = remainingOld.get(norm) || 0;
      if (count > 0) {
        remainingOld.set(norm, count - 1);
      } else {
        added.push(`+ ${l}`);
      }
    }

    const changeRatio = (added.length + removed.length) / Math.max(1, newLines.length);
    // If many elements shifted or were renumbered significantly, emit full tree so element indexes stay crystal clear
    if (changeRatio > 0.45 || (added.length === 0 && removed.length === 0)) {
      return `${header}Accessibility Tree (${axState.element_count || 0} elements):\n${fullTree}${truncNote}`;
    }

    const diffBody = [
      `Accessibility Tree Diff (pass { disableDiffing: true } for full tree; latest element_count=${axState.element_count || 0}):`,
      ...removed.slice(0, 60),
      ...added.slice(0, 120),
    ].join("\n");

    return `${header}${diffBody}${truncNote}`;
  }
}
