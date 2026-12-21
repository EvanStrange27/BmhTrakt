using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt.Agent;

internal static class Wire
{
    public static readonly string Name = PipeName();
    public const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    public const int RequestLimit = 16384;
    public const int ResponseLimit = 1024 * 1024;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = 16
    };

    private static string PipeName()
    {
        using var user = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        return $"BmhTrakt.Desktop.v1.{user.User!.Value}.{process.SessionId}";
    }

    public static async Task WriteAsync<T>(Stream stream, T value, int limit, CancellationToken stop)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (payload.Length > limit) throw new InvalidDataException("消息过大，请减少每页条数。");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, stop);
        await stream.WriteAsync(payload, stop);
        await stream.FlushAsync(stop);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, int limit, CancellationToken stop)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, stop);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > limit) throw new InvalidDataException("无效的消息长度。");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, stop);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("无效的消息。");
    }
}
