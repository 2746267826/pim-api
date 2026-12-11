# 并行联调

团队派工、只读排队、原工位续派和接入边界见 [派工 CLI](dispatch/README.md)。

每条开发分支使用独立 worktree。需要同时启动多套 API 时，为每个工作树选一个独立名称和本地端口。

```powershell
git worktree add -b codex-win/calendar ../pim-calendar origin/master
git worktree add -b codex-win/mobile ../pim-mobile origin/master

& ../pim-calendar/scripts/dev/worktree-compose.ps1 -Name calendar -Port 5861
& ../pim-mobile/scripts/dev/worktree-compose.ps1 -Name mobile -Port 5862
```

两个 Compose 项目分别使用 `pim_test_calendar`、`pim_test_mobile`，每个项目有自己的 PostgreSQL 容器、数据卷和网络。API 绑定本机回环地址。Android 模拟器使用对应的宿主机转发地址，Windows 和 Web 使用 `http://127.0.0.1:<端口>`。

`-Action config` 展示当前项目配置，`-Action ps` 查看服务，`-Action stop` 停止本项目的服务并保留测试数据。
