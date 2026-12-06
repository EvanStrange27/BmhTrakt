# Third-party code, services and artwork

BmhTrakt was extracted from a larger local workspace as a standalone Windows application. The recent-history reader, completion and gap rules, Trakt client, database schema, tray UI, account checks, rating forms, website adapters, tests and purple sync icon were written for this application. The project does not inherit application code from another media player, Trakt client, torrent utility or browser extension. The copyright notice in [LICENSE](LICENSE) covers the original work.

## Components used to build or run the application

| Upstream | Relationship to BmhTrakt | Terms and source |
| --- | --- | --- |
| Velopack 1.2.161 | The NuGet client reads the GitHub release feed. The pinned `vpk` tool builds the installer and includes the upstream updater. BmhTrakt supplies the tray interaction and update policy. | [Tagged source](https://github.com/velopack/velopack/tree/92d6a1c91716729d449034df5c50307dcce39493) · [MIT license](notices/Velopack-LICENSE.txt) |
| Microsoft.Data.Sqlite and Microsoft.Data.Sqlite.Core 8.0.28 | The SQLite provider from the EF Core repository provides the application's database connection. | [EF Core source](https://github.com/dotnet/efcore/tree/v8.0.28/src/Microsoft.Data.Sqlite.Core) · [MIT license](notices/EFCore-LICENSE.txt) |
| SQLitePCLRaw 2.1.6 and SQLite | The provider pulls in the SQLitePCLRaw bindings, provider and bundled native SQLite engine. | [SQLitePCLRaw source](https://github.com/ericsink/SQLitePCL.raw/tree/v2.1.6) · [Apache-2.0](notices/SQLitePCLRaw-LICENSE.txt) · [SQLite public-domain dedication](https://sqlite.org/copyright.html) |
| Microsoft Windows App SDK 1.8.260921001 | Self-contained Windows App SDK components supply native notification delivery and app activation. Windows SDK BuildTools participate in the build. | [Windows App SDK](https://github.com/microsoft/WindowsAppSDK) · [Package license and component notices](notices/INDEX.md) |
| ModelContextProtocol.Core 2.4.1 | The C# client exchanges requests with the two separately installed local MCP servers. | [C# SDK source](https://github.com/modelcontextprotocol/csharp-sdk/tree/v2.4.1) · [Upstream license](notices/ModelContextProtocol-LICENSE.txt) |
| Microsoft Edge WebView2 SDK 1.0.3179.45 | The Windows App SDK supplies this dependency. BmhTrakt uses it to read public audience scores. | [Microsoft WebView2](https://learn.microsoft.com/microsoft-edge/webview2/) · [SDK license](notices/Microsoft.Web.WebView2-LICENSE.txt) · [SDK notices](notices/Microsoft.Web.WebView2-NOTICE.txt) |
| .NET 8 Desktop, WPF and Windows Forms | External Microsoft runtime for the desktop UI. The package graph also includes System.Memory and System.Numerics.Tensors. | [.NET runtime](https://github.com/dotnet/runtime) · [WPF](https://github.com/dotnet/wpf) · [Windows Forms](https://github.com/dotnet/winforms) · [Package notices](notices/INDEX.md) |

The [application lockfile](src/BmhTrakt/packages.lock.json) records the direct and transitive NuGet versions and content hashes. The [notice index](notices/INDEX.md) maps the original notices to each package. The installer includes these notices beside the executable.

## Service marks and external integrations

- **Trakt.** The unmodified `Trakt.png` is the violet disc supplied in the Trakt web repository. This image is the only file taken from that project. Trakt retains its brand rights. BmhTrakt uses Trakt but is not endorsed or certified by Trakt. [Exact source image](https://github.com/trakt/trakt-web/blob/905ba51effb6975a35234f4968e00f2185a0340d/projects/client/static/email/brand/mark-violet-disc.png) · [Upstream license](notices/Trakt-Web-LICENSE.txt) · [Trakt API use policy](https://developer.trakt.tv/docs/api-use-policy)
- **IMDb and Douban.** The service icons identify the respective destinations in the account and rating windows. They come from the services' own sites and remain the property of their respective owners. BmhTrakt sends requests to two separately installed open-source MCP servers. [IMDb Personal MCP](https://github.com/TimurKutsenko/imdb-personal-mcp) · [Douban CLI MCP](https://github.com/AaronZ345/douban-cli/tree/v0.3.0) · [IMDb brand assets](https://brand.imdb.com/imdb) · [Douban icon](https://movie.douban.com/favicon.ico)
- **NetEase BaoMiHua.** A separately installed client exposes its Recent Watching page through Windows UI Automation. No NetEase or `bmh-cli` code or binary is included.
- **AutoBlack.** This optional, separately installed application supplies the blackout overlay. BmhTrakt's own Win32 reader checks the ownership, style and physical bounds of its visible windows. No AutoBlack source or executable is incorporated. [AutoBlack project](https://github.com/EvanStrange27/AutoBlack)
