using CSiAPIv1;
using System.Globalization;

namespace BeamSchedulePlugin;

internal sealed class BeamScheduleForm : Form
{
    private readonly ComboBox scope;
    private readonly ComboBox story;
    private readonly TextBox groups;
    private readonly ComboBox spacingMode;
    private readonly TextBox spacing;
    private readonly cSapModel model;
    private readonly TextBox zoneI;
    private readonly TextBox zoneMiddle;
    private readonly TextBox zoneJ;
    private readonly TextBox cover, barDiameters, maxLayers, verticalSpacing;
    private readonly TextBox linkDiameters, linkLegs, minLinkSpacing, maxLinkSpacing, linkSpacingStep;
    private readonly TextBox revitWorkbook;
    private readonly TextBox reviewedWorkbook;
    private readonly CheckBox allowOneToManyTest;
    private readonly TabControl tabs;
    private readonly FlowLayoutPanel buttons;
    private readonly TableLayoutPanel progressPanel;
    private readonly ProgressBar exportProgress;
    private readonly Label exportStatus;
    private bool isExporting;
    private readonly Dictionary<string, (TextBox Input, string DefaultText)> mappingSettings = new();

    public BeamScheduleForm(cSapModel model)
    {
        this.model = model;
        Text = "RB Beam Schedule Automation";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(780, 760);
        MinimumSize = new Size(620, 560);
        AutoScaleMode = AutoScaleMode.Font;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            ColumnCount = 1,
            RowCount = 4
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var notice = new Label
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            MaximumSize = new Size(700, 0),
            Padding = new Padding(0, 0, 0, 10),
            Text = "Draft schedule: torsion is excluded from proposals and ratios. Reinforcement, torsion "
                + "and detailing require engineering review."
        };
        layout.Controls.Add(notice, 0, 0);

        tabs = new TabControl { Dock = DockStyle.Fill };
        layout.Controls.Add(tabs, 0, 1);

        var scopePage = CreatePage("Scope and zones", tabs);
        var scopeSection = CreateSection("Beam selection");
        scopePage.Controls.Add(scopeSection);
        scope = AddChoice(scopeSection, "Include", "All beams", "Selected beams", "Specified groups");
        story = AddChoice(scopeSection, "Level", "All levels");
        foreach (string name in BeamDemandExport.ReadStoryNames(model)) story.Items.Add(name);
        AddNote(scopeSection, "The level filter applies to the chosen beam selection. Levels use ETABS story assignments.");

        var groupSection = CreateSection("Specified groups");
        scopePage.Controls.Add(groupSection);
        AddNote(groupSection, "Select 'Specified groups' above, then enter one ETABS group name per line. Beams in multiple groups are exported once.");
        groups = new TextBox
        {
            AccessibleName = "ETABS group names, one per line",
            Multiline = true,
            Height = 72,
            Dock = DockStyle.Fill,
            ScrollBars = ScrollBars.Vertical
        };
        AddWideControl(groupSection, groups);
        scope.SelectedIndexChanged += (_, _) => groups.Enabled = scope.SelectedIndex == 2;
        groups.Enabled = false;

        var zoneSection = CreateSection("Demand zones");
        scopePage.Controls.Add(zoneSection);
        AddNote(zoneSection, "All beams use three positive fractions totaling 1; there is no separate cantilever zoning. Boundaries use clear length between ETABS offsets, not bar cut-off lengths.");
        zoneI = AddText(zoneSection, "I-end zone fraction", "0.25", singleLine: true);
        zoneMiddle = AddText(zoneSection, "Middle zone fraction", "0.50", singleLine: true);
        zoneJ = AddText(zoneSection, "J-end zone fraction", "0.25", singleLine: true);
        foreach (var input in new[] { zoneI, zoneMiddle, zoneJ })
        {
            var rowStyle = zoneSection.RowStyles[zoneSection.GetRow(input)];
            rowStyle.SizeType = SizeType.Percent;
            rowStyle.Height = 100f / 3;
        }

        var rebarPage = CreatePage("Reinforcement", tabs);
        var barsSection = CreateSection("Longitudinal bars");
        rebarPage.Controls.Add(barsSection);
        AddNote(barsSection, "Excel exports use these settings to generate automatic draft reinforcement proposals.");
        cover = AddText(barsSection, "Cover to outside of links (mm)", "35");
        barDiameters = AddText(barsSection, "Allowed bar diameters in preference order (mm)", "16, 20, 25, 32, 40");
        maxLayers = AddText(barsSection, "Maximum number of layers", "3");
        spacingMode = AddChoice(barsSection, "Horizontal spacing basis",
            "Minimum clear spacing", "Minimum centre-to-centre spacing");
        spacing = AddText(barsSection, "Horizontal spacing (mm)", "25");
        verticalSpacing = AddText(barsSection, "Minimum vertical clear spacing (mm)", "25");
        AddNote(barsSection, "Diameters are tried in entered order; single-layer options take precedence. Check spacing and other detailing rules for your project.");

        var linksSection = CreateSection("Shear links");
        rebarPage.Controls.Add(linksSection);
        linkDiameters = AddText(linksSection, "Allowed link diameters in preference order (mm)", "10, 12, 16, 20");
        linkLegs = AddText(linksSection, "Allowed effective leg counts (comma-separated)", "2, 3, 4, 5");
        maxLinkSpacing = AddText(linksSection, "Maximum link spacing (mm)", "300");
        minLinkSpacing = AddText(linksSection, "Minimum link spacing (mm)", "100");
        linkSpacingStep = AddText(linksSection, "Link spacing increment (mm)", "50");
        AddNote(linksSection, "One outer link is two effective legs; each additional hook is one. Check hook anchorage and project detailing rules.");

        var outputPage = CreatePage("Revit mapping setting", tabs);
        var outputSection = CreateSection("Schedule output");
        outputSection.AutoSizeMode = AutoSizeMode.GrowOnly;
        outputSection.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 100);
        outputPage.Controls.Add(outputSection);
        outputPage.Layout += (_, _) => outputSection.MinimumSize = new Size(
            Math.Max(480, outputPage.ClientSize.Width - outputPage.Padding.Horizontal
                - SystemInformation.VerticalScrollBarWidth - 8), 0);
        AddNote(outputSection, "Excel: one row per beam with area ratios. CSV: station data only.");
        revitWorkbook = AddText(outputSection, "Revit beam schedule (.xlsx)", "");
        var workbookLabel = outputSection.GetControlFromPosition(0, outputSection.GetRow(revitWorkbook))!;
        outputSection.ColumnStyles[0] = new ColumnStyle(SizeType.Absolute,
            workbookLabel.PreferredSize.Width + workbookLabel.Margin.Horizontal);
        var mappingButtons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        var browseRevit = new Button { Text = "Browse...", AutoSize = true };
        browseRevit.Click += (_, _) => BrowseRevitWorkbook();
        var clearRevit = new Button { Text = "Clear", AutoSize = true };
        clearRevit.Click += (_, _) => revitWorkbook.Clear();
        mappingButtons.Controls.Add(browseRevit);
        mappingButtons.Controls.Add(clearRevit);
        AddWideControl(outputSection, mappingButtons);
        var mappingSection = CreateSection("Mapping thresholds");
        outputPage.Controls.Add(mappingSection);
        var defaults = RevitMappingOptions.Default;
        void MappingField(string name, string label, double value)
        {
            string defaultText = value.ToString("R", CultureInfo.InvariantCulture);
            mappingSettings.Add(name, (AddText(mappingSection, label, defaultText, singleLine: true), defaultText));
        }
        MappingField(nameof(defaults.EndpointTolerance), "Endpoint / 3D axis tolerance (mm)", defaults.EndpointTolerance);
        MappingField(nameof(defaults.Angle), "Angle / 3D axis direction (degrees)", defaults.Angle);
        MappingField(nameof(defaults.MinLongCoverage), "Minimum long-span projection coverage", defaults.MinLongCoverage);
        MappingField(nameof(defaults.MinShortCoverage), "Minimum short-span projection coverage", defaults.MinShortCoverage);
        MappingField(nameof(defaults.ReviewLateral), "Maximum lateral offset (mm)", defaults.ReviewLateral);
        MappingField(nameof(defaults.ReviewVertical), "Maximum vertical offset (mm)", defaults.ReviewVertical);
        MappingField(nameof(defaults.EndLimit), "Maximum one-to-one / chain-end extension (mm)", defaults.EndLimit);
        MappingField(nameof(defaults.SplitOverhang), "Maximum ETABS group outer extension: many-to-one (mm)", defaults.SplitOverhang);
        var resetMapping = new Button { Text = "Reset to defaults", AutoSize = true };
        resetMapping.Click += (_, _) =>
        {
            foreach (var (input, defaultText) in mappingSettings.Values) input.Text = defaultText;
        };
        AddWideControl(mappingSection, resetMapping);
        var workbookReview = new Button { Text = "Map two workbooks and export review", AutoSize = true };
        workbookReview.Click += ExportWorkbookReview;
        AddWideControl(mappingSection, workbookReview);
        int labelWidth = mappingSettings.Values.Select(setting =>
        {
            var label = mappingSection.GetControlFromPosition(0, mappingSection.GetRow(setting.Input))!;
            return label.PreferredSize.Width + label.Margin.Horizontal;
        }).Max();
        mappingSection.ColumnStyles[0] = new ColumnStyle(SizeType.Absolute, labelWidth);
        mappingSection.ColumnStyles[1] = new ColumnStyle(SizeType.Percent, 100);
        mappingSection.MinimumSize = new Size(labelWidth + 140, 0);

        var postReviewPage = CreatePage("Post-review", tabs);
        var postReviewSection = CreateSection("Reviewed workbook processing");
        postReviewPage.Controls.Add(postReviewSection);
        AddNote(postReviewSection, "After engineering review, process the saved ETABS workbook to refresh Revit mark links "
            + "and create an IFC table schema. Source workbooks are never overwritten.");
        reviewedWorkbook = AddText(postReviewSection, "Reviewed ETABS workbook (.xlsx)", "");
        var reviewedButtons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        var browseReviewed = new Button { Text = "Browse...", AutoSize = true };
        browseReviewed.Click += (_, _) => BrowseWorkbook(reviewedWorkbook, "Select reviewed ETABS workbook");
        var clearReviewed = new Button { Text = "Clear", AutoSize = true };
        clearReviewed.Click += (_, _) => reviewedWorkbook.Clear();
        reviewedButtons.Controls.Add(browseReviewed);
        reviewedButtons.Controls.Add(clearReviewed);
        AddWideControl(postReviewSection, reviewedButtons);
        allowOneToManyTest = new CheckBox
        {
            AutoSize = true,
            Text = "TEST ONLY: also activate conflicting accepts that assign one ETABS beam to multiple Revit elements"
        };
        AddWideControl(postReviewSection, allowOneToManyTest);
        var processReviewed = new Button { Text = "Process reviewed workbook and export IFC", AutoSize = true };
        processReviewed.Click += ProcessReviewedWorkbook;
        AddWideControl(postReviewSection, processReviewed);

        var reviewSection = CreateSection("Included information");
        outputPage.Controls.Add(reviewSection);
        AddNote(reviewSection, "Exports include beam identification, geometry, demands and ETABS warnings and errors. "
            + "Station-level results are available in CSV.");
        AddNote(reviewSection, "Torsion is excluded from proposals and ratios and must be designed separately.");

        progressPanel = new TableLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            Visible = false
        };
        exportStatus = new Label { AutoSize = true, Dock = DockStyle.Fill };
        exportProgress = new ProgressBar
        {
            Dock = DockStyle.Fill,
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = 0,
            AccessibleName = "Export progress"
        };
        progressPanel.Controls.Add(exportStatus);
        progressPanel.Controls.Add(exportProgress);
        layout.Controls.Add(progressPanel, 0, 2);

        buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 10, 0, 0)
        };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        var generate = new Button { Text = "Export schedule", AutoSize = true };
        bool IsPostReviewTabSelected() => ReferenceEquals(tabs.SelectedTab, postReviewPage.Parent);
        tabs.SelectedIndexChanged += (_, _) => generate.Enabled = !IsPostReviewTabSelected();
        generate.Enabled = !IsPostReviewTabSelected();
        generate.Click += Generate_Click;
        buttons.Controls.Add(close);
        buttons.Controls.Add(generate);
        layout.Controls.Add(buttons, 0, 3);
        CancelButton = close;
        FormClosing += (_, e) =>
        {
            if (isExporting) e.Cancel = true;
        };
    }

    private async void Generate_Click(object? sender, EventArgs e)
    {
        var groupNames = new List<string>();
        if (scope.SelectedIndex == 2)
        {
            groupNames.AddRange(groups.Lines.Select(line => line.Trim()).Where(name => name.Length > 0));
            if (groupNames.Count == 0)
            {
                MessageBox.Show(this, "Enter at least one group name.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        var selection = scope.SelectedIndex switch
        {
            0 => BeamScope.All,
            1 => BeamScope.Selected,
            2 => BeamScope.Groups,
            _ => throw new InvalidOperationException("Choose a beam scope.")
        };
        string? selectedStory = story.SelectedIndex == 0 ? null : (string?)story.SelectedItem;

        using var dialog = new SaveFileDialog
        {
            Title = "Export draft beam schedule",
            FileName = BeamDemandExport.SuggestedFilename(DateTime.Now, selection, selectedStory),
            Filter = "Excel beam summary (*.xlsx)|*.xlsx|CSV station data only (*.csv)|*.csv",
            DefaultExt = "xlsx",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            bool isWorkbook = Path.GetExtension(dialog.FileName).Equals(".xlsx", StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(reviewedWorkbook.Text)
                && string.Equals(Path.GetFullPath(reviewedWorkbook.Text.Trim()), Path.GetFullPath(dialog.FileName),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The export cannot overwrite the reviewed ETABS workbook selected in Post-review.");
            RevitMappingOptions? mappingOptions = null;
            string revitPath = revitWorkbook.Text.Trim();
            if (isWorkbook && revitPath.Length > 0)
            {
                mappingOptions = ReadMappingOptions();
                if (!Path.GetExtension(revitPath).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Choose a Revit .xlsx workbook, or clear the Revit selection.");
                if (string.Equals(Path.GetFullPath(revitPath), Path.GetFullPath(dialog.FileName), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The export cannot overwrite the source Revit workbook. Choose a different output file.");
            }
            ZoneFractions? fractions = isWorkbook
                ? ZoneFractions.Create(ParseFraction(zoneI.Text), ParseFraction(zoneMiddle.Text), ParseFraction(zoneJ.Text))
                : null;
            ReinforcementOptions? options = isWorkbook ? ReadReinforcementOptions() : null;
            var (report, summary, deck) = await RunExportAsync("Reading ETABS design results...", async () =>
            {
                var report = BeamDemandExport.Read(model, selection, groupNames, selectedStory);
                ReportExportStage("Creating reinforcement proposals...");
                var summary = fractions == null ? null : BeamScheduleSummary.Create(model, report, fractions, options);
                RevitScheduleData? geometry = null;
                if (summary != null && mappingOptions != null)
                {
                    ReportExportStage("Reading full-model ETABS mapping geometry...");
                    geometry = BeamDemandExport.ReadMappingGeometry(model);
                }
                ReportExportStage(mappingOptions == null ? "Writing schedule..." : "Reading Revit workbook and matching beams...");
                if (mappingOptions != null && summary != null)
                {
                    var sourceSummary = summary;
                    summary = await Task.Run(() =>
                    {
                        RevitScheduleData revit;
                        try { revit = RevitScheduleReader.Read(revitPath); }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException
                            or ArgumentException or NotSupportedException)
                        {
                            throw new InvalidOperationException("Could not read the Revit beam schedule. Correct or clear the selection.\n" + ex.Message, ex);
                        }
                        return BeamScheduleSummary.WithRevitMapping(sourceSummary, revit, mappingOptions, geometry);
                    });
                }
                ReportExportStage(summary?.Mapping == null ? "Writing schedule..." : "Writing workbook and PowerPoint review...");
                string? deck = await Task.Run(() =>
                {
                    if (summary?.Mapping != null)
                        return MappingReviewExport.Write(dialog.FileName, report, summary, overwriteWorkbook: true,
                            levelFilter: selectedStory == null ? null : DisplayLevelFilter(summary.Mapping, selectedStory));
                    DemandScheduleWriter.Write(dialog.FileName, report, summary);
                    return (string?)null;
                });
                return (report, summary, deck);
            });
            MessageBox.Show(this, $"Exported {report.BeamCount} ETABS beams and {report.StationCount} design stations."
                + (summary?.Mapping is { } mapping
                    ? "\n\n" + MappingExportDescription(mapping,
                        deck ?? throw new InvalidOperationException("The mapping review deck was not created."),
                        selectedStory == null ? null : DisplayLevelFilter(mapping, selectedStory))
                    : "")
                + "\nThe schedule is a draft and requires engineering review.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not export the schedule:\n{ex.Message}",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    internal async Task<T> RunExportAsync<T>(string stage, Func<Task<T>> operation)
    {
        if (isExporting) throw new InvalidOperationException("An export is already in progress.");
        isExporting = true;
        try
        {
            tabs.Enabled = false;
            buttons.Enabled = false;
            UseWaitCursor = true;
            progressPanel.Visible = true;
            exportProgress.MarqueeAnimationSpeed = 30;
            ReportExportStage(stage);
            await Task.Yield();
            return await operation();
        }
        finally
        {
            exportProgress.MarqueeAnimationSpeed = 0;
            progressPanel.Visible = false;
            UseWaitCursor = false;
            tabs.Enabled = true;
            buttons.Enabled = true;
            isExporting = false;
        }
    }

    private void ReportExportStage(string stage)
    {
        exportStatus.Text = stage;
        progressPanel.Update();
    }

    private static string DisplayLevelFilter(RevitMappingResult mapping, string story)
    {
        if (story.StartsWith("Story", StringComparison.OrdinalIgnoreCase))
        {
            var display = mapping.Revit.Beams.Select(b => b.Level).FirstOrDefault(level => MappingLevels.SameLevel(story, level));
            if (display != null) return display;
        }
        return story;
    }

    internal static string MappingExportDescription(RevitMappingResult mapping, string deck, string? levelFilter = null)
    {
        int visualCandidates = new MappingReview(mapping, levelFilter).Pairs.Count;
        var reasons = mapping.SkippedEtabs.Select(beam => (Source: "ETABS", beam.Reason))
            .Concat(mapping.Revit.Skipped.Select(beam => (Source: "Revit", beam.Reason)))
            .GroupBy(item => (item.Source, item.Reason))
            .Select(group => $"{group.Key.Source}: {group.Count()} - {group.Key.Reason}")
            .ToArray();
        int skipped = mapping.SkippedEtabs.Count + mapping.Revit.Skipped.Count;
        string skippedDescription = skipped == 0 ? "Skipped: 0 rows."
            : $"Skipped: {skipped} {(skipped == 1 ? "row" : "rows")} (ETABS {mapping.SkippedEtabs.Count}, Revit {mapping.Revit.Skipped.Count})."
                + "\n" + string.Join("\n", reasons.Take(5).Select(reason => "  " + reason))
                + (reasons.Length > 5 ? $"\n  {reasons.Length - 5} more reason(s); see Revit mapping." : "");
        return $"Revit mapping (full model): {mapping.Alignment}."
            + $"\nMatched: {mapping.MappedEtabsCount} ETABS / {mapping.MappedRevitCount} Revit beams."
            + $"\nUnmatched: {mapping.Etabs.Count - mapping.MappedEtabsCount} ETABS / "
            + $"{mapping.Revit.Beams.Count - mapping.MappedRevitCount} Revit beams."
            + $"\nAssigned segment links: {mapping.Links.Count} (not distinct beams)."
            + $"\nVisual review: {visualCandidates} candidate {(visualCandidates == 1 ? "pair" : "pairs")} requiring a manual decision"
            + (levelFilter == null ? "." : " in the selected level.")
            + "\n" + skippedDescription
            + $"\nReview deck: {deck}";
    }

    private bool BrowseRevitWorkbook()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Select Revit beam schedule",
            Filter = "Revit beam schedule (*.xlsx)|*.xlsx",
            CheckFileExists = true,
            Multiselect = false
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return false;
        revitWorkbook.Text = picker.FileName;
        return true;
    }

    private async void ExportWorkbookReview(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(revitWorkbook.Text) && !BrowseRevitWorkbook()) return;
        using var source = new OpenFileDialog { Title = "Choose full-model ETABS Beam summary workbook", Filter = "Excel (*.xlsx)|*.xlsx" };
        if (source.ShowDialog(this) != DialogResult.OK) return;
        using var output = new SaveFileDialog { Title = "Save new mapping review workbook", Filter = "Excel (*.xlsx)|*.xlsx",
            FileName = "Beam mapping review.xlsx", DefaultExt = "xlsx", AddExtension = true };
        if (output.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            string revitPath = revitWorkbook.Text.Trim();
            var options = ReadMappingOptions();
            var (mapping, deck) = await RunExportAsync("Reading workbooks and matching beams...", async () =>
            {
                var mapping = await Task.Run(() => MappingReviewExport.MapWorkbooks(source.FileName, revitPath, options));
                ReportExportStage("Writing mapping workbook and PowerPoint review...");
                string deck = await Task.Run(() => MappingReviewExport.Write(output.FileName,
                    new DemandReport(Array.Empty<object?[]>(), 0, 0),
                    new SummaryTable(Array.Empty<object?[]>(), mapping)));
                return (mapping, deck);
            });
            MessageBox.Show(this, MappingExportDescription(mapping, deck)
                + "\nSee 'Revit mapping' for the run audit.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not export mapping review:\n{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private bool BrowseWorkbook(TextBox target, string title)
    {
        using var picker = new OpenFileDialog
        {
            Title = title,
            Filter = "Excel workbook (*.xlsx)|*.xlsx",
            CheckFileExists = true,
            Multiselect = false
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return false;
        target.Text = picker.FileName;
        return true;
    }

    private async void ProcessReviewedWorkbook(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(reviewedWorkbook.Text))
        {
            MessageBox.Show(this, "Select the reviewed ETABS workbook.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var summaryDialog = new SaveFileDialog
        {
            Title = "Save processed ETABS workbook",
            FileName = Path.GetFileNameWithoutExtension(reviewedWorkbook.Text) + " - processed.xlsx",
            Filter = "Excel workbook (*.xlsx)|*.xlsx",
            DefaultExt = "xlsx",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (summaryDialog.ShowDialog(this) != DialogResult.OK) return;
        using var ifcDialog = new SaveFileDialog
        {
            Title = "Save BIMster IFC table",
            InitialDirectory = Path.GetDirectoryName(summaryDialog.FileName),
            FileName = Path.GetFileNameWithoutExtension(summaryDialog.FileName) + " - IFC.xlsx",
            Filter = "Excel workbook (*.xlsx)|*.xlsx",
            DefaultExt = "xlsx",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (ifcDialog.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            string sourcePath = reviewedWorkbook.Text.Trim();
            bool testMode = allowOneToManyTest.Checked;
            var result = await RunExportAsync("Processing reviewed workbook and writing BIMster IFC...", () =>
                Task.Run(() => PostReviewExport.Process(sourcePath,
                    summaryDialog.FileName, ifcDialog.FileName, testMode)));
            MessageBox.Show(this, $"Processed {result.ActiveLinks} active links and {result.IfcRows} IFC rows."
                + $"\nAccepted visual links: {result.AcceptedLinks}; conflicts left inactive: {result.SkippedConflicts}."
                + $"\nSummary rows with Revit Marks: {result.SummaryRowsWithMarks}; connected top-end pairs: {result.ConnectedTopPairs}."
                + $"\nUnmatched Revit beams highlighted with blank details: {result.UnmatchedIfcRows}."
                + $"\nProcessed workbook: {summaryDialog.FileName}\nIFC table: {ifcDialog.FileName}"
                + (testMode ? "\nTEST MODE: conflicting ETABS-to-Revit assignments were activated." : ""),
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not process the reviewed workbook:\n{ex.Message}",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private RevitMappingOptions ReadMappingOptions()
    {
        double Value(string name)
        {
            string text = mappingSettings[name].Input.Text.Trim();
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                || double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
                return value;
            throw new InvalidOperationException($"Invalid Revit mapping setting {name}: '{text}'.");
        }
        var options = RevitMappingOptions.Default with
        {
            EndpointTolerance = Value(nameof(RevitMappingOptions.EndpointTolerance)),
            Angle = Value(nameof(RevitMappingOptions.Angle)),
            MinLongCoverage = Value(nameof(RevitMappingOptions.MinLongCoverage)),
            MinShortCoverage = Value(nameof(RevitMappingOptions.MinShortCoverage)),
            ReviewLateral = Value(nameof(RevitMappingOptions.ReviewLateral)),
            ReviewVertical = Value(nameof(RevitMappingOptions.ReviewVertical)),
            EndLimit = Value(nameof(RevitMappingOptions.EndLimit)),
            SplitOverhang = Value(nameof(RevitMappingOptions.SplitOverhang))
        };
        options.Validate();
        return options;
    }

    private ReinforcementOptions ReadReinforcementOptions()
        {
            double c = ParseFraction(cover.Text), horizontal = ParseFraction(spacing.Text), vertical = ParseFraction(verticalSpacing.Text);
            if (c < 0 || !double.IsFinite(c) || horizontal <= 0 || !double.IsFinite(horizontal)
                || vertical <= 0 || !double.IsFinite(vertical))
                throw new InvalidOperationException("Cover must be non-negative and spacing must be positive.");
            int layers = ParsePositiveInt(maxLayers.Text, "maximum layers");
            if (layers > 10) throw new InvalidOperationException("Maximum layers cannot exceed 10.");
            int min = ParsePositiveInt(minLinkSpacing.Text, "minimum link spacing");
            int max = ParsePositiveInt(maxLinkSpacing.Text, "maximum link spacing");
            int step = ParsePositiveInt(linkSpacingStep.Text, "link spacing increment");
            if (min > max) throw new InvalidOperationException("Minimum link spacing cannot exceed maximum link spacing.");
            if (((long)max - min) / step > 10000)
                throw new InvalidOperationException("Link spacing settings produce more than 10001 candidates.");
            int[] legs = ParseList(linkLegs.Text, "link leg counts");
            if (legs.Any(n => n < 2)) throw new InvalidOperationException("Link leg counts must be at least two.");
            return new ReinforcementOptions(c, ParseList(barDiameters.Text, "bar diameters"), layers,
                spacingMode.SelectedIndex == 0, horizontal, vertical,
                ParseList(linkDiameters.Text, "link diameters"), legs, min, max, step);
        }

        private static int[] ParseList(string text, string name)
        {
            int[] values = text.Split(',').Select(value => ParsePositiveInt(value.Trim(), name)).ToArray();
            if (values.Distinct().Count() != values.Length)
                throw new InvalidOperationException($"Duplicate {name} are not allowed.");
            return values;
        }

        private static int ParsePositiveInt(string text, string name)
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value <= 0)
                throw new InvalidOperationException($"Enter positive whole numbers for {name}.");
            return value;
        }

    private static double ParseFraction(string text)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
            return value;
        throw new InvalidOperationException($"Invalid zone fraction: '{text}'.");
    }

    private static FlowLayoutPanel CreatePage(string title, TabControl tabs)
    {
        var tab = new TabPage(title);
        var content = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(8)
        };
        tab.Controls.Add(content);
        tabs.TabPages.Add(tab);
        content.SizeChanged += (_, _) =>
        {
            int width = Math.Max(200, content.ClientSize.Width - content.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 8);
            foreach (Control child in content.Controls)
            {
                child.Width = width;
            }
        };
        return content;
    }

    private static TableLayoutPanel CreateSection(string title)
    {
        var section = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Width = 680,
            MinimumSize = new Size(480, 0),
            Margin = new Padding(0, 0, 0, 14)
        };
        section.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        section.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        var heading = new Label
        {
            Text = title,
            AutoSize = true,
            Font = new Font(SystemFonts.MessageBoxFont!, FontStyle.Bold),
            Margin = new Padding(0, 3, 0, 8)
        };
        AddWideControl(section, heading);
        return section;
    }

    private static TextBox AddText(TableLayoutPanel section, string label, string value, bool singleLine = false)
    {
        var input = new TextBox { Text = value };
        if (singleLine) input.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        else input.Dock = DockStyle.Fill;
        AddField(section, label, input, singleLine);
        return input;
    }

    private static ComboBox AddChoice(TableLayoutPanel section, string label, params string[] choices)
    {
        var input = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        input.Items.AddRange(choices);
        input.SelectedIndex = 0;
        AddField(section, label, input);
        return input;
    }

    private static void AddField(TableLayoutPanel section, string label, Control input, bool singleLine = false)
    {
        int row = section.RowCount++;
        section.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        section.Controls.Add(new Label
        {
            Text = label,
            AutoSize = true,
            MaximumSize = singleLine ? Size.Empty : new Size(240, 0),
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 5, 6, 5)
        }, 0, row);
        input.Margin = new Padding(0, 3, 0, 3);
        section.Controls.Add(input, 1, row);
    }

    private static void AddNote(TableLayoutPanel section, string text)
    {
        var label = new Label
        {
            Text = text,
            AutoSize = true,
            MaximumSize = new Size(620, 0),
            Margin = new Padding(0, 0, 0, 8)
        };
        AddWideControl(section, label);
    }

    private static void AddWideControl(TableLayoutPanel section, Control control)
    {
        int row = section.RowCount++;
        section.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        section.Controls.Add(control, 0, row);
        section.SetColumnSpan(control, 2);
    }
}
