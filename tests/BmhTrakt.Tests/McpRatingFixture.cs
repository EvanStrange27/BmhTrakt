using System.Text;
using System.Text.Json;

internal static partial class McpRatingChecks
{
    public static async Task ServeAsync()
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        var imdb = new Dictionary<string, int>();
        var douban = new Dictionary<string, (int Rating, string Comment)>();
        var tools = new[] { "auth_status", "search_titles", "get_my_rating", "set_my_rating",
            "douban_query", "douban_records", "douban_record_get", "douban_record_edit" };

        object Record(string id)
        {
            var found = douban.TryGetValue(id, out var saved);
            return new { id, kind = "movie", status = found ? "collect" : "none",
                rating = found ? (int?)saved.Rating : null, comment = found ? saved.Comment : "" };
        }

        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var input = JsonDocument.Parse(line);
            var request = input.RootElement;
            if (!request.TryGetProperty("id", out var requestId)) continue;
            var method = request.GetProperty("method").GetString();
            object result;
            if (method == "initialize")
                result = new { protocolVersion = "2025-11-25", capabilities = new { tools = new { } },
                    serverInfo = new { name = "test-ratings", version = "1" } };
            else if (method == "tools/list")
                result = new { tools = tools.Select(name => new { name, inputSchema = new { type = "object" } }) };
            else
            {
                var parameters = request.GetProperty("params");
                var name = parameters.GetProperty("name").GetString();
                var args = parameters.GetProperty("arguments");
                string Read(string field) => args.TryGetProperty(field, out var value) ? value.GetString() ?? "" : "";
                var id = Read("id");
                var titleId = Read("title_id");
                object value;
                bool textOnly = false;
                switch (name)
                {
                    case "auth_status":
                        value = new { authenticated = true };
                        break;
                    case "search_titles":
                        value = new { result = new[] { new { id = "tt1234567", title = "Example", year = 2026, type = "movie" } } };
                        break;
                    case "get_my_rating":
                        bool hasRating = imdb.TryGetValue(titleId, out var stars);
                        textOnly = titleId == "tt0000099" && !hasRating;
                        value = textOnly
                            ? new { id = titleId, type = "TV Episode", title = "Example" }
                            : new { id = titleId, type = titleId == "tt0000099" ? "TV Episode" : "Movie", title = "Example",
                                myRating = hasRating ? (int?)stars : null };
                        break;
                    case "set_my_rating":
                        int rating = args.GetProperty("rating").GetInt32();
                        imdb[titleId] = rating;
                        if (rating == 8) continue;
                        value = new { id = titleId, rating };
                        break;
                    case "douban_query":
                        value = Read("operation") == "search"
                            ? new { items = new[] { new { id = "101", title = "例子", year = "2026" } } }
                            : new { id = Read("query"), title = "例子", episodes_count = Read("query") == "102" ? 8 : 0 };
                        break;
                    case "douban_records":
                        value = new { metadata = new { userId = "mock", partial = false } };
                        break;
                    case "douban_record_get":
                        if (id == "104")
                        {
                            result = new { isError = true, content = new[] { new { type = "text",
                                text = "无法验证本地登录态，已阻止本次操作：Network request failed for https://hidden.example/" } } };
                            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = requestId, result }));
                            continue;
                        }
                        value = id == "103" ? new { id, kind = "movie", status = "collect" } : Record(id);
                        break;
                    case "douban_record_edit":
                        if (id == "103" || douban.ContainsKey(id)) throw new InvalidOperationException("unexpected Douban write");
                        if (args.GetProperty("dryRun").GetBoolean() || Read("status") != "collect")
                            throw new InvalidOperationException("wrong Douban write arguments");
                        var comment = args.TryGetProperty("comment", out var supplied) ? supplied.GetString()! :
                            douban.TryGetValue(id, out var old) ? old.Comment : "";
                        douban[id] = (args.GetProperty("rating").GetInt32(), comment);
                        value = new { verified = true, dryRun = false, after = Record(id) };
                        break;
                    default:
                        throw new InvalidOperationException(name);
                }
                result = textOnly
                    ? new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(value) } } }
                    : new { content = Array.Empty<object>(), structuredContent = value };
            }
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = requestId, result }));
        }
    }
}
