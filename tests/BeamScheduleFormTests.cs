using System.Reflection;
using System.Runtime.ExceptionServices;
using BeamSchedulePlugin;
using CSiAPIv1;

internal static class BeamScheduleFormTests
{
    internal static void Run()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var model = DispatchProxy.Create<cSapModel, ModelProxy>();
                ((ModelProxy)(object)model).Stories = DispatchProxy.Create<cStory, StoryProxy>();
                using var form = new BeamScheduleForm(model)
                {
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    Location = new System.Drawing.Point(-30000, -30000)
                };
                form.Shown += async (_, _) =>
                {
                    try { await CheckExportLifecycle(form); }
                    catch (Exception ex) { failure = ex; }
                    finally { form.Close(); }
                };
                Application.Run(form);
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30)))
            throw new InvalidOperationException("Export progress UI test timed out.");
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        Console.WriteLine("Export progress UI tests passed.");
    }

    private static async Task CheckExportLifecycle(BeamScheduleForm form)
    {
        int uiThread = Environment.CurrentManagedThreadId;
        var controls = Descendants(form).ToArray();
        var progress = controls.OfType<ProgressBar>().Single();
        var tabs = controls.OfType<TabControl>().Single();
        var close = controls.OfType<Button>().Single(button => button.Text == "Close");
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timer = new System.Windows.Forms.Timer { Interval = 20 };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                Check(progress.Visible && progress.Style == ProgressBarStyle.Marquee
                    && progress.MarqueeAnimationSpeed > 0
                    && controls.OfType<Label>().Any(label => label.Visible && label.Text == "Testing export..."),
                    "An active export must show an animated progress bar and its stage.");
                Check(!tabs.Enabled && !close.Enabled, "Export controls must be disabled while work is pending.");
                bool rejected = false;
                try { await form.RunExportAsync("Duplicate", () => Task.FromResult(0)); }
                catch (InvalidOperationException) { rejected = true; }
                Check(rejected && progress.Visible, "A concurrent export must not hide or replace the active progress.");
                form.Close();
                Check(!form.IsDisposed && form.Visible, "Closing must not dispose the form during an export.");
                completion.SetResult(42);
            }
            catch (Exception ex) { completion.SetException(ex); }
        };
        int result = await form.RunExportAsync("Testing export...", () =>
        {
            Check(Environment.CurrentManagedThreadId == uiThread, "ETABS work must start on the UI thread.");
            timer.Start();
            return completion.Task;
        });
        Check(result == 42 && Environment.CurrentManagedThreadId == uiThread,
            "The export must preserve its result and resume on the UI thread.");
        Check(!progress.Visible && tabs.Enabled && close.Enabled && !form.UseWaitCursor,
            "Successful exports must restore the controls and hide progress.");

        var expected = new IOException("Export failure");
        bool propagated = false;
        try { await form.RunExportAsync<int>("Failing export...", () => Task.FromException<int>(expected)); }
        catch (IOException ex) when (ReferenceEquals(ex, expected)) { propagated = true; }
        Check(propagated && !progress.Visible && tabs.Enabled && close.Enabled && !form.UseWaitCursor,
            "Failed exports must propagate the error and restore the UI.");
        Check(await form.RunExportAsync("Next export...", () => Task.Run(() => 7)) == 7,
            "Another export must be possible after a failure.");
    }

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
