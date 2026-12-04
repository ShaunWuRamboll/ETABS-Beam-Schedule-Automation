using System.Reflection;
using System.Runtime.ExceptionServices;
using BeamSchedulePlugin;
using CSiAPIv1;

internal static class BeamScheduleFormTests
{
    internal static void Run()
    {
        CheckMappingExportDescription();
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
                    try
                    {
                        CheckZoneAlignment(form);
                        CheckMergedMappingTab(form);
                        await CheckExportLifecycle(form);
                    }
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

    private static void CheckMappingExportDescription()
    {
        var e1 = new MappingBeam("E1", new(0, 0, 0), new(100, 0, 0), Level: "Story1");
        var e2 = e1 with { Reference = "E2" };
        var r1 = e1 with { Reference = "R1", Level = "1st Storey" };
        var r2 = r1 with { Reference = "R2" };
        var r3 = r1 with { Reference = "R3", Level = "2nd Storey" };
        var revit = new RevitScheduleData("revit.xlsx", new[] { r1, r2, r3 },
            new[] { new SkippedMappingBeam("R4", 4, "Coincident or invalid endpoints") });
        var mapping = new RevitMappingResult(revit, new[] { e1, e2 }, Array.Empty<SkippedMappingBeam>(),
            default(BeamPoint), Array.Empty<BeamMappingPair>(), Array.Empty<TranslationScore>())
        {
            Links = new[]
            {
                new MappingLink(e1, r1, 7, "M1", false, new()),
                new MappingLink(e1, r2, 7, "M1", false, new())
            },
            VisualCandidates = new[]
            {
                new MappingAmbiguity(5, e2, r1, "Review", new()),
                new MappingAmbiguity(5, e2, r3, "Review", new())
            }
        };
        string all = BeamScheduleForm.MappingExportDescription(mapping, "review.pptx");
        Check(all.Contains("Matched: 1 ETABS / 2 Revit beams.")
            && all.Contains("Unmatched: 1 ETABS / 1 Revit beams.")
            && all.Contains("Assigned segment links: 2 (not distinct beams).")
            && all.Contains("Visual review: 2 candidate pairs requiring a manual decision.")
            && all.Contains("Skipped: 1 row (ETABS 0, Revit 1).")
            && all.Contains("Revit: 1 - Coincident or invalid endpoints")
            && all.Contains("Review deck: review.pptx"),
            "The completion message must distinguish beam counts, links, candidates and skipped reasons.");
        string filtered = BeamScheduleForm.MappingExportDescription(mapping, "review.pptx", "1st Storey");
        Check(filtered.Contains("Visual review: 1 candidate pair requiring a manual decision in the selected level.")
            && filtered.Contains("Unmatched: 1 ETABS / 1 Revit beams."),
            "The review count must follow the deck level filter while mapping counts remain full-model.");
        string noSkipped = BeamScheduleForm.MappingExportDescription(mapping with
        {
            Revit = revit with { Skipped = Array.Empty<SkippedMappingBeam>() }
        }, "review.pptx");
        Check(noSkipped.Contains("Skipped: 0 rows."), "Exports without skipped rows must report zero.");
    }

    private static void CheckZoneAlignment(BeamScheduleForm form)
    {
        Check(form.Text == "RB Beam Schedule Automation", "The plugin window title is incorrect.");
        var controls = Descendants(form).ToArray();
        var originalSize = form.Size;
        foreach (var size in new[] { originalSize, new System.Drawing.Size(620, 560), new System.Drawing.Size(1000, 900) })
        {
            form.Size = size;
            form.PerformLayout();
            var inputCenters = new List<int>();
            foreach (string name in new[] { "I-end zone fraction", "Middle zone fraction", "J-end zone fraction" })
            {
                var label = controls.OfType<Label>().Single(control => control.Text == name);
                var section = (TableLayoutPanel)label.Parent!;
                var input = section.GetControlFromPosition(1, section.GetRow(label))!;
                int labelCenter = label.Top + label.Height / 2;
                int inputCenter = input.Top + input.Height / 2;
                inputCenters.Add(inputCenter);
                Check(Math.Abs(labelCenter - inputCenter) <= 2,
                    $"{name} label and input are vertically misaligned: {labelCenter} vs {inputCenter}.");
            }
            Check(Math.Abs((inputCenters[1] - inputCenters[0]) - (inputCenters[2] - inputCenters[1])) <= 1,
                $"Zone inputs must be equally spaced vertically; centers were {string.Join(", ", inputCenters)}.");
        }
        form.Size = originalSize;
    }

    private static void CheckMergedMappingTab(BeamScheduleForm form)
    {
        var tabs = Descendants(form).OfType<TabControl>().Single();
        Check(tabs.TabPages.Cast<TabPage>().Select(page => page.Text).SequenceEqual(new[]
        {
            "Scope and zones", "Reinforcement", "Revit mapping setting", "Post-review"
        }), "Workbook selection and mapping thresholds must share one tab.");
        tabs.SelectedIndex = 2;
        form.PerformLayout();
        var page = tabs.SelectedTab!;
        var controls = Descendants(page).ToArray();
        var headings = controls.OfType<Label>().ToArray();
        var output = headings.Single(label => label.Text == "Schedule output").Parent!;
        var thresholds = headings.Single(label => label.Text == "Mapping thresholds").Parent!;
        var included = headings.Single(label => label.Text == "Included information").Parent!;
        var workbookLabel = headings.Single(label => label.Text == "Revit beam schedule (.xlsx)");
        var workbookSection = (TableLayoutPanel)output;
        var workbookInput = workbookSection.GetControlFromPosition(1, workbookSection.GetRow(workbookLabel))!;
        Check(workbookInput.Width >= form.ClientSize.Width / 2,
            $"The Revit workbook path field must use at least half the default window width; input={workbookInput.Width}, window={form.ClientSize.Width}, section={output.Width}, columns={string.Join(", ", workbookSection.GetColumnWidths())}.");
        Check(output.Parent == thresholds.Parent && thresholds.Parent == included.Parent
            && output.Bottom <= thresholds.Top && thresholds.Bottom <= included.Top,
            "Mapping thresholds must sit between workbook selection and included information.");
        var workbookButtons = controls.OfType<Button>().Single(button => button.Text == "Browse...").Parent!;
        int selectorBottom = output.Top + workbookButtons.Bottom;
        Check(thresholds.Top - selectorBottom <= 40,
            $"Mapping thresholds must follow the selector without unused space; gap was {thresholds.Top - selectorBottom}px.");
        Check(!headings.Any(label => label.Text.StartsWith("Mapping follows seven ordered")
            || label.Text.StartsWith("Optional Revit mapping adds")),
            "The removed mapping explanations must not appear on the merged tab.");
        var thresholdInputs = thresholds.Controls.OfType<TextBox>().ToArray();
        Check(thresholdInputs.Length == 8, "All eight editable mapping thresholds must remain available.");
        string original = thresholdInputs[0].Text;
        thresholdInputs[0].Text = "123";
        controls.OfType<Button>().Single(button => button.Text == "Reset to defaults").PerformClick();
        Check(thresholdInputs[0].Text == original, "Reset to defaults must still work on the merged tab.");
        Check(controls.OfType<Button>().Single(button => button.Text == "Map two workbooks and export review").Enabled,
            "Workbook review export must remain available.");
        tabs.SelectedIndex = 0;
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
