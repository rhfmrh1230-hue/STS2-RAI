# Headless STS2 simulator

Runs the real game logic (`sts2.dll`, .NET 9) in a plain console process — **no Godot engine, no window** —
so combats can be simulated, snapshotted and replayed deterministically for search / self-play.

Verified on game **v0.111.1** (2026-11-13 build):

| Check | Result |
|---|---|
| Coverage sweep: 5 characters × 85 encounters × 3 seeds, random +15-card decks, 3 random potions | 1275/1275 combats completed, 0 game errors |
| Snapshot fidelity: restore random prefixes, compare game checksum after every later action + outcome | 150 combats / 600 restores, 0 mismatches |
| Determinism (same base + same actions) | identical game checksums (`NetFullCombatState`, the multiplayer desync hash) |
| **Real game**: replay a recorded combat (`latest.mcr`) and let the game's `ChecksumTracker` compare | 1 replay (Regent A10 vs Vantom, incl. a card choice): 4/4 checksums match, 0 divergences |
| Cost (1 thread, unoptimized) | ~0.6 ms/action; restore ≈ 4 ms + 0.35 ms per replayed action |

## Layout

```
sim/
  Sts2Sim/            library
    SimHost.cs        one-time boot (mirrors the game's OneTimeInitialization)
    CombatSession.cs  step / snapshot / restore API  ← use this
    GodotShim.cs      Harmony stubs for Godot statics + native-callback trap
    FakeNatives.cs    managed Godot String/StringName/NodePath natives
    GameShim.cs       patches for non-gameplay subsystems (saves, loc text, speech bubbles)
    HeadlessLoop.cs   single-threaded SynchronizationContext (Godot main-thread stand-in)
    ReplayRunner.cs   plays real-game .mcr replays; game compares its checksums with the recorded ones
  Sts2Sim.Probe/      test driver: one | bench | sweep | snapshot | replay
tools/
  collect_replays.py  keeps a copy of every latest.mcr the game writes (run while playing)
```

## API

```csharp
return HeadlessLoop.Run(async () =>
{
    SimHost.Boot();
    var s = await CombatSession.Start(new CombatSetup("SEED1", "IRONCLAD", Ascension: 10, Encounter: "QUEEN_BOSS"));
    while (!s.IsOver)
    {
        var actions = s.LegalActions();        // PlayCard(handIdx, targetCombatId) | UsePotion | EndTurn | Choose([...])
        await s.Step(actions[0]);
    }
    var snap = s.Snapshot;                     // immutable: pre-combat run bytes + encounter + action list
    var again = await CombatSession.Restore(snap with { Actions = snap.Actions.Take(5).ToImmutableList() });
    return 0;
});
```

- **Decisions**: `Decision == Play` (play phase proper) or `CardSelect` (a card/power asked to pick cards;
  `PendingSelect` has options/min/max; answer with `Choose`). Selections are agent decisions, not random.
- **Snapshot/restore** replays actions from the pre-combat save (the same approach as the game's own `CombatReplay`).
  Game state is global, so there is **one live session per process**; starting/restoring supersedes the previous one.
  Parallelize with processes.
- `Checksum()` = the game's own full-combat-state hash; use it to verify fidelity.

## Setup (local only — game files are never committed)

```bash
# .NET 9 SDK in ~/.dotnet (dotnet-install.sh --channel 9.0)
G="/mnt/c/Program Files (x86)/Steam/steamapps/common/Slay the Spire 2"
mkdir -p _gamelib && cp "$G"/data_sts2_windows_x86_64/*.dll "$G"/release_info.json _gamelib/
# optional, for reading game code: ilspycmd -p -o _decompiled/sts2 -r _gamelib _gamelib/sts2.dll
```

`_gamelib/`, `_decompiled/`, `_userdata/` are gitignored. **After a game patch**: recopy the DLLs, then run the sweep and
snapshot modes; any new Godot dependency shows up as a game error site or a native-trap stack.

## Run

```bash
cd sim && dotnet build Sts2Sim.sln -c Release
P=Sts2Sim.Probe/bin/Release/net9.0/Sts2Sim.Probe.dll
PROBE_MODE=one PROBE_CHAR=REGENT PROBE_ENC=QUEEN_BOSS dotnet $P       # one logged combat
PROBE_MODE=bench dotnet $P                                            # throughput
PROBE_MODE=sweep PROBE_REPS=3 PROBE_POTIONS=3 dotnet $P               # coverage (exit 1 on any failure/error)
PROBE_MODE=snapshot PROBE_N=150 PROBE_POTIONS=3 dotnet $P             # restore fidelity
PROBE_MODE=replay PROBE_REPLAY=../_userdata/replays dotnet $P         # vs real game (exit 1 on divergence)
```

### Validating against the real game

The game writes `profile*/replays/latest.mcr` (initial run state + every action/choice + the checksum of the full
combat state after each action) at the end of every combat. Keep `python3 tools/collect_replays.py` running while
playing; every combat lands in `_userdata/replays/`, then run the `replay` mode. Replays must come from the same game
build as `_gamelib/` (the runner reports `modelHashMatches`).

Note: in NonInteractive/Test mode the game's executor skips its post-action checksum hook and `ChecksumTracker` is
disabled; `ReplayRunner` re-enables both so the comparison happens at the same points as in the real game.
`PROBE_VERBOSE=1` prints game logs.

## Performance notes (v0.111.1, 1 thread)

Measured with `PROBE_MODE=profile` (phase timers) and `sim/tools/TraceTop` (EventPipe CPU samples via TraceEvent):

- Game logic runs synchronously inside each step (≈0–2 loop items per action): ~190 µs per card play, ~850 µs per
  end turn (enemy turn + next draw). Cost is spread over hook iteration (~100 listener walks per action).
- Search time is dominated by **restores** (replay from combat start): ~3.5–4.5 ms each mid-fight, mostly from beam
  sibling expansion. Fixed restore overhead ≈ 1 ms (room entry, run rebuild).
- Applied: allocation-free `CombatState.Players`, cached run deserialization, prefix-extension restores, cheap
  `StateKey()` for search transpositions (instead of the 300 µs game checksum). Default tiered JIT + PGO is fastest.
- Not done (yet): in-memory cloning of the whole game state — would make restores O(1) but needs copying async turn
  loop state and static singletons.

## Learning (see ml/)

| Piece | Where |
|---|---|
| Visible-state encoding + vocab | `Learning/Encoder.cs` (JSON) |
| Tensors (single source of truth for training and inference) | `Learning/Featurizer.cs` |
| Imitation data from search bots | `Learning/DataGen.cs`, `tools/gen_data.sh` |
| Combat PPO self-play | `Learning/SelfPlay.cs`, `ml/ppo.py`, `tools/ppo_loop.sh` |
| Expert iteration (1-ply honest search targets) | `Learning/QSearch.cs`, `ml/xit_train.py`, `tools/xit_loop.sh` |
| ONNX inference bots | `Learning/NetBot.cs` (`net`), `SearchBot` (`netsearch`) |

Combat results on held-out history fights (test split): imitation 71.3% → PPO 76.0% → PPO-2 79.6% win
(rollout search bot 87.0%, human 95.3%). Expert iteration v1 degraded the policy (comparing values at different
turn phases) and is parked.

## Full runs

`Runs/RunSession.cs` plays an entire run headless (Neow → map → combats/events/rest/shop/treasure → act transitions →
double boss → The Architect). Out-of-combat decisions go through `IRunPolicy` (`SimpleRunPolicy` rules baseline,
`NetRunPolicy` learned). Headless specifics: combat rewards are offered explicitly (the real game does it from the
combat UI), treasure picks the offered relic, card prompts are answered while waiting on game tasks, looping events are
cut off after 20 choices.

```bash
PROBE_MODE=run RUN_N=10 RUN_ASC=10 NET_MODEL=combat.onnx RUN_POLICY=simple dotnet $P
tools/run_ppo_loop.sh WORK combat.onnx vocab.json ITERS      # run-level PPO (return = floor/50 + won)
```

### Full-run results (greedy eval)

| Policy (out-of-combat / combat) | Asc | Runs | Avg floor | Reach act 2 | Reach act 3 | Wins |
|---|---|---|---|---|---|---|
| rules baseline / PPO-2 combat | 10 | 280 | 8.44 | 0.4% | 0% | 0 |
| run-PPO 60 iters / PPO-2 combat | 10 | 280 | 13.67 | 6.8% | 0% | 0 |
| joint run+combat PPO, iter 40 | 10 | 700 | 14.89 | 11.7% | 0.1% | 0 |
| joint run+combat PPO, iter 40 | 0 | 700 | 20.69 | 42.3% | 1.3% | 0 |

Deaths are now dominated by act-1 elites and the act-1 boss; combat strength in those fights is the bottleneck.

## Known gaps

- Real-game validation so far covers one short replay (first turn only, no enemy turn): collect more with
  `tools/collect_replays.py`.
- Out-of-combat (map, rewards, events, shops, rest sites) not yet driven.
- Performance not yet profiled (log-string formatting, hook iteration and async overhead are suspects).
