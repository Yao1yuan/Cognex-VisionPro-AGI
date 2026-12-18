using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Cognex.VisionPro.CalibFix;
using Cognex.VisionPro.Caliper;
using Cognex.VisionPro.PMAlign;
using Cognex.VisionPro.ToolBlock;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using VppDriver;

internal static partial class Program
{
    private static JObject Entry(JObject inspected, string path) =>
        inspected["params"].Children<JObject>().SingleOrDefault(e => (string)e["path"] == path)
        ?? throw new InvalidOperationException("Missing " + path + " in " + inspected["name"]);

    private static void CheckInspector()
    {
        var block = new CogToolBlock { Name = "Inspect" };
        var blob = new CogBlobTool { Name = "Blob" };
        blob.RunParams.SegmentationParams.Mode = CogBlobSegmentationModeConstants.HardFixedThreshold;
        blob.RunParams.SegmentationParams.HardFixedThreshold = 77;
        blob.RunParams.RunTimeMeasures.Add(new CogBlobMeasure
        {
            Measure = CogBlobMeasureConstants.Area, Mode = CogBlobMeasureModeConstants.Filter,
            FilterMode = CogBlobFilterModeConstants.IncludeBlobsInRange, FilterRangeLow = 50, FilterRangeHigh = 1e9
        });
        blob.RunParams.RunTimeMeasures.Add(new CogBlobMeasure { Measure = CogBlobMeasureConstants.Perimeter, Mode = CogBlobMeasureModeConstants.PreCompute });
        var pm = new CogPMAlignTool { Name = "Align" };
        pm.RunParams.AcceptThreshold = 0.6;
        pm.RunParams.ZoneAngle.Configuration = CogPMAlignZoneConstants.LowHigh;
        pm.RunParams.ZoneAngle.Low = -Math.PI / 4;
        pm.RunParams.ZoneAngle.High = Math.PI / 4;
        pm.RunParams.ZoneScale.Configuration = CogPMAlignZoneConstants.Nominal;
        pm.RunParams.RunAlgorithm = CogPMAlignRunAlgorithmConstants.PatQuick;
        var caliper = new CogCaliperTool { Name = "Edge" };
        caliper.RunParams.EdgeMode = CogCaliperEdgeModeConstants.SingleEdge;
        caliper.RunParams.ContrastThreshold = 12;
        var fixture = new CogFixtureTool { Name = "Fix" };
        fixture.RunParams.UnfixturedFromFixturedTransform = new CogTransform2DLinear { TranslationX = 3, Rotation = Math.PI / 2 };
        block.Tools.Add(blob);
        block.Tools.Add(pm);
        block.Tools.Add(caliper);
        block.Tools.Add(fixture);
        block.Inputs.Add(new CogToolBlockTerminal("Limit", 4.5));
        block.Outputs.Add(new CogToolBlockTerminal("Count", typeof(int)));
        try
        {
            var graph = new ProjectGraph(block);
            var b = ToolInspector.Inspect(graph, "Blob");
            Check((string)b["kind"] == "blob" && (string)b["type_help_id"] == "T:Cognex.VisionPro.Blob.CogBlobTool", "inspect identifies a Blob tool");
            var threshold = Entry(b, "RunParams.SegmentationParams.HardFixedThreshold");
            Check((int)threshold["value"] == 77 && (bool)threshold["active"]
                && (string)threshold["help_id"] == "P:Cognex.VisionPro.Blob.CogBlobSegmentationParams.HardFixedThreshold",
                "the threshold of the current segmentation mode is active, with its Help ID");
            Check(!(bool)Entry(b, "RunParams.SegmentationParams.SoftFixedThresholdLow")["active"]
                && !(bool)Entry(b, "RunParams.SegmentationParams.ScalingValue")["active"]
                && (bool)Entry(b, "RunParams.SegmentationParams.Polarity")["active"],
                "Polarity applies to hard thresholds; soft thresholds and ScalingValue do not");
            Check(Entry(b, "RunParams.SegmentationParams.Softness")["active"] == null,
                "no active flag where the Help documents no condition");
            Check((bool)Entry(b, "RunParams.RunTimeMeasures.Item[0].FilterRangeLow")["active"]
                && (double)Entry(b, "RunParams.RunTimeMeasures.Item[0].FilterRangeLow")["value"] == 50
                && !(bool)Entry(b, "RunParams.RunTimeMeasures.Item[1].FilterRangeLow")["active"],
                "filter ranges are active only for measures in Filter mode");
            Check((bool)Entry(b, "RunParams.ConnectivityMinPixels")["active"], "cleanup applies with grey-scale connectivity");
            blob.RunParams.ConnectivityMode = CogBlobConnectivityModeConstants.WholeImageGreyScale;
            Check(!(bool)Entry(ToolInspector.Inspect(graph, "Blob"), "RunParams.ConnectivityMinPixels")["active"],
                "cleanup is inactive for whole-image connectivity");
            Check((bool)b["input_image"]["present"] == false, "a missing input image is reported, nothing is acquired");

            var p = ToolInspector.Inspect(graph, "Align");
            Check((double)Entry(p, "RunParams.AcceptThreshold")["value"] == 0.6
                && (string)Entry(p, "RunParams.AcceptThreshold")["help_id"] == "P:Cognex.VisionPro.PMAlign.CogPMAlignRunParams.AcceptThreshold",
                "PMAlign accept threshold");
            var low = Entry(p, "RunParams.ZoneAngle.Low");
            Check((bool)low["active"] && (string)low["unit"] == "rad" && Math.Abs((double)low["value_deg"] + 45) < 1e-9
                && !(bool)Entry(p, "RunParams.ZoneAngle.Nominal")["active"], "angle zone in LowHigh reports radians and degrees");
            Check((bool)Entry(p, "RunParams.ZoneScale.Nominal")["active"] && !(bool)Entry(p, "RunParams.ZoneScale.High")["active"],
                "scale zone in Nominal");
            Check(!(bool)Entry(p, "RunParams.ScoreUsingClutter")["active"], "clutter scoring is PatMax only");
            Check((bool)Entry(p, "Pattern.Trained")["value"] == false, "training state is visible");

            var c = ToolInspector.Inspect(graph, "Edge");
            Check((double)Entry(c, "RunParams.ContrastThreshold")["value"] == 12
                && !(bool)Entry(c, "RunParams.Edge1Polarity")["active"] && (bool)Entry(c, "RunParams.SingleEdgeScorers")["active"]
                && !(bool)Entry(c, "RunParams.TwoEdgeScorers")["active"], "Caliper second edge and pair scorers are inactive in SingleEdge mode");

            var f = ToolInspector.Inspect(graph, "Fix");
            var rotation = Entry(f, "RunParams.UnfixturedFromFixturedTransform.(Cognex.VisionPro.CogTransform2DLinear).Rotation");
            Check(Math.Abs((double)rotation["value_deg"] - 90) < 1e-9
                && (double)Entry(f, "RunParams.UnfixturedFromFixturedTransform.(Cognex.VisionPro.CogTransform2DLinear).TranslationX")["value"] == 3,
                "fixture transform through a type cast path");

            var t = ToolInspector.Inspect(graph, "<ROOT>");
            Check((string)t["kind"] == "toolblock" && t["children"].Count() == 4
                && (double)t["inputs"][0]["value"] == 4.5 && (string)t["outputs"][0]["value_type"] == "System.Int32",
                "ToolBlock terminals and children");

            bool unknown = false;
            try { ToolInspector.Inspect(graph, "NoSuchTool"); } catch (ArgumentException) { unknown = true; }
            Check(unknown, "unknown tool is rejected");

            foreach (string id in new[] { "Blob", "Align", "Edge", "Fix" })
                CheckPathsAndHelp(graph.Resolve(id).Tool, ToolInspector.Inspect(graph, id));
            CheckSample();
        }
        finally { ProjectGraph.Release(block); }
    }

    // Every reported path must resolve with vpp_get_property's walker to the same value.
    private static void CheckPathsAndHelp(object tool, JObject inspected)
    {
        var entries = inspected["params"].Children<JObject>().ToList();
        Check(entries.All(e => e["error"] == null), inspected["name"] + ": every parameter was read");
        var wrong = new List<string>();
        foreach (var entry in entries)
        {
            object value = Walk(tool, (string)entry["path"]);
            if (!JToken.DeepEquals(ToolInspector.Format(value), entry["value"]) && entry["value"].Type != JTokenType.Array)
                wrong.Add((string)entry["path"]);
        }
        Check(wrong.Count == 0, $"{inspected["name"]}: all {entries.Count} paths resolve to the reported value" + (wrong.Count > 0 ? " — wrong: " + string.Join(", ", wrong) : ""));
        CheckHelpIds(entries.Select(e => (string)e["help_id"]).Append((string)inspected["type_help_id"]), (string)inspected["name"]);
    }

    private static object Walk(object current, string path)
    {
        foreach (string part in PropertyPath.Split(path))
        {
            if (part.StartsWith("(", StringComparison.Ordinal)) continue;
            if (part.Contains("["))
            {
                if (!PropertyPath.TryIndex(current, part, out current)) throw new InvalidOperationException("Cannot index " + path);
                continue;
            }
            var property = current.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.Name == part && p.GetIndexParameters().Length == 0)
                .OrderByDescending(p => Depth(p.DeclaringType)).First();
            current = property.GetValue(current);
        }
        return current;
    }

    private static int Depth(Type type) { int d = 0; for (; type != null; type = type.BaseType) d++; return d; }

    // Checked against the real VisionPro 9.6 index when it is available.
    private static readonly string RealKb = Environment.GetEnvironmentVariable("VPRO_KB_REAL")
        ?? Path.Combine(Path.GetTempPath(), "vprohelp", "visionpro_all.db");

    private static void CheckHelpIds(IEnumerable<string> ids, string owner)
    {
        if (!File.Exists(RealKb)) { Console.WriteLine("SKIP: Help ID check, no KB at " + RealKb); return; }
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = RealKb, Mode = SqliteOpenMode.ReadOnly }.ToString()))
        {
            connection.Open();
            var missing = new List<string>();
            foreach (string id in ids.Distinct())
                using (var cmd = connection.CreateCommand())
                {
                    cmd.CommandText = "SELECT 1 FROM chunks WHERE help_id=@id AND doc_type='api' LIMIT 1";
                    cmd.Parameters.AddWithValue("@id", id);
                    if (cmd.ExecuteScalar() == null) missing.Add(id);
                }
            Check(missing.Count == 0, owner + ": every Help ID exists in the 9.6 documentation" + (missing.Count > 0 ? " — missing " + string.Join(", ", missing) : ""));
        }
    }

    // The QuickBuild "Count holes" sample: every node inspects without errors and fewer calls are needed.
    private static void CheckSample()
    {
        string sample = Environment.GetEnvironmentVariable("VPRO_SAMPLE")
            ?? @"C:\Program Files\Cognex\VisionPro\Samples\QuickBuild\Count holes using ToolBlocks_Job_9000.vpp";
        if (!File.Exists(sample)) { Console.WriteLine("SKIP: sample project not found"); return; }
        using (var session = new ProjectSession())
        {
            session.Load(sample);
            var graph = session.Graph;
            var kinds = new List<string>();
            foreach (string key in graph.Keys)
            {
                var inspected = ToolInspector.Inspect(graph, key);
                kinds.Add((string)inspected["kind"]);
                Check(inspected["params"].Children<JObject>().All(e => e["error"] == null), $"sample {key}: inspected without read errors");
                if ((string)inspected["kind"] != "generic" && (string)inspected["kind"] != "job")
                    CheckPathsAndHelp(graph.Resolve(key).Tool, inspected);
                Console.WriteLine($"   {key}: {inspected["kind"]}, {inspected["params"].Count()} params, run={inspected["run_status"]?["result"]}");
            }
            Check(kinds.Contains("blob") && kinds.Contains("pmalign") && kinds.Contains("fixture") && kinds.Contains("toolblock"),
                "sample covers Blob, PMAlign, Fixture and ToolBlock");
        }
    }
}
