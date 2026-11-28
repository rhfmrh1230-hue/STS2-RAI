# STS2-RAI 진행 상황 (인수인계용)

> 이 문서는 다른 PC에서 이 저장소를 이어받는 사람/에이전트를 위한 요약이다. 마지막 갱신: 2026-11-29 아침.
> 작업 브랜치: `headless-sim` (main은 초기 커밋만 있음). 사용자와의 대화는 한국어.

## 0. 2026-11-29 밤샘 결과 요약 (최신)

목표 재정의 (사용자): (1) 전투: 수집한 기보(같은 시드 재현)의 선택을 따랐을 때 모든 전투를 이겨 완주, (2) 그다음 기보를
학습해 선택+전투를 모두 하는 봇. 밤샘 지시: MLP 기반으로 엘리트·보스 강화 + 선택 모방 학습, 아침까지 A10 무작위 시드 클리어
가능 여부 판정. 트랜스포머 병렬 검토는 사용자 지시로 중단(코드 `ml/sts2ml/model_tf.py`는 보존).

**데이터**: op.gg v0.111.1 승리 기보 2,250판(운영자 허락, `tools/opgg_collect.py`, `_userdata/opgg_runs`) → `tools/make_splits.py`:
train 1,952 / test 241 / test_eval 40(학습 금지, 매 바퀴 평가) / dev41. 니오우 없는 47판 제외.
같은 시드 재현(`SeedReplay`): 맵 변경 유물(황금 나침반·털 코트)·전리품 지도 카드 반영으로 경로 재현 94.6%.

**전투 (오라클 + MLP, 시험 평가 세트 같은 38판)**

| 네트 | 완주 (사람 클리어 판) | 전투 승률 | 이긴 전투 HP 손실 (사람) |
|---|---|---|---|
| MLP r1 (오라클 데이터 2만, 현재 채택) | 24/38 | 98.1% | 7.0 (11.2) |
| MLP r3 (+엘리트·보스 데이터, 가중치 3) | 18/38 | 97.2% | 7.2 (10.9) |
| 트랜스포머 r2tf (참고) | 25/38 | 98.3% | 7.4 (11.5) |

r3 하락은 학습 변경(가중치/수집용 축소 오라클 데이터) 때문으로 보이며 MLP 구조 문제는 아님(r1 ≈ 트랜스포머).
원인 분리용 r4(같은 데이터, 가중치 1): 완주 21/40(r1 24/40, r3 18/40), 생존 전투는 가장 많지만(764 vs r1 739) 이긴 전투 HP 손실이
7.9로 r1(7.1)보다 큼 → 가중치는 완주에 해롭고, 새 데이터(축소 오라클로 모은 엘리트·보스 + 3바퀴 데이터)는 HP 효율을 떨어뜨림. r1 유지.
엘리트·보스 전용 수집: `_userdata/data/hard_oracle_v1` (약 1,050전투, `PROBE_HARD=1 PROBE_ORDER=random` + `TEACH_OUT`).

**선택 모방 학습 (`ml/choice_bc.py`, 학습 금지 241판 기준 사람 일치율)**: 카드 보상 44.5%(무작위 25), 맵 69.0%(46),
휴식 76.4%(49), 고대의 존재 49.1%(33), 강화할 카드 37.3%(6.5); 건너뛰기 27.2% vs 사람 25.7%. 모델 `_userdata/models/run_v4_bc.*`.

**A10 무작위 시드 판정 (선택 모방 런 네트 + 오라클 r1 전투, 24판)**: **0승**. 평균 16.4층, 2막 16.7%, 3막 8.3%, 전투 승률 85.6%.
사망: 엘리트 13(게구리 기생체 6), 보스 8. 같은 1막 엘리트를 사람 덱으로 싸우면 98% 승리 → 병목은 런 운영(덱 품질, HP 관리,
니오우/휴식 선택). 예: 니오우에서 HP를 깎는 선택 후 HP 64%로 휴식 대신 강화, 첫 엘리트에서 사망.

**자가학습 진입 조건 미충족** → 아래 다음 단계 계획.

### 다음 단계 계획 (자가학습 포함)
1. 전투: r4 결과로 가중치 원인 확정 → 다음 바퀴는 r1 기반 + 고품질(oracle10) 엘리트·보스 데이터.
2. 런 운영 교정 (A10 판정의 병목):
   - 같은 시드 선택 비교 교사: 선택 지점 체크포인트(`RunSession.CheckpointSink/FromCheckpoint`)에서 후보별 분기 → 다음 엘리트/보스까지
     오라클로 진행 → 결과(생존·HP)로 순위 → 런 네트 증류. 우선 대상: 니오우, 휴식(휴식/강화), 엘리트 경로 진입.
   - 상점 구매 학습(기록에 제시 목록 없음 → 시뮬레이터 분기 평가로만 가능).
3. 자가학습 (A10 무작위 시드 1승 이상부터): `Modes.Explore`(Go-Explore: 죽으면 몇 층 전 체크포인트에서 재시도, 승리 경로 `winpath_*`)
   를 런 네트(온도 0.5) + 오라클 전투로 A10에서 실행 → 승리 경로 자기 모방(`run_ppo.py sil`) → 런 가치 네트 학습 → 고정 64시드
   A10 승률로 평가(1차 목표 30%).
4. 밤샘 기록 원본: `_userdata/loop/log.md`.

## 1. 목표

1. **최종 목표**: Slay the Spire 2를 플레이하는 동안 선택지마다 예상 승률을 보여주는 오버레이.
2. **1차 목표**: 높은 승천(A10)에서 **런 승률 30% 이상**인 봇. 3막 보스까지 클리어.
3. **현재 단계 (사용자 지시)**: **전투 성능 확보가 최우선.** "모든 전투에서 사람과 같거나 더 나은 결과"가 나올 때까지
   전투 봇을 계속 개선. 전투가 강해야 전투 외 선택(카드/맵/상점 등) 평가가 의미 있다는 판단.
   - 사용자 결정: **미래를 아는 플레이(세이브-로드, 같은 시드 반복)를 허용.** 사용자 본인도 저장 후 불러오기로 플레이하므로,
     당장은 결정론적 미래를 이용해 최선의 결과(HP 최소 손실)를 내는 봇으로 간다. 미래를 모르는 버전은 나중에.
   - 포션 가치: 방 종류(보스/엘리트)와 무관하게 "그 포션으로 지켜낸 HP"로 평가 (고정 HP 가치와 비교).
4. 사용자 운영 규칙: 질문하지 말고 자율 진행, 진행 상황만 보고. 게임 DLL/디컴파일 코드/게임 추출 데이터는 절대 커밋 금지.

## 2. 구조 한눈에

- `sim/Sts2Sim/` — 게임 로직(`sts2.dll`, .NET 9)을 Godot 없이 콘솔에서 실행하는 헤드리스 시뮬레이터.
  자세한 내용은 `sim/README.md`.
  - `CombatSession.cs`: 전투 step / snapshot / restore. 스냅샷 = 전투 전 세이브 바이트 + 행동 목록.
    복원 = 결정론적 재실행. 게임 상태가 전역이므로 **프로세스당 라이브 세션 1개** → 병렬화는 프로세스로.
  - `Runs/RunSession.cs`: 런 전체(니오우 → 맵 → 전투/이벤트/휴식/상점/보물 → 막 전환 → 3막 더블 보스).
    체크포인트(`CheckpointSink`/`FromCheckpoint`)는 방 사이에서 저장한다.
  - `Bots/`: 전투 봇들 (아래 4장).
  - `Learning/`: 인코더, 피처라이저(텐서의 단일 기준), ONNX 추론 봇, 데이터 생성.
  - `GameShim.cs`: Harmony 패치. **NetCombatCardDb 메모리 누수 수정**이 들어 있음(탐색 중 버린 세션이 계속 누적되던 문제).
- `sim/Sts2Sim.Probe/Program.cs` — 모든 실험의 진입점. `PROBE_MODE=<mode>` + 환경변수로 동작.
- `ml/` — PyTorch 학습 (전투 네트 `train_imitation.py`, 런 네트 `run_ppo.py`, 사람 모방 `human_bc.py`, 카드 정답 `reward_teacher.py`).
- `tools/` — 병렬 실행 스크립트 (`eval_runs.sh`, `gauntlet.sh`, `bench_bots.sh`, `setup_userdata.sh`, `docker_smoke.sh` 등).
- `userdata/` (**추적됨**) — 공유 가능한 사용자 데이터: 혼자 플레이 기록 194개, 원본 학습 데이터, 모델, 체크포인트, 결과.
- `_userdata/` (gitignore) — 실제 작업 디렉터리. 스크립트와 아래 명령은 이 경로를 쓴다.

## 3. 다른 PC에서 시작하기

### 3.1 게임 DLL (저장소에 없음, 직접 복사)
게임이 설치된 Windows PC의 `Slay the Spire 2/data_sts2_windows_x86_64/*.dll`과 `release_info.json`을
저장소 루트의 `_gamelib/`로 복사한다(약 95MB). DLL은 OS 무관한 .NET 어셈블리라 리눅스에서 그대로 동작한다.
**검증된 게임 버전: v0.111.1.** 게임이 패치되면 DLL을 다시 복사하고 `sim/README.md`의 sweep/snapshot/replay 검증을 다시 돌린다.
게임 파일은 개인 용도로만 옮기고 커밋/배포하지 않는다 (저장소는 공개).

쉬운 방법 두 가지:
- **SteamCMD로 받기 (권장, 게임 패치 때도 같은 명령):** 게임을 소유한 Steam 계정으로
  `tools/fetch_gamelib_steamcmd.sh <스팀아이디>` → Windows 빌드(앱 2868840)를 받아 `_gamelib/`을 채운다. 처음엔 Steam Guard 코드를 묻는다.
- **기존 PC에서 압축해 옮기기:** 기존 PC에서 `tools/pack_gamelib.sh` (약 39MB `_userdata/gamelib_<버전>.tar.gz`) →
  scp/USB로 새 PC 저장소 루트에 복사 → `tar xzf gamelib_<버전>.tar.gz`.

### 3.2 Docker (권장: Ubuntu 18.04 같은 오래된 호스트에서도 동작)
```bash
docker build -t sts2-rai .
docker run --rm -it -v "$PWD":/work sts2-rai bash     # _gamelib/ 이 저장소 안에 있어야 함
# 컨테이너 안에서
tools/docker_smoke.sh             # 빌드 + 전투 1판 실행 + .venv/bin/python 연결
tools/setup_userdata.sh           # userdata/ → _userdata/ 복사
tools/setup_userdata.sh --featurize   # (선택) 학습용 텐서 재생성, 수 GB
```
- 이미지는 CPU용 PyTorch를 쓴다. GPU 학습이 필요하면 Dockerfile에서 torch를 CUDA 휠로 바꾸고 `--gpus all`로 실행한다.
- 기록 파일 경로: Windows 설치가 보이지 않으면 자동으로 `_userdata/history` → `userdata/history`를 쓴다
  (`PROBE_HISTORY`로 지정 가능). 이전 PC와 같은 1,206개 전투가 복원되는지 확인: `PROBE_MODE=fights`.

### 3.3 직접 설치 (Docker 없이)
.NET 9 SDK (`dotnet-install.sh --channel 9.0`), Python 3.10+ venv에 `torch numpy onnx`를 설치한다.
venv는 저장소 루트의 `.venv/`에 둔다(스크립트가 `.venv/bin/python`을 찾는다).

### 3.4 빌드 관련 주의
- 기본 빌드 출력은 `sim/Sts2Sim.Probe/bin/Release/net9.0/`이다. **백그라운드 작업이 그 DLL로 돌고 있으면 그 경로로 다시 빌드하지 않는다.**
  `-o _userdata/build_dev2` 같은 별도 출력으로 빌드하고 실행한다. `tools/eval_runs.sh`는 `PROBE_DLL`로 경로를 바꿀 수 있다.
- 환경에 따라 `dotnet`이 PATH에 없을 수 있다 → `~/.dotnet/dotnet`.

## 4. 전투 봇 (`MakeBot` 이름 → `Program.cs`)

| 이름 | 방식 | 미래 정보 |
|---|---|---|
| `net` | 전투 네트(ONNX, `NET_MODEL`) 탐욕 선택 | 모름 |
| `rollout` / `rolldj` | 턴 내 빔 탐색 → 상위 후보를 Reseed(미래 재무작위화) 롤아웃 4회 × 2턴, 휴리스틱 평가. `d`=후보 다양화, `j`=상태이상 카드 감점 | 모름 |
| `vb3t1` | 같은 후보를 Reseed 후 다음 1턴을 전투 네트로 진행, **가치 네트(`VALUE_MODEL`)로 평가** | 모름 |
| `oracle` | **`OracleBot.cs`: 실제 미래로 전투 끝까지 턴 단위 빔 탐색.** 턴 후보 = 턴 내 빔(휴리스틱) 상위 + 가장 방어적인 수순, 프런티어 = 점수 상위 + 공격적/안전한 상태. 포션 = 고정 HP 8 가치. 가장 HP가 많이 남는 승리 수순 실행 | **앎 (세이브스컴)** |
| `oraclen` | oracle + 전투 네트가 샘플링한 수순을 후보에 추가 | 앎 |

현재 기본 모델: 전투 `distill_v2.onnx`(정책) / `distill_v2_value.onnx`(가치), 런 `run_v2_0.onnx`(어휘 `vocab_v2.json`).

## 5. 주요 결과

### 5.1 엘리트·보스전 벤치마크 (사용자 기록 중 엘리트/보스 339전투, 사람의 실제 덱·HP로 시작)
`PROBE_MODE=bots PROBE_HARD=1 PROBE_BUILD=all BOTS=...` / 비교: `python3 tools/cmp_bench.py bot1,bot2 'userdata/results/*.jsonl'`

| 봇 | 전체 승률 | 엘리트 | 보스 | 전투당 시간 |
|---|---|---|---|---|
| rollout (기존) | 76.6% | 82.9% | 65.5% | 14 s |
| rolldj (다양화+상태이상 감점) | 77.8% | 84.8% | 65.5% | 14 s |
| vb3t1 (가치 네트 + 1턴 전진) | 79.6% | 85.2% | 69.7% | 17 s |
| **oracle (미래 앎, 진행 중 254/339)** | **84.5%** | **90.2%** | **74.2%** | 52 s |
| 사람 | 92.1% | | | |

- 둘 다 이긴 전투 205개 기준 평균 HP 손실: **oracle 10.4 vs 사람 14.5** (오라클이 이미 더 적음). 오라클 HP ≥ 사람 HP인 전투 56%.
- 롤아웃 정책(무작위/네트/전투 끝까지)과 시드 수를 바꿔도 미래를 모르는 탐색은 76~80%에서 정체.
- 주의: 기보에는 실제 카드 순서/적 난수가 없어서 시뮬레이터는 같은 덱으로 **다른 카드 순서**의 전투를 치른다.
  전투 하나하나의 "사람 이상"은 엄밀하지 않으니 평균/분포로 비교한다.

### 5.2 기보 관통 (`PROBE_MODE=gauntlet`, `tools/gauntlet.sh BOT OUTDIR [TEACH_DIR]`)
사용자의 완료된 판 75개(클리어 25)를 덱·유물·포션은 기보대로, **HP는 봇 결과를 이어받아** 전투 순서대로 진행. 봇이 죽으면 그 판 종료.

| 봇 | 사람 클리어 25판 중 봇 완주 | 사람이 진 50판에서 사람 사망 전투 승리 | 생존 전투 비율 |
|---|---|---|---|
| net | 0 | 0 | 32.5% |
| rolldj | 2 | 4 | 51.1% |
| oracle | 아직 측정 안 함 (다음 할 일) | | |

### 5.3 런 전체 (봇이 덱도 직접 빌드)
- A0, 탐색 전투(rollout) + 런 네트: 평균 25.7층, 2막 68%, 3막 5%, 56판 중 1승.
- A10: 평균 14층대, 2막 13%. 아직 0승.
- Go-Explore(체크포인트에서 재시도)로 A0 아이언클래드 1판 클리어 (`userdata/ckpt/explore_v1`).
- 덱 비교 (보스 진입 직전, `Bots/DeckPower.cs` 허수아비 측정): 봇 덱은 사람보다 크고, 초반 딜은 높지만 후반 딜이 낮고, 방어는 30~40% 낮다.
- 카드 선택 학습 시도:
  - 사람 픽 모방(`human_bc.py`): 일치율 20% → 41%. 실전 성적은 오히려 하락(덱이 얇아져 봇이 감당 못 함).
  - 전투 기반 카드 정답(`rewardeval` + `reward_teacher.py`): A0 2막 도달 47% → 54%, A10 변화 없음.
  - 결론: **전투가 약하면 카드 평가도 왜곡된다** → 현재 전투 우선.

## 6. 데이터 (`userdata/`)

| 경로 | 내용 |
|---|---|
| `history/*.run` | 사용자의 혼자 플레이 기록 194개 (멀티플레이 기록은 다른 플레이어 Steam ID가 들어 있어 제외) |
| `datasets/rollout_v1, teach_v1, explore_v1, gauntlet_v1` | 전투 결정 원본 (JSONL.gz; 상태 + 탐색 봇이 고른 행동 + 결과). `PROBE_MODE=featurize FEAT_IN=dir1,dir2 FEAT_OUT=out`로 텐서화 |
| `datasets/human_picks` | 사람 카드 보상 선택 1,622개 (런 네트 형식) |
| `datasets/rewards_v1(_eval), rewards_v1_labels.jsonl.gz` | 카드 보상 화면 덤프 / 전투 기반 평가 / 정답 라벨 |
| `models/` | `distill_v2*`(현 전투 네트), `distill_v1*`, `ppo2_40`, `joint40_*`, `run_v2_*`(런 네트), `vocab_v2.json`, `deckpower_lr.json` |
| `ckpt/explore_v1` | Go-Explore 승리 경로 체크포인트 (층별 런 세이브) |
| `results/` | 벤치마크·기보 관통 결과 JSONL |

학습용 텐서(`*_feat`, 수 GB)는 커밋하지 않았다. 원본에서 재생성한다.
전투 네트 학습 예: `cd ml && python train_imitation.py DIR1,DIR2 VOCAB OUT --init ../_userdata/models/distill_v2/model_policy.pt --epochs 6 --lr 1e-4`
(여러 폴더를 쉼표로 넘기면 메모리 복사 없이 이어 붙인다. 분할이 없으면 전투 10%를 검증용으로 뗀다.)

## 7. 다음 할 일 (우선순위)

1. **오라클 벤치마크 마무리** (`_userdata/bench/hard6`) → 사람보다 못한 전투를 `PROBE_MODE=trace PROBE_SCENARIO=<이름> BOTS=oracle`로 추적해 원인 분석.
2. **오라클 탐색 품질 개선**: 프런티어 정렬을 휴리스틱 대신 가치 네트로, 후보 수 확대, 같은 상태 병합. 속도: 복원이 전투 시작부터 재실행이라
   늦은 턴일수록 비싸다(전투당 ~50 s). 프로세스 병렬(코어 수)로 처리.
3. **오라클로 기보 관통** (`tools/gauntlet.sh oracle ... TEACH_DIR`) → 사람 클리어 판 완주 수를 핵심 지표로.
4. **오라클 수순 증류**: 오라클이 고른 행동으로 전투 네트/가치 네트 재학습 → 오라클 후보 생성(`oraclen`)과 가치 평가에 재투입 (반복).
5. 전투가 사람 수준 이상이 되면: 카드/맵/상점 선택 최적화로 복귀 (`rewardeval` 교사를 오라클 전투로 교체, 덱 파워 지표 활용).

## 8. 알려진 함정

- 게임 상태는 전역: 한 프로세스에서 런 도중 다른 전투(`StartWithLoadout`)를 시작하면 런 상태가 지워진다 → 별도 프로세스/2단계 처리.
- 같은 빌드 출력 경로로 재빌드하면 돌고 있는 프로세스가 영향을 받을 수 있다 → 별도 `-o` 경로.
- 14개 이상 프로세스로 무거운 작업 시 메모리 확인 (`free -g`). 누수는 수정됐지만 전투당 수 MB씩은 늘어난다.
- `pkill -f`는 자기 셸까지 잡을 수 있다 → `pgrep -f "[b]uild_dev/Sts2Sim.Probe.dll"` 식으로.
- Expert iteration v1은 서로 다른 턴 단계의 가치를 비교해서 정책이 망가졌다 (중단).
