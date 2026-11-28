#!/usr/bin/env python3
"""Collect winning Slay the Spire 2 runs of one game build from op.gg (used with the site owner's permission) as
game-format .run files for the simulator.

Pages through the win list (20 runs per request), keeps single-player standard runs of --build, and fetches each
run's raw data (the game's own run-history JSON). Only the run JSON is stored (no player names/ids). Polite: one
request every --delay seconds; resumable (skips runs already saved, remembers the list cursor). Stops when the list
reaches runs started before --since (the build's release date) or after --max-pages.

usage: python3 tools/opgg_collect.py OUT_DIR [--build v0.111.1] [--since 2026-11-13] [--delay 1.5] [--max-pages 2000]
"""
import argparse, json, os, re, sys, time, urllib.request

BASE = "https://op.gg/ko/slay-the-spire2/history?win=true"
LIST_ACTION = "408f1f3c426d27b8b790b6de7081e9577a6c30a29a"    # loadMoreRunHistoriesAction({after, first, win})
DETAIL_ACTION = "40b306a4fe22a644d6bccf2dac6238804a29d426bc"  # getRunHistoryDetailAction(id)
UA = "Mozilla/5.0 (research collector; owner-approved)"


def call(action, args, tries=4):
    """POST a server action; transient failures (5xx, 429, timeouts) are retried with backoff (5 s, 15 s, 45 s)."""
    for k in range(tries):
        try:
            return _call(action, args)
        except Exception as e:
            code = getattr(e, "code", None)
            if k == tries - 1 or code in (400, 401, 403, 404):
                raise
            wait = 5 * 3 ** k * (2 if code == 429 else 1)
            print(f"  retry in {wait}s after {type(e).__name__} {code or ''} {str(e)[:80]}", flush=True)
            time.sleep(wait)


def _call(action, args):
    req = urllib.request.Request(BASE, data=json.dumps(args).encode(), method="POST", headers={
        "Next-Action": action, "Accept": "text/x-component", "Content-Type": "text/plain;charset=UTF-8", "User-Agent": UA})
    with urllib.request.urlopen(req, timeout=60) as r:
        text = r.read().decode("utf-8", "replace")
    for line in text.split("\n"):  # flight rows "<id>:<json>"; the action result is the row with {"ok":...}
        m = re.match(r"^[0-9a-f]+:(\{.*)$", line)
        if m and m.group(1).startswith('{"ok"'):
            return json.loads(m.group(1))
    raise RuntimeError("no action result in response: " + text[:200])


def first_page():
    req = urllib.request.Request(BASE, headers={"User-Agent": UA})
    with urllib.request.urlopen(req, timeout=60) as r:
        html = r.read().decode("utf-8", "replace")
    flight = "".join(json.loads('"' + c + '"') for c in re.findall(r'self\.__next_f\.push\(\[1,"((?:[^"\\]|\\.)*)"\]\)', html))
    dec = json.JSONDecoder()
    runs = dec.raw_decode(flight[flight.find('"initialRunHistories":') + len('"initialRunHistories":'):])[0]
    info = dec.raw_decode(flight[flight.find('"initialPageInfo":') + len('"initialPageInfo":'):])[0]
    return runs, info


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("out"); ap.add_argument("--build", default="v0.111.1"); ap.add_argument("--since", default="2026-11-13")
    ap.add_argument("--delay", type=float, default=1.5); ap.add_argument("--max-pages", type=int, default=2000)
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)
    state_path = os.path.join(a.out, "_cursor.json")
    state = json.load(open(state_path)) if os.path.exists(state_path) else {}
    have = {f.split("_")[1] for f in os.listdir(a.out) if f.startswith("opgg_")}
    failed_path = os.path.join(a.out, "_failed.json")
    failed = set(json.load(open(failed_path))) if os.path.exists(failed_path) else set()
    if state.get("after"):
        cursor, pages, runs = state["after"], state.get("pages", 0), []
        info = {"hasNextPage": True, "endCursor": cursor}
    else:
        runs, info = first_page(); pages = 1
    saved = scanned = 0
    while True:
        oldest = None
        for r in runs:
            scanned += 1
            oldest = r.get("startedAt") or oldest
            if (r.get("buildId") != a.build or not r.get("win") or r.get("gameMode") != "standard"
                    or len(r.get("participants", [])) != 1 or r["id"] in have):
                continue
            time.sleep(a.delay)
            try:
                d = call(DETAIL_ACTION, [r["id"]])
                raw = d.get("data", {}).get("rawData")
            except Exception as e:
                print(f"detail {r['id']} failed: {type(e).__name__} {getattr(e, 'code', '')} {str(e)[:120]}", flush=True)
                failed.add(r["id"]); json.dump(sorted(failed), open(failed_path, "w")); continue
            if not raw or "map_point_history" not in raw:
                continue
            json.dump(raw, open(os.path.join(a.out, f"opgg_{r['id']}_{raw.get('seed', '')}.run"), "w"))
            have.add(r["id"]); saved += 1
        print(f"page {pages}: scanned {scanned}, saved {saved} (total {len(have)}), oldest {oldest}", flush=True)
        if not info.get("hasNextPage") or pages >= a.max_pages or (oldest and oldest[:10] < a.since):
            break
        time.sleep(a.delay)
        res = call(LIST_ACTION, [{"after": info["endCursor"], "first": 20, "win": True}])
        if not res.get("ok"):
            print("list call failed:", str(res)[:200]); break
        runs, info = res["data"]["runHistories"], res["data"]["pageInfo"]
        pages += 1
        json.dump({"after": info.get("endCursor"), "pages": pages}, open(state_path, "w"))
    # second chance for runs whose detail call failed (also from earlier sessions)
    for rid in sorted(failed - have):
        time.sleep(a.delay)
        try:
            raw = call(DETAIL_ACTION, [rid]).get("data", {}).get("rawData")
        except Exception as e:
            print(f"detail {rid} failed again: {type(e).__name__} {getattr(e, 'code', '')}", flush=True); continue
        if raw and "map_point_history" in raw:
            json.dump(raw, open(os.path.join(a.out, f"opgg_{rid}_{raw.get('seed', '')}.run"), "w")); have.add(rid)
    json.dump(sorted(failed - have), open(failed_path, "w"))
    print(f"done: {len(have)} runs in {a.out} ({len(failed - have)} still failing, retried on the next start)")


if __name__ == "__main__":
    main()
