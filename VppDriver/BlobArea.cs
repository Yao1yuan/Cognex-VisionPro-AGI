using System;
using System.IO;
using System.Linq;
using Cognex.VisionPro.Blob;
using Newtonsoft.Json.Linq;

namespace VppDriver
{
    internal sealed class BlobArea : ReviewedSetting
    {
        private readonly CogBlobTool tool;
        private readonly CogBlobMeasure existing;
        private readonly double minimum;
        private readonly bool strict;
        private readonly double low;
        private readonly double high;

        internal static object Describe(CogBlobTool blob)
        {
            return new
            {
                selected_space = blob.InputImage?.SelectedSpaceName,
                connectivity = blob.RunParams.ConnectivityMode.ToString(),
                cleanup_pixels = blob.RunParams.ConnectivityMinPixels,
                area_measures = Measures(blob).Select(m => new
                {
                    mode = m.Mode.ToString(), filter = m.FilterMode.ToString(),
                    low = m.FilterRangeLow, high = m.FilterRangeHigh
                }).ToArray()
            };
        }

        private static CogBlobMeasure[] Measures(CogBlobTool blob) =>
            blob.RunParams.RunTimeMeasures.Cast<CogBlobMeasure>()
                .Where(m => m.Measure == CogBlobMeasureConstants.Area).ToArray();

        internal BlobArea(CogBlobTool blob, JObject request)
        {
            tool = blob;
            if (tool.InputImage == null)
                throw new InvalidOperationException("A saved offline Blob input image is required. No acquisition will be started.");
            if (request["selected_space"]?.Type != JTokenType.String ||
                (string)request["selected_space"] != tool.InputImage.SelectedSpaceName)
                throw new ArgumentException("Use the exact selected_space from vpp_snapshot. No unit conversion is performed.");
            if (request["minimum_area"]?.Type != JTokenType.Integer && request["minimum_area"]?.Type != JTokenType.Float)
                throw new ArgumentException("minimum_area must be a JSON number, e.g. 50.5.");
            minimum = (double)request["minimum_area"];
            if (request["comparison"]?.Type != JTokenType.String ||
                ((string)request["comparison"] != "gt" && (string)request["comparison"] != "gte"))
                throw new ArgumentException("comparison must be gt or gte.");
            strict = (string)request["comparison"] == "gt";
            low = LowerBound(minimum, strict);

            var measures = Measures(tool);
            if (measures.Length > 1) throw new InvalidOperationException("Multiple area measures require manual review.");
            existing = measures.SingleOrDefault();
            high = double.MaxValue;
            if (existing != null && existing.Mode == CogBlobMeasureModeConstants.Filter)
            {
                if (existing.FilterMode != CogBlobFilterModeConstants.IncludeBlobsInRange)
                    throw new InvalidOperationException("Cannot replace an exclusion filter with a minimum area.");
                high = existing.FilterRangeHigh;
            }
            if (!(low <= high) || double.IsInfinity(high))
                throw new ArgumentException("The requested minimum conflicts with the existing upper bound.");
        }

        internal static double LowerBound(double value, bool strict)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0 || value == double.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(value), "Area must be a finite, non-negative measurement below Double.MaxValue.");
            // VisionPro includes both endpoints. A calibrated/weighted area is not an integer.
            if (!strict) return value;
            return value == 0 ? double.Epsilon : BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(value) + 1);
        }

        internal override string[] Paths => new[] { "RunParams.RunTimeMeasures" };
        internal override object Before => Describe(tool);
        internal override string Risk => "Changes filtered Blob results and downstream decisions. Only this offline Blob is verified; no job is run.";
        internal override object After => new
        {
            measure = "Area", mode = "Filter", filter = "IncludeBlobsInRange",
            low, high, comparison = strict ? "gt" : "gte", minimum_area = minimum
        };

        internal override void Apply()
        {
            var measure = existing ?? new CogBlobMeasure { Measure = CogBlobMeasureConstants.Area };
            measure.FilterMode = CogBlobFilterModeConstants.IncludeBlobsInRange;
            measure.FilterRangeHigh = high;
            measure.FilterRangeLow = low;
            measure.Mode = CogBlobMeasureModeConstants.Filter;
            if (existing == null) tool.RunParams.RunTimeMeasures.Add(measure);
        }

        internal override void CheckSaved(object savedTool)
        {
            var saved = (CogBlobTool)savedTool;
            var area = Measures(saved).Single();
            if (area.Mode != CogBlobMeasureModeConstants.Filter ||
                area.FilterMode != CogBlobFilterModeConstants.IncludeBlobsInRange ||
                area.FilterRangeLow != low || area.FilterRangeHigh != high ||
                saved.InputImage?.SelectedSpaceName != tool.InputImage.SelectedSpaceName ||
                saved.RunParams.ConnectivityMinPixels != tool.RunParams.ConnectivityMinPixels ||
                saved.RunParams.ConnectivityMode != tool.RunParams.ConnectivityMode)
                throw new InvalidDataException("The saved filter, connectivity or coordinate space did not round-trip.");
        }

        internal override object Baseline() => OfflineCopy(tool);

        internal override RunReport Verify(object baseline, object savedTool, string evidence, out RunReport before)
        {
            var control = (CogBlobTool)baseline;
            using (var trial = OfflineCopy((CogBlobTool)savedTool))
            {
                before = Run(control);
                // Remove just the old area criterion on the control. Other active
                // filters still apply, including when the new minimum is lower.
                var priorArea = Measures(control).SingleOrDefault();
                if (priorArea != null && priorArea.Mode == CogBlobMeasureModeConstants.Filter)
                {
                    priorArea.Mode = CogBlobMeasureModeConstants.PreCompute;
                    Run(control);
                }
                var expected = Areas(control).Where(a => (strict ? a > minimum : a >= minimum) && a <= high);
                // Whole-image connectivity has no boundary measurements.
                trial.LastRunRecordEnable = trial.RunParams.ConnectivityMode == CogBlobConnectivityModeConstants.WholeImageGreyScale
                    ? CogBlobLastRunRecordConstants.ResultsCenterOfMass : CogBlobLastRunRecordConstants.ResultsBoundary;
                var after = Run(trial);
                if (!expected.OrderBy(a => a).SequenceEqual(Areas(trial).OrderBy(a => a)))
                    throw new InvalidDataException("Filtered results do not match the approved area comparison.");
                var record = after.record_keys.Count > 0 ? (object)after.Record : trial.InputImage;
                using (var stream = new FileStream(evidence, FileMode.CreateNew, FileAccess.Write))
                    Cognex.VisionPro.CogSerializer.SaveObjectToStream(record, stream);
                return after;
            }
        }

        private static double[] Areas(CogBlobTool blob) =>
            blob.Results.GetBlobs(true).Cast<CogBlobResult>().Select(b => b.Area).ToArray();

        private static CogBlobTool OfflineCopy(CogBlobTool original)
        {
            var copy = new CogBlobTool(original);
            ((Cognex.VisionPro.ICogTool)copy).DataBindings.Clear();
            copy.InputImage = original.InputImage;
            return copy;
        }

        private static RunReport Run(CogBlobTool blob)
        {
            var report = RunReport.Execute(blob, false);
            if (report.Failed) throw new InvalidOperationException($"Blob run {report.run_id}: {report.exception ?? report.message ?? report.result}");
            return report;
        }
    }
}
