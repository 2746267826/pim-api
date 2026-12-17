# 事项 56｜#704 实合后统一入口接续核验（只读，未改代码、未开新 PR、未回滚）

核验时刻：2026-12-14 约 15:41+0800（07:41Z）。执行岗=self（本 worker，仅只读回读）。
同目录原始输出：status-before.txt（正式入口 status 因本 worker 会话未登记岗位被拒）；
queue-plan-readonly.json（用 master 版 policy.plan 对真实快照+真实 claims 只读重算，未写库）。

## 1. 版本回读
- master（origin/master 实测）：f4213e909d99a88f591069933f41c88abcf4b66b
  parents: afa08376a5c41058983ba31462c9307ff1e230f5（#703 merge）+ b3f01a33265e30283d23f918f5b285a99bc5bd75（#704 head）
  = 任务书固定基线一致。本地 master 指针陈旧（222ae27b），以 origin/master 为准，未 checkout/rebase。
- 统一入口版本（master blob）：admit.py d5af7face878b8d65b8f6830ccfa454899fd80bd；
  store.py 8b8e8cb83eabd61d1c58432e44dfd429d0def72e；policy.py b4265c9cfd587b10eac32e470de1f2ca2449692f。
  本工作树 HEAD=b3f01a33 与 master 这三文件 blob 相同（#704 只改 store.py+test_admission.py，相对 afa08376 为 +33/-18 行等，已核）。
- 共享台账：~/.local/state/pim-team-dispatch/admission.sqlite3（store.database()==Path.home()/... 同一真实库；本机无临时 HOME 冒充），
  开工实测 revision=139（与交接 139 相同，但系本次重新回读 system 表，非沿用结论）；末笔 history 2026-12-13T20:14:27Z（L06 confirmed）。
  claims=8（V23...G02 reserved / J02-followup confirmed #701 / K03-windows-v2 confirmed / L06 confirmed contract / L14 confirmed / M04-windows observed / P01-api-only confirmed #700 / Q01-web confirmed #696），
  attempts pending=0（全部 40 confirmed），requests=64，releases 表不存在（懒创建，未触发写事务）。
  snapshot as_of=2026-12-13T20:10:44.795Z，max_age=300s → 核验时已过期约 11.5 小时：queue 仅标 inventory_fresh=false，reserve 的 fresh() 硬拒绝。
- 正式入口 status/queue 阻塞：`python3 admit.py status`（master 版，在 master-dispatch 副本目录运行）返回
  {"error":"此调用未绑定唯一已配置的 PIM 岗位"}。原因：context() 以 ORCA_AGENT_SESSION_ID/ORCA_TERMINAL_HANDLE 匹配 config.roles 五岗，
  本 worker 会话 043000fa-... 及 handle structworker_... 均不在册（api-web 在册为 23932021-... 与协调会话 c4c22f92-...）。
  这是身份未登记，不是台账损坏；未冒用他人岗身份、未改 config。

## 2. queue → reserve 实合后核验（真实台账，正式入口命令口径）
正式 queue/reserve 均无法由本岗执行：①身份未绑定（上）；②快照过期（reserve.fresh 必然拒绝）；
③无合规可测候选（下）。因此未调用 reserve，未产生任何 revision 变化（after 复核仍 139，见 after.txt）。
以 master 版 policy.plan 对真实快照+真实 claims 只读重算（queue 的纯决策部分；reserve 的写事务重验逻辑另行逐行核对）：
- selected=[K03-windows-v2（已持有续选）, N03-api-web, P01, Q04-windows-v2, S90-...]，repair_selected=[]，converted_now=[]；
  contract_active_numbers=[L06]（上限 2，base=1，未触顶）。即：当前台账不存在「已超上限的遗留契约编号 + 在飞转换」场景，
  也不存在代码失败证据；转换净增量口径在真实 base 上只能作算术核对（L06 同号转换 added=∅；真新增 E02 时 union=2 仍在限内；
  构造超限 base 时真新增必越限）——算术核对不冒充真实 reserve 验收。
- 唯一真新增契约候选 E02-contract(number E02)：status=blocked（与 V23/G02 读 native-notes 未同版、L06 的 pim-api:contract-generated 资源冲突、M04-windows 读取冲突），
  不在 selected 中。双拒绝的 reserve 侧无法用它实证：reserve 只处理整批 selected，blocked 候选根本不进批；且身份/新鲜度已先拒绝。
- selected 五项全部属他人原岗真实启动候选（windows/android/api-web 各岗，含 #696 之外的新工单）；reserve 整批会一次性占位五项，
  与「不得占用他人写位、可随后 release 复原」前提冲突，且 release 需新鲜全量对账+worker/open PR 核验，本岗无权代放。故停在 reserve 前，标 BLOCKED/NOT-VERIFIED（见五行）。
- 代码一致性静态核对：master store.reserve 契约重验已改为净增量口径（base_numbers 取 pre_batch_held，pending-batch_is_new，
  added_numbers=pending-base，require union<=CONTRACT_MAX_NUMBERS），与 queue 侧 plan() 的 numbers 检查同口径；
  未发现 queue/reserve 不一致的新冲突场景。隔离回归（test_admission）本次未运行（本地测试预算+只读定位），不以隔离结果冒充真实台账验收。

## 3. 真实 Home 投递核验
- 本 worker 未登记岗位、非 Home、非任何原岗；attempts pending 为空，无待认领票据；无「已有有效票据且原岗明确待接续」的可投递候选。
- 本次为核验任务、无对外投递授权，遂未执行 launch/recover，未重复投递任何候选（亦无隔离 HOME 输出冒充）。
- 结论 NOT-VERIFIED：缺口=真实投递需 Home 在新鲜快照+在册 Home 会话下 publish 新 revision 后，由原岗凭新 revision launch；
  本单的 release 条件与唤醒来源见第 4 节。责任岗：Home（快照发布）→ 各原岗（launch/recover）。本核验 worker 不代投。

## 4. 管理线处置（#703/#704 原票据逐条）
关键事实：#703/#704 管理线在本机台账中没有 claim/attempt/request/repair 记录——
claims 8 项无管理 key；attempts 40 项全为业务 key（无 703/704/rolling key）；requests 的 703/704 字样命中均为 head/路径子串误检（已逐一核上下文）。
管理线入账方式为快照 excluded_dispatches/excluded_sessions/out_of_scope_prs 具名登记（excluded_dispatches[ctx_000fc9762d2c]=事项56 管理工位；
out_of_scope_prs[pim-api#697]=事项56 管理队列；excluded_sessions[1f8ab440-...]=事项56 管理入口工作），
且该快照 as_of=2026-12-13T20:10Z 早于 #703(12-14T05:23Z)/#704(12-14T07:31Z) 实合。
- #703 原票据（ctx_852e6553b75f / task_46c50da1d4b4）：台账无条目 + PR 已实合 MERGED(merge afa08376)。无占位可释→保留结论：不执行 release（无票可释），
  管理工位排除登记待 Home 下次 publish 时刷新（补登 #703/#704 已合事实）。释放条件=Home 新快照核对后自然消项；唤醒=Home publish。
- #704 原票据（ctx_eeaccdfa1aab / task_0fea2738c80e）：同上，PR 已实合 MERGED(merge f4213e90)，台账无条目→不执行 release，保留待 Home 刷新登记。
- 原始链根 ctx_000fc9762d2c / task_2c58eabfa974：台账仅 excluded_dispatches 具名排除，无 claim/attempt→保留，待 Home 刷新。
- 本 worker 自身（043000fa-...）：不在 roles、不在 excluded_sessions、无管理候选→无票据可释/保留；停写基线=只读，无写位占用。
  说明：未在本台账发现「管理线原票据仍占业务席位」——repairs_active 4 项全为业务（J02-followup/M04-windows/P01-api-only/Q01-web），
  管理线未挤占业务 160 项实做计数。

## 5. 事项 56 五行（标 PASS/NOT-VERIFIED/BLOCKED）
1. 真实台账版本回读：PASS — master=f4213e90...（双亲核对一致），入口 blob 三件套已记，真实库 revision=139 为本次回读。
2. queue→reserve 实合后一致性（真实台账）：BLOCKED — 无超限遗留+转换场景、快照过期、本岗身份未登记、selected 五项全为他人候选；
   只读 plan 重算与 reserve 代码净增量口径静态一致，未发现代码失败，但无真实 reserve 回执，不标 PASS。
   解除条件：Home 用在册会话发布新鲜快照（含超限遗留转换或真新增触顶场景）后，由对应原岗执行 queue→reserve 并回传 before/after。
3. 真实 Home 投递：NOT-VERIFIED — 无合规待接续候选与投递授权；需 Home 新鲜 publish + 原岗 launch 回执。责任=Home/各原岗，唤醒=新 revision 发布。
4. 停写补位（管理线原票据释放/保留）：PASS（处置结论）— #703/#704/根链三条均无台账占位、无票可释，结论为保留待刷新登记，不释放他人票据、不回滚；
   本岗只读停写，未占写位。补位本身待 Home publish 后自然完成（业务席位当前 api-web/android/windows 均未被管理线挤占）。
5. 并行实做（业务 160 项推进）：NOT-VERIFIED — 本单不计入；真实台账显示业务 claims 8 项仍在（#696/#700/#701 等 open PR 未合），
   无本岗可启动的合规业务候选，不冒充推进。#703/#704 管理修复不计入业务实做数。

## 6. 证据索引（本机 dispatch/20261214-item56-704-postmerge/）
- status-before.txt：正式入口 status 被拒原始输出（身份未绑定）。
- queue-plan-readonly.json：master policy.plan 对真实快照只读重算摘要（selected/contract/stations/repairs）。
- after.txt：收尾复核 revision/claims/attempts（与 before 一致，证明零写入）。
- master-dispatch/：origin/master 的 scripts/dev/dispatch 归档副本（运行入口版本留证，非仓库源码改动）。
