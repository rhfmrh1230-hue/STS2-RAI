#!/usr/bin/env python3
"""UserPromptSubmit hook: inject loop results written to _userdata/loop/log.md since the previous prompt, so finished
probes / decisions / round ends / errors are never left unreported. Remembers its read offset in
_userdata/loop/auto/hook_offset. Prints a hook JSON with additionalContext, or nothing when there is nothing new."""
import json, os, re, sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOG = f"{ROOT}/_userdata/loop/log.md"
OFF = f"{ROOT}/_userdata/loop/auto/hook_offset"
KEY = re.compile(r"PROBE|decision|REPORT|BLOCKED|collect stop|becomes the base|rollback|combat candidate|BASELINE|run candidate")

def main():
    if not os.path.exists(LOG):
        return
    size = os.path.getsize(LOG)
    try:
        off = int(open(OFF).read().strip())
    except (OSError, ValueError):
        off = size  # first run: start from now
    if off > size:
        off = 0
    with open(LOG, "rb") as f:
        f.seek(off)
        new = f.read().decode("utf-8", errors="replace")
    os.makedirs(os.path.dirname(OFF), exist_ok=True)
    open(OFF, "w").write(str(size))
    lines = [l for l in new.splitlines() if KEY.search(l)]
    if not lines:
        return
    text = ("[loop results since your previous message - report these to the user (in Korean) before anything else]\n"
            + "\n".join(lines[-40:]))
    print(json.dumps({"hookSpecificOutput": {"hookEventName": "UserPromptSubmit", "additionalContext": text}}))

if __name__ == "__main__":
    main()
