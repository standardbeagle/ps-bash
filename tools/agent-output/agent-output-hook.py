#!/usr/bin/python3 -IS
"""Claude Code PostToolUse hook for Bash: shorten a long result for the agent, keep the whole in a private file.

Over the limit the agent sees the beginning and the end on whole lines, every error and failed test between them, and
one line naming what is left out and the command that shows it. Anything else, and any fault here, leaves the
result as it was. Rules, settings and measurements: docs/specs/agent-output.md.
"""
import contextlib
import json
import os
import re
import shlex
import sys
import time

LIMIT_NAME = 'AGENT_OUTPUT_MAX_CHARS'  # in the command, the session's environment or settings.json "env"; 0 = off
LIMIT = 12_000
WORTH = 2_000               # a cut that saves less than this is not worth the risk of a second fetch
PIECE = 28_000              # the most to show, here or by one command, before Claude Code itself cuts at 30,000
LARGEST = 300_000           # bytes, for the time it takes; longer results keep Claude Code's own preview and file
KEEP_SECONDS = 3 * 86_400
KEEP_BYTES = 100_000_000
TIDY_SECONDS = 600
STORE = 'ps-bash/agent-output'

# Any line with one of these words is kept, also where it is only code about errors: a stricter pattern saved one
# percent more and could miss a real error.
ERROR_WORDS = (
    'error', 'fail', 'warn', 'exception', 'fatal', 'panic', 'traceback', 'assert', 'expected', 'actual:', 'cannot',
    'could not', 'unable to', 'not found', 'no such', 'denied', 'undefined', 'unresolved', 'unhandled', 'abort',
    'segmentation', 'core dumped', 'timed out', 'not ok', 'conflict', 'killed', 'refused', 'rejected', 'exit code',
    'exited with', 'code 1', 'notexist', 'notfound', 'missing', 'invalid', 'unexpected', 'received:',
    '●', '✗', '✘', '✕', '×', '❌')
SEARCH_HIT = re.compile(r'((?:[\w.@+~-]*/)*[\w.@+-]+\.\w+)(:\d+:)')
NUMBERED = re.compile(r'\d+:')
SWITCH = re.compile(rf'(?:^|[;&|(\n]|\bexport|\benv)\s*(?:\w+=\S*\s+)*{LIMIT_NAME}=(\d+)')
SAVED = re.compile(STORE + r'/[\da-f]+-[\da-f]+\.txt')


def error_lines(lines, start, end):
    """Numbers of the lines in [start, end) that report an error or belong to one."""
    kept, lower = set(), '\n'.join(lines[start:end]).lower()
    words = [word for word in ERROR_WORDS if word in lower]
    for n, line in enumerate(lower.split('\n'), start):
        if not any(word in line for word in words) and not lines[n].startswith('E  '):  # pytest's error lines
            continue
        kept.add(n)
        indent = len(lines[n]) - len(lines[n].lstrip())
        for follow in range(n + 1, end):  # its message, values and stack stand under it
            line = lines[follow]
            if not line.strip():
                break
            kept.add(follow)
            if len(line) - len(line.lstrip()) <= indent:  # under a stack this is the error; else one line too many
                break
    return kept


def render(lines):
    """The same lines in fewer characters: a path once per file, runs of equal lines counted, no trailing blanks."""
    out, path, n = [], None, 0
    fold = not any(map(NUMBERED.match, lines))  # such a line would seem to belong to the path above it
    while n < len(lines):
        line, same = lines[n].rstrip(), n + 1
        while same < len(lines) and lines[same].rstrip() == line:
            same += 1
        hit = fold and SEARCH_HIT.match(line)
        if hit and hit[1] != path:
            after = SEARCH_HIT.match(lines[same]) if same < len(lines) else None
            path = hit[1] if after and after[1] == hit[1] else None
            if path:
                out.append(path)
        elif not hit:
            path = None
        out.append(line[len(path) + 1:] if path else line)
        mark = f'[the line above {same - n - 1} more times]'
        if (same - n - 1) * (len(line) + 1) > len(mark) + 1:
            out.append(mark)
        else:
            out.extend(out[-1:] * (same - n - 1))
        n = same
    return '\n'.join(out)


def shorten(text, limit, saved):
    """What the agent sees of text, whose whole is in the file saved; None when it should see text itself."""
    if len(text) <= limit:
        return None
    lines = text.split('\n')
    mark = f'[agent-output: same lines in fewer characters; exactly as printed: {shlex.quote(saved)}]'
    short = f'{mark}\n{render(lines)}'
    if len(short) > limit:
        head = size = 0
        while size + len(lines[head]) < limit * 2 // 3:
            size += len(lines[head]) + 1
            head += 1
        tail, size = len(lines), 0
        while tail > head and size + len(lines[tail - 1]) < limit // 3:
            tail -= 1
            size += len(lines[tail]) + 1
        if not head or tail == len(lines):  # a line too long to show whole: nothing useful would be left
            return None
        short = with_gaps(lines, head, tail, saved) or short
    return short if len(short) <= min(len(text) - WORTH, PIECE) else None


def with_gaps(lines, head, tail, saved):
    """Both ends and the error lines between them; None when that is everything."""
    kept = error_lines(lines, head, tail)
    gaps, n = [], head
    while n < tail:
        end = n
        while end < tail and end not in kept:
            end += 1
        if sum(len(line) + 1 for line in lines[n:end]) > 200:  # a shorter gap costs as much to name as to show
            gaps.append((n, end))
        n = end + 1
    if not gaps:
        return None
    out, shown = [], 0
    for n, (start, end) in enumerate(gaps):
        if start > shown:
            out.append(render(lines[shown:start]))
        out.append(f'[agent-output: lines {start + 1}-{end} left out]' if n else first_mark(lines, gaps, saved))
        shown = end
    if shown < len(lines):
        out.append(render(lines[shown:]))
    return '\n'.join(out)


def first_mark(lines, gaps, saved):
    start, last = gaps[0][0], gaps[-1][1]
    size = end = 0
    for end in range(start, last):
        size += len(lines[end]) + 1
        if size > PIECE and end > start:
            break
    else:
        end = last
    count = sum(b - a for a, b in gaps)
    where = f'lines {start + 1}-{gaps[0][1]}' + (f' first, {len(gaps)} parts in all' if len(gaps) > 1 else '')
    more = f' (then on to line {last}, under 30,000 characters at a time)' if end < last else ''
    return (f'[agent-output: {count} of {len(lines)} lines left out: {where}; lines with error words are kept. '
            f"To see them: sed -n '{start + 1},{end}p' {shlex.quote(saved)}{more}]")


def save(data, saved):
    folder = os.path.dirname(saved)
    os.makedirs(folder, mode=0o700, exist_ok=True)
    os.chmod(folder, 0o700)
    with os.fdopen(os.open(saved, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600), 'wb') as f:
        f.write(data)
    tidy(folder)


def tidy(folder):
    """Every ten minutes at most: remove files past their age, then the oldest until the rest fits."""
    now, stamp = time.time(), os.path.join(folder, '.tidied')
    try:
        if now - os.stat(stamp).st_mtime < TIDY_SECONDS:
            return
    except FileNotFoundError:
        pass
    os.close(os.open(stamp, os.O_WRONLY | os.O_CREAT | os.O_NOFOLLOW, 0o600))
    os.utime(stamp)
    files, total = [], 0
    with os.scandir(folder) as entries:
        for entry in entries:
            if entry.name.endswith('.txt'):
                with contextlib.suppress(FileNotFoundError):  # another session's hook was first
                    files.append((entry.stat(follow_symlinks=False), entry.path))
    for stat, path in sorted(files, key=lambda f: -f[0].st_mtime):
        total += stat.st_size
        if now - stat.st_mtime > KEEP_SECONDS or total > KEEP_BYTES:
            with contextlib.suppress(FileNotFoundError):
                os.unlink(path)


def limit_for(command):
    asked = SWITCH.search(command)
    return int(asked[1] if asked else os.environ.get(LIMIT_NAME) or LIMIT)


def replacement(event):
    """The tool result to show instead, or None to leave it."""
    result, command = event['tool_response'], event['tool_input']['command']
    limit = limit_for(command)
    if not limit or result.get('isImage') or SAVED.search(command):
        return None
    text, whole = result['stdout'], result.get('persistedOutputPath')
    if len(text) <= limit:
        return None
    if whole:  # over 30,000 characters stdout is only the beginning
        if os.path.getsize(whole) > LARGEST:
            return None
        with open(whole, 'rb') as f:
            data = f.read()
        text = data.decode(errors='replace')
    else:
        data = text.encode()
    home = os.environ.get('XDG_CACHE_HOME') or os.path.join(os.environ['HOME'], '.cache')
    saved = os.path.join(home, STORE, f'{time.time_ns():x}-{os.getpid():x}.txt')
    short = shorten(text, limit, saved)
    if short is None:
        return None
    save(data, saved)
    kept = {k: v for k, v in result.items() if k not in ('persistedOutputPath', 'persistedOutputSize')}
    return {**kept, 'stdout': short}


def main():
    try:
        result = replacement(json.loads(sys.stdin.buffer.read()))
        answer = json.dumps({'hookSpecificOutput': {'hookEventName': 'PostToolUse', 'updatedToolOutput': result}})
    except Exception as fault:  # no answer leaves the result as it was; the message must not carry any of it
        sys.exit(f'agent-output: result left as it was: {type(fault).__name__} at line {fault.__traceback__.tb_lineno}')
    if result:
        print(answer)


if __name__ == '__main__':
    main()
