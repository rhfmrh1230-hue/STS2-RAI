#!/usr/bin/env python3
"""Live overlay MVP: watch the game's current_run.save; on every change compute the combat plan (PROBE_MODE=liveplan)
and serve tools/live/index.html + plan.json on http://127.0.0.1:8765 (this PC only; WSL2 forwards localhost, so open
http://localhost:8765 in a Windows browser).
usage: python3 tools/live/watch.py"""
import filecmp, functools, glob, http.server, json, os, shutil, subprocess, threading, time

R = os.path.abspath(os.path.join(os.path.dirname(__file__), "../.."))
def _find_save():
    """The game's run save under the Windows profile (any user / Steam account); newest wins. Override: LIVE_SOURCE_SAVE."""
    found = glob.glob("/mnt/c/Users/*/AppData/Roaming/SlayTheSpire2/steam/*/profile1/saves/current_run.save")
    return max(found, key=os.path.getmtime) if found else "current_run.save"


SAVE = os.environ.get("LIVE_SOURCE_SAVE") or _find_save()
OUT = os.environ.get("ADVISOR_ORACLE_OUT", f"{R}/_userdata/live")
STANDALONE = os.environ.get("LIVE_NO_HTTP") != "1"
os.makedirs(OUT, exist_ok=True)
def publish_page():
    """Copy the page and bump version.txt so open browsers reload themselves."""
    shutil.copy(f"{R}/tools/live/index.html", f"{OUT}/index.html")
    open(f"{OUT}/version.txt", "w").write(str(os.path.getmtime(f"{R}/tools/live/index.html")))


if STANDALONE:
    publish_page()
page_mtime = os.path.getmtime(f"{R}/tools/live/index.html")
ENV = dict(os.environ, PROBE_MODE="liveplan", LIVE_SAVE=f"{OUT}/current.save", LIVE_OUT=f"{OUT}/plan.json", LIVE_CHOICE_OUT=f"{OUT}/choices.json",
           RUN_MODEL=f"{R}/_userdata/models/run_tf1/run.onnx",
           NET_MODEL=f"{R}/_userdata/loop/r2tf/policy.onnx", VALUE_MODEL=f"{R}/_userdata/loop/r2tf/value.onnx")


def serve():
    handler = functools.partial(http.server.SimpleHTTPRequestHandler, directory=OUT)
    handler.log_message = lambda *a: None
    http.server.ThreadingHTTPServer(("127.0.0.1", 8765), handler).serve_forever()


if STANDALONE:
    threading.Thread(target=serve, daemon=True).start()
last, procs = None, []
probe = os.environ.get("LIVE_PROBE", f"{R}/_userdata/build_live12/Sts2Sim.Probe.dll")
try:
    with open(ENV["LIVE_OUT"]) as f:
        if json.load(f).get("status") == "ready" and os.path.getmtime(probe) <= os.path.getmtime(f.name) and filecmp.cmp(SAVE, ENV["LIVE_SAVE"], shallow=False):
            last = os.path.getmtime(SAVE)
except (OSError, ValueError):
    pass
while True:
    try:
        m = os.path.getmtime(SAVE)
    except OSError:
        m = None
    pm = os.path.getmtime(f"{R}/tools/live/index.html")
    if STANDALONE and pm != page_mtime:
        page_mtime = pm
        publish_page()
    if m and m != last:
        time.sleep(0.5)
        try:
            shutil.copy(SAVE, f"{OUT}/current.save")
        except FileNotFoundError:
            continue
        last = m
        for p in procs:
            if p.poll() is None:
                p.kill()  # the player moved on: drop the old computations
                p.wait()
        for name in ("plan", "choices"):
            path = f"{OUT}/{name}.json"
            with open(path + ".reset", "w") as f:
                f.write('{"status":"computing"}')
            os.replace(path + ".reset", path)
        with open(f"{OUT}/liveplan.log", "a") as log:
            log.write(f"--- {time.strftime('%H:%M:%S')} save changed\n")
            log.flush()
            procs = [subprocess.Popen([os.path.expanduser("~/.dotnet/dotnet"), probe],
                                      env=dict(ENV, LIVE_PART="oracle"), cwd=R, stdout=log, stderr=subprocess.STDOUT)]
    elif m is None and last is not None:
        last = None
        for p in procs:
            if p.poll() is None:
                p.kill()
                p.wait()
        for name in ("plan", "choices"):
            path = f"{OUT}/{name}.json"
            with open(path + ".reset", "w") as f:
                f.write('{"status":"none","message":"진행 중인 런 없음"}')
            os.replace(path + ".reset", path)
    time.sleep(1)
