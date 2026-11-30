#!/usr/bin/env python3
"""Block until the loop writes a new result line to _userdata/loop/log.md, then print it and exit.

Used two ways (both share the read offset with hook_new_results.py, so a line is delivered once):
  * Stop hook with asyncRewake (--hook): exit code 2 + lines on stderr wake the model even when the user is silent.
    Only one waiter runs at a time (pid lock); later Stop events exit 0 at once.
  * in-session background command (no args): prints the lines on stdout and exits 0.
No time limit: it waits as long as it takes.
"""
import os, re, sys, time

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOG = f"{ROOT}/_userdata/loop/log.md"
OFF = f"{ROOT}/_userdata/loop/auto/hook_offset"
LOCK = f"{ROOT}/_userdata/loop/auto/waiter.pid"
KEY = re.compile(r"PROBE|decision|REPORT|BLOCKED|collect stop|becomes the base|rollback|combat candidate|BASELINE|run candidate")


def alive(pid):
    try:
        os.kill(pid, 0)
        return True
    except OSError:
        return False


def main():
    hook = "--hook" in sys.argv
    try:
        other = int(open(LOCK).read().strip())
        if other != os.getpid() and alive(other):
            return 0  # a waiter is already armed
    except (OSError, ValueError):
        pass
    open(LOCK, "w").write(str(os.getpid()))
    try:
        while True:
            size = os.path.getsize(LOG) if os.path.exists(LOG) else 0
            try:
                off = int(open(OFF).read().strip())
            except (OSError, ValueError):
                off = size
                open(OFF, "w").write(str(off))
            if off > size:
                off = 0
            if size > off:
                with open(LOG, "rb") as f:
                    f.seek(off)
                    new = f.read(size - off).decode("utf-8", errors="replace")
                open(OFF, "w").write(str(size))
                lines = [l for l in new.splitlines() if KEY.search(l)]
                if lines:
                    msg = ("[loop result - report it to the user in Korean now]\n" + "\n".join(lines[-40:]))
                    if hook:
                        print(msg, file=sys.stderr)
                        return 2
                    print(msg)
                    return 0
            time.sleep(10)
    finally:
        try:
            if int(open(LOCK).read().strip()) == os.getpid():
                os.remove(LOCK)
        except (OSError, ValueError):
            pass


if __name__ == "__main__":
    sys.exit(main())
