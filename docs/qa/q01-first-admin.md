# Q01 空库首次管理员与登录回归

本文件对应事项 16 的主人裁决 e377 与 L09 登录/服务器配置确认包。范围只覆盖 API 与 Web；Android / Windows 的首启、服务器地址和令牌续期由客户端岗独立归档。

## 基线与差异

- 代码基线：`origin/master` `222ae27bead4f1758ecd5a32564a0ac1c272906a`。
- 旧行为：空库时 `POST /api/v1/auth/register` 可匿名建出首个账号并自动成为管理员；库非空后按 `Auth:AllowPublicRegistration` 开关返回 403。
- 新行为：公开注册端点整体移除；空库启动时生成一次性 bootstrap token，只写入独立的私有启动日志（生产默认 `/data/pim/bootstrap/pim-api-bootstrap.jsonl`，权限 0700/0600），不进入 `PIM_LOG_DIR` 下的常规 Serilog 文件，也不由 `OpsLogsService` 读取。Web 打开先读 `GET /api/setup/status`，`needsSetup=true` 时强制进入初始化页，提交 token + 用户名 + 密码后才创建管理员。
- 数据库只存 token 的 SHA-256，不存明文；明文只写上述私有启动日志。token 24 小时有效、首次成功即作废；空库重启会轮换，旧 token 立即失效。用户行与 token 消费在同一 PostgreSQL advisory lock + 同一事务内提交。

## 真实宿主复现步骤

> 安全边界：以下命令只使用一次性 PostgreSQL 容器或隔离的 `pim_test` 库。禁止把连接串指向生产 `pim_prod`，也不要把生产日志、凭据或导出复制进仓库/PR/工件。

### 1. 起一次性 PostgreSQL 与 API

```bash
export PIM_Q01_DB_PASSWORD="$(openssl rand -hex 16)"
docker run --rm -d --name pim-q01-pg \
  -e POSTGRES_USER=pim_q01 -e POSTGRES_PASSWORD="$PIM_Q01_DB_PASSWORD" \
  -e POSTGRES_DB=pim_q01 -p 55432:5432 postgres:16

export PIM_Q01_CONN="Host=127.0.0.1;Port=55432;Database=pim_q01;Username=pim_q01;Password=$PIM_Q01_DB_PASSWORD"
export ConnectionStrings__DefaultConnection="$PIM_Q01_CONN"
export ASPNETCORE_ENVIRONMENT=Test
export ASPNETCORE_URLS=http://127.0.0.1:5999
export Jwt__PrivateKeyPath="$PWD/.q01-jwt.pem"
export DataProtection__KeysPath="$PWD/.q01-dp"
# 常规运维日志与私有启动日志必须物理分离；生产部署默认值见 LoggingConfig。
export PIM_LOG_DIR="$PWD/.q01-logs"
export PIM_BOOTSTRAP_LOG_PATH="$PWD/.q01-bootstrap/pim-api-bootstrap.jsonl"
mkdir -p "$PIM_LOG_DIR" "$(dirname "$PIM_BOOTSTRAP_LOG_PATH")"
openssl genrsa -out "$Jwt__PrivateKeyPath" 2048

dotnet run --project src/Pim.Api --no-launch-profile > /tmp/pim-q01-api.log 2>&1 &
```

等 `/health` 返回 200 后，从启动日志提取 token（提取后不要继续把原值写到终端或工件）：

```bash
bash scripts/ci/bootstrap-token.sh extract "$PIM_BOOTSTRAP_LOG_PATH" /tmp/q01-bootstrap-token
export PIM_BOOTSTRAP_TOKEN="$(cat /tmp/q01-bootstrap-token)"
```

`extract` 同时兼容 Serilog Compact JSON（`"BootstrapToken":"…"`）与纯文本 sink，并会立即遮蔽私有启动日志中的原值。服务启动 stdout 与 `$PIM_LOG_DIR` 下的常规日志都不应出现该 token；验收脚本会逐文件扫描并只输出计数。

### 2. API 验收

```bash
export PIM_Q01_ADMIN_PASSWORD="$(openssl rand -hex 12)"
curl -s http://127.0.0.1:5999/api/setup/status
# {"needsSetup":true}

jq -n --arg token "$PIM_BOOTSTRAP_TOKEN" --arg user first-admin \
  --arg password "$PIM_Q01_ADMIN_PASSWORD" \
  '{token:$token,username:$user,password:$password}' \
  | curl -s -o /tmp/init.json -w '%{http_code}\n' \
      -H 'content-type: application/json' --data-binary @- \
      http://127.0.0.1:5999/api/setup/initialize
# 201

curl -s http://127.0.0.1:5999/api/setup/status
# {"needsSetup":false}

jq -n --arg password "$PIM_Q01_ADMIN_PASSWORD" \
  '{username:"self-service",email:"self-service@example.invalid",password:$password}' \
  | curl -s -o /dev/null -w '%{http_code}\n' \
      -H 'content-type: application/json' --data-binary @- \
      http://127.0.0.1:5999/api/v1/auth/register
# 404
```

重启 API 前如果库仍为空，会生成新 token；用旧 token 调初始化应返回 400，且响应体固定为 `{"code":40010,"message":"token 或参数无效"}`。

### 3. Web 验收

```bash
cd web/client-web
npm ci
PIM_API_TARGET=http://127.0.0.1:5999 npm run dev
```

浏览器打开 `http://127.0.0.1:3000/`：

1. 空库应自动跳到 `/first-admin`，控制台网络请求 `GET /api/setup/status` 的响应头含 `Cache-Control: no-store`；
2. 填入启动日志 token、管理员用户名和密码，提交后回到 `/login`；
3. 用新管理员登录，进入「设置 → 用户管理」，新增第二账号、改角色、停用；
4. 普通用户登录后访问 `/settings/users` 应显示「需要管理员权限」，且页面没有注册/初始化入口；
5. 再打开 `/login` 或刷新页面，不应再出现初始化页。

## 自动化入口

| 证据 | 入口 |
|---|---|
| 初始化端点、统一失败文案、过期/轮换/限流、管理员建第二账号/改角色/停用、登录/续期 | `tests/Pim.UnitTests/Api/FirstAdminSetupE2ETests.cs` |
| 真实 PostgreSQL 上的并发初始化、双实例共享同库、重启轮换 token | `tests/Pim.UnitTests/Api/AuthSessionRaceRealDbTests.cs` |
| 真实 PostgreSQL + 两个独立 API 进程的并发/重启/登录验收 | `.github/workflows/api-acceptance.yml` 的 `first-admin-real-db` job，脚本 `scripts/ci/first-admin-multiprocess-acceptance.py` |
| 真实 API + 真 PostgreSQL + 浏览器从空库走到用户管理 | `.github/workflows/api-acceptance.yml` 的 `web-acceptance` job，脚本 `web/client-web/scripts/qa-first-admin.mjs` |
| bootstrap token 提取、私有启动日志隔离、上传前逐值检查 | `scripts/ci/bootstrap-token.sh`；workflow 从 `PIM_BOOTSTRAP_LOG_PATH` 提取 token，扫描 `PIM_LOG_DIR` 与启动 stdout 零命中，并在上传 `api*.log` / `acceptance.log` / `ops-logs-evidence.json` 前对 token 与临时密码做 redact + assert-absent；私有启动日志本身不上传 |
| 私有启动日志真实文件系统边界 | `BootstrapLogIsolation` 逐级解析符号链接/重解析点，并用私有目录探针拒绝同目录、目录联接/绑定挂载别名；`OpsLogsService` 在 list/tail/query 的实际打开文件句柄上读取设备/文件 ID（Linux statx、Windows file index、macOS inode），拒绝硬链接、符号链接、目录别名、悬空别名和校验后路径替换（TOCTOU），身份不可读时 fail-closed；`api-acceptance.py` 在 `PIM_LOG_DIR` 内实建符号链接与硬链接别名，分别断言 list/tail/query 拒绝；`api-acceptance.yml` 的 `bootstrap-isolation-fail-closed` job 另实跑启动期同目录、符号链接、悬空链接拒绝 |
| 扫描失败出件控制 | `api-acceptance.yml` 三个上传步骤硬门禁到 `steps.scan.outputs.safe == 'true'`，`if-no-files-found: error` 禁止空件静默成功；`force_scan_mode=unsafe / scanner-error / mixed` 可实跑失败分支；`scripts/ci/scan-acceptance-artifacts.sh` 对扫描器非零退出、超时、异常和结果 JSON 不可解析统一按 scanner-error 拒绝对外，诊断只输出状态/计数/关联号；`scripts/ci/check-upload-gates.py --self-test` 与 `scripts/ci/test-scan-gates.sh` 在常规 CI 与隔离工作流中做静态和负向实跑断言 |

## 本轮证据边界

共享开发机不承担完整构建/测试预算，API 测试与浏览器验收只在隔离 GitHub Actions runner 上跑。PR 合并前必须附：完整 head SHA、`contract/openapi.json` blob/SHA-256、`CI Gate` / `build-api` 的 run/job 链接、`first-admin-real-db` 与 `web-acceptance` 工件。未执行或失败的项目在 PR 的「需求与验收映射」中如实标注，不写成 `PASS`。
