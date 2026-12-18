using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Cognex.VisionPro.Caliper;
using Cognex.VisionPro.PMAlign;
using Newtonsoft.Json.Linq;

namespace VppDriver
{
    /// <summary>
    /// One kind of reviewed change. Each kind validates the request against the current tool
    /// (including whether the setting takes effect in the current mode), applies it to the copy
    /// being staged, checks the saved copy and runs an isolated before/after trial.
    /// </summary>
    internal abstract class ReviewedSetting
    {
        internal static readonly string[] Kinds = { "blob_area", "blob_threshold", "pmalign_accept", "caliper_contrast" };

        internal abstract object Before { get; }
        internal abstract object After { get; }
        /// <summary>Tool-relative path prefixes this change may alter (vpp_inspect paths).</summary>
        internal abstract string[] Paths { get; }
        internal abstract string Risk { get; }
        internal abstract void Apply();
        internal abstract void CheckSaved(object saved);
        /// <summary>Offline copy with the current settings, taken before Apply.</summary>
        internal abstract object Baseline();
        internal abstract RunReport Verify(object baseline, object saved, string evidence, out RunReport before);

        internal static string KindOf(JObject request)
        {
            var kind = request?["kind"];
            if (kind == null) return "blob_area"; // Requests from before kinds existed.
            if (kind.Type != JTokenType.String || !Kinds.Contains((string)kind))
                throw new ArgumentException("kind must be one of: " + string.Join(", ", Kinds) + ".");
            return (string)kind;
        }

        internal static ReviewedSetting Create(object tool, JObject request)
        {
            string kind = KindOf(request);
            var expected = kind == "blob_area"
                ? new[] { "revision", "tool_id", "selected_space", "comparison", "minimum_area" }
                : new[] { "revision", "tool_id", "value" };
            var actual = request.Properties().Select(p => p.Name).Where(n => n != "kind").ToArray();
            if (actual.Length != expected.Length || expected.Except(actual).Any())
                throw new ArgumentException($"A {kind} proposal takes exactly: {string.Join(", ", expected)}" + (kind == "blob_area" ? "." : ", kind."));
            switch (kind)
            {
                case "blob_area":
                    return new BlobArea(tool as CogBlobTool ?? throw WrongTool(kind, "CogBlobTool"), request);
                case "blob_threshold":
                    return new BlobThreshold(tool as CogBlobTool ?? throw WrongTool(kind, "CogBlobTool"), Number(request));
                case "pmalign_accept":
                    return new PMAlignAccept(tool as CogPMAlignTool ?? throw WrongTool(kind, "CogPMAlignTool"), Number(request));
                default:
                    return new CaliperContrast(tool as CogCaliperTool ?? throw WrongTool(kind, "CogCaliperTool"), Number(request));
            }
        }

        private static Exception WrongTool(string kind, string type) =>
            new ArgumentException($"{kind} requires the scoped ID of a {type} from vpp_snapshot.");

        private static double Number(JObject request)
        {
            var value = request["value"];
            if (value?.Type != JTokenType.Integer && value?.Type != JTokenType.Float)
                throw new ArgumentException("value must be a JSON number with a decimal point, e.g. 0.65.");
            double number = (double)value;
            if (double.IsNaN(number) || double.IsInfinity(number)) throw new ArgumentException("value must be finite.");
            return number;
        }

        // Shared by the kinds below: isolated copies keep the stored input image and lose bindings,
        // so a trial cannot reach upstream tools, cameras or scripts.
        internal static T OfflineCopy<T>(T copy, ICogImage input) where T : ICogTool
        {
            copy.DataBindings.Clear();
            copy.GetType().GetProperty("InputImage").SetValue(copy, input);
            return copy;
        }

        internal static RunReport Run(ICogTool tool)
        {
            // The copy is a single vision tool without bindings or scripts; see OfflineCopy.
            var report = RunReport.Execute(tool, true);
            if (report.Failed) throw new InvalidOperationException($"Trial run {report.run_id}: {report.exception ?? report.message ?? report.result}");
            return report;
        }

        internal static void SaveEvidence(RunReport after, ICogImage input, string evidence)
        {
            object record = after.record_keys.Count > 0 ? (object)after.Record : input;
            using (var stream = new FileStream(evidence, FileMode.CreateNew, FileAccess.Write))
                CogSerializer.SaveObjectToStream(record, stream);
        }
    }

    /// <summary>A single numeric setting with a documented range and, where the Help states one, a mode condition.</summary>
    internal abstract class ScalarSetting<T> : ReviewedSetting where T : class, ICogTool
    {
        protected readonly T Tool;
        protected readonly double Current;
        protected readonly double Value;
        private readonly string path;
        private readonly string helpId;

        protected ScalarSetting(T tool, double value, string path, string helpId, double min, double max, bool integer)
        {
            Tool = tool;
            this.path = path;
            this.helpId = helpId;
            if (InputImage(tool) == null)
                throw new InvalidOperationException("A saved offline input image is required for the trial. No acquisition will be started.");
            if (value < min || value > max || (integer && value != Math.Floor(value)))
                throw new ArgumentOutOfRangeException(nameof(value), $"{path} must be {(integer ? "an integer" : "a number")} from {min} to {max} ({helpId}).");
            Value = value;
            Current = Read(tool);
            if (Current == Value) throw new ArgumentException($"{path} is already {Value}. Nothing to propose.");
        }

        protected abstract double Read(T tool);
        protected abstract void Write(T tool, double value);
        protected abstract T Copy(T tool);
        /// <summary>Settings that decide whether the changed value takes effect.</summary>
        protected virtual object Context => null;
        /// <summary>Documented property of the trial results; throws if violated.</summary>
        protected virtual void CheckTrial(T trial) { }

        private static ICogImage InputImage(T tool) => tool.GetType().GetProperty("InputImage").GetValue(tool) as ICogImage;

        internal override string[] Paths => new[] { path };
        internal override object Before => new { path, value = Current, help_id = helpId, context = Context, selected_space = InputImage(Tool).SelectedSpaceName };
        internal override object After => new { path, value = Value };
        internal override void Apply() => Write(Tool, Value);

        internal override void CheckSaved(object saved)
        {
            if (!(saved is T tool) || Read(tool) != Value)
                throw new InvalidDataException($"{path} did not round-trip.");
        }

        internal override object Baseline() => OfflineCopy(Copy(Tool), InputImage(Tool));

        internal override RunReport Verify(object baseline, object saved, string evidence, out RunReport before)
        {
            var control = (T)baseline;
            var trial = OfflineCopy(Copy((T)saved), InputImage(Tool));
            try
            {
                before = Run(control);
                var after = Run(trial);
                CheckTrial(trial);
                SaveEvidence(after, InputImage(trial), evidence);
                return after;
            }
            finally { ProjectGraph.Release(trial); }
        }
    }

    internal sealed class BlobThreshold : ScalarSetting<CogBlobTool>
    {
        internal BlobThreshold(CogBlobTool tool, double value)
            : base(Check(tool), value, "RunParams.SegmentationParams.HardFixedThreshold",
                "P:Cognex.VisionPro.Blob.CogBlobSegmentationParams.HardFixedThreshold", 0, 65535, true) { }

        // HardFixedThreshold is only used by the HardFixedThreshold segmentation mode.
        private static CogBlobTool Check(CogBlobTool tool)
        {
            var mode = tool.RunParams.SegmentationParams.Mode;
            if (mode != CogBlobSegmentationModeConstants.HardFixedThreshold)
                throw new InvalidOperationException($"SegmentationParams.Mode is {mode}. HardFixedThreshold only takes effect in " +
                    "HardFixedThreshold mode (T:Cognex.VisionPro.Blob.CogBlobSegmentationModeConstants). Changing the mode needs a manual review.");
            return tool;
        }

        protected override double Read(CogBlobTool tool) => tool.RunParams.SegmentationParams.HardFixedThreshold;
        protected override void Write(CogBlobTool tool, double value) => tool.RunParams.SegmentationParams.HardFixedThreshold = (int)value;
        protected override CogBlobTool Copy(CogBlobTool tool) => new CogBlobTool(tool);
        protected override object Context => new
        {
            mode = Tool.RunParams.SegmentationParams.Mode.ToString(),
            polarity = Tool.RunParams.SegmentationParams.Polarity.ToString()
        };
        internal override string Risk => "Changes which pixels are blob or background, so blob count, areas and every downstream decision can change. Only this offline Blob copy is verified; no job is run.";
    }

    internal sealed class PMAlignAccept : ScalarSetting<CogPMAlignTool>
    {
        internal PMAlignAccept(CogPMAlignTool tool, double value)
            : base(Check(tool), value, "RunParams.AcceptThreshold", "P:Cognex.VisionPro.PMAlign.CogPMAlignRunParams.AcceptThreshold", 0, 1, false) { }

        private static CogPMAlignTool Check(CogPMAlignTool tool)
        {
            if (tool.Pattern == null || !tool.Pattern.Trained)
                throw new InvalidOperationException("The PMAlign pattern is not trained; a threshold trial would not find anything.");
            return tool;
        }

        protected override double Read(CogPMAlignTool tool) => tool.RunParams.AcceptThreshold;
        protected override void Write(CogPMAlignTool tool, double value) => tool.RunParams.AcceptThreshold = value;
        protected override CogPMAlignTool Copy(CogPMAlignTool tool) => new CogPMAlignTool(tool);
        protected override object Context => new
        {
            run_algorithm = Tool.RunParams.RunAlgorithm.ToString(),
            coarse_accept_enabled = Tool.RunParams.CoarseAcceptThresholdEnabled,
            coarse_accept = Tool.RunParams.CoarseAcceptThreshold,
            approximate_number_to_find = Tool.RunParams.ApproximateNumberToFind
        };
        // The Help notes PMAlign may return instances slightly below the threshold, so scores are reported, not asserted.
        internal override string Risk => "Changes which pattern instances are accepted, so the pose used by fixtures and downstream tools can change or be missing. PMAlign may return instances slightly below the threshold. Only this offline PMAlign copy is verified; no job is run.";
    }

    internal sealed class CaliperContrast : ScalarSetting<CogCaliperTool>
    {
        internal CaliperContrast(CogCaliperTool tool, double value)
            : base(tool, value, "RunParams.ContrastThreshold", "P:Cognex.VisionPro.Caliper.CogCaliper.ContrastThreshold", 0, 255, false) { }

        protected override double Read(CogCaliperTool tool) => tool.RunParams.ContrastThreshold;
        protected override void Write(CogCaliperTool tool, double value) => tool.RunParams.ContrastThreshold = value;
        protected override CogCaliperTool Copy(CogCaliperTool tool) => new CogCaliperTool(tool);
        protected override object Context => new
        {
            edge_mode = Tool.RunParams.EdgeMode.ToString(),
            edge0_polarity = Tool.RunParams.Edge0Polarity.ToString(),
            edge1_polarity = Tool.RunParams.EdgeMode == CogCaliperEdgeModeConstants.Pair ? Tool.RunParams.Edge1Polarity.ToString() : null,
            max_results = Tool.RunParams.MaxResults
        };

        // Help: only edges with contrast greater than ContrastThreshold are considered.
        protected override void CheckTrial(CogCaliperTool trial)
        {
            bool pair = trial.RunParams.EdgeMode == CogCaliperEdgeModeConstants.Pair;
            for (int i = 0; i < trial.Results.Count; i++)
            {
                var result = trial.Results[i];
                if (!(result.Edge0.Contrast > Value) || (pair && !(result.Edge1.Contrast > Value)))
                    throw new InvalidDataException("A trial edge does not exceed the proposed contrast threshold.");
            }
        }
        internal override string Risk => "Changes which edges are considered, so edge positions, widths and downstream measurements can change or be missing. Only this offline Caliper copy is verified; no job is run.";
    }
}
