using System.Windows.Threading;

namespace StreamOrchestra.App.Services;

internal sealed class AppStateSaveQueue
{
    private readonly DispatcherTimer timer;
    private readonly Action save;
    private readonly Action<Exception> report;
    private bool dirty;

    public AppStateSaveQueue(Action save, Action<Exception> report, DispatcherTimer timer)
    {
        this.timer = timer;
        this.save = save;
        this.report = report;
        timer.Tick += (_, _) => Flush();
    }

    public void Queue()
    {
        dirty = true;
        timer.Stop();
        timer.Start();
    }

    public void Suspend()
    {
        timer.Stop();
        dirty = false;
    }

    public void Flush(bool force = false)
    {
        timer.Stop();
        if (!dirty && !force) return;
        try
        {
            save();
            dirty = false;
        }
        catch (Exception ex)
        {
            dirty = true;
            report(ex);
            if (force) throw;
        }
    }
}
