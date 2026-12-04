using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using BeamSchedulePlugin;

internal static class PostReviewExportTests
{
    private static readonly XNamespace X = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    internal static void Run(string directory)
    {
        string source = Path.Combine(directory, "post-review-input.xlsx");
        string strictSummary = Path.Combine(directory, "post-review-strict.xlsx");
        string strictIfc = Path.Combine(directory, "post-review-strict-ifc.xlsx");
        string testSummary = Path.Combine(directory, "post-review-test.xlsx");
        string testIfc = Path.Combine(directory, "post-review-test-ifc.xlsx");
        WriteReviewedWorkbook(source);

        var strict = PostReviewExport.Process(source, strictSummary, strictIfc, allowOneToManyTest: false);
        Check(strict.AcceptedLinks == 3 && strict.ActiveLinks == 8 && strict.SkippedConflicts == 0
            && strict.IfcRows == 12 && strict.UnmatchedIfcRows == 5,
            "Distinct ETABS segments accepted for the same Revit beam must all activate in normal mode.");
        var test = PostReviewExport.Process(source, testSummary, testIfc, allowOneToManyTest: true);
        Check(test.AcceptedLinks == 3 && test.SkippedConflicts == 0 && test.ActiveLinks == 8
            && test.IfcRows == 12 && test.ConnectedTopPairs == 2 && test.UnmatchedIfcRows == 5,
            $"Test mode result was accepted={test.AcceptedLinks}, active={test.ActiveLinks}, conflicts={test.SkippedConflicts}, IFC={test.IfcRows}, connected={test.ConnectedTopPairs}.");
        using (var sourceFile = File.OpenRead(source))
        using (var sourceZip = new ZipArchive(sourceFile, ZipArchiveMode.Read))
        using (var processedFile = File.OpenRead(testSummary))
        using (var processedZip = new ZipArchive(processedFile, ZipArchiveMode.Read))
        {
            XNamespace packageRel = "http://schemas.openxmlformats.org/package/2006/relationships";
            XNamespace contentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
            XDocument Read(ZipArchive zip, string name)
            {
                using var stream = zip.GetEntry(name)!.Open();
                return XDocument.Load(stream);
            }
            Check(sourceZip.GetEntry("xl/calcChain.xml") != null
                && processedZip.GetEntry("xl/calcChain.xml") == null
                && !Read(processedZip, "xl/_rels/workbook.xml.rels").Descendants(packageRel + "Relationship")
                    .Any(relationship => ((string?)relationship.Attribute("Type"))?.EndsWith("/calcChain", StringComparison.Ordinal) == true)
                && !Read(processedZip, "[Content_Types].xml").Descendants(contentTypes + "Override")
                    .Any(part => (string?)part.Attribute("PartName") == "/xl/calcChain.xml"),
                "Processed workbooks must omit the stale calculation chain and its package references.");
        }
        string legacySource = Path.Combine(directory, "post-review-legacy-input.xlsx");
        WriteReviewedWorkbook(legacySource, legacyHeaders: true);
        var legacy = PostReviewExport.Process(legacySource, Path.Combine(directory, "post-review-legacy.xlsx"),
            Path.Combine(directory, "post-review-legacy-ifc.xlsx"), allowOneToManyTest: true);
        Check(legacy.AcceptedLinks == test.AcceptedLinks && legacy.IfcRows == test.IfcRows
            && legacy.ConnectedTopPairs == test.ConnectedTopPairs,
            "Previously generated workbooks with older display and endpoint headers must remain processable.");

        var effective = ReadSheet(testSummary, "Effective Links");
        Check(effective.Single(row => row.GetValueOrDefault("Review ID") == "VR-002")["Active"] == "Yes",
            "Accepted one-to-many override was not activated.");
        var strictEffective = ReadSheet(strictSummary, "Effective Links");
        Check(new[] { "VR-001", "VR-002" }.All(id =>
                strictEffective.Single(row => row.GetValueOrDefault("Review ID") == id)["Active"] == "Yes"),
            "Accepted ETABS segments sharing one Revit ElementId must both be active outside test mode.");
        var strictMapping = ReadSheet(strictSummary, "Revit mapping");
        var sharedRevitLinks = strictMapping.Where(row => row["Record type"] == "Segment link"
            && row["Revit ElementId"] == "R1").ToArray();
        Check(sharedRevitLinks.Length == 2 && sharedRevitLinks.All(row => row["Mapping group ID"] == "VIS-R1"),
            "Visual links sharing a Revit beam must be written as one mapping group.");
        Check(strictMapping.Any(row => row["Record type"] == "Ambiguous candidate"
                && row["ETABS Unique ID / setting"] == "E1" && row["Revit ElementId"] == "R1")
            && !strictMapping.Any(row => row["Record type"] == "Unmatched ETABS" && row["ETABS Unique ID / setting"] == "E1")
            && !strictMapping.Any(row => row["Record type"] == "Unmatched Revit" && row["Revit ElementId"] == "R1"),
            "Accepting an ambiguous pair must preserve its audit and resolve both unmatched records.");
        Check(strictMapping.Single(row => row["Record type"] == "Segment link"
                && row["ETABS Unique ID / setting"] == "E1")["Axis offset (mm)"] == "125"
            && ReadSheet(strictSummary, "Beam summary").Single(row => row["Unique ID"] == "E1")["Mapping group ID"] == "VIS-R1",
            "The accepted link must retain its audit measurements and update the summary group.");
        string conflictSource = Path.Combine(directory, "post-review-conflict-input.xlsx");
        string conflictOutput = Path.Combine(directory, "post-review-conflict.xlsx");
        WriteReviewedWorkbook(conflictSource, competingAccepts: true);
        var conflict = PostReviewExport.Process(conflictSource, conflictOutput,
            Path.Combine(directory, "post-review-conflict-ifc.xlsx"), allowOneToManyTest: false);
        var conflictLinks = ReadSheet(conflictOutput, "Effective Links");
        Check(conflict.SkippedConflicts == 2 && conflict.AcceptedLinks == 2
            && new[] { "VR-001", "VR-004" }.All(id =>
                conflictLinks.Single(row => row.GetValueOrDefault("Review ID") == id)["Active"] == "No"),
            "Competing accepted candidates for one ETABS beam must both remain inactive.");
        var mapping = ReadSheet(testSummary, "Revit mapping");
        Check(mapping.Count(row => row["Record type"] == "Segment link") == 8,
            "Accepted visual candidates were not promoted in the mapping sheet.");
        var summary = ReadSheet(testSummary, "Beam summary");
        Check(summary.Single(row => row["Unique ID"] == "E2")["Linked Revit Marks"] == "1B1a",
            "Beam summary is missing the accepted Revit Mark.");
        var ifc = ReadSheet(testIfc, "RC BEAM IFC DATA  - 1ST STORE");
        var firstStoreyMarks = ifc.Where(row => row["Reference Level"] == "1st Storey")
            .Select(row => row["BEAM MARK"]).ToArray();
        Check(firstStoreyMarks.Take(8).SequenceEqual(new[]
        {
            "1B1", "1B1a", "1B1b", "1B2", "1B2a", "1B10", "1B10a", "1B10b"
        }) && firstStoreyMarks[8] == "1B20",
            "IFC marks must be ordered numerically with base and lettered segments together.");
        var segmentA = ifc.Single(row => row["BEAM MARK"] == "1B1a" && row["Id"] == "R1");
        var segmentB = ifc.Single(row => row["BEAM MARK"] == "1B1b" && row["Id"] == "R2");
        Check(segmentA["TopRight"] == "10H16" && segmentB["TopLeft"] == "10H16",
            "Connected top ends must use the larger reinforcement area.");
        Check(segmentA.GetValueOrDefault("Empty Input Reason", "") == "",
            "Mapped IFC rows must not carry an empty-input reason.");
        Check(new[] { "StirrupsLeft", "StirrupsMiddle", "StirrupsRight" }
                .All(field => segmentA[field] == "H10-200 (Link)"),
            "All three IFC stirrup fields must use the ETABS shear detail with the largest provided area.");
        var firstBeam = ifc.Single(row => row["BEAM MARK"] == "1B10" && row["Id"] == "R6");
        var firstSegment = ifc.Single(row => row["BEAM MARK"] == "1B10a" && row["Id"] == "R7");
        Check(firstBeam["TopRight"] == "8H32" && firstSegment["TopLeft"] == "8H32",
            "An unsuffixed beam mark must connect to its first lettered segment using the larger top detail.");
        var unmatched = ifc.Single(row => row["Id"] == "R8");
        Check(unmatched["BEAM MARK"] == "1B10b" && unmatched["Reference Level"] == "1st Storey"
            && new[] { "TopLeft", "TopMiddle", "TopRight", "BottomLeft", "BottomMiddle", "BottomRight", "Width", "Depth" }
                .All(field => unmatched.GetValueOrDefault(field, "") == "")
            && new[] { "StirrupsLeft", "StirrupsMiddle", "StirrupsRight" }
                .All(field => unmatched.GetValueOrDefault(field, "") == "")
            && unmatched["Empty Input Reason"].Contains("B8: Not mutually nearest")
            && firstSegment["TopRight"] == "9H32",
            "An unmatched recorded beam must explain its empty details and must not participate in top continuity.");
        Check(ifc.Single(row => row["BEAM MARK"] == "1B2")["Empty Input Reason"]
                == "No accepted ETABS assignment; no candidate or visual-review reason was recorded.",
            "An unmatched Revit beam without candidates must explain why its IFC inputs are empty.");
        using (var file = File.OpenRead(testIfc))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
        using (var stream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open())
        {
            var sheet = XDocument.Load(stream);
            var placeholder = sheet.Descendants(X + "row").Single(row =>
                row.Elements(X + "c").Any(cell => string.Concat(cell.Descendants(X + "t").Select(text => text.Value)) == "R8"));
            Check(placeholder.Elements(X + "c").Count() == 40
                && placeholder.Elements(X + "c").All(cell => (string?)cell.Attribute("s") == "1"),
                "Unmatched IFC rows must be highlighted across the fixed schema.");
        }
        Check(segmentA["BottomLeft"] == "6H20" && segmentA["BottomMiddle"] == "6H20"
            && segmentA["BottomRight"] == "6H20",
            "The largest bottom reinforcement area must be repeated across the beam.");
        var repeatedMarkRows = ifc.Where(row => row["BEAM MARK"] == "SC7B1").ToArray();
        var firstStoreyDuplicates = repeatedMarkRows.Where(row => row["Reference Level"] == "1st Storey").ToArray();
        Check(repeatedMarkRows.Length == 3 && firstStoreyDuplicates.Length == 2
            && firstStoreyDuplicates.All(row => row["TopLeft"] == "4H20")
            && repeatedMarkRows.Single(row => row["Reference Level"] == "3rd Storey")["TopLeft"] == "8H20",
            "Repeated beam marks must remain separate by level and retain their own reinforcement.");
        Check(ReadHeaders(testIfc).SequenceEqual(new[]
        {
            "Id", "Reference Level", "BEAM MARK", "BEAM SIZE \n(W:mm x D:mm)", "Width", "Depth",
            "BeamSpanType", "ConstructionMethod", "ReferTo2DDetail", "ReinforcementSteelGrade",
            "TopLeft", "TopMiddle", "TopRight", "BottomLeft", "BottomMiddle", "BottomRight",
            "StirrupsLeft", "StirrupsMiddle", "StirrupsRight", "StirrupsTypeLeft", "StirrupsTypeMiddle",
            "StirrupsTypeRight", "SideBar", "MaterialGrade", "Accreditation_PAS", "BeamCage",
            "PrefabricationReinforcementCage", "MechanicalConnectionType", "LeftConnectionDetail",
            "LeftConnectionType", "RightConnectionDetail", "RightConnectionType", "SpliceConnection",
            "MemberSection", "SectionFabricationMethod", "IfcObjectType", "Type Comments", "        ", "Level", "Empty Input Reason"
        }), "Generated IFC workbook does not have the shared BIMster schema.");
    }

    private static void WriteReviewedWorkbook(string path, bool legacyHeaders = false, bool competingAccepts = false)
    {
        string[] summaryHeaders =
        {
            "Beam label", "Unique ID", "Story", "Width (mm)", "Height (mm)",
            "I top reinforcement proposal / input", "Middle top reinforcement proposal / input",
            "J top reinforcement proposal / input", "I bottom reinforcement proposal / input",
            "Middle bottom reinforcement proposal / input", "J bottom reinforcement proposal / input",
            "Revit mapping status", "Linked Revit references", "Mapping group ID", "Mapping review flag",
            "Linked Revit Marks", "Mapping pass", legacyHeaders ? "Max endpoint error (mm)" : "Max endpoint difference (mm)",
            "I shear reinforcement proposal / input", "Middle shear reinforcement proposal / input",
            "J shear reinforcement proposal / input", "I shear provided area (mm2/m)",
            "Middle shear provided area (mm2/m)", "J shear provided area (mm2/m)"
        };
        object?[][] summaryRows =
        {
            new object?[] { "B1", "E1", "Story1", 600d, 700d, "6H20", "2H16", "4H16", "4H16", "8H16", "2H16", null, null, null, null, null, null, null, "H10-300 (Link)", "H10-250 (Link)", "H10-200 (Link)", 523.598775598298, 628.318530717958, 785.398163397448 },
            new object?[] { "B2", "E2", "Story1", 600d, 700d, "8H16", "4H16", "6H20", "6H20", "3H16", "2H16", null, null, null, null, null, null, null, "H10-300 (Link)", "H10-300 (Link)", "H10-300 (Link)", 523.598775598298, 523.598775598298, 523.598775598298 },
            new object?[] { "B3", "E3", "Story1", 600d, 700d, "2H16", "3H16", "10H16", "2H16", "2H16", "2H16", null, null, null, null, null, null, null, "H10-250 (Link)", "H10-150 (Link)", "H10-200 (Link)", 628.318530717958, 1047.1975511966, 785.398163397448 },
            new object?[] { "B4", "E4", "Story1", 600d, 700d, "2H16", "2H16", "3H16", "4H16", "2H16", "2H16", null, null, null, null, null, null, null, "H10-300 (Link)", "H10-250 (Link)", "H10-200 (Link)", 523.598775598298, 628.318530717958, 785.398163397448 },
            new object?[] { "B5", "E5", "Story3", 600d, 700d, "8H20", "2H16", "6H20", "10H20", "8H20", "8H20", null, null, null, null, null, null, null, "H10-150 (Link)", "H10-300 (Link)", "H10-250 (Link)", 1047.1975511966, 523.598775598298, 628.318530717958 },
            new object?[] { "B6", "E6", "Story1", 600d, 700d, "4H20", "2H16", "2H16", "4H20", "2H16", "2H16", null, null, null, null, null, null, null, "H10-300 (Link)", "H10-300 (Link)", "H10-300 (Link)", 523.598775598298, 523.598775598298, 523.598775598298 },
            new object?[] { "B7", "E7", "Story1", 600d, 700d, "4H16", "2H16", "4H16", "4H16", "2H16", "2H16", null, null, null, null, null, null, null, "H10-250 (Link)", "H10-200 (Link)", "H10-150 (Link)", 628.318530717958, 785.398163397448, 1047.1975511966 },
            new object?[] { "B8", "E8", "Story1", 600d, 700d, "8H32", "2H16", "9H32", "4H16", "2H16", "2H16", null, null, null, null, null, null, null, "H10-300 (Link)", "H10-250 (Link)", "H10-200 (Link)", 523.598775598298, 628.318530717958, 785.398163397448 }
        };
        string[] mappingHeaders =
        {
            "Record type", "ETABS Unique ID / setting", "ETABS label", "Revit reference / value",
            "Revit Excel row", "Status / reason", "Match pass", "Mapping group ID", "Review flag",
            "Revit Mark", "Endpoints reversed", "ETABS Story", "Revit Level", "Revit ElementId", "Axis offset (mm)"
        };
        object?[][] mappingRows =
        {
            new object?[] { "Unmatched ETABS", "E1", "B1", null, null, "No accepted assignment", null, null, null, null, null, "Story1", null, null },
            new object?[] { "Unmatched Revit", null, null, "Element ID R1", 2d, "No accepted assignment", null, null, null, "1B1a", null, null, "1st Storey", "R1" },
            new object?[] { "Ambiguous candidate", "E1", "B1", "Element ID R1", 2d, "Candidate", "Review", null, "REVIEW", "1B1a", null, "Story1", "1st Storey", "R1", 125d },
            new object?[] { "Ambiguous candidate", "E2", "B2", "Element ID R1", 2d, "Candidate", "Review", null, "REVIEW", "1B1a", null, "Story1", "1st Storey", "R1" },
            new object?[] { "Ambiguous candidate", "E3", "B3", "Element ID R2", 3d, "Candidate", "Review", null, "REVIEW", "1B1b", null, "Story1", "1st Storey", "R2" },
            new object?[] { "Segment link", "E4", "B4", "Element ID R3", 4d, "Matched", "Endpoint", "M4", "", "SC7B1", "No", "Story1", "1st Storey", "R3" },
            new object?[] { "Segment link", "E5", "B5", "Element ID R4", 5d, "Matched", "Endpoint", "M5", "", "SC7B1", "No", "Story3", "3rd Storey", "R4" },
            new object?[] { "Segment link", "E6", "B6", "Element ID R5", 6d, "Matched", "Endpoint", "M6", "", "SC7B1", "No", "Story1", "1st Storey", "R5" },
            new object?[] { "Segment link", "E7", "B7", "Element ID R6", 7d, "Matched", "Endpoint", "M7", "", "1B10", "No", "Story1", "1st Storey", "R6" },
            new object?[] { "Segment link", "E8", "B8", "Element ID R7", 8d, "Matched", "Endpoint", "M8", "", "1B10a", "No", "Story1", "1st Storey", "R7" },
            new object?[] { "Unmatched Revit", null, null, "Element ID R8", 9d, "No accepted assignment", null, null, null, "1B10b", null, null, "1st Storey", "R8" },
            new object?[] { "Ambiguous candidate", "E8", "B8", "Element ID R8", 9d, "Not mutually nearest among unresolved offset and eligible candidates.", "Review", null, "REVIEW", "1B10b", null, "Story1", "1st Storey", "R8" },
            new object?[] { "Unmatched Revit", null, null, "Element ID R7", 8d, "No accepted assignment", null, null, null, "1B10a", null, null, "1st Storey", "R7" },
            new object?[] { "Unmatched Revit", null, null, "Element ID R9", 10d, "No accepted assignment", null, null, null, "1B2", null, null, "1st Storey", "R9" },
            new object?[] { "Unmatched Revit", null, null, "Element ID R10", 11d, "No accepted assignment", null, null, null, "1B2a", null, null, "1st Storey", "R10" },
            new object?[] { "Unmatched Revit", null, null, "Element ID R11", 12d, "No accepted assignment", null, null, null, "1B20", null, null, "1st Storey", "R11" },
            new object?[] { "Unmatched Revit", null, null, "Element ID R12", 13d, "No accepted assignment", null, null, null, "1B1", null, null, "1st Storey", "R12" }
        };
        string[] visualHeaders = { "Review ID", "Level", "ETABS Unique ID", "ETABS display name", "Revit ElementId",
            legacyHeaders ? "Revit display name" : "Revit mark name", "Mapping run ID", "Decision", "Decision check" };
        object?[][] visualRows =
        {
            new object?[] { "VR-001", "1st Storey", "E1", "B1", "R1", "1B1a", "RUN", "Accept", "Current" },
            new object?[] { "VR-002", "1st Storey", "E2", "B2", "R1", "1B1a", "RUN", "Accept", "Current" },
            new object?[] { "VR-003", "1st Storey", "E3", "B3", "R2", "1B1b", "RUN", "Accept", "Current" }
        };
        if (legacyHeaders)
        {
            visualHeaders = visualHeaders.Take(2).Concat(new[] { "Slide number" }).Concat(visualHeaders.Skip(2)).ToArray();
            visualRows = visualRows.Select(row => row.Take(2).Concat(new object?[] { 1d }).Concat(row.Skip(2)).ToArray()).ToArray();
        }
        string[] effectiveHeaders = { "Review ID", "ETABS Unique ID", "ETABS display name", "Revit ElementId",
            legacyHeaders ? "Revit display name" : "Revit mark name", "Mapping run ID", "Decision state", "Effective status", "Active", "Revit Level", "Review provenance" };
        object?[][] effectiveRows =
        {
            new object?[] { "VR-001", "E1", "B1", "R1", "1B1a", "RUN", "Accept", "Pending", "No", "1st Storey", null },
            new object?[] { "VR-002", "E2", "B2", "R1", "1B1a", "RUN", "Accept", "Pending", "No", "1st Storey", null },
            new object?[] { "VR-003", "E3", "B3", "R2", "1B1b", "RUN", "Accept", "Pending", "No", "1st Storey", null },
            new object?[] { null, "E4", "B4", "R3", "SC7B1", "RUN", null, "Matched", "Yes", "1st Storey", null },
            new object?[] { null, "E5", "B5", "R4", "SC7B1", "RUN", null, "Matched", "Yes", "3rd Storey", null },
            new object?[] { null, "E6", "B6", "R5", "SC7B1", "RUN", null, "Matched", "Yes", "1st Storey", null },
            new object?[] { null, "E7", "B7", "R6", "1B10", "RUN", null, "Matched", "Yes", "1st Storey", null },
            new object?[] { null, "E8", "B8", "R7", "1B10a", "RUN", null, "Matched", "Yes", "1st Storey", null }
        };
        if (competingAccepts)
        {
            visualRows = visualRows.Append(new object?[] { "VR-004", "1st Storey", "E1", "B1", "R2", "1B1b", "RUN", "Accept", "Current" }).ToArray();
            effectiveRows = effectiveRows.Append(new object?[] { "VR-004", "E1", "B1", "R2", "1B1b", "RUN", "Accept", "Pending", "No", "1st Storey", null }).ToArray();
        }
        WriteWorkbook(path, new[]
        {
            ("Beam summary", summaryHeaders, summaryRows),
            ("Revit mapping", mappingHeaders, mappingRows),
            ("Visual Review", visualHeaders, visualRows),
            ("Effective Links", effectiveHeaders, effectiveRows)
        });
    }

    private static void WriteWorkbook(string path,
        IReadOnlyList<(string Name, string[] Headers, object?[][] Rows)> sheets)
    {
        XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace packageRel = "http://schemas.openxmlformats.org/package/2006/relationships";
        using var file = File.Create(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        void WritePart(string name, XDocument document)
        {
            var entry = zip.CreateEntry(name);
            using var stream = entry.Open();
            document.Save(stream);
        }

        XNamespace content = "http://schemas.openxmlformats.org/package/2006/content-types";
        WritePart("[Content_Types].xml", new XDocument(new XElement(content + "Types",
            new XElement(content + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(content + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            new XElement(content + "Override", new XAttribute("PartName", "/xl/workbook.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
            new XElement(content + "Override", new XAttribute("PartName", "/xl/calcChain.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.calcChain+xml")),
            sheets.Select((_, i) => new XElement(content + "Override", new XAttribute("PartName", $"/xl/worksheets/sheet{i + 1}.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"))))));
        WritePart("_rels/.rels", new XDocument(new XElement(packageRel + "Relationships",
            new XElement(packageRel + "Relationship", new XAttribute("Id", "rId1"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                new XAttribute("Target", "xl/workbook.xml")))));
        WritePart("xl/workbook.xml", new XDocument(new XElement(X + "workbook",
            new XAttribute(XNamespace.Xmlns + "r", rel),
            new XElement(X + "sheets", sheets.Select((sheet, i) => new XElement(X + "sheet",
                new XAttribute("name", sheet.Name), new XAttribute("sheetId", i + 1),
                new XAttribute(rel + "id", "rId" + (i + 1))))))));
        WritePart("xl/_rels/workbook.xml.rels", new XDocument(new XElement(packageRel + "Relationships",
            sheets.Select((_, i) => new XElement(packageRel + "Relationship", new XAttribute("Id", "rId" + (i + 1)),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                new XAttribute("Target", "worksheets/sheet" + (i + 1) + ".xml"))),
            new XElement(packageRel + "Relationship", new XAttribute("Id", "rId" + (sheets.Count + 1)),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/calcChain"),
                new XAttribute("Target", "calcChain.xml")))));
        WritePart("xl/calcChain.xml", new XDocument(new XElement(X + "calcChain",
            new XElement(X + "c", new XAttribute("r", "A1"), new XAttribute("i", "1")))));
        for (int i = 0; i < sheets.Count; i++)
        {
            var sheet = sheets[i];
            var rows = new List<object?[]> { sheet.Headers.Cast<object?>().ToArray() };
            rows.AddRange(sheet.Rows);
            var sheetData = new XElement(X + "sheetData");
            for (int r = 0; r < rows.Count; r++)
            {
                var row = new XElement(X + "row", new XAttribute("r", r + 1));
                for (int c = 0; c < rows[r].Length; c++)
                {
                    object? value = rows[r][c];
                    if (value == null) continue;
                    string address = ColumnName(c + 1) + (r + 1).ToString(CultureInfo.InvariantCulture);
                    var cell = new XElement(X + "c", new XAttribute("r", address));
                    if (value is double or int)
                        cell.Add(new XElement(X + "v", Convert.ToString(value, CultureInfo.InvariantCulture)));
                    else
                    {
                        cell.SetAttributeValue("t", "inlineStr");
                        cell.Add(new XElement(X + "is", new XElement(X + "t", value.ToString())));
                    }
                    row.Add(cell);
                }
                sheetData.Add(row);
            }
            WritePart($"xl/worksheets/sheet{i + 1}.xml", new XDocument(new XElement(X + "worksheet",
                new XElement(X + "dimension", new XAttribute("ref", $"A1:{ColumnName(rows.Max(row => row.Length))}{rows.Count}")),
                sheetData)));
        }
    }

    private static IReadOnlyList<Dictionary<string, string>> ReadSheet(string path, string sheetName)
    {
        using var file = File.OpenRead(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        XDocument Read(string name)
        {
            using var stream = zip.GetEntry(name)!.Open();
            return XDocument.Load(stream);
        }
        var book = Read("xl/workbook.xml");
        var rels = Read("xl/_rels/workbook.xml.rels").Descendants()
            .Where(element => element.Name.LocalName == "Relationship")
            .Select(element => (Id: (string?)element.Attribute("Id"), Target: (string?)element.Attribute("Target")))
            .Where(relation => !string.IsNullOrEmpty(relation.Id) && !string.IsNullOrEmpty(relation.Target))
            .ToDictionary(relation => relation.Id!, relation => relation.Target!, StringComparer.Ordinal);
        var sheet = book.Descendants(X + "sheet").Single(element => (string?)element.Attribute("name") == sheetName);
        string relationId = (string?)sheet.Attribute(XNamespace.Get("http://schemas.openxmlformats.org/officeDocument/2006/relationships") + "id")
            ?? throw new InvalidDataException($"Worksheet '{sheetName}' has no relationship ID.");
        string part = "xl/" + rels[relationId];
        var xml = Read(part);
        var all = new List<Dictionary<string, string>>();
        foreach (var row in xml.Descendants(X + "row"))
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cell in row.Elements(X + "c"))
            {
                string address = (string)cell.Attribute("r")!;
                string column = new(address.TakeWhile(char.IsAsciiLetter).ToArray());
                string value = (string?)cell.Element(X + "v")
                    ?? string.Concat(cell.Descendants(X + "t").Select(text => text.Value));
                values[column] = value;
            }
            all.Add(values);
        }
        var header = all[0];
        var headerColumns = header.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        return all.Skip(1).Select(row => row.ToDictionary(
            pair => headerColumns.GetValueOrDefault(pair.Key, ""), pair => pair.Value, StringComparer.OrdinalIgnoreCase)).ToArray();
    }

    private static string[] ReadHeaders(string path)
    {
        using var file = File.OpenRead(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        using var stream = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var xml = XDocument.Load(stream);
        var row = xml.Descendants(X + "row").First();
        return row.Elements(X + "c")
            .Select(cell => string.Concat(cell.Descendants(X + "t").Select(text => text.Value)))
            .ToArray();
    }

    private static string ColumnName(int column)
    {
        string result = "";
        for (int value = column; value > 0; value = (value - 1) / 26)
            result = (char)('A' + (value - 1) % 26) + result;
        return result;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
