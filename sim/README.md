# Headless STS2 simulator (feasibility probe)

Runs the real game logic (`sts2.dll`, .NET 9) in a plain console process — **no Godot engine, no window** —
so combats can be simulated fast and deterministically for search / self-play.

Verified on game **v0.111.1** (2026-11-13 build):

| Check | Result |
|---|---|
| Coverage sweep: 5 characters × 85 encounters × 6 seeds, random 25-card decks | 2550/2550 combats completed, 0 game errors, 505/596 cards exercised |
| Determinism (same seed + same actions) | identical traces |
| Speed (1 thread, random policy, Act 1 fights) | ~9 ms/combat incl. run setup ≈ 100 combats/s/thread |

## Setup (local only — game files are never committed)

```bash
# .NET 9 SDK in ~/.dotnet (dotnet-install.sh --channel 9.0)
G="/mnt/c/Program Files (x86)/Steam/steamapps/common/Slay the Spire 2"
mkdir -p _gamelib && cp "$G"/data_sts2_windows_x86_64/*.dll "$G"/release_info.json _gamelib/
# optional, for reading game code: ilspycmd -p -o _decompiled/sts2 -r _gamelib _gamelib/sts2.dll
```

`_gamelib/`, `_decompiled/`, `_userdata/` are gitignored. After a game patch, recopy the DLLs and rerun the sweep.

## Run

```bash
cd sim/HeadlessProbe && dotnet build -c Release
dotnet bin/Release/net9.0/HeadlessProbe.dll                       # one logged combat
PROBE_N=300 dotnet bin/Release/net9.0/HeadlessProbe.dll           # benchmark + determinism check
PROBE_MODE=sweep PROBE_REPS=6 dotnet bin/Release/net9.0/HeadlessProbe.dll   # coverage sweep
PROBE_MODE=one PROBE_CHAR=REGENT PROBE_ENC=QUEEN_BOSS PROBE_VERBOSE=1 dotnet bin/Release/net9.0/HeadlessProbe.dll
```

## How it works

| File | Role |
|---|---|
| `GodotShim.cs` | Harmony stubs for Godot static APIs (`GD.Print`, `OS.*`, `Time`, file statics, `Callable.CallDeferred`); fills Godot's native callback table with a **trap** that prints the managed stack instead of segfaulting |
| `FakeNatives.cs` | Managed implementations of Godot `String`/`StringName`/`NodePath` natives (interned, Godot memory layout) — needed because UI classes create `StringName`s in static fields |
| `GameShim.cs` | Patches to `sts2.dll` for non-gameplay subsystems: save migrations, command line, localization text, speech bubbles |
| `HeadlessLoop.cs` | Single-threaded `SynchronizationContext` standing in for Godot's main thread (determinism, no races); idle detection for hung awaits |
| `Program.cs` | Boot sequence (mirrors `OneTimeInitialization`), test run setup via `RunState.CreateForTest` + `RunManager.SetUpTest`, combat driver, sweep/bench modes |

Game hooks used: `TestMode.IsOn` (game skips VFX/waits), `NonInteractiveMode`, `RunManager.EnterRoomDebug`,
`CardModel.TryManualPlay`, `EndPlayerTurnAction`, `CardSelectCmd.UseSelector`.

## Known gaps (next steps)

- Potions, relic choices, events, shops, map — not yet driven (only combat).
- Singletons (`RunManager.Instance`, `CombatManager.Instance`) ⇒ one simulation per process; parallelize with processes.
- No state clone/restore yet (needed for MCTS). Candidates: `RunState.FromSerializable` / `CombatReplay`.
- Not yet validated against the real game (e.g. replay a recorded real combat and compare).
