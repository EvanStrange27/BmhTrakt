using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BmhTrakt.Agent;

namespace BmhTrakt;

internal static class AgentServer
{
    public static Task RunAsync(string name, Func<Request, Task<Reply>> handle, Action exitAfterReply, CancellationToken stop) =>
        Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ListenAsync(name, handle, exitAfterReply, stop)));

    private static async Task ListenAsync(string name, Func<Request, Task<Reply>> handle, Action exitAfterReply, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, Wire.Options);
                await pipe.WaitForConnectionAsync(stop);
                using var io = CancellationTokenSource.CreateLinkedTokenSource(stop);
                io.CancelAfter(TimeSpan.FromSeconds(5));
                Reply reply;
                try
                {
                    var request = await Wire.ReadAsync<Request>(pipe, Wire.RequestLimit, io.Token);
                    io.CancelAfter(Timeout.Infinite);
                    reply = request.Validate() is string error ? Reply.Error("invalid_arguments", error) : await handle(request);
                }
                catch (Exception error) when (error is JsonException or InvalidDataException)
                { reply = Reply.Error("invalid_request", "无法解析请求。"); }
                catch (Exception) when (!stop.IsCancellationRequested)
                { reply = Reply.Error("operation_failed", "操作失败，请检查连接或应用状态。"); }

                io.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    try { await Wire.WriteAsync(pipe, reply, Wire.ResponseLimit, io.Token); }
                    catch (InvalidDataException)
                    { await Wire.WriteAsync(pipe, Reply.Error("too_large", "请减少每页条数。"), Wire.ResponseLimit, io.Token); }
                    if (reply.Code is "restarting" or "quitting")
                        await pipe.ReadExactlyAsync(new byte[1], io.Token);
                }
                finally
                {
                    // The updater may already be waiting for us. Exit even if the caller disconnected.
                    if (reply.Code is "restarting" or "quitting") exitAfterReply();
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { if (!stop.IsCancellationRequested) await Task.Delay(150); }
            catch (Exception e)
            {
                Trace.TraceWarning("Agent pipe unavailable: {0}", e.GetType().Name);
                await Task.Delay(2000);
            }
        }
    }
}
