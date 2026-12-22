#!/usr/bin/python3
import json
import os
import re
import sys

ROOT = os.path.realpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
DATE = r"\d{4}-\d{2}-\d{2}"
BODY = (re.compile(rf"data/[a-z]{{2}}/{DATE}/\d+\.json"), "data/<lang>/<date>/<id>.json")
EN_BODY = (re.compile(rf"data/en/{DATE}/\d+\.json"), "data/en/<date>/<id>.json")
NEW_COMMENTS = (re.compile(rf"data/[a-z]{{2}}/{DATE}/\d+\.comments\.new\.json"), "data/<lang>/<date>/<id>.comments.new.json")
PAGE_TEXT = re.compile(r"\.build/read-page/[\w.-]+\.txt")
SOURCE_NOTE = (re.compile(r"\.build/read-page/\d+\.txt"), ".build/read-page/<id>.txt")
EDITION_FOLDER = re.compile(rf"data/[a-z]{{2}}/{DATE}")
READABLE = re.compile(rf"(data/(raw|[a-z]{{2}})/|\.build/read-page/|\.claude/(agents|skills)/|src/).*|[\w.-]+\.md")

RULES = {
    "hn-paper-article": {"commands": {"read-page", "validate"}, "write": [BODY, SOURCE_NOTE]},
    "hn-paper-article-translate": {"commands": {"validate"}, "write": [BODY]},
    "hn-paper-article-review": {"commands": {"validate"}, "write": [BODY]},
    "hn-paper-comments": {"commands": {"merge-comments", "validate"}, "write": [NEW_COMMENTS]},
    "hn-paper-article-english": {"commands": {"validate-en"}, "write": [EN_BODY]},
}

DOTNET = ["dotnet", "run", "--project", "src/HnPaper.Web", "--"]
VALIDATE_ARG = re.compile(rf"{DATE}|\d+|--part|body|comments|--lang|[a-z]{{2}}")
MERGE_ARG = re.compile(rf"{DATE}|\d+|--lang|[a-z]{{2}}")
VIEWERS = {"ls", "cat", "head", "tail", "wc", "grep"}
VIEWER_OPTION = re.compile(r"-[A-Za-z0-9]+|\d+")
GREP_OPTION = re.compile(r"-[incowxvhFE]+|-[ABCm]\d+")
GREP_CONTEXT = re.compile(r"-[ABCm]")
UNQUOTED = re.compile(r"[A-Za-z0-9_@%+=:,./-]")
OPERATORS = ("2>&1", "2>/dev/null", "&&", ";", "|")


class Refused(Exception):
    pass


class Operator(str):
    pass


def relative(path, cwd):
    full = os.path.realpath(os.path.join(cwd or ROOT, path))
    if full == ROOT:
        return ""
    return full[len(ROOT) + 1:] if full.startswith(ROOT + os.sep) else None


def tokenize(command):
    tokens, i = [], 0
    while i < len(command):
        if command[i] in " \t":
            i += 1
            continue
        operator = next((op for op in OPERATORS if command.startswith(op, i)), None)
        if operator:
            tokens.append(Operator(operator))
            i += len(operator)
            continue
        word = []
        while i < len(command) and command[i] not in " \t" and not any(command.startswith(op, i) for op in OPERATORS[2:]):
            c = command[i]
            if c in "'\"":
                end = command.find(c, i + 1)
                if end < 0:
                    raise Refused("an unclosed quote")
                inner = command[i + 1:end]
                if c == '"' and re.search(r"[$`\\!]", inner):
                    raise Refused("$, `, \\ or ! inside double quotes (use single quotes)")
                word.append(inner)
                i = end + 1
            elif UNQUOTED.fullmatch(c):
                word.append(c)
                i += 1
            else:
                raise Refused(f"the character {c!r} outside quotes")
        tokens.append("".join(word))
    return tokens


def split(tokens, *operators):
    parts, current = [], []
    for token in tokens:
        if isinstance(token, Operator) and token in operators:
            parts.append(current)
            current = []
        else:
            current.append(token)
    parts.append(current)
    return parts


def grep_paths(args):
    i = 0
    while i < len(args):
        if GREP_CONTEXT.fullmatch(args[i]) and i + 1 < len(args) and args[i + 1].isdigit():
            i += 2
        elif GREP_OPTION.fullmatch(args[i]):
            i += 1
        else:
            break
    if i == len(args):
        raise Refused("`grep` without a pattern")
    if args[i].startswith("-") or any(w.startswith("-") for w in args[i + 1:]):
        raise Refused("a `grep` option other than -i -n -c -o -w -x -v -h -F -E and -A -B -C -m N, or one after the pattern")
    return args[i + 1:]


def check_viewer(words, cwd, piped):
    if words[0] == "grep":
        paths = grep_paths(words[1:])
    else:
        paths = [w for w in words[1:] if not VIEWER_OPTION.fullmatch(w)]
    if not paths and not piped:
        raise Refused(f"`{words[0]}` without a file")
    for path in paths:
        rel = relative(path, cwd)
        if rel is None or not READABLE.fullmatch(rel + ("/" if os.path.isdir(os.path.join(ROOT, rel)) else "")):
            raise Refused(f"`{words[0]}` on {path}")


def check_dotnet(words, commands):
    if words[:len(DOTNET)] != DOTNET or len(words) == len(DOTNET):
        raise Refused(f"`{' '.join(words[:6])}`")
    name, args = words[len(DOTNET)], words[len(DOTNET) + 1:]
    if name not in commands:
        raise Refused(f"the `{name}` command")
    if name == "read-page":
        if not args or not re.match(r"https?://", args[0]):
            raise Refused("read-page without an http(s) URL first")
        rest = args[1:]
        while rest:
            if len(rest) < 2 or rest[0] not in ("--out", "--click"):
                raise Refused(f"the read-page argument {rest[0]!r}")
            if rest[0] == "--out" and not PAGE_TEXT.fullmatch(relative(rest[1], ROOT) or ""):
                raise Refused(f"--out {rest[1]} (it must be .build/read-page/<name>.txt)")
            rest = rest[2:]
    else:
        pattern = VALIDATE_ARG if name == "validate" else MERGE_ARG
        for arg in args:
            if not pattern.fullmatch(arg):
                raise Refused(f"the {name} argument {arg!r}")


def check_bash(command, cwd, commands):
    if "\n" in command.strip():
        raise Refused("more than one line")
    for step in split(tokenize(command.strip()), "&&", ";"):
        stages = split(step, "|")
        for index, stage in enumerate(stages):
            words = [t for t in stage if not isinstance(t, Operator)]
            if not words:
                raise Refused("an empty command")
            if index > 0:
                if words[0] not in VIEWERS:
                    raise Refused(f"piping into `{words[0]}`")
                check_viewer(words, cwd, piped=True)
            elif words[0] == "sleep":
                if len(words) != 2 or not re.fullmatch(r"\d{1,2}", words[1]):
                    raise Refused("`sleep` longer than 99 seconds")
            elif words[0] == "cd":
                if len(words) != 2 or relative(words[1], cwd) != "":
                    raise Refused("`cd` to anywhere but the project root")
            elif words[0] == "mkdir":
                if len(words) != 3 or words[1] != "-p" or not EDITION_FOLDER.fullmatch(relative(words[2], cwd) or ""):
                    raise Refused("`mkdir` for anything but `mkdir -p data/<lang>/<date>`")
            elif words[0] in VIEWERS:
                check_viewer(words, cwd, piped=False)
            else:
                check_dotnet(words, commands)


def decide(agent, tool, tool_input, cwd, session):
    rules = RULES.get(agent)
    if rules is None:
        return f"no rules for the agent {agent!r}"
    if tool == "Bash":
        allowed = " | ".join(sorted(rules["commands"]))
        try:
            check_bash(str(tool_input.get("command", "")), cwd, rules["commands"])
        except Refused as refused:
            return (f"{refused}. Bash here runs only `dotnet run --project src/HnPaper.Web -- <{allowed}> ...` "
                    "(optionally `2>&1 | tail -n N`, `sleep N;` first, steps joined by `&&`), and ls/cat/head/tail/wc/grep on files under data/ "
                    "and .build/read-page/. Read files with the Read tool instead of a script; "
                    "`validate ... --part body` prints the body's character count.")
        return None
    if tool not in ("Read", "Write", "Edit"):
        return None
    path = str(tool_input.get("file_path", ""))
    rel = relative(path, cwd)
    if tool == "Read":
        own_results = session and f"{os.sep}{session}{os.sep}" in path and f"{os.sep}tool-results{os.sep}" in path \
            and os.path.realpath(path).startswith(os.path.realpath(os.path.expanduser("~/.claude/projects")) + os.sep)
        if own_results or (rel is not None and READABLE.fullmatch(rel)):
            return None
        return f"Read on {path}. This agent reads only the project's data/raw, data/<lang>, .build/read-page, .claude/agents and src."
    if rel is not None and any(pattern.fullmatch(rel) for pattern, _ in rules["write"]):
        return None
    shapes = " and ".join(shape for _, shape in rules["write"])
    return f"{tool} on {path}. This agent writes only {shapes} under the project root."


def main():
    if len(sys.argv) != 2:
        print("agent-gate.py needs the agent's name as its only argument.", file=sys.stderr)
        return 2
    call = json.load(sys.stdin)
    reason = decide(sys.argv[1], call.get("tool_name"), call.get("tool_input") or {}, call.get("cwd"), call.get("session_id"))
    if reason is None:
        return 0
    print(f"Blocked by .claude/hooks/agent-gate.py: {reason}", file=sys.stderr)
    return 2


if __name__ == "__main__":
    try:
        code = main()
    except Exception as error:
        print(f"Blocked by .claude/hooks/agent-gate.py: the gate itself failed ({type(error).__name__}: {error}).", file=sys.stderr)
        code = 2
    sys.exit(code)
