using System.Globalization;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BmhTrakt.Agent;

internal static class Program
{
    private static readonly string Version = typeof(Program).Assembly.GetName().Version!.ToString(3);

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["mcp"])
        {
            try { await ServeAsync(); return 0; }
            catch (Exception e) { Console.Error.WriteLine("MCP server failed: " + e.GetType().Name); return 1; }
        }
        if (args is ["--version"]) { Console.WriteLine(Version); return 0; }
        if (args is [] or ["--help"] or ["-h"] or ["help"])
        {
            Console.WriteLine($"BmhTrakt CLI {Version} · JSON (UTF-8)\n");
            foreach (var c in Command.All) Console.WriteLine($"  {c.Usage}\n    {c.Description}");
            Console.WriteLine("  mcp\n    通过标准输入输出运行 MCP 服务");
            return 0;
        }
        var request = Parse(args);
        var reply = request is null ? Reply.Error("invalid_arguments", "无效的命令或参数，请查看 --help。")
            : await AgentClient.ExecuteAsync(request, default);
        Console.WriteLine(JsonSerializer.Serialize(reply, Wire.Json));
        return reply.Ok ? 0 : reply.Code == "invalid_arguments" ? 2 : 1;
    }

    private static Request? Parse(string[] args)
    {
        var words = args.TakeWhile(arg => !arg.StartsWith("--", StringComparison.Ordinal)).ToArray();
        var spec = Command.Find(string.Join("_", words));
        if (spec is null) return null;
        var parsed = new Dictionary<string, JsonElement>();
        for (int i = words.Length; i < args.Length; i++)
        {
            if (args[i] == "--json") continue;
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 == args.Length) return null;
            var name = args[i][2..];
            var field = spec.Arguments.FirstOrDefault(p => p.Name == name);
            if (field is null) return null;
            var raw = args[++i];
            object value = field.Type switch
            {
                "integer" when int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int n) => n,
                "boolean" when bool.TryParse(raw, out bool b) => b,
                _ => raw
            };
            if (!parsed.TryAdd(name, JsonSerializer.SerializeToElement(value))) return null;
        }
        return new(spec.Name, parsed);
    }

    private static async Task ServeAsync()
    {
        var tools = Command.All.Select(c => new Tool
        {
            Name = "bmhtrakt_" + c.Name, Description = c.Description, InputSchema = c.InputSchema,
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = c.ReadOnly, OpenWorldHint = c.Network,
                DestructiveHint = c.Name is "sync" or "sync_backfill" or "quit" or "matches_set" or "matches_delete" or "watch_dismiss" or
                    "schedule_set" or "update_apply" or "update_install",
                IdempotentHint = c.ReadOnly
            }
        }).ToList();
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "bmhtrakt", Version = Version },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = tools }),
                CallToolHandler = async (context, stop) =>
                {
                    var parameters = context.Params!;
                    var name = parameters.Name.StartsWith("bmhtrakt_", StringComparison.Ordinal) ? parameters.Name["bmhtrakt_".Length..] : "";
                    var response = await AgentClient.ExecuteAsync(new(name, parameters.Arguments is null ? new() :
                        parameters.Arguments.ToDictionary(entry => entry.Key, entry => entry.Value)), stop);
                    var json = JsonSerializer.SerializeToElement(response, Wire.Json);
                    return new CallToolResult
                    {
                        IsError = !response.Ok, StructuredContent = json,
                        Content = [new TextContentBlock { Text = json.GetRawText() }]
                    };
                }
            }
        };
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync();
    }
}
