using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace BmhTrakt;

// Keep the console/MCP process outside Velopack's replaceable "current" directory.
internal static class AgentInstall
{
    private const string FileName = "bmhtrakt-cli.exe";

    public static void Ensure()
    {
        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "agent", FileName);
            if (File.Exists(source)) Install(source, Path.Combine(LocalStore.AppData, "Agent"));
        }
        catch (Exception e) { Trace.TraceWarning("CLI setup failed: {0}", e.GetType().Name); }
    }

    internal static void Install(string source, string folder)
    {
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, FileName);
        foreach (var old in Directory.EnumerateFiles(folder, FileName + ".*.previous"))
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (File.Exists(target) && EqualFiles(source, target)) return;
        var path = target + "." + Guid.NewGuid().ToString("N");
        var staged = path + ".tmp";
        var previous = path + ".previous";
        try
        {
            File.Copy(source, staged);
            if (!EqualFiles(source, staged)) throw new IOException("CLI copy failed.");
            if (!File.Exists(target)) File.Move(staged, target);
            else
            {
                // An active stdio session can keep the old executable mapped until it disconnects.
                File.Move(target, previous);
                try { File.Move(staged, target); }
                catch { File.Move(previous, target); throw; }
            }
        }
        finally { if (File.Exists(staged)) File.Delete(staged); }
    }

    private static bool EqualFiles(string first, string second)
    {
        using var a = File.OpenRead(first);
        using var b = File.OpenRead(second);
        return a.Length == b.Length && SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b));
    }
}
