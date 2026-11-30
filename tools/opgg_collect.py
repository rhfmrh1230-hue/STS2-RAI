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
    return action_result(text)


def flight_rows(text):
    """Rows of a React flight response as {id: value text}. A row is "<id>:<json>\n", or a text chunk
    "<id>:T<hex byte length>,<text>" with no newline after it (long strings are sent this way)."""
    data = text.encode("utf-8")
    rows, i = {}, 0
    while i < len(data):
        m = re.compile(rb"([0-9a-f]+):").match(data, i)
        if not m:
            nl = data.find(b"\n", i)
            i = len(data) if nl < 0 else nl + 1
            continue
        key, i = m.group(1).decode(), m.end()
        t = re.compile(rb"T([0-9a-f]+),").match(data, i)
        if t:
            n = int(t.group(1), 16)
            rows[key] = ("text", data[t.end():t.end() + n].decode("utf-8", "replace"))
            i = t.end() + n
        else:
            nl = data.find(b"\n", i)
            nl = len(data) if nl < 0 else nl
            rows[key] = ("json", data[i:nl].decode("utf-8", "replace"))
            i = nl + 1
    return rows


def action_result(text):
    """The action's return value (the row {"ok":...}), with "$<id>" references to text chunks filled in."""
    rows = flight_rows(text)

    def fill(v):
        if isinstance(v, dict):
            return {k: fill(x) for k, x in v.items()}
        if isinstance(v, list):
            return [fill(x) for x in v]
        if isinstance(v, str) and v.startswith("$") and rows.get(v[1:], ("",))[0] == "text":
            return rows[v[1:]][1]
        return v

    for kind, value in rows.values():
        if kind == "json" and value.startswith('{"ok"'):
            return fill(json.loads(value))
    raise RuntimeError("no action result in response: " + text[:200])


def first_page(win=True):
    req = urllib.request.Request(BASE if win else BASE.replace("win=true", "win=false"), headers={"User-Agent": UA})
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
    ap.add_argument("--min-asc", type=int, default=0, help="only runs of at least this ascension (checked on the list entry)")
    ap.add_argument("--skip-dir", action="append", default=[], help="folder whose opgg_* runs are already owned (repeatable)")
    ap.add_argument("--losses", action="store_true", help="collect lost runs instead of won runs (keep them in their own folder)")
    ap.add_argument("--max-runs", type=int, default=0, help="stop after saving this many runs (0 = no limit)")
    a = ap.parse_args()
    want_win = not a.losses
    os.makedirs(a.out, exist_ok=True)
    state_path = os.path.join(a.out, "_cursor.json")
    state = json.load(open(state_path)) if os.path.exists(state_path) else {}
    have = {f.split("_")[1] for f in os.listdir(a.out) if f.startswith("opgg_")}
    owned = {f.split("_")[1] for d in a.skip_dir for f in os.listdir(d) if f.startswith("opgg_")}
    failed_path = os.path.join(a.out, "_failed.json")
    failed = set(json.load(open(failed_path))) if os.path.exists(failed_path) else set()
    if state.get("after"):
        cursor, pages, runs = state["after"], state.get("pages", 0), []
        info = {"hasNextPage": True, "endCursor": cursor}
    else:
        runs, info = first_page(want_win); pages = 1
    saved = scanned = 0
    while True:
        oldest = None
        for r in runs:
            scanned += 1
            oldest = r.get("startedAt") or oldest
            if (r.get("buildId") != a.build or bool(r.get("win")) != want_win or r.get("gameMode") != "standard"
                    or len(r.get("participants", [])) != 1 or r["id"] in have or r["id"] in owned
                    or (r.get("ascension") or 0) < a.min_asc):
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
            if a.max_runs and saved >= a.max_runs:
                break
        print(f"page {pages}: scanned {scanned}, saved {saved} (total {len(have)}), oldest {oldest}", flush=True)
        if (a.max_runs and saved >= a.max_runs) or not info.get("hasNextPage") or pages >= a.max_pages or (oldest and oldest[:10] < a.since):
            break
        time.sleep(a.delay)
        res = call(LIST_ACTION, [{"after": info["endCursor"], "first": 20, "win": want_win}])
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
