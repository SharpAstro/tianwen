"""Proves that a conversion of scripts from drive-path literals to the settings file changed nothing else (#2778).

    python tools/drive-path-proof/proof.py [--base REF] [--value key=path ...] [--done folder ...]

For every .ps1, .py and .sh changed against --base (default: the merge-base with origin/main) it puts each key's value of
today back where the new text uses the key, takes away only the added reader lines, and requires the old file:

* Python is compared by its syntax tree, with f-strings, `+` and `.lower()` of constants folded; its comments by
  their text.
* PowerShell is compared by its token stream (a single-quoted string, a double-quoted one and an unquoted word with the
  same text are equal; a `$` or a backtick that came alive when single quotes became double is an error).
* bash is compared by its words, quotes compared the same way.
* Comments, docstrings and help text with `<key>` in them read as that key's value.

So a changed option, number, input, order or comment is an error, reported with file and line. The values come from
machine_paths.machine_path (the settings file of this machine); `--value key=path` serves a key the file does not hold yet.

It prints, per folder, how many replaced paths it compared, how many are exactly equal and how many differ only in
slashes or in letter case (each of those listed by file and line), and exits 1 on any other difference. A line it cannot
fold is listed in explained.tsv (file, old line, new line, reason) and printed as `by hand`; an entry that matches
nothing in a changed file fails. `--done folder` fails when a script in the folder still holds a drive path that left.tsv
does not list.

The spellings it knows (training/README.md, "Converting a script"):

    Python      machine_path("key")                       (after `from machine_paths import machine_path`)
    PowerShell  (& $MachinePaths key)  or  (& "$PSScriptRoot/<rel>/machine-paths.ps1" key), in a double-quoted string
                $(& ...); `$MachinePaths = "$PSScriptRoot/<rel>/machine-paths.ps1"` is a reader line
    bash        machine_path VAR key   (a reader line), then $VAR or ${VAR}
"""
import argparse
import ast
import difflib
import io
import os
import re
import shutil
import subprocess
import sys
import tokenize

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
DENOISE = os.path.join(REPO, "training", "denoise")
EXAMPLE = os.path.join(DENOISE, "machine-paths.example.json")

OPEN, CLOSE = "\uE000", "\uE001"   # fence the text a key stands for, in a new text

# The same pattern as NoHomeFolderPathInTrackedFilesTests.DrivePath, minus a letter after a backslash (a regex such as \d:\d).
DRIVE_PATH = re.compile(r"(?:^|[^A-Za-z0-9_\\])[A-Za-z]:[\\/]", re.MULTILINE)
SCRIPT_SUFFIXES = (".ps1", ".py", ".sh")


class Item:
    """One comparable piece of a script: a token, a syntax-tree node or a comment."""
    __slots__ = ("kind", "text", "line", "spans", "dq", "bare", "alive")

    def __init__(self, kind, text, line, spans=(), dq=False, bare=False, alive=False):
        self.kind, self.text, self.line = kind, text, line
        self.spans = list(spans)   # (start, end) of the parts of text a key stands for
        self.dq, self.bare, self.alive = dq, bare, alive

    @property
    def key(self):
        if self.kind in ("S", "K"):
            return self.kind + ":" + re.sub(r"[\\/]+", "/", self.text).lower()
        return self.kind + ":" + self.text


class Result:
    def __init__(self, path):
        self.path = path
        self.errors = []     # (line, message)
        self.paths = 0
        self.exact = 0
        self.slash = []      # (line, old, new)
        self.case = []
        self.byhand = []     # (old line, new line, reason)
        self.used = set()    # indexes of explained entries that matched


# ---------------------------------------------------------------- the values

def expand(text, values):
    """Text with each fenced key replaced and `<key>` read as its value: (text, spans of what the keys stand for)."""
    out, spans, i = [], [], 0
    keys = "|".join(re.escape(k) for k in sorted(values, key=len, reverse=True))
    pattern = re.compile(f"{OPEN}(.*?){CLOSE}" + (f"|<({keys})>" if keys else ""), re.DOTALL)
    pos = 0
    for m in pattern.finditer(text):
        out.append(text[pos:m.start()])
        start = sum(len(p) for p in out)
        value = m.group(1) if m.group(1) is not None else values[m.group(2)]
        out.append(value)
        spans.append((start, start + len(value)))
        pos = m.end()
    out.append(text[pos:])
    return "".join(out), spans


def strip_fences(text):
    spans, out, depth_start = [], [], None
    n = 0
    for ch in text:
        if ch == OPEN:
            depth_start = n
        elif ch == CLOSE:
            if depth_start is not None:
                spans.append((depth_start, n))
                depth_start = None
        else:
            out.append(ch)
            n += 1
    return "".join(out), spans


# ---------------------------------------------------------------- Python

READER_IMPORT = ("machine_paths", "machine_path")


def _is_reader_call(node):
    return (isinstance(node, ast.Call) and isinstance(node.func, ast.Name) and node.func.id == "machine_path"
            and len(node.args) == 1 and not node.keywords and isinstance(node.args[0], ast.Constant)
            and isinstance(node.args[0].value, str))


def _const(value, spans, node):
    c = ast.Constant(value=value)
    c._spans = spans
    ast.copy_location(c, node)
    return c


class _Fold(ast.NodeTransformer):
    """Folds what a conversion may have made out of a constant: a reader call, `+`, an f-string, `.lower()`."""

    def __init__(self, values, new):
        self.values, self.new = values, new

    def visit_Constant(self, node):
        if self.new and isinstance(node.value, str):
            text, spans = expand(node.value, self.values)
            if spans:
                return _const(text, spans, node)
        return node

    def visit_Call(self, node):
        self.generic_visit(node)
        if self.new and _is_reader_call(node):
            key = node.args[0].value
            if key not in self.values:
                raise KeyError(key)
            return _const(self.values[key], [(0, len(self.values[key]))], node)
        f = node.func
        if (isinstance(f, ast.Attribute) and f.attr == "lower" and not node.args and isinstance(f.value, ast.Constant)
                and isinstance(f.value.value, str)):
            return _const(f.value.value.lower(), getattr(f.value, "_spans", []), node)
        return node

    def visit_BinOp(self, node):
        self.generic_visit(node)
        l, r = node.left, node.right
        if (isinstance(node.op, ast.Add) and isinstance(l, ast.Constant) and isinstance(r, ast.Constant)
                and isinstance(l.value, str) and isinstance(r.value, str)):
            ls, rs = getattr(l, "_spans", []), getattr(r, "_spans", [])
            n = len(l.value)
            return _const(l.value + r.value, list(ls) + [(a + n, b + n) for a, b in rs], node)
        return node

    def visit_JoinedStr(self, node):
        self.generic_visit(node)
        parts, spans = [], []   # merged constant parts: (text, spans) or an expression node
        for v in node.values:
            piece = None
            if isinstance(v, ast.Constant) and isinstance(v.value, str):
                piece = v
            elif (isinstance(v, ast.FormattedValue) and v.conversion == -1 and v.format_spec is None
                  and isinstance(v.value, ast.Constant) and isinstance(v.value.value, str)):
                piece = v.value
            if piece is not None:
                if parts and isinstance(parts[-1], tuple):
                    t, s = parts[-1]
                    n = len(t)
                    parts[-1] = (t + piece.value, s + [(a + n, b + n) for a, b in getattr(piece, "_spans", [])])
                else:
                    parts.append((piece.value, list(getattr(piece, "_spans", []))))
            else:
                parts.append(v)
        if len(parts) == 1 and isinstance(parts[0], tuple):
            return _const(parts[0][0], parts[0][1], node)
        values = []
        for p in parts:
            if isinstance(p, tuple):
                values.append(_const(p[0], p[1], node))
            else:
                values.append(p)
        node.values = values
        return node


def _py_flat(node, out):
    if isinstance(node, ast.Constant):
        v = node.value
        if isinstance(v, str):
            out.append(Item("S", v, getattr(node, "lineno", 0), getattr(node, "_spans", [])))
        else:
            out.append(Item("C", repr(v), getattr(node, "lineno", 0)))
        return
    if isinstance(node, ast.AST):
        out.append(Item("N", type(node).__name__, getattr(node, "lineno", 0)))
        for name, value in ast.iter_fields(node):
            if name in ("ctx", "type_comment", "kind", "type_params") or value is None or value == []:
                continue
            out.append(Item("F", name, getattr(node, "lineno", 0)))
            if isinstance(value, list):
                out.append(Item("L", str(len(value)), getattr(node, "lineno", 0)))
                for v in value:
                    _py_flat(v, out)
            else:
                _py_flat(value, out)
    else:
        out.append(Item("C", repr(node), 0))


def _imports(tree):
    names = set()
    for s in tree.body:
        if isinstance(s, ast.Import):
            names.update(("import", a.name, a.asname) for a in s.names)
        elif isinstance(s, ast.ImportFrom):
            names.update(("from", s.module, a.name, a.asname) for a in s.names)
    return names


def _is_denoise_path_line(s):
    return (isinstance(s, ast.Expr) and isinstance(s.value, ast.Call)
            and ast.unparse(s.value).startswith("sys.path.insert(0, ")
            and ("__file__" in ast.unparse(s.value) or "TIANWEN_REPO" in ast.unparse(s.value))
            and "denoise" in ast.unparse(s.value))


def _strip_reader_statements(new_tree, old_tree):
    """Takes the added reader lines out of the new module: the machine_paths import, the sys.path line that puts
    training/denoise on the path (it names __file__ and denoise), and an `import os` or `import sys` the old file lacked."""
    had = _imports(old_tree)
    kept = []
    # a script that already put training/denoise on the path keeps those lines: only the added ones are reader lines
    owned = sum(1 for s in old_tree.body if _is_denoise_path_line(s))
    for s in new_tree.body:
        if isinstance(s, ast.ImportFrom) and s.module == READER_IMPORT[0] \
                and [a.name for a in s.names] == [READER_IMPORT[1]]:
            continue
        if _is_denoise_path_line(s):
            if owned:
                owned -= 1
                kept.append(s)
            continue
        if isinstance(s, ast.Import):
            names = [a for a in s.names if ("import", a.name, a.asname) in had or a.name not in ("os", "sys")]
            if not names:
                continue
            s.names = names
        kept.append(s)
    new_tree.body = kept


def python_items(text, values, new, old_tree=None):
    tree = ast.parse(text)
    if new:
        _strip_reader_statements(tree, old_tree)
    tree = _Fold(values, new).visit(tree)
    out = []
    _py_flat(tree, out)
    comments = []
    for tok in tokenize.generate_tokens(io.StringIO(text).readline):
        if tok.type == tokenize.COMMENT:
            body = tok.string[1:].rstrip()
            if new:
                body, spans = expand(body, values)
            else:
                spans = []
            comments.append(Item("K", body, tok.start[0], spans))
    return out, comments


# ---------------------------------------------------------------- PowerShell

PS_READER = r'(?:\$MachinePaths|"\$(?:PSScriptRoot|env:TIANWEN_REPO)/[^"\r\n]*?machine-paths\.ps1")'
PS_LINE = re.compile(r'^[ \t]*\$MachinePaths[ \t]*=[ \t]*(?:"\$(?:PSScriptRoot|env:TIANWEN_REPO)/[^"\r\n]*machine-paths\.ps1"'
                     r'|if \(\$env:TIANWEN_REPO\) \{ "\$env:TIANWEN_REPO/[^"\r\n]*machine-paths\.ps1" \} else \{ "\$PSScriptRoot/[^"\r\n]*machine-paths\.ps1" \})'
                     r'[ \t]*(?:\r?\n|$)', re.MULTILINE)
PS_IN_STRING = re.compile(r"\$\(&\s+" + PS_READER + r"\s+(\w+)\s*\)")
PS_EXPR = re.compile(r"\(&\s+" + PS_READER + r"\s+(\w+)\s*\)")
PS_WINDOWS_VARIABLE = re.compile(r"\$env:(SystemRoot|ProgramFiles|windir)(?![\w(])", re.IGNORECASE)
PS_ALIVE = re.compile(r"\$[\w({:?$^]|`")
PS_PUNCT = "(){}[],;|&"


def _fence(values, key):
    if key not in values:
        raise KeyError(key)
    return OPEN + values[key] + CLOSE


def _ps_prepare(text, values):
    def blank(m):
        return "\n" if m.group(0).endswith("\n") else ""
    text = PS_LINE.sub(blank, text)
    text = PS_IN_STRING.sub(lambda m: _fence(values, m.group(1)), text)
    # Program Files and System32 come from the variables Windows sets; the value stands for what the old text spelled out.
    text = PS_WINDOWS_VARIABLE.sub(lambda m: OPEN + os.environ.get(m.group(1), m.group(0)) + CLOSE
                                   if m.group(1) in os.environ else m.group(0), text)
    return PS_EXPR.sub(lambda m: "'" + _fence(values, m.group(1)) + "'", text)


def _skip_dq(text, i):
    """The end index (past the closing quote) of the double-quoted string starting at text[i]."""
    n = len(text)
    i += 1
    while i < n:
        c = text[i]
        if c == "`":
            i += 2
            continue
        if c == '"':
            if i + 1 < n and text[i + 1] == '"':
                i += 2
                continue
            return i + 1
        if c == "$" and i + 1 < n and text[i + 1] == "(":
            depth, i = 1, i + 2
            while i < n and depth:
                if text[i] == '"':
                    i = _skip_dq(text, i)
                    continue
                if text[i] == "'":
                    i = _skip_sq(text, i)
                    continue
                depth += (text[i] == "(") - (text[i] == ")")
                i += 1
            continue
        i += 1
    return n


def _skip_sq(text, i):
    n = len(text)
    i += 1
    while i < n:
        if text[i] == "'":
            if i + 1 < n and text[i + 1] == "'":
                i += 2
                continue
            return i + 1
        i += 1
    return n


def _string_item(raw, line, dq, bare, values, new):
    text, spans = strip_fences(raw)
    extra = []
    if new:
        text, extra = expand(text, values) if "<" in text else (text, [])
        # expand() works on fenced text; a plain string has no fences, so only `<key>` is read here
    spans = spans + extra
    alive = (dq or bare) and bool(PS_ALIVE.search(text))
    return Item("S", text, line, spans, dq=dq, bare=bare, alive=alive)


def ps_items(text, values, new):
    if new:
        text = _ps_prepare(text, values)
    out, comments = [], []
    i, n, line = 0, len(text), 1

    def push(item):
        out.append(item)

    while i < n:
        c = text[i]
        if c == "\n":
            line += 1
            if out and out[-1].kind != "NL":
                push(Item("NL", "", line - 1))
            i += 1
        elif c in " \t\r":
            i += 1
        elif c == "`" and text[i + 1:i + 2] in ("\n", "\r"):
            j = i + 1
            if text[j] == "\r":
                j += 1
            i = j + 1
            line += 1
        elif c == "<" and text.startswith("<#", i):
            j = text.find("#>", i + 2)
            j = n if j < 0 else j + 2
            body = text[i:j]
            body, spans = expand(strip_fences(body)[0], values) if new else (body, [])
            comments.append(Item("K", body, line, spans))
            line += text.count("\n", i, j)
            i = j
        elif c == "#" and (i == 0 or text[i - 1] in " \t\r\n;({"):
            j = text.find("\n", i)
            j = n if j < 0 else j
            body = text[i + 1:j].rstrip()
            fenced_text, fenced_spans = strip_fences(body)
            if new:
                body, spans = expand(fenced_text, values)
                spans = fenced_spans + spans
            else:
                body, spans = body, []
            comments.append(Item("K", body, line, spans))
            i = j
        elif c == "@" and text[i + 1:i + 2] in ("'", '"') and re.match(r"[ \t]*\r?\n", text[i + 2:]):
            q = text[i + 1]
            m = re.compile(r"\r?\n" + q + "@").search(text, i + 2)
            j = m.end() if m else n
            push(_string_item(text[i:j], line, q == '"', False, values, new))
            line += text.count("\n", i, j)
            i = j
        elif c == "'":
            j = _skip_sq(text, i)
            push(_string_item(text[i + 1:j - 1].replace("''", "'"), line, False, False, values, new))
            line += text.count("\n", i, j)
            i = j
        elif c == '"':
            j = _skip_dq(text, i)
            push(_string_item(text[i + 1:j - 1], line, True, False, values, new))
            line += text.count("\n", i, j)
            i = j
        elif c in PS_PUNCT:
            push(Item("P", c, line))
            i += 1
        else:
            j = i
            while j < n and text[j] not in " \t\r\n" and text[j] not in PS_PUNCT and text[j] not in "'\"":
                j += 1
            if j == i:
                j = i + 1
            word = text[i:j]
            if re.search(r"[A-Za-z]:[\\/]|[\\/]|" + OPEN, word) or word.startswith("."):
                push(_string_item(word, line, False, True, values, new))
            else:
                push(Item("P", word, line))
            i = j
    return _fold_null_coalescing(out), comments


def _fold_null_coalescing(items):
    """`($env:TIANWEN_X ?? 'literal')` is what the reader for key x does, so the old text's form reads as its literal."""
    out, i = [], 0
    while i < len(items):
        w = items[i:i + 5]
        if (len(w) == 5 and w[0].text == "(" and w[0].kind == "P" and w[2].text == "??"
                and re.fullmatch(r"\$env:TIANWEN_\w+", w[1].text) and w[3].kind == "S" and w[4].text == ")" and w[4].kind == "P"):
            out.append(w[3])
            i += 5
        else:
            out.append(items[i])
            i += 1
    return out


# ---------------------------------------------------------------- bash

SH_SOURCE = re.compile(r'^[ \t]*(?:source|\.)[ \t]+".*machine-paths\.sh.*"[ \t]*(?:#[^\r\n]*)?(?:\r?\n|$)', re.MULTILINE)
SH_BIND = re.compile(r"^[ \t]*machine_path[ \t]+(\w+)[ \t]+(\w+)[ \t]*(?:#[^\r\n]*)?(?:\r?\n|$)", re.MULTILINE)
SH_ALIVE = re.compile(r"\$[\w({?$!@#*-]|`")


def _sh_prepare(text, values):
    def blank(m):
        return "\n" if m.group(0).endswith("\n") else ""
    text = SH_SOURCE.sub(blank, text)
    bound = {}
    for m in SH_BIND.finditer(text):
        if m.group(2) not in values:
            raise KeyError(m.group(2))
        bound[m.group(1)] = m.group(2)
    text = SH_BIND.sub(blank, text)
    for var, key in bound.items():
        text = re.sub(r"\$\{" + re.escape(var) + r"\}|\$" + re.escape(var) + r"(?![A-Za-z0-9_])",
                      lambda m, k=key: _fence(values, k), text)
    return text


def sh_items(text, values, new):
    if new:
        text = _sh_prepare(text, values)
    out, comments = [], []
    i, n, line = 0, len(text), 1
    while i < n:
        c = text[i]
        if c == "\n":
            line += 1
            if out and out[-1].kind != "NL":
                out.append(Item("NL", "", line - 1))
            i += 1
        elif c in " \t\r":
            i += 1
        elif c == "#":
            j = text.find("\n", i)
            j = n if j < 0 else j
            body = text[i + 1:j].rstrip()
            fenced_text, fenced_spans = strip_fences(body)
            if new:
                body, spans = expand(fenced_text, values)
                spans = fenced_spans + spans
            else:
                spans = []
            comments.append(Item("K", body, line, spans))
            i = j
        elif c in ";|&()<>":
            out.append(Item("P", c, line))
            i += 1
        else:
            start_line = line
            raw, bare_alive, dq_alive, quoted = [], False, False, False
            while i < n and text[i] not in " \t\r\n;|&()<>":
                c = text[i]
                if c == "'":
                    j = text.find("'", i + 1)
                    j = n if j < 0 else j
                    raw.append(text[i + 1:j])
                    quoted = True
                    line += text.count("\n", i, j)
                    i = j + 1
                elif c == '"':
                    j = i + 1
                    while j < n and text[j] != '"':
                        if text[j] == "\\":
                            j += 1
                        elif text[j] == "$" and text[j + 1:j + 2] == "(":
                            depth, j = 1, j + 2
                            while j < n and depth:
                                depth += (text[j] == "(") - (text[j] == ")")
                                j += 1
                            continue
                        j += 1
                    body = text[i + 1:j]
                    raw.append(body)
                    dq_alive = dq_alive or bool(SH_ALIVE.search(strip_fences(body)[0]))
                    quoted = True
                    line += text.count("\n", i, j)
                    i = j + 1
                elif c == "\\" and i + 1 < n:
                    raw.append(text[i:i + 2])
                    i += 2
                elif c == "$" and text[i + 1:i + 2] == "(":
                    depth, j = 1, i + 2
                    while j < n and depth:
                        depth += (text[j] == "(") - (text[j] == ")")
                        j += 1
                    raw.append(text[i:j])
                    bare_alive = True
                    i = j
                else:
                    j = i
                    while j < n and text[j] not in " \t\r\n;|&()<>'\"\\" and not (text[j] == "$" and text[j + 1:j + 2] == "("):
                        j += 1
                    if j == i:
                        j = i + 1
                    piece = text[i:j]
                    bare_alive = bare_alive or bool(SH_ALIVE.search(strip_fences(piece)[0]))
                    raw.append(piece)
                    i = j
            text_word, spans = strip_fences("".join(raw))
            if new and "<" in text_word:
                text_word, extra = expand(text_word, values)
                spans += extra
            kind = "S" if (spans or quoted or re.search(r"[\\/]", text_word)) else "P"
            out.append(Item(kind, text_word, start_line, spans, bare=not quoted, alive=bare_alive or dq_alive))
    return out, comments


# ---------------------------------------------------------------- comparing

def lines_of(text):
    return text.splitlines()


def _collapse(text, spans):
    """The text with each run of slashes and backslashes as one `/`, and for each kept character whether a key stands for it."""
    inside = set()
    for a, b in spans:
        inside.update(range(a, b))
    chars, flags = [], []
    for i, c in enumerate(text):
        if c in "\\/":
            if chars and chars[-1] == "/":
                continue
            c = "/"
        chars.append(c)
        flags.append(i in inside)
    return chars, flags


def classify(old, new):
    """'exact', 'slash' or 'case', or None: how the new text of a string compares with the old. Slashes may differ anywhere
    (a run of them counts as one), letter case only inside what a key stands for."""
    if old.text == new.text:
        return "exact"
    oc, _ = _collapse(old.text, [])
    nc, flags = _collapse(new.text, new.spans)
    if len(oc) != len(nc):
        return None
    case = False
    for x, y, inside in zip(oc, nc, flags):
        if x == y:
            continue
        if x.lower() == y.lower() and inside:
            case = True
        else:
            return None
    return "case" if case else "slash"


def _describe(items, lines):
    return sorted({lines[min(max(it.line, 1), len(lines)) - 1].strip() for it in items if it.line and lines}) if items else []


def compare_items(result, old_items, new_items, old_lines, new_lines, explained):
    sm = difflib.SequenceMatcher(None, [i.key for i in old_items], [i.key for i in new_items], autojunk=False)
    for tag, a0, a1, b0, b1 in sm.get_opcodes():
        olds, news = old_items[a0:a1], new_items[b0:b1]
        if tag == "equal":
            for o, nw in zip(olds, news):
                _classify_pair(result, o, nw)
            continue
        old_texts = _describe([i for i in olds if i.line], old_lines)
        new_texts = _describe([i for i in news if i.line], new_lines)
        at_line = 0
        pairs = None
        if len(olds) == 1 and len(news) == 1 and olds[0].kind == news[0].kind and olds[0].kind in ("S", "K") \
                and olds[0].text != news[0].text:
            # One string (or comment) against one: every line inside it that differs (a docstring or a block comment
            # spans many lines), each of which must be explained.
            pairs = _differing_lines(olds[0], news[0], old_lines, new_lines)
        if pairs is not None:
            for lo, ln, old_text, new_text in pairs:
                old_line = old_lines[lo - 1].strip() if 1 <= lo <= len(old_lines) else old_text
                new_line = new_lines[ln - 1].strip() if 1 <= ln <= len(new_lines) else new_text
                hit = None
                for idx, (path, e_old, e_new, reason) in enumerate(explained):
                    if path == result.path and e_old == old_line and e_new == new_line:
                        hit = idx
                        result.used.add(idx)
                        result.byhand.append((e_old, e_new, reason))
                if hit is None:
                    result.errors.append((ln, f"differs from the old file: was {_trim(old_line)}; now {_trim(new_line)}"))
            continue
        hit = None
        for idx, (path, old_line, new_line, reason) in enumerate(explained):
            if path != result.path:
                continue
            if (old_line in old_texts or (not old_texts and old_line in ("", "-"))) and \
                    (new_line in new_texts or (not new_texts and new_line in ("", "-"))):
                hit = idx
                result.used.add(idx)
                result.byhand.append((old_line, new_line, reason))
        if hit is not None:
            continue
        line = at_line or next((i.line for i in news if i.line), next((i.line for i in olds if i.line), 0))
        was = " | ".join(_trim(t) for t in old_texts) or "(nothing)"
        now = " | ".join(_trim(t) for t in new_texts) or "(nothing)"
        result.errors.append((line, f"differs from the old file: was {was}; now {now}"))


def _differing_lines(old, new, old_lines, new_lines):
    """The (old line number, new line number, old text, new text) of each line that differs, slashes and case aside, or
    None where the two texts do not split into the same number of lines."""
    a, b = old.text.split("\n"), new.text.split("\n")
    if len(a) != len(b):
        return None
    norm = lambda t: re.sub(r"[\\/]+", "/", t).lower().strip()
    out = []
    for k, (x, y) in enumerate(zip(a, b)):
        if norm(x) != norm(y):
            out.append((old.line + k, new.line + k, x.strip(), y.strip()))
    return out


def _trim(s):
    return s if len(s) <= 100 else s[:97] + "..."


def _classify_pair(result, old, new):
    if old.kind not in ("S", "K"):
        return
    counted = bool(new.spans)
    if new.alive and not old.alive:
        result.errors.append((new.line, f"a dollar sign or backtick came alive in {_trim(new.text)!r} (the old text was literal)"))
        return
    if not counted:
        if old.text != new.text:
            result.errors.append((new.line, f"text changed outside a replaced path: {_trim(old.text)!r} -> {_trim(new.text)!r}"))
        elif old.kind == "S" and old.dq != new.dq and (new.alive or old.alive):
            result.errors.append((new.line, f"quotes changed on a string that holds a dollar sign or backtick: {_trim(new.text)!r}"))
        return
    result.paths += 1
    how = classify(old, new)
    if how is None:
        result.errors.append((new.line, f"replaced path differs from the old text: {_trim(old.text)!r} -> {_trim(new.text)!r}"))
    elif how == "exact":
        result.exact += 1
    elif how == "slash":
        result.slash.append((new.line, old.text, new.text))
    else:
        result.case.append((new.line, old.text, new.text))


def compare(path, old, new, values, explained=()):
    """Compares an old script text with the new one. `path` (with a .py, .ps1 or .sh suffix) names the language."""
    result = Result(path)
    ext = os.path.splitext(path)[1].lower()
    try:
        if ext == ".py":
            old_tree = ast.parse(old)
            oi, oc = python_items(old, values, False)
            ni, nc = python_items(new, values, True, old_tree)
        elif ext == ".ps1":
            oi, oc = ps_items(old, values, False)
            ni, nc = ps_items(new, values, True)
        elif ext == ".sh":
            oi, oc = sh_items(old, values, False)
            ni, nc = sh_items(new, values, True)
        else:
            result.errors.append((0, "not a .py, .ps1 or .sh script"))
            return result
    except KeyError as e:
        result.errors.append((0, f"the key {e.args[0]!r} has no value (settings file, TIANWEN_{e.args[0].upper()}, or --value)"))
        return result
    except SyntaxError as e:
        result.errors.append((e.lineno or 0, f"does not parse: {e.msg}"))
        return result
    ol, nl = lines_of(old), lines_of(new)
    compare_items(result, oi, ni, ol, nl, explained)
    compare_items(result, oc, nc, ol, nl, explained)
    return result


# ---------------------------------------------------------------- the files

def git(*args):
    p = subprocess.run(["git", "-C", REPO, *args], capture_output=True, text=True, encoding="utf-8", errors="replace",
                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if p.returncode:
        raise SystemExit(f"git {' '.join(args)}: {p.stderr.strip()}")
    return p.stdout


def git_bash():
    """Git's bash: on Windows a bare bash is WSL's, so find Git from `git --exec-path` (as test_machine_paths.py does)."""
    if sys.platform != "win32":
        return shutil.which("bash")
    exec_path = git("--exec-path").strip()
    root = os.path.dirname(os.path.dirname(os.path.dirname(exec_path)))
    for rel in ("bin", os.path.join("usr", "bin")):
        candidate = os.path.join(root, rel, "bash.exe")
        if os.path.isfile(candidate):
            return candidate
    return None


def _quiet(args, **kw):
    return subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace",
                          creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0), **kw)


def parse_errors(files):
    """Every changed script must parse: Python by ast, bash by `bash -n` (Git's), PowerShell by its own parser."""
    errors = []
    bash = None
    ps = [f for f in files if f.endswith(".ps1")]
    for f in files:
        full = os.path.join(REPO, f)
        if f.endswith(".py"):
            try:
                with open(full, encoding="utf-8") as fh:
                    ast.parse(fh.read(), f)
            except SyntaxError as e:
                errors.append(f"{f}:{e.lineno}: does not parse: {e.msg}")
        elif f.endswith(".sh"):
            bash = bash or git_bash()
            if not bash:
                errors.append(f"{f}: no Git bash found for bash -n")
                continue
            p = _quiet([bash, "-n", f.replace("\\", "/")], cwd=REPO)
            if p.returncode:
                errors.append(f"{f}: bash -n: {p.stderr.strip()}")
    pwsh = shutil.which("pwsh")
    if ps and not pwsh:
        errors.append("no pwsh on PATH to parse the changed .ps1 files")
    elif ps:
        # `pwsh -Command <text> <files>` appends the files to the command text instead of passing $args, so the list
        # goes through an environment variable, one path per line.
        script = ("$bad = 0; foreach ($f in ($env:PROOF_PARSE_FILES -split \"`n\")) { if (-not $f) { continue }; $t = $null; $e = $null; "
                  "[System.Management.Automation.Language.Parser]::ParseFile($f, [ref]$t, [ref]$e) | Out-Null; "
                  "foreach ($x in $e) { \"$f`:$($x.Extent.StartLineNumber): $($x.Message)\"; $bad = 1 } }; exit $bad")
        env = dict(os.environ, PROOF_PARSE_FILES="\n".join(os.path.join(REPO, f) for f in ps))
        p = _quiet([pwsh, "-NoProfile", "-NonInteractive", "-Command", script], env=env)
        lines = [l.strip() for l in p.stdout.splitlines() if l.strip()]
        if p.returncode:
            if lines:
                errors.extend("does not parse: " + l for l in lines)
            else:
                errors.append("the PowerShell parser failed with no per-file line: " + (p.stderr.strip() or f"exit {p.returncode}"))
    return errors


def read_tsv(name, columns):
    path = os.path.join(HERE, name)
    rows = []
    if not os.path.isfile(path):
        return rows
    with open(path, encoding="utf-8") as f:
        for n, line in enumerate(f.read().splitlines(), 1):
            if not line.strip() or line.startswith("#"):
                continue
            parts = line.split("\t")
            if len(parts) != columns or not all(p.strip() for p in parts[columns - 1:]):
                raise SystemExit(f"{name}:{n}: expected {columns} tab-separated columns, the last one a reason")
            rows.append(tuple(p.strip() if i < columns - 1 else p.strip() for i, p in enumerate(parts)))
    return rows


def known_values(overrides):
    sys.path.insert(0, DENOISE)
    import json
    import machine_paths
    keys = [k for k in json.load(open(EXAMPLE, encoding="utf-8")) if not k.startswith("_")]
    values = {}
    for k in keys:
        try:
            values[k] = machine_paths.machine_path(k)
        except SystemExit:
            pass
    for o in overrides or []:
        if "=" not in o:
            raise SystemExit(f"--value {o}: expected key=path")
        k, v = o.split("=", 1)
        values[k] = v
    return values


def drive_paths(text):
    return len(DRIVE_PATH.findall(text))


def done_errors(folders):
    left = {f: int(c) for f, c, _ in read_tsv("left.tsv", 3)}
    errors = []
    for folder in folders:
        listed = git("ls-files", "--", folder).splitlines()
        for f in listed:
            if not f.endswith(SCRIPT_SUFFIXES):
                continue
            full = os.path.join(REPO, f)
            if not os.path.isfile(full):
                continue
            with open(full, encoding="utf-8", errors="replace") as fh:
                n = drive_paths(fh.read())
            if n and left.get(f) != n:
                errors.append(f"{f}: holds {n} drive path(s) and left.tsv lists {left.get(f, 'none')}")
    return errors


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--base", help="the commit to compare with (default: the merge-base with origin/main)")
    ap.add_argument("--value", action="append", help="key=path, for a key the settings file does not hold yet")
    ap.add_argument("--done", action="append", default=[], help="a folder in which no script may hold a drive path left.tsv does not list")
    args = ap.parse_args(argv)

    values = known_values(args.value)
    base = args.base or git("merge-base", "HEAD", "origin/main").strip()
    changed = [f for f in git("diff", "--name-only", "--diff-filter=M", base, "--").splitlines() if f.endswith(SCRIPT_SUFFIXES)]
    explained = read_tsv("explained.tsv", 4)

    failed = False
    results = []
    for f in changed:
        old = git("show", f"{base}:{f}")
        with open(os.path.join(REPO, f), encoding="utf-8", newline="") as fh:
            new = fh.read().replace("\r\n", "\n")
        results.append(compare(f, old.replace("\r\n", "\n"), new, values, explained))

    folders = {}
    for r in results:
        folders.setdefault(os.path.dirname(r.path).replace("\\", "/"), []).append(r)
    for folder in sorted(folders):
        rs = folders[folder]
        paths = sum(r.paths for r in rs)
        exact = sum(r.exact for r in rs)
        slash = [(r.path, *x) for r in rs for x in r.slash]
        case = [(r.path, *x) for r in rs for x in r.case]
        print(f"{folder}: {len(rs)} file(s), {paths} path(s) compared, {exact} exactly equal, "
              f"{len(slash)} differing only in slashes, {len(case)} differing only in letter case")
        for p, line, old, new in slash:
            print(f"  slashes  {p}:{line}  {old}  ->  {new}")
        for p, line, old, new in case:
            print(f"  case     {p}:{line}  {old}  ->  {new}")
        for r in rs:
            for old_line, new_line, reason in r.byhand:
                print(f"  by hand  {r.path}  old: {old_line}  new: {new_line}  ({reason})")
            for line, msg in r.errors:
                failed = True
                print(f"  ERROR    {r.path}:{line}: {msg}")

    used = {i for r in results for i in r.used}
    changed_set = set(changed)
    for i, (path, old_line, new_line, reason) in enumerate(explained):
        if path in changed_set and i not in used:
            failed = True
            print(f"ERROR explained.tsv: the entry for {path} (old: {old_line}; new: {new_line}) matches nothing")

    for e in parse_errors(changed):
        failed = True
        print(f"ERROR {e}")
    for e in done_errors(args.done):
        failed = True
        print(f"ERROR {e}")
    if not changed:
        print("no changed .ps1, .py or .sh scripts against", base[:12])
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
