using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace BeamSchedulePlugin;

internal sealed record PostReviewExportResult(
    int AcceptedLinks, int ActiveLinks, int SkippedConflicts, int SummaryRowsWithMarks,
    int IfcRows, int ConnectedTopPairs, int UnmatchedIfcRows);

internal static class PostReviewExport
{
    private static readonly XNamespace X = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly Regex BarToken = new(@"(\d+)\s*[Hh]\s*(\d+(?:\.\d+)?)", RegexOptions.Compiled);
    private const string IfcSheetName = "RC BEAM IFC DATA  - 1ST STORE";
    private static readonly string[] IfcHeaders =
    {
        "Id", "Reference Level", "BEAM MARK", "BEAM SIZE \n(W:mm x D:mm)", "Width", "Depth",
        "BeamSpanType", "ConstructionMethod", "ReferTo2DDetail", "ReinforcementSteelGrade",
        "TopLeft", "TopMiddle", "TopRight", "BottomLeft", "BottomMiddle", "BottomRight",
        "StirrupsLeft", "StirrupsMiddle", "StirrupsRight", "StirrupsTypeLeft", "StirrupsTypeMiddle",
        "StirrupsTypeRight", "SideBar", "MaterialGrade", "Accreditation_PAS", "BeamCage",
        "PrefabricationReinforcementCage", "MechanicalConnectionType", "LeftConnectionDetail",
        "LeftConnectionType", "RightConnectionDetail", "RightConnectionType", "SpliceConnection",
        "MemberSection", "SectionFabricationMethod", "IfcObjectType", "Type Comments", "        ", "Level", "Empty Input Reason"
    };

    private sealed record CellValue(int Column, string Value);

    private sealed class SheetRow
    {
        internal int Number { get; }
        internal Dictionary<int, string> Cells { get; } = new();
        internal SheetRow(int number) => Number = number;
    }

    private sealed class SheetTable
    {
        internal string Name { get; }
        internal string Part { get; }
        internal IReadOnlyList<SheetRow> Rows { get; }
        internal IReadOnlyDictionary<string, int> Headers { get; }

        internal SheetTable(string name, string part, IReadOnlyList<SheetRow> rows)
        {
            Name = name;
            Part = part;
            Rows = rows;
            var header = rows.FirstOrDefault(row => row.Cells.Count > 0)
                ?? throw new InvalidDataException($"Worksheet '{name}' is empty.");
            var headers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var cell in header.Cells)
            {
                string text = cell.Value.Trim();
                if (text.Length == 0) continue;
                if (!headers.TryAdd(text, cell.Key))
                    throw new InvalidDataException($"Worksheet '{name}' has duplicate header '{text}'.");
            }
            Headers = headers;
        }

        internal int Column(string header) => Headers.TryGetValue(header, out int column) ? column
            : throw new InvalidDataException($"Worksheet '{Name}' is missing required column '{header}'.");

        internal string Get(SheetRow row, string header) =>
            row.Cells.TryGetValue(Column(header), out string? value) ? value : "";
    }

    private sealed class XlsxBook
    {
        internal string Path { get; }
        internal IReadOnlyDictionary<string, SheetTable> Sheets { get; }

        private XlsxBook(string path, IReadOnlyDictionary<string, SheetTable> sheets)
        {
            Path = path;
            Sheets = sheets;
        }

        internal static XlsxBook Read(string path)
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            XDocument Part(string name)
            {
                var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Workbook part '{name}' was not found.");
                using var stream = entry.Open();
                using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                return XDocument.Load(reader);
            }

            var workbook = Part("xl/workbook.xml");
            var relations = Part("xl/_rels/workbook.xml.rels").Descendants(P + "Relationship").ToArray();
            var sharedRelation = relations.FirstOrDefault(relation =>
                ((string?)relation.Attribute("Type"))?.EndsWith("/sharedStrings", StringComparison.Ordinal) == true);
            string[] shared = sharedRelation == null ? Array.Empty<string>()
                : Part(RelationshipPath((string)sharedRelation.Attribute("Target")!))
                    .Descendants(X + "si").Select(item => string.Concat(item.Descendants(X + "t").Select(text => text.Value))).ToArray();

            var sheets = new Dictionary<string, SheetTable>(StringComparer.OrdinalIgnoreCase);
            foreach (var sheet in workbook.Descendants(X + "sheet"))
            {
                string name = (string?)sheet.Attribute("name") ?? throw new InvalidDataException("A worksheet has no name.");
                string relationId = (string?)sheet.Attribute(R + "id") ?? throw new InvalidDataException($"Worksheet '{name}' has no relationship.");
                var relation = relations.SingleOrDefault(item => (string?)item.Attribute("Id") == relationId)
                    ?? throw new InvalidDataException($"Worksheet '{name}' has a missing relationship.");
                string part = RelationshipPath((string?)relation.Attribute("Target")
                    ?? throw new InvalidDataException($"Worksheet '{name}' has no part target."));
                var document = Part(part);
                var rows = new List<SheetRow>();
                foreach (var rowElement in document.Descendants(X + "sheetData").Elements(X + "row"))
                {
                    if (!int.TryParse((string?)rowElement.Attribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out int rowNumber)
                        || rowNumber < 1 || rowNumber > 1_048_576)
                        throw new InvalidDataException($"Worksheet '{name}' has an invalid row number.");
                    var row = new SheetRow(rowNumber);
                    foreach (var cell in rowElement.Elements(X + "c"))
                    {
                        string address = (string?)cell.Attribute("r") ?? "";
                        int column = ColumnIndex(address);
                        if (!row.Cells.TryAdd(column, ReadCell(cell, shared)))
                            throw new InvalidDataException($"Worksheet '{name}' row {rowNumber} contains duplicate cells.");
                    }
                    rows.Add(row);
                }
                if (!sheets.TryAdd(name, new SheetTable(name, part, rows)))
                    throw new InvalidDataException($"Workbook has duplicate worksheet name '{name}'.");
            }
            return new XlsxBook(path, sheets);
        }
    }

    private sealed record ReviewedPair(string ReviewId, string RunId, string EtabsId, string EtabsLabel,
        string RevitId, string Mark, string Level, string Decision, string Check, SheetRow ReviewRow);
    private sealed record ActiveLink(string EtabsId, string EtabsLabel, string RevitId, string Mark,
        string Level, string ReviewId);
    private sealed record BeamBars(string? ITop, string? MiddleTop, string? JTop,
        string? IBottom, string? MiddleBottom, string? JBottom,
        string? IShear, string? MiddleShear, string? JShear,
        double? IShearProvidedArea, double? MiddleShearProvidedArea, double? JShearProvidedArea,
        double? Width, double? Depth);
    private sealed record SelectedBar(double Area, string Detail);
    private sealed record SelectedStirrup(double ProvidedArea, string Detail);

    internal static PostReviewExportResult Process(string reviewedWorkbookPath,
        string processedWorkbookPath, string ifcOutputPath, bool allowOneToManyTest)
    {
        string reviewedPath = Path.GetFullPath(reviewedWorkbookPath);
        string processedPath = Path.GetFullPath(processedWorkbookPath);
        string ifcPath = Path.GetFullPath(ifcOutputPath);
        if (SamePath(reviewedPath, processedPath) || SamePath(reviewedPath, ifcPath)
            || SamePath(processedPath, ifcPath))
            throw new InvalidOperationException("Choose separate paths for the reviewed workbook and both outputs.");
        if (!File.Exists(reviewedPath)) throw new FileNotFoundException("Reviewed ETABS workbook was not found.", reviewedPath);
        string processedDirectory = Path.GetDirectoryName(processedPath)
            ?? throw new InvalidOperationException("Choose an output directory for the processed workbook.");
        string ifcDirectory = Path.GetDirectoryName(ifcPath)
            ?? throw new InvalidOperationException("Choose an output directory for the IFC workbook.");
        if (!Directory.Exists(processedDirectory) || !Directory.Exists(ifcDirectory))
            throw new DirectoryNotFoundException("An output directory does not exist.");

        var source = XlsxBook.Read(reviewedPath);
        var summary = RequireSheet(source, "Beam summary");
        var mapping = RequireSheet(source, "Revit mapping");
        var visual = RequireSheet(source, "Visual Review");
        var effective = RequireSheet(source, "Effective Links");

        var summaryBeams = ReadBeams(summary);
        var mappingRows = mapping.Rows.Skip(1).ToArray();
        var mappingByPair = BuildMappingIndex(mapping, mappingRows);
        var reviewPairs = ReadReviewPairs(visual);
        var effectiveRows = effective.Rows.Skip(1)
            .Where(row => effective.Get(row, "Review ID").Length > 0)
            .ToDictionary(row => effective.Get(row, "Review ID"), StringComparer.OrdinalIgnoreCase);
        var cellUpdates = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var mappingCellCopies = new Dictionary<string, string>();
        var acceptedPairs = reviewPairs.Where(pair => pair.Decision.Equals("Accept", StringComparison.OrdinalIgnoreCase)).ToArray();
        bool IsCurrent(ReviewedPair pair, SheetRow effectiveRow) =>
            (pair.Check.Length == 0 || pair.Check.Equals("Current", StringComparison.OrdinalIgnoreCase))
            && effective.Get(effectiveRow, "Mapping run ID").Equals(pair.RunId, StringComparison.OrdinalIgnoreCase)
            && effective.Get(effectiveRow, "ETABS Unique ID").Equals(pair.EtabsId, StringComparison.OrdinalIgnoreCase)
            && effective.Get(effectiveRow, "Revit ElementId").Equals(pair.RevitId, StringComparison.OrdinalIgnoreCase);
        var competingAccepts = acceptedPairs.Where(pair => effectiveRows.TryGetValue(pair.ReviewId, out var row)
                && IsCurrent(pair, row))
            .GroupBy(pair => pair.EtabsId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var linkPairs = new HashSet<(string Etabs, string Revit)>();
        var activeLinks = new List<ActiveLink>();

        foreach (var row in effective.Rows.Skip(1))
        {
            if (!effective.Get(row, "Active").Equals("Yes", StringComparison.OrdinalIgnoreCase)) continue;
            string reviewId = effective.Get(row, "Review ID");
            if (reviewId.Length > 0 && reviewPairs.Any(pair => pair.ReviewId.Equals(reviewId, StringComparison.OrdinalIgnoreCase)))
                continue;
            AddLink(row, "");
        }

        int skippedConflicts = 0, acceptedLinkCount = 0;
        var acceptedToMap = new List<(ReviewedPair Pair, bool Active)>();
        foreach (var pair in reviewPairs)
        {
            if (!effectiveRows.TryGetValue(pair.ReviewId, out var effectiveRow))
                throw new InvalidDataException($"Visual Review {pair.ReviewId} has no matching Effective Links row.");
            if (!IsCurrent(pair, effectiveRow))
            {
                Set(effective, cellUpdates, effectiveRow, "Decision state", "Stale / missing");
                Set(effective, cellUpdates, effectiveRow, "Effective status", "Stale decision");
                Set(effective, cellUpdates, effectiveRow, "Active", "No");
                continue;
            }
            if (pair.Decision.Equals("Reject", StringComparison.OrdinalIgnoreCase)
                || pair.Decision.Equals("Defer", StringComparison.OrdinalIgnoreCase))
            {
                Set(effective, cellUpdates, effectiveRow, "Decision state", pair.Decision);
                Set(effective, cellUpdates, effectiveRow, "Effective status", pair.Decision);
                Set(effective, cellUpdates, effectiveRow, "Active", "No");
                continue;
            }
            if (!pair.Decision.Equals("Accept", StringComparison.OrdinalIgnoreCase)) continue;

            bool conflict = !allowOneToManyTest && (competingAccepts.Contains(pair.EtabsId) || activeLinks.Any(link =>
                link.EtabsId.Equals(pair.EtabsId, StringComparison.OrdinalIgnoreCase)));
            bool active = !conflict;
            if (conflict) skippedConflicts++;
            else
            {
                if (linkPairs.Add((pair.EtabsId, pair.RevitId)))
                {
                    activeLinks.Add(new(pair.EtabsId, pair.EtabsLabel, pair.RevitId, pair.Mark, pair.Level, pair.ReviewId));
                    acceptedLinkCount++;
                }
            }
            Set(effective, cellUpdates, effectiveRow, "Decision state", "Accept");
            Set(effective, cellUpdates, effectiveRow, "Effective status", conflict
                ? "Conflict: ETABS beam already assigned to another Revit element"
                : allowOneToManyTest ? "Visual override (test one-to-many)" : "Visual override");
            Set(effective, cellUpdates, effectiveRow, "Active", active ? "Yes" : "No");
            Set(effective, cellUpdates, effectiveRow, "Review provenance", allowOneToManyTest
                ? "Visual Review " + pair.ReviewId + ": Accept; test one-to-many interpretation"
                : "Visual Review " + pair.ReviewId + ": Accept");
            acceptedToMap.Add((pair, active));
        }

        var updatedMappingRows = new HashSet<int>();
        foreach (var pair in acceptedToMap.Where(item => item.Active))
            UpdateMappingLink(mapping, mappingRows, mappingByPair, cellUpdates, mappingCellCopies,
                pair.Pair, allowOneToManyTest, updatedMappingRows);

        var actualLinks = new List<ActiveLink>();
        var decisionIds = reviewPairs.Select(pair => pair.ReviewId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in effective.Rows.Skip(1))
        {
            string reviewId = effective.Get(row, "Review ID");
            if (reviewId.Length > 0 && decisionIds.Contains(reviewId))
            {
                var pair = reviewPairs.First(item => item.ReviewId.Equals(reviewId, StringComparison.OrdinalIgnoreCase));
                if (acceptedToMap.Any(item => item.Pair.ReviewId.Equals(reviewId, StringComparison.OrdinalIgnoreCase) && item.Active))
                    actualLinks.Add(new(pair.EtabsId, pair.EtabsLabel, pair.RevitId, pair.Mark, pair.Level, reviewId));
                continue;
            }
            if (!effective.Get(row, "Active").Equals("Yes", StringComparison.OrdinalIgnoreCase)) continue;
            string uid = effective.Get(row, "ETABS Unique ID"), revitId = effective.Get(row, "Revit ElementId");
            string mark = MappingMark(mapping, mappingByPair, uid, revitId);
            if (uid.Length == 0 || revitId.Length == 0) continue;
            actualLinks.Add(new(uid, effective.Get(row, "ETABS display name"), revitId, mark,
                effective.Get(row, "Revit Level"), reviewId));
        }
        actualLinks = actualLinks.GroupBy(link => (link.EtabsId, link.RevitId), StringTupleComparer.Instance)
            .Select(group => group.First()).ToList();

        var marksByEtabs = actualLinks.Where(link => link.Mark.Length > 0)
            .GroupBy(link => link.EtabsId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(link => link.Mark).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(mark => mark, StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.OrdinalIgnoreCase);
        var acceptedByEtabs = acceptedToMap.Where(item => item.Active).GroupBy(item => item.Pair.EtabsId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Pair, StringComparer.OrdinalIgnoreCase);
        foreach (string uid in summaryBeams.Keys)
        {
            if (!marksByEtabs.TryGetValue(uid, out var marks)) continue;
            var row = summary.Rows.FirstOrDefault(candidate => summary.Get(candidate, "Unique ID").Equals(uid, StringComparison.OrdinalIgnoreCase));
            if (row == null) continue;
            Set(summary, cellUpdates, row, "Linked Revit Marks", string.Join("; ", marks));
            if (acceptedByEtabs.TryGetValue(uid, out var acceptedPair))
            {
                Set(summary, cellUpdates, row, "Revit mapping status", allowOneToManyTest
                    ? "Visual override (test one-to-many)" : "Visual override");
                Set(summary, cellUpdates, row, "Linked Revit references", "Element ID " + acceptedPair.RevitId);
                Set(summary, cellUpdates, row, "Mapping group ID", "VIS-" + acceptedPair.RevitId);
                Set(summary, cellUpdates, row, "Mapping review flag", allowOneToManyTest ? "ACCEPTED (TEST)" : "ACCEPTED (VISUAL REVIEW)");
                Set(summary, cellUpdates, row, "Mapping pass", "Visual Review");
            }
        }

        var beamBars = summaryBeams;
        var oriented = ReadOrientations(mappingByPair, mapping);
        var ifcRecords = BuildIfcRecords(actualLinks, beamBars, oriented);
        int connectedTopPairs = ApplyTopContinuity(ifcRecords);
        var unmatchedRecords = BuildUnmatchedIfcRecords(mapping, mappingRows, actualLinks, reviewPairs, visual);
        ifcRecords.AddRange(unmatchedRecords);
        ifcRecords = ifcRecords.OrderBy(row => LevelOrder(row["Level"]))
            .ThenBy(row => row["Level"], StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row["BEAM MARK"], BeamMarkComparer.Instance)
            .ThenBy(row => row["Id"], StringComparer.OrdinalIgnoreCase).ToList();
        var unmatchedIds = unmatchedRecords.Select(row => row["Id"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var summaryUpdates = cellUpdates.GetValueOrDefault(summary.Name) ?? new Dictionary<string, string>();
        var mappingUpdates = cellUpdates.GetValueOrDefault(mapping.Name) ?? new Dictionary<string, string>();
        var effectiveUpdates = cellUpdates.GetValueOrDefault(effective.Name) ?? new Dictionary<string, string>();

        string processedTemp = TemporaryPath(processedPath);
        string ifcTemp = TemporaryPath(ifcPath);
        try
        {
            PatchWorkbook(reviewedPath, processedTemp, new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
            {
                [summary.Name] = summaryUpdates,
                [mapping.Name] = mappingUpdates,
                [effective.Name] = effectiveUpdates
            }, mapping.Name, mappingCellCopies);
            WriteIfcWorkbook(ifcTemp, ifcRecords, unmatchedIds);
            File.Move(processedTemp, processedPath, true);
            File.Move(ifcTemp, ifcPath, true);
        }
        finally
        {
            if (File.Exists(processedTemp)) File.Delete(processedTemp);
            if (File.Exists(ifcTemp)) File.Delete(ifcTemp);
        }

        return new(acceptedLinkCount, actualLinks.Count, skippedConflicts,
            marksByEtabs.Count, ifcRecords.Count, connectedTopPairs, unmatchedRecords.Count);

        void AddLink(SheetRow row, string reviewId)
        {
            string uid = effective.Get(row, "ETABS Unique ID"), revitId = effective.Get(row, "Revit ElementId");
            if (uid.Length == 0 || revitId.Length == 0) return;
            string mark = MappingMark(mapping, mappingByPair, uid, revitId);
            if (linkPairs.Add((uid, revitId)))
                activeLinks.Add(new(uid, effective.Get(row, "ETABS display name"), revitId, mark,
                    effective.Get(row, "Revit Level"), reviewId));
        }
    }

    private static Dictionary<string, BeamBars> ReadBeams(SheetTable sheet)
    {
        RequireHeaders(sheet, new[] { "Unique ID", "Beam label", "Story", "Width (mm)", "Height (mm)",
            "I top reinforcement proposal / input", "Middle top reinforcement proposal / input",
            "J top reinforcement proposal / input", "I bottom reinforcement proposal / input",
            "Middle bottom reinforcement proposal / input", "J bottom reinforcement proposal / input" });
        string[] shearHeaders =
        {
            "I shear reinforcement proposal / input", "Middle shear reinforcement proposal / input",
            "J shear reinforcement proposal / input", "I shear provided area (mm2/m)",
            "Middle shear provided area (mm2/m)", "J shear provided area (mm2/m)"
        };
        int shearHeaderCount = shearHeaders.Count(sheet.Headers.ContainsKey);
        if (shearHeaderCount != 0 && shearHeaderCount != shearHeaders.Length)
            throw new InvalidDataException("Beam summary must contain all six shear proposal and provided-area columns.");
        bool hasShearHeaders = shearHeaderCount == shearHeaders.Length;
        var result = new Dictionary<string, BeamBars>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in sheet.Rows.Skip(1))
        {
            string id = sheet.Get(row, "Unique ID");
            if (id.Length == 0) continue;
            double? width = Number(sheet.Get(row, "Width (mm)")), depth = Number(sheet.Get(row, "Height (mm)"));
            string? iShear = hasShearHeaders ? sheet.Get(row, shearHeaders[0]) : null;
            string? middleShear = hasShearHeaders ? sheet.Get(row, shearHeaders[1]) : null;
            string? jShear = hasShearHeaders ? sheet.Get(row, shearHeaders[2]) : null;
            double? iShearArea = hasShearHeaders ? Number(sheet.Get(row, shearHeaders[3])) : null;
            double? middleShearArea = hasShearHeaders ? Number(sheet.Get(row, shearHeaders[4])) : null;
            double? jShearArea = hasShearHeaders ? Number(sheet.Get(row, shearHeaders[5])) : null;
            if (!result.TryAdd(id, new(sheet.Get(row, "I top reinforcement proposal / input"),
                sheet.Get(row, "Middle top reinforcement proposal / input"), sheet.Get(row, "J top reinforcement proposal / input"),
                sheet.Get(row, "I bottom reinforcement proposal / input"), sheet.Get(row, "Middle bottom reinforcement proposal / input"),
                sheet.Get(row, "J bottom reinforcement proposal / input"), iShear, middleShear, jShear,
                iShearArea, middleShearArea, jShearArea, width, depth)))
                throw new InvalidDataException($"Beam summary has duplicate Unique ID '{id}'.");
        }
        return result;
    }

    private static Dictionary<(string Etabs, string Revit), List<SheetRow>> BuildMappingIndex(SheetTable sheet, IReadOnlyList<SheetRow> rows)
    {
        RequireHeaders(sheet, new[] { "Record type", "ETABS Unique ID / setting", "ETABS label", "Revit reference / value",
            "Status / reason", "Match pass", "Mapping group ID", "Review flag", "Revit Mark", "Endpoints reversed",
            "ETABS Story", "Revit Level", "Revit ElementId" });
        var result = new Dictionary<(string Etabs, string Revit), List<SheetRow>>(StringTupleComparer.Instance);
        foreach (var row in rows)
        {
            string uid = sheet.Get(row, "ETABS Unique ID / setting"), revitId = sheet.Get(row, "Revit ElementId");
            if (uid.Length == 0 || revitId.Length == 0) continue;
            var key = (uid, revitId);
            if (!result.TryGetValue(key, out var matches)) result[key] = matches = new();
            matches.Add(row);
        }
        return result;
    }

    private static List<ReviewedPair> ReadReviewPairs(SheetTable sheet)
    {
        RequireHeaders(sheet, new[] { "Review ID", "Level", "ETABS Unique ID", "ETABS display name", "Revit ElementId",
            "Mapping run ID", "Decision", "Decision check" });
        string markHeader = sheet.Headers.ContainsKey("Revit mark name") ? "Revit mark name" : "Revit display name";
        _ = sheet.Column(markHeader);
        var result = new List<ReviewedPair>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in sheet.Rows.Skip(1))
        {
            string reviewId = sheet.Get(row, "Review ID");
            if (reviewId.Length == 0) continue;
            if (!ids.Add(reviewId)) throw new InvalidDataException($"Visual Review has duplicate Review ID '{reviewId}'.");
            result.Add(new(reviewId, sheet.Get(row, "Mapping run ID"), sheet.Get(row, "ETABS Unique ID"),
                sheet.Get(row, "ETABS display name"), sheet.Get(row, "Revit ElementId"),
                sheet.Get(row, markHeader), sheet.Get(row, "Level"),
                sheet.Get(row, "Decision"), sheet.Get(row, "Decision check"), row));
        }
        return result;
    }

    private static void UpdateMappingLink(SheetTable mapping, IReadOnlyList<SheetRow> rows,
        IReadOnlyDictionary<(string Etabs, string Revit), List<SheetRow>> index,
        Dictionary<string, Dictionary<string, string>> updates, Dictionary<string, string> cellCopies,
        ReviewedPair pair, bool testOneToMany, HashSet<int> updatedRows)
    {
        var candidates = index.GetValueOrDefault((pair.EtabsId, pair.RevitId)) ?? new List<SheetRow>();
        var target = rows.FirstOrDefault(row => !updatedRows.Contains(row.Number) && mapping.Get(row, "Record type") == "Unmatched ETABS"
            && mapping.Get(row, "ETABS Unique ID / setting").Equals(pair.EtabsId, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(row => !updatedRows.Contains(row.Number) && mapping.Get(row, "Record type") == "Ambiguous candidate")
            ?? candidates.FirstOrDefault(row => !updatedRows.Contains(row.Number) && mapping.Get(row, "Record type") == "Segment link");
        if (target == null)
            throw new InvalidDataException($"Could not update Revit mapping for accepted ETABS ID {pair.EtabsId}.");
        updatedRows.Add(target.Number);
        var audit = candidates.FirstOrDefault(row => mapping.Get(row, "Record type") == "Ambiguous candidate");
        if (audit != null && audit != target)
        {
            string[] copiedHeaders = { "Revit Excel row", "Endpoints reversed", "Max endpoint difference (mm)",
                "Max endpoint error (mm)", "Angle (degrees)", "Axis offset (mm)", "Lateral offset (mm)",
                "Vertical offset (mm)", "Projected segment overlap (mm)", "Longer-span coverage",
                "Shorter-span coverage", "Group Revit coverage", "Start difference / overhang (mm)",
                "End difference / overhang (mm)", "Maximum 3D join (mm)", "Maximum projected gap / join (mm)",
                "Maximum projected overlap (mm)", "Revit StartX_mm", "Revit StartY_mm", "Revit StartZ_mm",
                "Revit EndX_mm", "Revit EndY_mm", "Revit EndZ_mm" };
            foreach (string header in copiedHeaders)
                if (mapping.Headers.TryGetValue(header, out int column) && audit.Cells.TryGetValue(column, out string? value)
                    && value.Length > 0)
                    cellCopies[CellAddress(column, target.Number)] = CellAddress(column, audit.Number);
        }
        string group = "VIS-" + pair.RevitId;
        Set(mapping, updates, target, "Record type", "Segment link");
        Set(mapping, updates, target, "Revit reference / value", "Element ID " + pair.RevitId);
        Set(mapping, updates, target, "Status / reason", testOneToMany ? "Visual override (test one-to-many)" : "Visual override");
        Set(mapping, updates, target, "Match pass", "Visual Review");
        Set(mapping, updates, target, "Mapping group ID", group);
        Set(mapping, updates, target, "Review flag", testOneToMany ? "ACCEPTED (TEST)" : "ACCEPTED (VISUAL REVIEW)");
        Set(mapping, updates, target, "Revit Mark", pair.Mark);
        Set(mapping, updates, target, "Revit Level", pair.Level);
        Set(mapping, updates, target, "Revit ElementId", pair.RevitId);
        foreach (var unmatched in rows.Where(row => mapping.Get(row, "Record type") == "Unmatched Revit"
                     && mapping.Get(row, "Revit ElementId").Equals(pair.RevitId, StringComparison.OrdinalIgnoreCase)))
        {
            Set(mapping, updates, unmatched, "Record type", "Resolved Revit");
            Set(mapping, updates, unmatched, "Status / reason", "Assigned via Visual Review");
        }
    }

    private static string MappingMark(SheetTable sheet, IReadOnlyDictionary<(string Etabs, string Revit), List<SheetRow>> index,
        string etabsId, string revitId)
    {
        if (!index.TryGetValue((etabsId, revitId), out var rows)) return "";
        int markColumn = sheet.Column("Revit Mark");
        return rows.Select(row => row.Cells.GetValueOrDefault(markColumn, ""))
            .FirstOrDefault(mark => mark.Length > 0) ?? "";
    }

    private static Dictionary<(string Etabs, string Revit), bool?> ReadOrientations(
        IReadOnlyDictionary<(string Etabs, string Revit), List<SheetRow>> index, SheetTable sheet)
    {
        var result = new Dictionary<(string Etabs, string Revit), bool?>(StringTupleComparer.Instance);
        int markColumn = sheet.Column("Revit Mark"), directionColumn = sheet.Column("Endpoints reversed");
        foreach (var pair in index)
        {
            var row = pair.Value.FirstOrDefault(item => sheet.Get(item, "Record type") == "Segment link")
                ?? pair.Value.FirstOrDefault(item => sheet.Get(item, "Record type") == "Ambiguous candidate");
            if (row == null) continue;
            string value = row.Cells.GetValueOrDefault(directionColumn, "");
            bool? reversed = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) ? true
                : value.Equals("No", StringComparison.OrdinalIgnoreCase) ? false : null;
            result[pair.Key] = reversed;
        }
        return result;
    }

    private static List<Dictionary<string, string>> BuildIfcRecords(IReadOnlyList<ActiveLink> links,
        IReadOnlyDictionary<string, BeamBars> beams, IReadOnlyDictionary<(string Etabs, string Revit), bool?> orientations)
    {
        var marks = links.Where(link => link.Mark.Length > 0)
            .GroupBy(link => (link.Level, link.Mark), StringTupleComparer.Instance);
        var barResults = new Dictionary<(string Level, string Mark), Dictionary<string, SelectedBar?>>(StringTupleComparer.Instance);
        var stirrupsByMark = new Dictionary<(string Level, string Mark), string>(StringTupleComparer.Instance);
        var dims = new Dictionary<(string Level, string Mark), (double? Width, double? Depth)>(StringTupleComparer.Instance);
        foreach (var markGroup in marks)
        {
            var left = new List<SelectedBar>();
            var middle = new List<SelectedBar>();
            var right = new List<SelectedBar>();
            var bottom = new List<SelectedBar>();
            var stirrups = new List<SelectedStirrup>();
            var dimensions = new List<(double Width, double Depth)>();
            foreach (var link in markGroup.GroupBy(link => (link.EtabsId, link.RevitId), StringTupleComparer.Instance)
                .Select(group => group.First()))
            {
                if (!beams.TryGetValue(link.EtabsId, out var beam)) continue;
                if (beam.Width is double width && beam.Depth is double depth) dimensions.Add((width, depth));
                var iTop = ParseBar(beam.ITop);
                var jTop = ParseBar(beam.JTop);
                var mTop = ParseBar(beam.MiddleTop);
                bool? reversed = orientations.GetValueOrDefault((link.EtabsId, link.RevitId));
                if (reversed == true) { Add(right, iTop); Add(left, jTop); }
                else if (reversed == false) { Add(left, iTop); Add(right, jTop); }
                else
                {
                    var conservative = Larger(iTop, jTop);
                    Add(left, conservative); Add(right, conservative);
                }
                Add(middle, mTop);
                Add(bottom, ParseBar(beam.IBottom));
                Add(bottom, ParseBar(beam.MiddleBottom));
                Add(bottom, ParseBar(beam.JBottom));
                AddStirrup(stirrups, SelectStirrup(beam.IShear, beam.IShearProvidedArea, link.EtabsId, "I"));
                AddStirrup(stirrups, SelectStirrup(beam.MiddleShear, beam.MiddleShearProvidedArea, link.EtabsId, "middle"));
                AddStirrup(stirrups, SelectStirrup(beam.JShear, beam.JShearProvidedArea, link.EtabsId, "J"));
            }
            var selectedStirrups = LargestStirrup(stirrups)?.Detail ?? "";
            stirrupsByMark[markGroup.Key] = selectedStirrups;
            barResults[markGroup.Key] = new Dictionary<string, SelectedBar?>(StringComparer.OrdinalIgnoreCase)
            {
                ["TopLeft"] = Largest(left), ["TopMiddle"] = Largest(middle), ["TopRight"] = Largest(right),
                ["Bottom"] = Largest(bottom)
            };
            dims[markGroup.Key] = MostCommonDimensions(dimensions);
        }

        var result = new List<Dictionary<string, string>>();
        var seen = new HashSet<(string Revit, string Mark)>(StringTupleComparer.Instance);
        foreach (var link in links.Where(link => link.Mark.Length > 0)
            .OrderBy(link => LevelOrder(link.Level))
            .ThenBy(link => link.Level, StringComparer.OrdinalIgnoreCase)
            .ThenBy(link => link.Mark, StringComparer.OrdinalIgnoreCase)
            .ThenBy(link => link.RevitId, StringComparer.OrdinalIgnoreCase))
        {
            if (!seen.Add((link.RevitId, link.Mark))) continue;
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var markKey = (link.Level, link.Mark);
            var size = dims.GetValueOrDefault(markKey);
            row["Id"] = link.RevitId;
            row["Reference Level"] = link.Level;
            row["Level"] = link.Level;
            row["BEAM MARK"] = link.Mark;
            row["Width"] = size.Width?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
            row["Depth"] = size.Depth?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
            row["BEAM SIZE \n(W:mm x D:mm)"] = size.Width is double w && size.Depth is double d
                ? $"{w:0.##}(WD)x{d:0.##}(DP)" : "";
            foreach (string field in new[] { "TopLeft", "TopMiddle", "TopRight" })
                row[field] = barResults[markKey][field]?.Detail ?? "";
            string bottomDetail = barResults[markKey]["Bottom"]?.Detail ?? "";
            row["BottomLeft"] = bottomDetail;
            row["BottomMiddle"] = bottomDetail;
            row["BottomRight"] = bottomDetail;
            string stirrupDetail = stirrupsByMark.GetValueOrDefault(markKey, "");
            row["StirrupsLeft"] = stirrupDetail;
            row["StirrupsMiddle"] = stirrupDetail;
            row["StirrupsRight"] = stirrupDetail;
            result.Add(row);
        }
        return result;

        static void Add(List<SelectedBar> list, SelectedBar? item) { if (item != null) list.Add(item); }
        static void AddStirrup(List<SelectedStirrup> list, SelectedStirrup? item) { if (item != null) list.Add(item); }
    }

    private static SelectedStirrup? SelectStirrup(string? detail, double? providedArea, string beamId, string zone)
    {
        bool hasDetail = !string.IsNullOrWhiteSpace(detail);
        if (!hasDetail && providedArea is null) return null;
        if (!hasDetail || providedArea is null || providedArea.Value <= 0)
            throw new InvalidDataException($"Beam summary has incomplete {zone} shear reinforcement data for ETABS Unique ID '{beamId}'.");
        return new(providedArea.Value, detail!.Trim());
    }

    private static SelectedStirrup? LargestStirrup(IEnumerable<SelectedStirrup> values) =>
        values.Aggregate<SelectedStirrup, SelectedStirrup?>(null,
            (current, value) => current == null || value.ProvidedArea > current.ProvidedArea ? value : current);

    private static int LevelOrder(string level) => level.ToUpperInvariant() switch
    {
        "1ST STOREY" => 1, "2ND STOREY" => 2, "3RD STOREY" => 3, "4TH STOREY" => 4,
        "5TH STOREY" => 5, "LOWER ROOF" => 6, "ROOF" => 7, "UPPER ROOF" => 8, _ => 99
    };

    private static List<Dictionary<string, string>> BuildUnmatchedIfcRecords(SheetTable mapping,
        IReadOnlyList<SheetRow> rows, IReadOnlyList<ActiveLink> links,
        IReadOnlyList<ReviewedPair> reviewPairs, SheetTable visual)
    {
        var activeIds = links.Select(link => link.RevitId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unmatched = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var reasons = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        void AddReason(string id, string reason)
        {
            if (reason.Length == 0) return;
            if (!reasons.TryGetValue(id, out var values)) reasons[id] = values = new();
            if (!values.Contains(reason, StringComparer.OrdinalIgnoreCase)) values.Add(reason);
        }
        foreach (var row in rows)
        {
            string kind = mapping.Get(row, "Record type");
            if (!kind.Equals("Unmatched Revit", StringComparison.OrdinalIgnoreCase)
                && !kind.Equals("Ambiguous candidate", StringComparison.OrdinalIgnoreCase)
                && !kind.Equals("Segment link", StringComparison.OrdinalIgnoreCase)) continue;
            string id = mapping.Get(row, "Revit ElementId");
            if (id.Length == 0 || activeIds.Contains(id)) continue;
            string mark = mapping.Get(row, "Revit Mark"), level = mapping.Get(row, "Revit Level");
            if (!unmatched.TryGetValue(id, out var record))
            {
                record = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Id"] = id, ["BEAM MARK"] = mark, ["Reference Level"] = level, ["Level"] = level
                };
                unmatched.Add(id, record);
            }
            else
            {
                Merge("BEAM MARK", mark);
                Merge("Reference Level", level);
                record["Level"] = record["Reference Level"];
            }

            if (kind.Equals("Ambiguous candidate", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = mapping.Get(row, "ETABS label").Trim();
                string status = mapping.Get(row, "Status / reason").Trim();
                string detail = status.Length == 0 || status.Equals("Candidate", StringComparison.OrdinalIgnoreCase)
                    || status.Equals("Review", StringComparison.OrdinalIgnoreCase)
                    ? "candidate requires review" : status;
                AddReason(id, candidate.Length == 0 ? detail : $"{candidate}: {detail}");
            }
            else if (kind.Equals("Segment link", StringComparison.OrdinalIgnoreCase))
            {
                string candidate = mapping.Get(row, "ETABS label").Trim();
                AddReason(id, candidate.Length == 0
                    ? "A mapping link exists but is not active."
                    : $"ETABS beam {candidate} has a mapping link that is not active.");
            }

            void Merge(string field, string value)
            {
                if (value.Length == 0) return;
                if (record[field].Length > 0 && !record[field].Equals(value, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Revit ElementId '{id}' has inconsistent {field} values in Revit mapping.");
                record[field] = value;
            }
        }

        foreach (var pair in reviewPairs)
        {
            if (!unmatched.ContainsKey(pair.RevitId)) continue;
            string reason = pair.Check.Length > 0 && !pair.Check.Equals("Current", StringComparison.OrdinalIgnoreCase)
                ? $"Visual review {pair.ReviewId} is stale."
                : pair.Decision.Equals("Reject", StringComparison.OrdinalIgnoreCase)
                    || pair.Decision.Equals("Defer", StringComparison.OrdinalIgnoreCase)
                    ? $"Visual review decision: {pair.Decision} ({pair.ReviewId})."
                    : pair.Decision.Equals("Accept", StringComparison.OrdinalIgnoreCase)
                        ? $"Visual Accept was not activated; check the conflict reason in Effective Links ({pair.ReviewId})."
                        : $"Awaiting visual review ({pair.ReviewId}).";
            AddReason(pair.RevitId, reason);
            string detail = visual.Get(pair.ReviewRow, "Reason not auto-assigned").Trim();
            if (detail.Length > 0) AddReason(pair.RevitId, $"{pair.EtabsLabel}: {detail}");
        }

        foreach (var record in unmatched.Values)
        {
            var details = reasons.GetValueOrDefault(record["Id"]);
            record["Empty Input Reason"] = details is { Count: > 0 }
                ? string.Join("; ", details)
                : "No accepted ETABS assignment; no candidate or visual-review reason was recorded.";
        }
        return unmatched.Values.ToList();
    }

    private static int ApplyTopContinuity(List<Dictionary<string, string>> records)
    {
        var byMark = records.GroupBy(row => (row["Level"], row["BEAM MARK"]), StringTupleComparer.Instance)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringTupleComparer.Instance);
        var groups = new Dictionary<(string Level, string BaseMark), Dictionary<char, string>>(StringTupleComparer.Instance);
        foreach (var key in byMark.Keys)
        {
            string mark = key.Item2;
            if (mark.Length < 2 || !char.IsAsciiLetter(mark[^1])) continue;
            string baseMark = mark[..^1];
            char suffix = char.ToLowerInvariant(mark[^1]);
            if (suffix is < 'a' or > 'z') continue;
            var groupKey = (Level: key.Item1, BaseMark: baseMark);
            if (!groups.TryGetValue(groupKey, out var sequence)) groups[groupKey] = sequence = new();
            sequence[suffix] = mark;
        }
        int count = 0;
        foreach (var group in groups)
        {
            if (group.Value.TryGetValue('a', out string? firstMark)
                && byMark.TryGetValue((group.Key.Level, group.Key.BaseMark), out var baseRows))
            {
                ConnectTopEnds(baseRows, byMark[(group.Key.Level, firstMark)]);
                count++;
            }

        for (char suffix = 'a'; suffix < 'z'; suffix++)
        {
            if (!group.Value.TryGetValue(suffix, out string? leftMark)
                || !group.Value.TryGetValue((char)(suffix + 1), out string? rightMark)) continue;
            var leftRows = byMark[(group.Key.Level, leftMark)];
            var rightRows = byMark[(group.Key.Level, rightMark)];
            ConnectTopEnds(leftRows, rightRows);
            count++;
        }
        }
        return count;
    }

    private static void ConnectTopEnds(IReadOnlyList<Dictionary<string, string>> leftRows,
        IReadOnlyList<Dictionary<string, string>> rightRows)
    {
        SelectedBar? selected = Larger(
            Largest(leftRows.Select(row => ParseBar(row["TopRight"])).OfType<SelectedBar>()),
            Largest(rightRows.Select(row => ParseBar(row["TopLeft"])).OfType<SelectedBar>()));
        string detail = selected?.Detail ?? "";
        foreach (var row in leftRows) row["TopRight"] = detail;
        foreach (var row in rightRows) row["TopLeft"] = detail;
    }

    private static void WriteIfcWorkbook(string outputPath, IReadOnlyList<Dictionary<string, string>> records,
        IReadOnlySet<string> unmatchedIds)
    {
        int lastRow = records.Count + 1;
        string lastCell = ColumnName(IfcHeaders.Length) + lastRow;
        var sheetData = new XElement(X + "sheetData");
        var headerRow = new XElement(X + "row", new XAttribute("r", 1));
        for (int index = 0; index < IfcHeaders.Length; index++)
            headerRow.Add(WriteCell(index + 1, 1, IfcHeaders[index], IfcHeaders[index]));
        sheetData.Add(headerRow);

        for (int recordIndex = 0; recordIndex < records.Count; recordIndex++)
        {
            var record = records[recordIndex];
            bool unmatched = unmatchedIds.Contains(record["Id"]);
            int rowNumber = recordIndex + 2;
            var row = new XElement(X + "row", new XAttribute("r", rowNumber));
            for (int index = 0; index < IfcHeaders.Length; index++)
            {
                string header = IfcHeaders[index];
                string value = record.GetValueOrDefault(header, "");
                if (value.Length > 0 || unmatched)
                {
                    var cell = value.Length > 0 ? WriteCell(index + 1, rowNumber, header, value)
                        : new XElement(X + "c", new XAttribute("r", ColumnName(index + 1) + rowNumber));
                    if (unmatched) cell.SetAttributeValue("s", 1);
                    row.Add(cell);
                }
            }
            sheetData.Add(row);
        }

        using var file = File.Create(outputPath);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        void WritePart(string name, XDocument document)
        {
            var entry = zip.CreateEntry(name);
            using var stream = entry.Open();
            document.Save(stream);
        }

        XNamespace contentType = "http://schemas.openxmlformats.org/package/2006/content-types";
        WritePart("[Content_Types].xml", new XDocument(new XElement(contentType + "Types",
            new XElement(contentType + "Default", new XAttribute("Extension", "rels"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(contentType + "Default", new XAttribute("Extension", "xml"),
                new XAttribute("ContentType", "application/xml")),
            new XElement(contentType + "Override", new XAttribute("PartName", "/xl/workbook.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
            new XElement(contentType + "Override", new XAttribute("PartName", "/xl/styles.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml")),
            new XElement(contentType + "Override", new XAttribute("PartName", "/xl/worksheets/sheet1.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")))));
        WritePart("_rels/.rels", new XDocument(new XElement(P + "Relationships",
            new XElement(P + "Relationship", new XAttribute("Id", "rId1"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                new XAttribute("Target", "xl/workbook.xml")))));
        WritePart("xl/workbook.xml", new XDocument(new XElement(X + "workbook",
            new XAttribute(XNamespace.Xmlns + "r", R),
            new XElement(X + "sheets", new XElement(X + "sheet",
                new XAttribute("name", IfcSheetName), new XAttribute("sheetId", 1),
                new XAttribute(R + "id", "rId1"))))));
        WritePart("xl/_rels/workbook.xml.rels", new XDocument(new XElement(P + "Relationships",
            new XElement(P + "Relationship", new XAttribute("Id", "rId1"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                new XAttribute("Target", "worksheets/sheet1.xml")),
            new XElement(P + "Relationship", new XAttribute("Id", "rId2"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles"),
                new XAttribute("Target", "styles.xml")))));
        WritePart("xl/styles.xml", new XDocument(new XElement(X + "styleSheet",
            new XElement(X + "fonts", new XAttribute("count", 1), new XElement(X + "font")),
            new XElement(X + "fills", new XAttribute("count", 3),
                new XElement(X + "fill", new XElement(X + "patternFill", new XAttribute("patternType", "none"))),
                new XElement(X + "fill", new XElement(X + "patternFill", new XAttribute("patternType", "gray125"))),
                new XElement(X + "fill", new XElement(X + "patternFill", new XAttribute("patternType", "solid"),
                    new XElement(X + "fgColor", new XAttribute("rgb", "FFFFEB9C")),
                    new XElement(X + "bgColor", new XAttribute("indexed", 64))))),
            new XElement(X + "borders", new XAttribute("count", 1), new XElement(X + "border")),
            new XElement(X + "cellStyleXfs", new XAttribute("count", 1),
                new XElement(X + "xf", new XAttribute("numFmtId", 0), new XAttribute("fontId", 0), new XAttribute("fillId", 0), new XAttribute("borderId", 0))),
            new XElement(X + "cellXfs", new XAttribute("count", 2),
                new XElement(X + "xf", new XAttribute("numFmtId", 0), new XAttribute("fontId", 0), new XAttribute("fillId", 0), new XAttribute("borderId", 0), new XAttribute("xfId", 0)),
                new XElement(X + "xf", new XAttribute("numFmtId", 0), new XAttribute("fontId", 0), new XAttribute("fillId", 2), new XAttribute("borderId", 0), new XAttribute("xfId", 0), new XAttribute("applyFill", 1))),
            new XElement(X + "cellStyles", new XAttribute("count", 1),
                new XElement(X + "cellStyle", new XAttribute("name", "Normal"), new XAttribute("xfId", 0), new XAttribute("builtinId", 0))))));
        WritePart("xl/worksheets/sheet1.xml", new XDocument(new XElement(X + "worksheet",
            new XElement(X + "dimension", new XAttribute("ref", "A1:" + lastCell)),
            sheetData,
            new XElement(X + "autoFilter", new XAttribute("ref", "A1:" + lastCell)))));

        static XElement WriteCell(int column, int row, string header, string value)
        {
            var cell = new XElement(X + "c", new XAttribute("r", ColumnName(column) + row));
            if (header is "Width" or "Depth"
                && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                cell.Add(new XElement(X + "v", number.ToString("R", CultureInfo.InvariantCulture)));
            else
            {
                cell.SetAttributeValue("t", "inlineStr");
                cell.Add(new XElement(X + "is", new XElement(X + "t",
                    new XAttribute(XNamespace.Xml + "space", "preserve"), value)));
            }
            return cell;
        }
    }

    private static void PatchWorkbook(string sourcePath, string outputPath,
        IReadOnlyDictionary<string, Dictionary<string, string>> updates,
        string copySheet, IReadOnlyDictionary<string, string> cellCopies)
    {
        var sheetPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var source = XlsxBook.Read(sourcePath);
        foreach (var sheet in source.Sheets.Values) sheetPaths[sheet.Name] = sheet.Part;
        var patches = new Dictionary<string, Action<XDocument>>(StringComparer.OrdinalIgnoreCase);
        foreach (var update in updates)
        {
            if (update.Value.Count == 0) continue;
            string part = sheetPaths[update.Key];
            patches[part] = document =>
            {
                if (update.Key.Equals(copySheet, StringComparison.OrdinalIgnoreCase))
                    foreach (var copy in cellCopies)
                        CopyCell(document, copy.Value, copy.Key);
                foreach (var cell in update.Value)
                    SetInlineCell(document, cell.Key, cell.Value);
            };
        }

        CopyPackage(sourcePath, outputPath, patches);
    }

    private static void CopyCell(XDocument worksheet, string sourceAddress, string targetAddress)
    {
        var sheetData = worksheet.Descendants(X + "sheetData").Single();
        XElement Row(string address) => sheetData.Elements(X + "row")
            .Single(row => (int?)row.Attribute("r") == RowIndex(address));
        var source = Row(sourceAddress).Elements(X + "c")
            .Single(cell => (string?)cell.Attribute("r") == sourceAddress);
        var targetRow = Row(targetAddress);
        var replacement = new XElement(source);
        replacement.SetAttributeValue("r", targetAddress);
        var existing = targetRow.Elements(X + "c").SingleOrDefault(cell => (string?)cell.Attribute("r") == targetAddress);
        if (existing != null) existing.ReplaceWith(replacement);
        else
        {
            var next = targetRow.Elements(X + "c").FirstOrDefault(cell =>
                ColumnIndex((string)cell.Attribute("r")!) > ColumnIndex(targetAddress));
            if (next == null) targetRow.Add(replacement); else next.AddBeforeSelf(replacement);
        }
    }

    private static void CopyPackage(string sourcePath, string outputPath,
        IReadOnlyDictionary<string, Action<XDocument>> patches)
    {
        using var sourceFile = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sourceZip = new ZipArchive(sourceFile, ZipArchiveMode.Read);
        var workbookRelationsEntry = sourceZip.GetEntry("xl/_rels/workbook.xml.rels");
        var calcChainRelationships = new HashSet<string>(StringComparer.Ordinal);
        if (workbookRelationsEntry != null)
        {
            using var relationshipStream = workbookRelationsEntry.Open();
            var relationships = XDocument.Load(relationshipStream);
            foreach (var relationship in relationships.Descendants(P + "Relationship")
                         .Where(item => ((string?)item.Attribute("Type"))?.EndsWith("/calcChain", StringComparison.Ordinal) == true))
            {
                string target = (string?)relationship.Attribute("Target")
                    ?? throw new InvalidDataException("Calculation-chain relationship has no target.");
                calcChainRelationships.Add(RelationshipPath(target));
            }
        }
        if (sourceZip.GetEntry("xl/calcChain.xml") != null)
            calcChainRelationships.Add("xl/calcChain.xml");

        using var outputFile = File.Create(outputPath);
        using var outputZip = new ZipArchive(outputFile, ZipArchiveMode.Create);
        foreach (var sourceEntry in sourceZip.Entries)
        {
            if (calcChainRelationships.Contains(sourceEntry.FullName)) continue;
            var outputEntry = outputZip.CreateEntry(sourceEntry.FullName, CompressionLevel.Optimal);
            using var input = sourceEntry.Open();
            using var output = outputEntry.Open();
            if (sourceEntry.FullName == "xl/_rels/workbook.xml.rels" && calcChainRelationships.Count > 0)
            {
                var document = XDocument.Load(input);
                document.Descendants(P + "Relationship")
                    .Where(relationship =>
                    {
                        string? type = (string?)relationship.Attribute("Type");
                        string? target = (string?)relationship.Attribute("Target");
                        return type?.EndsWith("/calcChain", StringComparison.Ordinal) == true
                            || target != null && calcChainRelationships.Contains(RelationshipPath(target));
                    }).Remove();
                document.Save(output, SaveOptions.DisableFormatting);
                continue;
            }
            if (sourceEntry.FullName == "[Content_Types].xml" && calcChainRelationships.Count > 0)
            {
                XNamespace contentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
                var document = XDocument.Load(input);
                document.Descendants(contentTypes + "Override")
                    .Where(part => calcChainRelationships.Contains(((string?)part.Attribute("PartName"))?.TrimStart('/') ?? ""))
                    .Remove();
                document.Save(output, SaveOptions.DisableFormatting);
                continue;
            }
            if (patches.TryGetValue(sourceEntry.FullName, out var patch))
            {
                using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
                var document = XDocument.Load(reader);
                patch(document);
                using var writer = XmlWriter.Create(output, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
                document.Save(writer);
            }
            else input.CopyTo(output);
        }
    }

    private static void SetInlineCell(XDocument worksheet, string address, string value)
    {
        int rowNumber = RowIndex(address), column = ColumnIndex(address);
        var row = worksheet.Descendants(X + "sheetData").Elements(X + "row")
            .SingleOrDefault(item => (int?)item.Attribute("r") == rowNumber)
            ?? throw new InvalidDataException($"Output worksheet is missing row {rowNumber}.");
        var cell = row.Elements(X + "c").SingleOrDefault(item => (string?)item.Attribute("r") == address);
        if (cell == null)
        {
            cell = new XElement(X + "c", new XAttribute("r", address));
            var next = row.Elements(X + "c").FirstOrDefault(item => ColumnIndex((string)item.Attribute("r")!) > column);
            if (next == null) row.Add(cell); else next.AddBeforeSelf(cell);
        }
        cell.Attribute("t")?.Remove();
        cell.Elements().Where(element => element.Name == X + "v" || element.Name == X + "f" || element.Name == X + "is")
            .Remove();
        cell.SetAttributeValue("t", "inlineStr");
        cell.Add(new XElement(X + "is", new XElement(X + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), value)));
    }

    private static void Set(SheetTable sheet, Dictionary<string, Dictionary<string, string>> updates,
        SheetRow row, string header, string value)
    {
        if (!updates.TryGetValue(sheet.Name, out var sheetUpdates)) updates[sheet.Name] = sheetUpdates = new();
        sheetUpdates[CellAddress(sheet.Column(header), row.Number)] = value;
    }

    private static SelectedBar? ParseBar(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return null;
        string text = detail.Trim();
        var matches = BarToken.Matches(text);
        string normalized = string.Concat(matches.Select(match => match.Value.Replace(" ", "").ToUpperInvariant()));
        if (matches.Count == 0 || normalized != text.Replace(" ", "").ToUpperInvariant().Replace("+", ""))
            throw new InvalidDataException($"Unsupported longitudinal reinforcement description '{text}'.");
        double area = 0;
        foreach (Match match in matches)
            area += int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
                * Math.PI * Math.Pow(double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), 2) / 4;
        return new(area, text);
    }

    private static SelectedBar? Larger(SelectedBar? first, SelectedBar? second) =>
        first == null ? second : second == null || first.Area >= second.Area ? first : second;

    private static SelectedBar? Largest(IEnumerable<SelectedBar> values) =>
        values.Aggregate<SelectedBar, SelectedBar?>(null, (current, value) => Larger(current, value));

    private static (double? Width, double? Depth) MostCommonDimensions(IEnumerable<(double Width, double Depth)> values)
    {
        var counts = values.GroupBy(value => value).OrderByDescending(group => group.Count()).ThenBy(group => group.Key.Width)
            .ThenBy(group => group.Key.Depth).FirstOrDefault();
        return counts == null ? (null, null) : (counts.Key.Width, counts.Key.Depth);
    }

    private static double? Number(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number)
            ? number : null;

    private static SheetTable RequireSheet(XlsxBook book, string name) =>
        book.Sheets.TryGetValue(name, out var sheet) ? sheet : throw new InvalidDataException($"Workbook is missing worksheet '{name}'.");

    private static void RequireHeaders(SheetTable sheet, IEnumerable<string> headers)
    {
        foreach (string header in headers) _ = sheet.Column(header);
    }

    private static string ReadCell(XElement cell, IReadOnlyList<string> shared)
    {
        string? type = (string?)cell.Attribute("t");
        if (type == "inlineStr") return string.Concat(cell.Descendants(X + "t").Select(text => text.Value));
        string value = (string?)cell.Element(X + "v") ?? "";
        if (type == "s")
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                || index < 0 || index >= shared.Count)
                throw new InvalidDataException("Workbook refers to a missing shared string.");
            return shared[index];
        }
        return value;
    }

    private static string RelationshipPath(string target)
    {
        if (target.StartsWith("/", StringComparison.Ordinal)) return target.TrimStart('/');
        var uri = new Uri(new Uri("http://xlsx.invalid/xl/workbook.xml"), target);
        if (uri.Host != "xlsx.invalid") throw new InvalidDataException("Workbook contains an external relationship.");
        return Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
    }

    private static int ColumnIndex(string address)
    {
        int column = 0;
        foreach (char c in address.TakeWhile(char.IsAsciiLetter))
        {
            column = column * 26 + char.ToUpperInvariant(c) - 'A' + 1;
            if (column > 16_384) throw new InvalidDataException("Workbook has an invalid cell reference.");
        }
        if (column == 0) throw new InvalidDataException("Workbook has an invalid cell reference.");
        return column;
    }

    private static int RowIndex(string address)
    {
        string digits = new(address.SkipWhile(char.IsAsciiLetter).ToArray());
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int row) && row > 0
            ? row : throw new InvalidDataException("Workbook has an invalid cell reference.");
    }

    private static string ColumnName(int column)
    {
        string result = "";
        for (int value = column; value > 0; value = (value - 1) / 26)
            result = (char)('A' + (value - 1) % 26) + result;
        return result;
    }

    private static string CellAddress(int column, int row) => ColumnName(column) + row.ToString(CultureInfo.InvariantCulture);

    private static string TemporaryPath(string path) =>
        Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");

    private static bool SamePath(string first, string second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private sealed class BeamMarkComparer : IComparer<string>
    {
        internal static readonly BeamMarkComparer Instance = new();

        public int Compare(string? first, string? second)
        {
            if (first == null || second == null) return Comparer<string>.Default.Compare(first, second);
            int i = 0, j = 0;
            while (i < first.Length && j < second.Length)
            {
                if (char.IsAsciiDigit(first[i]) && char.IsAsciiDigit(second[j]))
                {
                    int endI = i, endJ = j;
                    while (endI < first.Length && char.IsAsciiDigit(first[endI])) endI++;
                    while (endJ < second.Length && char.IsAsciiDigit(second[endJ])) endJ++;
                    int significantI = i, significantJ = j;
                    while (significantI < endI && first[significantI] == '0') significantI++;
                    while (significantJ < endJ && second[significantJ] == '0') significantJ++;
                    int comparison = (endI - significantI).CompareTo(endJ - significantJ);
                    if (comparison != 0) return comparison;
                    comparison = string.CompareOrdinal(first, significantI, second, significantJ, endI - significantI);
                    if (comparison != 0) return comparison;
                    i = endI;
                    j = endJ;
                    continue;
                }
                int character = char.ToUpperInvariant(first[i]).CompareTo(char.ToUpperInvariant(second[j]));
                if (character != 0) return character;
                i++;
                j++;
            }
            int lengthComparison = (first.Length - i).CompareTo(second.Length - j);
            return lengthComparison != 0 ? lengthComparison : StringComparer.OrdinalIgnoreCase.Compare(first, second);
        }
    }

    private sealed class StringTupleComparer : IEqualityComparer<(string Etabs, string Revit)>
    {
        internal static readonly StringTupleComparer Instance = new();
        public bool Equals((string Etabs, string Revit) x, (string Etabs, string Revit) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Etabs, y.Etabs)
            && StringComparer.OrdinalIgnoreCase.Equals(x.Revit, y.Revit);
        public int GetHashCode((string Etabs, string Revit) value) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(value.Etabs),
                StringComparer.OrdinalIgnoreCase.GetHashCode(value.Revit));
    }
}
