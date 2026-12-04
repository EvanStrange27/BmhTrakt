# BmhTrakt · 爆米花观看同步

[English](README.md) · [下载 Windows x64 安装包](https://github.com/EvanStrange27/BmhTrakt/releases/latest/download/BmhTrakt.Desktop-win-Setup.exe) · [版本说明与校验值](https://github.com/EvanStrange27/BmhTrakt/releases/latest)

BmhTrakt 从网易爆米花 Windows 客户端的**最近观看**读取进度，同步到 Trakt 的观看历史和续播记录。看完电影、单集或一季后，可以从 Windows 通知打开评分窗口，选一次星级，提交到对应平台。

## 安装与首次同步

1. 运行上方的 Windows x64 安装包。支持 Windows 10 19041 及以上版本和 Windows 11。安装程序会检查 .NET 8 桌面运行时和 Microsoft Edge WebView2。如果旧开发版还在运行，先从托盘退出。
2. 在通知区域找到紫色双向箭头，右键打开**检查连接与登录**。在 Trakt 注册自己的应用，将回调地址填为 `http://127.0.0.1:17381/`。把 **Client ID** 粘贴到本应用，点击**登录 Trakt**完成授权。[注册 Trakt 应用](https://developer.trakt.tv/docs/create-an-app)
3. 在同一面板内登录 IMDb 和豆瓣。两站各自保存应用内会话；遇到验证码或需要确认账号时，也在应用内完成。
4. 打开爆米花的**最近观看**，在托盘点击**立即同步**。默认先预览。遇到同名或匹配不确定的条目，可在**待匹配条目**填写正确的 Trakt 链接。核对后打开**启用实际 Trakt 同步和评分通知**。首次成功的实际读取建立基线，后续变化进入同步队列。

需要登录 Windows 后自动运行时，在托盘勾选**开机启动**。更新时点击托盘的**检查更新**，确认下载后可立即重启，也可以留到下次启动。仓库首页的下载链接始终指向最新稳定版。

## 怎样判断已看完

| 最近观看的情况 | 处理规则 |
| --- | --- |
| 电影、普通单集 | 进度达到 85% 记为已看 |
| 季终集、全剧最终集、连载中最新已播集 | 进度达到 70% 记为已看 |
| 同一部剧已经开始看后续集 | 从第 3 集看到第 4 集，补记第 3 集已看。若从第 3 集直接跳到第 6 集，补记第 3、4、5 集。跨季按 Trakt 正片顺序补记。新一集先按实际进度续播，达到自身阈值或继续往后看时记为已看。 |

应用默认每 **60 分钟**检查一次「最近观看」。在连接面板的**自动检查间隔（分钟）**内填入正整数即可调整，保存后立即重新计时。例行检查优先后台读取，需要打开客户端或切页时，会等桌面解锁且 AutoBlack 遮住全部显示器。本机和其他设备同步到「最近观看」的条目按同一规则处理。

在本机退出播放约两秒后，应用额外检查一次，提前退出也会读取续播进度。这次检查允许亮屏时短暂打开或切换爆米花，桌面锁定、已开始下一段播放或你正在操作客户端时会等候。暂停、切换全屏和一直留在播放器内的自动连播不会额外触发。可点击**立即同步**手动读取。读取完成后，应用先恢复爆米花的原标签页、窗口状态和「最近观看」滚动位置，再向 Trakt 发请求。你接管窗口时，以你的最新操作为准。待发变更保存在本机供重试。

## 评分与通知

选择一次 **1 到 10 星**。豆瓣按星数折半后向上取整，9 星和 10 星都换为豆瓣 5 星。可选短评仅发往豆瓣。

| 评分对象 | 提交目标 |
| --- | --- |
| 电影 | IMDb 电影、豆瓣电影条目 |
| 单集 | IMDb 对应单集、Trakt 对应单集 |
| 整季 | Trakt 对应季、豆瓣独立季条目 |

每部电影、每个单集和每季各提醒一次。开始看后续集时，补记的每一集也会单独提醒。看完季终集会收到该集和该季两条通知。可从**待评分**继续处理。所有目标都确认后，条目自动移出列表。部分提交成功时，仅重试剩余平台。待匹配条目、Trakt 授权失效、连续读取或同步失败及恢复也会通知。

IMDb 当场确认评分成功后，应用立即显示「已提交」。如果结果稍慢，窗口会显示「已发送，待 IMDb 确认」，这时就可以关闭窗口。托盘会从详情页、单集卡片或账号的 **Your Ratings** 核对个人星级，重启后继续。点「核对 IMDb 评分」只会查询现有评分。若官网分数不同，由你决定是否覆盖。升级时也会核对旧版已尝试提交且保留了 IMDb 条目编号的评分。

## 本机数据

设置、基线、待发记录和评分草稿存放在 `%LOCALAPPDATA%\BmhTrakt\state.sqlite`。Trakt 令牌由 Windows 按当前用户加密，IMDb 和豆瓣的应用内会话保存在 `%LOCALAPPDATA%\BmhTrakt\WebProfiles`。安装器另用 `BmhTrakt.Desktop` 目录存放程序。

## 构建与发布

在装有 .NET 8 SDK 和 WebView2 的 Windows x64 电脑上，从仓库根目录运行以下 PowerShell 命令。

```powershell
dotnet restore tests/BmhTrakt.Tests/BmhTrakt.Tests.csproj --locked-mode
dotnet run -c Release --no-restore --project tests/BmhTrakt.Tests/BmhTrakt.Tests.csproj
./scripts/Build-Release.ps1
```

脚本在 `artifacts/releases/<版本>/` 生成安装包、完整更新包、Velopack 更新清单和 SHA-256 校验值。更新源来自 [Directory.Build.props](Directory.Build.props) 的 GitHub 仓库链接。维护者发布新版时，在该文件更新版本号，提交并推送对应的 `vX.Y.Z` 标签，再运行 `gh workflow run release.yml --ref vX.Y.Z`。工作流会测试标签对应的源码，将配套文件一并发布。

## 代码来源与权利

最近观看读取、进度规则、条目匹配、数据库、评分适配和托盘界面均为本项目编写。安装与更新使用 Velopack，数据库通过 Microsoft.Data.Sqlite、SQLitePCLRaw 和 SQLite 实现。AutoBlack 是独立安装的可选联动软件。Trakt 网站项目提供了 Trakt 图标。逐项来源、代码继承关系和上游许可证见[第三方说明](THIRD_PARTY_NOTICES.md)。

版权所有 © 2026 EvanStrange27。**本项目原创部分保留所有权利。** 第三方材料适用各自条款。本应用使用 Trakt，未获其背书或认证。[项目权利声明](LICENSE)
