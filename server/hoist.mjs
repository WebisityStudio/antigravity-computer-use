// Top-level REPL binding persister for cua_js.
// Rewrites top-level `let`/`const`/`class` declarations so they persist onto `globalThis`
// across `cua_js` calls — including uninitialized `let a;`, multi-declarators (`let a, b = 2`),
// object/array destructuring (`const { a, b: c } = ...`, `const [x, ...rest] = ...`),
// `function foo()`, `async function bar()`, `function* gen()`, and `class Baz {}` —
// while leaving declarations inside blocks (`{ ... }`), `for (...)`, strings, and comments untouched.

const IDENT_START = /[A-Za-z_$]/;
const IDENT_CONT = /[A-Za-z0-9_$]/;

function isWordBoundaryBefore(code, pos) {
  return pos === 0 || !IDENT_CONT.test(code[pos - 1]);
}

function skipWsAndComments(code, pos) {
  const n = code.length;
  let i = pos;
  while (i < n) {
    const ch = code[i];
    if (/\s/.test(ch)) {
      i++;
      continue;
    }
    if (ch === "/" && code[i + 1] === "/") {
      i += 2;
      while (i < n && code[i] !== "\n") i++;
      continue;
    }
    if (ch === "/" && code[i + 1] === "*") {
      i += 2;
      while (i < n && !(code[i] === "*" && code[i + 1] === "/")) i++;
      i = Math.min(n, i + 2);
      continue;
    }
    break;
  }
  return i;
}

function readIdent(code, pos) {
  if (pos >= code.length || !IDENT_START.test(code[pos])) return null;
  let i = pos + 1;
  while (i < code.length && IDENT_CONT.test(code[i])) i++;
  return { name: code.slice(pos, i), end: i };
}

function skipString(code, pos) {
  const quote = code[pos];
  let i = pos + 1;
  const n = code.length;
  while (i < n) {
    if (code[i] === "\\") {
      i += 2;
      continue;
    }
    if (quote === "`" && code[i] === "$" && code[i + 1] === "{") {
      i += 2;
      let depth = 1;
      while (i < n && depth > 0) {
        const c = code[i];
        if (c === "'" || c === '"' || c === "`") {
          i = skipString(code, i);
          continue;
        }
        if (c === "/" && code[i + 1] === "/") {
          i += 2;
          while (i < n && code[i] !== "\n") i++;
          continue;
        }
        if (c === "/" && code[i + 1] === "*") {
          i += 2;
          while (i < n && !(code[i] === "*" && code[i + 1] === "/")) i++;
          i = Math.min(n, i + 2);
          continue;
        }
        if (c === "{") depth++;
        else if (c === "}") depth--;
        i++;
      }
      continue;
    }
    if (code[i] === quote) {
      return i + 1;
    }
    i++;
  }
  return n;
}

// Parse a destructuring pattern (`{ ... }` or `[ ... ]`) or identifier at `pos`,
// appending all bound variable names into `names` and returning the index after the pattern.
function parseBindingPattern(code, pos, names) {
  const n = code.length;
  let i = skipWsAndComments(code, pos);
  if (i >= n) return i;

  if (code[i] === "{") {
    i++;
    while (i < n) {
      i = skipWsAndComments(code, i);
      if (i >= n) break;
      if (code[i] === "}") return i + 1;
      if (code[i] === ",") {
        i++;
        continue;
      }
      // Rest property: `...rest`
      if (code.startsWith("...", i)) {
        i = skipWsAndComments(code, i + 3);
        const id = readIdent(code, i);
        if (id) {
          names.add(id.name);
          i = id.end;
        }
        continue;
      }
      // Computed key `[expr]: target`
      if (code[i] === "[") {
        let depth = 1;
        i++;
        while (i < n && depth > 0) {
          if (code[i] === "'" || code[i] === '"' || code[i] === "`") {
            i = skipString(code, i);
            continue;
          }
          if (code[i] === "[") depth++;
          else if (code[i] === "]") depth--;
          i++;
        }
        i = skipWsAndComments(code, i);
        if (code[i] === ":") {
          i = parseBindingPattern(code, i + 1, names);
          i = skipDefaultValue(code, i, "}");
        }
        continue;
      }
      // String/number property key: `"a": target`
      if (code[i] === "'" || code[i] === '"') {
        i = skipString(code, i);
        i = skipWsAndComments(code, i);
        if (code[i] === ":") {
          i = parseBindingPattern(code, i + 1, names);
          i = skipDefaultValue(code, i, "}");
        }
        continue;
      }
      // Identifier key: `a`, `a = default`, `a: alias`, `a: { nested }`
      const id = readIdent(code, i);
      if (!id) {
        i++;
        continue;
      }
      i = skipWsAndComments(code, id.end);
      if (code[i] === ":") {
        i = parseBindingPattern(code, i + 1, names);
        i = skipDefaultValue(code, i, "}");
      } else {
        names.add(id.name);
        i = skipDefaultValue(code, i, "}");
      }
    }
    return i;
  }

  if (code[i] === "[") {
    i++;
    while (i < n) {
      i = skipWsAndComments(code, i);
      if (i >= n) break;
      if (code[i] === "]") return i + 1;
      if (code[i] === ",") {
        i++;
        continue;
      }
      if (code.startsWith("...", i)) {
        i = parseBindingPattern(code, i + 3, names);
        continue;
      }
      i = parseBindingPattern(code, i, names);
      i = skipDefaultValue(code, i, "]");
    }
    return i;
  }

  const id = readIdent(code, i);
  if (id) {
    names.add(id.name);
    return id.end;
  }
  return i;
}

function skipDefaultValue(code, pos, closingChar) {
  const n = code.length;
  let i = skipWsAndComments(code, pos);
  if (code[i] !== "=" || code[i + 1] === "=") return i;
  i++;
  let b = 0;
  let p = 0;
  let k = 0;
  while (i < n) {
    const c = code[i];
    if (c === "'" || c === '"' || c === "`") {
      i = skipString(code, i);
      continue;
    }
    if (c === "/" && code[i + 1] === "/") {
      i += 2;
      while (i < n && code[i] !== "\n") i++;
      continue;
    }
    if (c === "/" && code[i + 1] === "*") {
      i += 2;
      while (i < n && !(code[i] === "*" && code[i + 1] === "/")) i++;
      i = Math.min(n, i + 2);
      continue;
    }
    if (b === 0 && p === 0 && k === 0 && (c === "," || c === closingChar)) {
      return i;
    }
    if (c === "{") b++;
    else if (c === "}") b--;
    else if (c === "(") p++;
    else if (c === ")") p--;
    else if (c === "[") k++;
    else if (c === "]") k--;
    i++;
  }
  return i;
}

// Parse a comma-separated variable declaration list after `let`/`const`/`var`,
// extracting all top-level declared names without crossing into other statements.
function scanDeclarationList(code, pos, names) {
  const n = code.length;
  let i = pos;
  while (i < n) {
    i = parseBindingPattern(code, i, names);
    i = skipWsAndComments(code, i);
    // Optional initializer `= expr`
    if (code[i] === "=" && code[i + 1] !== "=") {
      i++;
      let b = 0;
      let p = 0;
      let k = 0;
      while (i < n) {
        const c = code[i];
        if (c === "'" || c === '"' || c === "`") {
          i = skipString(code, i);
          continue;
        }
        if (c === "/" && code[i + 1] === "/") {
          i += 2;
          while (i < n && code[i] !== "\n") i++;
          continue;
        }
        if (c === "/" && code[i + 1] === "*") {
          i += 2;
          while (i < n && !(code[i] === "*" && code[i + 1] === "/")) i++;
          i = Math.min(n, i + 2);
          continue;
        }
        if (b === 0 && p === 0 && k === 0) {
          if (c === "," || c === ";") break;
          if (c === "\n") {
            // Check if next non-ws token continues the expression (binary op, `.`, `?`, etc.) or starts a new statement
            const nextPos = skipWsAndComments(code, i + 1);
            const nextCh = code[nextPos] || "";
            if (!nextCh || /^[;}\])]$/.test(nextCh) || /^(?:let|const|var|function|async|class|if|for|while|switch|try|return|throw|await)\b/.test(code.slice(nextPos))) {
              break;
            }
          }
        }
        if (c === "{") b++;
        else if (c === "}") b--;
        else if (c === "(") p++;
        else if (c === ")") p--;
        else if (c === "[") k++;
        else if (c === "]") k--;
        i++;
      }
    }
    i = skipWsAndComments(code, i);
    if (code[i] === ",") {
      i++;
      continue;
    }
    break;
  }
  return i;
}

export function transformForPersistentRepl(code) {
  const n = code.length;
  const boundNames = new Set();
  let out = "";
  let i = 0;
  let braceDepth = 0;
  let parenDepth = 0;
  let bracketDepth = 0;
  let atStatementStart = true;

  while (i < n) {
    const ch = code[i];
    const next = code[i + 1];

    // Comments
    if (ch === "/" && next === "/") {
      const start = i;
      i += 2;
      while (i < n && code[i] !== "\n") i++;
      out += code.slice(start, i);
      continue;
    }
    if (ch === "/" && next === "*") {
      const start = i;
      i += 2;
      while (i < n && !(code[i] === "*" && code[i + 1] === "/")) i++;
      i = Math.min(n, i + 2);
      out += code.slice(start, i);
      continue;
    }

    // String & template literals
    if (ch === "'" || ch === '"' || ch === "`") {
      const end = skipString(code, i);
      out += code.slice(i, end);
      i = end;
      atStatementStart = false;
      continue;
    }

    if (braceDepth === 0 && parenDepth === 0 && bracketDepth === 0 && atStatementStart && isWordBoundaryBefore(code, i)) {
      const slice = code.slice(i);

      // 1. Top-level `let` / `const` / `var`
      const declMatch = /^(let|const|var)(?=\s|[\[{])/.exec(slice);
      if (declMatch) {
        const kw = declMatch[1];
        const afterKw = i + kw.length;
        scanDeclarationList(code, afterKw, boundNames);
        // Rewrite `let`/`const` -> `var` so bindings are visible in `finally` AND re-declarable in later calls!
        out += "var";
        i = afterKw;
        atStatementStart = false;
        continue;
      }

      // 2. Top-level `async function[*]` or `function[*]` declaration
      const fnMatch = /^(?:async\s+)?function\s*\*?\s*([A-Za-z_$][\w$]*)/.exec(slice);
      if (fnMatch) {
        boundNames.add(fnMatch[1]);
        out += fnMatch[0];
        i += fnMatch[0].length;
        atStatementStart = false;
        continue;
      }

      // 3. Top-level `class Foo` -> `var Foo = class Foo`
      const clsMatch = /^class\s+([A-Za-z_$][\w$]*)/.exec(slice);
      if (clsMatch) {
        boundNames.add(clsMatch[1]);
        out += `var ${clsMatch[1]} = class ${clsMatch[1]}`;
        i += clsMatch[0].length;
        atStatementStart = false;
        continue;
      }
    }

    if (ch === "{") {
      braceDepth++;
      atStatementStart = false;
    } else if (ch === "}") {
      braceDepth = Math.max(0, braceDepth - 1);
      if (braceDepth === 0 && parenDepth === 0 && bracketDepth === 0) atStatementStart = true;
    } else if (ch === "(") {
      parenDepth++;
      atStatementStart = false;
    } else if (ch === ")") {
      parenDepth = Math.max(0, parenDepth - 1);
    } else if (ch === "[") {
      bracketDepth++;
      atStatementStart = false;
    } else if (ch === "]") {
      bracketDepth = Math.max(0, bracketDepth - 1);
    } else if ((ch === ";" || ch === "\n") && braceDepth === 0 && parenDepth === 0 && bracketDepth === 0) {
      atStatementStart = true;
    } else if (!/\s/.test(ch)) {
      atStatementStart = false;
    }

    out += ch;
    i++;
  }

  const names = [...boundNames];
  if (names.length === 0) {
    return {
      wrapped: `(async () => {\n${out}\n})()`,
      names,
    };
  }

  const exportLines = names.map((name) => `  globalThis[${JSON.stringify(name)}] = ${name};`).join("\n");
  const wrapped = `(async () => {\ntry {\n${out}\n} finally {\n${exportLines}\n}\n})()`;
  return { wrapped, names };
}
