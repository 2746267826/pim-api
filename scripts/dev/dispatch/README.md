# PIM 团队派工 CLI

在仓库根目录运行 `scripts/dev/dispatch/admit.py replay scripts/dev/dispatch/example.json`。
示例的队首等待契约，后两项同时入选。**replay 只读文件；queue 只读共享台账；二者都不占位、不启动。**
需要 Python 3.10+。在线命令在同一台 Linux 宿主、同一 OS 用户下运行，还需已登录的 `gh`、Git 和该宿主提供的 Orca CLI。

## 排什么

Home 从已批准总表及原岗材料生成一次带时区的快照；`candidates` 按**既有优先级**排序，而不是按到达进程的先后排序。不要把交接后的首件或现状当作交接前的声明。

| 字段 | 约定 |
|---|---|
| `key / number / order` | 稳定工位键、单个原始编号、原工单。一个跨域切片用一个 key 和多个 domains，不要为同一工位重复建行。 |
| `owner / repo / domains` | 三个 Tech Lead：`api-web / android / windows`；仓为 `pim-api / pim-android / pim-windows`。容量域为 `api / web / android / windows / contract`，每域最多两个不同原始编号。Home、QA 可排队/占整组，不能替负责人启动。 |
| `module / reads` | 主模块取本仓模块名；不同原工单同主模块排队。另列所有只读契约（含使用的 shared），值为固定主干提交的完整 SHA；明确无依赖写 `{}`。同版只读不占独写位。待合入前提可用命名引用，状态为 pending；找不到合入事实是缺声明，不是已验证阻塞。 |
| `writes / resources` | 完整的仓内文件或目录，目录包括全部子项；不用 glob、绝对路径、符号链接或路径别名。跨仓逻辑写位另用相同的 `resources` 名称；迁移、工作流、典型生成文件及已知工位另行自动归并。先声明，后扩写。 |
| `pr_slot / pr_group` | 正式 PR 占位取 true，独立分支准备可取 false。同工单每仓一条；一个批单共用 PR 位时再填相同的 pr_group。开 PR 前用 expand 改为 true，不改变原工单或合并人。 |
| `changes` | 仅契约变更填：逐模块 `{"by":"授权人","id":"授权号","scope":"授权范围原文","evidence":"事前回执"}`；快照 `authorizations[module][id]` 须独立列 number、order、by、scope、evidence。在线 publish 会按每个普通开放 PR 的完整文件清单归纳 `contract/modules/<module>.json`、`contract/shared.json`、`contract/fallback.json` 的实际差量；实际集合必须与 `changes` 完全相同，每个权威文件须逐文件在 `writes` 中且授权通过，否则拒绝发布。跨仓消费者即使固定旧 pin，也会因写入者的 `changes` 与读取模块相交而被互斥。不跨越业务 PR 等契约手动合入的边界。共享定义由 API/Web 单写。 |
| `evidence` | 本机可复查的声明、裁决或回执位置；不是启动许可本身。 |

`contracts[module][ref]` 记录 `state: merged|pending` 和 evidence。在线 publish 用 GitHub 上实际的 API master、Git 祖先关系和该提交的模块文件核对每一个 merged pin。模块拆分前的老 PR 可用 `legacy-occupied` 指向已合入的聚合契约提交：仅登记旧占用，不准据此另开业务。已有 PR 的最新 head、完整文件数与实际变更（含重命名前路径）必须落在已声明写位内。缺项保留在分母；只要候选缺声明或当前占用不完整，不能由局部决策推出全局零漏派。

`occupied` 单独列出**所有**实际写位（活动 worker **或**未挂起的 open PR）。声明字段同上，并附 `prs: ["pim-api#123"]` 或空数组、已知 `dispatch`、宿主完整 `worktree` 和 `session`。直接启动的会话可没有 dispatch。多域按原编号去重；同一个 worker 与其 PR 必须登记在同一行。结构化 worker 在原 worktree 续派时，新 dispatch 只有经宿主回执确认 `followUpOf` 指向旧 dispatch、形成新 Task、并保持同一 worktree，才能替换在飞的 dispatch；publish 保留原 PR 和写位。不是该原位后继的回执被拒绝，不能静默替换。只读复审不占业务写位，PR 本身仍可能占。不要把退出、沉默、无人回应、三天未更新当作关闭/挂起凭据。

一个在飞业务 PR 对应多个原始编号时，用同一行的 `also_numbers` 列出其余编号；每个编号占域容量，写位只计一份。原生端**另单自动同步 PR**可在 occupied 登记为 `kind:contract-sync`，用 `number:null, domains:[]`，保留原同步 order、单一模块、该模块完整 reads pin、全部变更路径、实际仓/负责人、单一 open PR 与证据。publish 回读非 fork 的同步分支、标签、完整生成物路径及实际合入 pin；不能把普通业务 PR 伪装成此类记录。它占该模块和本仓生成物/PR 位，但不是新业务编号；同一同步单的两仓不会因为生成不同语言的文件被算成重叠写入。

计划先复用已有归属，跳过具体阻塞，在空位内精确选择最多的新切片；同样大小时按队列顺序。输出逐项原因、对手/证据、缺声明数、可见重复写位对。selected 表示选中，reserved 表示占位，confirmed 仅表示宿主有绑定票据的持久输入回执；不能混作已交首件或产品验收。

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
- scope 变动：Home 更新候选声明并 publish；原岗先 `admit.py expand KEY --revision N`。该命令在一个共享写事务中重查新增/旧写位、PR 位、版本和容量，只增不减。被挡不能写。已启动的外部工位只做只读对账，未经原岗确认不发送任何指令。
- release：Home 核对新的完整快照（含结束后的时间及当前所有 open PR）并 publish；原岗运行 `admit.py release KEY --revision N`。漏列不会自动释放旧位；已知 PR 逐个从 GitHub 回读，仍 OPEN 且未 SUSPENDED 则拒绝；仍运行、未决或无明确结束证据的工位保留。挂起需实际标记，恢复时重新排队。不会关 PR、改标签、删分支或自动合并。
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
