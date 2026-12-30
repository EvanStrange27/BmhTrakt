# BmhTrakt CLI 与 MCP

Windows x64 安装版从 1.4.0 起自带命令行工具。首次启动托盘应用后，可从任何目录运行以下 PowerShell 命令。在仓库根目录也可以用 `./scripts/bmhtrakt.ps1 status`。

```powershell
$cli = "$env:LOCALAPPDATA\BmhTrakt\Agent\bmhtrakt-cli.exe"
& $cli --help
& $cli status
& $cli start
& $cli update check
```

`--version` 显示 CLI 版本。`status` 读取实际运行的托盘版本、构建提交、PID、同步模式、待处理数量、当前操作、下载进度和是否可以退出。应用未启动时返回 `code=not_running` 和 `data.running=false`。`start` 在已运行时只读取状态。旧版缺少控制接口时，先从托盘「检查更新」完成升级。

CLI 默认以 UTF-8 输出一行 JSON，字段为 `ok`、`code`、`message`、`data`。退出码 0 表示调用成功，1 表示操作失败，2 表示参数错误。MCP 返回相同的 JSON 文本和 `structuredContent`。遇到 `busy`、`timeout` 或连接中断先查询 `status`，必要时读 `sync last`。客户端停止等待时，应用可能仍在执行原操作。

## 命令表

MCP 工具名在命令前加 `bmhtrakt_`，单词之间用下划线。例如 `ratings check --key "Movie:123"` 对应 `bmhtrakt_ratings_check` 和 `{"key":"Movie:123"}`。条目 key 请使用列表实际返回的值。

| CLI | 操作 |
| --- | --- |
| `status` · `start` · `quit` | 查询、启动或安全退出。退出会等待原进程结束。 |
| `services` · `services check` | 读取上次连接和登录状态，或立即检查 Trakt、IMDb、豆瓣。 |
| `sync --mode preview` · `sync --mode live` | 按应用当前模式执行手动同步。模式不符会拒绝。实际同步可能写入进度、观看历史和排队中的评分。 |
| `sync last` | 获取上次手动同步的摘要和明细。 |
| `sync backfill --mode preview` | 查看当前实际同步记录中的剧集。加 `--key KEY` 后核对该集之前的 Trakt 缺集并返回计划。 |
| `sync backfill --mode live --key KEY --plan HASH` | 按已授权计划补记这一部剧的缺集、回读观看历史并逐集提醒评分。 |
| `watch scan` | 从 1.5.0 起，后台只读扫描豆瓣、Trakt 和 IMDb。加 `--resolve false` 跳过额外的编号查询，仍会读取三端历史。 |
| `watch status` | 查询扫描进度、上次读取时间、三端条数、待同步操作数、待匹配数、错误和警告。 |
| `watch restore` | 从 1.5.3 起，核对三个登录账号并恢复对应的本地预览。不会读取观看历史列表或提交操作。 |
| `watch episodes` | 从 1.5.2 起，使用已有预览补查 IMDb 单集目录，保留原始扫描时间。没有预览时返回 `no_preview`。 |
| `watch repair` | 从 1.6.2 起，仅复核已确认但读不到详情的 IMDb 单集。按需查相关剧的 IMDb 分集目录，不刷新历史或提交标记。 |
| `watch list --filter pending` | 读取本机预览。支持 `all`、`pending`、`review`、`match`、`failed`、`deferred`、`excluded`、`deleted`、`done` 和分页参数。 |
| `watch plan --target imdb --scope queued` | 从本地生成单个目标平台的计划，返回操作数、待补评分数、待补已看数和计划摘要。 |
| `watch apply --target imdb --scope queued --mode live --plan <摘要>` | 实际提交指定计划。只在用户授权后执行，保留目标已有评分。 |
| `watch candidates` / `watch confirm --plan <摘要>` | 分页核对季度匹配依据及影响，确认后仅保存本地匹配。 |
| `watch suggestions --key KEY --target trakt` | 按行查询 Trakt、IMDb 或豆瓣候选。优先用本地预览，缺少候选时联网搜索。可加 `--query 片名` 改用在线搜索，或加 `--show 123` 查询 Trakt 季度。仅供在校对窗口中核对，不能用于 `watch confirm`。 |
| `watch dismiss --key KEY` | 删除一条跨平台匹配提醒，同一行的待同步操作保留。`watch list --filter deleted` 查看已删除项，`watch dismiss --key KEY --restore true` 恢复。 |
| `watch login --target imdb` | 打开登录窗口，由用户完成登录。 |
| `watch list --source douban --kind movie --filter pending` | 筛选豆瓣已看但尚未补齐的电影。`source` 可选 `douban`、`trakt`、`imdb` 或 `all`，`kind` 可选 `movie`、`episode`、`season`、`unknown` 或 `all`。 |
| `ratings list` | 读取最近七天的待评分项目及各平台已确认的分数和分制。 |
| `ratings check --key KEY` | 在实际同步模式下查询尚未确认的个人评分，更新本地记录。`partial` 时查看 `pendingChecks`。不提交评分。 |
| `matches list` · `matches set --key KEY --trakt ID或链接` | 列出待匹配条目，或验证并保存 Trakt 映射。 |
| `matches candidates --key KEY` | 查询 Trakt 候选，可加 `--query 片名`。结果有 `showId` 时，用 `--show 编号` 选择该剧的具体季。核对后可把候选的 `target` 传给 `matches set`。 |
| `matches delete --key KEY` · `matches restore --key KEY` | 删除或恢复最近观看的待匹配条目。`matches list --deleted true` 查看已删除项。删除不会更改平台记录。 |
| `open --view settings` | 打开窗口。还支持 `watch`、`about`、`ratings`、`matches` 和 `rating --key KEY`。 |
| `schedule set --enabled true --minutes 60` | 修改定时同步开关、间隔或两者。分钟数为正整数。 |
| `update check` | 查询最新稳定版和已下载版本，返回可用更新的版本、大小和 SHA-256。 |
| `update download` · `update apply` · `update install` | 分步下载、应用已下载的包或一次完成。均需 `--version X.Y.Z`，可附加 `--sha256 HEX`。 |

`ratings list`、`matches list` 和 `sync last` 支持 `--offset 0 --limit 20`。每页允许 1 到 100 条。列表和同步报告可能含观看记录，向外分享前请检查内容。个人评分以各平台已有记录为准，查分失败时请稍后重试。评分确认和提交在应用窗口中完成。

## 单剧补记

从 1.6.8 起，首次读到剧集的有效播放进度会自动补齐之前缺失的已播正片。对旧版已记录的剧集，先调用 `bmhtrakt_sync_backfill` 并传入 `{"mode":"preview"}`，从返回的列表中核对剧名、季集号和当前单集的 `key`。再带上这个 `key` 预览，核对 `missing` 中每一集的编号和标题。

只有用户授权补记、`status` 显示实际同步模式且计划吻合时，才可传入同一个 `key`、返回的 `plan` 和 `mode=live`。该命令只处理选中剧集的缺失观看记录，不提交评分或发送其他待发任务。返回的 `confirmed` 是在近期历史中确认的集数，`notified` 是成功提交通知的集数。遇到 `plan_changed` 或 `sync_incomplete` 时先重新预览，再检查 `ratings list`。

## 跨平台预览

先用 `bmhtrakt_status` 核对实际运行版本，再用 `bmhtrakt_watch_status` 查看已有预览。重新登录同一账号后会自动恢复。旧版重登后预览变空，或核验暂时失败时，若 `canRestore=true`，优先调用 `bmhtrakt_watch_restore`。恢复期间 `restoring=true`，请等到 `busy=false` 再检查 `scanned` 和 `error`。恢复保留原始扫描时间和上次扫描的 `warning`。已有预览时返回 `already_active`，无可恢复的缓存时返回 `no_preview`。若无法确认上次启用自动同步的账号组合，恢复后自动同步保持暂停，需用户在窗口确认。

首次使用或需要刷新观看记录时，调用 `bmhtrakt_watch_scan`。`started` 只表示已启动。通过 `bmhtrakt_watch_status` 等到 `busy=false`，检查 `error` 和 `warning`。扫描中可能看到上次结果或阶段性匹配。单个平台的历史不完整时保留上次完整预览。可用 `bmhtrakt_watch_list` 和 `{"filter":"match","limit":20,"offset":0}` 查看明细，其中包含观看记录和评分。只需要汇总时使用 `watch_status`。

如果已经有完整预览，只需要查缺失的单集编号，可调用 `bmhtrakt_watch_episodes`。该操作仅联网读取 IMDb 单集目录。之前全量扫描的警告会保留。`review` 是 `pending` 中包含待人工确认的行数，分季推断产生的操作默认不会选中。`match` 表示仍需补充编号或确认范围的条目，可能也有部分目标已匹配。各筛选数量不能直接相加。

通过 `bmhtrakt_open` 和 `{"view":"watch"}` 打开预览。排除和启用跨平台自动同步在窗口操作。`schedule_set` 控制爆米花扫描间隔，跨平台同步间隔在「同步设置」中单独配置。两个流程均遵循应用的预览模式。

## 从本地队列同步

1. 从 1.6.0 起，使用 `bmhtrakt_watch_plan` 选择单个 `target`（imdb、douban 或 trakt）和 `scope`。`queued` 仅含已确认但尚未完成的操作，`pending` 仅含尚未确认的直接匹配，`review` 仅含需核对的单集或季度操作。可传入 `key` 限定一行。先核对 `watch_list` 的目标编号、评分、来源和匹配说明。
2. 只有用户授权实际同步并确认相应匹配后，才可用相同参数加 `mode=live` 和返回的 `plan` 调用 `bmhtrakt_watch_apply`。账号、目标或计划变化后须重新核对。手动同步不会刷新来源列表，如需获取最新标记请先单独扫描。IMDb 的纯已看操作可按最多 10 条一组核对和补写，分组不受支持时逐条核对。
3. `started` 表示后台已启动。通过 `watch_status` 等待 `busy=false`，区分实际错误 `failed` 与后续未尝试的 `deferred`。`scanWarning` 来自上次扫描。短暂网络故障先退避再核验。若仍中断，等服务恢复后对同一目标重新生成 `queued` 计划。遇到登录失效时可按用户要求用 `bmhtrakt_watch_login` 打开对应窗口。
4. `bmhtrakt_watch_candidates` 的 `summary.plan` 覆盖全部分页。核对每一页后才可用 `bmhtrakt_watch_confirm` 保存有授权的季度对应关系。两个命令也支持同一 `key` 以单独确认。优先处理原队列，避免修改匹配后旧操作失效。仅从已看整剧推断单集或复制整剧评分均不适用。
5. 从 1.6.1 起，豆瓣已看季度如果首集 IMDb 编号、首播年、集数和完整正片目录都通过核验，可在确认匹配后分别审阅两端的缺集操作。没有集数的豆瓣候选只可用于已有完整双端观看记录的单季剧评分关联。确认前先核对每项 `evidence`，写入后再查看是否生成了新的季度评分操作。
6. IMDb 原始单集编号无法取得详情时，可单独调用 `bmhtrakt_watch_repair`。只有缺少详情且不涉及评分的已确认操作会触发目录查询。通常要求父剧相同、季集号相同、首播日唯一对应且没有其他映射占用。新操作进入 `review`，旧授权不转移。确认后请用新计划补齐。
7. 从 1.6.3 起，若整剧与单集编号指向不同版本，修复时还可以检查两份目录和已有单集的父剧。只有已完结且独立看完的完整正片集合、其余每一集的编号和已看记录均能证明唯一缺集时，才提供此类候选。先核对 `watch list --filter review` 的版本及目标编号，使用 `--key` 可单独确认这一集。该操作不会更换整剧关联或转移评分。

## 更新和重启

优先使用已安装的 MCP 服务。先调用 `bmhtrakt_update_check`，核对 `data.version` 和 `data.sha256`。发布时将其与本机完整更新包的 SHA-256 对照。再调用 `bmhtrakt_update_install`，传入 `{"version":"X.Y.Z","sha256":"完整更新包的64位十六进制哈希"}`。重启后重新连接 MCP，调用 `bmhtrakt_status` 核对版本、构建提交和新 PID。

检查更新不会下载或重启。以下示例在有新版且已确定要更新时执行，锁定检查时的版本和清单哈希。自行发布新版时，应额外对照本机完整更新包的 SHA-256。

```powershell
$check = & $cli update check | ConvertFrom-Json
if ($check.ok -and $check.data.available) {
    $target = $check.data
    & $cli update install --version $target.version --sha256 $target.sha256
    & $cli status
}
```

应用只从内置仓库获取稳定版。重启前会核对完整包文件名、长度和 SHA-256。若需分步控制，将 `install` 换为 `download`，准备好后用相同参数执行 `apply`。下载完成后，下次常规启动也可能应用该版本。有可见窗口、同步或登录等操作时会保留已下载的包并返回 `busy`。等待 `canExit=true` 再应用。`updated` 表示 CLI 已连接到另一个 PID 并核对了目标版本。

## MCP 客户端配置

将示例路径换成 `$cli` 的实际绝对路径。保留独立的 `Agent` 目录，应用重启时可继续使用已打开的 MCP 会话，重新连接 MCP 后可使用新版工具定义。托盘进程使用当前 Windows 用户和会话的命名管道。MCP 使用标准输入输出，无需监听 TCP 端口。只向可信客户端开放这些工具。

Codex 使用受信任项目内的 `.codex/config.toml`，在该项目新会话中启用。个人路径配置由 Git 忽略。可从项目根目录运行 `codex mcp get bmhtrakt --json` 核对。

```toml
[mcp_servers.bmhtrakt]
command = 'C:\Users\YOURNAME\AppData\Local\BmhTrakt\Agent\bmhtrakt-cli.exe'
args = ['mcp']
startup_timeout_sec = 20
tool_timeout_sec = 510
```

使用 `mcpServers` 格式的其他客户端可以按需加入以下条目，或直接调用 CLI。

```json
{
  "mcpServers": {
    "bmhtrakt": {
      "command": "C:\\Users\\YOURNAME\\AppData\\Local\\BmhTrakt\\Agent\\bmhtrakt-cli.exe",
      "args": ["mcp"]
    }
  }
}
```

此服务控制本机 BmhTrakt。应用内部仍通过独立的 IMDb 和豆瓣 MCP 客户端查询评分。登录、授权和凭据由桌面应用管理。
