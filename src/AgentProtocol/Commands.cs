using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BmhTrakt.Agent;

internal sealed record Argument(string Name, string Description, bool Required = true, string Type = "string",
    string[]? Choices = null, int Minimum = 0, int Maximum = int.MaxValue)
{
    public object Schema()
    {
        var schema = new Dictionary<string, object> { ["type"] = Type, ["description"] = Description };
        if (Choices is not null) schema["enum"] = Choices;
        if (Type == "integer") { schema["minimum"] = Minimum; schema["maximum"] = Maximum; }
        if (Type == "string") { schema["minLength"] = 1; schema["maxLength"] = 512; }
        return schema;
    }

    public bool Accepts(JsonElement value) => Type switch
    {
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= Minimum && n <= Maximum,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 512 } text &&
            !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl) && (Choices is null || Choices.Contains(text)) &&
            (Name != "version" || Regex.IsMatch(text, @"^[0-9]+\.[0-9]+\.[0-9]+\z")) &&
            (Name is not ("sha256" or "plan") || Regex.IsMatch(text, @"^[a-fA-F0-9]{64}\z"))
    };
}

internal sealed record Command(string Name, string Description, bool ReadOnly, bool Network, params Argument[] Arguments)
{
    private static readonly Argument Key = new("key", "待评分或待匹配列表返回的完整 key");
    private static readonly Argument Query = new("query", "改用此片名搜索", false);
    private static readonly Argument Show = new("show", "选择 Trakt 剧集候选的 showId，列出可选季度", false, "integer", Minimum: 1);
    private static readonly Argument Limit = new("limit", "每页条数，默认 20", false, "integer", Minimum: 1, Maximum: 100);
    private static readonly Argument Offset = new("offset", "跳过条数，默认 0", false, "integer");
    private static readonly Argument Version = new("version", "目标稳定版 X.Y.Z，取自 update check");
    private static readonly Argument Digest = new("sha256", "可选的完整更新包 SHA-256，必须与发布清单一致", false);
    private static readonly Argument Target = new("target", "唯一目标平台", Choices: ["imdb", "trakt", "douban"]);
    private static readonly Argument Scope = new("scope", "queued 已确认的剩余队列，pending 新的直接匹配，review 待核对的季度或单集匹配",
        Choices: ["queued", "pending", "review"]);
    private static readonly Argument Row = new("key", "仅此行或候选的完整 key，省略时包括所选范围全部项目", false);
    private static readonly Argument Plan = new("plan", "已核对且获用户授权的本地操作计划 SHA-256，计划变化时拒绝执行");
    public static readonly Command[] All =
    [
        new("status", "读取托盘运行版本、同步状态、待处理数量和更新状态，不启动应用", true, false),
        new("start", "启动已安装的 BmhTrakt，已运行时直接返回状态", false, false),
        new("quit", "安全退出空闲的托盘应用。有打开的窗口或操作进行时拒绝退出", false, false),
        new("sync", "按当前模式立即同步。live 可能写入观看进度、历史和待发评分，仅在用户要求实际同步时使用", false, true,
            new Argument("mode", "必须与 status 返回的当前模式一致，不切换设置", Choices: ["preview", "live"])),
        new("sync_last", "读取最近一次手动同步报告", true, false, Limit, Offset),
        new("sync_backfill", "补记旧版已读取的剧集。preview 列出当前单集，指定 key 后查询 Trakt 缺集。live 仅按授权的单剧计划补记并提醒评分",
            false, true, new Argument("mode", "先预览，获得授权后才能写入", Choices: ["preview", "live"]),
            new Argument("key", "预览返回的当前单集 key", false), Plan with { Required = false }, Limit, Offset),
        new("services", "读取三个服务上次的连接及登录状态，不返回凭据", true, false),
        new("services_check", "立即检查 Trakt、IMDb 和豆瓣连接及登录状态，不打开登录窗口", false, true),
        new("watch_status", "查看跨平台同步的进度、三端计数和差异摘要，不返回片名或账号", true, false),
        new("watch_restore", "核对三个账号并恢复匹配的本地预览，不重新扫描历史或提交标记", false, true),
        new("watch_scan", "开始三端观看历史只读预览，后台完成，不提交已看和评分。用 watch status 查看进度", false, true,
            new Argument("resolve", "是否联网补全条目匹配，默认是", false, "boolean")),
        new("watch_episodes", "用已有预览补查 IMDb 单集编号，只查询 IMDb 目录，不访问豆瓣或提交标记", false, true),
        new("watch_repair", "复核之前无法取得详情的 IMDb 单集编号，核对季集号、首播日或完整目录中唯一缺集，生成需确认候选，不提交标记", false, true),
        new("watch_list", "分页查看本地三端预览，可能包含片名和评分", true, false, Limit, Offset,
            new Argument("source", "只看该平台已看的条目及其展开的单集", false, Choices: ["all", "douban", "trakt", "imdb"]),
            new Argument("kind", "作品类型", false, Choices: ["all", "movie", "episode", "season", "unknown"]),
            new Argument("filter", "筛选条件", false, Choices: ["all", "pending", "review", "match", "failed", "deferred", "excluded", "deleted", "done"])),
        new("watch_plan", "从本地预览生成单平台操作计划和摘要，不访问网站", true, false, Target, Scope, Row),
        new("watch_apply", "按已核对的计划实际提交已看和缺失评分。仅限用户明确授权，review 需要确认匹配。通过 watch status 检查结果",
            false, true, Target, Scope, Row, Plan, new Argument("mode", "必须处于实际同步模式", Choices: ["live"])),
        new("watch_candidates", "从本地预览列出有独立证据的季度匹配候选和计划，仅供核对。计划涵盖所有分页", true, false, Row, Limit, Offset),
        new("watch_suggestions", "为待匹配行提供指定平台的参考候选，优先使用本地预览，可联网搜索。仅用于人工校对，不能直接确认计划", true, true, Key, Target, Query, Show, Limit, Offset),
        new("watch_dismiss", "按完整 key 从跨平台待匹配列表删除或恢复一行，保留已有待同步操作和平台记录", false, false, Key,
            new Argument("restore", "恢复已删除的待匹配行", false, "boolean")),
        new("watch_confirm", "仅在用户授权且已经核对候选后保存该计划的季度匹配，不向平台写入", false, false, Row, Plan),
        new("watch_login", "仅在用户要求时打开指定平台的登录窗口，由用户完成登录", false, true, Target),
        new("ratings_list", "列出近七天待评分项目及各平台已确认的个人评分，按最近观看排序", true, false, Limit, Offset),
        new("ratings_check", "查询指定项目的个人评分，在本地标记已评平台，不向平台提交评分", false, true, Key),
        new("matches_list", "列出尚未匹配到 Trakt 的条目", true, false, Limit, Offset,
            new Argument("deleted", "仅列出已删除的待匹配条目", false, "boolean")),
        new("matches_candidates", "按完整 key 查询 Trakt 作品或季度候选，不保存匹配或发起同步", true, true, Key, Query, Show, Limit, Offset),
        new("matches_delete", "仅从本机待匹配列表删除指定条目，不删除观看记录", false, false, Key),
        new("matches_restore", "将已删除的条目恢复到本机待匹配列表", false, false, Key),
        new("matches_set", "验证并保存指定待匹配条目的 Trakt 映射，不发起同步", false, true, Key,
            new Argument("trakt", "Trakt 数字 ID 或电影、剧集、季的官方链接")),
        new("open", "打开指定应用窗口。rating 需要待评分条目的 key", false, true,
            new Argument("view", "窗口名称", Choices: ["settings", "matches", "ratings", "rating", "watch", "about"]),
            Key with { Required = false }),
        new("schedule_set", "调整定时同步的启用状态或间隔，不改变预览或实际同步模式", false, false,
            new Argument("enabled", "是否启用定时同步", false, "boolean"),
            new Argument("minutes", "自动检查间隔（分钟）", false, "integer", Minimum: 1)),
        new("update_check", "检查官方 GitHub 最新稳定版，返回目标版本和校验值，不下载或重启", true, true),
        new("update_download", "下载并校验指定稳定版，暂不重启。下次正常启动也可能应用已下载版本", false, true, Version, Digest),
        new("update_apply", "应用已下载且校验通过的指定版本并重启，等待新进程报告目标版本", false, true, Version, Digest),
        new("update_install", "下载并校验指定稳定版，空闲时重启应用并核对实际运行版本", false, true, Version, Digest)
    ];

    public string Usage => Name.Replace('_', ' ') + string.Concat(Arguments.Select(arg =>
    {
        var value = arg.Choices is null ? arg.Type : string.Join("|", arg.Choices);
        var option = $"--{arg.Name} <{value}>";
        return arg.Required ? " " + option : " [" + option + "]";
    }));

    public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
    {
        type = "object", properties = Arguments.ToDictionary(p => p.Name, p => p.Schema()),
        required = Arguments.Where(p => p.Required).Select(p => p.Name).ToArray(), additionalProperties = false
    });

    public static Command? Find(string name) => Array.Find(All, item => item.Name == name);
}

internal sealed record Request(string Command, Dictionary<string, JsonElement> Arguments)
{
    public string? Text(string key) => Arguments.TryGetValue(key, out var v) ? v.GetString() : null;
    public int Number(string key, int fallback) => Arguments.TryGetValue(key, out var v) ? v.GetInt32() : fallback;

    public string? Validate()
    {
        var spec = Agent.Command.Find(Command);
        if (spec is null || Arguments is null) return "未知命令或参数缺失，请查看 --help。";
        if (Arguments.Keys.Any(key => !spec.Arguments.Any(arg => arg.Name == key))) return "不支持的参数。用法 " + spec.Usage;
        foreach (var arg in spec.Arguments)
            if (Arguments.TryGetValue(arg.Name, out var value) ? !arg.Accepts(value) : arg.Required)
                return $"参数 {arg.Name} 无效或缺失。用法 {spec.Usage}";
        if (Command == "schedule_set" && Arguments.Count == 0) return "请指定 enabled 或 minutes。";
        if (Command == "sync_backfill" && (Text("mode") == "live"
            ? Text("key") is null || Text("plan") is null : Text("plan") is not null))
            return "补记前请用 preview 查询。live 必须提供当前单集 key 和核对过的 plan。";
        if (Arguments.ContainsKey("show") && (Arguments.ContainsKey("query") || Text("target") is not (null or "trakt")))
            return "show 仅用于选择 Trakt 剧集，不能同时指定 query。";
        if (Command == "open" && (Text("view") == "rating") != Arguments.ContainsKey("key"))
            return "仅打开单个评分窗口时需要 key。";
        return null;
    }
}

internal sealed record Reply(bool Ok, string Code, string Message, JsonElement? Data = null)
{
    public static Reply Success(object data, string code = "ok", string message = "") =>
        new(true, code, message, JsonSerializer.SerializeToElement(data, Wire.Json));
    public static Reply Error(string code, string message) => new(false, code, message);
}
