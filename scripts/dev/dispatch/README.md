# PIM 团队派工 CLI

在仓库根目录运行 `scripts/dev/dispatch/admit.py replay scripts/dev/dispatch/example.json`。
示例的队首等待契约，后两项同时入选。**replay 只读文件；queue 只读共享台账；二者都不占位、不启动。**
需要 Python 3.10+。在线命令在同一台 Linux 宿主、同一 OS 用户下运行，还需已登录的 `gh`、Git 和该宿主提供的 Orca CLI。

## 排什么

Home 从已批准总表及原岗材料生成一次带时区的快照；`candidates` 按**既有优先级**排序，而不是按到达进程的先后排序。不要把交接后的首件或现状当作交接前的声明。

| 字段 | 约定 |
|---|---|
| `key / number / order` | 稳定工位键、单个原始编号、原工单。一个跨域切片用一个 key 和多个 domains，不要为同一工位重复建行。 |
| `owner / repo / domains` | 三个 Tech Lead：`api-web / android / windows`；仓为 `pim-api / pim-android / pim-windows`。容量域为 `api / web / android / windows / contract`。新活名额按**工位**计：每岗优先 2 条、最多 3 条工位（同一工位带 `also_numbers` 仍只计一条工位，跨域计一，见「滚动派工政策」）；仅权威契约单独最多 2 个原始编号（含 `also_numbers`）。Home、QA 可排队/占整组，不能替负责人启动。 |
| `lane / kind=repair + return_evidence` | 返修线单独声明：`kind:"repair", lane:"repair"` 带真实退回或回归失败依据 `return_evidence`，且有原 PR/dispatch 锚点（在飞）或原 dispatch 的 `launch.kind=followup/repair`（候选续派，须带原 `dispatch`、原工位 `worktree` 与 `brief` 供预留持久化绑定）。key 已 `release` 释放的原工位再返修时，`launch.prs`（可选，`仓#号` 格式）须属于释放时写入 `releases` 绑定台账的原 PR 集合，`dispatch/worktree` 须与绑定一致；绑定缺失或 PR 为空列待对账。候选不能自称返修绕过退回依据；绑定缺失列为待对账。返修只独立于新活席数：仍受文件/资源互斥、每仓一条 PR 位与权威契约最多 2 编号约束。全队共用返修线上限 3 条；由原岗原工位续派。 |
| `receipts[].kind=stopped-writing` | 执行状态回执按**最新者**（`at` 时刻、再按列表序）判定：`stopped-writing/awaiting-merge`（原稿已送审停写，须附真实 open PR，`pr_slot:true`）、`repair-resumed`（恢复执行，含 `pending`/`confirmed`）、`repair-not-sent`（宿主确认未投递）依次交替即切换当前态。同内容重复回执去重、不改变判定。当前态为停写的行交出执行名额（新活岗席或返修线席）、退出契约编号计数，但 `writes/module/resources/PR位` 与历史票据继续保护；恢复后旧停写回执只作审计、不再占席；再次停写（新 `pr_head`）或 `repair-not-sent` 立即归还席位。无此回执不得交位，沉默/超时不算。`publish` 只携带不被后续转换超越的当前停写回执，不得用旧停写压过较新的恢复。 |
| `module / reads` | 主模块取本仓模块名；不同原工单同主模块排队。另列所有只读契约（含使用的 shared），值为固定主干提交的完整 SHA；明确无依赖写 `{}`。同版只读不占独写位。待合入前提可用命名引用，状态为 pending；找不到合入事实是缺声明，不是已验证阻塞。 |
| `writes / resources` | 完整的仓内文件或目录，目录包括全部子项；不用 glob、绝对路径、符号链接或路径别名。跨仓逻辑写位另用相同的 `resources` 名称；迁移、工作流、典型生成文件及已知工位另行自动归并。先声明，后扩写。 |
| `pr_slot / pr_group` | 正式 PR 占位取 true，独立分支准备可取 false。同工单每仓一条；一个批单共用 PR 位时再填相同的 pr_group。开 PR 前用 expand 改为 true，不改变原工单或合并人。 |
| `pending_expand_writes` | 仅 occupied 行可填的具名待扩写登记，每项恰含 `path/pr/head/key/dispatch/source/stopped`：`pr` 须在行内 `prs`、完整 `head` 须与该 PR 当前 head 一致、`key/dispatch` 须与原工位/原 dispatch 一致、`source` 注明声明来源（如扩写声明文件及 SHA-256）、`stopped` 须为 `true`（路径停写至 expand 成功）。登记路径不得与生效 `writes` 或彼此父子重叠。用途：活动 PR 已实际触及但尚未经 expand 授权的路径——publish 原样保留映射与原三写位、仅登记这些路径，在线核验按 `writes + pending` 接受 PR 实际文件并反向要求登记路径确在清单内，未登记额外路径仍拒绝；queue/reserve 的保护集合（write_conflicts/surfaces）自登记起覆盖这些路径，别人候选精确/父子命中即被挡。publish 不得撤销登记、不得借登记改动生效写位/域/资源/契约/读取/PR 位；`reserve` 的车道转换也不得提前转化。仅原岗 `expand` 在已发布候选覆盖全部待扩路径时，于同一写事务把它们转为生效写位并清除登记；候选未覆盖、版本过期或非原岗时拒绝且登记与 claim 原样可重试，重复 expand 幂等。`queue` 输出 `pending_expand[]`、`status` 的 claim 读回列出 `pending_expand_writes` 路径。旧快照/旧 claim 无此字段时按无待扩路径沿原入口工作。 |
| `changes` | 仅契约变更填：逐模块 `{"by":"授权人","id":"授权号","scope":"授权范围原文","evidence":"事前回执"}`；快照 `authorizations[module][id]` 须独立列 number、order、by、scope、evidence。在线 publish 会按每个普通开放 PR 的完整文件清单归纳 `contract/modules/<module>.json`、`contract/shared.json`、`contract/fallback.json` 的实际差量；实际集合必须与 `changes` 完全相同，每个权威文件须逐文件在 `writes` 中且授权通过，否则拒绝发布。跨仓消费者即使固定旧 pin，也会因写入者的 `changes` 与读取模块相交而被互斥。不跨越业务 PR 等契约手动合入的边界。共享定义由 API/Web 单写。 |
| `evidence` | 本机可复查的声明、裁决或回执位置；不是启动许可本身。 |

`contracts[module][ref]` 记录 `state: merged|pending` 和 evidence。在线 publish 用 GitHub 上实际的 API master、Git 祖先关系和该提交的模块文件核对每一个 merged pin。模块拆分前的老 PR 可用 `legacy-occupied` 指向已合入的聚合契约提交：仅登记旧占用，不准据此另开业务。已有 PR 的最新 head、完整文件数与实际变更（含重命名前路径）必须落在已声明写位内。缺项保留在分母；只要候选缺声明或当前占用不完整，不能由局部决策推出全局零漏派。

`occupied` 单独列出**所有**实际写位（活动 worker **或**未挂起的 open PR）。声明字段同上，并附 `prs: ["pim-api#123"]` 或空数组、已知 `dispatch`、宿主完整 `worktree` 和 `session`。直接启动的会话可没有 dispatch。多域按原编号去重；同一个 worker 与其 PR 必须登记在同一行。结构化 worker 在原 worktree 续派时，新 dispatch 只有经宿主回执确认 `followUpOf` 指向旧 dispatch、形成新 Task、并保持同一 worktree，才能替换在飞的 dispatch；publish 保留原 PR 和写位。不是该原位后继的回执被拒绝，不能静默替换。只读复审不占业务写位，PR 本身仍可能占。不要把退出、沉默、无人回应、三天未更新当作关闭/挂起凭据。

一个在飞业务 PR 对应多个原始编号时，用同一行的 `also_numbers` 列出其余编号；该工位只占一条岗工位名额、写位只计一份，仅权威契约上限按编号数计（含 `also_numbers`）。原生端**另单自动同步 PR**可在 occupied 登记为 `kind:contract-sync`，用 `number:null, domains:[]`，保留原同步 order、单一模块、该模块完整 reads pin、全部变更路径、实际仓/负责人、单一 open PR 与证据。publish 回读非 fork 的同步分支、标签、完整生成物路径及实际合入 pin；不能把普通业务 PR 伪装成此类记录。它占该模块和本仓生成物/PR 位，但不是新业务编号；同一同步单的两仓不会因为生成不同语言的文件被算成重叠写入。

普通 Android/Windows 业务 PR 中的 `contract/modules/<module>.json` 可以是客户端生成的读取投影：仍按原编号、原 claim、全部真实生成物写位登记。在线核对固定 PR head 的模块、lock、操作清单及 shared 快照，将模块 lock 的源仓、完整 commit、路径、字节数、SHA256 与 `reads[module]` 的已合入 API pin 比对，再从该 API 源独立重建客户端操作投影并严格比较内容。投影实际引用 `../shared.json` 时，验证器取已核实的 shared lock commit；在线准入必须同时要求 `reads.shared` 与该 pin 完全相同，以及 `contracts.shared[pin].state` 为 `merged`。模块 pin 与 shared pin 可以是不同的已合入提交，各自分别验证 lock/source、祖先、路径、原始字节与 SHA256；不得以内容相同替代 pin 绑定或 shared 合入记录。这样 shared 依赖进入现有 `policy.conflict` 的声明读取集合，与权威 `changes.shared` 形成双向读写互斥。只有证据完全一致的模块投影不计入权威 `changes`，无需伪造 `authorizations`；不执行 PR 内脚本。缺 shared 声明、声明/lock/快照 pin 不一致或记录缺失/未合入、内容漂移、缺 lock、错误 pin、未知操作和 shared 漂移均拒绝发布。`shared.json`/`fallback.json` 的实际变更及 API 仓权威变更仍执行原逐文件授权检查，客户端所有真实文件继续接受原写位覆盖检查。

计划先复用已有归属，跳过具体阻塞，在空位内于共同保护集合上精确选择可同时启动数量最大的新活+返修联合组合（同一组互斥/席位/契约约束）；同规模时先看各岗达 2 工位的总进度、再按原优先序稳定定序。输出逐项原因、对手/证据、缺声明数、可见重复写位对；未入选给出具体冲突对手或容量原因。selected/repair-selected 表示选中，reserved 表示占位，confirmed 仅表示宿主有绑定票据的持久输入回执；不能混作已交首件或产品验收。

### 滚动派工政策（2026-12-12 起）

- **执行名额（新活）按岗按工位计算，不再按域双额。** 三岗 `api-web / android / windows` 各优先补到 2 条工位、最多 3 条工位；API/Web 合为一岗，同一工位跨 `api+web` 只计 1 次（`station` 取 `owner`）。一个工位承接多个原始编号（`also_numbers` 联合交付）仍只占一条工位名额；仅权威契约单独最多 2 个原始编号（含 `also_numbers`，编号口径）。选单、准入、预留、启动与报表（`station_seats`）统一按工位计数，不得按编号数扣减岗名额。
- **最大选择在共同保护集合上联合精确求解**：新活与返修共用同一组约束——同主模块异单、写位/资源/工位、共享读取同版、契约写入互斥、每仓一条 PR 位、版本/授权/挂起规则、岗工位帽、返修线帽与契约 2 编号帽。目标依次为：①可同时启动总数最大；②各岗达 2 工位总进度最大（求和，不按固定岗序偏向）；③原优先序稳定定序。队首受阻或缺声明继续检查后续候选，一次 `reserve` 在同一写事务预留相容整组并复验，落选逐项给出对手/容量原因。同线执行中扩写仍即时 `reuse` 优先；待批准的状态转换（停写恢复、执行中转返修线）不预应用，而是作为投标进入同一联合搜索：例如恢复的一单分别冲突两条互不相容候选时选出两条，岗满时转线请求与补位新单在同一搜索内互相腾挪。`reserve` 在同一写事务原子应用胜出转换（保留原状态/写位/PR/票据）并与新预留一起复验，`converted` 列出已应用转换，队列与预留不再分离。
- **返修独立排队但不独立于保护**：全队共用 1 条返修线、上限 3 条并行。真实退回/回归失败由原岗在原工位续派原单（`launch.kind=followup` 指原 dispatch、`pr_slot`/写位不另起），只独立于新活席数（仍受互斥与契约 2 编号约束）。独立候选须先具备可信原 dispatch 与原工位 `worktree`；已释放 key 的返修还须以 `releases` 绑定台账恢复原 PR 身份（`release` 在删除在飞行前同事务写入绑定，历史 `attempts/requests` 不动；既有真实库无该表时写事务懒创建）。`reserve` 将原 dispatch/工位/PR 绑定持久化到台账行，之后同票据可 `launch` 并在失联时 `recover`，重复通知不二次启动；绑定不齐列待对账。候选状态 `repair-selected`；返修席按当前执行态计数（恢复执行含 `pending/confirmed` 计席，`repair-not-sent` 或再次有效停写归还席位），第 4 条须等空位。
- **待审交位与恢复转换**：原稿送审停写后交出执行名额（新活岗席或返修线席，取决于当前线别），Home 可立即补位；该 PR 的文件/模块/PR 位在合并或关闭前继续保护。停写行恢复（返修或新活）是显式转换：`repair-resumed` 回执（启动时同票据盖章）使席位重新计数，保留原 PR/写位/后继与票据；宿主确认未投递时 `settle` 追加 `repair-not-sent` 归还席位，已确认执行过的一单不由此归还。`queue` 输出 `awaiting_merge`（仅当前停写行）与 `stations.*.shortfall_to_target` 让 Home 看清待补数。
- **输出新增**：`policy / stations{api-web,android,windows}.{active_new,target,max,shortfall_to_target,free_after_selected,selected_now}`（`selected_now` 只数新活工位，转换胜出后已转线行不计入 `active_new`）`/ repairs{active,selected_now,free_after_selected,keys_*}`（返修席按当前执行态计）`/ awaiting_merge[] / contract_active_numbers`（当前执行中编号）`/ total_selected_now`（新活+返修联合入选总数）`/ converted_now[] / selected[] / repair_selected[]`。`known_domain_occupancy` 保留为编号视角（`remaining` 按 2 计，含返修行），判岗名额请看 `stations`。
- **契约目录定位**：`policy.MODULES` 由脚本所在仓的 `contract/modules` 发现（其次当前目录祖先，其次环境变量 `PIM_CONTRACT_MODULES_DIR`），与调用目录无关；三岗读同一版本队列不再因 cwd 不同得到「无效的契约登记」。找不到目录时显式报错、不跳过校验。五岗仍须用同一 commit 的本目录并保留 `contract/modules`。
- **旧声明安全升级**：旧台账行无 `lane/receipts` 时默认新活线，在飞行原样保留；`publish` 不丢已有返修标记与停写回执，扩写/续派/释放路径不变。已占位超新上限的在飞新活不被追溯赶走，只挡新增补位。

### 三岗接入（给 Home 的上线方法）

1. 主人手动合并本 PR 后，Home 在本机确认三仓 checkout 的本目录为新 commit，执行 `admit.py queue` 检查 `stations/repairs/awaiting_merge`，再按既有步骤 3–5 发布全量快照（五岗同一物理库、同一 revision 语义不变）。
2. **API/Web（`api-web`）**：跨域切片用一个 key 多 domains；契约变更仍单写并逐文件授权；新增第三条须写位独立且契约编号未超 2。返修用 `kind:repair` + 原 PR/dispatch 原位续派。
3. **Android（`android`）/ Windows（`windows`）**：各岗独立补位到 2（最多 3）；原生同步 PR 仍用 `kind:contract-sync` 只占保护不占名额。返修与新活同理走原 dispatch。
4. Home 只发布/排队/占整组，不能替岗启动；各岗只对本岗 key `launch/expand/release`。真实停写后由原岗补回执、Home 发布新快照，再 `reserve` 补位；真实启动以宿主 durable 回执为准（样例验证与真实启动须分开记录）。

## 上线步骤

1. 主人手动合并后，由五岗使用同一版本的此目录（保留仓库的 `contract/modules`）。本机私有目录存工单、配置、快照、回执；**不要把这些放入 Git、PR、Actions 或外部插件**。同一用户的各 worktree 共用固定位置 `~/.local/state/pim-team-dispatch/admission.sqlite3`。不要为岗位切换 HOME、另建数据库或放到网络盘上。
2. 本机 `orca repo list --environment local --json` 确认三仓 id 和 GitHub canonicalKey。私有 config.json 格式如下，替换所有占位符；roles 登记真实的原岗协调会话，不是将被启动的 worker，终端可登记其当前 handle。使用 Orca 实际提供的可执行文件。执行一次 `admit.py init config.json`；已有库会拒绝重建。这是工具内路由约束，**不改任何宿主权限**。

```json
{
  "scope":"pim", "orca":"/absolute/path/to/orca", "max_age_seconds":300,
  "approved_csv":"/absolute/path/to/approved-orders.csv",
  "roles":{"home":["HOME-SESSION"],"api-web":["API-SESSION"],"android":["ANDROID-SESSION"],"windows":["WINDOWS-SESSION"],"qa":["QA-SESSION"]},
  "repos":{"pim-api":{"id":"API-ID","github":"OWNER/pim-api"},"pim-android":{"id":"ANDROID-ID","github":"OWNER/pim-android"},"pim-windows":{"id":"WINDOWS-ID","github":"OWNER/pim-windows"}}
}
```

先用 `admit.py draft /absolute/path/to/approved-orders.csv` 产生仅供补全的队列草案。草案不推测拟写资源，不把 CSV 行序当作派工优先级，也不把代码关 PASS 自动当作所有验收完成。保留全部编号的去向，已完结、随主单、主人不排期等可用 `not_queued[编号]="裁定与回执"` 登记。在线 publish 重新读取配置中的权威表，核对原编号、原工单、原岗、主模块以及全表分母；声明缺失的仍单列。离线 replay 不自证全局完整。

3. `admit.py observe` 只读列出三仓 open PR、本机相关会话及各 Run 中未证实释放的受管 worker（翻完所有分页）。Home 与原岗把清单同总表、在飞表、已接修者、现行授权核对；`out_of_scope_prs[仓#号]`、`excluded_sessions[会话ID]`、`excluded_dispatches[派工ID]` 仅可填写已确认范围外、只读或已结束的**具名依据**。不要用它们略过未知占用。补齐快照，标 `scope:pim`、`as_of`、`evidence`；仅在确实全量时置两个 complete 为 true。必要时先在已绑定 API 仓 fetch master（不 checkout/rebase）。用 `admit.py status` 取 revision；`admit.py publish snapshot.json --revision 0` 首次发布。后续用实际 revision。失败先补源数据，不要清空库重试。
4. **下一张已授权新单**：只列其实际可写范围及已发布依赖，既有已接修任务记 occupied，不再启动。新工位声明 `"launch":{"kind":"new","agent":"<agent>","name":"<name>","brief":"原工单全文"}`；已有 worktree 用 `kind:existing`、agent、worktree（完整 `repoId::/path`）、brief；已结束 dispatch 的修单用 `kind:followup`、dispatch、brief。无路由也能排队，不能启动。既有人员正在接修时维持该工位，不重复投递。
5. 五岗均可 `admit.py queue`；一岗执行 `admit.py reserve --revision N --request <稳定批次ID>`。SQLite 一次写事务占整组；其余竞争者读到已占用。原 Tech Lead **仅对本次新授权的 key** 运行 `admit.py launch KEY --revision N --request <稳定启动ID>`。程序先持久化 pending 票据，再在事务外通过本机 Orca 调用；同号重试只读原结果，不重发。不得借此替其他岗派业务单。
6. 记录时间窗、选中/占用分母、缺声明数，并独立读 `orca orchestration worker-show --dispatch … --full --json`、原岗首件与 GitHub PR/契约事实。同一 ticket 只应有一个真实启动或一个匹配原工位的后继 Task；取现有 CI 链接，由主人按原单合并。此步才是**经新入口实际启动**的验收，不用历史 worker 冒充。

## 故障与接续

- `launch` 返回码 0 且 confirmed：已经确认投递。返回 3：查看 state。pending（丢回复、超时、崩溃等）继续占位。查 `status` 和原 Run 的 worker/Task，找 brief 带同一票据的 dispatch，原负责人用 `admit.py recover TICKET --dispatch ID` 只读核对后确认。异仓、异单或旧回执不能认领。没有可核验回执就保留票据、向宿主/负责人核实；**禁止猜测未启动后重发**。not-sent 只表示程序在调用前拒绝，或宿主明确报告未产生效果；纠正输入后才可用新请求号。
- scope 变动：Home 更新候选声明并 publish；原岗先 `admit.py expand KEY --revision N`。该命令在一个共享写事务中重查新增/旧写位、PR 位、版本和容量，只增不减。被挡不能写。已启动的外部工位只做只读对账，未经原岗确认不发送任何指令。行内有 `pending_expand_writes` 时候选须覆盖全部登记路径，成功后登记原子转为生效写位；未覆盖则拒绝且登记不变（Home 重发候选后可重试），此期间该工位不得 launch 提前使用待扩路径。
- release：Home 核对新的完整快照（含结束后的时间及当前所有 open PR）并 publish；原岗运行 `admit.py release KEY --revision N`。漏列不会自动释放旧位；已知 PR 逐个从 GitHub 回读，仍 OPEN 且未 SUSPENDED 则拒绝；仍运行、未决或无明确结束证据的工位保留。挂起需实际标记，恢复时重新排队。不会关 PR、改标签、删分支或自动合并。dispatch 为 `failed`/`cancelled` 时与 `completed` 同样凭真实终结凭据交位，但须全齐：`projection.stage.detail=settled`、`outcome` 与状态一致、`liveness.verdict=exited`、`resource.state/terminalState=released`、`completedAt` 不晚于快照 `as_of`、回执工位等于登记工位且该工位无活动会话（工位已不存在记 `worktree_state=absent`）；任一缺失仍拒绝。`proof` 另记 `dispatch_status/outcome/stage` 与 `worktree_state` 便于回读。
- queue/status/observe 不写库。publish 只增/核对在飞声明；reserve 不创建 worker。未校准双时钟、身份不匹配、快照超过有效期、网络/源证据不完整时停止在线派单，replay 仍可用。角色身份映射是同用户操作约定，不是对拥有 shell 权限者的安全隔离。

## 宿主覆盖：部分

| 五岗路径 | 经过此入口 | 绕开此入口的实际边界 |
|---|---|---|
| 新 worktree、已有 worktree | reserve → 原岗 launch → worker-start；绑定本地 PIM 仓。已有树拒绝主干/归档及仍在使用的工位。 | GUI 新建、原生 CLI、直接 agent launch 不会访问本库。 |
| 原岗返修、结构化会话 | 先核旧 dispatch 确已结束，再 send 至原 dispatch；新 Task 须同时匹配 followUpOf、原 worktree 和票据，同仓异树不予确认。活动工位只复用。 | 直接 send/结构化启动、恢复与已运行会话自行扩写不受脚本强制。 |
| 自动化 | 自动化**显式调用本入口**，按原岗身份且声明齐全，才有同样的原子检查。 | 宿主的 `--precheck` 仅在定时运行前检查退出码；Run now / `automations run` 明确绕过它。不能用始终能成功输出计划的 queue 作准入退出码。 |

Orca 1.4.291 的该运行时不提供 plugin service。文档中的 agent.launch.before 只拦终端 agent CLI 启动，不拦恢复；不是结构化/返修的共同闸口。原生 gate-create 必须指定已有 Task，并非对所有新 Task 生效。这里没有替换 Orca、加全局 shell 包装器或改变权限。要实现真正强制，需要宿主在**已解析本地 PIM 仓/角色之后、创建 worktree/Task/worker 或投递 prompt 之前**调用同一 admission 服务；将 UI、已有树、automation、structured start 和已结束 dispatch 的 follow-up 都接入，透传唯一票据、幂等请求和最终回执。对活动工位的 scope 变更还需接入扩写授权，文件系统本身不被此 CLI 拦截。未接通前只声称团队入口内强制。

## 验证

`python3 -B scripts/dev/dispatch/test_admission.py` 运行临时 HOME 的进程级竞争、读写互斥、回执恢复和独立穷举对照。无业务 worker、无生产数据库。现有 build-api 的常规测试分片通过 `DispatchAdmissionTests` 执行同一套用例；CI 不接触本机真实队列。实际订单/回执的历史对账、局部演练和新入口实启证据应分别保存在本机工单目录。
