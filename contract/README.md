# API 契约

在 Test 环境导出 `/swagger/v1/swagger.json`。`routing.json` 用完整路径段把 25 个前缀映射到 15 个业务模块，`modules/<module>.json` 保存每个模块的 OpenAPI 文档。接口标签随文档保留。`fallback.json` 记录 `/api/{path}` 的七种方法，供聚合和验证使用。

| 模块 | 路径用途 |
|---|---|
| `admin`、`ai`、`auth`、`calendar`、`files`、`mcp`、`native-notes`、`operations`、`ops`、`pc`、`quick-notes` | 各自业务 API。MCP 同时包含 `/mcp` 和 `/api/v1/mcp`。 |
| `devices` | 设备管理和心跳、守护程序、客户端外壳版本。 |
| `mobile` | 移动采集、查询和地图瓦片。 |
| `system` | 服务启动设置、版本、健康、状态和数据可靠性。 |
| `workspace` | 工作台摘要与跨域搜索。 |

共享 DTO、鉴权和传输响应由 API/Web 契约负责人维护在 `shared.json`。业务模块用 `../shared.json#/components/...` 引用组件。共享组件修改时由负责人核对所有传递依赖。`fallback` 由负责服务端路由装配的维护者处理。

```bash
python3 scripts/ci/openapi_modules.py split /path/to/test-swagger.json
python3 scripts/ci/openapi_modules.py verify /path/to/test-swagger.json
python3 scripts/ci/openapi_modules.py bundle /tmp/pim-contract-bundles
python3 scripts/ci/openapi_modules.py aggregate /tmp/openapi.json
bash web/scripts/ci/update-contract.sh
```

`verify` 检查路径、方法、组件和文档元数据是否与 Test 实例一致。`bundle` 为生成器准备自包含输入，生成器使用普通的 `#/components/...` 引用。发布流程把完整聚合文档随 API 版本的 tag 作为 `openapi.json` 资产上传。

迁移期间，旧的 `contract/openapi.json` 和通知字段继续供已部署的 Android、Windows 同步工作流使用。等两个客户端都启用模块锁和新的来源记录后，由收尾 PR 移除旧入口。

## Module claims

Apply `contract:<module>` labels to the PR before requesting review. Put one
cross-repository work order such as `WO-20261208-01` in the title or description.
Related PRs may share a module under the same work order. Use `contract:shared`
for the shared definitions or routing map and `contract:fallback` for the
catch-all. The API/Web contract owner prepares and reviews shared changes.

An open PR carries its claim until it is merged or closed. A conflicting open
PR makes the claiming PR fail CI. If both PRs are already labelled when their
checks run, both report the collision. Re-run the affected checks after resolving
the overlap.
