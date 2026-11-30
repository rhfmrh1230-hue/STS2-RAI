# 인수인계 (2026-12-01 새벽 작성, 이전 PC → 리눅스 워크스테이션)

이 문서를 먼저 읽는다. `PROGRESS.md`는 11-29 아침까지의 옛 기록이고, `CLAUDE.md`에는 지금과 맞지 않는 내용이 있다
(아래 2장). 사용자와의 대화는 **한국어**.

## 1. 환경 만들기

필요한 것: 리눅스, .NET 9 SDK(이전 PC 9.0.321), Python 3.10+, `gh`(GitHub CLI), NVIDIA GPU는 선택.

```bash
git clone https://github.com/rhfmrh1230-hue/STS2-RAI && cd STS2-RAI && git checkout headless-sim
gh auth login                 # 비공개 저장소: 소유자 계정으로 로그인
tools/server_setup.sh         # 릴리스 파일 받기 → 압축 풀기 → .venv → 빌드(_userdata/build_main) → 설정 변환 → 전투 1판 확인
```

- `gh`를 못 쓰면 릴리스 `transfer-20261201`의 파일 3개를 받아 한 폴더에 두고 `tools/server_setup.sh --assets <폴더>`.
- .NET 설치: `curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 9.0` (`~/.dotnet`). `DOTNET=` 으로 지정 가능.
- Python 패키지(이전 PC 버전): torch 2.6.0(cu124), numpy 2.2.6, onnx 1.23.2, onnxruntime 1.23.2, onnxscript 0.7.2.
  GPU/드라이버가 다르면 `TORCH_INDEX=<휠 주소> tools/server_setup.sh`. 이미 만든 .venv를 쓰려면 `SKIP_VENV=1`.
- 게임 DLL은 **v0.111.1** 기준(`_gamelib/release_info.json`). 모든 측정이 이 버전이다.
- 게임 파일은 릴리스 첨부 파일로만 옮겼고 git에는 없다. 저장소를 다시 공개하기 전에 **릴리스 `transfer-20261201`을 삭제**해야 한다
  (`gh release delete transfer-20261201 --cleanup-tag`). 받은 뒤 삭제하는 것을 권한다.
- 게임 상태는 전역: 한 프로세스 = 한 전투/런. 병렬은 프로세스로. 프로세스 하나가 대략 CPU 1개, 메모리 0.2~0.8GB.
- 실행 중인 작업이 쓰는 빌드 폴더에는 다시 빌드하지 않는다(새 폴더 사용).
- Windows 전용(서버에서 안 씀): `tools/live/`(게임 위 오버레이·추천 서버), `mod/RaiAdvisor/`(게임 모드).

### 옮긴 것 / 안 옮긴 것
| 옮김 (릴리스) | 안 옮김 (이전 PC의 `_userdata`) |
|---|---|
| 게임 DLL | `_userdata/data`의 나머지 약 13GB(옛 특징 텐서 등, 지금 학습에 안 씀) |
| 모델: `loop/r2tf`(최고), `loop/auto/r6,r9,r10/cand`, `models/run_tf1` 등 | 과거 평가 출력 대부분, 시도별 로그, 오버레이 파일 |
| 기보와 분할 `splits/`, op.gg 기보 3묶음 | Steam ID가 든 저장 파일 백업 |
| 전투 학습 데이터(`auto_r1~r11`, `gauntlet_oracle_v1`, `hard_oracle_v2`), 런 교사 라벨 | |
| 문제 모음 `puzzles/v1`(puzzles.json, results.jsonl), 루프 상태·기록 | |

## 2. 사용자가 직접 지시한 것
(`CLAUDE.md`의 규칙 중 일부는 이전 세션이 적었고, 사용자는 원한 적 없는 규칙이 있다고 말했다. 충돌하면 이 목록과 사용자의 말이 우선이고,
불확실하면 묻는다.)

- **전투 성공 목표(11-30 밤, 최신):** **사람이 이긴 전투를 모두 이긴다.** 사람이 진 전투는 져도 된다.
- 전투는 미래를 알아도 된다(세이브-로드, 같은 시드). 평가는 전투마다 **기록의 HP에서** 시작한다.
- 전투는 이제 **보스·엘리트만** 해결하면 된다. 일반전은 고려하지 않는다.
- **이전과 같은 접근(탐색 폭·난수·모델만 바꾼 오라클 변형, 같은 설정의 학습 루프 반복)은 하지 않는다.**
- 전투 목표 전까지 런(선택) 정책은 후순위. 단, 11-29 밤에 "다음 바퀴부터 런 학습도 포함" 지시가 있었고 작게 병행했다.
- 결과는 나오는 즉시 먼저 보고하고, **다음 결과의 예상 시각**을 함께 말한다. 늦어지면 묻기 전에 알린다.
  멈춘/느린 작업을 확인 없이 "긴 작업"이라고 설명하지 않는다.
- 확률·가치 표시(엘리트 돌파, 길 추천, 포션, 승률)는 **게임 중 시뮬레이션이 아니라 학습한 모델**로 한다.
- CPU: 이전 PC에서는 한때 8개 제한이었고 12-01 00:12에 "16개 다 써"로 해제. 서버에서는 사용자에게 확인한다.
- 트랜스포머 전투·런 모델을 쓴다(MLP 비교는 하지 않는다 — `CLAUDE.md`의 MLP 문구는 옛 것).

## 3. 목표
| 단계 | 내용 | 측정 |
|---|---|---|
| A 전투 | 위 성공 목표 | 시험 기보 `test_eval` 40개(모두 사람이 이긴 런), `tools/rai_loop/measure_goal.py` |
| B 전체 런 | 선택+전투 봇, A10 무작위 시드 승률 30% | `PROBE_MODE=run` |
| C 오버레이 | 선택별 막 돌파율·승률 표시 | 예측과 실제의 일치 |

## 4. 현재 상태 (확인한 수치)

### 목표 A
- 이전 방식(r2tf 오라클 폭 10 → 16 → 24, `build_p4`): 재시도 포함 **35/40**, 첫 시도 23/40. 20분 제한에 걸린 5전투를
  2시간 제한으로 따로 재실행해 합친 값. 보정 후 남은 패배 7전투(엘리트 1, 보스 6).
- 새 방식(오라클 첫 시도 → 지면 ExploreBot 20분): **측정 중**(12-01 00:03 시작). 결과는 5장 아래 "마지막 갱신" 참고.

### 학습 루프(멈춤, 다시 같은 방식으로 돌리지 말 것)
- `tools/rai_loop/loop.py` (수집 → 학습 → 3라운드마다 채택 평가). 1~11라운드를 돌렸고 **전투 실력이 늘지 않았다.**
  최고 모델은 처음의 트랜스포머 **r2tf**. 개발용 41개 엘리트·보스(첫 시도): r6 후보 338승 vs r2tf 340, r9 336 vs 340.
- 정책 단독(탐색 없음, 게임 안 "다음 행동" 추천 방식): 후보들이 r2tf보다 HP 손실 6~11% 적지만 보스는 158번 중 117~124번 패배로 동일.
- 원인 관찰: 학습 기보는 A10이 7%뿐. 수집한 엘리트·보스 첫 시도 패배는 약 2.5%(4~10라운드 66/2602), 배울 "이기는 수"가 거의 안 나옴.
  오라클은 미래를 알고 정책은 모른다 → 모방의 한계일 수 있음(**검증 안 함**).
- 런: 런 선생(같은 시드 선택 비교) 라벨 약 290개. 런 후보 2번 모두 A10 32판 0승, 기존 `run_tf1` 유지.
  봇 런 40개 중 2막 8, 3막 1, 승리 0.

### 보스 문제 모음 (`_userdata/puzzles/v1`, `tools/rai_loop/solve_puzzles.py`)
- 오라클이 진 보스·엘리트 **49문제**(개발용 27, 패배 런 16, 학습 6). 사람이 이긴 것 35, 사람이 진 것 14.
- 비교 시 주의: 패배 런·학습 22문제는 폭 10/16/24 모두 졌던 것, **개발용 27문제는 폭 10 첫 시도만** 졌던 것.
- ExploreBot 결과(`explore` + 실험체 수정 뒤 재실행 `explore2`): 사람이 이긴 **28/35**, 전체 33/49. (패배 런·학습 22 중 12 + 이후 1)
- `explore3`(가지치기 + 포션 가치 반영, 사람이 이긴 35문제 전부): **측정 중**(12-01 00:12 시작).
- 문제 모음에는 `dev41` 전투가 들어 있다. **dev41 승리 경로는 학습에 쓰지 않는다.**

## 5. 새 방식: ExploreBot (`sim/Sts2Sim/Bots/ExploreBot.cs`, 봇 이름 `explore`)
Go-Explore: 플레이어 턴 시작 상태를 "칸"(턴, HP 구간, 적별 HP 구간·단계, 상태이상 수, 모래시계 시듦 카운터, 힘/민첩, 적 힘, 포션 수)
별로 보관하고, 덜 가 본·많이 진행한 칸으로 돌아가 1~2턴을 정책 모델 + 무작위로 시험한다. 승패 예측 모델은 가지치기에 쓰지 않는다.
- 환경변수: `EXPLORE_SEC`(기본 1200), `EXPLORE_SEED`, `EXPLORE_TRACE=1`.
- `EXPLORE_PARETO=1`: 칸마다 서로 우열이 안 가려지는 상태를 최대 `EXPLORE_FRONT`(4)개 보관. 카드 더미·뽑는 순서·유물 카운터·적 행동·
  난수 카운터가 같고 모든 값이 같거나 나쁘면 삭제, 카드가 다르면 유지하되 덜 방문. 섞기는 `StableShuffle`이라 버린 순서는 무시.
  라가불린·의식의 신수·실험체·폭포 거인·만각지네는 적 HP가 같을 때만 비교. (사용자 아이디어)
- `EXPLORE_WINSCORE=1`: 승리를 `남은 HP − 8×사용 포션`으로 비교하고 첫 승리 후 더 오래 탐색.
- 출력 `XSTAT {...}`: 승패, 첫 승리 시각, 반복 수, 칸 수, 삭제/약한 상태 수, 가장 멀리 간 진척도.
- 90초 시험 1건(여왕): 기록 475개 중 확실한 열세 삭제 25(5%), 숫자상 열세 42. 포션은 3/3 사용(아끼지 못함).
- 알려진 약점: 이겨도 남는 HP가 적고 포션을 아끼지 않음, 무작위로 찾은 승리라 낭비 수가 섞일 수 있음,
  **오라클이 이기는 전투(특히 일반전)에서의 성능은 시험 안 함**. 밴텀 문제는 7만 반복에 칸 125개(칸 기준이 거친 것으로 의심).

## 6. 앞으로 할 일 (사용자와 합의한 순서, 위에서부터)
1. 진행 중 두 측정의 결과 확인(목표 A 새 방식, `explore3` vs 28/35). `explore3`는 푼 수·시간·남은 HP·사용 포션·반복 수(XSTAT `iters`)를 비교.
   CPU 부하가 달라 시간·반복 수를 함께 봐야 한다. 필요하면 `EXPLORE_PARETO` / `EXPLORE_WINSCORE`를 하나씩 켜 비교(한 번에 하나).
   서버에서는 먼저 같은 설정으로 기준을 다시 재는 것이 좋다(속도가 달라 20분 제한의 의미가 달라진다).
2. 남은 문제 풀기: 영겁의 모래시계, 여왕, 실험체, 황제 게, 밴텀, 지식의 악마. 사용자 아이디어: 투자(스케일링) 카드/지속 효과를 쓰는 길과
   아끼는 길을 분기로 보장(파워 카드는 CardType으로 자동 분류, 애매한 카드는 목록 + 사용자 검토). 모래시계는 카드 6장마다 시듦 1장,
   3턴마다 시듦 강화 → 시듦 부담과 카드 효율을 지표로. 사용자 공략 메모: 모래시계는 최소한으로 내다가 폭발, 라가불린은 자는 동안
   깨우지 않는 모든 준비(파워, 종말, 덱 순환; 독은 깨우므로 필요할 때만) 후 속전속결.
3. 탐색 속도: `CombatSession.Restore`는 현재 세션의 연장이 아니면 전투를 처음부터 재실행한다(긴 보스전이 느린 원인일 수 있음, 미측정).
   `SimProfile`로 신경망/시뮬레이터 시간 비율부터 잰다.
4. 탐색 → 학습 → 탐색 반복: 학습 기보·패배 런의 보스전(`splits/train`, `loss_a10_hold`)을 ExploreBot으로 풀고(`TEACH_OUT` 기록 확인 필요),
   낭비 수를 다듬어 "무엇을 먼저 시험할지"를 학습. 지표는 문제 모음의 푼 수와 시간. 무작위 탐색 중 못 이긴 상태를 "패배 상태"로 라벨링하지 말 것.
5. 상황 평가 모델(승률, 남는 HP, 남는 포션) → 다음 수 추천에 표시 → 카드 가치(넣음/뺌 차이). 예측이 실제 전투 결과와 맞는지 확인하기 전에는 표시하지 않는다.
6. 사용자 요청(미착수): 다음 엘리트 돌파 확률·연속 엘리트·길 추천·상점, 포션 절약 HP 기댓값과 포션별 가치(시뮬레이션은 데이터 생성용,
   `Reseed` 행동이 이미 있음), 선택별 막 돌파율·런 승률(진 런도 필요), 런 학습.
7. 실시간 추천(미래를 모름)과 오라클/클리어는 **별도 성적표**로: `tools/rai_loop/measure_policy.py`(정책 단독, dev41). 실시간 모델을 고르면
   `new_a10_hold`로 한 번 더 확인.

## 7. 데이터 분할 (`_userdata/splits/`) — 섞지 말 것
| 이름 | 용도 |
|---|---|
| `train` (1952) | 학습 |
| `test_eval` (40) | 목표 A 시험. **학습·조정 금지** |
| `test` (241, test_eval 포함) | 학습 금지 |
| `dev41` (41, 90% A10) | 채택 시험·정책 평가. 학습 금지 |
| `sealed_a10` (40, 새 A10 승리) | **봉인.** 36/40류 달성의 두 번째 확인에만 |
| `new_a10_hold` (19) / `loss_a10_hold` (94 패배 런, 중도 포기 제외) / `loss_check40` | 보류 / 문제·학습 후보 |
| `exam_hard40`, `sealed40` | 폐기(A10이 없어 너무 쉬움). 학습에도 쓰지 않음 |
- `tools/make_splits.py`를 다시 실행하지 말 것(분할 폴더를 지우고 다시 만든다). 원래 심볼릭 링크였고 옮길 때 실제 파일이 됐다.
- 새 기보: `tools/opgg_collect.py OUT [--min-asc 10] [--losses] [--skip-dir _userdata/opgg_runs]` (사이트 운영자 허락, 요청 간격 1.5초).
  패배 목록은 절반 이상이 중도 포기(`was_abandoned`)라 걸러야 한다.

## 8. 자주 쓰는 명령
```bash
P=_userdata/build_main/Sts2Sim.Probe.dll; NET=_userdata/loop/r2tf
# 보스 문제 비교 (결과: _userdata/puzzles/v1/results.jsonl, 요약: _userdata/loop/log.md)
python3 tools/rai_loop/solve_puzzles.py run --workers <코어수> --methods explore3 --human-won
python3 tools/rai_loop/solve_puzzles.py run --workers <코어수> --methods explore --open   # 사람이 이겼는데 아직 못 푼 것
# 목표 A: 오라클 첫 시도 → 지면 ExploreBot
python3 tools/rai_loop/measure_goal.py --label goalA-explore --name NAME --net $NET --build $P --workers <코어수> \
    --retry explore --env EXPLORE_SEC=1200 --out $PWD/_userdata/eval/NAME
# 정책 단독 성적
.venv/bin/python tools/rai_loop/measure_policy.py --out _userdata/eval/policy_x --build $P --workers 4 r2tf=$NET other=<모델폴더>
# 전투 하나: PROBE_MODE=gauntlet BOTS=explore PROBE_HISTORY=<기보 1개 폴더> GAUNTLET_INDEPENDENT=1 GAUNTLET_ONLY_FLOOR=<층>
#           NET_MODEL=$NET/policy.onnx VALUE_MODEL=$NET/value.onnx ORACLE_ACT_BOSS_CONSERVE=0 dotnet $P
```
- `measure_goal.py`는 `_userdata/loop/auto/config.json`의 `cores`를 상한으로 쓴다.
- 장시간 작업은 `nohup setsid ... &`. 종료는 pid를 확인해 `kill <pid>`; `pkill -f`/`pgrep -f`는 자기 셸을 잡은 적이 있다.
- 전투 제한: `COMBAT_MAX_TURNS`(60), `COMBAT_MAX_SEC`(3600). 작업은 전투 시작 `FSTART`, 턴마다 `FBEAT`를 출력한다.
- `.claude/settings.json`의 훅이 `log.md`의 새 결과 줄을 알려 준다(`tools/rai_loop/hook_new_results.py`, `wait_new_results.py`).
  시간 약속은 훅만으로는 못 지키므로 마감 시각 알림(백그라운드 대기)을 따로 건다.

## 9. 겪은 버그와 실수 (반복하지 말 것)
- `Restore`는 현재 세션의 연장이면 **같은 객체를 진행시켜 반환**한다. 탐색 전에 `s.Snapshot`을 지역 변수에 담을 것. 이 때문에
  (a) 카드 선택 화면 무한 반복, (b) 계획이 턴 종료로 끝나면 다음 턴을 통째로 건너뜀(11-29 밤 `build_p4` 이전 모든 오라클 데이터·평가에 존재).
  루프 학습은 설정 `turnskip_dirs`의 의심 기록만 제외한다. `Restore`를 쓰는 다른 코드는 점검 안 함.
- 지식의 악마: 시뮬레이터가 강제 저주 선택을 건너뛰게 했던 버그 수정(학습 때 오염 전투 제외).
- 데이터 필터를 적용하기 전에 **승/패 비율을 전후로 확인**할 것(필터가 패배 기록을 대부분 지워 승률 99.5% 데이터로 학습한 적 있음).
- 평가 세트를 만들 때 **승천 분포를 확인**할 것.
- 시간 제한이 짧으면(20분) 정상적인 보스전이 패배로 기록된다. 프로세스를 SIGSTOP으로 얼리면 시간 제한 때문에 가짜 패배가 생긴다.
- `puzzle REPORT all methods done` 줄의 분자/분모는 `--open`/`--human-won`일 때 틀리게 나온다(직접 세서 보고).

## 10. 검증 안 된 것
- ExploreBot 성과의 원인(보관 방식 / 승패 예측 미사용 / 보스 카운터 / 늘어난 계산 시간)은 분리해서 비교하지 않았다.
- 인게임 오버레이의 `advisor.sh`·`start.cmd`는 경로 자동 탐색으로 바꾼 뒤 Windows에서 실행해 보지 않았다.
- 다른 폴더의 `tools/boss_*.py`, `docs/boss_curriculum.md`는 다른 에이전트(Codex)의 작업으로 보이며 커밋하지 않았다.

## 11. 마지막 갱신 (2026-12-01 00:43, 이전 PC)
- 목표 A 새 방식(`goalA-explore`, CPU 0~7): 40개 중 4개 완료, 4개 모두 완주. 98전투 중 첫 시도 패배 1, ExploreBot이 그 1개를 이김. **중간값**.
- `explore3`(CPU 8~15): 35문제 중 17개 완료, 13승. **중간값**이며 이전 방식(28/35)과 아직 비교할 수 없다.
- 두 측정은 CPU 16개를 함께 써서 한 프로세스의 속도가 단독 실행과 다르다.
- 릴리스의 `puzzles/v1/results.jsonl`은 00:33 시점의 것이라 `explore3`가 일부만 들어 있다.
- 이 장 이후 결과가 이 문서에 없으면 사용자에게 이전 PC의 결과를 확인해 달라고 하거나 서버에서 다시 잰다.

