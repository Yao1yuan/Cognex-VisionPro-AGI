using System;
using System.IO;
using System.Linq;
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Cognex.VisionPro.Caliper;
using Cognex.VisionPro.PMAlign;
using Cognex.VisionPro.ToolBlock;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VppDriver;

internal static partial class Program
{
    private static void CheckReviewKinds()
    {
        CheckBlobThreshold();
        CheckCaliperContrast();
        CheckPMAlignAccept();
        CheckRequestShape();
    }

    // Saves root to a temporary file, proposes through a review session and stages the proposal.
    private static JObject ProposeAndStage(object root, string toolKey, JObject request, out JObject plan)
    {
        string prefix = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string source = prefix + ".vpp", inbox = prefix + ".json", candidate = prefix + ".trial.vpp";
        try
        {
            CogSerializer.SaveObjectToFile(root, source);
            string revision = ProjectGraph.Fingerprint(source);
            using (var session = new ProjectSession(new ReviewedChange(source, inbox)))
            {
                session.Load(source);
                request["revision"] = revision;
                request["tool_id"] = session.Graph.Resolve(toolKey).Id;
                plan = session.Propose(request);
            }
            var report = ReviewedChange.Stage(JObject.FromObject(new { source, candidate, plan }));
            Check(ProjectGraph.Fingerprint(source) == revision && (string)report["staged_revision"] == ProjectGraph.Fingerprint(candidate),
                $"{request["kind"]}: staging leaves the original unchanged and reports the candidate revision");
            return report;
        }
        finally
        {
            foreach (string file in new[] { source, inbox, candidate, candidate + ".record" }) File.Delete(file);
        }
    }

    private static T Rejects<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T e) { return e; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    // Placeholder revision and tool ID; ProposeAndStage replaces them with real ones.
    private static JObject Request(string kind, double value) =>
        new JObject { ["kind"] = kind, ["value"] = value, ["revision"] = "r", ["tool_id"] = "t" };

    private static void CheckBlobThreshold()
    {
        var block = new CogToolBlock { Name = "Root" };
        var blob = new CogBlobTool { Name = "Spots" };
        var image = new CogImage8Grey(60, 9);
        // Three one-pixel-high stripes with grey values 100, 160 and 220.
        byte[] grey = { 100, 160, 220 };
        for (int y = 0; y < 9; y++)
            for (int x = 0; x < 60; x++)
                image.SetPixel(x, y, (byte)(y % 3 == 1 && x >= 2 && x < 50 ? grey[y / 3] : 0));
        blob.InputImage = image;
        blob.RunParams.SegmentationParams.Mode = CogBlobSegmentationModeConstants.HardFixedThreshold;
        blob.RunParams.SegmentationParams.Polarity = CogBlobSegmentationPolarityConstants.LightBlobs;
        blob.RunParams.SegmentationParams.HardFixedThreshold = 128;
        blob.RunParams.ConnectivityCleanup = CogBlobConnectivityCleanupConstants.None;
        block.Tools.Add(blob);
        try
        {
            var report = ProposeAndStage(block, "Spots", Request("blob_threshold", 200), out var plan);
            Check((double)plan["before"]["value"] == 128 && (double)plan["after"]["value"] == 200
                && (string)plan["before"]["context"]["mode"] == "HardFixedThreshold" && (string)plan["kind"] == "blob_threshold",
                "blob_threshold plan reports old and new value with the mode");
            Check((int)report["before"]["measurements"]["count"] == 2 && (int)report["after"]["measurements"]["count"] == 1,
                "raising the hard threshold from 128 to 200 keeps only the 220 stripe in the trial");

            var graph = new ProjectGraph(block);
            Rejects<ArgumentException>(() => ReviewedSetting.Create(blob, Request("blob_threshold", 128)));
            Rejects<ArgumentOutOfRangeException>(() => ReviewedSetting.Create(blob, Request("blob_threshold", 65536)));
            Rejects<ArgumentOutOfRangeException>(() => ReviewedSetting.Create(blob, Request("blob_threshold", 12.5)));
            Check(true, "same value, out of range and fractional thresholds are rejected");

            blob.RunParams.SegmentationParams.Mode = CogBlobSegmentationModeConstants.HardDynamicThreshold;
            var inactive = Rejects<InvalidOperationException>(() => ReviewedSetting.Create(blob, Request("blob_threshold", 200)));
            Check(inactive.Message.Contains("HardDynamicThreshold"), "a threshold that is inactive in the current mode is rejected with the mode");
            blob.RunParams.SegmentationParams.Mode = CogBlobSegmentationModeConstants.HardFixedThreshold;

            block.Inputs.Add(new CogToolBlockTerminal("Threshold", 150));
            string id = block.Inputs[0].ID;
            ((ICogTool)blob).DataBindings.Add("RunParams.SegmentationParams.HardFixedThreshold", block.Inputs, $"Item[\"{id}\"].Value.(System.Int32)");
            graph = new ProjectGraph(block);
            var request = Request("blob_threshold", 200);
            request["revision"] = "r";
            request["tool_id"] = graph.Resolve("Spots").Id;
            var bound = Rejects<InvalidOperationException>(() => ReviewedChange.Plan(graph, "r", request));
            Check(bound.Message.Contains("binding"), "a setting driven by a binding is rejected");
        }
        finally { ProjectGraph.Release(block); }
    }

    private static void CheckCaliperContrast()
    {
        var block = new CogToolBlock { Name = "Root" };
        var caliper = new CogCaliperTool { Name = "Edge" };
        // Two vertical steps: 0 -> 40 at x = 30 (contrast 40) and 40 -> 140 at x = 60 (contrast 100).
        var image = new CogImage8Grey(90, 40);
        for (int y = 0; y < 40; y++)
            for (int x = 0; x < 90; x++)
                image.SetPixel(x, y, (byte)(x < 30 ? 0 : x < 60 ? 40 : 140));
        caliper.InputImage = image;
        caliper.Region = new CogRectangleAffine();
        caliper.Region.SetCenterLengthsRotationSkew(45, 20, 80, 20, 0, 0);
        caliper.RunParams.EdgeMode = CogCaliperEdgeModeConstants.SingleEdge;
        caliper.RunParams.Edge0Polarity = CogCaliperPolarityConstants.DarkToLight;
        caliper.RunParams.ContrastThreshold = 5;
        caliper.RunParams.MaxResults = 5;
        block.Tools.Add(caliper);
        try
        {
            var report = ProposeAndStage(block, "Edge", Request("caliper_contrast", 60), out var plan);
            var before = report["before"]["measurements"];
            var after = report["after"]["measurements"];
            Console.WriteLine($"   caliper before {before}\n   caliper after {after}");
            Check((int)before["count"] == 2 && (int)after["count"] == 1 && (double)after["results"][0]["edge0_contrast"] > 60,
                "raising the contrast threshold from 5 to 60 drops the 40-contrast edge in the trial");
            Check((string)plan["before"]["context"]["edge_mode"] == "SingleEdge" && plan["before"]["context"]["edge1_polarity"].Type == JTokenType.Null,
                "caliper plan reports the edge mode; the second edge does not apply in SingleEdge mode");
            Rejects<ArgumentOutOfRangeException>(() => ReviewedSetting.Create(caliper, Request("caliper_contrast", 300)));
            caliper.InputImage = null;
            Rejects<InvalidOperationException>(() => ReviewedSetting.Create(caliper, Request("caliper_contrast", 60)));
            Check(true, "caliper rejects out-of-range contrast and a missing offline image");
        }
        finally { ProjectGraph.Release(block); }
    }

    private static void CheckPMAlignAccept()
    {
        using (var untrained = new CogPMAlignTool { InputImage = new CogImage8Grey(8, 8) })
            Check(Rejects<InvalidOperationException>(() => ReviewedSetting.Create(untrained, Request("pmalign_accept", 0.7))).Message.Contains("trained"),
                "an untrained PMAlign pattern is rejected");
        string sample = Environment.GetEnvironmentVariable("VPRO_SAMPLE")
            ?? @"C:\Program Files\Cognex\VisionPro\Samples\QuickBuild\Count holes using ToolBlocks_Job_9000.vpp";
        if (!File.Exists(sample)) { Console.WriteLine("SKIP: PMAlign trial, sample not found"); return; }
        var root = CogSerializer.LoadObjectFromFile(sample);
        try
        {
            var graph = new ProjectGraph(root);
            var pm = (CogPMAlignTool)graph.Resolve("CogPMAlignTool1").Tool;
            Rejects<ArgumentOutOfRangeException>(() => ReviewedSetting.Create(pm, Request("pmalign_accept", 1.5)));
            var report = ProposeAndStage(root, "CogPMAlignTool1", Request("pmalign_accept", 0.7), out var plan);
            var before = report["before"]["measurements"];
            var after = report["after"]["measurements"];
            Console.WriteLine($"   pmalign before {before}\n   pmalign after {after}");
            Check((double)plan["before"]["value"] == 0.5 && (string)plan["before"]["context"]["run_algorithm"] == "BestTrained",
                "pmalign plan on the sample reports 0.5 and the run algorithm");
            Check((int)before["count"] >= 1 && before["results"].All(r => r["score"] != null) && (string)report["kind"] == "pmalign_accept",
                "the sample PMAlign trial finds the part before the change and reports scores");
            var blob = (CogBlobTool)graph.Resolve("CogBlobTool1").Tool;
            Check(Rejects<InvalidOperationException>(() => ReviewedSetting.Create(blob, Request("blob_threshold", 100))).Message.Contains("HardDynamicThreshold"),
                "sample CogBlobTool1 uses HardDynamicThreshold, so a hard threshold proposal is rejected");
        }
        finally { ProjectGraph.Release(root); }
    }

    private static void CheckRequestShape()
    {
        using (var blob = new CogBlobTool { InputImage = new CogImage8Grey(8, 8) })
        {
            Rejects<ArgumentException>(() => ReviewedSetting.Create(blob, Request("blob_size", 1)));
            Rejects<ArgumentException>(() => ReviewedSetting.Create(blob, new JObject { ["kind"] = "blob_threshold", ["value"] = 1, ["extra"] = 1, ["revision"] = "r", ["tool_id"] = "t" }));
            Rejects<ArgumentException>(() => ReviewedSetting.Create(blob, new JObject { ["kind"] = "pmalign_accept", ["value"] = 0.5, ["revision"] = "r", ["tool_id"] = "t" }));
            var legacy = new JObject { ["revision"] = "r", ["tool_id"] = "t", ["selected_space"] = blob.InputImage.SelectedSpaceName, ["comparison"] = "gte", ["minimum_area"] = 5 };
            Check(ReviewedSetting.Create(blob, legacy) is BlobArea, "a request without kind is still a Blob area proposal");
            Check(true, "unknown kinds, extra fields and the wrong tool type are rejected");
        }
    }
}
