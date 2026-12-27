#!/usr/bin/env python3
"""Take the Bash tool calls out of Claude Code transcripts, one record per event.

Writes <out>/events.jsonl.gz, readable by the user only. Keep <out> outside the repository and
delete it when the replay is done: transcripts can hold secrets and private names.

Every tool_use id counts once, over all files: a transcript logs calls again around a compaction,
and a resumed session copies its history into a new file. The model is the one named by the
assistant message that made the call.

Records, in session order ("s" is the transcript, "n" the number of assistant messages so far):
  {"k":"call","s","n","id","m":model,"cwd","cmd"}
  {"k":"out","s","n","id","text","code","cut"}   what the call printed; code null = not known
  {"k":"use","s","n","text"}                     the input of any other tool call
  {"k":"see","s","n","text"}                     other text the agent got: tool results, prompts
  {"k":"compact","s","n"}                        the context was summarized here
  {"k":"end","s","n"}
"""
import argparse
import collections
import gzip
import json
import os
import re
import sys

SECRET = re.compile(
    r"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(?:-----END [A-Z ]*PRIVATE KEY-----|\Z)"
    r"|\b(?:sk-[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_\w{20,}|AKIA[0-9A-Z]{16}"
    r"|xox[abprs]-[A-Za-z0-9-]{10,}|npm_[A-Za-z0-9]{30,}|eyJ[\w-]{10,}\.[\w-]{10,}\.[\w-]*)"
    r"|(?i:(?<=bearer )[\w.~+/-]{16,})"
    r"|(?i:(?<=password=)[^\s'\"&;]{6,}|(?<=token=)[\w.-]{16,})", re.S)
EXIT = re.compile(r"\AExit code (\d+)\n?")


def scrub(text):
    """Blank what looks like a credential, keeping its length so that sizes stay right."""
    return SECRET.sub(lambda m: "X" * len(m.group()), text)


def result_text(block):
    content = block.get("content")
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        return "".join(p.get("text", "") for p in content if isinstance(p, dict))
    return ""


def read_result(block, record):
    """(text, exit code or None, whether the text is cut) of a Bash result; None = no output known."""
    text = result_text(block)
    extra = record.get("toolUseResult")
    extra = extra if isinstance(extra, dict) else {}
    if extra.get("backgroundTaskId") or extra.get("isImage"):
        return None
    if extra.get("interrupted"):
        return None
    if block.get("is_error"):
        m = EXIT.match(text)
        # An error without an exit code is a refusal or a time limit, not output of the command.
        return (text[m.end():], int(m.group(1)), len(text) >= 29000 or "<persisted-output>" in text[:200]) if m else None
    cut = "<persisted-output>" in text[:200]
    if "stdout" in extra:
        out, err = extra.get("stdout") or "", extra.get("stderr") or ""
        text = out + ("\n" if out and err and not out.endswith("\n") else "") + err
    elif cut:
        return None
    return text, 0, cut


def sight(messages, text):
    return {"k": "see", "n": len(messages), "text": scrub(text[:60000])}


def session_events(path, models, brief, seen, stats):
    """The events of one transcript, or [] when no call of the chosen models starts in it."""
    events, waiting, messages, chosen = [], set(), set(), False
    here = set()  # what this transcript has logged: a resumed session's copy of its history is news to its own agent
    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            if '"message"' not in line and "compact_boundary" not in line:
                continue
            try:
                record = json.loads(line)
            except ValueError:
                stats["unreadable lines"] += 1
                continue
            if not isinstance(record, dict):
                continue
            if record.get("type") == "system" and record.get("subtype") == "compact_boundary":
                events.append({"k": "compact", "n": len(messages)})
                continue
            message = record.get("message")
            if not isinstance(message, dict):
                continue
            if record.get("type") == "assistant" and message.get("id"):
                messages.add(message["id"])
            content = message.get("content")
            uuid = record.get("uuid")
            fresh = uuid is None or uuid not in here  # a compaction logs messages again
            here.add(uuid)
            if isinstance(content, str) and fresh:
                events.append(sight(messages, content))
            if not isinstance(content, list):
                continue
            for block in content:
                if not isinstance(block, dict):
                    continue
                if block.get("type") == "tool_use":
                    key, given = block.get("id"), block.get("input")
                    if not key or not isinstance(given, dict):
                        continue
                    model = message.get("model") or "?"
                    bash = block.get("name") == "Bash" and isinstance(given.get("command"), str)
                    if bash and key in seen:
                        stats["repeats of " + model] += 1
                        if key not in here:  # counted in another transcript, but this agent knows it and its output
                            here.add(key)
                            events.append({"k": "see", "n": len(messages), "text": scrub(given["command"])})
                        continue
                    if key in here:
                        continue
                    here.add(key)
                    if bash:
                        seen.add(key)
                        stats["calls of " + model] += 1
                    if bash and model in models:
                        chosen = True
                        waiting.add(key)
                        events.append({"k": "call", "n": len(messages), "id": key, "m": model,
                                       "cwd": record.get("cwd") or "", "cmd": scrub(given["command"])})
                    else:
                        text = "\n".join(v if isinstance(v, str) else json.dumps(v)
                                         for v in given.values())
                        events.append({"k": "use", "n": len(messages), "text": scrub(text[:20000])})
                elif block.get("type") == "tool_result" and block.get("tool_use_id") in waiting:
                    waiting.discard(block["tool_use_id"])
                    got = read_result(block, record)
                    if got:
                        text, code, cut = got
                        events.append({"k": "out", "n": len(messages), "id": block["tool_use_id"],
                                       "text": scrub(text), "code": code, "cut": cut})
                elif fresh and block.get("type") == "tool_result":
                    events.append(sight(messages, result_text(block)))
                elif fresh and block.get("type") == "text":
                    events.append(sight(messages, block.get("text") or ""))
    if not chosen:
        return []
    if not any(e["k"] == "call" and e["m"] not in brief for e in events):
        return [e for e in events if e["k"] == "call"]
    events.append({"k": "end", "n": len(messages)})
    return events


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("transcripts", help="folder that holds the .jsonl transcripts")
    ap.add_argument("out", help="folder for the extracted set, outside the repository")
    ap.add_argument("--model", action="append", required=True, help="may be given more than once")
    ap.add_argument("--commands-only", action="append", default=[], metavar="MODEL",
                    help="take this model's commands but not its sessions' text")
    ap.add_argument("--since", type=float, default=0, help="skip files last written before this Unix time")
    args = ap.parse_args()

    here = os.path.realpath(os.path.join(os.path.dirname(__file__), "..", ".."))
    if (os.path.realpath(args.out) + os.sep).startswith(here + os.sep):
        sys.exit("extract.py: the extracted set must stay outside the repository")
    os.umask(0o077)
    os.makedirs(args.out, exist_ok=True)
    os.chmod(args.out, 0o700)

    files = []
    for folder, _, names in os.walk(args.transcripts):
        for name in names:
            path = os.path.join(folder, name)
            if name.endswith(".jsonl"):
                try:
                    at = os.path.getmtime(path)
                except OSError:
                    continue
                if at >= args.since:
                    files.append((at, path))
    files.sort()  # oldest first: a resumed session's copy comes after the original
    seen, stats = set(), collections.Counter(files=len(files))
    with gzip.open(os.path.join(args.out, "events.jsonl.gz"), "wt", encoding="utf-8", compresslevel=3) as out:
        for number, (_, path) in enumerate(files):
            try:
                events = session_events(path, set(args.model) | set(args.commands_only),
                                        set(args.commands_only), seen, stats)
            except OSError:
                stats["unreadable files"] += 1
                continue
            for event in events:
                event["s"] = number
                # surrogates come from broken text in a transcript; the reader must not trip on them
                out.write(json.dumps(event) + "\n")
    for name, count in sorted(stats.items()):
        print(f"{name}: {count}")


if __name__ == "__main__":
    main()
