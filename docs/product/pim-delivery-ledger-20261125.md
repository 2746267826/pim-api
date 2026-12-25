# PIM 全量交付逐项状态台账（2026-11-25）

本文件是交付包 A–R、Z 原始 160 项的持续盘点；Release/版本与发布安全 S01 作为补充项单独列出，不计入交付包 160 项。历史细节仍保留在 [`docs/product/pim-delivery-ledger.md`](pim-delivery-ledger.md)；本文件补齐每项的平台、验收条件、历史验收文本、当前证据回填、依赖、负责 Agent、PR/HEAD、状态与下一批动作。

## 快照与口径

| 项 | 当前快照 |
| --- | --- |
| 盘点时间 | 2026-11-25 初始；2026-11-27 16:20 CST（08:20Z）整合六组只读审计（各组观测于 15:52–16:14 CST）；16:50 Asia/Shanghai（08:50Z）重新读取 #620，并冻结该时点的历史 head/run 快照。2026-12-21 17:10 CST（09:10Z）复核当前三仓库 master 与核心 160 项汇总。只读 GitHub、PR 工具与本地仓库；不访问 `pim_prod`，不运行构建或测试。 |
| 交付包 | `PIM功能确认-最终交付-20261122.zip`，SHA-256 `b488a01e6f317a2735f387a918787204791fb32a38ad9ce064a07166f4b8a864` |
| 台账文件 | 实际文件为 `docs/product/pim-delivery-ledger-20261125.md`；任务文字中的 `docs/product/pim-delivery-ledger-20251125.md` 是 `20261125` 的笔误，仓库不新增、不引用该文件。 |
| 本轮变更规模 | 六组审计回填提交 `8f43b3b6` 相对其父提交 `3dff4e6e` 为 `+256/−72`，其中含 26 项状态变化；当前 PR 分支相对 `origin/master@4123f73f` 的最终累计差异为 `+525/−119`（仅 `docs/product/pim-delivery-ledger-20261125.md`）。前者只描述该审计提交，不是 PR 总 diff。 |
| pim-api | `origin/master@4123f73fd03aa63503e618e6ad155bbbdf0f7f77`（CI 闸门修复 PR #619 合并；#597 Z01 隐私/授权收口为 squash merge `c47542e1`；#594 D04 Web merge `1dd3032d`；#600 Q08 merge `a4919618`；#589 I03/I04 merge `05552e84`；#585 J09、#588 R01、#601/#603/#604 版本与发布安全已落地）；当前契约 `contract/openapi.json` SHA-256 `5f5bffc67f26d70a15507d093d526c62c27270f4627a5feaba97b79be6eb73e7`（1,309,674 B，未变化）；master CI `45832602693` success（#619 合并后；修复 shard `PIPESTATUS` 退出码假绿）；#606 仍 OPEN（head `047563cc`），其 docs-only tree 已由 master 落地 |
| pim-android | `origin/master@b23fbe89007db6f5a47ad7522286858b567a3dba`（PR #100 I03/I04 于 2026-11-25T18:07:03Z squash merge；#97 D04 merge `c7ff54f7`；#89/#91/#94 已合并）；契约快照 SHA-256 `cf04f50ff799ff51021c4842eb18f2039fbf7a844965fbbd935dc6c0fb106ddc`（1,301,488 B），来源 `pim-api@05552e84`，已落后当前 API master；合并后 master CI `45671814150` **failure**：`Contract freshness` 失败（运行时上游 `pim-api@1dd3032d` 契约 `31ebcf4c…`/1,309,035 B），其余 build/shell/connected/codegen success；契约同步 PR #93 OPEN（head `63ce05dd`，CI `45793789400` failure：`ApiService.kt:431 search` 返回类型仍为 `SearchResultPagedResultApiResponse`，契约要求 `GlobalSearchResultApiResponse`） |
| pim-windows | `origin/master@70b735a5c7067be1a277cd19e18aa45ff50dc1c4`（PR #59 M06 工作台/载荷收口；#58 M05、#57 R04、#52 D04 鼠标手写、#53 M06 热键子项已合并）；契约快照 SHA-256 `893af01abbecd4bab0cd46600e1c6a7a3ee6777e5a9cbef33a3a9a6bc05fe318`（1,300,373 B），来源 `pim-api@b0f92b16`，已落后当前 API master；master CI `45652799869` success（含 `release`）；契约同步 PR #60 OPEN（head `7bf52b7a`，CI `45793795936` failure：`test-client-core` CS9035 `NoteTaskSuggestionDto.Kind` 测试夹具缺必填字段，需先合入 #62 的夹具修复）；#61/#62/#63 仍 OPEN |
| 2026-12-21 主干复核（历史快照） | 2026-12-21 17:10 CST（09:10Z）GitHub `master` SHA：pim-api `420e9d3c0fc3df2f76587f0801bc8d182bbadedc`（PR #731 已合入）；pim-android `e1cf75b27460b1c8a42ca71d2fe6e0e259c58b97`（#181 已合入；#183 的 G02/C17 已合入）；pim-windows `38b9f54c4fb66ad16ba54857bcf9b32e9d9d87f6`（#119 的 G02/C17 已合入）。这些 SHA 是本次复核时的 master 快照。 |
| 2026-12-25 Q07 定向复核 | 2026-12-25 21:32 CST（13:32Z）GitHub `master` SHA：pim-api `146ab5715297e2b641eddbb5f4a2dd97da1f5397`；pim-android `fcaccda2a395aaffd19bb677ba3ac59a195fdc44`；pim-windows `5d46e212e866d69d82942e47bd1b6b19ab2beb17`。Android #195、Web #611 已合并；Windows #131 仍开放，head 为 `b985ebb9ae3253c570b5b192bf4bad7b8b159632`，CI run `51789374045` pending。本次只复核 Q07，不代表其他需求行已按当前主干更新。 |
| 状态口径 | `PASS`：当前 head 且适用平台完整验收；`FAIL`：确认缺口仍存在或实现未合并；`NOT-VERIFIED`：实现存在但当前 head 无完整验收；`BLOCKED`：缺产品裁决/外部前提；`APPROVED-EXCEPTION`：交付包明确跳过或替代。不使用 `PARTIAL`；部分实现或未完成边界写入事实列。历史行中的“部分实现”是当时审计用词，不是当前状态值。 |
| 2026-11-27 初始审计汇总 | **0 PASS**。六组只读审计没有建议任何 PASS。A–R、Z 核心 160 项当时合计 `0 PASS / 103 FAIL / 49 NOT-VERIFIED / 2 BLOCKED / 6 APPROVED-EXCEPTION`；S01 为独立补充项 `NOT-VERIFIED`，不计入 160 项。分组为 A–C `0/32/13/0/3`、D–F `0/12/9/0/1`、G–H `0/18/6/0/0`、I–J `0/11/2/0/0`、K–M `0/12/12/0/0`、N–R/Z `0/18/7/2/2`。Q01/Q07 当时为 `BLOCKED`；R05-AC05 另有永久墓碑容量策略阻塞。初始六项批准例外为 B15/C14/C21/E03/O04/Q02。对应仓库 SHA、契约和 PR 状态见下方 2026-11-27 历史记录。 |
| 2026-12-21 核心 160 项汇总（历史快照） | 当时记录为 `0 PASS / 98 FAIL / 54 NOT-VERIFIED / 2 BLOCKED / 6 APPROVED-EXCEPTION`，合计 160。12 月 21 日后已有多项 PR 合并，不能把这组数字当作当前计数；完整汇总需等待逐项表按当前三仓 master 重新复核。S01 单独为 `NOT-VERIFIED`，不计入交付包 160 项。 |
| 2026-12-25 Q07 状态更正 | Q07 从 `BLOCKED` 改为 `FAIL`。ZIP 明确允许完整 `Conflict` 回执后清理本机副本，F09 保全服务器冲突双方与本机清理规则不冲突。Windows PR #131 尚待合并。该定向更正不重算其他需求的汇总。 |

> 关键防回归规则：不把旧 PR head、旧 CI、demo、历史源码审计或客户端契约快照当作当前 head 的 PASS；`NOT-VERIFIED` 不是通过；**代码合并 ≠ PASS**。原始状态以 2026-11-05 `PIM功能表.md` 为准（64 `[x] ✅` / 57 `[~] 🟡` / 39 `[ ] ❌`），该基线保持不可变。下方“2026-11-27 仓库与契约基线”及其 PR/CI 记录均为该时点的历史快照，不代表当前 master；各日期的主干 SHA 见上方对应复核行，核心 160 项当前汇总待完成逐项复核。`api-v26.11.1174`/`1182`/`1273` 是历史 pre-release 记录，不等同于正式发布或生产部署证据。

### 2026-11-27 16:20 CST 仓库与契约基线

本轮以 GitHub 只读查询、三个仓库 `origin/master` 和 `contract/openapi.json` 为准；不访问 `pim_prod`，不修改 workflow。代码合并、CI、真实设备、真实 provider、真实浏览器、生产/发布证据分栏记录。

| 仓库 | master | 契约快照 | master CI | 台账边界 |
| --- | --- | --- | --- | --- |
| pim-api | `4123f73fd03aa63503e618e6ad155bbbdf0f7f77` | `5f5bffc67f26d70a15507d093d526c62c27270f4627a5feaba97b79be6eb73e7`（1,309,674 B） | `45832602693` success（#619 合并后 master）；#619 修复 shard `PIPESTATUS` 退出码后门禁不再吞掉测试失败；契约未变化 | 当前 API 唯一权威；#597 已把普通用户隐私/授权收口、#619 CI 假绿修复合入 master |
| pim-android | `b23fbe89007db6f5a47ad7522286858b567a3dba` | `cf04f50ff799ff51021c4842eb18f2039fbf7a844965fbbd935dc6c0fb106ddc`（1,301,488 B），来源 `pim-api@05552e84` | `45671814150` **failure**：`Contract freshness` 红；运行时上游 `pim-api@1dd3032d` 为 `31ebcf4c…`/1,309,035 B；其余 build/shell/connected/codegen success | 契约快照已落后当前 API master；合并后 master 不是全绿 |
| pim-windows | `70b735a5c7067be1a277cd19e18aa45ff50dc1c4` | `893af01abbecd4bab0cd46600e1c6a7a3ee6777e5a9cbef33a3a9a6bc05fe318`（1,300,373 B），来源 `pim-api@b0f92b16` | `45652799869` success：`CI Gate`、Windows/扩展构建、core/app 测试、契约、CodeQL、`release` success | 契约快照已落后当前 API master；发布 job 成功不等于真实安装/生产更新已验证 |

**客户端契约同步阻塞**

| 仓库/PR | head | CI | 失败原因 | 解除条件 |
| --- | --- | --- | --- | --- |
| pim-android #93 契约刷新至 `pim-api@c47542e` | `63ce05dd5c11339c1d6173aed0035c542c35af50` | `45793789400` failure | `:core:verifyContractEndpoints`：`ApiService.kt:431 search` 返回 `SearchResultPagedResultApiResponse`，契约要求 `GlobalSearchResultApiResponse` | 先合入 #101/#102 中的 search 类型适配，再刷新并重跑 #93 |
| pim-windows #60 契约刷新至 `pim-api@c47542e` | `7bf52b7abcde9db096b0f4f93ee277a4c000615d` | `45793795936` failure | `test-client-core` CS9035：`NoteTaskSuggestionServiceTests.cs` 的 `NoteTaskSuggestionDto.Kind` 必填字段未赋值 | 先合入 #62 的测试夹具修复，再刷新并重跑 #60 |

### 已合并 PR（2026-11-27 16:20 CST 复核）

| PR | head | merge | required CI / 合并后 CI | 判定与边界 |
| --- | --- | --- | --- | --- |
| pim-api #594 D04 Web | `d3a55ceba146d992e30722e8ca66de063beb7581` | `1dd3032d5578d9c10777bd42dc7e162b7013e89c`（2026-11-25T18:01:30Z） | `45664309218` success：`CI Gate`、`web-build`、`build-api` 6/6、`build-docker` success；`build-mcp`/`release`/契约通知 skipped | **MERGED**；Windows D04 缺失、Web 保存后继续编辑未闭合、真实浏览器/设备/跨端回读未验证，D04 不因合并销项 |
| pim-api #597 Z01 隐私/授权 | `bcee101f2c5cd680e9ea3c000f52eec64f9ddf05` | `c47542e1…`（squash，2026-11-26T09:24:39Z） | PR `45750942089` success（`web-build` 86 文件/785 测试；6 shard 6827 passed/103 skipped/0 failed）；合并后 master `45791709210` success | Z01 API/Web 角色化脱敏已合并；协议例外、ASR/processing UI-first 例外仍在，真实浏览器/Android/Windows NOT-VERIFIED，不记 PASS |
| pim-api #600 Q08 全局搜索 | `a3b6b56849495db3fc7d68f43c8c44e20753fbae` | `a491961845bc7cea6c4c25e9cc8e9ac900994026`（2026-11-25T17:51:00Z） | `45662774385` success：`CI Gate`、6 shard、`web-build`、`build-mcp`、`build-docker` success | API/Web 自动化与真实 PostgreSQL HTTP 通过；真实浏览器双账号、Q08-11 持久索引/重建/离线缓存、Q08-12 字段级定位 NOT-VERIFIED |
| pim-api #589 I03/I04 API/Web | `743a77ac24ae5525f1a2b14defbbcbf58a3740ca` | `05552e849387f7224ce960a8124009b1013d5b45` | `45640493402` success；合并后 `45653708869` success | API/Web 已支持 Event 建议、默认日历解析、提取/确认锁、已确认重放与重复提取去重；跨端仍待客户端 |
| pim-api #604 S01 版本/发布 | `033f3a5f…` | `fa60b58e…` | `45630816563` success；合并后 `45638015339` success（含 `release`） | pre-release 不是正式发布；真实 dispatch/并发重跑/生产部署 NOT-VERIFIED |
| pim-android #97 D04 手写 | `cdbda8fb5bcf0eca8eb85d82670d06993e53d3e6` | `c7ff54f7e4f615d628fbc6849151d431b0903b89`（2026-11-25T13:36:10Z） | `45609248297` success；合并后 master `45625276305` success | Android 代码已合并；真实设备/OEM、Android↔Web 同一 ink JSON 往返 NOT-VERIFIED |
| pim-android #100 I03/I04 客户端 | `d7fb90526aca6e11b6c59d8b0382f51ea513199d` | `b23fbe89…`（2026-11-25T18:07:03Z） | PR `45664901880` success（instrumented `45664901925` skipped）；合并后 master `45671814150` **failure**（contract freshness） | 代码已合并但 Android master 契约红；真实设备与 Android↔Web 闭环 NOT-VERIFIED |
| pim-windows #59 M06 工作台 | `c4266cc…` | `70b735a5…` | `45601852563` success；合并后 `45652799869` success（含 `release`） | 原生工作台/托盘入口落地；M06 伞项仍 FAIL（通知/深链、本地编辑器、旧壳退役、真实桌面/升级未完成） |

### 开放 PR 当前证据（2026-11-27 复核）

> 本表只把 2026-11-27 复核到的当前 head + 当前 run 当证据；旧 head/run 只保留在下一节“历史证据归档”。CI 成功不等于已合并、真实验收或 PASS；所有下列 PR 的 `reviews` 均为 0，不能把 GitHub 可合并状态写成复审通过。

| PR | 功能项 | 当前 head | 当前 CI run / 结论 | 关键 job / 原始计数 | mergeState / reviews | 对当前状态的影响 |
| --- | --- | --- | --- | --- | --- | --- |
| pim-api #590 | J09 | `0e6262f2` | `45848909302` success | `CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-docker / build` success；6 shard 原始日志合计 `Passed 6943 / Failed 0 / Skipped 29`；`build-mcp`、契约通知、`release` skipped | CLEAN；reviews=0 | J09 仍 FAIL：PR OPEN，真实 provider Token/费用、管理员浏览器、真实部署、崩溃恢复未验 |
| pim-api #596 | C12 / C14 服务端材料 | `3594289e` | `45850989877` success | `CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-docker / build` success；6 shard 原始日志合计 `Passed 6935 / Failed 0 / Skipped 65`；真实 FFmpeg 解码/恢复 2 个用例因 runner 无 FFmpeg skip | CLEAN；reviews=0 | C12 仍 FAIL：只覆盖服务端 Ogg Opus 材料，Android 15 秒分片/Windows 分片未做；C14 仍 APPROVED-EXCEPTION |
| pim-api #602 | P05 | 本 PR 最终 head/run 以 PR #602 正文为准（rebase 到 `origin/master@63cc716a`，含 #617） | 上一已核验 run `45856428856` success（head `65d1d2b5`）；rebase 后新 run 见 PR #602 正文 | 已知 `CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-docker / build` success；6 shard 原始日志合计 `Passed 6879 / Failed 0 / Skipped 103` | 最终 head 的 mergeState 以 PR 正文为准；reviews=0 | 上一 head `0497ed15` 的 Chromium + 隔离 PostgreSQL HTTP 全流程 PASS（单点/排除/批量/合并/补点/删除/命名/重算/409/隔离）；rebase 后当前 head 未重跑真实浏览器；P05 仍 FAIL：PR OPEN，Android/Windows 真机只读消费未验 |
| pim-api #607 | Q04 | `cfd4f573` | `45841606243` success；指定核验 run `45838362637`（head `83738876`）failure | `CI Gate`、6 个 shard、`web-build`、`build-docker / build` success；当前 6 shard 合计 `Passed 6890 / Failed 0 / Skipped 103`；历史失败 run 为 `Passed 6889 / Failed 1 / Skipped 103`，唯一失败 `OneDriveCreateFolderRealHttpTests.CreateFolder_UsesChildrenEndpointForm` | CLEAN；reviews=0 | Q04 仍 FAIL：PR OPEN，Android #101/Windows #63 未合并，真实公网 TLS/生产反代未验 |
| pim-api #609 | Q05 | `bee3d45c` | `45747061871` success | `CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-docker / build` success | DIRTY；reviews=0 | Q05 仍 FAIL：PR OPEN，真实 Android/Windows 客户端、生产部署/ZIP 导出未验 |
| pim-api #610 | R02 | `fd7b7c7a` | `45752009493` success | `CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-docker / build` success；6 shard 原始日志合计 `Passed 6824 / Failed 0 / Skipped 103` | DIRTY；reviews=0 | R02 仍 FAIL：PR OPEN，真实 Microsoft Graph、真实浏览器→API→PostgreSQL 未验；R02-AC12 依赖 R03 |
| pim-api #611 | Q07 Web 临时缓存 | `9787ae26` | `45798579871` success | `CI Gate`、`web-build`、`build-docker / build` success；`changes` 判定 Web-only，`build-api`/`build-mcp`/契约通知/`release` skipped | CLEAN；reviews=0 | Q07 仍 BLOCKED：#611 只清理 Web 查询缓存/缩略图/播放器/普通传输历史并保护草稿，明确未改 Android/Windows Conflict 语义，不裁决 `Conflict` 终态 |
| pim-api #612 | H03 | `f12c4c23` | `45857319607` success | `CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-docker / build` success；6 shard 原始日志合计 `Passed 6924 / Failed 0 / Skipped 103` | CLEAN；reviews=0 | H03 仍 FAIL：PR OPEN，真实多模态 provider 质量/费用、Hangfire 多进程、真实 PostgreSQL 行锁竞争、三端真机未验 |
| pim-api #613 | R05 | `add843e9` | `45881012067` success | `CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-docker / build` success；6 shard 原始日志合计 `Passed 6866 / Failed 0 / Skipped 103`；`build-mcp` 按路径 skipped | CLEAN；reviews=0 | R05 仍 FAIL：PR OPEN，只交付 19 个 native-note 工具的服务器/Web 切片，正文 create/update、文件夹/标签、discard/永久删除、ASR 片段级重试、按板块采用未包含；外部独立 MCP 未验 |
| pim-api #614 | Q03 | `e1c15b99` | `45863519886` success | `CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-docker / build` success；6 shard 原始日志合计 `Passed 6872 / Failed 0 / Skipped 103` | CLEAN；reviews=0 | Q03 仍 FAIL：PR OPEN，API/Web 四域回收站已实现，但 Android/Windows 原生回收站未交付，真实浏览器/跨端流程未验 |
| pim-api #615 | R03 | `9d7af01d` | `45867495126` success | `CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-docker / build` success；6 shard 原始日志合计 `Passed 6906 / Failed 0 / Skipped 103` | CLEAN；reviews=0 | R03 仍 FAIL：PR OPEN，真实 Microsoft Graph/OAuth、外部独立 MCP、真实进程崩溃恢复、真实 PG 连接中断未验 |
| pim-api #616 | Q06 | `e5de6753985f4b79161fd193945d27d4cc5f26d4`（2026-11-27T02:22Z 观测） | `45926319904` success：`CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-docker / build` success；`build-mcp`/契约通知/`release` skipped。历史：`1e1bc034`/`45923273062` success（同类产品 job 全绿）、`33a40dc`/`45919652577` success（6 shard `Passed 6861 / Failed 0 / Skipped 103`）、`0c1a4db`/`45918846595` failure（6 个 test shard 均 `CS0103: NotificationDeliveryStatuses` 编译失败）、`0370232f`/`45914995572` success、`5ce7801a`/`45913522617` failure、`bde84ea7`/`45770689873` success、`e8ad2154`/`45768852328` failure | 当前 run 已结束且全绿，但 Q06 产品验收仍失败；此前成功/失败 run 均作为历史，不能替代当前产品结论 | CLEAN / MERGEABLE；reviews=0 | Q06 仍 FAIL：PR OPEN，CI 绿不改变产品缺口；精确 categoryKey、设备级 dismiss/click/vendor message id/90 天保留、时区/DND、Android FCM/Windows WNS、真实浏览器 Web Push 未实现或未验 |
| pim-api #617 | J05 / J06 / J08 | `95568663` | `45835093386` success | `CI Gate`、`build-api / build`、6 个 test shard、`web-build`、`build-mcp` SDK 1.x/2.x/package、`build-docker / build` success；6 shard 原始日志合计 `Passed 6846 / Failed 0 / Skipped 100` | CLEAN；reviews=0 | J05/J06/J08 仍 FAIL：PR OPEN，真实第三方 provider、管理员浏览器、无 LiteLLM 生产部署、Batch 连接测试、音频理解、诊断 ZIP、Android/Windows 原生闭环未验；MCP .NET 148 与退役 Python 147 的等价性仍缺完整证据（仅部分场景已验，整体未完成验证） |
| pim-api #620 | Z02 / WO-Z02-CONSENT + WO-Z02-SINGLE-ENTRY | `b884f3ec0934c61cc8cf661d63bc4a1e2e395a07`（2026-11-27 16:50 Asia/Shanghai / 08:50Z 读取） | run `45967984281` **in progress**（截至同一读取时点）：`resolve-version`、`changes`、`web-build`、`build-api / build` success；6 个 test shard 与 `build-docker / build` in progress；`build-mcp` skipped | 上一 head `225834fa7fcdf3ce943290c8a3348ee01e5742df`/run `45965628196` **failure**（`build-api / test-shard (shard-5)`、`CI Gate`；2026-11-27T08:39:21Z 完成）；更早 `3235ec3745671302c2f2a6728dfa035d71222d23`/run `45963742316` **failure**（`shard-5`、`CI Gate`）；`6b8f5b5c9f39e19aeb5e00f475e31cf3b49007f9`/run `45923880411` success（6 shard `6835 passed / 0 failed / 103 skipped`，Web 87 files / 790 tests）仅作历史 | 同一时点 `BLOCKED`、mergeable、reviews=0；6 个 shard 与 Docker 未完成，不能写 success 或 CLEAN | Z02 仍 NOT-VERIFIED：PR OPEN，仅 API/Web 持续授权与单链，真实 provider、Hangfire、浏览器、Android/Windows 换端未验；新 API CI 不是产品验收 |
| pim-api #621 | R05 AC-05 / AC-06 | `493a052291aa9915a5f4904879b1c48c0e82ba38` | 无 master 目标 PR checks；手动 `workflow_dispatch` run `45940234593` **failure**：shard-6 有 2 个失败，`CI Gate` 未形成 PR 关联结论 | 堆叠在 #613 分支；当前 AC-05 永久身份墓碑容量策略 `BLOCKED`，AC-06 当前 head PR `CI Gate` `BLOCKED` | 不并入 #613 当前证据；手动 run 不是 PR required check | R05 仍 FAIL；#621 不能作为已收口证据 |
| pim-api #606 | S01/Release 台账内容 | `047563cc` | `45647847443` success | docs-only：`CI Gate` success；`build-api`/`web-build`/`build-mcp`/`build-docker`/契约通知/`release` skipped | DIRTY；reviews=0 | docs-only，不是当前产品证据；其内容已由 master `b928dd92` 落地，PR 仍 OPEN |
| pim-api #599 | 台账当前事实（历史） | `054f0426` | `45561551688` success | docs-only：`CI Gate` success；产品 job skipped | DIRTY；reviews=0 | 历史台账 PR；只证明当时文档可构建，不作产品证据 |
| pim-api #618 | WO-LEDGER-01 台账刷新 | 本 PR 最终 docs-only head/run 以 PR 正文的实时快照为准（本文件不自指本次提交 SHA） | 本 PR 当前 docs-only CI 的 `CI Gate` 与 `summarize` 结果以 PR 正文为准；历史 run 另有明确标注 | docs-only：产品构建与 release 按路径过滤 skipped；当前 head/run 以 PR 正文为准 | CLEAN；reviews=0 | 本 PR；只改日期台账 `docs/product/pim-delivery-ledger-20261125.md`（任务文字 `20251125` 为笔误，不新增该文件）；最终 head/run 与观测时间见 PR body |
| pim-api #562 | 笔记上传/整理规则文档 | `458622f9` | 无当前 head CI run | 未触发当前 CI；docs-only 规则变更 | BLOCKED；reviews=0 | 只作规则背景，不构成任何功能项 PASS |

> #618 当前/历史证据分栏：当前收口前最新已核验 head `1c19d9d3` / run `45921248336` success（docs-only；`release` skipped）；历史 `ac1b8821` / `45916361518` success。最终 docs-only 提交的 head/run 由 PR #618 正文与 GitHub checks 绑定；文件不能自指本次提交 SHA。

跨仓复核（2026-11-27，head 未变化）：pim-android #101 `539f4231`、#102 `0324ddfc`、#93 `63ce05dd`、#99 `c00c0da7`、#95 `8d95efae`；pim-windows #61 `ee730075`、#62 `e7be0936`、#63 `4636dca6`、#60 `7bf52b7a`。这些 PR 仍 OPEN，不能把其旧 CI 绿或契约快照当作当前 API 契约兼容证据。

### 开放 PR 历史快照（2026-11-26 20:38 CST，仅供追溯；当前证据见上表）

> 截至快照，下列开放 PR 在 GitHub 均无正式 review（`reviews=0`）；表中“复审/状态”只记录已核实的独立复审或实现线索，未复审不等于通过。

| 仓库/PR | 功能项 | head | CI | 复审/状态 | 未验证或阻塞边界 |
| --- | --- | --- | --- | --- | --- |
| pim-api #590 | J09 | `3f498b66456a0ecebf7fbc949f532abd23dbfb8a` | 2026-11-26 21:25 CST 复核：最终 head run `45822090687` success（`CI Gate`、6 个 API shard、`build-api`、`web-build`、`build-docker` success；`build-mcp`/契约通知/`release` skipped）；该 head 仅追加两份台账文档；前一纯代码 head `790a1a7b1dde89c26823be0387f2ef867c5fb00c` run `45819200983` success，6 个 shard 原始日志 `Failed: 0, Passed: 6941, Skipped: 29`，仅作代码 head 历史；更早 head `f669f9bc170b7be7371a122702717df4f421d3ea` run `45816213564` **job 显示 success 但 shard-5 原始日志 `Failed: 1, Passed: 1084, Skipped: 0`（`tee` 掩盖），为无效证据，不得写成 CI success**；`de943dec`/`45803911128` 仅历史 | 实现线索：Batch 旁路、providerAttempted、未绑定模型、恢复、R5/R6 真库回退、终态 audit 写入失败后台收敛 | 未合并；真实第三方 provider Token/费用、管理员浏览器、真实部署、完整崩溃恢复 NOT-VERIFIED |
| pim-api #596 | C12/C14 服务端材料 | `910baf5ff74a7c0499c8e514473307377bbaba24` | `45658247148` success；shard-5 1004 passed/77 skipped/0 failed | Ogg Opus 上传/下载/续写与 WAV 兜底 | 未合并；runner 无 ffmpeg 导致真实 Opus 解码/恢复用例 skipped，Batch 服务级用例因无 `PIM_ASR516_PG` skipped；Android/Windows 采集 NOT-VERIFIED |
| pim-api #602 | P05 | 最终 head/run 见 PR #602 正文（rebase 到 `origin/master@63cc716a`，含 #617） | 历史已核验 run `45856428856` success（head `65d1d2b5`）；rebase 后新 run 见 PR 正文，未完成前不记 success | 纠正/排除/补点/合并/修订/CAS/游标；迁移已在新基线上重新生成；mergeState 以 PR 正文为准 | 未合并；上一 head `0497ed15` 真实浏览器 E2E 为历史证据，当前 head 未重跑；Android/Windows 只读消费 NOT-VERIFIED |
| pim-api #607 | Q04 | `cfd4f5737007bc0f5334dfe3a02ba157dbfe253e` | 2026-11-26 23:10 CST 复核：当前 head 基于 master `4123f73f`，run `45841606243` success（attempt 1；`CI Gate` success）；六个 shard artifact 原始日志逐片为 `38/46/43/311/1010/5442` passed、`0/0/0/5/74/24` skipped、Failed 均为 0，合计 `Passed: 6890, Failed: 0, Skipped: 103, Total: 6993`。指定核验 run `45838362637`（head `83738876`，base `4123f73f`）completed failure（`CI Gate` failure）；六片逐片 `38/0/0`、`46/0/0`、`43/0/0`、`311/0/5`、`1009/1/74`、`5442/0/24`，合计 `Passed: 6889, Failed: 1, Skipped: 103, Total: 6993`；shard-5 唯一失败为 `OneDriveCreateFolderRealHttpTests.CreateFolder_UsesChildrenEndpointForm`（`InvalidOperationException: Sequence contains no matching element`，`OneDriveCreateFolderRealHttpTests.cs:35`），由后续 `cfd4f573` 在 `FakeGraphServer` 改为先记录再响应修复。前序 `e019b39a`/`45835250661` cancelled（六片均 cancelled、`CI Gate` failure；artifact 仅到 Starting test execution，无可引用测试计数；旧台账把它写成 failure 并绑定 `LocalFileProviderTests...` 不成立）；`0c8f7a1a`/`45831709378` success（Failed 0、Passed 6890、Skipped 103）；旧快照 head `459fdce7`/run `45820480051` success、`0c3a1a4c` 取消、`a7c5feab`/`d2109488` failure 仅历史，不再作为当前事实 | 隔离 nginx 80→443/TLS/转发头通过；MCP 远程 HTTP 拒绝；指定 run 复核时 mergeStateStatus=`BLOCKED`；当前 head run success 后 mergeStateStatus=`CLEAN`、mergeable=`MERGEABLE`、reviews=[]；无正式 review，不把 GitHub 可合并状态当作复审通过或 Q04 验收通过 | 未合并；Q04-3 客户端回环例外、Q04-5 仅隔离拓扑、Q04-9 公网证书/生产入口 NOT-VERIFIED；真实 1Panel/OpenResty/证书链与生产容器 smoke 未验 |
| pim-api #609 | Q05 | `bee3d45c0eeb4775794fca44bab126067756c39c` | `45747061871` success | 诊断上报/概览/ZIP 导出、脱敏、限额 | 未合并；真实 Android/Windows 客户端、生产部署 NOT-VERIFIED |
| pim-api #610 | R02 | `fd7b7c7a8ef7efe61f68fd9b886d7804953bf1f8` | `45752009493` success；6 shard 6824 passed/103 skipped/0 failed | REST/MCP 显式偏移、IANA、未知时区、DST fold | 未合并；真实 Microsoft Graph、真实浏览器→API→PostgreSQL NOT-VERIFIED；R02-AC12 依赖 R03 |
| pim-api #612 | H03-AC10 | `0f367b497efe4bc067e27361ee60c66b221a6beb` | `45750782446` success | 长音频分批、预算/并发上限、失败批次重试、汇总不重放音频 | 未合并；真实多模态 provider、Hangfire 多进程、Web/Android/Windows 真机 NOT-VERIFIED |
| pim-api #613 | R05 | `a2387bba3a8e2933cc4fd4dae9051b6b2494d5ba` | 实时快照 2026-11-26 20:38 CST：run `45818069269` success（`CI Gate`、6 shard、`build-api/build`、`web-build`、`build-docker` success；`build-mcp`/`release`/契约通知 skipped）；前一 head `c52f3225b442a0cfb5414901e8a2981cefb19a8c` run `45814550769` success；更早 head `e7af8e26`/`45810948540` failure 仅历史 | 新增 19 个 native-note MCP 工具、requestId 幂等/CAS/整包；mergeStateStatus=`CLEAN` | 未合并；当前 head CI 已绿，但外部独立 MCP 与真实部署 NOT-VERIFIED |
| pim-api #614 | Q03 | `8a8f67fff4f65afa243eb5eb1763584360434611` | `45811770777` success：`CI Gate`、6 shard、`build`、`web-build`、`build-docker` success；`build-mcp`/`release`/契约通知 skipped | 统一回收站 API/Web、笔记/文件/任务/日历四域、CAS/逐项回执 | 未合并；真实浏览器、Android/Windows 原生回收站 NOT-VERIFIED；Android/Windows 明确不在本 PR 范围 |
| pim-api #615 | R03 | `a3e585a1bf630c0450780f4ae7d9d80a0927ed43` | `45799051896` success | Outlook 写回账本、ETag、幂等、撤销、MCP 409/502 回执、独立复审删除收敛 | 未合并；真实 Microsoft Graph NOT-VERIFIED；`LOCAL_STATE_PENDING` 等恢复分支未做真实故障注入 |
| pim-api #617 | J05/J06/J08 | `d9de7b662fd31663c19e55bbe925b66f5d648045` | `45807850247` success；6 shard 原始日志 6843 passed/100 skipped/0 failed | LiteLLM 退场、用途默认模型、ASR 跟随全局、按 revision 测试连接、传输熔断 | 未合并；真实第三方 provider、管理员浏览器、无 LiteLLM 生产部署、Batch/音频理解 NOT-VERIFIED；.NET MCP 148 与退役 Python 147 仍差 1 工具，等价性未验证 |
| pim-android #101 | Q04 | `539f4231d986f780e6a6504a8d3fd364984234d2` | `45677902910` success | 远程 HTTP 保存/测试前阻断；回环/`10.0.2.2` 例外；私有 CA 不降校验 | 未合并；契约快照仍为 `pim-api@1dd3032`，相对当前 `4123f73f` 已陈旧（契约 hash 未变）；真实设备/私有 CA/公网 TLS NOT-VERIFIED |
| pim-android #102 | A03 | `0324ddfc0e3ccddcecd709502af45ac69791b8a8` | `45679471385` success | 笔记库文案清理、上传记录收进“更多”、保存状态详情 | 未合并；契约快照陈旧；真实 OPPO/平板、断网重连、多窗口 NOT-VERIFIED |
| pim-windows #61 | S01 | `ee730075c758dea89ed900d47c1f8dad84d618f5` | `45679187985` success | 双轨版本、dev pre-release、手动提升、tag/资产/来源守卫 | 未合并；契约快照 `pim-api@1dd3032`；真实 Windows 安装/覆盖升级、真实 release dispatch、生产更新源 NOT-VERIFIED |
| pim-windows #62 | I03/I04 | `e7be0936d5954c6f81fb4d513a962557146f409e` | `45746423130` success | Task/Event 建议、IANA/DST、Event 回执、日历策略、Kind 测试夹具 | 未合并；契约快照 `pim-api@1dd3032`；真实 Windows 桌面交互与真实 provider NOT-VERIFIED；合入后才能解除 #60 的 CS9035 |
| pim-windows #63 | Q04 | `4636dca66d5337144d48c655428c05c3a24449c5` | `45677098247` success | 远程 HTTPS 门禁、回环例外、重定向拒绝、旧配置回退 | 未合并；契约快照陈旧（当前 master `4123f73f`）；真实 Windows、私有 CA、实际 TLS 反代 NOT-VERIFIED |

### 历史证据归档（旧 head / 旧 run，不作为当前证据）

本表保留此前轮次引用过的 head/run，只用于追溯；当前证据只看“开放 PR 当前证据”表的 head + run。特别地，job 面板 success 但原始 shard 日志有失败、或编译失败/取消的 run，一律不得写成当前 PASS。

| PR | 历史 head | 历史 run | 历史结论 | 处置 |
| --- | --- | --- | --- | --- |
| #590 | `3f498b66` | `45822090687` success | 仅追加台账文档的 head；前一纯代码 head `790a1a7b`/`45819200983` success，6 shard `Passed 6941 / Failed 0 / Skipped 29` | 保留为 J09 历史；当前 head 改看 `0e6262f2`/`45848909302` |
| #590 | `f669f9bc` | `45816213564` | job 显示 success，但 shard-5 原始日志 `Failed: 1 / Passed 1084 / Skipped 0`（`tee` 掩盖） | 无效证据，不得写成 CI success 或 PASS |
| #596 | `910baf5f` | `45658247148` success | 早期 Ogg Opus 服务端材料切片；shard-5 `1004 passed / 77 skipped` | 保留为历史；当前 head 改看 `3594289e`/`45850989877` |
| #602 | `d5aec895` | `45678979479` success | 早期 P05 实现；shard-6 5461 passed | 保留为历史；当前 head/run 见 PR #602 正文 |
| #602 | `0497ed15` | `45991666950` success | rebase 前最终 head；6 shard `Passed 6879 / Failed 0 / Skipped 103`；真实浏览器 E2E 11/11 检查 PASS | 保留为历史；rebase 后当前 head 改看 PR #602 正文，旧 E2E 不自动适用于新 head |
| #607 | `83738876` | `45838362637` failure | 指定核验 run：`CI Gate` failure；6 shard `Passed 6889 / Failed 1 / Skipped 103`，唯一失败 `OneDriveCreateFolderRealHttpTests.CreateFolder_UsesChildrenEndpointForm` | 保留为失败事实，由 `cfd4f573` 修复；当前改看 `45841606243` |
| #607 | `e019b39a` | `45835250661` cancelled | 6 片均 cancelled、`CI Gate` failure；artifact 只到 Starting test execution | 旧台账“failure + LocalFileProviderTests 归因”无效，已纠正为 cancelled |
| #607 | `0c8f7a1a` / `459fdce7` / `0c3a1a4c` / `a7c5feab` / `d2109488` | `45831709378` / `45820480051` / — / — / — | 旧 success/cancelled/failure 尝试 | 只作历史，不再作为当前 head 证据 |
| #610 | `7d63d048` | — | 旧 head 的 `McpBugBoundaryTests.EventWrites_TreatExplicitNullTimeZoneAsUnknown` NRE 失败，已由 `fd7b7c7a` 修复 | 当前改看 `fd7b7c7a`/`45752009493` |
| #612 | `0f367b49` / `5cc2485d` | `45750782446` success / — | 长音频分批早期 head；`5cc2485d` 为复审修复前基线 | 当前改看 `f12c4c23`/`45857319607` |
| #613 | `a2387bba` / `c52f3225` / `e7af8e26` | `45818069269` success / `45814550769` success / `45810948540` failure | R05 早期切片；`e7af8e26` failure 仅历史 | 当前改看 `add843e9`/`45881012067` |
| #614 | `8a8f67ff` | `45811770777` success | Q03 早期统一回收站实现 | 当前改看 `e1c15b99`/`45863519886` |
| #614 | `—` | `45857866945` failure / `45859046085` success | 中间 run 因新增 PostgreSQL 回归缺少 `Pim.Core.Exceptions` using 出现 `error CS0246`；补 using 后成功 | 编译失败 run 只作历史，不得当 PASS |
| #615 | `a3e585a1` / `99d727d0` | `45799051896` success / `45863563695` success | R03 早期实现；`99d727d0` 仅作增量基线 | 当前改看 `9d7af01d`/`45867495126` |
| #616 | `e8ad2154` / `bde84ea7` / `5ce7801a` / `0c1a4db` / `0370232f` / `33a40dc` | `45768852328` failure / `45770689873` success / `45913522617` failure / `45918846595` failure / `45914995572` success / `45919652577` success | `e8ad2154` 为 web-build 编译失败与 `CI Gate` failure；`bde84ea7` 为历史成功 run；`5ce7801a` 的 shard-6 为 `Passed 5463 / Failed 2 / Skipped 24`，失败用例 `NotificationDeliveryRealDbTests.RetryableFailure_BacksOff_ThenDelivers`、`ExhaustedRetries_DeadLetter_ManualRetryRecovers`，`CI Gate` failure；`0c1a4db` 的 6 个 test shard 均因 `CS0103: NotificationDeliveryStatuses` 编译失败；`0370232f` 为前一成功 head，6 shard `Passed 6859 / Failed 0 / Skipped 103`；`33a40dc` 为上一成功 head，6 shard `Passed 6861 / Failed 0 / Skipped 103` | 均只作历史；当前改看 `1e1bc034`/`45923273062` success（Q06 仍 FAIL） |
| #617 | `d9de7b66` / `40b4a5df` / `a266f669` | `45807850247` success / `45824581848` / `45826325115` | `40b4a5df` 与 `a266f669` 面板 success 但原始 shard 各隐藏 1 个失败（`LatestByRequestId...`、`LocalFileProviderTests` 顺序竞态），已由 `b98e9773` 修复 | 旧 run 不作为当前证据；当前改看 `95568663`/`45835093386` |
| #618 | `4082a8d8` / `7d0738df` | `45848394117` success / `45869452274` success | 本台账 PR 的早期 docs-only head；两次均只改文档 | 仅历史；此前基线为 `ac1b8821`/`45916361518`，后续修正与本次文档修复的最终 head/run 见 PR body |

### 功能项依赖与当前状态

| 项目 | 依赖顺序 | 当前事实 | 状态 |
| --- | --- | --- | --- |
| Q08 | #600 已合并；承接 A04 笔记全文搜索；真实浏览器双账号最后验 | API/Web 搜索、分页、领域重试、owner 隔离、真实 PostgreSQL HTTP 已合并；Q08-10 真实浏览器、Q08-11 持久索引/重建/离线缓存、Q08-12 字段级定位未验 | FAIL；不记 PASS |
| Z01 | #597 已合并；依赖 Android/Windows 展示与真实浏览器；协议例外需逐项保留 | API/Web 普通用户角色化脱敏、数据中心隐藏 `audit-version`、管理员有效身份校验已合并；材料/同步协议 ID 与 ASR/processing 诊断仍有例外；真实浏览器/客户端 NOT-VERIFIED | FAIL |
| D04 | Android #97 + Web #594 已合并；Windows D04 未闭合；真实设备/浏览器最后验 | Web #594 **MERGED**；Android 代码已合并；Windows D04 缺失；Web 保存后继续编辑未闭合；Android 真机/OEM、Android↔Web 往返、真实浏览器笔/触控与跨端回读 NOT-VERIFIED | FAIL |
| I03/I04 | #589 + Android #100 已合并；Windows #62 待合并；Android #93/Windows #60 契约刷新 | API/Web + Android 代码已落地；Android master 契约 freshness 红；Windows #62 绿但契约陈旧；真实浏览器/Android/Windows 三端闭环 NOT-VERIFIED | FAIL |
| J09 | #585 已合并；#590 待合并；依赖真实 provider 用量与管理员浏览器 | #590 当前 head `0e6262f2`，run `45848909302` success；6 shard 原始日志 `Passed 6943 / Failed 0 / Skipped 29`；费用上限已产品性降级为 Token-only；PR OPEN，真实 provider Token/费用、管理员浏览器、真实部署、崩溃恢复 NOT-VERIFIED；历史 `f669f9bc`/`45816213564` job success 但 shard-5 `Failed: 1`，为无效证据 | FAIL |
| R02 | #598 已合并；#610 待合并；R02-AC12 依赖 R03 #615 | #610 当前 head `fd7b7c7a`，run `45752009493` success；6 shard 原始日志 `Passed 6824 / Failed 0 / Skipped 103`；REST/MCP 显式偏移、IANA-only、unknown、查询窗口 UTC、DST fold 已实现；PR OPEN，真实 Microsoft Graph、真实浏览器→API→PostgreSQL NOT-VERIFIED；R02-AC12 依赖 R03 | FAIL |
| R03 | #615 待合并；依赖真实 Microsoft Graph 与故障注入 | #615 当前 head `9d7af01d`，run `45867495126` success；6 shard 原始日志 `Passed 6906 / Failed 0 / Skipped 103`；Outlook 写回账本/ETag/幂等/撤销/MCP 409/502 回执已实现；PR OPEN，真实 Microsoft Graph/OAuth、外部独立 MCP、真实崩溃与连接中断未验 | FAIL |
| R05 | #613 当前 head CI 已绿、待合并；#621 堆叠在其上但无 master 目标 PR CI；依赖外部独立 MCP 客户端和 AC-05 容量裁决 | #613 当前 head `add843e9`，run `45881012067` success；6 shard 原始日志 `Passed 6866 / Failed 0 / Skipped 103`；19 个 native-note 工具、fail-closed 读权限、operationId/CAS/整包已实现；PR OPEN，正文 create/update、文件夹/标签、discard/永久删除、ASR 片段重试、按板块采用未包含；#621 手动 run `45940234593` shard-6 有 2 个失败，AC-05 容量策略 BLOCKED；外部独立 MCP NOT-VERIFIED | FAIL |
| Q03 | #614 CI 绿、待合并；Android/Windows 原生回收站未实现 | #614 当前 head `e1c15b99`，run `45863519886` success；6 shard 原始日志 `Passed 6872 / Failed 0 / Skipped 103`；API/Web 四域回收站、operationId 幂等、租约 fencing、409/CAS 回读已实现；PR OPEN，Android/Windows 原生回收站、真实浏览器/跨端流程 NOT-VERIFIED | FAIL |
| Q04 | #607 + Android #101 + Windows #63 三仓同批；真实公网 TLS 最后验 | API #607 当前 head `cfd4f573`（基于 master `4123f73f`）run `45841606243` success；六片原始日志 Passed 6890 / Failed 0 / Skipped 103 / Total 6993；指定核验 run `45838362637`（head `83738876`，base `4123f73f`）completed failure（`CI Gate` failure；六片 Passed 6889 / Failed 1 / Skipped 103，shard-5 唯一失败 `OneDriveCreateFolderRealHttpTests.CreateFolder_UsesChildrenEndpointForm`）；前序 `e019b39a`/`45835250661` cancelled（六片均 cancelled、`CI Gate` failure），`0c8f7a1a`/`45831709378` success；Q04-10 契约/生成类型 PASS，Q04-5 仅隔离拓扑 PASS，Q04-3 客户端例外整体未闭环，Q04-9 NOT-VERIFIED；mergeStateStatus=`CLEAN`、mergeable=`MERGEABLE`、reviews=[]，无正式 review；Android #101/Windows #63 仍 OPEN，客户端契约快照陈旧；真实证书/反代/生产入口 NOT-VERIFIED | FAIL |
| Q05 | #609 待合并；依赖 Android/Windows 诊断上报与生产部署 | #609 当前 head `bee3d45c`，run `45747061871` success；API/Web 诊断事件/概览/ZIP 导出/脱敏/限额已实现；PR OPEN，真实 Android/Windows 客户端、生产部署与真实浏览器未验 | FAIL |
| P05 | #602 待合并；依赖 Android/Windows 真机只读消费 | #602 最终 head/run 见 PR 正文；上一 head `0497ed15` 用隔离 PostgreSQL + Test API + Vite + Chromium 159.0.8154.6 跑过真实浏览器全流程 PASS（11/11 检查，0 console/page error）：单点纠正、单点/批量排除与恢复、相邻分段合并、缺样补点、永久删除二次确认、常去地点命名、地图/分段/里程/停留/统计重算、旧 revision 409（含覆盖确认）；真实 HTTP+PostgreSQL 与旧 revision 直连 409 亦 PASS；rebase 后当前 head 未重跑真实浏览器；API/Web 已实现；PR OPEN，Android/Windows 真机只读消费未验 | FAIL |
| H03 | #583 已合并最小切片；#612 待合并；依赖真实多模态 provider/Hangfire 多进程 | #612 当前 head `f12c4c23`，run `45857319607` success；6 shard 原始日志 `Passed 6924 / Failed 0 / Skipped 103`；长音频分批、预算/并发上限、失败批次恢复、汇总不重放音频已实现；PR OPEN，真实 provider 质量/费用、Hangfire 多进程、真实 PostgreSQL 行锁竞争、三端真机 NOT-VERIFIED | FAIL |
| J05/J06/J08 | #617 待合并；J05 依赖 LiteLLM 退场；J06 依赖用途默认；J08 依赖按 revision 测试连接 | #617 当前 head `95568663`，run `45835093386` success；6 shard 原始日志 `Passed 6846 / Failed 0 / Skipped 100`；`build-mcp` SDK 1.x/2.x/package success；LiteLLM 退场、用途默认、ASR 跟随全局、连接测试/熔断已实现；PR OPEN，真实第三方 provider、管理员浏览器、无 LiteLLM 生产、Batch/音频理解 NOT-VERIFIED；MCP .NET 148 vs 退役 Python 147 的等价性证据仍不完整（部分场景已验，整体未完成验证） | FAIL |
| C12 | Android/Windows 采集侧 15 秒分片 + Windows 分片；服务端 #596 仅 Opus 材料支持 | #596 当前 head `3594289e`，run `45850989877` success；6 shard 原始日志 `Passed 6935 / Failed 0 / Skipped 65`；只实现服务端 Ogg Opus 材料/WAV 兜底；Android 15 秒分片、Windows 分片仍未实现；真实 FFmpeg 解码/恢复 2 用例因 runner 无 FFmpeg skip | FAIL |
| C14 | 原决议并入 C12，客户端直接采集 Opus/Ogg | 保留交付包 APPROVED-EXCEPTION；#596 的服务端 Ogg Opus 材料支持不改变客户端采集决议 | APPROVED-EXCEPTION |
| S01 | API #601/#603/#604 已合并；Windows #61 待合并；真实 dispatch/生产最后验 | API 双轨版本/提升守卫已落地；Windows #61 当前 head `ee730075` 仍 OPEN、契约陈旧；真实 release dispatch、并发重跑、`/releases/latest` 收敛与生产部署 NOT-VERIFIED；pre-release 不是正式发布 | NOT-VERIFIED |
| Q01 | 需求确认缺口 | 平台范围与验收口径未确认 | BLOCKED |
| Q07 | 产品语义冲突 | `Uploaded`/`Conflict` 清理与本机原件保留冲突；#611 当前 head `9787ae26`/run `45798579871` success 仅清理 Web 临时缓存并保护草稿，明确未改 Android/Windows Conflict 语义，不裁决 Conflict 清理 | BLOCKED |
| M06 | Windows 原生工作台已收口；通知/深链/本地编辑器/旧壳退役未完成 | #59 已合并但 M06-UMBRELLA 自评 FAIL；真实桌面/安装升级未验 | FAIL |

### 2026-11-27 16:20 CST 六组只读审计逐项回填

本节是当前状态的权威回填。六组审计分别覆盖 A–C、D–F、G–H、I–J、K–M、N–R/Z 与 S01，均只读 GitHub、PR 与源码；没有一组建议 `PASS`。下方全量逐项表的“历史/既有验收文本”列和 2026-11-05 原始状态列保持不可变，状态列按本节刷新。CI 绿、已合并、`CLEAN`、Android 模拟器、Windows WPF、Web jsdom 或组件测试都不能替代真实用户流程验收。

| 分组 | 项数 | PASS | FAIL | NOT-VERIFIED | BLOCKED | APPROVED-EXCEPTION |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| A–C | 48 | 0 | 32 | 13 | 0 | 3 |
| D–F | 22 | 0 | 12 | 9 | 0 | 1 |
| G–H | 24 | 0 | 18 | 6 | 0 | 0 |
| I–J | 13 | 0 | 11 | 2 | 0 | 0 |
| K–M | 24 | 0 | 12 | 12 | 0 | 0 |
| N–R/Z | 29 | 0 | 18 | 7 | 2 | 2 |
| **核心合计** | **160** | **0** | **103** | **49** | **2** | **6** |
| S01 补充项 | 1 | 0 | 0 | 1 | 0 | 0 |

#### A–C 笔记、编辑器、录音

| 编号 | 状态 | 当前证据 | 下一工单 / 边界 |
| --- | --- | --- | --- |
| A01 | FAIL | Android #96 已合并，但只覆盖权限门禁、新建进编辑页、录音归属选择；完整离线新篇、重接连同身份发布、双端冲突、进程死亡和 OPPO 真机未交付；A01 文案与“新建后手动开录”不一致 | WO-A01-FULL |
| A02 | NOT-VERIFIED | 旧基线描述已过时：Android、Windows、Web 主干均有逐篇录音摘要和上传/转写/整理状态实现，Web/API 列表契约也提供创建/最后编辑时间与逐篇处理摘要；Android #118、Windows #70、API/Web #625 的 A02 CI 证据通过，当前 API/Web #729 CI 也通过。三端完整错误、重试、权限/冲突与恢复用户流程尚未作为同一真实用户流程闭环验收 | WO-A02-LIBRARY |
| A03 | FAIL | Android #102 OPEN；A03-07 正文同步写入受当前契约阻塞，OPPO/平板/断网/多窗口未验 | WO-A03-BODY-SYNC |
| A04 | FAIL | API #600 已合并 API/Web 全文搜索；Android/Windows 未消费，字段级定位和真实浏览器双账号未验 | WO-A04-CLIENTS |
| A05 | FAIL | 契约无笔记 folder/tag/folderId，三端无文件夹/分类/标签模型与入口；Windows 应用知识与分类不能替代 | WO-A05-A06-ORG |
| A06 | FAIL | 契约无 pinned/favorite/pinnedAt，三端无置顶/收藏入口 | WO-A05-A06-ORG |
| A07 | FAIL | #614 仅 API/Web 四域回收站且 OPEN；Android/Windows 原生回收站、恢复/永久清理未交付 | WO-A07-Q03 |
| A08 | FAIL | Android 平板仍单页编辑；三端均缺“可收起列表 + 共享材料侧栏 + 可调栏宽/偏好”完整实现 | WO-A08-A09-WORKSPACE |
| A09 | FAIL | 三端无笔记多选、批量删除/移动；依赖 A05/A07 | WO-A08-A09-WORKSPACE |
| A10 | NOT-VERIFIED | 空态/加载/错误界面基本存在；Android 读取失败无重试，Windows 空库/错误态较简陋，真实三端状态矩阵未验 | WO-A10-ACCEPT |
| B01 | NOT-VERIFIED | Android 分段 Tiptap、Web 分段文本框、Windows 单 Markdown 文本框；Markdown 往返和混排测试存在，真实浏览器/设备连续文档未验 | WO-B01-04-ACCEPT |
| B02 | NOT-VERIFIED | Android 全屏编辑、Windows 三栏、Web 右侧编辑区存在；真实平板/窄窗/分屏正文占比未验 | WO-B01-04-ACCEPT |
| B03 | NOT-VERIFIED | Android 顶栏无“PIM 笔记”，Web/Windows 标题语义存在；真实 UI 验收未做 | WO-B01-04-ACCEPT |
| B04 | NOT-VERIFIED | Android 右上悬浮“结束”+确认；Web 仅“保存笔记”；Windows 工具栏“开始录音/停止并保存”；平台适用范围需验收明确 | WO-B01-04-ACCEPT |
| B05 | FAIL | Android 光标处插入；Web 拍照/相册只追加末尾；Windows 无拍照、只能选文件 | WO-B05-B06-MEDIA |
| B06 | FAIL | Android 一次只能选 1 张；Web 多选但只追加末尾；Windows 进材料列表而非正文光标 | WO-B05-B06-MEDIA |
| B07 | FAIL | Android 无大图/删除/裁剪/缩放；Web 只能删未保存新图；Windows 双击系统看图；复制/剪切/粘贴缺失 | WO-B07-IMAGE |
| B08 | FAIL | Android 有格式工具条；Web/Windows 无同等格式工具栏，只能手打 Markdown | WO-B08-B09-B16-EDITOR |
| B09 | FAIL | Android 有叶块+整篇两层但不统一覆盖材料；Web/Windows 仅文本框 Ctrl+Z | WO-B08-B09-B16-EDITOR |
| B10 | NOT-VERIFIED | Android 原子写、Windows 700ms 自动保存、Web 内存草稿+离开提示；真实崩溃/刷新恢复未验 | WO-B10-12-ACCEPT |
| B11 | NOT-VERIFIED | Android 有 IME 组字/回写保护；OPPO 真机输入法、Web/Windows 中文输入未验 | WO-B10-12-ACCEPT |
| B12 | NOT-VERIFIED | Android/Windows 本机离线，Web 按决议页面缓存+联网保存；真实断网/恢复未验 | WO-B10-12-ACCEPT |
| B13 | FAIL | Web `note-material-editor.tsx` 的 `editable = !busy` 在保存/上传期间锁整页编辑，与要求不符 | WO-B13-WEB-UPLOAD |
| B14 | NOT-VERIFIED | Android 已有 IME 避让实现与仪器测试；Web [#722](https://github.com/2746267826/pim-api/pull/722) 已合并，required `CI Gate`、`web-build`、`build-docker` 成功；Windows [#118](https://github.com/2746267826/pim-windows/pull/118) 已合并，head `388cfee8` 的 16 项检查通过。自动化与模拟场景不替代设备验收；OPPO 输入法、Windows 10/11 停靠式触控键盘、真实移动浏览器键盘仍无实机验收记录 | WO-B14-ACCEPT |
| B15 | APPROVED-EXCEPTION | 交付包原决议不做 100 分钟长笔记性能验收，仅登记性能风险 | 不排期 |
| B16 | FAIL | Android 分段 Tiptap/ProseMirror；Web/Windows 仍是普通文本框，未接成熟编辑器核心 | WO-B08-B09-B16-EDITOR |
| C01 | NOT-VERIFIED | Android/Windows 手动开始/停止存在，Web 只查看；真实设备开始/结束未验 | WO-C-ACCEPT |
| C02 | NOT-VERIFIED | Windows 原生窗口和托盘已接入暂停/继续。Pause 停止采集并封口当前内部段、冻结按 PCM 样本计算的累计时长；TryContinue 按原 recordingId 续录。Windows #68 的 exact-head test-client-app 211 项通过，required CI Gate 通过；真实 Windows 界面、麦克风和完整恢复流程尚未实测 | WO-C-WIN-REC |
| C03 | NOT-VERIFIED | Android 前台服务+唤醒锁；Windows 进程内单例/最小化继续；OPPO/ColorOS、划除任务、睡眠恢复未验 | WO-C-ACCEPT |
| C04 | NOT-VERIFIED | Android #89 已合并，但 Android 16 QPR1+ 实况胶囊、锁屏隐私、拒绝权限未真机验 | WO-C-ACCEPT |
| C05 | FAIL | Android 通知有暂停/继续/结束；Windows 托盘只有开始/停止，无暂停/继续/直接结束 | WO-C-WIN-REC |
| C06 | FAIL | Android 真实 PCM 波形；Windows 仅累计峰值文字、无波形绘制 | WO-C-WIN-REC |
| C07 | FAIL | Android 左下悬浮条/宽屏右上/5 秒收起；Windows 仍在顶部工具栏，无悬浮控件 | WO-C-WIN-REC |
| C08 | FAIL | Android 有“录音 N”分组；Windows 多次录音仍平铺 WAV，无会话身份/录音 N/统一状态 | WO-C-WIN-REC |
| C09 | FAIL | Android 3 小时内部段；Windows 单 WAV 无上限；服务端未按 `(recordingId, segment)` 累计校验 | WO-C-WIN-REC |
| C10 | FAIL | Android 到 3 小时自动续段；Windows 无自动续段；服务端无同段累计校验 | WO-C-WIN-REC |
| C11 | FAIL | Android 按样本计时；Windows 无暂停，Stopwatch 墙上时间无法实现暂停冻结 | WO-C-WIN-REC |
| C12 | FAIL | #596 仅服务端 Ogg Opus；Android `RecordingModels.kt` 仍 60 秒 WAV 分片，Windows 单 WAV，无客户端 Opus 采集；真实 FFmpeg 用例 skip | WO-C-FORMAT |
| C13 | FAIL | Android `START_NOT_STICKY`，无等待麦克风恢复/通话状态/自动重开状态机；Windows 无中断恢复 | WO-C-WIN-REC |
| C14 | APPROVED-EXCEPTION | 保留交付包决议：由 C12 直接采集 Opus/Ogg 取代“结束后合成”，随 C12 验收，不单独立项 | 随 C12 |
| C15 | NOT-VERIFIED | Android 结束后可补录；Windows 可再次录音；云端恢复例外、真实设备流程未验 | WO-C-ACCEPT |
| C16 | FAIL | Web #729、Android #183 和 Windows #119 已加入笔记内录音播放器、样本时间轴和分片播放。Android #183 仍将后台/锁屏续播与系统媒体控制列为后续，未满足 C16 的确认要求 | WO-C-PLAYBACK |
| C17 | NOT-VERIFIED | Android #183、Web #729 与 Windows #119 已接入转写片段样本定位和空转写试听；对应 Android、Web、Windows CI 均通过。真实浏览器与设备播放流程未验 | WO-C-PLAYBACK |
| C18 | FAIL | Android #96 已补麦克风/通知/渠道/设置入口；Windows 仍无麦克风隐私预检和“打开隐私设置”入口 | WO-C-WIN-REC |
| C19 | FAIL | Android 开始 64 MiB 门禁，但录音中每 1 秒检查 16 MiB，与“只开始前检查一次”不符；Windows 开始前无空间检查 | WO-C19-STORAGE |
| C20 | FAIL | 契约无 marker/bookmark 字段，无标记 API/通知/托盘入口/时间轴列表 | WO-C-PLAYBACK |
| C21 | APPROVED-EXCEPTION | 保留交付包决议：实时转写暂缓，仅保留本地小模型定义勘误 | 不排期 |
| C22 | FAIL | Android 打开笔记可扫描/修复 WAV 并标中断；Windows 无重启扫描/恢复，列表无中断标识 | WO-C-WIN-REC |

#### D–F 手写、材料、上传

| 编号 | 状态 | 当前证据 | 下一工单 / 边界 |
| --- | --- | --- | --- |
| D01 | NOT-VERIFIED | Android 正文内手写块已有；Web 仍追加末尾；Windows 进材料列表；三端端到端未验 | WO-D01-WEB-WIN-INLINE |
| D02 | NOT-VERIFIED | Android 尺寸拖拽/缩放保护；Web 固定 320×240；Windows 固定窗口；真实触摸/笔未验 | WO-D02-RESIZE |
| D03 | NOT-VERIFIED | Android #97 已进 master，发布包在合并后生成；未安装 APK、未在真机确认手写入口 | WO-D03-RELEASE-APK |
| D04 | FAIL | #594/#97 已合并；Windows 只有画笔/选择/撤销/粘贴/删除/清除，无颜色/粗细/橡皮；Web 已保存 `sha256` 块不可再编辑 | WO-D04-WINDOWS-TOOLS、WO-D04-WEB-REEDIT、WO-D04-CROSS-END-E2E |
| D05 | FAIL | Android 存压力但绘制只用固定 `stroke.width`，仅手动 stylusOnly；Web 只存压力；Windows 依赖 InkCanvas 默认 | WO-D05-PRESSURE-PALM |
| D06 | NOT-VERIFIED | Android/Windows 可重开并编辑原始笔迹；Web 已保存手写块不可编辑，与 D04 同根因 | WO-D06-WEB-REEDIT |
| D07 | NOT-VERIFIED | API 已把手写 PNG 作为 `InkPreview` 进入视觉批次；真实视觉 provider 质量/费用/失败恢复未验 | WO-D07-VISION-PROVIDER |
| D08 | NOT-VERIFIED | Windows #52 已合并鼠标绘制/选择/整组移动/撤销重做/复制粘贴/删除；真实桌面、DPI、多屏、托盘未验 | WO-D08-WINDOWS-DESKTOP |
| E01 | FAIL | 笔记二进制用 `ManagedBinaryStore.NoteParts` 分块，ZIP 下载时组装；没有稳定成员路径的完整 ZIP 持久化和在线成员写 API | WO-E01-NOTE-FS-ZIP |
| E02 | FAIL | Android 笔记库仍内联 `NoteUploadJobs`；#102 才把完整上传记录收进“更多”，尚未合并且契约陈旧 | WO-E02-MERGE-102 |
| E03 | APPROVED-EXCEPTION | 用户明确不做 PDF/通用文档附件，只保留 Markdown、照片、手写、录音 | 不排期 |
| F01 | FAIL | 新确认要求在线成员同步 + 封口 Ogg 自动上传；当前 API 只有固定版本上传，Android 仍整版冻结+旧持续授权，Windows 手动上传 | WO-F01-F02-ONLINE-MEMBERS |
| F02 | FAIL | F02 已并入 F01/C12；Android 仍是可撤销的整版自动提交，Windows 无自动队列，不是封口 Ogg 自动上传 | WO-F01-F02-ONLINE-MEMBERS |
| F03 | FAIL | 上传成功不清理本机；Android 仍写“暂无自动清理”；Windows 保留全部材料；Web 无持久副本；Conflict 终态待 Q07 | WO-F03-CLEANUP-UPLOADED、WO-Q07-CONFLICT-DECISION |
| F04 | FAIL | Android 有 9 次退避/暂停后手动继续，但队列单位仍是整版；Windows 无自动队列；Ogg 断网续传未接入 | WO-F04-OFFLINE-QUEUE |
| F05 | NOT-VERIFIED | 服务端 1 MiB 分块/断点续传，三端跳过已收块已有实现；真实大文件/弱网/重启续传未验 | WO-F05-TRANSFER-E2E |
| F06 | FAIL | #82 已在材料版本页接入服务器 ASR/整理状态；Android 笔记库仍 `showProcessingStatuses=false`，无单篇三状态；#102 未合并 | WO-F06-STATUS-UX |
| F07 | FAIL | Android WorkManager 可离开页面；Windows 上传在窗口内等待；Web 用 AbortController 中断，关闭/离开不保留队列 | WO-F07-BACKGROUND-UPLOAD |
| F08 | FAIL | Android 打开云端笔记会下载成本机副本；Windows 服务器来源只读；Web 笔记页无 Ogg 播放器 | WO-F08-ONLINE-SAME-NOTE |
| F09 | FAIL | 版本级冲突选择已具备：Android 冲突面板、Web 比较、Windows 设为云端当前版本；文字块级合并、不同 ID 材料自动合并、媒体冲突选择仍缺 | WO-F09-BLOCK-MERGE |
| F10 | NOT-VERIFIED | 用户已确认不做 Wi-Fi-only；Android 上传约束为 CONNECTED；自动 Ogg 队列未闭环，信息性流量估算 UI 未做 | WO-F10-NETWORK-COPY |
| F11 | NOT-VERIFIED | 三端已有失败原因与重试；确认的后台汇总通知 `uploads.attention_digest` 未实现，依赖 Q06 扩展通知类别 | WO-F11-ATTENTION-NOTIFY |

#### G–H ASR、整理

| 编号 | 状态 | 当前证据 | 下一工单 / 边界 |
| --- | --- | --- | --- |
| G01 | NOT-VERIFIED | master 已有材料完成后自动触发和补偿扫描；在没有原始音频白名单时，含录音的整理仍 `waitForAsr`；真实 provider、Hangfire 与客户端状态闭环未验，#620 持续授权待决 | WO-G01-AUTO-PROCESSING-E2E |
| G02 | NOT-VERIFIED | Web #725/#729、Android #183 与 Windows #119 已接入按录音连续阅读、片段状态与恢复入口；对应 CI 已通过，真实浏览器和设备用户流程未验 | WO-G02-H-G-UX |
| G03 | NOT-VERIFIED | 后端有 ASR 预设注册表和 MiMo ASR/多模态预设；Web 可选内置预设，新增厂商仍需写 C# 并注册；真实 MiMo 未验 | WO-G03-G05-PROVIDER |
| G04 | FAIL | `AllowUnverifiedAudioBatch` 默认 false，`NoteAsrBatchService` 提交前直接拒绝；真实 Batch 上游、24 小时窗口、计费/失败恢复未验 | WO-G03-G05-PROVIDER |
| G05 | NOT-VERIFIED | Web 已有 ASR 配置、默认模型、执行位置、Batch 监控和本机节点入口；真实 Test API + provider 保存/调用/错误恢复未验 | WO-G03-G05-PROVIDER |
| G06 | FAIL | 只有进程级固定闸门普通 4、视觉 2、ASR 2；模型 DTO、Web 编辑器、Windows 节点均无 provider 级并发配置或跨实例共享配额 | WO-G06-PROVIDER-CONCURRENCY |
| G07 | FAIL | 重试接口拒绝 Succeeded/Running，只恢复失败/未知/排队片；没有成功片质量重试、费用确认和修订幂等 | WO-G07-QUALITY-RETRY |
| G08 | FAIL | 未找到“标为无内容/课间”“撤销标记”的字段、接口或三端按钮；空文字仍按失败/未完成处理 | WO-G08-NO-CONTENT |
| G09 | FAIL | `NoteAsrSegmentDto` 只有片级偏移和整段 Transcript，没有句级时间戳；Web 诊断解析不等于正式转写时间轴 | WO-G09-G10-TRANSCRIPT-DTO |
| G10 | FAIL | 正式 ASR DTO 无 speaker 字段，无跨片说话人身份、改名或合并；miMo-asr 预设未启用说话人分离 | WO-G09-G10-TRANSCRIPT-DTO |
| G11 | NOT-VERIFIED | 单片失败可恢复，Web/Android 有失败片选择和恢复回执；单片失败会停住后续片，Windows 片段级恢复缺失，真实 provider 失败未验 | WO-G11-RECOVERY-E2E |
| G12 | FAIL | 转写 API 无修改文字接口，Web/Android 只读展示；可编辑的是后续整理结果，不是转写稿 | WO-G12-TRANSCRIPT-EDIT |
| G13 | FAIL | 服务端仍约 60 秒逻辑片、自适应最多 6 层/31 次调用；#596 只增加 Ogg Opus 服务端边界，未隐藏内部片，真实 Opus 解码 skip | WO-C-FORMAT、WO-G13-CONTINUOUS |
| H01 | NOT-VERIFIED | master 派生计划生成“完整记录 + 独立分析”，自动处理会创建整理任务；在没有原始音频白名单时，有录音的整理先等 ASR；真实模型、自动完成、结果可见性未验，#620 待决 | WO-H01-AUTO-DERIVED-E2E |
| H02 | FAIL | 未发现速览图、思维导图或类似可视化 artifact/UI；结果仍是 Markdown 文本 | WO-H02-VISUAL-SUMMARY |
| H03 | FAIL | #583 已合并最小原始音频上下文，默认白名单为空；长音频分批/预算/失败恢复只在 OPEN 的 #612；真实多模态、Hangfire、PG 行锁、三端未验 | WO-H03-LONG-AUDIO |
| H04 | FAIL | 正文/照片/手写预览参与整理，但仅 PNG/JPEG；单图 ≤4 MiB、每批 ≤4 张/8 MiB、总量 ≤32 张/8 批；无 WebP 转码/方向校正 | WO-H04-IMAGE-ADAPT |
| H05 | FAIL | 提示词没有生成/应用标题要求；标题只作为输入，结果不更新笔记标题 | WO-H05-TITLE |
| H06 | NOT-VERIFIED | 有人工修订、版本选择、head 和“再次生成作为候选追加”基础；首次结果不自动成 head，真实三端修改/重生成未验 | WO-H06-DERIVED-PROVENANCE |
| H07 | FAIL | 没有“读取最新确认稿并创建本次更新整理”的统一入口；Android“重新生成”仍用旧材料版本 | WO-H07-UPDATE-DERIVED |
| H08 | FAIL | Web 运行中每 5 秒刷新，Android 主要手动，Windows 明确刷新；#616 仅提供通知基础且 OPEN，FCM/WNS 未实现 | WO-H08-NOTIFY |
| H09 | FAIL | 整理提示词硬编码“教材笔记”，请求无课堂/会议模板或整理偏好参数 | WO-H09-TEMPLATES |
| H10 | FAIL | 三端都无整理结果导出/分享；Android/Windows 的“导出”只导出材料/文档包 | WO-H10-EXPORT |
| H11 | FAIL | 后端会读所选固定版本的全部录音/全文/图片，但转写绑定材料版本，不能跨版本复用；Android 重新生成仍用旧版本 | WO-H11-LATEST-CONTEXT |

#### I–J 任务建议、AI 配置与调用

| 编号 | 状态 | 当前证据 | 下一工单 / 边界 |
| --- | --- | --- | --- |
| I01 | FAIL | 当前是独立文本模型提取，最多 10 条，来源为整理结果而非 H02 要求的多模态总结推荐卡；拆成另一次调用并放在独立面板 | WO-I01-INLINE-SUGGESTION |
| I02 | NOT-VERIFIED | API/Web 已有编辑、确认回执、任务创建、来源幂等；Android #100 已合入但 master 契约红，Windows #62 未合并；真实三端未验 | WO-I02-I04-CLIENTS |
| I03 | FAIL | API/Web 已有 Event、start/end、IANA 时区、默认日历、eventId 回执与重放；Android #100 编译受 #93 search 类型阻断，Windows #62 OPEN | WO-I03-I04-CLIENTS |
| I04 | FAIL | API 有 note 级锁、确认幂等、已确认重放、同版本提取去重和对象指纹；未覆盖可靠同事项/可能重复/关联已有/另建完整交互，客户端未绿 | WO-I03-I04-CLIENTS |
| J01 | FAIL | 文字/视觉/普通 ASR 已走 MEAI + OpenAI .NET SDK；MiMo 多模态和 Batch 仍手拼 JSON/自建 HttpClient；#617 未迁移这两条路径 | WO-J01-SDK-ADAPTER |
| J02 | NOT-VERIFIED | master 有 Web AI 设置、Text/Vision/Transcription 默认、能力声明、最多 64 个模型、ASR 预设和管理员权限；真实管理员浏览器未验 | WO-J02-ADMIN-BROWSER |
| J03 | FAIL | 多数文字/视觉/ASR 调用保存实际请求与回复；MiMo Batch 不写通用 `ai_request_logs`；#590 只增 Batch 父级审计，无逐项/原始批次/保留期清理 | WO-J03-BATCH-AUDIT |
| J04 | FAIL | `AiUsageService` 只查 `AiRequestLogs`；Web 不传时间范围，Batch 未逐项纳入，blocked 计入记录数，成功率/平均耗时混合口径，跨币种直接求和；#590 未改统计 | WO-J04-USAGE-STATS |
| J05 | FAIL | master 仍有 AiGateway、旧 AiChatClientFactory/ProviderHealth、`/api/v1/ai/test`、`/health-check`、开发和生产 compose 的 LiteLLM 配置；#617 清理但 OPEN | WO-J05-LITELLM-REMOVAL |
| J06 | FAIL | master 只有 Text/Vision/Transcription 默认；#617 新增用途默认但 OPEN；#620 截至 2026-11-27 16:50 Asia/Shanghai（08:50Z）head `b884f3ec`，run `45967984281` 仍在进行；此前 head `225834fa`/`45965628196` 与 `3235ec37`/`45963742316` 均为 failure（shard-5、`CI Gate`），且与 #617 重叠；真实自动处理默认未验 | WO-J06-PURPOSE-DEFAULTS、WO-Z02-CONSENT-E2E |
| J07 | FAIL | 已有 DataProtection、hasApiKey、密码框不回显、主地址变更重填；Batch 地址变更不要求重填 Key，Batch 结果/异常未统一遮盖，ASR 原始正文可绕过遮盖，远端 HTTP 仍允许 | WO-J07-SECRET-BOUNDARY |
| J08 | FAIL | master 只有旧 `/api/v1/ai/test` 和 `/health-check`，没有按已保存 revision 的测试入口；#617 新增但 OPEN，仍无 Batch/音频理解探测和真实 provider/管理员浏览器 | WO-J08-CONNECTION-TEST |
| J09 | FAIL | #585 已合并连接级 Token 累计/周期/提醒/已读；#590 将费用上限降级为 unsupported，只保留 Token 上限，无可信实际/估算费用来源 | WO-J09-USAGE-COST |

#### K–M 文件、Android、Windows

| 编号 | 状态 | 当前证据 | 下一工单 / 边界 |
| --- | --- | --- | --- |
| K01 | NOT-VERIFIED | 有内置服务器存储、云盘回退、默认云盘、20 GiB/10 万对象和 Web 文件页；当前 head 无真实浏览器+隔离 PG 完整 E2E | WO-K01-FILES-E2E |
| K02 | FAIL | OneDrive 设备码、Google OAuth 代码存在；正式生产 compose 未传 Google client ID/secret，默认回调仍是 `home.hsww.party:15858`；真实 OAuth 未验 | WO-K02-CLOUD-OAUTH-CONFIG |
| K03 | FAIL | Web 文件页完整；Android 无“文件”导航和文件 API，Windows 无文件窗口 | WO-K03-FILES-CLIENTS |
| K04 | FAIL | 无容量/占用接口或 DTO；OneDrive quota 读取后被丢弃，Web 无数字，内置存储只在写入超限时报错 | WO-K04-STORAGE-USAGE |
| L01 | FAIL | `client-shell-android` 和构建 workflow 仍在，最新 release 仍发 `pim-shell-android-*.apk`，README 仍写旧壳待退役 | WO-L01-SHELL-RETIRE |
| L02 | NOT-VERIFIED | Android 采集/笔记/录音同包，Windows 同 `Pim.Client.App.exe`；无真实安装入口验收 | WO-L02-DEVICE-SINGLE-ENTRY |
| L03 | NOT-VERIFIED | 原生今日页和待传/拒绝/死信芯片已存在；任务仍只取前 100 条，真机边界未验 | WO-L03-DEVICE-TODAY |
| L04 | NOT-VERIFIED | 原生任务页支持搜索/新建/编辑/删除/任务本/完成/计时；仍只取 100 条、无翻页，真机未验 | WO-L04-DEVICE-TASKS |
| L05 | NOT-VERIFIED | #91 已合并日/周/月、导航、totalPages、时区/DST/重复；master CI 红是契约 freshness，#88 仍 DIRTY，真机未验 | WO-L05-ANDROID-CALENDAR |
| L06 | NOT-VERIFIED | 工作台有提醒页，可延后/忽略；卡片仍直接显示 status/riskLevel/ISO/objectType/objectId，未翻成人话 | WO-L06-DEVICE-REMINDERS |
| L07 | FAIL | 无“文件”目的地、文件 provider 或文件系统端点；只有笔记材料 `files/{fileIndex}` | WO-L07-ANDROID-FILES |
| L08 | FAIL | 设置页有服务器/登录/采集/日志/诊断，但无 AI 设置、无笔记上传/同步设置；“仅限非流量网络”不控制笔记上传 | WO-L08-ANDROID-SETTINGS |
| L09 | NOT-VERIFIED | 设置页可填 API 地址、保存、测试连接、登录/退出；无首次启动引导，真机未验 | WO-L09-DEVICE-LOGIN |
| L10 | FAIL | Manifest 无 AppWidget、shortcuts、TileService；用量统计中的 SHORTCUT_INVOCATION 不是 PIM 快捷方式 | WO-L10-ANDROID-LAUNCH |
| L11 | FAIL | `PimTheme` 的 `darkTheme` 默认 false，注释明确系统深色是另一项变更；笔记页仍强制浅色状态栏图标 | WO-L11-ANDROID-DARK |
| L12 | NOT-VERIFIED | 设置页有检查更新并进页自动查，下载跳浏览器；最新 release 仍停在 `c7ff54f7`，落后 master，真机更新未验 | WO-L12-DEVICE-UPDATE |
| L13 | FAIL | 今日/轨迹仍保留“打开旧版”WebView，`PimShellActivity` 仍注册；高风险管理详情/离线仍走旧壳 | WO-L13-ANDROID-WEBVIEW-RETIRE |
| L14 | NOT-VERIFIED | Release 构建有 CI 签名配置和 APK；release 落后 master #100，无真机安装/升级验收 | WO-L14-DEVICE-RELEASE |
| M01 | NOT-VERIFIED | 托盘可开始/停止笔记录音；原生笔记支持 Markdown、录音、照片、鼠标手写、导入音频、手动上传；真实桌面未验 | WO-M01-DEVICE-RECORDING |
| M02 | FAIL | 原生笔记库有列表/搜索/编辑；服务器来源笔记仍整体只读，正文仍是 Consolas TextBox，不渲染 Markdown | WO-M02-WINDOWS-NOTES |
| M03 | FAIL | 16 kHz 单声道 16 位整段 WAV；无暂停、分片、时长上限、波形，崩溃恢复未实现 | WO-M03-WINDOWS-RECORDING |
| M04 | NOT-VERIFIED | 托盘、Tracker、浏览器桥、KeyStats、心跳仍在同一 `Pim.Client.App.exe`；真实桌面未验 | WO-M04-DEVICE-TRAY |
| M05 | NOT-VERIFIED | #58 已合入原生今日窗口、托盘“原生今日”和工作台入口，支持读取/快速新建/完成/刷新；真实 Windows 交互未验 | WO-M05-WINDOWS-TODAY |
| M06 | FAIL | #59 已合入原生工作台/托盘和 WebView2 移除，但无 ToastContentBuilder/系统通知/协议深链，旧壳仍独立发布，无 Tauri 工程，#60 契约红 | WO-M06-WINDOWS-SHELL |

#### N–R、Z 与 S01

| 编号 | 状态 | 当前证据 | 下一工单 / 边界 |
| --- | --- | --- | --- |
| N01 | FAIL | Web 有列表、打开、编辑、追加材料；无笔记录音播放器，正文仍是分段 Textarea，已有照片/手写不能删除/替换，保存确认默认不勾且必填 | WO-N01-WEB-NOTES |
| N02 | FAIL | `/native-notes/processing` 和 5 秒轮询存在，但 `NativeNoteSummaryDto` 只有 noteId/title/currentVersionId/hasConflict，列表无处理状态；真实浏览器未验 | WO-N02-WEB-STATUS |
| N03 | FAIL | 设置已有笔记处理、管理员 AI/ASR、MCP、数据/回收站；无“外观”入口，无个人完整调用记录与保留清理 | WO-N03-WEB-SETTINGS |
| O01 | NOT-VERIFIED | Web 主色 `#2563eb`，Android `#1D63D8`，未完全对齐；旧壳通知主题缺口仍在，无跨端视觉验收 | WO-VISUAL-FINISH |
| O02 | FAIL | 颜色和基础组件仍有分散定义及裸 hex，三端无共享来源 | WO-VISUAL-FINISH |
| O03 | FAIL | Android Material 3、Compose Animation、Adaptive、Coil、Lottie 未完整接入，无收口 PR | WO-VISUAL-FINISH |
| O04 | APPROVED-EXCEPTION | 交付包明确跳过 OPPO 笔记动画和字体采用 | 不排期 |
| O05 | FAIL | 三端仍暴露版本、材料、CAS、TaskId 等工程文案，与 Z01 重叠 | WO-Z01-USER-FACING、WO-VISUAL-FINISH |
| O06 | FAIL | Web 有统一空状态、骨架屏和错误组件；Android/Windows 仍不完整 | WO-VISUAL-FINISH |
| P01 | FAIL | Android 定位主要依赖精度门限与重复合并，未覆盖速度、模拟定位、高铁/飞机等场景 ；关联 pim-android PR #181（open，head `8ac78a7f82bd9d3a9b6eb08ce03af025ba77111f`）标记为 **CI 挂死-待查**：`build-android / build` job 的 `Unit tests & build release (parallel)` step 在同一 workflow run 中连续 3 次取消，约 353 分钟、45 分钟、42 分钟；workflow 从创建到最终取消约 527 分钟。| WO-P01-LOCATION-QUALITY ；先查 PR #181 的 CI 挂死-待查记录，再补当前版本定位采集正常、异常与恢复验收。|
| P02 | NOT-VERIFIED | 手机使用记录基线存在，无当前版本真实流程验收 | WO-P02-PHONE-USAGE-E2E |
| P03 | NOT-VERIFIED | Windows 守护程序和浏览器扩展链路存在，无真实扩展/桌面环境验收 | WO-P03-EXTENSION-E2E |
| P04 | NOT-VERIFIED | Android #95 head `8d95efae` CI success 但未合并；真实 OEM 设置返回、电池豁免、Doze 未验，Windows/API/Web 不在该 PR | WO-P04-PERMISSIONS-E2E |
| P05 | FAIL | #602 OPEN；最终 head/run 见 PR 正文。上一 head `0497ed15` 的隔离 PostgreSQL + Test API + Vite + Chromium 真实浏览器全流程 PASS（11/11，0 console/page error；纠正/排除/批量/合并/补点/删除/命名/重算/409/用户隔离）；真实 HTTP+PostgreSQL PASS；rebase 后当前 head 未重跑真实浏览器；Android 只读消费入口存在但未真机验证，Windows 未验，故仍 FAIL | WO-P05-LOCATION-CORRECTION-E2E |
| Q01 | BLOCKED | API 有注册/登录/refresh/管理员建号/角色/停用基础；三端平台范围与验收口径未确认，真实登录/续期/管理员流程未执行 | WO-Q01-AUTH-SCOPE |
| Q02 | APPROVED-EXCEPTION | 保留原决议：全量备份/导出不做，Kopia 仅保留为早期文件基础能力 | 不排期 |
| Q03 | FAIL | #614 OPEN/CLEAN，API/Web 四域回收站已实现；Android/Windows 原生回收站未交付，真实跨端流程未验 | WO-Q03-Q08-E2E |
| Q04 | FAIL | #607 API/Web TLS 门禁 OPEN；Android #101、Windows #63 OPEN；真实公网 TLS、1Panel/OpenResty/证书链未验 | WO-Q04-PUBLIC-TLS |
| Q05 | FAIL | #609 OPEN/DIRTY，API/Web 诊断事件/概览/ZIP/脱敏/限额已实现；真实 Android/Windows 客户端、生产诊断导出未验 | WO-Q05-DIAGNOSTICS-E2E |
| Q06 | FAIL | #616 OPEN/CLEAN，CI `45926319904` success；精确 categoryKey、设备 dismiss/click/vendor message id/90 天保留、时区/DND、FCM/WNS、真实 Web Push 未实现或未验 | WO-Q06-PUSH-E2E |
| Q07 | BLOCKED | #611 只清理 Web 查询缓存/缩略图/播放器/传输历史并保护草稿；不裁决 Conflict 终态，不改 Android/Windows；Android 仍保留双方材料 | WO-Q07-UPLOAD-RETENTION |
| Q08 | FAIL | #600 已合并，head `a3b6b568`，merge `a4919618`；真实浏览器双账号、持久索引/重建/离线缓存、字段级定位未验 | WO-Q08-SEARCH-E2E |
| R01 | NOT-VERIFIED | #588 已合并，14 个 snake_case 别名移除、149 工具不变、旧名 400；外部独立 MCP 客户端未验 | WO-R01-EXTERNAL-MCP |
| R02 | FAIL | #610 OPEN/DIRTY，REST/MCP 显式偏移、IANA、unknown、UTC 查询、DST fold 已实现；真实 Graph、真实浏览器→API→PostgreSQL、AC12 未验 | WO-R02-R03-GRAPH |
| R03 | FAIL | #615 OPEN/CLEAN，fake Graph + 真实 PostgreSQL/TestServer 通过；真实 Graph/OAuth、外部 MCP、真实崩溃/连接中断未验 | WO-R02-R03-GRAPH |
| R04 | NOT-VERIFIED | #576、Windows #57、Android #94 已合并；真实 Windows 桌面、Android OEM、外部独立 MCP 未验 | WO-R04-CLIENTS-EXTERNAL |
| R05 | FAIL | #613 OPEN，19 个 native-note 工具；正文 create/update、文件夹/标签、discard/永久删除、ASR 片段级重试、按板块采用未交付；#621 无 master 目标 PR CI，AC-05 容量策略缺失，AC-06 BLOCKED | WO-R05-COMPLETE-MCP、WO-R05-AC05-CAPACITY |
| Z01 | FAIL | #597 已合并，Web 版本历史仅管理员、数据中心/审计 RequireAdmin、普通冲突不显示版本 ID；Android/Windows 仍有材料版本/恢复/设为云端当前版本，协议与诊断例外仍在 | WO-Z01-USER-FACING |
| Z02 | NOT-VERIFIED | #572/#50/#82 已合并高层编排；#620 截至 2026-11-27 16:50 Asia/Shanghai（08:50Z）head `b884f3ec`，run `45967984281` 仍在进行（上一 `225834fa`/`45965628196` 与更早 `3235ec37`/`45963742316` 均为 failure），只覆盖 API/Web 持续授权与单链；真实 provider/Hangfire/浏览器/Android/Windows 换端未验 | WO-Z02-CONSENT-E2E、WO-Z02-CROSS-DEVICE |
| S01 | NOT-VERIFIED | #601/#603/#604 已合并；正式版仍是 `api-v26.11.1157` target `f79cc3e8`，`1182`/`1273` 为 pre-release；#604 后无真实 bump/promote dispatch，Windows #61 OPEN，生产 `:latest` 未验 | WO-RELEASE-REAL-PROMOTION |

> 审计限制：六组均未运行构建/测试，未连接 `pim_prod`，未执行真实 Android OEM、Windows 交互桌面、真实浏览器、真实 provider、Microsoft Graph、外部独立 MCP、FCM/WNS/Web Push 或生产发布。报告中的 CI/单测/组件测试/模拟器只证明自动化和代码切片，不证明用户流程。

### 代码合并 ≠ PASS / Merge is not acceptance

| 证据类别 | 本轮可用证据 | 不能证明 |
| --- | --- | --- |
| 代码合并 | #594、#597、#600、#589、#97、#100、#59、#604 的 merge SHA 与 PR CI | 合并本身不是 PASS；#594 已合并但 D04 跨端验收未闭合 |
| CI/自动化 | API 6 shard、Web Vitest、Android connected/AVD、Windows WPF/单元测试、Docker smoke | 不能替代真实设备、真实浏览器、真实 provider、生产部署 |
| 真实 Android 设备 | **无本轮证据** | D04、I03/I04、Q04、Q03、Q05、P05、H03、C12 的真机/OEM 行为未验 |
| 真实 Windows 桌面 | **无本轮证据** | D04、I03/I04、Q04、Q03、Q05、S01 的真实桌面、安装/升级、私有 CA 未验 |
| 真实浏览器 | P05 上一 head `0497ed15` 已补：Chromium 159.0.8154.6 + 隔离 PostgreSQL/Test API/Vite 全流程 PASS（2026-11-27，11/11 检查，0 console/page error）；rebase 后当前 head 未重跑；其余无本轮证据 | Q08 双账号、Z01 普通/管理员走查、D04 笔/触控、Q03 回收站、R02 DST 未验；P05 Android/Windows 客户端仍未验 |
| 真实 provider | **无本轮证据** | J09 Token/费用、J05/J06/J08 连接测试、H03 多模态、#596 ASR 解码、R03 Graph 未验 |
| 生产/发布 | **无本轮证据** | S01 正式提升/并发重跑、Q04 公网 TLS/1Panel、Q05 生产诊断导出、`api-v26.11.1174/1182` 只是 pre-release |

### 模型配额回退审计 / Model quota fallback audit

| 时间 | provider | 原文错误 | 后续症状 | 本批回退 | 边界 |
| --- | --- | --- | --- | --- | --- |
| 2026-11-26 17:16 CST | Antigravity | `Individual quota reached. Please upgrade your subscription` | `Provider turn failed` / `SIGKILL` | 未实现、未落账；本批执行环境改用 `codex/group/group` | 仅执行环境观察，不是产品能力、CI 或验收证据；不改变 J09 费用降级，也不把 J06 配置回退当作模型配额回退 |

- **结论：模型配额回退未实现、未落账**：本批没有新增产品级自动回退逻辑，也没有把回退能力写入 J09 或 J06 台账；上表只记录执行环境观察，不构成产品证据。
- **J09 费用降级不是模型配额回退**：`EstimatedCost`/`Currency` 无可信来源，J09 明确降级为 Token-only 限额；这是产品/实现决策，与 Antigravity 配额错误无关。
- **J06 配置回退不是模型配额回退**：用途默认模型、旧类型默认回退、LiteLLM 退场和 ASR 跟随全局默认都是 J06 的产品行为，不是 provider 配额回退。
- 本表只记录执行环境的时间、provider、原文错误和回退模型；不记录 token、密钥、请求正文或生产数据。

## 原始状态基线（2026-11-05 功能表，不可变）

原始状态只表示 2026-11-05 `PIM功能表.md` 的结论，不是当前验收状态；当前状态另见状态汇总与逐项证据。交付包 A–R、Z 共 160 项，原始状态合计 64 `[x] ✅`、57 `[~] 🟡`、39 `[ ] ❌`。

| 原始状态 | 数量 | 编号 |
| --- | ---: | --- |
| `[x] ✅` | 64 | A10 B01 B02 B03 B04 B05 B06 B08 B09 B10 B11 B12 B13 B14 B16 C01 C02 C03 C05 C06 C07 C08 C09 C10 C11 C15 C22 D01 D02 D03 D06 D07 F01 F05 F07 F11 G03 G05 G11 H06 I01 I02 J02 J03 J04 J07 K01 L02 L03 L04 L06 L09 L12 L14 M01 M04 N02 N03 O01 P02 P03 P04 Q01 R04 |
| `[~] 🟡` | 57 | A01 A02 A04 A08 B07 B15 C04 C12 C16 C18 C19 D04 D05 D08 F02 F04 F06 F08 F09 G01 G02 G04 G07 G09 G10 G13 H01 H04 H07 H08 H11 I04 J01 J05 J06 J08 K02 K03 L01 L05 L08 L13 M02 M03 M05 M06 N01 O02 O03 O06 P01 Q03 Q04 Q05 Q08 R02 R05 |
| `[ ] ❌` | 39 | A03 A05 A06 A07 A09 C13 C14 C17 C20 C21 E01 E02 E03 F03 F10 G06 G08 G12 H02 H03 H05 H09 H10 I03 J09 K04 L07 L10 L11 O04 O05 P05 Q02 Q06 Q07 R01 R03 Z01 Z02 |

### 原始状态漂移纠正（H03 / R04 / Z02）

旧 [`pim-delivery-ledger.md`](pim-delivery-ledger.md) 的 `原始状态` 列把 H03、R04、Z02 三项都写成 `[~] 🟡`，与交付包原始功能表不一致。本文件以原始功能表为准纠正如下；其余 157 项与旧台账一致，不重写旧台账的历史文本。

| 编号 | 2026-11-05 原始状态（不可变） | 旧台账曾写 | 纠正与当前状态 |
| --- | --- | --- | --- |
| H03 | `[ ] ❌` | `[~] 🟡` | 原始功能表明确“分析时没有把原始录音放进模型上下文”；当前仍为 FAIL（#583 仅最小切片，#612 长音频分批 OPEN）。 |
| R04 | `[x] ✅` | `[~] 🟡` | 原始 ✅ 只指 #446 的“非法 status 返回 400、不再静默 0 条”，不含多状态筛选；当前为 NOT-VERIFIED。 |
| Z02 | `[ ] ❌` | `[~] 🟡` | 原始功能表明确客户端反向依赖；当前为 NOT-VERIFIED（API/客户端高层编排已合并，真实 provider/Hangfire/设备未验）。 |

### 泛化验收项证据锚点 / Acceptance anchors

对“按交付包最终确认完成……”这类泛化验收文本，本文件不把方法、未标注来源的摘要或旧 CI 当成验收证据；能定位到交付包原始记录时使用以下锚点，缺少专属记录时明确标注，不补造文件名。`source_record` 指需求/确认记录，`decision_anchor` 指原始状态或范围决议。

本轮改写/核对的泛化锚点实际覆盖 27 个编号：A03、B01、B02、B03、B04、B05、B06、B09、B10、B11、B12、B13、B14、B15、C14、C15、D01、D03、D06、D07、F06、F10、H02、I02、I03、O04、Q01；其中 A03 有显式锚点行；不把未列出的连续编号区间写成已全部覆盖。

| 范围 | source_record | decision_anchor | 边界 |
| --- | --- | --- | --- |
| 其余有专属记录的 A–R、Z 项 | `PIM功能确认-最终交付-20261122/01-讨论记录/<ID>-*.md`（文件名必须实际存在）；原始行见 `00-交付说明/原始输入/PIM功能表.md` | 原始状态表（64/57/39）与本文件逐项行 | 未在下表逐项列出的项，只有交付包中实际存在专属记录时才能引用，不得按编号臆造文件名 |
| A03 | `01-讨论记录/A03-E02-页面清理与上传入口.md`（与本文件 A03 逐项行同一交付包记录） | 原始功能表 A03 `[ ] ❌`；A03 记录确认清理安卓笔记页「笔记」「本机·离线记录」等冗余文字和提示 | 锚点与 A03 逐项行一致；当前实施/验收仍看开放 PR 表（pim-android #102 OPEN，真实 OPPO/平板、断网重连、多窗口 NOT-VERIFIED），不因有锚点改记为 PASS |
| B01 | `01-讨论记录/B01-连续正文与Markdown.md`、`B01-手写原稿异常.md` | 原始功能表 B01 `[x] ✅`；B01 记录确认正文内手写、相关工具与成组错误处理 | 两个文件均实际存在；不再引用其他 B01 文件 |
| B02–B06 | 无专属记录，使用 `01-讨论记录/README.md` 与 `00-交付说明/原始输入/PIM功能表.md` | 原始功能表 64/57/39 与本文件逐项行 | 交付包未提供 B02–B06 专项讨论文件，不得补造 |
| B09–B15 | `01-讨论记录/B08-B16-编辑器基础能力.md` | 该组记录逐项列出 B09–B15；B15 明确“用户决定不做此项” | B15 保留 `APPROVED-EXCEPTION`；不补造 B09–B15 单文件 |
| C14 | `01-讨论记录/C12-压缩录音格式与处理链路.md`；`README.md` 标注“并入 C12，无独立讨论” | 原“结束后 WAV 合成 Opus”决议由 C12 直接采集 Opus/Ogg 取代 | 保留 `APPROVED-EXCEPTION`；交付包无独立 C14 文件 |
| C15 | `01-讨论记录/C08-一篇笔记支持多段录音.md`；`README.md` 标注“并入 C08，无独立讨论” | 原始功能表 C15 `[x] ✅`；结束后同篇补录规则在 C08 确认 | 交付包无独立 C15 文件 |
| D01 / D03 / D06 / D07 | 无专属记录，使用 `01-讨论记录/README.md` 与 `00-交付说明/原始输入/PIM功能表.md` | 原始功能表中 D01、D03、D06、D07 均为 `[x] ✅` | 交付包未提供 D01/D03/D06/D07 专项讨论文件，不得补造 |
| F06 / F10 / H02 | `F06-上传转写整理状态.md`、`F06-状态分开显示.md`、`F10-网络可用时上传与流量提示.md`、`F10-非计量网络方案-已被替代.md`、`H02-笔记概览.md`、`H02-I01-I04-结构化产出与推荐事项.md` | 原始功能表 F06 `[~] 🟡`、F10 `[ ] ❌`、H02 `[ ] ❌` | F10 的“非计量网络方案”文件只作已被替代的历史方案；以上文件均实际存在 |
| I02 / I03 | `01-讨论记录/H02-I01-I04-结构化产出与推荐事项.md` | 原始功能表 I02 `[x] ✅`、I03 `[ ] ❌`；推荐卡片与创建交互沿用该记录 | 交付包未提供 I02/I03 单文件，不得补造 |
| B15 / C14 / C21 / E03 / Q02 | `B08-B16-编辑器基础能力.md`、`C12-压缩录音格式与处理链路.md`、`C21-实时转写.md`、`E03-文档附件.md`、`Q02-全量备份与导出.md` | 交付包原决议：B15 不做长笔记性能验收；C14 由 C12 直接采集方案取代；C21 暂缓；E03 不做；Q02 不做 | 以上是范围/产品决议，不是当前实现或真实验收 PASS |
| O04 | `O03-Android视觉组件接入.md` 与 `README.md`；交付包无独立 `O04-*.md` | 2026-11-18 用户明确取消 OPPO 笔记动画和字体采用项 | 保留 `APPROVED-EXCEPTION`；不补造专属记录 |
| Q01 / Q07 | Q07 见 `Q07-本地缓存清理.md`；Q01 无专属记录，使用 `README.md` 与原始功能表，`L09-登录与服务器配置.md` 仅记“用户注册和首次管理员建号后续在 Q01 核实” | Q01 平台范围与验收口径未确认；Q07 的 `Conflict` 清理与 Android 冲突保护冲突，需用户裁决 | 两项保持 `BLOCKED`；未确认前不实现、不销项 |
| H03 / R04 / Z02 漂移 | `H01-H03-多模态整理产出与原始录音.md`、`R04-REST多状态筛选.md`、`Z02-服务器为中心与客户端边界.md` / `Z02-系统围绕API.md`；原始行见功能表 | H03 `[ ] ❌`、R04 `[x] ✅`（仅 #446 非法值 400）、Z02 `[ ] ❌`；旧台账漂移已在上节纠正 | 不改写历史文件；当前状态仍按本轮证据判定 |
| S01 | 交付包无 S01 专属讨论记录，`README.md` 与原始功能表均无 S01 行；补充依据 API PR #601/#603/#604 与 master CI | 发布/版本安全为补充项，不计入 A–R、Z 原始 160 项 | 真实 dispatch/并发重跑/生产部署未验，保持 `NOT-VERIFIED` |

## 状态汇总

| 状态 | 数量 | 编号 |
| --- | ---: | --- |
| PASS | 0 | 无 |
| FAIL | 98 | A01 A03 A04 A05 A06 A07 A08 A09 B05 B06 B07 B08 B09 B13 B16 C05 C06 C07 C08 C09 C10 C11 C12 C13 C16 C18 C19 C20 C22 D04 D05 E01 E02 F01 F02 F03 F04 F06 F07 F08 F09 G04 G06 G07 G08 G09 G10 G12 G13 H02 H03 H04 H05 H07 H08 H09 H10 H11 I01 I03 I04 J01 J03 J04 J05 J06 J07 J08 J09 K02 K03 K04 L01 L07 L08 L10 L11 L13 M02 M03 M06 N01 N02 N03 O02 O03 O05 O06 P05 Q03 Q04 Q05 Q06 Q08 R02 R03 R05 Z01 |
| NOT-VERIFIED | 54 | A02 A10 B01 B02 B03 B04 B10 B11 B12 B14 C01 C02 C03 C04 C15 C17 D01 D02 D03 D06 D07 D08 F05 F10 F11 G01 G02 G03 G05 G11 H01 H06 I02 J02 K01 L02 L03 L04 L05 L06 L09 L12 L14 M01 M04 M05 O01 P01 P02 P03 P04 R01 R04 Z02 |
| BLOCKED | 2 | Q01 Q07 |
| APPROVED-EXCEPTION | 6 | B15 C14 C21 E03 O04 Q02 |
| **合计** | **160** | A–R、Z（不含 S01） |

| 分组 | PASS | FAIL | NOT-VERIFIED | BLOCKED | APPROVED-EXCEPTION |
| --- | ---: | ---: | ---: | ---: | ---: |
| A 笔记列表与组织 | 0 | 8 | 2 | 0 | 0 |
| B 编辑器 | 0 | 7 | 8 | 0 | 1 |
| C 录音 | 0 | 14 | 6 | 0 | 2 |
| D 手写 | 0 | 2 | 6 | 0 | 0 |
| E 材料与文件输入 | 0 | 2 | 0 | 0 | 1 |
| F 上传与同步 | 0 | 8 | 3 | 0 | 0 |
| G ASR 与转写 | 0 | 8 | 5 | 0 | 0 |
| H 多模态整理 | 0 | 9 | 2 | 0 | 0 |
| I 任务与日程建议 | 0 | 3 | 1 | 0 | 0 |
| J AI 配置与调用 | 0 | 8 | 1 | 0 | 0 |
| K 文件与云盘 | 0 | 3 | 1 | 0 | 0 |
| L Android 原生客户端 | 0 | 6 | 8 | 0 | 0 |
| M Windows 原生客户端 | 0 | 3 | 3 | 0 | 0 |
| N Web 客户端 | 0 | 3 | 0 | 0 | 0 |
| O 视觉与体验 | 0 | 4 | 1 | 0 | 1 |
| P 采集与定位 | 0 | 1 | 4 | 0 | 0 |
| Q 基础服务 | 0 | 5 | 0 | 2 | 1 |
| R MCP / API | 0 | 3 | 2 | 0 | 0 |
| Z 反向要求 | 0 | 1 | 1 | 0 | 0 |
| **合计** | **0** | **98** | **54** | **2** | **6** |

### S01 补充项（Release / 版本与发布安全，不计入 A–R、Z 160 项）

| 编号 | 状态 | 当前证据 | 边界 |
| --- | --- | --- | --- |
| S01 | NOT-VERIFIED | #601（merge `f79cc3e8`）、#603（merge `b0f92b16`）、#604（head `033f3a5f`，merge `fa60b58e`）已落地；#604 required CI `45630816563` success；#589 合并后 master CI `45653708869` success（含 `release`）；正式版仍为 `api-v26.11.1157` target `f79cc3e8`，`api-v26.11.1174`/`1182`/`1273` 均为 pre-release；Windows #61 当前 head `ee730075` 仍 OPEN | 真实 `release.yml` dispatch（正常 bump 与 `promote_tag`）、并发调度/旧 run 重跑、`/releases/latest` 收敛与生产从 `:latest` 拉取部署均未执行；pre-release 不是正式发布或生产部署证据。 |

> 2026-11-27 16:20 CST（08:20Z）审计汇总、16:50 Asia/Shanghai（08:50Z）重新读取 #620：A–R、Z 原始 160 项按六组审计的当前状态重算为 `PASS 0 / FAIL 103 / NOT-VERIFIED 49 / BLOCKED 2 / APPROVED-EXCEPTION 6`；S01 单独为 `NOT-VERIFIED`，合计 161 = 160 + S01。Q08/Z01/D04/I03/I04/H03/R05 等已合并或 CI 绿但真实验收未完成的项仍按 FAIL 处理。Q01/Q07 保持 BLOCKED；R05-AC05 的永久身份墓碑容量策略另记 BLOCKED；六个例外仍为 B15、C14、C21、E03、O04、Q02。#620 截至 16:50 Asia/Shanghai 的 head 为 `b884f3ec`，run `45967984281` 仍在进行；上一 head `225834fa`/run `45965628196` 与更早 `3235ec37`/run `45963742316` 均为 failure（shard-5、`CI Gate`），`45923880411` 仅作历史；Z02 仍 NOT-VERIFIED。

## 明确阻塞

| 编号/范围 | 阻塞 | 已确认事实 | 解除条件 |
| --- | --- | --- | --- |
| Q01 | 需求确认缺口 | API 已有登录、续期、管理员账号与用户隔离；Android L-P-Q 盘点明确不能按跳过处理，三端平台范围与验收尚未确认 | 用户补齐 Q01 平台范围和验收口径，再执行真实注册/登录/续期/管理员/停用流程 |
| Q07 | 产品语义冲突 | Q07 要求 `Uploaded` 与 `Conflict` 都清理本机持久副本；Android 冲突保护要求保留双方完整材料与本机原件 | 用户裁决 Conflict 终态是否清理；决定前不实现 Android 清理，不销项 |
| R05 AC-05 | 产品/运营容量策略未批准 | #613 的 19 个 native-note 工具仍 OPEN；后续 #621 将 `(owner, requestId)` 永久身份写入 PostgreSQL，方案只在 30 天/每 owner 最近 200 条范围内尽力清理响应，永久墓碑仍无上限、无归档/告警；#621 当前无 master 目标 PR `CI Gate`，且手动 run `45940234593` 在 shard-6 有 2 个失败 | 产品/运营确认永久墓碑保留期限、容量上限与告警/归档策略；修 #621 两个失败测试、rebase #613、改为 master 目标并取得当前 head 绿色 `CI Gate`；完成前 R05 不销项 |
| H03-AC10 | 真实验收缺口 | #612 已实现长音频自动分批、总预算/批数/并发上限、失败批次恢复与汇总不重放音频；当前 head `f12c4c23` / run `45857319607` success（6 shard `Passed 6924 / Failed 0 / Skipped 103`）；旧 head `0f367b49` / run `45750782446` 仅作历史。PR 仍 OPEN，真实多模态 provider 的质量/费用、Hangfire 多进程/多实例恢复、Web/Android/Windows 真机流程未验 | 合并 #612；用真实多模态 provider 执行长音频分批/汇总/失败恢复；记录 Hangfire 多实例与三端真机环境 |
| R04 | 真实 Windows 桌面、Android 实机/OEM 与外部 MCP 未验 | REST 重复 `status`、MCP `statuses`、Web 多选、Windows PR #57 原生复选多选和 Android PR #94 原生多状态 chips 均已合并，required CI 全绿；但真实 Windows 桌面人工操作、Android 实机/OEM、外部独立 MCP 客户端仍未执行 | 在真实 Windows 桌面操作多选；在 Android 实机/OEM 验证筛选与恢复；外部 MCP 复验，并记录客户端版本与请求日志 |
| Z01 | 真实浏览器与跨端验收缺口 | PR #597 已 squash merge `c47542e1`：API 对普通用户隐藏派生诊断与 `audit-version`，Web 保留普通用户导航/路由守卫，真实管理端点要求当前有效管理员；但材料/同步协议 ID、ASR segment 与 processing 诊断仍是显式例外，真实浏览器普通/管理员走查、Android/Windows 呈现未验 | 在真实浏览器和 Android/Windows 完成普通/管理员对照走查；逐项确认协议例外仍不向普通用户 UI 暴露；未完成前 Z01 保持 FAIL |
| J09 | 补收口 PR 待合并 | #585 已合并（merge `65ed0935`）；#590 当前 head `0e6262f2`，run `45848909302` success（6 shard `Failed: 0, Passed: 6943, Skipped: 29`）；旧 head `3f498b66`/`45822090687`、`790a1a7b`/`45819200983` 仅历史；更早 `f669f9bc`/`45816213564` job 显示 success 但 shard-5 原始日志 `Failed: 1`，为无效证据；Batch 旁路、未绑定模型、providerAttempted、恢复、R5/R6 真库回退与终态 audit 后台修复为实现线索 | 合并 #590；用真实第三方 provider 做 Batch/实时调用 Token 记账与限额阻断；完成管理员浏览器、真实部署和完整崩溃恢复验收 |
| M05 | 真实桌面验收缺口 | PR #58 已合并原生 `NativeTodayWindow`，托盘「原生今日」和工作台「今日」已接入，原生日历/任务入口保留，「今日（Web 兼容）」入口保留；#58 未扩大 M06（后续 #59 单独推进 M06，但伞项仍 FAIL）。真实 Windows 交互式登录、托盘点击、刷新、新建与完成任务仍未执行 | 在真实 Windows 桌面执行登录、托盘点击、刷新、新建和完成任务验收，并记录环境与步骤 |

## 下一批可派工

审计后的 P0 顺序：`WO-CLIENT-CONTRACT-SYNC`（Android #93/Windows #60 解阻）→ `WO-R05-COMPLETE-MCP` + `WO-R05-AC05-CAPACITY`（#613/#621）→ `WO-Z02-CONSENT-E2E`（#620 截至 2026-11-27 16:50 Asia/Shanghai 的 head `b884f3ec` 与真实 provider/Hangfire/浏览器）→ `WO-RELEASE-REAL-PROMOTION`（正式 bump/promote 与生产 `:latest`）→ `WO-Z01-USER-FACING`。以下旧表继续有效，但不得用旧 head/run 直接销项。

| 顺序 | 工单 | 仓库/PR | 目标 | 完成判据 |
| ---: | --- | --- | --- | --- |
| 1 | WO-R01-EXTERNAL-MCP | pim-api #588 已合并（head `5e2768d7`，merge `667da4fc`） | 补外部独立 MCP 客户端复验 | 外部客户端调用 camelCase 正常；9 个旧 snake_case 名均 400 且返回替代名；记录客户端版本与请求日志 |
| 2 | WO-R04-CLIENTS-EXTERNAL | pim-api #576、Android #94 原生多选、Windows #57 原生多选均已合并 | 补 Windows 真实桌面、Android 实机/OEM 与外部 MCP 验收 | 三端独立多选；空/重复/非法/冲突规则一致；Windows 真实桌面与 Android 实机/OEM 通过；外部 MCP 记录客户端版本与请求日志 |
| 3 | WO-Z02-CROSS-DEVICE | pim-api #572、pim-android #82、pim-windows #50 已合并 | 真实 provider、Hangfire 多进程、浏览器、Android/Windows 换端 | 同一 note/version 在服务端、Android、Windows、Web 显示同一处理状态并可恢复 |
| 4 | WO-H03-LONG-AUDIO | pim-api #583 已合并切片；#612 OPEN（当前 head `f12c4c23`，CI `45857319607` success；旧 `0f367b49`/`45750782446` 仅历史） | 合并 #612 并补真实多模态 provider 验收 | H03-AC10 实现；超限分批、汇总、失败重试和真实 provider 验收通过 |
| 5 | WO-J09-REAL-ACCEPTANCE | pim-api #585 已合并（head `4212668`，merge `65ed0935`）；#590 OPEN（当前 head `0e6262f2`，run `45848909302` success；旧 `3f498b66`/`45822090687`、`790a1a7b`/`45819200983` 仅历史；更早 `f669f9bc`/`45816213564` job success 但 shard-5 `Failed: 1`，为无效证据） | 合并 #590 并补真实 provider、管理员浏览器、真实部署与崩溃恢复验收 | 真实 Token/费用统计和限额阻断；管理员浏览器闭环；真实部署；完整崩溃恢复；记录环境与请求日志 |
| 6 | WO-L05-ANDROID-CALENDAR | pim-android #91 已合并（head `174018ff`，merge `a1b0b7a7`），required CI `45500259546` 成功；#88 仍为 draft/conflicting | 日/周/月原生日历 | 合并后 master CI `45503862102` 完成后，再做真机导航、真实 API/大数据、时区/DST/重复、OEM 与编辑/删除验收 |
| 7 | WO-C04-ANDROID-LIVE | pim-android #89 已合并（head `a0a980c0`，merge `629e4c5`）；required CI `45500141959` 与合并后 CI `45502883654` 成功 | Android 16 实况胶囊与锁屏隐私 | Android 16 QPR1+ 实机胶囊/锁屏/拒绝权限通过；停止/暂停仍绑定原会话 |
| 8 | WO-D08-WINDOWS-DESKTOP | pim-windows #52 已合并 `d120a88` | 物理 Windows 验收鼠标手写 | 真实桌面连续绘制、选择/整组移动、撤销重做、复制粘贴、删除、DPI/多屏通过 |
| 9 | WO-M06-WINDOWS-SHELL | pim-windows #53 已合并（head `4677763`，merge `ae5f61ae`）；#59 已合并（head `c4266cc`，merge `70b735a5`） | 收口 M06 伞项剩余子项 | #59 已移除 daemon MainShellWindow/EmbeddedWebViewHost/WebView2 并排除旧壳载荷；剩余系统通知/深链、本地编辑器/Tauri、独立旧壳/安装工件退役、发布门禁/契约验收、真实桌面与安装升级 |
| 10 | WO-Z01-USER-FACING | pim-api #597 已合并（head `bcee101f`，merge `c47542e1`）；协议例外保留 | 补真实浏览器与 Android/Windows 呈现验收 | 普通用户无数据中心/版本 ID/审计字段；真实冲突仅比较内容；管理员入口保留；真实浏览器与 Android/Windows 呈现通过 |
| 11 | WO-M05-WINDOWS-TODAY | pim-windows #58 已合并（head `911ad809`，merge `af558d03`） | 补真实 Windows 桌面验收 | 真实桌面登录、托盘点击、刷新、新建/完成任务通过；M06 不扩大，Web 兼容入口保留 |
| 12 | WO-Q01-Q07-DECISIONS | 产品裁决 | 解除两个 BLOCKED | Q01 范围与验收补齐；Q07 Conflict 清理语义裁决并落实现 |
| 13 | WO-D04-CROSS-END | pim-android #97 已合并（head `cdbda8f`，merge `c7ff54f`）；pim-api Web #594 已合并（head `d3a55ceb`，merge `1dd3032d`）；Windows D04 未闭合 | 补齐 D04 三端闭环 | Windows D04 实现/验收闭合；Web 保存后继续编辑闭合；Android 实机/OEM 的笔、橡皮、颜色、粗细、撤销通过；Android↔Web 往返保留同一 ink JSON 与样式；真实浏览器/设备/跨端回读与正常/错误/重试/权限/冲突/恢复分支通过 |
| 14 | WO-RELEASE-REAL-PROMOTION | pim-api #601/#603/#604 已合并（#604 head `033f3a5f`，merge `fa60b58e`）；#589 合并后 master CI `45653708869` success，pre-release `api-v26.11.1182` target `05552e84` | 补真实发布提升、并发重跑与生产部署边界 | #604/#589 之后真实 dispatch `release.yml` 的正常 bump 与 `promote_tag` 均通过；`/releases/latest` 收敛；旧 run 重跑不改正式版/`:latest`；生产从 `:latest` 拉取的实际行为有记录 |
| 15 | WO-I03-I04-CLIENTS | pim-api #589 已合并（head `743a77ac`，merge `05552e84`）；pim-android #100 已合并（head `d7fb9052`，merge `b23fbe89`），但 Android #93 契约刷新因 search 返回类型失败；pim-windows #62 仍 OPEN（head `e7be0936`，CI `45746423130` 绿，契约快照陈旧），Windows #60 契约刷新因 `Kind` 夹具失败 | 收口 I03/I04 Android/Windows 客户端与契约 | 合入 #101/#102 的 search 类型适配并让 Android #93 绿；合入 #62 并让 Windows #60 绿；任务/日程建议与确认回执在真实 Android/Windows 和 Web 浏览器通过；重复点击/并发/重启/删除原对象/回执缺失分支通过 |
| 16 | WO-CLIENT-CONTRACT-SYNC | pim-android #93（head `63ce05dd`，CI `45793789400` failure）；pim-windows #60（head `7bf52b7a`，CI `45793795936` failure） | 解除客户端契约 freshness | 先合 #101/#102 修复 search 类型并让 Android #93 绿；先合 #62 修复 `Kind` 夹具并让 Windows #60 绿；两仓 master CI 转绿 |

> 2026-11-26 新增的 #590/#596/#602/#607/#609/#610/#612/#613/#614/#615/#617 等当前 head/CI 以“开放 PR 当前证据”表为准；本表保留仍需真实验收或产品裁决的工单，不把未合并 PR 写成已完成。

## 全量逐项台账（历史/既有验收文本 + 当前证据回填）

列说明：`验收条件` 为确认记录摘要；完整规则见交付包对应记录。**本节的“历史/既有验收文本（基线 2026-11-25，含后续回填）”列保留历史实现/验收描述，不是 2026-11-27 的当前实现；`状态` 列已按 2026-11-27 16:20 CST 六组审计刷新，当前事实与工单以“六组只读审计逐项回填”“开放 PR 当前证据”和“功能项依赖与当前状态”为准。** 旧行中的“待创建”“当前 head 未发现变更”“仍 OPEN”不得再当作当前事实；`证据` 只列当时实际查到的证据，不把 demo、旧 CI 或组件测试写成当前 PASS。S01 是 Release/版本与发布安全补充项，不计入交付包原 160 项。

### A 笔记列表与组织

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| A01 | Android；Windows；Web | 按交付包 A01 的最终确认完成「上课/开会开始时一键新建笔记并开始录音」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓没有一键：先点「新建记录」进编辑页，等本机保存完成后「开始录音」才可点，再点一次并授权麦克风/通知才开录，至少两步；Windows 托盘「开始笔记录音」一下就建笔记并开录；Web 不能录音；当前 head 未发现该编号的完成变更。 | native-note 数据模型、服务器同步、三端列表/编辑 UI | Android/Windows/Web Agent；API/Web 协调 | 待创建 | 交付包 A01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| A02 | Android；Windows；Web | 按交付包 A02 的最终确认完成「笔记列表按时间排列，显示标题、时间、录音时长、处理状态」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 旧源码核对描述仅保留为历史事实。Android `NoteRecordingSummary` 按稳定录音会话身份逐篇累计，去重实时会话与归档，并区分无录音、读取中、读取失败、暂停和录制中；`NoteLibraryScreen` 已接入。Web/API `NativeNoteSummaryDto` 返回创建时间、可空最后编辑时间、逐篇录音摘要及处理摘要；Web `NoteLibraryCard` 展示双时间、录音时长、同步及处理状态，并可展开任务各自时间。Windows `LocalNoteSummary` 保留可空累计录音时长，主列表展示时间、录音与逐篇处理状态。 | native-note summary DTO、Android NoteLibraryScreen、Web NoteLibraryCard、Windows NativeNotesWindow list template | Android/Windows/Web Agent；API/Web 协调 | Android #118、Windows #70、API/Web #625 | A02 确认记录；Android #118 合并 head 的 [run 46939203055](https://github.com/2746267826/pim-android/actions/runs/46939203055) 中 Android build、stable API 34 connected tests 和 CI Gate 通过，PR 映射列出 A02 双时间/排序、累计录音、无录音与读取失败区分、行内状态和读取重试回归。Windows #70 的 [run 46928034688](https://github.com/2746267826/pim-windows/actions/runs/46928034688) 中 app/core tests、Windows build 和 CI Gate 通过，覆盖 A02 双时间、录音时长和逐篇状态。API/Web #625 的 A02 验收映射及 [run 46212733366](https://github.com/2746267826/pim-api/actions/runs/46212733366) 记录 API、Web、Docker 与 CI Gate 通过；当前 API/Web 主干在 [run 50649811603](https://github.com/2746267826/pim-api/actions/runs/50649811603) 的 web-build、Docker build 与 CI Gate 通过。上述 CI 证明相关实现进入可构建与自动化测试路径，不证明三端错误、重试、权限/冲突和恢复流程已作为真实跨端用户流程闭环。 | NOT-VERIFIED | 复核跨端逐篇状态优先级、未知编辑时间与分页一致性；以隔离 API fixture 覆盖错误/重试、权限/冲突及恢复的端到端读回。 |
| A03 | Android | 按交付包 A03 的最终确认完成「安卓笔记页去掉「笔记」「本机·离线记录」等多余文字和提示」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓笔记页右上仍有「本机 · 离线记录」，还有大标题「笔记」和「N 篇记录，保存在这台设备」，下面一条长提示「笔记和原始材料保存在本机……需单独核对 ASR 目标并明确同意」；编辑页还有「· 本机原稿」「正文支持 Markdown · 右下角插入照片与手写」，宽屏侧栏写着已过时的「云端处理尚未接入」；当前 head 未发现该编号的完成变更。 | native-note 数据模型、服务器同步、三端列表/编辑 UI | Android/Windows/Web Agent；API/Web 协调 | 待创建 | 交付包 01-讨论记录/A03-E02-页面清理与上传入口.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| A04 | Android；Windows；Web | 按交付包 A04 的最终确认完成「笔记全文搜索（标题、正文、转写、整理结果）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓只搜本机笔记的标题和正文文字，搜不到转写和整理结果，也不搜云端笔记；Web 只搜标题（输入框就写「搜索标题…」）；Windows 搜标题和正文；服务器笔记列表接口没有搜索参数；当前 head 未发现该编号的完成变更。 | native-note 数据模型、服务器同步、三端列表/编辑 UI | Android/Windows/Web Agent；API/Web 协调 | 待创建 | 交付包 A04 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| A05 | Android；Windows；Web | 按交付包 A05 的最终确认完成「文件夹/分类/标签整理笔记」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：三端都没有文件夹、分类或标签；笔记数据只有 id、标题、版本号、创建时间和正文块，服务器列表只返回 id、标题、当前版本、是否冲突；当前 head 未发现该编号的完成变更。 | native-note 数据模型、服务器同步、三端列表/编辑 UI | Android/Windows/Web Agent；API/Web 协调 | 待创建 | 交付包 A05 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| A06 | Android；Windows；Web | 按交付包 A06 的最终确认完成「置顶、收藏」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：三端都没有置顶或收藏，数据里也没有对应字段（字段情况同 A05）；当前 head 未发现该编号的完成变更。 | native-note 数据模型、服务器同步、三端列表/编辑 UI | Android/Windows/Web Agent；API/Web 协调 | 待创建 | 交付包 A06 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| A07 | Android；Windows；Web | 按交付包 A07 的最终确认完成「删除进回收站，可恢复」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：新笔记在三端都删不掉，更没有回收站：安卓 NoteRepository 只有新建、编辑、导入，没有删除；服务器唯一的 DELETE 只是取消没传完的上传；Windows LocalNoteStore 也没有删除方法（只有旧「快速记录」有软删除，那是另一套系统）；当前 head 未发现该编号的完成变更。 | native-note 数据模型、服务器同步、三端列表/编辑 UI | Android/Windows/Web Agent；API/Web 协调 | 待创建 | 交付包 A07 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| A08 | Android；Windows；Web | 按交付包 A08 的最终确认完成「平板列表+编辑双栏布局」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓 ❌：平板上点笔记仍跳到单独的全屏编辑页，没有列表和编辑并排；宽度 ≥1000dp 时编辑页左边多出的是本篇「材料」侧栏，不是笔记列表。Web 宽度 ≥1280px 时左列表右编辑 ✅；Windows 固定三栏（列表 300 / 编辑 / 云端 340）✅；当前 head 未发现该编号的完成变更。 | native-note 数据模型、服务器同步、三端列表/编辑 UI | Android/Windows/Web Agent；API/Web 协调 | 待创建 | 交付包 A08 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| A09 | Android；Windows；Web | 按交付包 A09 的最终确认完成「批量操作（多选删除、移动）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：三端都不能多选，也没有批量删除、移动（删除和文件夹本身就不存在）；安卓卡片只能单击打开；当前 head 未发现该编号的完成变更。 | native-note 数据模型、服务器同步、三端列表/编辑 UI | Android/Windows/Web Agent；API/Web 协调 | 待创建 | 交付包 A09 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| A10 | Android；Windows；Web | 按交付包 A10 的最终确认完成「列表空状态、加载中、出错时有像样的界面」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓空列表有图标和「从一页空白开始」引导，加载中有进度条，读取失败有红色提示，搜索无结果和单篇损坏也有提示；不足是读取失败只提示「请重新打开页面」，没有重试按钮。Web 有骨架屏、错误提示和带「新建笔记」按钮的空状态；Windows 空库显示空编辑区，出错弹窗；当前 head 未发现该编号的完成变更。 | native-note 数据模型、服务器同步、三端列表/编辑 UI | Android/Windows/Web Agent；API/Web 协调 | 待创建 | 交付包 A10 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |

### B 编辑器

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| B01 | Android；Windows；Web | 按交付包 B01 的最终确认完成「正文是普通 Markdown，自上而下的文档」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓正文是一列自上而下的块：文字用 Markdown 存、Tiptap 富文本编辑，照片和手写按插入位置夹在中间，导出合成一份 document.md；不足是照片/手写把正文切成各自独立编辑的几段，某段含 HTML 或 Markdown 图片语法时退回源码模式，每段上方还有个「Markdown 源码」切换按钮。Web 每段一个纯文本框，照片只追加到末尾；Windows 是一个等宽字体的 Markdown 文本框，照…；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包 01-讨论记录/B01-连续正文与Markdown.md、B01-手写原稿异常.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| B02 | Android；Windows；Web | 按交付包 B02 的最终确认完成「编辑页是记录中最大的页面，正文占主空间」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓编辑是单独的全屏页，没有底部导航，只留顶栏约 72dp 和底部悬浮条约 88dp，中间正文列最宽 760dp；录音控制只是左下一个小胶囊。Windows 编辑区在三栏中间；Web 编辑区约占右侧 2/3；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包无 B02 专属讨论记录，使用 01-讨论记录/README.md 与 00-交付说明/原始输入/PIM功能表.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| B03 | Android；Windows；Web | 按交付包 B03 的最终确认完成「顶部不一直显示「PIM 笔记」」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓编辑页顶栏只有返回、保存状态（如「已保存本机」）、预览、更多和「结束」，没有「PIM 笔记」，页面用无标题栏主题；Web 编辑区标题是「新建笔记」或「继续写这篇笔记」；Windows 窗口标题是「笔记库」，「PIM 笔记」只出现在弹窗标题上；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包无 B03 专属讨论记录，使用 01-讨论记录/README.md 与 00-交付说明/原始输入/PIM功能表.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| B04 | Android；Windows；Web | 按交付包 B04 的最终确认完成「「结束」按钮悬浮在右上角」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓「结束」是顶栏最右侧的圆角带阴影按钮，顶栏固定不随正文滚动，点了先弹「结束这次记录？」确认。Web 没有「结束」，只有「保存笔记」；Windows 是工具栏上的「开始录音 / 停止并保存」；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包无 B04 专属讨论记录，使用 01-讨论记录/README.md 与 00-交付说明/原始输入/PIM功能表.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| B05 | Android；Windows；Web | 按交付包 B05 的最终确认完成「拍照直接插入正文」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓点右下「+」再点「拍照」直接调系统相机，拍完插到光标处（所在段一分为二），取消拍照什么都不插。Web「拍照加入」只能追加到正文末尾；Windows 没有拍照，只能选图片文件；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包无 B05 专属讨论记录，使用 01-讨论记录/README.md 与 00-交付说明/原始输入/PIM功能表.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-B05-B06-MEDIA：Web 光标处插入、Windows 拍照、Android 多选/HEIC；取消不产生材料。 |
| B06 | Android；Windows；Web | 按交付包 B06 的最终确认完成「从相册选图插入」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓「+」再点「从相册选择」插到光标处；但一次只能选 1 张，只收 JPEG/PNG/WebP、单张 ≤32 MB，相机若存成 HEIF/HEIC 会导入失败（需实测 OPPO 相机格式）。Web 可多选但只追加到末尾；Windows 可多选 PNG/JPG，进材料列表；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包无 B06 专属讨论记录，使用 01-讨论记录/README.md 与 00-交付说明/原始输入/PIM功能表.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-B05-B06-MEDIA：三端拍照/相册插入位置正确、取消不产生材料。 |
| B07 | Android；Windows；Web | 图片可看大图、删除、调整并支持复制/剪切/粘贴；图片移动按原决议不验收。 | 历史基线：安卓 ❌：照片块只是一张最高 360dp 的静态图，点了不出大图，不能删，不能缩放或裁剪；笔记数据也没有「删除某一块」的操作，只能靠整篇撤销去掉。Web 只能删本次新加、还没保存的照片，已保存的不能删，也没有大图；Windows 双击用系统看图软件打开，不能删；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包 B07 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 实现大图、已存图片删除/调整与复制/剪切/粘贴；移动不排期。 |
| B08 | Android；Windows；Web | 按交付包 B08 的最终确认完成「常用格式工具栏（标题、列表、待办勾选、加粗、引用）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓光标在文字段里时，键盘上方浮出格式条：加粗、斜体、标题、列表、待办、引用、代码、表格、撤销、重做，直接调 Tiptap 命令，待办能勾选；不足是标题固定二级，没有有序列表，某段退回源码模式时格式条不出现。Web 和 Windows 没有格式工具栏，要手打 Markdown；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包 B08 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-B08-B09-B16-EDITOR：Web/Windows 格式工具栏与 Android 连续整篇编辑。 |
| B09 | Android；Windows；Web | 按交付包 B09 的最终确认完成「撤销/重做」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓有两层：格式条上的撤销/重做管当前这段文字；顶栏「更多」里有「撤销/重做整篇操作」，最多 60 步，1.2 秒内的连续输入算一步，存盘后重启还在；单篇超过 8 MiB 时不提供整篇撤销。Web 和 Windows 只有浏览器或系统文本框自带的 Ctrl+Z；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包 01-讨论记录/B08-B16-编辑器基础能力.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-B08-B09-B16-EDITOR：统一跨材料撤销边界。 |
| B10 | Android；Windows；Web | 按交付包 B10 的最终确认完成「自动保存，崩溃或被杀后不丢字」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓每次改动都立刻在后台写盘（原子写加 fsync），保存由应用级单例负责，页面销毁也不中断；切到后台前先收齐编辑器里的字；编辑器渲染进程崩溃时保留最后收到的原文并要求核对；漏洞是还没上屏的拼音和被杀前最后一瞬的按键可能丢（需实测）。Windows 停顿 700 ms 自动保存；Web ❌，草稿只在页面内存里，刷新或关闭就没了；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包 01-讨论记录/B08-B16-编辑器基础能力.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| B11 | Android；Windows；Web | 按交付包 B11 的最终确认完成「中文输入法输入稳定（不吞字、不跳光标）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：需实测。安卓正文编辑器专门处理了输入法：拼音组字期间不回传，上屏后才同步；原生回写带序号，防止旧内容盖掉正在输入的字；结束或离开前最多等 3 秒让组字完成。自动化测试只模拟了组字，没在 OPPO 真机输入法上验证；标题框是 Compose 文本框，值来自异步状态流，快速输入时有吞字、跳光标的风险；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包 01-讨论记录/B08-B16-编辑器基础能力.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| B12 | Android；Windows；Web | 按交付包 B12 的最终确认完成「记录时不需要联网，离线可用」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓笔记、照片、手写、录音都存在本机私有目录，新建和编辑不需要登录或联网；编辑器页面打包在 APK 里，WebView 禁止联网，CSP 禁止外连。Windows 同样存本机；Web 必须连服务器才能保存；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包 01-讨论记录/B08-B16-编辑器基础能力.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| B13 | Android；Windows；Web | 按交付包 B13 的最终确认完成「处理期间照常编辑，不锁编辑器」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓只在点「结束」做本机定稿那一下锁住编辑（最多等录音停止 10 秒，再写一份材料清单）；之后的材料整理在后台 WorkManager 做，上传、转写、整理都不锁编辑器，可以接着写、接着补录。Web 在「保存笔记」上传期间整页锁定，转写和整理在另一个页面；Windows 上传时不锁；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包 01-讨论记录/B08-B16-编辑器基础能力.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-B13-WEB-UPLOAD：`editable = !busy` 需解除，保存/上传期间可继续编辑。 |
| B14 | Android；Windows；Web | 按交付包 B14 的最终确认完成「软键盘弹出时悬浮条和工具栏不被挡住」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓编辑页用 `adjustResize` 与 `imePadding`，键盘弹出时底部悬浮条上移，格式条位于悬浮条上方；焦点位置换算为原生坐标，被遮挡时自动滚动。现有 Compose 仪器测试覆盖输入法组字提交与结束前保存，也有 `@RequiresDevice` 用例在 IME 可见时检查光标位于正文和工具栏可视区。Android API 34 AVD 稳定通道排除 `@RequiresDevice` 用例，不能作为 OPPO 实机输入法通过证据。当前实现与自动化覆盖：Web [#722](https://github.com/2746267826/pim-api/pull/722) 增加移动端底部操作条、`visualViewport` 偏移与安全区避让；测试用 mock 视口值验证布局视口 800px、可视视口 500px、300px 偏移及焦点滚动，不会唤起真实移动浏览器键盘。Windows [#118](https://github.com/2746267826/pim-windows/pull/118) 更新 `InputPane.OccludedRect` 刷新与停靠遮挡/焦点判断；WPF 回归测试注入遮挡矩形，覆盖键盘保持打开时缩放、`Top == 0`/`Height == 0` 边界及测试状态隔离，不会触发真实系统 `InputPane`。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | Android 现有实现与仪器测试；Web [#722](https://github.com/2746267826/pim-api/pull/722)，head `ecafeec00d9143451366325516f9a288b8a15bb3`，已合并；Windows [#118](https://github.com/2746267826/pim-windows/pull/118)，head `388cfee8382d350cef85af1c4b14415b7424f94b`，已合并 | Web CI run [50498041665](https://github.com/2746267826/pim-api/actions/runs/50498041665)：required `CI Gate`、`web-build`、`build-docker` 成功；`build-api`、`build-mcp`、契约通知及 `release` 按路径跳过；Web 测试只模拟 `visualViewport` 数值与焦点滚动。Windows CI run [50511158866](https://github.com/2746267826/pim-windows/actions/runs/50511158866)：16 项检查通过，含 `build-windows`、`test-client-app`、required `CI Gate`；`release` 跳过；WPF 测试使用注入的遮挡矩形。API 34 AVD 稳定测试不运行 `@RequiresDevice` 用例，现无 OPPO 真机输入法、Windows 10/11 停靠式触控键盘或真实移动浏览器键盘验收记录。 | NOT-VERIFIED | 分别在 OPPO 真机输入法、Windows 10/11 停靠式触控键盘与真实移动浏览器上执行并记录键盘显示/隐藏、光标/工具栏避让、保存和恢复场景；补齐设备型号、系统版本与测试结果后再判定整体验收。 |
| B15 | Android；Windows；Web | 原决议：不做 100 分钟长笔记性能验收；仅登记性能风险。 | 历史基线：需实测。编辑器 README 自己写明「多块性能测试、100/180 分钟录音验收」没做。代码上的风险点：每次正文改动都在主线程把整份撤销历史（最多 60 份快照、约 12 MiB）重新编码一遍来算大小，后台每次再把整篇和整份历史各写盘一遍；JS 端每改一下要把当前段序列化 3 遍；单段超过 8192 像素高后改成框内滚动。中文输入是上屏一次才回传一次，会缓和一些；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包 01-讨论记录/B08-B16-编辑器基础能力.md（B15 明确“用户决定不做此项”）；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | APPROVED-EXCEPTION | 保留范围决议，不排期。 |
| B16 | Android；Windows；Web | 按交付包 B16 的最终确认完成「编辑核心用离线打包的成熟开源编辑器（Tiptap/ProseMirror），不自己造」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓正文用 Tiptap 3.31.3（ProseMirror）加官方 Markdown、待办、表格扩展，构建时用 esbuild 打包进 APK，运行完全离线；源码模式退回成熟的 Markwon。不足是每个文字段各起一个 Tiptap 实例，不是整篇一个编辑器。Web 和 Windows 没用 Tiptap，是普通文本框；当前 head 未发现该编号的完成变更。 | 离线编辑器、Markdown/材料模型、三端编辑壳 | Android/Windows/Web Agent | 待创建 | 交付包 B16 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-B08-B09-B16-EDITOR：Web/Windows 接成熟编辑器核心。 |

### C 录音

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| C01 | Android；Windows（Web 仅查看/回放） | 按交付包 C01 的最终确认完成「手动开始、结束录音」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓编辑页左下角「开始录音」开始；「本篇录音」面板「停止这次录音」、通知「结束录音」、右上角「结束」都能停。Windows 笔记窗口有开始/停止按钮；Web 不能录音。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| C02 | Android；Windows（Web 仅查看/回放） | 按交付包 C02 的最终确认完成「暂停/继续」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | Windows WindowsRecordingService.Pause 停止采集并封口当前内部段，暂停期间按 PCM 样本累计的时长冻结；TryContinue 在原 recordingId 下追加续录。原生笔记窗口和托盘均提供暂停/继续控件。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | pim-windows #68（merged，head f0d101d7659eb926fc8ddc6e877b1498256d46b7） | [#68 exact-head CI run](https://github.com/2746267826/pim-windows/actions/runs/46226928140) 的 test-client-app 211 项通过，required CI Gate 和其余报告检查通过；自动化覆盖窗口累计时长冻结、同一录音身份续接与暂停/恢复状态。未执行真实 Windows GUI、麦克风权限/设备异常或完整用户恢复流程。 | NOT-VERIFIED | 在真实 Windows 桌面验收窗口与托盘暂停/继续、暂停不采集且计时冻结、同一录音续接，以及封口失败和权限/设备恢复路径。 |
| C03 | Android；Windows（Web 仅查看/回放） | 按交付包 C03 的最终确认完成「锁屏、切换应用后继续录音（前台服务）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：录音是 microphone 类型前台服务，从最近任务划掉也不停（stopWithTask=false），录音时持有 CPU 唤醒锁，离开编辑页不停。OPPO/ColorOS 后台会不会杀，需实测。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| C04 | Android；Windows（Web 仅查看/回放） | Android 后台录音持续显示状态；Android 16 支持时显示实况胶囊；锁屏不泄露笔记标题/ID；停止/暂停仍绑定原录音会话。 | Android 8–15 保持低优先级静默常驻通知；PR #89 已合并，Android 16 QPR1+ 且系统允许时增加 promoted ongoing 实况胶囊，锁屏公开版本只显示通用状态、时长和段号，不暴露笔记标题/ID、session ID、token 或 GraphEventId；停止/暂停/结束仍绑定原录音会话。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | pim-android #89（merged，head `a0a980c0`，merge `629e4c5`） | PR #89 最终 head required CI `45500141959` 全绿；合并后 master CI `45502883654` 全绿；JVM/emulator 自动化不证明 Android 16 QPR1+ 实机策略、胶囊视觉、锁屏渲染与通知拒绝权限。 | NOT-VERIFIED | 在 Android 16 QPR1+ 真机验证实况胶囊、锁屏隐私与拒绝权限；自动化 CI 不得写成真机 PASS。 |
| C05 | Android；Windows（Web 仅查看/回放） | 按交付包 C05 的最终确认完成「通知里可暂停/停止」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：通知里有「暂停/继续」和「结束录音」两个按钮，按录音 ID 绑定，旧通知的按钮控制不了后来的录音。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C05 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-C-WIN-REC：Windows 托盘/通知补暂停、继续与结束。 |
| C06 | Android；Windows（Web 仅查看/回放） | 按交付包 C06 的最终确认完成「实时波形，由真实音频驱动」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：波形用麦克风每次读到的真实 PCM 峰值，保留最近 32 个值画 12 根柱（32×20dp），暂停时清空。按线性幅度画，小声说话柱子可能很矮，观感需实测。Windows 只有「实际输入峰值 xx%」文字；Web 无。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C06 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-C-WIN-REC：Windows 补 12 柱真实 PCM 波形。 |
| C07 | Android；Windows（Web 仅查看/回放） | 按交付包 C07 的最终确认完成「录音控制缩小成左下角悬浮条，不占大位置」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：录音时左下角是小胶囊（波形 + 时长 + 段号 + 暂停键），右边是插入按钮，正文底部留 88dp 不被挡；没在录音时同一位置是「开始录音」小胶囊。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C07 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-C-WIN-REC：Windows 录音控制改为左下悬浮布局。 |
| C08 | Android；Windows（Web 仅查看/回放） | 按交付包 C08 的最终确认完成「一篇笔记支持多段录音」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：每次开始都新建一次录音并绑定笔记 ID，「本篇录音」面板按「录音 1、录音 2…」列出，点「结束」时全部录音一起进材料版本。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C08 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-C-WIN-REC：Windows 多段录音需有会话身份与“录音 N”。 |
| C09 | Android；Windows（Web 仅查看/回放） | 按交付包 C09 的最终确认完成「每段录音 3 小时上限」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：每段上限 16000×3×60×60 = 172,800,000 个样本，正好 3 小时，服务端校验同一个数。Windows 一次录音只有一个 WAV，没有 3 小时上限。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C09 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-C-WIN-REC：Windows 分段与 3 小时上限，服务端累计校验。 |
| C10 | Android；Windows（Web 仅查看/回放） | 按交付包 C10 的最终确认完成「到 3 小时自动保存并续下一段」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：满 3 小时时关闭当前 WAV、写清单，段号加 1 后接着录，麦克风不停、不断档；界面写明「单段录音满 3 小时自动接续下一段」。3 小时长录需实测。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C10 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-C-WIN-REC：Windows 自动续段。 |
| C11 | Android；Windows（Web 仅查看/回放） | 按交付包 C11 的最终确认完成「暂停不计入录音时长」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：时长按实际写入的样本数算（样本数×1000/16000）；暂停时停麦、不写样本，所以不计时。面板也写明「暂停时间不计入时长」。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C11 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-C-WIN-REC：Windows 暂停计时冻结。 |
| C12 | Android；Windows（Web 仅查看/回放） | 按交付包 C12 的最终确认完成「每 15 秒一个 WAV 分片（当前 60 秒）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：分片机制有，但常量仍是 16000×60，即 60 秒一片，没改成 15 秒。服务端按样本数切 ASR，每个版本允许 2 万个文件，改成 15 秒不用动服务端。Windows 整次录音一个 WAV，不分片。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C12 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| C13 | Android；Windows（Web 仅查看/回放） | 按交付包 C13 的最终确认完成「被打断（来电、被杀、出错）自动继续录制」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：来电或别的应用抢麦（被系统静音）、权限被收回、空间不足、麦克风 5 秒没数据，都会直接结束并标「已中断」。服务是 START_NOT_STICKY，进程被杀后不会重启；也没有音频焦点和通话状态处理。界面原话「上次录音已中断，没有自动重新开启麦克风」，用户只能手动再点开始，算作新的一次录音。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C13 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| C14 | Android；Windows | 原决议：由 C12 直接采集 Opus/Ogg 取代“结束后 WAV 合成 Opus 再删除”；随 C12 验收。 | 历史基线：三个仓库都没有 OPUS 编码（搜不到 opus、MediaCodec、Concentus、ffmpeg）。点「结束」时每个 60 秒 WAV 原样逐个上传，服务端和云端恢复也只认 .wav。录音 WAV 从不自动删除，材料面板原话「暂无自动清理」。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 01-讨论记录/C12-压缩录音格式与处理链路.md（README 标注“并入 C12，无独立讨论”）；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | APPROVED-EXCEPTION | 保留范围决议，不排期。 |
| C15 | Android；Windows（Web 仅查看/回放） | 按交付包 C15 的最终确认完成「结束后可在同篇继续补录新段」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：「结束」后录音按钮恢复可用，完成页写明「可以继续编辑或补录」；再点「结束」会生成新版本，包含旧录音和新录音。从云端恢复到本机的笔记是例外，见额外发现 4。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 01-讨论记录/C08-一篇笔记支持多段录音.md（README 标注“并入 C08，无独立讨论”）；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| C16 | Android；Windows（Web 仅查看/回放） | 按交付包 C16 的最终确认完成「录音回放：播放/暂停、拖动进度、倍速」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | Web #729 和 Windows #119 提供笔记内播放器与连续分片播放；Android #183 接入样本时间轴和跨块回放。Android PR #183 明确后台/锁屏续播与系统媒体控制尚待实现或验收，C16 的跨平台播放要求尚未齐备。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | [pim-api #729](https://github.com/2746267826/pim-api/pull/729)；[pim-android #183](https://github.com/2746267826/pim-android/pull/183)；[pim-windows #119](https://github.com/2746267826/pim-windows/pull/119) | Web run 50646974150、Android run 50659195426、Windows run 50660690675 的对应 build/test 和 required CI Gate 均通过；Android 后台/锁屏与系统媒体控制仍未完成，且三端真实播放流程未执行。 | FAIL | 补齐 Android 后台/锁屏播放与系统媒体控制，验证录音活动/暂停时播放门禁、可视化进度和倍速，再在真实客户端验收后台与窗口隐藏行为。 |
| C17 | Android；Windows；Web | 按交付包 C17 的最终确认完成「点转写文字跳到对应录音位置」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | Android #183、Web #729 和 Windows #119 均已接入按 RecordingId 与录音内样本位置定位播放，并为无文字片段提供试听入口。自动化 CI 已通过；真实浏览器和设备播放流程未验。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | [pim-api #729](https://github.com/2746267826/pim-api/pull/729)；[pim-android #183](https://github.com/2746267826/pim-android/pull/183)；[pim-windows #119](https://github.com/2746267826/pim-windows/pull/119) | Web run 50646974150、Android run 50659195426、Windows run 50660690675 的播放器相关 build/test 和 required CI Gate 均通过。未执行真实客户端跳播流程。 | NOT-VERIFIED | 在真实 Web、Android、Windows 客户端验证所选 RecordingId、片段起始样本、空转写试听及材料/身份变化时的停止行为。 |
| C18 | Android；Windows（Web 仅查看/回放） | 按交付包 C18 的最终确认完成「首次使用引导麦克风、通知、电池优化白名单权限」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：没有首次引导：第一次点「开始录音」才弹麦克风和通知权限，拒绝后只提示一句，不带去设置页。电池优化豁免只在通用「权限」列表里有一行，录音流程从不提；那个列表里也没有麦克风。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C18 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| C19 | Android；Windows（Web 仅查看/回放） | 按交付包 C19 的最终确认完成「存储空间不足时提前提醒」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：只有硬门槛：剩余不足 64 MiB（约 35 分钟录音）不让开始；录音中每秒检查一次，不足 16 MiB（约 9 分钟）直接中止。没有「还能录多久」的提前提醒，拒绝开始时文案是「本地写入失败…请检查存储空间」，没直说空间不够。点「结束」时还要再复制一份同样大的 WAV，空间不够会准备失败，事先也不提醒。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C19 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| C20 | Android；Windows（Web 仅查看/回放） | 按交付包 C20 的最终确认完成「录音中打时间点标记」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：录音数据结构里没有时间点标记字段，悬浮条和录音面板也没有打标记的按钮。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C20 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| C21 | Android | 原决议：实时转写暂缓；仅保留“本地小模型、不联网、不上传音频”的定义勘误。 | 历史基线：没有实时转写。转写要等上传后由服务端按 60 秒一片逐片做（用户说过不紧急）。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C21 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | APPROVED-EXCEPTION | 保留范围决议，不排期。 |
| C22 | Android；Windows（Web 仅查看/回放） | 按交付包 C22 的最终确认完成「App 被杀/重启后能找回已录内容，并标明中断」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：下次打开笔记时扫描录音文件夹，按 WAV 实际长度修好文件头，标为「已中断」并显示「上次录音已中断，没有自动重新开启麦克风」；已录部分能回放，也能随「结束」提交。文件头和清单每 1 秒落盘一次。缺点是只在这篇笔记里显示，进程被杀后没有通知，列表也不标。需实测。；当前 head 未发现该编号的完成变更。 | Android/Windows 录音服务、Opus/Ogg 编解码、设备权限 | Android/Windows Agent | 待创建 | 交付包 C22 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-C-WIN-REC：Windows 重启扫描/恢复与三端列表中断标识。 |

### D 手写

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| D01 | Android；Windows；Web | 按交付包 D01 的最终确认完成「手写卡片像代码块一样插在正文里」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓：「+ → 手写卡片」在光标处把正文拆开，手写卡片作为一个块插在两段正文之间，和正文同一列上下排（Web 只能追加到全文末尾；Windows 手写进单独的材料列表，上传时排在全部正文之后，不在正文里）；当前 head 未发现该编号的完成变更。 | 笔迹模型、PNG 派生、画布/InkCanvas、离线材料 | Android/Windows/Web Agent | 待创建 | 交付包无 D01 专属讨论记录，使用 01-讨论记录/README.md 与 00-交付说明/原始输入/PIM功能表.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| D02 | Android；Windows；Web | 按交付包 D02 的最终确认完成「右下角拖拽柄调大小，拉多大就是多大」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓：卡片右下角有 48dp 拖拽柄，默认 320×240，宽高跟手指走，宽最大到当前正文列宽（≤760dp）、高最大 4096，缩小时不会裁掉已有笔迹（Web 画布固定 320×240 不能拖；Windows 弹窗画布固定 680×420）；当前 head 未发现该编号的完成变更。 | 笔迹模型、PNG 派生、画布/InkCanvas、离线材料 | Android/Windows/Web Agent | 待创建 | 交付包 D02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| D03 | Android | 按交付包 D03 的最终确认完成「手写随首个安卓可用版一起交付」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：手写 10-26 随原生笔记进主干（提交 ec59b09），笔记页在 release 用的 main 清单和底部导航里，不是 debug 专属（debug 只多一个录音探针页）；最新 release android-v26.11.1169（11-05，APK 15 MB，CI 日志显示带签名密钥构建）包含它；当前 head 未发现该编号的完成变更。 | 笔迹模型、PNG 派生、画布/InkCanvas、离线材料 | Android/Windows/Web Agent | 待创建 | 交付包无 D03 专属讨论记录，使用 01-讨论记录/README.md 与 00-交付说明/原始输入/PIM功能表.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| D04 | Android；Windows；Web | 按交付包 D04 的最终确认完成「笔、橡皮、颜色、粗细、撤销」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | Android #97 已合并（head `cdbda8fb`，merge `c7ff54f7`）：逐笔四色/三档粗细、稳定笔迹 ID、局部/整笔橡皮、按手势撤销、平板默认仅手写笔、设备级画笔偏好、严格 ink-v1 读写。Web #594 已合并（head `d3a55ceb`，merge `1dd3032d`，PR CI `45664309218` success）。Windows D04 缺失；Web 保存后继续编辑未闭合；Android 真机/OEM、Android↔Web 同一 ink JSON 往返、真实浏览器笔/触控与跨端回读 NOT-VERIFIED，D04 不记 PASS。 | 笔迹模型、PNG 派生、画布/InkCanvas、离线材料 | Android/Windows/Web Agent | pim-android #97（merged `c7ff54f7`；head `cdbda8fb`）；pim-api #594（merged `1dd3032d`；head `d3a55ceb`） | #97 required CI `45609248297` success，合并后 master CI `45625276305` success；#594 PR CI `45664309218`：`CI Gate`、`web-build`、`build-api` 6/6、`build-docker` success（`build-mcp`/`release`/契约通知 skipped）；Windows D04、Web 保存后继续编辑、真实设备/浏览器与跨端回读未验。 | FAIL | 闭合 Windows D04；修复 Web 保存后继续编辑；在 Android 实机/OEM 与真实浏览器做同一 ink JSON 往返、真实设备/跨端回读及异常/恢复验收。 |
| D05 | Android；Windows；Web | 按交付包 D05 的最终确认完成「平板手写笔压感、防误触（掌触）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓记录了每个点的压力值，但画线时不用，粗细恒为 2.5，写出来没有轻重；防掌触只有一个手动「仅手写笔」开关，默认关、每张卡单独开、关掉笔记就忘，没有自动掌触识别（需在 OPPO Pad 实测）；Web 同样存压力不用；Windows 用系统 InkCanvas，触控笔压感很可能由系统直接画出；当前 head 未发现该编号的完成变更。 | 笔迹模型、PNG 派生、画布/InkCanvas、离线材料 | Android/Windows/Web Agent | 待创建 | 交付包 D05 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| D06 | Android；Windows；Web | 按交付包 D06 的最终确认完成「保存原始笔迹，可再次编辑」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓每一笔的坐标、压力和卡片尺寸都存在 note.json 里，重开笔记点「书写」可接着写，从云端下载回来的笔记也能编辑；Web 只能编辑本次新加的卡片，已保存的手写锁定；Windows 存 PNG + .ink.json，可「编辑所选笔迹」，但从服务器打开的笔记只读；当前 head 未发现该编号的完成变更。 | 笔迹模型、PNG 派生、画布/InkCanvas、离线材料 | Android/Windows/Web Agent | 待创建 | 交付包无 D06 专属讨论记录，使用 01-讨论记录/README.md 与 00-交付说明/原始输入/PIM功能表.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| D07 | Android；Windows；Web | 按交付包 D07 的最终确认完成「手写部分转成图片交给 AI」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓结束时把每张手写卡渲染成 PNG 随材料上传；服务器整理时把手写图和照片一起按批发给视觉模型（每批 ≤4 张、≤8 MiB），单次整理最多 32 张，超过就出不了「完整」结果；有图时必须选支持视觉的模型；当前 head 未发现该编号的完成变更。 | 笔迹模型、PNG 派生、画布/InkCanvas、离线材料 | Android/Windows/Web Agent | 待创建 | 交付包无 D07 专属讨论记录，使用 01-讨论记录/README.md 与 00-交付说明/原始输入/PIM功能表.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| D08 | Windows | Windows 鼠标可连续绘制、选择/整组移动、撤销重做、复制粘贴、保存重开、删除当前版本手写；只读服务器源不可改。 | PR #52 已合并 `d120a88`，补齐鼠标绘制/选择/整组移动/复制粘贴/成对删除和只读源保护；真实 Windows 桌面流程未验。 | 笔迹模型、PNG 派生、画布/InkCanvas、离线材料 | Windows Agent | pim-windows #52（merged d120a88；head 2d2b49b） | PR #52 head `2d2b49b` CI #45447096520 全绿（core 461/1、app 136/0）；post-merge run #45501052948 成功；真实鼠标/DPI/多屏/托盘未验。 | NOT-VERIFIED | 在物理 Windows 桌面验收连续绘制、选择/整组移动、撤销重做、复制粘贴、删除、DPI、多屏与只读源保护。 |

### E 材料与文件输入

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| E01 | API；Android；Windows；Web | 按交付包 E01 的最终确认完成「附件放进「文件」系统」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：新笔记的照片、手写、录音存在服务器单独的目录（默认 /data/pim/native-notes），完全不经过「文件」模块，在文件页看不到；只有旧「快速记录」的附件走文件模块（存进网盘 /PIM 目录）；当前 head 未发现该编号的完成变更。 | PIM 文件系统、schema-v1 材料包、上传协议 | API/Web + Android/Windows Agent | 待创建 | 交付包 E01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| E02 | API；Android；Windows；Web | 按交付包 E02 的最终确认完成「材料上传列表默认收起隐藏」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓笔记库首页只要有上传任务，就在搜索框下直接展开「材料上传」，默认露出 3 张卡片（版本号、服务器地址、KiB 进度），超过 3 张才折叠剩下的，没有默认收起；「只露 3 张」从 10-28 首版就这样，不是按这条改的；当前 head 未发现该编号的完成变更。 | PIM 文件系统、schema-v1 材料包、上传协议 | API/Web + Android/Windows Agent | 待创建 | 交付包 E02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| E03 | API；Android；Windows；Web | 原决议：不做通用 PDF/文档附件；笔记仅保留 Markdown、照片、手写和录音。 | 历史基线：三端都只能插照片和手写（Windows 另可加 WAV），不能插 PDF 或其他文档：安卓「+」菜单只有拍照、相册、手写，Web 只收 jpg/png/webp，服务器遇到其他内容块直接拒收（「未知内容块不能被视为完整材料」）；当前 head 未发现该编号的完成变更。 | PIM 文件系统、schema-v1 材料包、上传协议 | API/Web + Android/Windows Agent | 待创建 | 交付包 E03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | APPROVED-EXCEPTION | 保留范围决议，不排期。 |

### F 上传与同步

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| F01 | API；Android；Windows；Web | 按交付包 F01 的最终确认完成「结束后整篇笔记和录音上传云端」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓点「结束」固定一个版本，含 note.json、document.md、照片原图、手写 PNG 和全部录音 WAV 分片，可整包上传到服务器；默认要在「材料版本」里勾选同意再加入队列；Windows 点「上传当前版本」整包上传；Web 没有录音，保存即写到服务器；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 F01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-F01-F02-ONLINE-MEMBERS：在线成员同步、封口 Ogg 自动上传，依赖 C12。 |
| F02 | API；Android；Windows；Web | 按交付包 F02 的最终确认完成「结束后自动上传，进入上传队列」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓有后台上传队列和「持续授权」，开了之后「结束」会自动排队上传；但默认关闭，开关藏在笔记库底部折叠的「高级同步设置」里；没开时「结束」只提示「完整材料已保存在本机；未自动上传」；Windows 没有自动上传，只能手动点；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 F02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| F03 | API；Android；Windows；Web | 按交付包 F03 的最终确认完成「确认上传成功后变成纯云端（本机清理）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：上传成功后只把任务标为「服务器已接收完整材料」，本机笔记、照片、WAV 全部留着；代码里没有上传后清理本机的逻辑（连删除笔记都没有），材料版本页直接写着「暂无自动清理」；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 F03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| F04 | API；Android；Windows；Web | 按交付包 F04 的最终确认完成「没网显示「已保存，待上传」，有网自动续传」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：开了持续授权时，没网任务显示「等待网络上传」，任务带「需联网」条件，联网后系统自动续传；没开授权就不进队列；服务器连不上（有网但 VPN 没开等）时从 15 秒起指数退避，连续失败 9 次（约 1 小时）就转成「上传未完成」，之后重启 App 也不再自动重试，要手动点「核对此版本并继续」；编辑页标题下只有「材料已备好 · 未上传」，传完也不变；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 F04 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| F05 | API；Android；Windows；Web | 按交付包 F05 的最终确认完成「大文件分片、断点续传」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：服务器按 1 MiB 分块收，单版本上限 4 GiB、每账号 20 GiB，未完成的上传保留 168 小时；安卓每传完一块就落盘记进度，续传时先问服务器已收到哪些块再补剩下的，每轮最多 32 块或 120 秒后自动接着排队；Web 和 Windows 同样跳过已收到的块（Windows 要手动再点一次）；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 F05 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| F06 | API；Android；Windows；Web | 按交付包 F06 的最终确认完成「上传、转写、整理三个状态分开显示」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Web 处理页把「转写」「整理」分成两步分别显示进度；安卓三件事散在三处：上传在笔记库和材料版本，转写在笔记库「更多功能 → 逐段转写任务」，整理只能从转写任务详情进；笔记列表和编辑页都看不到某篇的转写/整理状态；编辑页标题下的状态从不读上传结果，传完仍显示「材料已备好 · 未上传」；平板宽屏侧栏还写死「云端处理尚未接入」；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 01-讨论记录/F06-上传转写整理状态.md、F06-状态分开显示.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| F07 | API；Android；Windows；Web | 按交付包 F07 的最终确认完成「不用等上传完就能离开」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓材料准备和上传都交给系统后台任务（WorkManager），离开编辑页或退出 App 都继续，完成面板也写了「你可以离开页面」；Windows 上传要在笔记窗口里等它跑完；Web 在页面内上传，离开即中止；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 F07 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-F07-BACKGROUND-UPLOAD：Windows/Web 后台上传与退出续传。 |
| F08 | API；Android；Windows；Web | 按交付包 F08 的最终确认完成「其他设备（平板、电脑、Web）打开同一篇笔记」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Web 能列出并打开所有云端笔记，可续写正文、追加照片和手写，但没有录音播放；安卓/平板在笔记库「云端笔记」点开会下载到本机，正文、照片、手写可用，录音只放进只读归档，不能播放也不能编辑；单篇总量超过 192 MiB（约 105 分钟 16kHz WAV）安卓直接拒绝恢复，一节 100 分钟的课（约 183 MiB）加几张照片就会超；Windows 从服务器打开的笔记标题、正文、照片、手写、录音全部只读；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 F08 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| F09 | API；Android；Windows；Web | 按交付包 F09 的最终确认完成「多端冲突先保留两份，不默认覆盖」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：服务器在提交时比较「基于哪一版」和当前版，不一致就标成「冲突候选」，两份都留，不覆盖；Web 和 Windows 有「设为当前版本」可以选；安卓只显示一句「冲突比较与选择尚未开放」，没有入口；安卓从云端恢复的笔记不记来源版本号，编辑后再上传必然算冲突，而且新版本很可能不带原录音（需实测）；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 F09 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| F10 | API；Android；Windows；Web | 按交付包 F10 的最终确认完成「仅 Wi‑Fi 上传选项 / 流量提醒」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：没有「仅 Wi‑Fi 上传」开关，也没有流量提醒；上传任务只要求「有网络」，流量下照传；录音是未压缩 WAV，每分钟约 1.83 MiB，一节 100 分钟的课约 183 MiB 全走流量；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 01-讨论记录/F10-网络可用时上传与流量提示.md、F10-非计量网络方案-已被替代.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | WO-F10-NETWORK-COPY：用户已确认不做 Wi‑Fi-only，补自动 Ogg 队列与信息性流量估算。 |
| F11 | API；Android；Windows；Web | 按交付包 F11 的最终确认完成「上传失败显示原因并可重试」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓按失败类型显示中文原因（登录失效、服务器容量满、版本冲突、服务器要求等待、网络未确认），并有「核对此版本并继续」重试按钮，网络类失败自动重试；不过原因只在笔记库和材料版本面板里看得到，没有系统通知，编辑页仍只写「未上传」；Windows 弹窗显示异常原文，再点上传即重试；Web 提示「可在本页重试」；当前 head 未发现该编号的完成变更。 | 逐项/逐分块回执、持久队列、断点续传、服务器版本 | API/Web + Android/Windows Agent | 待创建 | 交付包 F11 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |

### G ASR 与转写

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| G01 | API；Web；Android；Windows | 按交付包 G01 的最终确认完成「服务器收到录音后交给 ASR 处理」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：服务器转写链路是通的，但上传完不会自动开始：要客户端手动点「逐段转写」、选目标、勾同意才跑。按「上传后全由 API 负责」的设计，应改为 API 收齐材料后自动排队转写，客户端只显示进度；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | WO-G01-AUTO-PROCESSING-E2E：master 已有自动触发/补偿；没有原始音频白名单时，含录音仍等 ASR；补真实 provider、Hangfire 与客户端状态闭环。 |
| G02 | API；Web；Android；Windows | 按交付包 G02 的最终确认完成「每段录音的转写可以单独查看」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | Web #725/#729 按 recordingId 归组分页片段并呈现连续正文；Android #183 按固定材料录音顺序呈现转写，兼容旧任务映射；Windows #119 提供按录音连续正文、片段状态和失败原因。三端 CI 通过；真实浏览器和设备流程未验。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | [pim-api #725](https://github.com/2746267826/pim-api/pull/725)；[pim-api #729](https://github.com/2746267826/pim-api/pull/729)；[pim-android #183](https://github.com/2746267826/pim-android/pull/183)；[pim-windows #119](https://github.com/2746267826/pim-windows/pull/119) | Web runs 50528125960、50646974150，Android run 50659195426，Windows run 50660690675 的对应 build/test 和 required CI Gate 均通过。未执行真实浏览器、Android 或 Windows 用户流程。 | NOT-VERIFIED | 在三端真实客户端验收录音级连续阅读、跨页/旧映射、片段边界与状态、失败原因及只重试所选失败片。 |
| G03 | API；Web；Android；Windows | 按交付包 G03 的最终确认完成「ASR 厂商做成可添加的预设模板，先放 mimo」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：后端有 IAiAsrPreset 策略接口和注册表，内置两个预设：「MiMo 语音识别」mimo-asr（模型 mimo-v2.5-asr，wav/mp3，单片≤4 MiB）和「MiMo 多模态」mimo-multimodal（v2.6-flash/pro，5 种格式，≤50 MiB）；Web「添加 ASR 配置」选预设后自动带出地址和模型；加新厂商要写一个 C# 预设类并在 DI 注册一行，界面上不能新建模板。；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| G04 | API；Web；Android；Windows | 按交付包 G04 的最终确认完成「mimo 批量推理 provider（#516）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：后端和 Web 设置都写了，但开关 AllowUnverifiedAudioBatch 默认 false，仓库配置都没打开，提交一律被拒（40901）；Web 发起后被拒的任务会一直挂在排队里。客户端不需要接 Batch，由 API 按配置选用；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G04 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| G05 | API；Web；Android；Windows | 按交付包 G05 的最终确认完成「Web 端能配置 ASR」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Web「AI 设置 → ASR 配置」可以添加、编辑 ASR 配置（预设、地址、模型、Key、超时、输出上限、提示词、Batch 地址），能开全局开关、选默认转写模型，下面还有执行位置（本机/云端）、Batch 监控和本机节点列表；安卓只读取 Web 配好的目标列表。；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G05 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| G06 | API；Web；Android；Windows | 按交付包 G06 的最终确认完成「云端转写/处理并发进行，每个 provider 可设并发数」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：同一篇笔记的片段严格一片接一片地跑（每个任务一把文件锁，每次只取第一个排队片，100 分钟课堂约 100 次串行调用），AI 整理也是同样的串行；系统里只有全进程写死的闸门：ASR 同时最多 2 个、所有 AI 调用同时最多 4 个，模型配置表和 Web 编辑器都没有「并发数」字段，Windows 本机节点设置里也没有。；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G06 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| G07 | API；Web；Android；Windows | 按交付包 G07 的最终确认完成「单独重新转写某一片段」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：只能重跑失败、未知或被阻止的片，服务器明确拒绝重跑「成功」片（单片最多 10 次）；一片已经转出来但内容不对时，只能整篇新建重处理任务全部重转，这个入口只在 Web「高级选项：重处理与历史」里，安卓连整篇重处理都没有。；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G07 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| G08 | API；Web；Android；Windows | 按交付包 G08 的最终确认完成「把片段标为无内容（课间），直接丢弃其结果」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：三个仓库都搜不到「标为无内容、丢弃结果」的字段、接口或按钮；静音片反而会被当成「空结果」处理：新流水线会把它对半切开重试，单片最多调 31 次，最后仍判失败并停掉整个任务，而 AI 整理要求每一片都成功且有字，安卓也要求每片有字才显示「生成完整记录与独立分析」，所以课间静音可能直接卡住整理（MiMo 对静音到底返回什么需实测）。；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G08 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| G09 | API；Web；Android；Windows | 按交付包 G09 的最终确认完成「转写带时间戳」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：界面只有片级时间（Web 每片标「第 N 片 · 3:00–4:00」，安卓标「录音内/全篇」时偏，并注明「不代表模型逐字时间戳」）；句级时间只靠 MiMo 多模态的提示词要求输出「起始秒-结束秒；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G09 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| G10 | API；Web；Android；Windows | 按交付包 G10 的最终确认完成「区分说话人」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：没有真正的说话人分离，只是多模态提示词让模型输出「说话人: 文本」，服务器再解析出说话人字段；每 60 秒一片各自独立识别，「说话人1」跨片不保证是同一个人；mimo-asr 预设没有说话人；也没有给说话人改名或合并的界面（效果需实测）。；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G10 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| G11 | API；Web；Android；Windows | 按交付包 G11 的最终确认完成「失败只重试失败的那段」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：恢复接口只收用户选中的失败片序号，成功片不会重发；Web 每片可勾「选择恢复该片」，安卓有「选择失败片恢复」，自动对半切重试会保留已经成功的子片，Batch 也有「只重提失败或缺失项」；但新流水线里任何一片失败都会停掉后面所有片，必须手动恢复才继续（见额外发现 2）。；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G11 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| G12 | API；Web；Android；Windows | 按交付包 G12 的最终确认完成「手动修改转写文字」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：转写接口只有开始、列表、查看、分片、停止、重试，没有修改转写文字的接口；Web 用只读的 pre、安卓用只读文本显示，用户改不了（能手改的是后面 AI 整理生成的结果，不是转写稿）。；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G12 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| G13 | API；Web；Android；Windows | 按交付包 G13 的最终确认完成「长录音按厂商限制自动切分，用户仍看到原来的段」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：服务器会自动切片：每片不超过 60 秒（实际由安卓每 60 秒一个 WAV 决定，服务器读片上限也是 60 秒），遇到截断、重复或空结果再对半切，最多 6 层、31 次调用，切完拼回一片；安卓按「录音 N」分组，但组内仍是一张张 60 秒内部片，Web 不分组只按片号平铺，用户看不到「一段录音一份完整转写」。；当前 head 未发现该编号的完成变更。 | ASR provider、服务端任务编排、转写/时间轴 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 G13 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |

### H 多模态整理

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| H01 | API；Web；Android；Windows | 按交付包 H01 的最终确认完成「输出一份完整记录 + 一份分析」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：后端会生成完整记录 + 独立分析两份，但不会在转写完成后自动开始，要在客户端手动发起（安卓入口藏在转写任务详情里，有空片就不出现）。按设计应由 API 转写完自动整理，客户端只呈现；当前 head 未发现该编号的完成变更。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 H01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | WO-H01-AUTO-DERIVED-E2E：master 已有自动整理入口；没有原始音频白名单时，有录音仍先等 ASR；补真实模型、自动完成与结果可见性。 |
| H02 | API；Web；Android；Windows | 按交付包 H02 的最终确认完成「参考 OPPO「笔记速览图」做可视化速览」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：没有速览图、思维导图或任何可视化。两份结果都是纯 Markdown 文字，提示词没要求出图；三个仓库搜「速览/思维导图/mindmap」无相关实现。；当前 head 未发现该编号的完成变更。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 01-讨论记录/H02-笔记概览.md、H02-I01-I04-结构化产出与推荐事项.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| H03 | API；Web；Android；Windows | 固定材料原始录音可进入整理上下文；长音频按确认规则自动分批并汇总；默认模型不支持音频时保留 ASR 等待/阻断。 | PR #583 已合并最小切片 `103b6d89`；#612 当前 head `f12c4c23` 已实现长音频自动分批、总预算/批数/并发上限、失败批次恢复与汇总不重放音频；PR OPEN，真实多模态 provider、Hangfire 多进程、真实 PostgreSQL 行锁竞争、三端真机 NOT-VERIFIED。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | pim-api #583（merged `103b6d89`）；#612（open；head `f12c4c23`） | #612 当前 run `45857319607` success：`CI Gate`、`build-api`、6 个 test shard、`web-build`、`build-docker` success；6 shard 原始日志合计 `Passed 6924 / Failed 0 / Skipped 103`；旧 head `0f367b49`/`45750782446` 仅历史；真实 provider/Hangfire/真机未验。 | FAIL | 合并 #612；用真实多模态 provider 验证分批/汇总/失败恢复，并记录 Hangfire 多实例与三端真机环境。 |
| H04 | API；Web；Android；Windows | 按交付包 H04 的最终确认完成「手动笔记、照片、手写图片一起参与分析」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：正文、照片、手写预览图都参与：图片先按批交给视觉模型提取文字，再并入记录和分析，所选模型必须带视觉能力。限制很硬：只收 PNG/JPEG，单张 ≤4 MiB，每批 ≤4 张且 ≤8 MiB，总共 ≤32 张、≤8 批。安卓照片原样保存（允许 WebP、最大 32 MiB、不压缩），只要一张不合规，整个整理任务在创建时就被阻断，不会跳过该图。大照片是否常超 4 MiB 需实测。；当前 head 未发现该编号的完成变更。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 H04 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| H05 | API；Web；Android；Windows | 按交付包 H05 的最终确认完成「整理时同时生成标题，自动填到笔记标题」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：整理不生成标题，也不会自动填到笔记标题。两份提示词只要求输出记录/分析 Markdown，笔记标题只被读进来当输入；标题唯一的写入点是编辑器里手动输入，新笔记默认「未命名记录」，安卓打开整理时传入的标题是空字符串。；当前 head 未发现该编号的完成变更。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 H05 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| H06 | API；Web；Android；Windows | 按交付包 H06 的最终确认完成「完整记录和分析可手动修改，再次生成不覆盖改过的内容」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：三端都能手动改两份结果并保存为「人工修订」，也都有「设为当前版本」。重新生成只追加新候选，不动当前选用版本，改过的内容不会被覆盖。小缺口：模型第一次的结果不会自动成为当前版本，要先手动选一次才能改。；当前 head 未发现该编号的完成变更。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 H06 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| H07 | API；Web；Android；Windows | 按交付包 H07 的最终确认完成「补写后点「更新整理」，不每改一个字就调 AI」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：改字不会调 AI，每次调用都要手动确认和同意费用。但没有「更新整理」：安卓「重新生成」固定沿用旧材料版本和旧转写，补写的内容进不去。要纳入补写，得先点「结束」冻结新版本、上传、整篇重跑 ASR，再从新的转写任务进入整理。；当前 head 未发现该编号的完成变更。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 H07 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| H08 | API；Web；Android；Windows | 按交付包 H08 的最终确认完成「整理进度显示，完成后推送通知」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Web 有进度（阶段、ASR 片数、图片数），运行中每 5 秒自动刷新；安卓卡片显示阶段，代码里没找到自动轮询，大概率要手动刷新（需实测）。三端都没有整理完成推送；安卓通知代码只在 recording/location/keepalive/daemon 目录，notes/ 下没有。；当前 head 未发现该编号的完成变更。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 H08 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| H09 | API；Web；Android；Windows | 按交付包 H09 的最终确认完成「课堂/会议等不同整理模板」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：没有模板。整理只有一套写死的提示词（措辞是「教材笔记」），请求里也没有模板参数，课堂和会议走同一套。；当前 head 未发现该编号的完成变更。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 H09 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| H10 | API；Web；Android；Windows | 按交付包 H10 的最终确认完成「导出、分享整理结果（图片/PDF/Markdown）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：三端都没有整理结果的导出、分享或复制按钮。安卓「导出」只导出笔记文档包和原始材料包；Windows「导出固定版本」也是材料，不是整理结果。；当前 head 未发现该编号的完成变更。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 H10 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| H11 | API；Web；Android；Windows | 按交付包 H11 的最终确认完成「再次整理用全部录音和最新正文，不只分析新增部分」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：后端每次用所选材料版本的全部录音转写、全文和全部图片重新整理，不只看新增部分，这点对。但转写和材料版本绑定、不能跨版本复用，每次带新内容重整都要整篇重新转写，100 分钟的课每次付全额 ASR；安卓「重新生成」又只用旧版本。；当前 head 未发现该编号的完成变更。 | 多模态 provider、固定材料快照、整理/建议 DTO | API/Web + Android/Windows Agent | 待创建 | 交付包 H11 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |

### I 任务与日程建议

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| I01 | API；Web；Android；Windows | 按交付包 I01 的最终确认完成「AI 从笔记提取待办」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓/Web/Windows 都能在整理结果上点「从此版本提取任务建议」，AI 最多给 10 条（标题、说明、优先级 1/5/9、截止时间）。来源是整理后的记录/分析，不是原始笔记；每次需手动确认费用，单次上限 18 万字符。；当前 head 未发现该编号的完成变更。 | 整理建议、任务/日程创建、幂等身份 | API/Web + Android/Windows Agent | 待创建 | 交付包 I01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-I01-INLINE-SUGGESTION：按 H02 将推荐事项并入多模态总结推荐卡，移除独立文本模型调用。 |
| I02 | API；Web；Android；Windows | 按交付包 I02 的最终确认完成「待办可修改后一键加入「任务」」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：三端都能改标题、说明、优先级、截止时间，点「确认创建」直接在任务模块建任务（来源标记 note-task-suggestion）。安卓改过后要先「保存到服务器」再确认，实际 2-3 步；安卓界面不能选任务本/日历。；当前 head 未发现该编号的完成变更。 | 整理建议、任务/日程创建、幂等身份 | API/Web + Android/Windows Agent | 待创建 | 交付包 01-讨论记录/H02-I01-I04-结构化产出与推荐事项.md；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| I03 | API；Web；Android；Windows | 按交付包 I03 的最终确认完成「提取日程，加入日历」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | pim-api #589 已合并（head `743a77ac`，merge `05552e84`）：API/Web 支持 Event 建议提取、`start`/`end`/`timeZoneId`、默认日历解析、确认回执 `eventId` 与已确认重放。Android #100 已合并（head `d7fb9052`，merge `b23fbe89`，PR CI `45664901880` success）；但 Android master CI `45671814150` 因契约 freshness 红，#93 契约刷新又因 search 返回类型失败。Windows #62 仍 OPEN（head `e7be0936`，CI `45746423130` success，契约仍为 `1dd3032`）。真实浏览器/Android/Windows 三端闭环 NOT-VERIFIED。 | 整理建议、任务/日程创建、幂等身份 | API/Web + Android/Windows Agent | pim-api #589（merged `05552e84`；head `743a77ac`）；pim-android #100（merged `b23fbe89`；head `d7fb9052`）；pim-windows #62（open；head `e7be0936`） | 需求记录见交付包 01-讨论记录/H02-I01-I04-结构化产出与推荐事项.md；#589 PR CI `45640493402` success，合并后 master `45653708869` success；#100 PR CI `45664901880` success，合并后 master `45671814150` failure（contract freshness）；#62 CI `45746423130` success 但契约陈旧；Android #93/Windows #60 契约刷新分别因 search 类型/`Kind` 夹具失败。 | FAIL | 先合 #101/#102 并让 Android #93 绿；合 #62 并让 Windows #60 绿；再做三端真实用户流程与异常/恢复验收。 |
| I04 | API；Web；Android；Windows | 按交付包 I04 的最终确认完成「重复点击不重复创建」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | pim-api #589 已合并：API/Web 覆盖同版本重复提取去重、提取/确认/编辑/放弃共用 noteId 锁、已确认重放、replacement 指纹与确认失败回滚。Android #100 已合并（head `d7fb9052`，merge `b23fbe89`，PR CI `45664901880` success）；Android master 契约 freshness 仍红，#93 未绿。Windows #62 仍 OPEN（head `e7be0936`，CI `45746423130` success，契约陈旧）。跨端 DTO 兼容、真实浏览器与设备闭环 NOT-VERIFIED。 | 整理建议、任务/日程创建、幂等身份 | API/Web + Android/Windows Agent | pim-api #589（merged `05552e84`；head `743a77ac`）；pim-android #100（merged `b23fbe89`；head `d7fb9052`）；pim-windows #62（open；head `e7be0936`） | #589 PR CI `45640493402` shard-5 `957 passed/74 skipped/0 failed`，合并后 master `45653708869` success；#100 PR CI `45664901880` success，合并后 master `45671814150` failure；#62 CI `45746423130` success 但契约仍 `1dd3032`。 | FAIL | 合 #101/#102 并让 Android #93 绿；合 #62 并让 Windows #60 绿；再验证重复点击、并发、重启、删除原对象和回执缺失分支。 |

### J AI 配置与调用

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| J01 | API；Web | 按交付包 J01 的最终确认完成「不自己写调用协议，用成熟开源组件（MEAI + OpenAI .NET SDK）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：文字、图片调用和「MiMo 语音识别」预设走 MEAI + OpenAI .NET SDK（Microsoft.Extensions.AI.OpenAI 10.6.0）；但长录音推荐用的「MiMo 多模态」预设（mimo-v2.6-flash，单段上限 50 MiB，SDK 那条只有 4 MiB）和 MiMo Batch 批量转写都是自己拼 JSON、自己发 HTTP，分别直连 chat/completions、/…；当前 head 未发现该编号的完成变更。 | AI 模型/连接配置、provider 调用、审计与统计 | API/Web Agent | 待创建 | 交付包 J01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| J02 | API；Web | 按交付包 J02 的最终确认完成「按类型设置模型（文本、视觉、ASR）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Web「AI 设置」可分别选默认文本、视觉、语音转写模型；ASR 另有独立配置页和厂商预设；每个模型配置自己声明能力，最多存 64 个。只有 Web 管理员能设，安卓/Windows 没有这个设置；当前 head 未发现该编号的完成变更。 | AI 模型/连接配置、provider 调用、审计与统计 | API/Web Agent | 待创建 | 交付包 J02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| J03 | API；Web | 按交付包 J03 的最终确认完成「调用记录保留实际提示词和回复」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：文字、图片、实时转写每次调用都写一条记录，存实际发出的请求体和服务商原始回复（回复超过 4 MiB 记为失败，不悄悄截断）；Web「调用记录」详情能看到「实际请求消息／上下文」和「实际回复」，密钥会被遮盖。缺口：MiMo Batch 批量转写不写这张记录表；当前 head 未发现该编号的完成变更。 | AI 模型/连接配置、provider 调用、审计与统计 | API/Web Agent | 待创建 | 交付包 J03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-J03-BATCH-AUDIT：Batch 逐项/原始响应、控制请求、保留期与脱敏。 |
| J04 | API；Web | 按交付包 J04 的最终确认完成「调用统计（次数、成功率、耗时、Token）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Web「统计」页显示记录数、成功率、输入/输出/总 Token、平均耗时，并按模型分组。不足：页面只看全部历史（后端支持起止时间，前端没传），Batch 转写不计入；当前 head 未发现该编号的完成变更。 | AI 模型/连接配置、provider 调用、审计与统计 | API/Web Agent | 待创建 | 交付包 J04 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-J04-USAGE-STATS：时间筛选、Batch 逐项、分类成功率/分阶段耗时、多币种与未知覆盖。 |
| J05 | API；Web | 按交付包 J05 的最终确认完成「稳定后移除 LiteLLM」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：没移除干净。新功能（笔记整理、提取待办、转写）已不走 LiteLLM，正式部署 compose 也不再起 LiteLLM 容器；但开发 compose 仍启动 litellm 容器和建库容器，pim-api 启动依赖它；旧 AI 网关仍在代码里注册，默认地址 http://litellm:4000、默认模型 pim-default；Web 工作台「AI 智能排程建议·一键生成」和 /api/v1/ai/test 仍…；当前 head 未发现该编号的完成变更。 | AI 模型/连接配置、provider 调用、审计与统计 | API/Web Agent | 待创建 | 交付包 J05 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| J06 | API；Web | 按交付包 J06 的最终确认完成「每种用途选默认模型」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：只能按「文本/视觉/语音转写」三类各选一个默认，不能按用途（整理、标题、待办、排程）分别选。更大的问题：笔记整理在 Web 和安卓都不用这个默认，每次都要从列表手动选「生成目标」，不选就点不了开始；转写另有一套默认路由（cloudModelId）；提取待办强制用默认文本模型；日历排程仍用 LiteLLM 的环境变量；当前 head 未发现该编号的完成变更。 | AI 模型/连接配置、provider 调用、审计与统计 | API/Web Agent | 待创建 | 交付包 J06 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| J07 | API；Web | 按交付包 J07 的最终确认完成「API Key 安全保存，界面不回显明文」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：API Key 用 ASP.NET DataProtection 加密后存库；接口只返回「是否已保存」，不返回密钥；Web 用密码框输入，保存后不回显；改了 API 地址必须重填 Key，地址里也不许夹带 Key；调用记录里出现的 Key 会被遮盖；设置接口只有管理员能用；当前 head 未发现该编号的完成变更。 | AI 模型/连接配置、provider 调用、审计与统计 | API/Web Agent | 待创建 | 交付包 J07 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-J07-SECRET-BOUNDARY：Batch 地址/凭据、ASR 原文、异常与远端 HTTP 统一收口。 |
| J08 | API；Web | 按交付包 J08 的最终确认完成「「测试连接」按钮」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：AI 模型没有「测试连接」按钮。后端的 /api/v1/ai/test 和 /api/v1/ai/health-check 只测旧 LiteLLM 那条路，Web 也没调用；新加的模型只能在「文字调用」或「音频转写」面板手动发一次真实调用来验证，可能产生费用。Web 上唯一的「测试连接」是服务器地址的；当前 head 未发现该编号的完成变更。 | AI 模型/连接配置、provider 调用、审计与统计 | API/Web Agent | 待创建 | 交付包 J08 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| J09 | API；Web | 按 AI 服务连接累计 Token/费用；日/月周期、提醒阈值、管理员已读、超限/未知用量阻断（费用上限当前不可用）；Batch/实时调用纳入同一连接租约、provider 标记与审计；终态 Batch 审计写入失败最终收敛；真实 PostgreSQL 与 provider 验证。 | PR #585 已合并（head `4212668`，merge `65ed0935`）：连接级 Token 用量累计与日/月周期门禁、连接时区、提醒阈值、管理员已读、超限/未知用量阻断；文字、视觉、同步/URL ASR 与异步 ASR 共用租约，迁移回填连接与请求日志，Web 增加连接管理/用量/提醒，模型编辑器可绑定连接。#590 补收口仍 OPEN，当前 head `0e6262f2`（旧 `3f498b66` 仅追加台账文档，已作历史）：Batch 提交纳入 `AiTextCallGate`/`AiUsageLimitService`/`AiProviderAttemptMarker`/`ai_request_logs`，终态按条目 usage 汇总 Token；终态 job 的 audit 写入失败由 `NoteAsrBatchPollJob` 有界后台扫描重投影，修复窗口按 `usage_limit_unknown` fail-closed，收敛后按真实 Token 判定 `usage_limit_reached`；费用上限因无可信 `EstimatedCost`/`Currency` 来源降级为不可用（保存返回 40001，历史费用仅展示）；旧 `AiGateway`/`PlanningModelService`（LiteLLM 环境链路）明确不在 J09 范围，归 J05 退场。 | AI 模型/连接配置、provider 调用、审计与统计 | API/Web Agent | pim-api #585 已合并；#590 open（head `0e6262f2`） | #585 required CI run `45503982162`：`CI Gate`、`build-api`、`web-build`、`build-docker` 成功（`build-api` 在真实 PostgreSQL service container 执行迁移全链路）。#590 当前 head `0e6262f2` run `45848909302` success：`CI Gate`、`build-api`、6 个 API shard、`web-build`、`build-docker` success（`build-mcp`/契约通知/`release` skipped）；6 个 shard 原始日志逐一核对为 `Failed: 0`，合计 `Passed: 6943, Skipped: 29`。旧 head `3f498b66`/`45822090687`、`790a1a7b`/`45819200983` 仅作历史。更早 head `f669f9bc` run `45816213564` 虽然 job 显示 success，但 shard-5 原始日志为 `Failed: 1, Passed: 1084, Skipped: 0`（`tee` 掩盖），为无效证据，不得写成 CI success。`Audit_write_failure_after_terminal_import_is_repaired_and_fails_closed` 用真实 PostgreSQL 触发器验证 audit 写入失败后先 `usage_limit_unknown`、后台零 provider 请求收敛 24 Token、TokenLimit=10 后 `usage_limit_reached`；`TryBegin_TerminalBatchJobWithRunningAuditFailsClosed` 覆盖 running audit 缺 Token 的 fail-closed。Web 仅有 Vitest Web 单测（node 环境），未运行真实浏览器/Chromium E2E。真实第三方 provider Token、管理员浏览器闭环、真实部署、真实 DB 断连/进程崩溃 NOT-VERIFIED；旧 LiteLLM 路径未纳管。 | FAIL | 合并 #590；按真实 provider 做 Batch/实时调用 Token 记账与 Web 限制管理验收；跟踪 J05 移除旧网关。 |

### K 文件与云盘

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| K01 | API；Web | 按交付包 K01 的最终确认完成「没配云盘时默认带一个本地盘，以云盘形式接入」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：用户第一次打开文件列表时，服务器自动建一个「内置存储（服务器）」账号，和 OneDrive/Google 一样作为文件来源接入；没连云盘时它就是默认，Web 文件页写着「服务器持久化存储 · 无需连接云盘」。数据放在服务器 /data/pim/storage，每人上限 20 GiB、10 万个对象。没手动设默认时，一连上云盘，默认就自动换成云盘。安卓/Windows 没有文件页；当前 head 未发现该编号的完成变更。 | 存储后端、OAuth、文件系统与配额 | API/Web Agent | 待创建 | 交付包 K01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| K02 | API；Web | 按交付包 K02 的最终确认完成「OneDrive / Google Drive 接入」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：代码齐全：Web 设置里能绑 OneDrive（设备码，要用户自己注册 Azure 应用填 Client ID）和 Google Drive（浏览器跳转授权），支持同步、上传、断开、同一来源多个账号。问题：Google 的 Client ID/Secret 只能从服务器配置读，正式 compose 没传这两个变量，回调地址写死为 https://home.hsww.party:15858/...，换部署能否用需实测…；当前 head 未发现该编号的完成变更。 | 存储后端、OAuth、文件系统与配额 | API/Web Agent | 待创建 | 交付包 K02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| K03 | API；Android；Windows；Web | 按交付包 K03 的最终确认完成「文件浏览、上传、下载、预览」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Web ✅ / 安卓 ❌ / Windows ❌。Web 文件页有目录树、列表/网格视图、分片上传、下载（超过 100MB 先确认）、预览（图片直接显示，文本可编辑，内置存储另支持 PDF），还能移动、重命名、删除、搜索。安卓和 Windows 没有原生文件页，内嵌网页的导航里也没有「文件」入口；当前 head 未发现该编号的完成变更。 | 存储后端、OAuth、文件系统与配额 | API/Web + Android/Windows Agent | 待创建 | 交付包 K03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐 Android/Windows 原生文件页与 API 能力后新建 PR，并在四端做端到端复验。 |
| K04 | API；Android；Windows；Web | 按交付包 K04 的最终确认完成「存储空间占用显示」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：任何端都不显示存储占用。OneDrive 授权时读到了已用/总容量，但随手丢掉了；内置存储只在写入时内部算已用量，和 20 GiB 比，满了才报「内置存储空间不足」；没有占用量接口，Web 文件页只写了一句「存储容量受服务器配额限制」，没有数字；当前 head 未发现该编号的完成变更。 | 存储后端、OAuth、文件系统与配额 | API/Web + Android/Windows Agent | 待创建 | 交付包 K04 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 增加容量接口与四端显示后新建 PR，并在当前 head 做端到端复验。 |

### L Android 原生客户端

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| L01 | Android（API/Web 契约衔接） | 按交付包 L01 的最终确认完成「原生客户端为主要入口，Web 保留；壳方案放弃」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓、Windows 都由原生客户端启动，Web 也保留；但旧壳没放弃：每次发版仍同时发布 pim-shell-android（2.5 MB APK）和 pim-shell-windows（69 MB zip），Windows 安装包还装「PIM Shell」开始菜单快捷方式，两仓 README 仍写「V2 壳上线后退役」；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| L02 | Android（API/Web 契约衔接） | 按交付包 L02 的最终确认完成「守护（采集）程序放进客户端，一个安装入口」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓的定位/使用采集服务和笔记、录音在同一个 com.pim.app 里；Windows 托盘采集（Tracker、浏览器桥、KeyStats、心跳）和原生笔记在同一个 Pim.Client.App.exe，一个安装包。安卓旧的 PimDaemonService/StatusActivity 没在清单注册，是死代码，不影响使用；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| L03 | Android（API/Web 契约衔接） | 按交付包 L03 的最终确认完成「今日原生页」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓「今日」默认是原生 Compose 页：新任务/新日程按钮、今日焦点、今日设备使用、今日任务（到期或开始在今天的，筛 8 条、显示 6 条）、未来 7 天日程（显示前 6 条）；旧 WebView 版只有点「打开旧版完整今日」才出现。缺口：顶部一排「待传总数/定位待传/本轮拒绝/死信保留」采集芯片；今日任务只在前 100 条任务里筛；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| L04 | Android（API/Web 契约衔接） | 按交付包 L04 的最终确认完成「任务原生页」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓原生任务页能用：搜索、新建/编辑/删除、任务本、勾选完成、计时开始/暂停/停止，都直接调服务端。入口藏在「更多 → 工作台 → 任务」三层下（今日页「查看全部任务」可直达），一次最多读 100 条，没有翻页；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L04 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| L05 | Android（API/Web 契约衔接） | Android 原生日/周/月视图、日期导航、分页事件读取、时区/DST/重复日程和本地日期展示。 | PR #91 已合并；修复半开范围、月末钳制、月格进入日视图、宽屏周视图、offset 时间解析，并按服务端 `totalPages` 读取超过原 20 页边界的事件。 | Android 原生 UI、权限、API 生成契约 | Android Agent | pim-android #91（merged，head `174018ff`，merge `a1b0b7a7`）；#88（draft/conflicting，`139fec4`） | required CI `45500259546` 的 required jobs 全部成功；新增第 21 页回归已覆盖。合并后 master CI `45503862102` 于本次核对时仍为 `in_progress`；真机/真实 API/真实大数据、物理时区和 OEM 仍未验。 | NOT-VERIFIED | 待合并后 master CI `45503862102` 完成后，在真机验证日/周/月导航、真实 API 大数据、时区/DST/重复日程、OEM 和编辑/删除。 |
| L06 | Android（API/Web 契约衔接） | 按交付包 L06 的最终确认完成「提醒原生页」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓原生提醒页列出服务端提醒，可「延后」「忽略」；卡片直接显示 status、riskLevel、ISO 时间和「关联 对象类型 · 对象 ID」等原始字段，没翻成人话；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L06 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| L07 | Android（API/Web 契约衔接） | 按交付包 L07 的最终确认完成「文件原生页」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓没有文件页：导航里没有「文件」，客户端接口清单里也没有任何文件系统端点（只有笔记材料的 files/{fileIndex}）；文件只能去 Web 看；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L07 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| L08 | Android（API/Web 契约衔接） | 按交付包 L08 的最终确认完成「设置原生页（账户、服务器、AI、同步）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓设置页有服务器地址、登录、检查更新，但十几个分区大多是定位采集、保活、日志诊断；没有 AI 设置，没有笔记上传/同步设置；唯一的「自动同步仅限非流量网络」开关只管采集数据，笔记上传不受它控制，任何网络都会传；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L08 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| L09 | Android（API/Web 契约衔接） | 按交付包 L09 的最终确认完成「登录、服务器地址配置」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：设置页可填 API 地址、保存、「测试连接」，并用用户名密码登录/退出；没有首次启动引导，用户得自己找到设置页；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L09 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| L10 | Android（API/Web 契约衔接） | 按交付包 L10 的最终确认完成「桌面小组件/快捷方式一键开始记录」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：没有桌面小组件、长按快捷方式或快捷设置磁贴：清单里没有 AppWidget 接收器和 shortcuts，res 下只有图标和 5 个 xml 配置，代码里也没有 ShortcutManager/TileService；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L10 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| L11 | Android（API/Web 契约衔接） | 按交付包 L11 的最终确认完成「深色模式」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：深色配色写好了但没接上：PimTheme 的 darkTheme 默认 false，两处调用都用默认值，不读系统深色设置；笔记页还强制浅色状态栏图标。系统开深色模式，App 仍是浅色；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L11 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| L12 | Android（API/Web 契约衔接） | 按交付包 L12 的最终确认完成「应用内检查更新」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：设置 →「关于 PIM」有「检查更新」，进设置页也会自动查一次；服务端读 GitHub 最新 release 的 version.json，有新版就弹「发现新版 vX · 去下载」。下载是跳浏览器拿 APK，不在 App 内安装；不进设置页就不会提示；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L12 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| L13 | Android（API/Web 契约衔接） | 按交付包 L13 的最终确认完成「不再用 WebView 嵌网页承载日常页面」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：今日、轨迹、笔记、工作台默认都是原生页；笔记正文里的 WebView 是离线打包的 Tiptap（禁网），不算嵌网页。没清干净的：今日、轨迹各留一个「打开旧版」WebView 按钮；点高风险通知、未识别动作的通知或离线时点通知，会打开 PimShellActivity，这是一整页 WebView 工作台（标题「PIM Android Companion」，带 今日/任务/日历/报告/Outlook/Data Cen…；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L13 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| L14 | Android（API/Web 契约衔接） | 按交付包 L14 的最终确认完成「正式（release）包可安装使用，不只 debug 版有笔记」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：正式包里有笔记：笔记 Activity 在 main 清单，「笔记」是底部 4 个主入口之一，编辑器资源打进 main；app 模块没有 flavor、BuildConfig 开关或 feature flag。只有设置里的「录音可靠性验证（开发中）」探针限 debug。CI 用已配置的签名密钥跑 assembleRelease，最新发布 android-v26.11.1169（2026-11-05，APK 15.2…；当前 head 未发现该编号的完成变更。 | Android 原生 UI、权限、API 生成契约 | Android Agent | 待创建 | 交付包 L14 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |

### M Windows 原生客户端

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| M01 | Windows（API/Web 契约衔接） | 按交付包 M01 的最终确认完成「电脑端也能记录（不只看）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Windows 能记录：托盘有「开始笔记录音」「停止并保存笔记录音」；笔记窗口可新建笔记、写标题和 Markdown、录音、加照片、鼠标手写、导入音频，再手动点「上传当前版本」传到云端；当前 head 未发现该编号的完成变更。 | WPF/Win32、托盘/窗口生命周期、API 生成契约 | Windows Agent | 待创建 | 交付包 M01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| M02 | Windows（API/Web 契约衔接） | 按交付包 M02 的最终确认完成「原生笔记列表、阅读、编辑」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：有原生 WPF 笔记库（列表、标题正文搜索、编辑），但正文是 Consolas 字体的纯文本框，不渲染 Markdown；列表只显示标题；从服务器拉下来的笔记（安卓/Web 写的）一律只读，标题、正文、照片、手写、录音按钮全部禁用，只有在本机新建的笔记能改；当前 head 未发现该编号的完成变更。 | WPF/Win32、托盘/窗口生命周期、API 生成契约 | Windows Agent | 待创建 | 交付包 M02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| M03 | Windows（API/Web 契约衔接） | 按交付包 M03 的最终确认完成「电脑端录音」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：能录：16 kHz 单声道 16 位，整段录成一个 WAV，界面用文字显示「录音中 mm:ss · 实际输入峰值 x%」。缺：没有暂停、没有分片、没有时长上限、没有波形；程序崩溃时 WAV 头里的数据长度还是 0，文件留在 %LOCALAPPDATA%\PIM\Recordings，不会自动挂回笔记；当前 head 未发现该编号的完成变更。 | WPF/Win32、托盘/窗口生命周期、API 生成契约 | Windows Agent | 待创建 | 交付包 M03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| M04 | Windows（API/Web 契约衔接） | 按交付包 M04 的最终确认完成「托盘采集保留」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：托盘采集保留：启动就显示托盘，并启动前台窗口 Tracker、浏览器桥、KeyStats 和心跳；托盘菜单有立即同步、状态中心、登录、退出；当前 head 未发现该编号的完成变更。 | WPF/Win32、托盘/窗口生命周期、API 生成契约 | Windows Agent | 待创建 | 交付包 M04 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| M05 | Windows（API/Web 契约衔接） | Windows 原生今日/任务/日历页可从入口打开，支持读取/新建/完成任务并与服务器联动。 | PR #58 已合并：新增原生 `NativeTodayWindow`，托盘「原生今日」与工作台「今日」接入原生窗口，支持今日任务/日程读取、快速新建和标记完成；原生日历/任务入口保留，「今日（Web 兼容）」入口保留；M06 未扩大。 | WPF/Win32、托盘/窗口生命周期、API 生成契约 | Windows Agent | pim-windows #58（merged `af558d03`；head `911ad809`） | required CI `45517672772` 的 `CI Gate`、`test-client-app`、`test-client-core`、`build-windows`、`contract-freshness`、`contract-generated`、CodeQL 等成功（`release` skipped）；真实 Windows 交互式登录、托盘点击、刷新、新建、完成任务仍 NOT-VERIFIED。 | NOT-VERIFIED | 在真实 Windows 桌面执行登录、托盘点击、刷新、新建和完成任务验收，并记录环境与步骤；不把 CI/WPF 自动化写成桌面 PASS。 |
| M06 | Windows（API/Web 契约衔接） | Windows 日常页面由原生工作区承载；旧 WebView 壳、MainShellWindow 与旧安装入口清理。 | pim-windows #59 已 merged（head `c4266cc`，merge `70b735a5`）：原生工作台/托盘入口、Planner/Today、作用域隔离，移除 daemon `MainShellWindow`/`EmbeddedWebViewHost`/WebView2，并让统一 ZIP/安装器排除旧壳与 WebView2 文件；#53 热键子项已合并（merge `ae5f61ae`）。但 #59 自身的 M06-UMBRELLA 映射仍为 FAIL：系统通知/深链未实现，本地编辑器/Tauri、独立旧壳/安装工件退役、发布门禁/契约验收、真实桌面与安装升级未完成。 | WPF/Win32、托盘/窗口生命周期、API 生成契约 | Windows Agent | pim-windows #59（merged `70b735a5`；head `c4266cc`）；#53（merged `ae5f61ae`；head `4677763`） | #59 required CI `45601852563` success；合并后 CI `45652799869` success（含 `release`）；#59 body 的 M06-UMBRELLA 仍为 FAIL；#53 仅热键子项；真实 Windows 桌面/升级未验。 | FAIL | 拆分并完成通知/深链、本地编辑器/Tauri、独立旧壳/安装工件退役；在真实 Windows 桌面做托盘/工作台/升级验收；M06 伞项闭合前不销项。 |

### N Web 客户端

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| N01 | Web；API | 按交付包 N01 的最终确认完成「Web 保留，可查看编辑笔记」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Web「笔记」能看列表、按标题搜、打开当前版、改标题和正文、加照片/拍照/手写并保存到服务器。缺：笔记相关页面都没有录音播放器（全站只有 AI 设置的测试页有 <audio>），录音听不了；正文是分段纯文本框，不渲染 Markdown（Tiptap 只用在旧快速记录）；已有照片/手写不能删也不能换；保存前必须先勾「确认保存到当前服务器」（默认不勾）；当前 head 未发现该编号的完成变更。 | Web 路由、native-note API、Web 生成契约 | API/Web Agent | 待创建 | 交付包 N01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| N02 | Web；API | 按交付包 N02 的最终确认完成「Web 处理状态页」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：有处理页 /native-notes/processing：从笔记点「转写录音」或「整理笔记」进入，分「先完成录音转写 → 整理并生成」两步，任务进行中每 5 秒自动刷新，显示阶段、每步尝试次数和错误，可重试。缺口：笔记列表本身不显示处理状态；步骤里直接露出 step key、errorCode、调用 ID 等工程字段；当前 head 未发现该编号的完成变更。 | Web 路由、native-note API、Web 生成契约 | API/Web Agent | 待创建 | 交付包 N02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-N02-WEB-STATUS：列表 DTO 增加处理状态并真实浏览器验收。 |
| N03 | Web；API | 按交付包 N03 的最终确认完成「Web 设置齐全（AI、ASR、文件、同步）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Web 设置覆盖：AI 与 ASR（模型、ASR 预设与默认模型、调用记录、统计，仅管理员可见）、Microsoft（Outlook 日历同步 + OneDrive）、Google Drive、服务器、账号、MCP、回收站；文件存储（本地/OneDrive/Google）在文件页设默认。没有单独的「笔记同步/上传」设置；当前 head 未发现该编号的完成变更。 | Web 路由、native-note API、Web 生成契约 | API/Web Agent | 待创建 | 交付包 N03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | WO-N03-WEB-SETTINGS：补外观入口、个人完整调用记录与保留清理。 |

### O 视觉与体验

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| O01 | Android；Windows；Web | 按交付包 O01 的最终确认完成「延续 PIM 蓝色基调」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：三端主色都是蓝色：安卓 #1D63D8，Web 和 Windows 都是 #2563EB（安卓略深，数值没对齐）；安卓笔记编辑器 WebView 的颜色也取自同一套主题。小缺口：从通知点开的旧壳页面没套 PIM 主题，显示 Material 默认紫色，标题还是英文「PIM Android Companion」；当前 head 未发现该编号的完成变更。 | 三端主题/基础组件、平台 UI 规范 | Android/Windows/Web Agent | 待创建 | 交付包 O01 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| O02 | Android；Windows；Web | 按交付包 O02 的最终确认完成「颜色和基础组件一处定义，多处引用」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：每端各有一处定义（安卓 PimColorTokens/PimThemeTokens 加 ui/components，Web tokens.css 加 components/ui，Windows Theme.xaml），但都有漏：安卓界面没有写死颜色，可自家按钮 PimButton 只用了 5 处，直接用 Material 按钮约 239 处、卡片 47 处，也没有共用的空状态/错误组件；Web 有 22 个文件约…；当前 head 未发现该编号的完成变更。 | 三端主题/基础组件、平台 UI 规范 | Android/Windows/Web Agent | 待创建 | 交付包 O02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| O03 | Android | 按交付包 O03 的最终确认完成「安卓引入 Material 3 / Compose Animation / Adaptive / Coil / Lottie」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：约定的五个库只引入了 Material 3（material3 1.1.2，2023 年版本，没用 Compose BOM）；Compose Animation、Material3 Adaptive、Coil、Lottie 都没声明。动画库只随 Material 3 间接带进来，源码里一次动画调用都没有；平板适配是手写宽度判断（600dp 换侧边栏，1000dp 笔记双栏）；全仓找不到 Coil/Glide/Asy…；当前 head 未发现该编号的完成变更。 | 三端主题/基础组件、平台 UI 规范 | Android/Windows/Web Agent | 待创建 | 交付包 O03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| O04 | Android | 原决议：跳过 OPPO 笔记动画和字体；原素材清单移出接入计划。 | 历史基线：用户 2026-10-26 已确认 OPPO 笔记的动画和字体可以用，但三个仓库里没有任何字体文件（没有 res/font，也没有 ttf/otf/woff），安卓字体写死系统 SansSerif，笔记编辑器 CSS 也是 sans-serif；没有 Lottie，安卓源码里没有任何 Compose 动画调用。Web 用 Inter + Noto Sans SC，也不是 OPPO 字体；当前 head 未发现该编号的完成变更。 | 三端主题/基础组件、平台 UI 规范 | Android/Windows/Web Agent | 待创建 | 交付包 01-讨论记录/O03-Android视觉组件接入.md 与 README.md；交付包无独立 O04 讨论记录（README 标注用户明确取消并跳过）；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | APPROVED-EXCEPTION | 保留范围决议，不排期。 |
| O05 | Android；Windows；Web | 按交付包 O05 的最终确认完成「界面不工程化，文案说人话，不堆版本/审计信息」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：三端笔记界面仍然满是版本、固定材料、校验、TaskId、MiB 这类工程用语，而且出现在每天都会看到的地方（列表页常驻提示、结束确认框、材料与上传、AI 结果页）；只有笔记列表空状态「从一页空白开始」等少数文案是人话。原文例子见附录 2；当前 head 未发现该编号的完成变更。 | 三端主题/基础组件、平台 UI 规范 | Android/Windows/Web Agent | 待创建 | 交付包 O05 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| O06 | Android；Windows；Web | 按交付包 O06 的最终确认完成「空状态、加载、错误都有设计」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Web ✅：有统一的空状态、骨架屏、提示条和页面级错误兜底，分别在 46、45、31 个文件里复用。安卓 🟡：只有笔记列表的空状态是设计过的（图标、标题、说明），其他页面是一行灰字（「暂无任务」）、转圈，错误是一句红字（「任务本读取失败：{原因}」），没有共用组件。Windows 🟡：全是一行文字，如「正在读取本机记录…」；当前 head 未发现该编号的完成变更。 | 三端主题/基础组件、平台 UI 规范 | Android/Windows/Web Agent | 待创建 | 交付包 O06 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |

### P 采集与定位

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| P01 | API；Android；Web | 按交付包 P01 的最终确认完成「安卓定位采集误判少」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓端只做精度过滤（没有精度或精度≥30 米就丢）和重复回调合并，不看速度、不识别模拟定位，漂移和跳点交给服务端；服务端也只给速度>30 米/秒的点打「跳点」标记、算里程时跳过，不删点，而且这个门槛会把高铁、飞机轨迹整段当成跳点（按代码推断，需实测）。明细见附录 3；当前已合入 API/Web P01 定位质量切片，仍缺 Android 采集端与真实设备、定位供应商及完整异常流程验收。 | 采集权限、上传队列、轨迹/使用记录 API | API/Web + Android/Windows Agent | pim-api #728（merged；head `21fe726e02a4b64eea9608dee1aa45de87762e7d`；merge `99a468e0496db23c5d34772021347aed576c0242`） | #728 required `CI Gate`、API 6 个 test shard、Web、Docker 均通过；服务端对迟到单点/批量写入刷新定位分析缓存，Web 历史分段显示服务端缺口时长。Android 真实采集、实际定位供应商、漂移/高速/缺口端到端流程和设备验收仍未执行。 | NOT-VERIFIED | 继续补 Android 采集端与真实设备/供应商验收，确认迟到乱序、漂移、高速及缺口展示的完整跨端流程。|
| P02 | API；Android；Web | 按交付包 P02 的最终确认完成「手机使用记录」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓通过系统「使用情况访问」权限读前台应用事件（读不到事件时退回按应用汇总），每 15 分钟同步上传；服务端做会话、时间线和分类统计；Web「手机记录」页有图表，安卓在 更多→轨迹→查看手机使用 里有纯文字列表（一次最多查 7 天，夹着「完整度」「同步批次」「置信度」等工程字段）；当前 head 未发现该编号的完成变更。 | 采集权限、上传队列、轨迹/使用记录 API | API/Web + Android/Windows Agent | 待创建 | 交付包 P02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| P03 | API；Windows；Web；Android（查看） | 按交付包 P03 的最终确认完成「电脑使用记录、浏览器使用」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：Windows 托盘守护程序启动后记录前台窗口（每 10 秒采一次，闲置 300 秒算离开，每 30 秒上传）；浏览器扩展每 60 秒把当前标签页发给本机守护程序的 15601 端口，两边端口一致；服务端有电脑活动和网站活动的上传接口；Web「电脑记录」「浏览器」页、安卓工作台的「电脑活动记录」、Windows 历史窗口都能看。扩展要另外装进浏览器，整条链路需实测；当前 head 未发现该编号的完成变更。 | 采集权限、上传队列、轨迹/使用记录 API | API/Web + Android/Windows Agent | 待创建 | 交付包 P03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| P04 | Android；Windows；Web | 按交付包 P04 的最终确认完成「采集状态可见，缺权限时提示」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：安卓「状态中心」逐项列出缺失权限（通知、前台定位、后台定位、使用情况、运动识别、电池优化），每项有「去授权」直达系统设置，顶部有保活健康红点；Windows 托盘菜单和双击都能打开状态中心。缺口：安卓首页「今日」只看同步和待传数量，不提示缺权限，要进 更多→状态 才看得到；Windows 托盘图标固定不变，出问题时不变色；当前 head 未发现该编号的完成变更。 | 采集权限、上传队列、轨迹/使用记录 API | API/Web + Android/Windows Agent | 待创建 | 交付包 P04 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | NOT-VERIFIED | 在当前 head 重跑端到端验收；旧 CI/旧 PR head 不计 PASS。 |
| P05 | API；Android；Web；Windows（只读） | 按交付包 P05 的最终确认完成「历史位置可手动纠正」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：服务端定位接口只有上报和查询，没有修改、删除、合并或给地点起名的接口；Web「历史位置」页和安卓「轨迹」页都是只读，常去地点只显示坐标和到访天数，不能改名或纠正。当前实现：#602 已新增 API/Web 单点纠正、单点/批量排除与恢复、相邻分段合并、缺样补点、永久删除、常去地点命名与修订审计；上一 head `0497ed15` 用隔离 PostgreSQL + Test API + Vite + Chromium 跑过真实浏览器全流程 PASS，地图/分段/里程/停留/统计在保存后重算，旧 revision 409（含覆盖确认）与用户隔离通过；rebase 后当前 head 未重跑。 | 采集权限、上传队列、轨迹/使用记录 API | API/Web + Android/Windows Agent | #602 | 2026-11-27 上一 head `0497ed15` 的隔离 PostgreSQL（`pim_p05`，tmpfs）+ Test API + Vite + Chromium 159.0.8154.6：11/11 检查 PASS，console/page error 0；证据 `/tmp/p05-browser-evidence-20261127.json`（工作区外）；真实 HTTP+PostgreSQL 与旧 revision 直连 409 PASS；rebase 后当前 head 未重跑真实浏览器；Android `TracksScreen`/`LocationHistoryViewModel` 只读入口已审计，未真机验收。 | FAIL | P05 API/Web 的上一 head 真实浏览器与 HTTP+PostgreSQL 已验；当前 rebase head 真实浏览器未重跑；待 Android/Windows 真机只读消费验收后按平台收口；PR #602 待复审/合并。 |

### Q 基础服务

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Q01 | 待确认范围 | 注册/登录/续期、首账号管理员、公开注册关闭、管理员建号/停用、UserId 隔离及三端呈现；先补齐平台范围确认。 | API 已有登录/续期/管理员账号与用户隔离；Android 平台范围未确认，三端真实流程未验收。 | 认证会话、首账号管理员、注册开关、三端登录呈现 | API/Web + Android/Windows Agent | 待创建 | 交付包无 Q01 专属讨论记录，使用 01-讨论记录/README.md 与 00-交付说明/原始输入/PIM功能表.md；L09-登录与服务器配置.md 仅记后续在 Q01 核实；Android L-P-Q 盘点标记需求确认缺口；当前 head 无全流程验收。 | BLOCKED | 先补 Q01 平台范围与验收确认，再执行三端真实登录/续期/管理员流程。 |
| Q02 | API；Android；Windows；Web | 原决议：当前不做全量备份与导出；Kopia 仅作为文件模块早期基础能力保留。 | 历史基线：API 没有全量备份，也没有全量导出：注册了 Kopia 备份服务，生产 compose 也要求填 KOPIA_PASSWORD，但没有任何地方调用它，没有定时备份任务，也没有备份或导出接口；API 现有的导出都是零散的（日程 ICS、单台设备的手机记录和审计各限最新 5000 条、单篇笔记原始材料包），拼不回整库。API 没这个能力，三端也就都没有「备份」或「导出全部」入口。；当前 head 未发现该编号的完成变更。 | 无（范围关闭） | API/Web + Android/Windows Agent | 待创建 | 交付包 Q02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | APPROVED-EXCEPTION | 保留范围决议，不排期。 |
| Q03 | API；Android；Windows；Web | 按交付包 Q03 的最终确认完成「回收站」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：API 只把日历一块做全了：日历、任务本、日程、任务 4 类有软删、回收站列表、恢复预览、恢复为副本，Web 有对应页面（设置入口写的是「日历域回收站」）；文件在 API 里能软删和恢复，但只有本地盘支持恢复，没有「列出已删文件」的接口，客户端也没有恢复入口，OneDrive 文件要用户自己去 OneDrive 网页版还原；笔记在 API 里没有删除和回收站（删笔记的方法会立刻物理清除，且没有接口调用它）；安卓和…；当前 head 未发现该编号的完成变更。 | 认证、回收站/存储、TLS、诊断、通知、全局搜索 | API/Web + Android/Windows Agent | 待创建 | 交付包 Q03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| Q04 | API；Android；Windows；Web | 按交付包 Q04 的最终确认完成「敏感数据传输加密（HTTPS）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 2026-11-26 快照：pim-api #607 当前 head `cfd4f573` 基于 master `4123f73f`，run `45841606243` success；API/Web 已实现传输门禁、可信反代转发、OpenAPI 426/42600、传输头与 Web 生成类型；六个 shard Failed 均为 0。指定核验 run `45838362637`（head `83738876`）completed failure（`CI Gate` failure；shard-5 唯一失败 `OneDriveCreateFolderRealHttpTests.CreateFolder_UsesChildrenEndpointForm`，合计 Passed 6889 / Failed 1 / Skipped 103），由后续 `cfd4f573` 修复；前序 `e019b39a`/`45835250661` 为 cancelled，无测试汇总。Android #101/Windows #63 仍 OPEN；Q04-3 客户端例外整体未闭环，Q04-5 仅隔离拓扑 PASS，Q04-9 真实公网证书/生产反代 NOT-VERIFIED。 | 认证、回收站/存储、TLS、诊断、通知、全局搜索 | API/Web + Android/Windows Agent | pim-api #607（open；head `cfd4f573`）；pim-android #101（open）；pim-windows #63（open） | #607 run `45841606243`：六片 Passed 6890 / Failed 0 / Skipped 103 / Total 6993；契约 sha256 `eec9cd5d…` / 1,354,511 B，`generated.ts` sha256 `9bc6940d…` / 1,186,070 B；隔离拓扑通过；真实公网 TLS、生产 1Panel/OpenResty/证书链与客户端真机未验。 | FAIL | 合并 #607、#101、#63 后，在真实 Android/Windows 与真实公网 TLS/生产反代完成端到端验收；未完成前不销项。 |
| Q05 | API；Android；Windows；Web | 按交付包 Q05 的最终确认完成「崩溃/错误上报，一键导出诊断」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：API 只收到一类错误：安卓下次同步时上报上一次进程的退出原因（崩溃、无响应、被杀，含系统给的退出记录），API 存下来，Web「设备存活」按死因统计。其余错误都到不了 API：安卓 Java 崩溃堆栈只存本机；Windows 心跳只报平台、版本、上传状态、缓存条数，崩溃只写本机日志；Web 渲染出错只打到浏览器控制台。「一键导出诊断」也不经过 API：服务端自己的日志只能用运维密钥（OpsKey）调 /api/v…；当前 head 未发现该编号的完成变更。 | 认证、回收站/存储、TLS、诊断、通知、全局搜索 | API/Web + Android/Windows Agent | 待创建 | 交付包 Q05 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| Q06 | API；Android；Windows；Web | 按交付包 Q06 的最终确认完成「推送通知」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | 历史基线：API 不发任何通知：整个仓库没有推送通道（没有 FCM、WebPush、SSE、SignalR，也没有邮件或 webhook），转写、整理任务跑完不通知；提醒能建、能列、能延后，但到点没人发，生成提醒通知内容的方法没有调用方。客户端也就没有可展示的推送：安卓只有自己录音、定位、保活的常驻通知；Windows 只有托盘气泡警告，注册的通知动作路由没有调用方。；当前 head 未发现该编号的完成变更。 | 通知事件、FCM/WNS/Web Push/SSE、设备订阅与偏好 | API/Web + Android/Windows Agent | 待创建 | 交付包 Q06 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| Q07 | Android；Windows；Web | 服务器返回完整 `Uploaded` 或 `Conflict` 回执后清理本机持久副本；待上传、回执未知、处理占用与共享引用受保护。Conflict 清理只涉及本机副本，服务端继续保留冲突双方。 | ZIP 的 Q07 确认 `Uploaded` 与 `Conflict` 完整回执均可触发本机持久副本清理；F09 要求保全服务器上的冲突候选，与此规则不冲突。Web 临时缓存清理 #611 和 Android 本机清理 #195 已合并；Windows #131 当前 head `b985ebb9ae3253c570b5b192bf4bad7b8b159632` 覆盖处理 lease 的成功、失败和取消释放，CI 待完成。 | 完整上传回执、引用计数、Android/Windows 清理编排、Web 缓存 | API/Web + Android/Windows Agent | pim-api #611（merged）；pim-android #195（merged）；pim-windows #131（open，head `b985ebb9ae3253c570b5b192bf4bad7b8b159632`） | #611 Web CI success；#195 Android required CI success；#131 当前 head GitHub CI run `51789374045` pending。当前实现未全部合并。 | FAIL | 等待并核对 #131 当前 head 的 CI；合并后按该 PR 的实际实现和 GitHub CI 重算 Q07 状态。Conflict 语义无需用户另行裁决。 |
| Q08 | API；Android；Windows；Web | 按交付包 Q08 的最终确认完成「跨任务、日历、笔记的全局搜索」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | PR #600 已合并（head `a3b6b568`，merge `a4919618`，PR CI `45662774385` success）：`GET /api/v1/search` 聚合 note/task/event，分页/排序/范围/领域失败隔离，owner 隔离与任务/日程详情端点，真实 PostgreSQL HTTP 测试通过。Q08-10 真实浏览器双账号、Q08-11 持久索引/重建/离线缓存、Q08-12 字段级定位 NOT-VERIFIED；承接 A04 的笔记全文搜索范围仍需最终验收。 | 认证、搜索索引/查询、owner 隔离、Web 入口 | API/Web + Android/Windows Agent | pim-api #600（merged `a4919618`；head `a3b6b568`） | #600 CI `45662774385` 全绿；shard-6 真实 PostgreSQL 双账号/分页/详情通过；Web 677 tests；真实浏览器/Android/Windows 未验。 | FAIL | 在真实浏览器做双账号与刷新复现；补 Q08-11 持久索引/重建/离线缓存与 Q08-12 字段级定位验收。 |

### R MCP / API

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| R01 | API/MCP | 14 个 snake_case 参数统一为 camelCase 并拒绝旧名；路径/查询/JSON/multipart 全覆盖；缺参/冲突返回 400 与替代参数。 | PR #588 已合并（head `5e2768d7`，merge `667da4fc`）：移除 14 个 snake_case 兼容别名（9 个唯一旧名）；旧名在鉴权/分发前返回 400，并在 `error` 中给出 camelCase 替代名；camelCase 为唯一声明形态，149 个工具数不变，`get_tasks.status` 仍保留为独立 deprecated 单值别名。外部独立 MCP 客户端仍未验证。 | MCP schema/工具表/执行器与外部 MCP 客户端 | API/MCP Agent | pim-api #588（merged；head `5e2768d7`，merge `667da4fc`） | required CI run `45507678632`：`CI Gate` success；`build-api`、`web-build`、`build-docker` success（`build-mcp` 与 `release` skipped）。PR 自述 MCP 225 passed/0 failed；14 个旧名 400、14 个 camelCase 正常分发、JSON/multipart 与协议级测试通过。外部独立 MCP 客户端 NOT-VERIFIED。 | NOT-VERIFIED | 用外部独立 MCP 客户端调用 `tools/list`、camelCase 与 9 个旧 snake_case 名，记录客户端版本和请求日志。 |
| R02 | API/MCP；Web | 按交付包 R02 的最终确认完成「事件时区可判定（#450）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | MCP 只有部分查询区间校验；事件本地时间/解析状态、全天日期、重复区间和 REST 查询契约仍不完整。 | MCP 契约、OpenAPI、日历/任务/Outlook/native-note 服务 | API/MCP Agent | 待创建 | 交付包 R02 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| R03 | API/MCP | 按交付包 R03 的最终确认完成「create_event 能写回 Outlook（#458）」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | MCP 写入仍只支持本地日历；Outlook 写回只有 REST，缺少 MCP 映射、幂等账本和安全恢复。 | MCP 契约、OpenAPI、日历/任务/Outlook/native-note 服务 | API/MCP Agent | 待创建 | 交付包 R03 讨论记录；历史源码审计（e1eccd55）；当前 head 未执行该项完整验收。 | FAIL | 补齐确认缺口后新建 PR，并在当前 head 做端到端复验。 |
| R04 | API/MCP；Web；Android；Windows | REST 重复 status 为 OR、MCP statuses 数组、Web/Android/Windows 多选；空/重复/非法/冲突规则一致，非法整单 400/02057。 | PR #576 已合并 REST OR 多选、MCP statuses、Web 多选与整单 400/02057；Windows PR #57 已合并原生复选多选；Android PR #94 已合并原生多状态 chips、重复 `status` OR 编码和服务端规则对齐的客户端校验；真实 Windows 桌面、Android 实机/OEM 与外部独立 MCP 客户端仍未验证。 | 任务 REST/MCP 契约、Web/Android/Windows 多选入口 | API/MCP Agent；Android/Windows Agent | pim-api #576（merged `cb96fc30`）；Windows #57（merged `f278996a`，head `bd45e21e`）；Android #94（merged `1ee2fe28`，head `e3e496bc`） | PR #576；REST 19/19、MCP 14/14、Chromium 通过。Windows #57 required CI `45511045329` 全绿，合并后 CI `45511644639` 成功。Android #94 required CI `45515208111` 的 `CI Gate`、`build-android`、`build-shell-android`、`Connected tests (stable)`、`Contract freshness`、`Contract codegen freshness` 成功（`release` skipped；独立 instrumented workflow skipped）；真实 Windows 桌面、Android 实机/OEM、外部 MCP 未验。 | NOT-VERIFIED | 在真实 Windows 桌面操作多选；在 Android 实机/OEM 验证筛选、搜索/刷新保持与恢复；补外部 MCP 客户端验收并记录客户端版本与请求日志。 |
| R05 | API/MCP | 按交付包 R05 的最终确认完成「MCP 可读写笔记」；覆盖正常、错误/重试、权限/冲突、恢复分支。 | #613 已实现 19 个 native-note MCP 工具（聚合读取、整包上传、处理/结果/采用/生命周期）、requestId 幂等、CAS 与整包；当前 head `add843e9`，run `45881012067` success，mergeStateStatus=`CLEAN`；旧 head `a2387bba`/`45818069269`、`c52f3225`/`45814550769` 仅历史。真实外部独立 MCP、真实部署 NOT-VERIFIED。 | MCP 契约、OpenAPI、日历/任务/Outlook/native-note 服务 | API/MCP Agent | pim-api #613（open；head `add843e9`） | 当前 head run `45881012067` success（`CI Gate`、6 shard、`build-docker` 等 success）；6 shard 原始日志合计 `Passed 6866 / Failed 0 / Skipped 103`；旧 head `a2387bba`/`45818069269` 仅历史；外部独立 MCP 客户端未验。 | FAIL | 合并 #613，并用外部独立 MCP 客户端验证 19 个工具、requestId 幂等/CAS/整包和错误分支。 |

### S01 补充项（Release / 版本与发布安全，单独列出，不计入 A–R/Z 160 项）

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| S01 | API；Web；CI/Release | 版本号双轨可判定：`VERSION` 是显示版本唯一来源，机器 CalVer 独立；显示版本在镜像 labels、`/app/wwwroot/web-version.json`、`/api/version.webVersion`、前端 bundle、页脚/关于一致；正式版提升绑定 tag/commit/VERSION/成功 master run/资产，阻止 latest 回退；旧 CI run 重跑与并发调度不改写正式版或 `:latest`；真实 release dispatch、并发重跑与生产部署需实际执行验收。 | #601（merge `f79cc3e8`）引入 `VERSION`、`VITE_DISPLAY_VERSION`、开发 pre-release 与手动提升正式版；#603（merge `b0f92b16`）修复提升时 `make_latest` 使用 REST `databaseId`；#604（head `033f3a5f`，merge `fa60b58e`）让 `build-docker` 从运行中镜像校验 `/web-version.json`、`/api/version.webVersion` 与前端 bundle 的显示版本，并拆 `release.yml` 为 prepare/apply、共享 `pim-release-mutation` 并发组，新增 promote 目标绑定、旧 run 发布守卫与 `:latest` 守卫；#589（merge `05552e84`）合并后 master CI `45653708869` success（含 `release`），pre-release `api-v26.11.1182` target `05552e84`。 | 发布 workflow、版本台账、镜像构建、GitHub Release/API | API/CI Agent | pim-api #601（merged；head `94419049`，merge `f79cc3e8`）；#603（merged；head `776bf46e`，merge `b0f92b16`）；#604（merged；head `033f3a5f`，merge `fa60b58e`）；#589（merged；head `743a77ac`，merge `05552e84`） | #601 required CI `45571854126` 全绿；#603 required CI `45589013054` 全绿；#604 required CI `45630816563` 全绿（`CI Gate`、`build-api` 6/6、`build-mcp` 3/3、`build-docker` success；`release` skipped）；合并后 master CI `45638015339`（run 1174）与 `45653708869`（run 1182）success，均含 `build-docker` 与 `release`；pre-release `api-v26.11.1174` target `fa60b58e`、`api-v26.11.1182` target `05552e84`；`/releases/latest` 仍为既有正式版 `api-v26.11.1157`。 | NOT-VERIFIED | #604/#589 合并后尚未真实 dispatch `release.yml`（正常 bump 与 `promote_tag`）；GitHub 上真实并发调度/旧 run 重跑未执行；生产从 `:latest` 拉取部署未验证；`api-v26.11.1174`/`1182` 仅是 pre-release，不是正式发布或生产部署。 |

### Z 反向要求

| 编号 | 平台 | 验收条件（摘要） | 历史/既有验收文本（基线 2026-11-25，含后续回填） | 依赖 | 负责 Agent | PR/HEAD | 证据 | 状态 | 下一批/阻塞 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Z01 | API；Android；Windows；Web | 普通用户不见数据中心/版本历史/版本 ID/保存编号/审计字段；真实冲突仅比较双方内容；管理员审计入口保留。 | PR #597 已 merged（head `bcee101f`，squash merge `c47542e1`，PR CI `45750942089` success）：API 对普通用户隐藏派生诊断与 `audit-version`，Web 保留普通用户导航/路由守卫，真实管理端点要求当前有效管理员。材料/同步协议 ID、ASR segment 与 processing 诊断仍是显式例外；真实浏览器普通/管理员走查、Android/Windows 呈现 NOT-VERIFIED，Z01 不记 PASS。 | 普通用户导航、版本/审计替代入口、三端文案 | API/Web + Android/Windows Agent | pim-api #597（merged `c47542e1`；head `bcee101f`） | #597 PR CI `45750942089` success（6 shard 6827 passed/103 skipped/0 failed；Web 785 tests）；合并后 master `45791709210` success；协议例外与真实浏览器/客户端未验。 | FAIL | 在真实浏览器和 Android/Windows 完成普通/管理员对照走查；逐项确认协议例外不向普通用户 UI 暴露；未完成前保持 FAIL。 |
| Z02 | API；Android；Windows；Web | 服务器唯一事实源；材料齐备后 API 自动双链路处理；客户端只负责输入、保全、上传和状态呈现；换端可恢复。 | API #572、Windows #50、Android #82 已合并高层编排/状态消费；H03 仅最小切片，真实 provider/Hangfire/设备流程未验证。 | API 双链路编排、材料回执、三端状态消费 | API/Web + Android/Windows Agent | pim-api #572；pim-android #82；pim-windows #50 | API #572、Windows #50、Android #82；自动化/CI 通过；真实 provider、Hangfire、浏览器、设备未验。 | NOT-VERIFIED | 补真实 provider/Hangfire 多进程/浏览器/Android/Windows 真机换端验收。 |

## 续跑协议

1. 先更新三仓 `origin/master` SHA；任何旧 head 证据只能用于定位，不得直接改状态。
2. 只对单个编号补证据：记录仓库、head SHA、PR、CI run/设备、实际流程、结果和未验证边界。
3. `PASS` 必须同时满足：当前 head、该编号全部适用平台、确认记录的正常与异常分支均实际执行。只有单测、demo、旧 head、合成宿主或契约快照时，保持 `NOT-VERIFIED`。
4. `FAIL` 表示确认缺口仍在当前产品中；实现已存在但缺验收时用 `NOT-VERIFIED`，不要用 PASS 代替“没测”。
5. `BLOCKED` 只用于产品裁决或外部前提未满足；解除后改回 `FAIL`/`NOT-VERIFIED`，再按证据升级。
6. 跳过/暂缓项必须保留 `APPROVED-EXCEPTION` 和原决议，不因代码存在改成通过。
7. 新增交付包范围或用户重新批准范围时，先更新本文件的数量与分组计数，再改逐项表。
