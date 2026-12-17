# L06 release 入口缺口｜failed+settled 终结凭据释放 — 验收报告

- 基线：`origin/master` `e60f8421`（#706 已合入，mergeCommit `02217cdecb9f45448c4598fea2e412f56dbe8850`，故 #706 不可续写，改为基于当前 master 的最小 follow-up）
- 分支：`codex-linux/dispatch-release-settled-failed`；工位 worktree `pim-dispatch-pending-expand-20261215`（原 #706 工位沿用）
- 缺口原件：L06 claim `ctx_afcec9a6ea0e`，dispatch.status=`failed`，`completedAt=2026-12-13T20:21:39.154Z`，`projection.stage.detail=settled`，`outcome=failed`，`liveness.verdict=exited`（source=`resource_release`），`resource.state/terminalState=released`；原 worktree 路径不存在（`worktree show` selector_not_found）；无 PR、无 live worker、pending 空（Home 回执 + 本工位只读复核一致）
- 写入边界：`scripts/dev/dispatch/{admit,test_admission,README}` + 本报告目录；未触真实台账 SQLite、未执行 release、未碰 master

## 判定：工具缺陷成立

原 `admit.py release` 硬要求 `dispatch.status == "completed"` 且 `stage == "settled"`。已确认规则为「凭真实释放凭据交位」：仍运行/未决/无明确结束证据才保留。本例宿主已给出完整终结凭据（failed + settled + exited + released），且原 PR 集为空、工位已不存在、pending 空，却因状态字面量不是 `completed` 被永久拒绝，calendar 与原单 R04 被卡住。这与「无明确结束证据的工位保留」的规则边界不一致：此处证据明确，只是结局是失败而非成功完成。

## 修复（窄口径）

`release` 新增 `failed`/`cancelled` 分支，须全齐才放行，与 `completed` 分支同级：

1. `projection.stage.detail == "settled"` 且 `projection.outcome == dispatch.status`；
2. `projection.liveness.verdict == "exited"`；
3. `projection.resource.state == "released"` 且 `terminalState == "released"`；
4. `completedAt` 存在且不晚于快照 `as_of`；
5. 回执 `workspace.id` 等于在飞登记工位；
6. 该工位无非 `done` 活动会话（工位选择器明确不存在才记 `worktree_state=absent`，否则记 `no_live_session`；查询异常不单独放行，仍须满足 1–5）；
7. 沿用既有门禁：非 pending 启动、key 不在 occupied/candidates、原 PR 逐个回读，只允许 MERGED/CLOSED 或 OPEN+SUSPENDED。

`completed` 分支行为不变；其它状态（含 dispatched/running/未知）一律拒绝。`proof` 新增 `dispatch_status/dispatch_outcome/dispatch_stage/worktree_state/dispatch_ended_at`，回读可核对凭据形态。无 SQLite 结构变更。

## 验收

- RED：基线仅加 3 项回归测试时 `FAILED (failures=1, errors=1)`，失败点在 `admit.py:444` 的 `status == "completed"` 门禁（明细 `red-evidence.txt`）。
- GREEN：新增 3 项全绿 —— failed+settled+exited+released+工位不存在时 release 成功且 claim 删除、releases 绑定落账、零 PR 不查 GitHub；8 个含糊变体（在途状态、未 settled、outcome 不符、liveness 未退出、resource 未释放、工位不符、结束时间晚于快照、活动会话）全部拒绝且 claim 完好；同形态带 OPEN PR 时仍被 PR 门禁拒绝。
- 全量隔离套件：`python3 -B scripts/dev/dispatch/test_admission.py` → `Ran 55 tests OK`（52 既有 + 3 新增），临时 HOME + 真实 SQLite + 假 GitHub/host。未本地跑 `dotnet test Pim.sln`（仓库硬约束）；同头 Actions 以 PR checks 为准（`DispatchAdmissionTests` 执行同一载荷，本 PR 代码路径变更须强制全量取证）。

## 遗留与上线（不在本 PR 执行）

1. 真实 L06 release 未执行：须待本 PR 合入、Home 在实合版工位重采新鲜快照并 publish 后，由原岗运行 `admit.py release <L06 key> --revision N`，回读 `proof` 与 `releases` 绑定，再由 Home 续排 calendar/R04。
2. `cancelled` 与 `failed` 共用同一全齐门禁（宿主 outcome 应与状态字面一致），无真实 cancelled 样本，靠同形态用例覆盖。
3. 独立复审沿事项 53 绑定当前完整 head 裁决，worker 不自审；换头须重新送审。
