using System;
using System.IO;
using System.Linq;
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Cognex.VisionPro.ToolBlock;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VppDriver;

internal static partial class Program
{
    private static void Check(bool predicate, string message)
    {
        if (!predicate) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }

    [STAThread]
    private static void Main()
    {
        Check(BlobArea.LowerBound(50.5, true) > 50.5 && BlobArea.LowerBound(50.5, true) < 50.50001,
            "strict thresholds do not discard fractional areas");
        Check(BlobArea.LowerBound(0, true) > 0 && BlobArea.LowerBound(0, false) == 0,
            "zero has distinct strict and inclusive limits");
        foreach (double invalid in new[] { -1.0, double.NaN, double.PositiveInfinity })
        {
            bool blocked = false;
            try { BlobArea.LowerBound(invalid, false); }
            catch (ArgumentOutOfRangeException) { blocked = true; }
            Check(blocked, "reject invalid minimum: " + invalid);
        }
        CheckFilter("gte", 50, new[] { 50.0, 51.0 });
        CheckFilter("gt", 50, new[] { 51.0 });
        CheckFilter("gt", 150, new double[0], wholeImage: true);
        CheckFilter("gte", 12.5, new[] { 12.5, 12.75 }, calibrated: true);
        CheckFilter("gt", 12.5, new[] { 12.75 }, calibrated: true);
        CheckFilter("gte", 49, new[] { 49.0, 50.0 }, existingFilter: true);
        CheckGraph();
        CheckFilterConflicts();
        CheckKnowledgeIndex();
        CheckPropertyPaths();
        CheckInspector();
        CheckReviewKinds();
        CheckSeries();
        using (var empty = new CogBlobTool())
            Check(RunReport.Execute(empty, false).Failed, "missing input is not a successful inspection");
    }

    private static void CheckKnowledgeIndex()
    {
        SQLitePCL.Batteries_V2.Init();
        string db = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
        string previous = Environment.GetEnvironmentVariable("VPRO_KB_DB");
        try
        {
            using (var connection = new SqliteConnection("Data Source=" + db))
            {
                connection.Open();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "schema.sql")) + @"
                        INSERT INTO kb_meta VALUES ('documentation_version','9.6');
                        INSERT INTO chunks(id,doc_type,doc_title,content,source_path,help_id) VALUES
                        (1,'api','CogBlobResult.Area','Summary: Blob area measurement
Namespace: Example
## Syntax (C#)
public double Area { get; }','area.htm','P:Example.CogBlobResult.Area'),
                        (2,'walkthrough','Blob tool','Area filter tutorialonly','guide.htm','guide'),
                        (3,'api','GetBlobs','filtered results','one.htm','M:Example.GetBlobs'),
                        (4,'api','GetBlobs(Boolean)','unfiltered results','two.htm','M:Example.GetBlobs(System.Boolean)'),
                        (5,'api','CogBlobResult Class','Summary: One blob.
Namespace: Example
## Syntax (C#)
[SerializableAttribute]
public class CogBlobResult : CogBase','r.htm','T:Example.CogBlobResult'),
                        (6,'api','Other.Filter','Blob filter elsewhere','o.htm','P:Other.Thing.Filter'),
                        (7,'api','Nested.Size','nested','n.htm','P:Example.CogBlobResult.Nested.Size'),
                        (8,'api','CogBlobResult Class','duplicate short name','r2.htm','T:Other.CogBlobResult'),
                        (9,'api','CogBlobResult.GetBoundary','Summary: Boundary polygon.
## Syntax (C#)
public CogPolygon GetBoundary(
	bool filtered
)','b.htm','M:Example.CogBlobResult.GetBoundary(System.Boolean)'),
                        (10,'api','CogBlobResult.Dispose','Summary: Release.','d.htm','M:Example.CogBlobResult.Dispose'),
                        (11,'api','CogBlobResult.SfArea','Summary: State flag.','s.htm','F:Example.CogBlobResult.SfArea');
                        INSERT INTO api_symbols VALUES ('CogBlobResult.Area',1),('GetBlobs',3),('GetBlobs',4),
                            ('M:Example.GetBlobs(System.Boolean)',4);
                        INSERT INTO chunks_fts(chunks_fts) VALUES ('rebuild');";
                    cmd.ExecuteNonQuery();
                }
            }
            Environment.SetEnvironmentVariable("VPRO_KB_DB", db);
            Check(KnowledgeBase.Version() == "9.6" && (string)KnowledgeBase.Open(1)["source_path"] == "area.htm", "version and source survive indexing");
            foreach (var query in new[] { "Mindestfläche", "Mindestflaeche", "area", "面积" })
                Check((int)KnowledgeBase.Search(query, 8, "api").Single()["id"] == 1, "API search: " + query);
            Check(JToken.DeepEquals(KnowledgeBase.Search("Flächenfilter", 8, "walkthrough"),
                KnowledgeBase.Search("area filter", 8, "walkthrough")), "German and English filters have identical scores and matches");
            Check(KnowledgeBase.Search("tutorialonly xyz", 8, "api").Count == 0, "OR fallback cannot cross document types");
            Check((string)JObject.FromObject(KnowledgeBase.Resolve("GetBlobs"))["status"] == "ambiguous" &&
                (int)JObject.FromObject(KnowledgeBase.Resolve("M:Example.GetBlobs(System.Boolean)"))["matches"][0]["id"] == 4 &&
                (string)JObject.FromObject(KnowledgeBase.Resolve("Missing"))["status"] == "not_found", "overloads, exact Help ID and unresolved symbols");
            CheckMembersAndNamespace();
        }
        finally
        {
            Environment.SetEnvironmentVariable("VPRO_KB_DB", previous);
            SqliteConnection.ClearAllPools();
            File.Delete(db);
        }
    }

    private static void CheckMembersAndNamespace()
    {
        var all = KnowledgeBase.Search("blob", 8, "api").Select(r => (int)r["id"]).ToList();
        var scoped = KnowledgeBase.Search("blob", 8, "api", "Example").Select(r => (int)r["id"]).ToList();
        Check(all.Contains(6) && scoped.Contains(1) && !scoped.Contains(6), "namespace scope removes API pages from other namespaces");
        Check(KnowledgeBase.Search("blob", 8, null, "Example").Any(r => (int)r["id"] == 2), "namespace scope keeps walkthroughs");
        Check((string)KnowledgeBase.Search("area", 8, "api").Single()["help_id"] == "P:Example.CogBlobResult.Area", "search results carry the Help ID");
        bool rejected = false;
        try { KnowledgeBase.Search("blob", 8, "api", "Example%"); } catch (ArgumentException) { rejected = true; }
        Check(rejected, "namespace must be a plain dotted name");

        Check((string)JObject.FromObject(KnowledgeBase.Members("CogBlobResult", null))["status"] == "ambiguous", "ambiguous short type name lists candidates");
        var listing = JObject.FromObject(KnowledgeBase.Members("T:Example.CogBlobResult", null));
        var names = listing["members"].Select(m => (string)m["name"]).ToList();
        Check((string)listing["status"] == "ok" && (string)listing["declaration"] == "public class CogBlobResult : CogBase"
            && (string)listing["summary"] == "One blob.", "type declaration without attributes, and summary");
        Check(names.SequenceEqual(new[] { "Area", "GetBoundary" }) && (int)listing["omitted_infrastructure"] == 2,
            "declared members only; nested type members, Dispose and Sf flags omitted");
        var boundary = listing["members"].Single(m => (string)m["name"] == "GetBoundary");
        Check((string)boundary["signature"] == "CogPolygon GetBoundary(bool filtered)" && ((string)boundary["help_id"]).StartsWith("M:")
            && (string)listing["members"][0]["signature"] == "double Area { get; }", "multi-line signatures are joined, properties first");
        Check(JObject.FromObject(KnowledgeBase.Members("Example.CogBlobResult", "property"))["members"].Count() == 1, "kind filter");
        Check((string)JObject.FromObject(KnowledgeBase.Members("NoSuchType", null))["status"] == "not_found", "unknown type is not_found");
        rejected = false;
        try { KnowledgeBase.Members("Cog'Blob", null); } catch (ArgumentException) { rejected = true; }
        Check(rejected, "type name must be a plain dotted name");
    }

    private static void CheckPropertyPaths()
    {
        // Agents copy the binding syntax shown by vpp_snapshot: Item[0] and Item["id"].
        Check(PropertyPath.Split("Inputs.Item[\"a.b\"].Value.(System.Int32)")
            .SequenceEqual(new[] { "Inputs", "Item[\"a.b\"]", "Value", "(System.Int32)" }), "path split keeps dots inside quoted keys");
        var blob = new CogBlobTool();
        blob.RunParams.RunTimeMeasures.Add(new CogBlobMeasure(CogBlobMeasureConstants.Area));
        blob.RunParams.RunTimeMeasures.Add(new CogBlobMeasure(CogBlobMeasureConstants.Perimeter));
        object measures = blob.RunParams.RunTimeMeasures;
        Check(PropertyPath.TryIndex(measures, "Item[1]", out object second) && second is CogBlobMeasure m
            && m.Measure == CogBlobMeasureConstants.Perimeter, "Item[n] indexes the current collection");
        Check(PropertyPath.TryIndex(blob.RunParams, "RunTimeMeasures[0]", out object first)
            && ((CogBlobMeasure)first).Measure == CogBlobMeasureConstants.Area, "Name[n] still indexes a property");
        Check(!PropertyPath.TryIndex(measures, "Item[2]", out _) && !PropertyPath.TryIndex(measures, "Item[-1]", out _)
            && !PropertyPath.TryIndex(measures, "Item[x]", out _), "out-of-range and malformed indexes are not found");

        var block = new CogToolBlock();
        var terminal = new CogToolBlockTerminal("NumHoles", typeof(int));
        block.Inputs.Add(terminal);
        Check(PropertyPath.TryIndex(block.Inputs, "Item[\"" + terminal.ID + "\"]", out object byId) && ReferenceEquals(byId, terminal),
            "Item[\"id\"] resolves a ToolBlock terminal by its key");
        Check(!PropertyPath.TryIndex(block.Inputs, "Item[\"missing\"]", out _), "unknown terminal key is not found, not an exception");
    }

    private static void CheckFilterConflicts()
    {
        using (var tool = new CogBlobTool { InputImage = new CogImage8Grey(8, 8) })
        {
            var area = new CogBlobMeasure
            {
                Measure = CogBlobMeasureConstants.Area,
                Mode = CogBlobMeasureModeConstants.Filter,
                FilterMode = CogBlobFilterModeConstants.ExcludeBlobsInRange,
                FilterRangeHigh = 50
            };
            tool.RunParams.RunTimeMeasures.Add(area);
            var request = new JObject { ["minimum_area"] = 49, ["selected_space"] = tool.InputImage.SelectedSpaceName, ["comparison"] = "gte" };
            bool blocked = false;
            try { new BlobArea(tool, request); } catch (InvalidOperationException) { blocked = true; }
            Check(blocked, "do not silently replace an exclusion filter");
            area.FilterMode = CogBlobFilterModeConstants.IncludeBlobsInRange;
            request["minimum_area"] = 50;
            request["comparison"] = "gt";
            blocked = false;
            try { new BlobArea(tool, request); } catch (ArgumentException) { blocked = true; }
            Check(blocked && area.FilterRangeHigh == 50, "do not widen an incompatible upper bound");
        }
    }

    private static void CheckGraph()
    {
        using (var root = new CogToolBlock())
        {
            foreach (var side in new[] { "Left", "Right" })
            {
                var block = new CogToolBlock { Name = side };
                block.Inputs.Add(new CogToolBlockTerminal("Incoming", typeof(ICogImage)));
                block.Outputs.Add(new CogToolBlockTerminal("Count", typeof(int)));
                block.Tools.Add(new CogBlobTool { Name = "Spot" });
                root.Tools.Add(block);
            }
            var graph = new ProjectGraph(root);
            var nodes = (JArray)JObject.FromObject(graph.Snapshot("test", "9.6"))["nodes"];
            var spots = nodes.Where(n => (string)n["name"] == "Spot").ToArray();
            Check(spots.Length == 2 && graph.Resolve((string)spots[0]["id"]).Tool != graph.Resolve((string)spots[1]["id"]).Tool,
                "same-name tools in nested blocks have distinct targets");
            bool blocked = false;
            try { graph.Resolve("spot"); } catch (InvalidOperationException) { blocked = true; }
            Check(blocked && graph.Resolve("<ROOT>").Tool == root, "ambiguous aliases fail without affecting root resolution");
            var left = nodes.Single(n => (string)n["name"] == "Left");
            Check((string)left["inputs"][0]["name"] == "Incoming" && (string)left["outputs"][0]["name"] == "Count",
                "input and output terminals remain distinct");
        }
    }

    private static void CheckFilter(string comparison, double minimum, double[] expected,
        bool wholeImage = false, bool calibrated = false, bool existingFilter = false)
    {
        using (var tool = new CogBlobTool())
        {
            var image = new CogImage8Grey(55, 9);
            // Three separate one-pixel-high components with known areas.
            for (int y = 0; y < 9; y++)
                for (int x = 0; x < 55; x++)
                    image.SetPixel(x, y, (byte)((y == 1 || y == 4 || y == 7) && x >= 1 && x <= 49 + y / 3 ? 255 : 0));
            if (calibrated)
            {
                image.CoordinateSpaceTree.AddSpace(image.SelectedSpaceName, "Calibrated",
                    new CogTransform2DLinear { Scaling = 2 }, true, CogAddSpaceConstants.ReplaceDuplicate);
                image.SelectedSpaceName = "Calibrated";
            }
            tool.InputImage = image;
            tool.RunParams.SegmentationParams.Mode = CogBlobSegmentationModeConstants.HardFixedThreshold;
            tool.RunParams.SegmentationParams.Polarity = CogBlobSegmentationPolarityConstants.LightBlobs;
            tool.RunParams.SegmentationParams.HardFixedThreshold = 128;
            tool.RunParams.ConnectivityMode = wholeImage ? CogBlobConnectivityModeConstants.WholeImageGreyScale : CogBlobConnectivityModeConstants.GreyScale;
            tool.RunParams.ConnectivityCleanup = CogBlobConnectivityCleanupConstants.None;
            if (existingFilter)
                tool.RunParams.RunTimeMeasures.Add(new CogBlobMeasure
                {
                    Measure = CogBlobMeasureConstants.Area, Mode = CogBlobMeasureModeConstants.Filter,
                    FilterMode = CogBlobFilterModeConstants.IncludeBlobsInRange, FilterRangeLow = 50, FilterRangeHigh = 50
                });
            int pixels = tool.RunParams.ConnectivityMinPixels;
            var request = new JObject { ["comparison"] = comparison, ["minimum_area"] = minimum, ["selected_space"] = image.SelectedSpaceName };
            var wrongSpace = (JObject)request.DeepClone();
            wrongSpace["selected_space"] = "different calibration";
            bool rejected = false;
            try { new BlobArea(tool, wrongSpace); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "do not mix coordinate spaces");
            string prefix = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            string source = prefix + ".vpp", inbox = prefix + ".json", candidate = prefix + ".trial.vpp";
            try
            {
                CogSerializer.SaveObjectToFile(tool, source);
                var revision = ProjectGraph.Fingerprint(source);
                var review = new ReviewedChange(source, inbox);
                using (var resumed = new ProjectSession(review))
                {
                    // A resumed chat starts a fresh driver; the first project operation loads the pinned file.
                    resumed.EnsureReviewProject("kb_search");
                    bool emptyBefore = resumed.Graph.Count == 0;
                    resumed.EnsureReviewProject("vpp_snapshot");
                    var first = JObject.FromObject(resumed.Snapshot("9.6"));
                    Check(emptyBefore && (string)first["revision"] == revision && first["nodes"].Any(),
                        "review mode loads only the pinned project, and only for project operations");
                    bool otherFile = false;
                    try { resumed.Load(inbox); } catch (InvalidOperationException) { otherFile = true; }
                    Check(otherFile, "review mode still refuses any other file");
                }
                using (var session = new ProjectSession(review))
                {
                    session.Load(source);
                    var snapshot = JObject.FromObject(session.Snapshot("9.6"));
                    request["revision"] = snapshot["revision"];
                    request["tool_id"] = snapshot["nodes"][0]["id"];
                    var proposal = session.Propose(request);
                    Check(JToken.DeepEquals(proposal, JObject.Parse(File.ReadAllText(inbox))) &&
                        ProjectGraph.Fingerprint(source) == revision && !File.Exists(candidate), "proposal round-trip leaves original unchanged");
                    bool blocked = false;
                    try { session.Save(); } catch (InvalidOperationException) { blocked = true; }
                    Check(blocked && !review.Allows("vpp_set_property") && !review.Allows("vpp_run_tool"), "review session cannot save or run directly");
                }
                var input = JObject.Parse(JsonConvert.SerializeObject(new { source, candidate, plan = JObject.Parse(File.ReadAllText(inbox)) }));
                var report = ReviewedChange.Stage(input);
                var after = report["after"];
                var areas = after["measurements"]["blobs"].Select(b => (double)b["area"]).OrderBy(a => a);
                Check((int)report["before"]["measurements"]["count"] == (wholeImage || existingFilter ? 1 : 3) && areas.SequenceEqual(expected),
                    $"{comparison} {minimum} retains exactly the expected blobs after serialization");
                var record = CogSerializer.LoadObjectFromFile(candidate + ".record");
                Check((record is ICogRecord && after["record_keys"].Any()) || (record is ICogImage && !after["record_keys"].Any()),
                    "trial evidence matches the returned record keys");
                using (var saved = (CogBlobTool)CogSerializer.LoadObjectFromFile(candidate))
                    Check(saved.RunParams.ConnectivityMinPixels == pixels && ProjectGraph.Fingerprint(source) == revision &&
                        (string)report["staged_revision"] == ProjectGraph.Fingerprint(candidate), "trial preserves cleanup and original revision");
                File.Delete(candidate);
                File.Delete(candidate + ".record");
                File.AppendAllText(source, "external edit");
                bool stale = false;
                try { ReviewedChange.Stage(input); } catch (IOException e) { stale = e.Message.Contains("stale"); }
                Check(stale && !File.Exists(candidate), "stale proposal rejected before staging");
            }
            finally
            {
                File.Delete(source);
                File.Delete(inbox);
                File.Delete(candidate);
                File.Delete(candidate + ".record");
            }
        }
    }
}
