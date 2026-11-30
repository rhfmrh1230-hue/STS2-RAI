#!/usr/bin/env python3
"""Create the initial loop state: round 1 attaches to the running hardgen_v3 collection (elite/boss fights with
oracle10fnv + r1 -> hard_oracle_v2, stop 12:30), champion = r1. Round 1's candidate is therefore r1 fine-tuned on
r1's data (gauntlet_oracle_v1) + hard_oracle_v2, the experiment planned on 2026-11-29."""
import json, os
U = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))), "_userdata")
A = f"{U}/loop/auto"; os.makedirs(A, exist_ok=True)
assert not os.path.exists(f"{A}/state.json"), "state.json exists"
s = {"round": 1, "stage": "collect", "jobs": {}, "pool": [], "history": [],
     "attach": {"dir": f"{U}/bench/hardgen_v3", "data": f"{U}/data/hard_oracle_v2", "deadline": "2026-11-29 12:30:00"},
     "champion": {"name": "r1", "dir": f"{U}/loop/r1", "pt": f"{U}/loop/r1/model/model.pt", "dev_dir_old": f"{U}/gauntlet/r1_eval41"},
     "test_ref": f"{U}/gauntlet/r1_test40"}
json.dump(s, open(f"{A}/state.json", "w"), indent=1)
print("ok")
