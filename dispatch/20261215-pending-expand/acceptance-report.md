# 事项 3／56｜保留活动 PR 写位保护的扩写过渡能力 — 验收报告

- 基线：`origin/master` `9488d451c7a90fad204b045e180a3711fa1127ca`（开工时与任务书最近核实的 master 一致）
- 分支：`codex-linux/dispatch-pending-expand`（非 master）；工位 worktree `pim-dispatch-pending-expand-20261215`
- PR：2746267826/pim-api#706 https://github.com/2746267826/pim-api/pull/706 ；完整 head 以 PR 当前头部为准（首推头 c4d14f69529d7cf3423866e69e5f01c28c62ce65），换头后须以新五行重新送审
- 死锁原件：`20261215-r164-k03-entry-blocker-receipt.json` SHA-256 `40957c5172f508886ea109b3c49131a05f85c46310bc6fef375e79522d1fb127`（开工核对一致）
- Windows 声明原件：`133-K03-windows-v2-expand-declaration-r164.json` SHA-256 `ca60118f44d33f7d2132fb01a4941c792570556df8d3ae73679ab98e1d8fa062`（与任务书一致）；PR 2746267826/pim-windows#101 五路径、head `61ab37dabb52efb604005e3f3522f2aa735c199b`、原 dispatch `ctx_9658a221a154`、原三写位以该原件与死锁回执为准
- 写入边界：`scripts/dev/dispatch/{policy,store,admit,test_admission,README}` + 本报告目录；未触真实台账 SQLite、未操作真实 PR/dispatch、未写生产数据

## 技术方案（字段语义）

新增 occupied 行具名字段 `pending_expand_writes`，每项恰含七字段：

| 字段 | 语义与校验 |
|---|---|
| `path` | 待扩路径（仓内规范路径）；不得与生效 `writes` 或同登记其他路径父子重叠/重复 |
| `pr` | 当前活动 PR，须在行内 `prs` 中 |
| `head` | 该 PR 完整 40 位 head；在线核验时须与 GitHub 当前 head 全等 |
| `key` | 原工位键，须与行内 `key` 一致 |
| `dispatch` | 原 dispatch，须与行内 `dispatch` 一致（ctx_ 格式） |
| `source` | 声明来源（文件名前缀 + 可核 SHA-256 等可复查出处），非空 |
| `stopped` | 停写声明，须为 `true`：登记至 expand 成功前该路径停写 |

三门一致性修复：

1. **publish（store.publish）**：生效写位/域/资源/契约/读取/PR 位与原 claim 的全等校验不变；`pending_expand_writes` 只可新增登记或原样携带，不得撤销、不得借登记夹带其他字段变化。登记逐项复核 key/PR/head/stopped 绑定；经核实的后继 dispatch 才把携带登记的 dispatch 归一到生效 dispatch。publish 后原生效写位仍为原 claim 写位（K03 三路径）。
2. **verified_inputs / verify_open_pr（admit）**：PR 实际文件按 `writes + 本 PR pending 路径` 接受核验；未登记额外路径仍以「实际写位漏报」拒绝；反之登记路径必须确在 PR 实际清单中，head/key/dispatch/stopped 绑定不符逐项拒绝。契约差量核验同样认登记覆盖，但 changes 事前授权校验不变。
3. **queue/reserve（policy/store）**：保护集合 = 生效写位 + 待扩路径（`protected_writes`，含 surfaces 共享位归并）。精确、父、子路径命中待扩路径的他人工位/候选一律冲突；`queue` 输出新增 `pending_expand[]` 汇总。`reserve` 应用车道转换时保持原生效写位与登记不变，不提前转化。
4. **expand（store.expand）**：原岗在已发布且新鲜的快照窗口内执行；已发布候选必须覆盖全部待扩路径，否则拒绝且登记/claim 原样（可由 Home 重发候选后重试）。成功在同一写事务把待扩路径转为生效写位并清除登记（原子）；重复 expand 在同 revision 读回已转化 claim，幂等成功、不二次写入。登记未转化期间 `launch` 被拒，杜绝提前使用待扩路径。

旧状态兼容：无 `pending_expand_writes` 字段的旧快照、旧 claim（JSON）、旧票据按无待扩路径沿原入口工作（专门回归测试覆盖）；新增字段只是 occupied 行可选键，旧代码读新数据以外的场景不在本单范围（工具要求五岗同版本、见 README）。

## 三条验收逐项结论

### 验收 1：隔离复现三门死锁 + 发布→选中→原岗扩写→回读完整流程 — PASS（隔离证据）

- 有效 RED：先写 11 项新测试再实现，基线 `9488d451` 上以同一测试集运行结果为 `FAILED (failures=6, errors=3)`（2 项守卫/对照通过），失败均来自目标行为缺失的业务断言而非编译/环境问题；明细见 `red-evidence.txt`。
- 完整流程（`test_verified_publish_pending_expand_then_original_station_expand`，临时 HOME 隔离 SQLite + 假 GitHub/host 回执走真实 `verified_inputs→store.publish→queue→store.expand→再 publish 收口` 代码路径）：publish 后 claim 生效写位仍三路径、两待扩路径具名登记保留 PR 映射/原 dispatch；queue 决策为 `reuse`；Windows 角色 expand 返回五写位且 `pending_expand_writes` 清零；持久化回读五写位、重复 expand 幂等、下一版 publish 以五生效写位收口成功。
- 活动 PR 实际路径全部接受核验且反向核验登记路径确在清单（`test_open_pr_diff_accepts_registered_pending_expand_paths`）。

### 验收 2：正负对照与既有校验沿用 — PASS（隔离证据，真实台账未动）

负对照逐项（均有隔离测试断言且失败后状态可回读）：

| 对照 | 测试 |
|---|---|
| 未知额外路径（PR 多出未登记文件） | `test_open_pr_diff_accepts_...`（evil.cs）、`test_verified_inputs_rejects_unregistered_extra_pr_path`（evil/extra.cs，库内零 claim、revision 不变） |
| 精确/父/子路径冲突 | `test_pending_expand_paths_block_queue_candidates_until_expand`（精确命中、父目录 `tests/ClientWindows`、子路径 `...IsolatedApiHarness.cs/extra` 均被 incumbent 挡下，无关候选照常入选）；`test_reserve_...` 的 reserve 级同名拦截 |
| 声明与候选不匹配 | 部分覆盖候选 expand 被拒（`test_partial_candidate_expand_fails_intact_then_republish_and_retry`），登记不变；重发全覆盖候选后 expand 成功（可重试） |
| PR/head/dispatch 绑定不符 | `test_pending_expand_declaration_binds_every_field`（pr 不在行内、head 非 40 位、key/dispatch 不符、缺 source、stopped≠true、路径不规范、与生效写位重叠、登记内父子重叠、候选行登记待扩一律拒绝）；`verify_open_pr` 的 head/dispatch 直查 |
| 过期 revision / 非原岗 | `test_pending_expand_guards_role_revision_and_expiry`（异岗、错误 revision、快照过期三拒，claim 完好，随后正常 expand 成功） |
| 提前使用待扩路径 | 持有人 `begin_launch` 被拒（同 partial 测试）；他人候选占用待扩路径被 queue/reserve 保护挡下 |
| 重复/并发 expand | 同 revision 第二次 expand 幂等返回五写位（主流程测试）；expand 走既有 `BEGIN IMMEDIATE` 写事务，并发基础设施由既有五进程竞争用例覆盖（本次未新增进程级 expand 竞争用例，见缺口） |
| 中途失败安全回读与重试 | publish 夹带写位扩写/资源变更/错绑 dispatch 三拒后 revision 与 claim 不变（`test_publish_pending_expand_cannot_smuggle_other_changes_or_drop_pending`）；verified_inputs 失败库内零写入；partial expand 失败后重发候选重试成功；重复 publish 同一登记去重不复制（partial 测试内断言登记恰两项） |
| 原工位/每单每仓/共享资源/三岗容量/契约上限 | 沿用既有 `plan/blockers/_cap_blockers` 与 reserve 复验路径（全量回归 52 项含 AC3、契约超限净增量、原行保护、返修线、三岗席位既有断言全部通过）；本次新增待扩路径进入同一冲突/容量集合，未绕过任何上限 |

### 验收 3：follow-up PR 与送审证据 — 进行中（以 PR/五行回执为准）

- 本 PR #706 自 `9488d451` 起，差量限于派工工具五个文件 + 本报告；同头 Actions 以 PR checks 为准（`build-api` 内 `DispatchAdmissionTests` 执行同一 Python 套件），run 链接见五行回执评论。
- 独立复审沿事项 53 由独立复审官签发绑定当前完整 head 的裁决；worker 不自审。五行回执在 PR 评论与本目录 `five-line-receipt.txt`（终局版随 CI 链接回填）。
- 合并资格：最新同头 PASS + 全部必需检查（CI Gate 等）齐备后由 Home 按原授权链办理；换头须重新送审。
- 实台账后续（publish→原岗 expand→release→补位）在实合版本核验后由 Home 与三岗绑定会话接续，不在本 PR 内执行。

## 独立测试审查（自查与边界说明）

- 自查结论：RED→GREEN 同一测试集；全量 `python3 -B scripts/dev/dispatch/test_admission.py` 本地结果 `Ran 52 tests OK`（41 既有 + 11 新增）。证据等级：真实 SQLite 事务/约束 + 真实代码路径，GitHub/Orca host 以既有夹具方式 mock；未接触真实台账、真实 PR 或设备。
- 独立审查：按分工由事项 53 独立复审官完成（绑定完整 head），本报告不预支其结论；Critical/Important 以复审裁决为准，返修后换头重审。

## 遗留缺口（明示）

1. 真实台账的 publish/expand/release/补位未执行（本单边界：隔离验证，实合后原授权链接续）；K03 两待扩路径在此之前仍停写。
2. 进程级并发 expand 未新增用例：顺序幂等已证，写事务串行化由既有五进程 reserve 竞争用例与 `BEGIN IMMEDIATE` 保证；如复审要求可补。
3. `stopped:true` 是登记声明而非文件系统强制（与现有工具「团队入口内强制」边界一致，见 README 宿主覆盖表）；待扩窗口内若需换后继 dispatch，须先经 publish 的后继核验归一或先 expand。
4. 若上线时 #101 head 已前进或文件清单变化：登记 head/实际清单须按新实况重采（head 不符会被拒），不得沿用本报告中的旧 head 机械发布。

## 实合后真实台账顺序（供 Home/原岗）

1. Home 在本机确认三仓 checkout 为实合版派工目录，按既有上线步骤重采新鲜全量快照：K03 occupied 行保留 `pim-windows#101` 映射、原三生效写位、原 dispatch `ctx_9658a221a154`，`pending_expand_writes` 登记两条测试路径（pr/head 以 GitHub 当前值、key=K03-windows-v2、source 注明 133 声明原件及 SHA-256、stopped=true），candidates 含 133 五写位声明。
2. `admit.py publish`（verified_inputs 在线核验）→ `queue` 确认 K03 决策 `reuse`/`repair-selected` 且 `pending_expand` 汇总在列。
3. Windows 原岗绑定会话在新鲜 revision 窗口内执行 `admit.py expand K03-windows-v2 --revision N` → 读回断言 claim writes 为五路径、待扩登记清空、dispatch/PR 不变；失败则停写并按 expand 错误（候选未覆盖/版本过期）由 Home 重发候选或重采窗口后重试，禁先写后补。
4. 下一版 publish 以五生效写位收口；其后 Home 按既有新鲜快照顺序办理 O03/O06 等 release 与补位（Windows O02-windows-v3、Android Q06、API/Web Q03 以新鲜 queue 与原岗凭据为准）。

实际观察项：publish 后回读生效写位仍三路径且两路径在 `status`/`queue.pending_expand` 中具名可见；expand 返回 `converted` 两路径；收口 publish 后 `pending_expand` 不再含 K03。
