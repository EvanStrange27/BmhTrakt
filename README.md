# BmhTrakt

[简体中文](README.zh-CN.md) · [Download for Windows x64](https://github.com/EvanStrange27/BmhTrakt/releases/latest/download/BmhTrakt.Desktop-win-Setup.exe) · [Release notes and checksums](https://github.com/EvanStrange27/BmhTrakt/releases/latest)

BmhTrakt compares and syncs watched titles across Douban, Trakt and IMDb. Mark a title on any of the three, review the differences and fill in missing watches. The app also syncs **Recent Watching** (最近观看) in the NetEase BaoMiHua Windows client with Trakt and offers rating reminders. The tray interface is in Simplified Chinese.

## Install and connect

1. Run the Windows x64 installer linked above. Setup checks for the .NET 8 Desktop Runtime. The app targets Windows 10 build 19041 or later, including Windows 11. If you have a development copy running, exit it from the tray first.
2. Find the purple double arrows in the notification area. Right-click and choose **检查连接与登录** (connections and sign-in). Register your own Trakt application, enter `http://127.0.0.1:17381/` as its redirect URI, paste its **Client ID** into BmhTrakt and select **登录 Trakt**. [Register a Trakt application](https://developer.trakt.tv/docs/create-an-app)
3. To sync all three libraries or rate titles on IMDb and Douban, install their local MCP servers and sign in from the same panel. For watch history alone, proceed directly to **跨平台同步**.
4. Open **最近观看** in BaoMiHua and choose **立即同步（仅预览）** in the tray. Select **最近观看** in the tray to review each result. Under **待匹配条目**, select a title to see Trakt suggestions. Try another search term or paste a link. If the season is missing, choose a series and then a season. Enable **启用实际双向同步和评分通知** at the top of the window when ready. The first live scan records current progress and checks Trakt for missing earlier episodes.

Choose **删除** to dismiss a match reminder. It stays dismissed across scans and restarts. You can restore it under **已删除**. Watch history and ratings remain intact.

To start the app when you sign in to Windows, enable **开机启动** in the tray. To update, choose **检查更新**. The installed app checks this repository's stable GitHub Releases and asks before downloading and restarting. The download link above always points to the latest installer.

### Set up IMDb and Douban

Install Git, Python 3.10 or newer, Node.js 22.13 or newer, and Microsoft Edge. Run these commands in PowerShell once on the Windows account that runs BmhTrakt.

```powershell
$mcpRoot = Join-Path $env:LOCALAPPDATA 'BmhTrakt\Mcp'
python -m venv (Join-Path $mcpRoot 'Imdb')
& (Join-Path $mcpRoot 'Imdb\Scripts\python.exe') -m pip install `
  'git+https://github.com/TimurKutsenko/imdb-personal-mcp.git@1ba368b360003cfc18e6c59fea457835db75642b'
npm.cmd install --prefix (Join-Path $mcpRoot 'Douban') `
  'https://github.com/AaronZ345/douban-cli/releases/download/v0.3.0/douban-cli-0.3.0.tgz'
```

Restart BmhTrakt, then open **检查连接与登录**. Choose **登录 IMDb**, sign in in the dedicated Edge window, and return to confirm the session import. Choose **登录 豆瓣** to sign in in the separate browser window. Repeat sign-in when an account expires. Upgrading from the embedded browser version requires signing in again.

## Sync watched titles across Douban, Trakt and IMDb

1. Choose **跨平台同步 → 扫描全部记录** in the tray. The first scan reads all three libraries into a local preview. The counters show each site's distinct entries. Trakt movies and episodes count once each. Resolving identifiers can take time. The scan continues after you close the window. **暂停** stops it.
2. Review **待同步** (pending) and **待匹配** (unmatched). Search by title or ID, select multiple rows with Ctrl or Shift, or use **排除** to exclude titles. Double-click to review Trakt, IMDb or Douban suggestions from the local preview. You can also search online or enter links or IDs manually. Selecting a suggestion fills the field. Confirming a match only saves it locally.
3. Enable live sync in **检查连接与登录** when ready. Choose **同步选中** for selected rows or **同步全部待处理** for all pending rows. To start with Douban movies, click the **豆瓣** card and choose **全部类型 → 电影**, then **待同步**. **同步筛选结果** applies only to the current results. Click the same card again to clear the source filter. Selecting a season for **同步选中** also includes missing episodes derived from it. Review the operations, uncheck destinations as needed and click **确认写入**. Manual sync and **继续未完成** use the local preview. Only selected destinations are contacted to verify ownership, check existing records and confirm results. Refresh the preview first if the source has changed. **待重试** lists tasks deferred after a service interruption. **失败** lists errors on attempted operations.
4. In **同步设置**, opt into **自动同步新增记录** to sync new watches since the latest scan. Automatic sync is off by default. The interval defaults to 60 minutes and accepts 1 to 10,080 minutes. The first scheduled check after 24 hours refreshes all lists. A new BaoMiHua watch sent to Trakt can trigger an earlier check. Existing differences require selection. Previously approved unfinished work can retry. Removals, rewatch counts and review text do not propagate.

Use **删除待匹配** to dismiss one or more match reminders. You can restore them under **已删除**. Ready operations on the same rows stay in the queue. To stop sync for a title, use **排除**.

Movies use confirmed mappings, external IDs and a bundled Wikidata index. A title alone cannot establish a match. IMDb's [Watched history](https://help.imdb.com/article/imdb/new-features-updates/mark-as-watched-faq/GR2SD7Y4LZVNHUVH) can include ratings, reviews and check-ins. Episodes sync between Trakt and IMDb. Only a finished season with all regular episodes watched on either service can mark a corresponding season on Douban. A verified Douban season can supply its regular episodes. An IMDb series requires confirmation of each specific season.

Trakt receives the source timestamp where available. Date-only Douban entries use noon in China, unknown dates use the Unix epoch and future times are capped at the time of submission. Trakt watches can affect resume progress and the watchlist. IMDb and Douban set their own mark dates. New Douban records default to private. Existing privacy, tags and comments are retained. Optional rating sync fills empty scores only when existing votes agree. Douban stars are doubled, and ten-point scores are halved and rounded up. Season votes never become episode votes.

**核对单集** checks missing episode IDs against IMDb using your existing preview. It keeps the original scan time and automatic sync baseline, and does not contact Douban. A normal full scan also performs this check. A Douban season that cites its premiere's IMDb ID must match the season number and regular episode count.

The app compares the parent IMDb ID, season and episode numbers, episode counts and air dates. For independently completed Trakt seasons with a corresponding IMDb series mark, it also checks complete season ranges and existing episode IDs to reconcile missing dates or different numbering. See **需确认** for the proposed positions and supporting evidence. These proposals are unchecked by default even when syncing the entire backlog. They require a separate confirmation before use.

If an approved IMDb episode no longer returns title details, **核对单集** can look up its series directory. The app checks the parent, episode position and unique air date. If the Trakt show and its episodes point to different IMDb editions, a separate check can identify a single missing episode in an otherwise completely verified set. Review the edition and position before confirming. Only a watch can be added. Series mappings and scores stay intact.

SQLite stores the local preview, mappings, exclusions, queue and last 500 log entries per account combination. Signing back into the same account restores the preview after verification. If a previous version lost the preview after sign-in, open **跨平台同步** after upgrading. If verification fails, retry with **恢复上次预览** when the connection recovers. Restoration keeps the original scan time and does not read the history lists or submit watches or ratings.

Only a preview matching all three accounts can be restored. A new combination requires a scan. If automatic sync is paused after recovery, review it in **同步设置** before resuming. **同步设置 → 清除跨平台缓存** permanently clears the current combination's local data and preferences.

The IMDb and Douban adapters use the installed open-source clients and website interfaces. Expired sessions, rate limits or website changes may interrupt a scan. An incomplete history leaves the previous preview intact. An interruption during optional ID lookup holds that site's deliveries for the round. See [third-party notices](THIRD_PARTY_NOTICES.md) for the offline index and adapter dependencies.

## What becomes watched

| Recent Watching entry | Completion rule |
| --- | --- |
| Movie or ordinary episode | At least 85% |
| Season finale, series finale or latest aired episode of an ongoing series | At least 70% |
| First playback observed for a show | Starting at episode 3 checks episodes 1 and 2 against Trakt and marks only missing watches. Each confirmed addition gets its own rating invitation. This follows aired regular episodes across seasons. Specials, zero progress and automatic resume imports do not trigger backfill. |
| A later episode of the same show has started | Moving from episode 3 to 4 marks episode 3 watched. Moving directly from 3 to 6 marks episodes 3, 4 and 5 watched. This follows Trakt's regular episode order across seasons. The new episode keeps its resume progress until it reaches its own threshold or you advance again. |

Double-click the tray icon or select **立即同步** to sync immediately and see the result in the tray. Turning off **启用定时同步** in settings preserves the interval and keeps manual and playback-exit sync available.

An upgrade preserves existing series baselines. Use the [single-series CLI preview](docs/agent.md#单剧补记) to review and backfill a previously recorded show. Manual sync tries once to reopen a long-running windowless client. If the process still blocks startup, the report identifies its PID and leaves it running.

With Trakt connected, preview shows each movie or episode's local and cloud resume positions. Manual sync waits for the library to start and keeps it open through the entire scan. Live sync keeps the farther position for unfinished titles. Episodes already in Trakt watch history are recorded as watched in BmhTrakt, clearing stale local resume data and queued pauses. Import uses the movie or show's TMDB ID and exact episode in BaoMiHua's own library, including Baidu Netdisk sources with no local recent entry. Install the BaoMiHua player skill or put `bmh-cli.exe` on PATH. BmhTrakt opens the matching stream, pauses and seeks through Windows media controls, then verifies its saved position in Recent Watching. Background imports wait for AutoBlack to cover all displays. Unavailable sources and unconfirmed writes appear in the scan details for retry.

The app checks Recent Watching every **60 minutes** by default. Open **最近观看** from the tray and change **自动检查间隔（分钟）** to any positive whole number of minutes. Saving the setting starts a new interval immediately. Use **浏览** on the same page to select `BaoMiHua.exe`. Scheduled checks try the background first and open or switch BaoMiHua only when the desktop is unlocked and AutoBlack covers **all** monitors. Progress displayed from another device follows the same rules.

Exiting the BaoMiHua player on this PC starts an extra check after about two seconds, including when you stop early. The check can briefly open or switch BaoMiHua with the screen on and waits for the desktop to unlock, active playback to end, or input in the client to settle. Pause, full-screen changes and continuous playback without leaving the player do not trigger an extra check. **立即同步** continues reading and writing progress while you use the mouse or keyboard, including in BaoMiHua. The app restores the original tab, window state and Recent Watching scroll position before contacting Trakt. An existing playback session is left running. Partial progress and unsent changes are saved locally for retry.

## Ratings and notifications

In the pending ratings list or a cross-platform preview, press **Ctrl+F** to find a title and **Esc** in the search field to clear it. Hover over stars to preview a score. Click or use the arrow keys to select it. Submitting in preview mode only saves a draft.

With live sync enabled, the pending list and rating form check your personal rating on each destination. The list loads nearby items as you scroll. Each site shows its own score on its original scale. For an unmatched title, choose **匹配条目并查询评分** to check your rating before picking any stars.

Choose a single score from **1 to 10** for the sites you have yet to rate. A 9 or 10 becomes 5 stars on Douban. BmhTrakt checks again before sending or retrying. It preserves existing ratings and their Douban comments even when your draft differs. If a lookup fails, that site waits for a retry.

| Rate | Destinations |
| --- | --- |
| Movie | IMDb movie and Douban movie |
| Episode | IMDb episode and Trakt episode |
| Season | Trakt season and the corresponding Douban season entry |

Each completed movie, episode and season gets its own invitation, including episodes marked watched when you advance. A season finale produces two invitations. Open **待评分** for pending ratings. Once every destination has a rating, the entry leaves the list. Uncertain matches, authorization problems, repeated sync failures and recovery also appear as Windows notifications.

**待评分** shows items watched in the last seven days according to Trakt history, including plays synced from Baomihua. Season ratings use the finale's watch time. Existing qualifying entries are added quietly, and new completions trigger reminders. Existing personal Trakt scores are prefilled. The rating reminder is removed from Windows Notification Center once all destinations confirm submission.

BmhTrakt uses the local MCP tools to search and confirm your ratings. If a title has no saved match, choose the correct result or paste its official title URL. Douban needs confirmation on the first match, and a blank comment preserves any existing comment. If an IMDb confirmation is delayed, the tray reads it again using the same MCP session after you close the form or restart the app. To recheck a previous attempt after changing the session, confirm that you signed in to the original account.

## CLI and MCP

Start the installed app once on version 1.4.0 or later. Run the following commands in PowerShell.

```powershell
$cli = "$env:LOCALAPPDATA\BmhTrakt\Agent\bmhtrakt-cli.exe"
& $cli status
& $cli watch status
& $cli ratings list --limit 5
& $cli update check
```

Commands return JSON. Use `& $cli --help` to list operations or configure an MCP client to launch the same executable with the argument `mcp`. The CLI and stdio server share the tray's connection checks, sync, personal rating lookups, matching, schedule, windows and verified updates. See the [command reference and client examples](docs/agent.md).

## Data on your PC

The per-user SQLite file at `%LOCALAPPDATA%\BmhTrakt\state.sqlite` holds preferences, the baseline, pending changes and rating drafts. Windows protects Trakt tokens for the current user. The MCP tools keep their sessions under `%LOCALAPPDATA%\BmhTrakt\Mcp`. IMDb's upstream importer stores a local cookie file. Douban encrypts its session cache. The installer uses the separate `BmhTrakt.Desktop` application directory. Release downloads contain the application and its dependencies.

## Build, test and publish

Use Windows x64 and the .NET 8 SDK. From a clean checkout, run the following in PowerShell.

```powershell
dotnet restore tests/BmhTrakt.Tests/BmhTrakt.Tests.csproj --locked-mode
dotnet run -c Release --no-restore --project tests/BmhTrakt.Tests/BmhTrakt.Tests.csproj
python tests/watch_adapters.py -v
./scripts/Build-Release.ps1
```

The packaging script writes a Windows installer, a full update package, the Velopack feed and SHA-256 checksums under `artifacts/releases/<version>/`. The update source is the GitHub repository URL in [Directory.Build.props](Directory.Build.props).

Build releases locally. Update the version, commit and push the matching `vX.Y.Z` tag. Check that the local checkout matches the tag and run `./scripts/Build-Release.ps1 -Version X.Y.Z`. Upload all four local files to a draft GitHub release and verify each uploaded SHA-256 digest before publishing it as the latest stable version.

## Code origins and rights

The reader, sync rules, matching logic, database, rating adapters and tray UI were written for BmhTrakt. Velopack provides installation and updates. Microsoft.Data.Sqlite uses SQLitePCLRaw and SQLite. AutoBlack is an optional external integration. The Trakt web project supplied the Trakt mark. Each dependency and asset has its source and terms listed in the [third-party notices](THIRD_PARTY_NOTICES.md).

Copyright © 2026 EvanStrange27. **All rights reserved** in the original project. Third-party materials retain their own terms. BmhTrakt uses Trakt but is not endorsed or certified by Trakt. [Project rights notice](LICENSE)
