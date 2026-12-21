# BmhTrakt 项目约定

每次版本更新都在本机打包，不使用 GitHub 网页或 GitHub Actions 打包。确认本机检出的提交与发布标签 `vX.Y.Z` 一致后，运行 `./scripts/Build-Release.ps1 -Version X.Y.Z`，将本机生成的安装包、完整更新包、更新清单和校验文件上传到 GitHub Releases，逐项核对远端 SHA-256 后发布为最新稳定版。

确认新版已成为最新稳定版且更新包、更新清单和校验文件齐全后，通过本机已安装的 BmhTrakt 托盘进程完成更新。先运行 `update check`，核对版本和本机完整更新包的 SHA-256，再运行 `update install --version X.Y.Z --sha256 <完整更新包哈希>`。如果旧版没有控制接口，使用托盘菜单「检查更新」完成下载和重启。最后用 `status` 核对新进程的版本、构建提交和 PID。

## Agent 操作

仅在当前项目的 `.codex/config.toml` 注册 `bmhtrakt`，不改用户全局配置。优先调用 `bmhtrakt_status`，需要启动时用 `bmhtrakt_start`。MCP 未加载时，在仓库根目录运行 `./scripts/bmhtrakt.ps1 status` 或 `./scripts/bmhtrakt.ps1 --help`。其他 Agent 可用 CLI 或参照 [接入说明](docs/agent.md) 配置。

同步前核对当前模式。只有在用户要求实际同步时才使用 `sync --mode live`。遇到忙碌或超时先读状态和最近报告，避免重复执行。待评分项目先用 `ratings check --key <key>` 查询个人评分，保留各平台已有记录。使用应用接口操作，不直接改数据库或读取令牌。
