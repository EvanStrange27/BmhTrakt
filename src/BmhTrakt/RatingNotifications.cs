using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Windows.AppNotifications;

namespace BmhTrakt;

internal sealed class RatingNotifications : IDisposable
{
    public const string Group = "ratings";
    private readonly LocalStore store;
    private readonly Dispatcher dispatcher;
    private volatile bool disposed;
    private bool running;
    private bool requested;

    public RatingNotifications(LocalStore store, Dispatcher dispatcher)
    {
        this.store = store;
        this.dispatcher = dispatcher;
        store.RatingsChanged += QueueCleanup;
        QueueCleanup();
    }

    public static string Tag(Media media) => $"{(int)media.Kind}-{media.Id.ToString(CultureInfo.InvariantCulture)}";

    private void QueueCleanup()
    {
        if (!disposed) dispatcher.InvokeAsync(CleanAsync);
    }

    private async Task CleanAsync()
    {
        if (disposed) return;
        requested = true;
        if (running) return;
        running = true;
        try
        {
            while (requested && !disposed)
            {
                requested = false;
                var manager = AppNotificationManager.Default;
                var active = (await manager.GetAllAsync()).Where(item => item.Group == Group)
                    .Select(item => item.Tag).ToHashSet(StringComparer.Ordinal);
                if (active.Count == 0 || disposed) continue;
                var account = store.CurrentAccount;
                foreach (var draft in store.ReadDrafts().Where(item => item.FullyPublished()))
                {
                    if (disposed || store.CurrentAccount != account) break;
                    var tag = Tag(draft.Media);
                    if (active.Contains(tag) && store.FindDraft(draft.Media.Key)?.FullyPublished() == true)
                        await manager.RemoveByTagAndGroupAsync(tag, Group);
                }
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Windows rating notification could not be removed: {0}", error.Message);
        }
        finally { running = false; }
    }

    public void Dispose()
    {
        disposed = true;
        store.RatingsChanged -= QueueCleanup;
    }
}
