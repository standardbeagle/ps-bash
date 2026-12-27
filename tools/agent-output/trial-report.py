#!/usr/bin/env python3
"""What lanes of the coordinator spent and finished, to compare lanes with and without agent-output-hook.py.

  trial-report.py --since 2026-12-28T00:00 [--until ...] LANE [LANE ...]      times are local

Cost and turns come from the lane's turns.jsonl. Shell calls and text come from the transcripts of those turns and
their subagents, each tool call counted once. A finished task is a pull request that a turn in the window opened with
`gh pr create` and that is merged by now. A second fetch is a command that names a saved whole result: this hook's
file or Claude Code's own.
"""
import argparse
import collections
import datetime
import glob
import json
import os
import re
import subprocess

LANES = os.path.expanduser('~/.local/state/coordinator/lanes')
PROJECTS = os.path.expanduser('~/.claude/projects')
PULL = re.compile(r'https://github\.com/[\w.-]+/[\w.-]+/pull/\d+')


def turns(lane, since, until):
    with open(f'{LANES}/{lane}/turns.jsonl') as f:
        return [t for t in map(json.loads, f) if since <= t['at'] < until]


def shell_calls(session):
    """(command, characters the agent saw) of every shell call of a session, once."""
    asked, seen = {}, {}
    paths = glob.glob(f'{PROJECTS}/*/{session}.jsonl')
    for path in paths + glob.glob(f'{PROJECTS}/*/{session}/**/*.jsonl', recursive=True):
        with open(path, errors='replace') as f:
            for line in f:
                if '"tool_use"' not in line and '"tool_result"' not in line:
                    continue
                content = (json.loads(line).get('message') or {}).get('content')
                for block in content if isinstance(content, list) else []:
                    if block.get('type') == 'tool_use' and block['name'] == 'Bash':
                        asked[block['id']] = block['input'].get('command', '')
                    elif block.get('type') == 'tool_result':
                        text = block.get('content') or ''
                        seen[block['tool_use_id']] = text if isinstance(text, str) else ''.join(
                            part.get('text', '') for part in text)
    return [(command, seen[call]) for call, command in asked.items() if call in seen]


def merged(url):
    run = subprocess.run(['gh', 'pr', 'view', url, '--json', 'state', '--jq', '.state'], capture_output=True, text=True)
    if run.returncode:
        raise SystemExit(f'cannot read the state of {url}: {run.stderr.strip()}')
    return run.stdout.strip() == 'MERGED'


def report(lane, since, until):
    count, pulls = collections.Counter(), set()
    for turn in turns(lane, since, until):
        count['turns'] += 1
        count['cost'] += turn['cost'] or 0
        for command, text in shell_calls(turn['session']) if turn.get('session') else []:
            count['calls'] += 1
            count['chars'] += len(text)
            count['cut'] += '[agent-output: ' in text
            count['fetched again'] += 'ps-bash/agent-output/' in command or '/tool-results/' in command
            if 'gh pr create' in command:
                pulls.update(PULL.findall(text))
    count['finished'] = sum(map(merged, pulls))
    return count


def show(name, c):
    done = c['finished'] or float('nan')
    print(f"{name:16}{c['turns']:6}{c['cost']:9.2f}{c['finished']:6}{c['cost'] / done:10.2f}{c['calls'] / done:11.0f}"
          f"{c['chars'] / done / 1000:11.0f}{c['chars'] / (c['calls'] or 1):11.0f}{c['cut']:6}{c['fetched again']:9}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--since', required=True)
    parser.add_argument('--until', default=datetime.datetime.now().isoformat())
    parser.add_argument('lanes', nargs='+', metavar='LANE')
    args = parser.parse_args()
    since, until = (datetime.datetime.fromisoformat(t).timestamp() for t in (args.since, args.until))
    print(f"{'lane':16}{'turns':>6}{'cost $':>9}{'done':>6}{'$ / done':>10}{'calls/done':>11}{'kchar/done':>11}"
          f"{'char/call':>11}{'cut':>6}{'fetched':>9}")
    total = collections.Counter()
    for lane in args.lanes:
        count = report(lane, since, until)
        total += count
        show(lane, count)
    show('together', total)


if __name__ == '__main__':
    main()
