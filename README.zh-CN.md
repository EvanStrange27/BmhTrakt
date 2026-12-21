# BmhTrakt · 爆米花观看同步

[English](README.md) · [下载 Windows x64 安装包](https://github.com/EvanStrange27/BmhTrakt/releases/latest/download/BmhTrakt.Desktop-win-Setup.exe) · [版本说明与校验值](https://github.com/EvanStrange27/BmhTrakt/releases/latest)

BmhTrakt 从网易爆米花 Windows 客户端的**最近观看**读取进度，同步到 Trakt 的观看历史和续播记录。看完电影、单集或一季后，可以从 Windows 通知打开评分窗口，选一次星级，提交到对应平台。

## 安装与首次同步

1. 运行上方的 Windows x64 安装包。支持 Windows 10 19041 及以上版本和 Windows 11。安装程序会检查 .NET 8 桌面运行时。如果旧开发版还在运行，先从托盘退出。
2. 在通知区域找到紫色双向箭头，右键打开**检查连接与登录**。在 Trakt 注册自己的应用，将回调地址填为 `http://127.0.0.1:17381/`。把 **Client ID** 粘贴到本应用，点击**登录 Trakt**完成授权。[注册 Trakt 应用](https://developer.trakt.tv/docs/create-an-app)
3. 要向 IMDb 和豆瓣发布评分，先安装本地 MCP 服务，再在同一面板登录。
4. 打开爆米花的**最近观看**，在托盘点击**立即同步**。默认先预览。遇到同名或匹配不确定的条目，可在**待匹配条目**填写正确的 Trakt 链接。核对后打开**启用实际双向同步和评分通知**。首次成功的实际读取建立基线，后续变化进入同步队列。

需要登录 Windows 后自动运行时，在托盘勾选**开机启动**。更新时点击托盘的**检查更新**，确认下载后可立即重启，也可以留到下次启动。仓库首页的下载链接始终指向最新稳定版。

### 配置 IMDb 和豆瓣评分

在运行 BmhTrakt 的 Windows 账号安装 Git、Python 3.10 或更新版本、Node.js 22.13 或更新版本及 Microsoft Edge。打开 PowerShell 执行一次。

```powershell
$mcpRoot = Join-Path $env:LOCALAPPDATA 'BmhTrakt\Mcp'
python -m venv (Join-Path $mcpRoot 'Imdb')
& (Join-Path $mcpRoot 'Imdb\Scripts\python.exe') -m pip install `
  'git+https://github.com/TimurKutsenko/imdb-personal-mcp.git@1ba368b360003cfc18e6c59fea457835db75642b'
npm.cmd install --prefix (Join-Path $mcpRoot 'Douban') `
  'https://github.com/AaronZ345/douban-cli/releases/download/v0.3.0/douban-cli-0.3.0.tgz'
```

重新打开 BmhTrakt，进入**检查连接与登录**。点击**登录 IMDb**，在独立 Edge 窗口登录，返回应用确认导入会话。点击**登录 豆瓣**后，在打开的浏览器窗口完成登录。会话到期时重复登录。从内置网页版本升级后也需要重新登录一次。

## 怎样判断已看完

| 最近观看的情况 | 处理规则 |
| --- | --- |
| 电影、普通单集 | 进度达到 85% 记为已看 |
| 季终集、全剧最终集、连载中最新已播集 | 进度达到 70% 记为已看 |
| 同一部剧已经开始看后续集 | 从第 3 集看到第 4 集，补记第 3 集已看。若从第 3 集直接跳到第 6 集，补记第 3、4、5 集。跨季按 Trakt 正片顺序补记。新一集先按实际进度续播，达到自身阈值或继续往后看时记为已看。 |

双击托盘图标或点击右键菜单的**立即同步**会直接同步，并在托盘显示结果。在设置中关闭**启用定时同步**会保留间隔，手动同步和退出播放后的同步仍可用。

应用默认每 **60 分钟**检查一次「最近观看」。在连接面板的**自动检查间隔（分钟）**内填入正整数即可调整，保存后立即重新计时。例行检查优先后台读取，需要打开客户端或切页时，会等桌面解锁且 AutoBlack 遮住全部显示器。本机和其他设备同步到「最近观看」的条目按同一规则处理。

在本机退出播放约两秒后，应用额外检查一次，提前退出也会读取续播进度。这次检查允许亮屏时短暂打开或切换爆米花，桌面锁定、已开始下一段播放或你正在操作客户端时会等候。暂停、切换全屏和一直留在播放器内的自动连播不会额外触发。点击**立即同步**后，即使继续在爆米花或其他应用中使用键鼠，也会继续读取和写入进度。读取完成后，应用先恢复爆米花的原标签页、窗口状态和「最近观看」滚动位置，再向 Trakt 发请求。待发变更保存在本机供重试。

### 从 Trakt 续播

登录 Trakt 后，预览会显示电影和单集的本机进度、云端暂停进度和预计操作。实际同步取两边较靠后的位置。即使影片尚未出现在本机「最近观看」，也可通过电影 TMDB ID 或剧集 TMDB ID 与季集号在爆米花自带媒体库中定位百度网盘片源。

写入需要已安装的 `bmh-cli.exe`（网易爆米花播放器技能自带，或将其目录加入 PATH）。同步会短暂打开影片，使用 Windows 媒体控制暂停并定位，退出后回读「最近观看」确认保存。手动同步可以在亮屏时写入，后台写入等待 AutoBlack 全屏遮罩。已有播放、后台检测到键鼠操作、片源匹配失败或进度未保存时，设置页会显示待处理原因。手动冷启动会等待媒体库就绪，同一轮读取、写入和重试共用这次打开的客户端。Trakt 观看历史中已有的单集在 BmhTrakt 记为已看完，同时清除该集残留的本机暂停进度和待上传暂停任务。

## 评分与通知

启用实际同步后，打开**待评分**或评分窗口时，应用会查询各目标平台的个人评分。列表按需查询可见条目和附近的条目，按平台原始分制显示已有评分。尚未匹配时，可先点**匹配条目并查询评分**，无需先选星级。

选择一次 **1 到 10 星**，只会提交到尚未评分的平台。豆瓣按星数折半后向上取整，9 星和 10 星都换为豆瓣 5 星。提交和重试前会再次核对。即使草稿分数不同，已有评分和对应的豆瓣短评都会保留。查询失败时，该平台会等待重试。

| 评分对象 | 提交目标 |
| --- | --- |
| 电影 | IMDb 电影、豆瓣电影条目 |
| 单集 | IMDb 对应单集、Trakt 对应单集 |
| 整季 | Trakt 对应季、豆瓣独立季条目 |

每部电影、每个单集和每季各提醒一次。开始看后续集时，补记的每一集也会单独提醒。看完季终集会收到该集和该季两条通知。可从**待评分**继续处理。所有目标都已评分后，条目自动移出列表。待匹配条目、Trakt 授权失效、连续读取或同步失败及恢复也会通知。

**待评分**只显示 Trakt 观看历史中最近 7 天看过的条目，按实际观看时间计算。爆米花的看完记录同步到 Trakt 后也适用，季终集带来的整季评分沿用该集的观看时间。已有漏项直接入列，后续新增继续提醒。Trakt 个人评分会带入为建议星级。所有目标平台确认后，对应评分提醒会从 Windows 通知中心撤回。

应用通过本地 MCP 搜索条目并回读个人评分。缺少已确认的映射时，可选择搜索结果或粘贴官方作品链接。豆瓣首次匹配需要确认，短评留空时保留已有短评。IMDb 评分若未即时确认，托盘会用同一 MCP 会话后台核对，重启后继续。核对旧版提交记录或重新登录前的记录时，应用会请你确认当前是原 IMDb 账号。

## CLI 与 MCP

安装并启动 1.4.0 或更高版本后，PowerShell 可以直接操作当前用户的托盘进程。

```powershell
$cli = "$env:LOCALAPPDATA\BmhTrakt\Agent\bmhtrakt-cli.exe"
& $cli status
& $cli ratings list --limit 5
& $cli update check
```

命令默认输出 JSON。用 `& $cli --help` 查看全部操作，或让 MCP 客户端以 `mcp` 参数启动该程序。可检查连接、同步、查询个人评分、处理待匹配条目、调整定时同步、打开窗口和核对更新。详见[命令表、更新步骤及 MCP 配置](docs/agent.md)。

## 本机数据

设置、基线、待发记录和评分草稿存放在 `%LOCALAPPDATA%\BmhTrakt\state.sqlite`。Trakt 令牌由 Windows 按当前用户加密，MCP 会话保存在 `%LOCALAPPDATA%\BmhTrakt\Mcp`。IMDb 上游导入工具保存本地 Cookie 文件，豆瓣加密保存登录缓存。安装器另用 `BmhTrakt.Desktop` 目录存放程序。

## 构建与发布

在装有 .NET 8 SDK 的 Windows x64 电脑上，从仓库根目录运行以下 PowerShell 命令。

```powershell
dotnet restore tests/BmhTrakt.Tests/BmhTrakt.Tests.csproj --locked-mode
dotnet run -c Release --no-restore --project tests/BmhTrakt.Tests/BmhTrakt.Tests.csproj
./scripts/Build-Release.ps1
```

脚本在 `artifacts/releases/<版本>/` 生成安装包、完整更新包、Velopack 更新清单和 SHA-256 校验文件。更新源来自 [Directory.Build.props](Directory.Build.props) 的 GitHub 仓库链接。

新版在本机打包。更新版本号，提交并推送对应的 `vX.Y.Z` 标签。确认本机检出的提交与标签一致后，运行 `./scripts/Build-Release.ps1 -Version X.Y.Z`。将本机生成的四个文件上传到 GitHub Releases 草稿，逐项核对远端 SHA-256 后发布为最新稳定版。

## 代码来源与权利

最近观看读取、进度规则、条目匹配、数据库、评分适配和托盘界面均为本项目编写。安装与更新使用 Velopack，数据库通过 Microsoft.Data.Sqlite、SQLitePCLRaw 和 SQLite 实现。AutoBlack 是独立安装的可选联动软件。Trakt 网站项目提供了 Trakt 图标。逐项来源、代码继承关系和上游许可证见[第三方说明](THIRD_PARTY_NOTICES.md)。

版权所有 © 2026 EvanStrange27。**本项目原创部分保留所有权利。** 第三方材料适用各自条款。本应用使用 Trakt，未获其背书或认证。[项目权利声明](LICENSE)
