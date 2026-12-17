## 概述 / Overview

修复统一派工入口 `release` 门禁缺陷：dispatch 以 `failed` 明确终结（settled + released）时无法释放 claim，L06/calendar 与原单 R04 被永久卡住。本 PR 基于当前 master（`e60f8421`，#706 已合入不可续写）开最小 follow-up，不另开重复方向的 PR。/ Fix the dispatch `release` gate: a dispatch ending `failed` with explicit settled evidence could never free its claim. Minimal follow-up on current master (#706 already merged).

## 技术修改 / Technical changes

- `scripts/dev/dispatch/admit.py`：`release()` 新增 `failed`/`cancelled` 分支，与 `completed` 同级凭真实终结凭据交位，须全齐 `stage=settled`、`outcome` 与状态一致、`liveness=exited`、`resource.state/terminalState=released`、`completedAt` 不晚于快照、工位绑定一致且无活动会话；`completed` 行为不变，其它状态仍拒绝。`proof` 新增 `dispatch_status/outcome/stage/worktree_state`。新增 `_worktree_absent()` 仅当宿主明确 `selector_not_found` 时记工位不存在。无 SQLite 结构变更。
- `scripts/dev/dispatch/test_admission.py`：新增 3 项回归（成功释放、8 个含糊变体拒绝、OPEN PR 仍拒绝）。
- `scripts/dev/dispatch/README.md`：release 段补充 failed/cancelled 全齐门禁语义。
- `dispatch/20261215-release-settled-failed/`：验收报告与 RED 证据。

## 功能变化 / Feature changes

无 / None（派工工具内部门禁修复；用户可见的仍是原岗在新鲜快照后 release 交位的既有流程，只是失败终结的工单不再被状态字面量永久卡住）。

## 如何体验 / How to try it

无面向终端用户的画面变化。运维侧验证：合入本 PR 后，Home 发布新鲜快照，原岗对已 settled+released 的 failed 工单执行 `admit.py release KEY --revision N`，应返回 `released` 且 claim 删除、`releases` 绑定落账、`proof.dispatch_status=failed`；任一凭据缺失则拒绝并保留占位。

## 测试 / Tests

- 有效 RED（基线 `e60f8421`，仅加新测试未改 admit 时）：`Ran 3 tests FAILED (failures=1, errors=1)`，失败点 `admit.py:444` 的 `status == "completed"` 门禁。明细见 `dispatch/20261215-release-settled-failed/red-evidence.txt`。
- 实现后：`python3 -B scripts/dev/dispatch/test_admission.py` → `Ran 55 tests OK`（52 既有 + 3 新增，临时 HOME + 真实 SQLite + 假 GitHub/host）。
- 同头 Actions：本 PR 代码路径需强制全量（`workflow_dispatch force_all=true`）取得 `build-api` 内 `DispatchAdmissionTests` 同头终态后才送独立复审；普通路径过滤 CI 不冒充全量证据。真实 L06 release 未在本 PR 执行。

## 需求与验收映射 / Requirement & Acceptance Mapping

| 编号 | 实现（文件/函数） | 验证方式 | 结果 | 证据 |
|---|---|---|---|---|
| AC1 判定门禁是否违反「凭真实释放凭据交位」 | `admit.py release` 只读复核 + 宿主回执 | 只读核 `ctx_afcec9a6ea0e`：failed+settled+exited+released、无 PR、工位不存在、pending 空 | PASS | `dispatch/20261215-release-settled-failed/acceptance-report.md` 判定段 |
| AC2 failed/cancelled 全齐终结证据可 release，含糊状态拒绝 | `release()` 新分支 + `_worktree_absent` | 3 项新回归：成功释放 / 8 变体拒绝 / OPEN PR 拒绝 | PASS | 本地 55 项 OK；同头强制全量 run 见 PR 评论五行 |
| AC3 不改 SQLite、不碰 master、不代执行真实 release | 差量仅 admit/test/README + 报告目录 | `git diff --stat origin/master...HEAD` 核对范围 | PASS | 本 PR 差量 5 文件 |
| AC4 同头 Actions 全量证据 + 独立复审 | `force_all=true` workflow_dispatch | 同头终态后补五行回执评论再交事项 53 | NOT-VERIFIED | 待强制全量终态（不冒充，见测试节） |
| AC5 真实 L06 release 及 calendar/R04 续排 | 实合后 Home publish + 原岗 release | 合入后由原授权链执行 | NOT-VERIFIED | 本单边界外，报告已写明顺序 |
