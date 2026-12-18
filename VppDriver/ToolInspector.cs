using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Cognex.VisionPro.CalibFix;
using Cognex.VisionPro.Caliper;
using Cognex.VisionPro.PMAlign;
using Cognex.VisionPro.QuickBuild;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;
using Newtonsoft.Json.Linq;

namespace VppDriver
{
    /// <summary>
    /// One read-only call that returns the settings an engineer checks first for a tool, so the
    /// agent does not walk the object graph with many vpp_get_property calls. Nothing is run.
    /// Mode dependencies are listed only where the VisionPro 9.6 Help states them.
    /// </summary>
    internal static class ToolInspector
    {
        private const string Note =
            "Read from the loaded file; nothing was run. run_status and results are from the last run stored in the project, if any. " +
            "Each path works with vpp_get_property. active/depends_on appear only where the VisionPro Help states the condition; " +
            "absent means no documented condition. Open help_id with kb_resolve, then kb_open.";

        internal static JObject Inspect(ProjectGraph graph, string key)
        {
            if (graph.Count == 0) throw new InvalidOperationException("Load a project before inspecting a tool.");
            var node = graph.Resolve(key) ?? throw new ArgumentException($"Unknown tool '{key}'. Use an id or key from vpp_snapshot.");
            object tool = node.Tool;
            var output = new JObject
            {
                ["id"] = node.Id,
                ["name"] = node.Name,
                ["type"] = tool.GetType().FullName,
                ["type_help_id"] = "T:" + tool.GetType().FullName,
                ["parent_id"] = node.Parent,
            };
            var p = new Params();
            string kind;
            switch (tool)
            {
                case CogBlobTool blob: kind = "blob"; Blob(blob, p, output); break;
                case CogPMAlignTool pm: kind = "pmalign"; PMAlign(pm, p, output); break;
                case CogCaliperTool caliper: kind = "caliper"; Caliper(caliper, p, output); break;
                case CogFixtureTool fixture: kind = "fixture"; Fixture(fixture, p); break;
                case CogToolBlock block: kind = "toolblock"; Container(graph, node, output, block.Script?.Source); Terminals(block, output); break;
                case CogToolGroup group: kind = "toolgroup"; Container(graph, node, output, group.Script?.Source); break;
                case CogJob job: kind = "job"; Container(graph, node, output, job.JobScript?.Source); break;
                default: kind = "generic"; break;
            }
            output["kind"] = kind;
            if (tool is ICogTool visionTool) output["run_status"] = RunStatus(visionTool);
            var input = InputImage(tool);
            if (input != null) output["input_image"] = input;
            output["params"] = p.List;
            output["bindings"] = new JArray(graph.ConnectionsOf(node));
            output["used_by"] = new JArray(graph.Dependents(node.Id));
            if (kind == "generic")
                output["hint"] = "No tool-specific summary for this type. Use kb_members with type_help_id, then vpp_get_property.";
            output["note"] = Note;
            return output;
        }

        /// <summary>The tool-specific settings only, for comparing a tool before and after a change.</summary>
        internal static JArray Parameters(object tool)
        {
            var p = new Params();
            var ignored = new JObject();
            switch (tool)
            {
                case CogBlobTool blob: Blob(blob, p, ignored); break;
                case CogPMAlignTool pm: PMAlign(pm, p, ignored); break;
                case CogCaliperTool caliper: Caliper(caliper, p, ignored); break;
                case CogFixtureTool fixture: Fixture(fixture, p); break;
            }
            return p.List;
        }

        // ---------- Blob ----------

        private static readonly string[] Thresholding =
        {
            "HardFixedThreshold", "HardRelativeThreshold", "HardDynamicThreshold", "SoftFixedThreshold", "SoftRelativeThreshold"
        };

        private static void Blob(CogBlobTool tool, Params p, JObject output)
        {
            var run = tool.RunParams;
            if (run == null) return;
            var seg = run.SegmentationParams;
            if (seg != null)
            {
                const string s = "RunParams.SegmentationParams.";
                string mode = seg.Mode.ToString();
                p.Add(seg, s, "Mode");
                p.Add(seg, s, "Polarity", when: ("SegmentationParams.Mode", Thresholding, mode));
                p.Add(seg, s, "HardFixedThreshold", when: ("SegmentationParams.Mode", new[] { "HardFixedThreshold" }, mode));
                p.Add(seg, s, "HardRelativeThreshold", when: ("SegmentationParams.Mode", new[] { "HardRelativeThreshold" }, mode), unit: "%");
                var tails = new[] { "HardRelativeThreshold", "HardDynamicThreshold", "SoftRelativeThreshold" };
                p.Add(seg, s, "TailLow", when: ("SegmentationParams.Mode", tails, mode), unit: "%");
                p.Add(seg, s, "TailHigh", when: ("SegmentationParams.Mode", tails, mode), unit: "%");
                p.Add(seg, s, "SoftFixedThresholdLow", when: ("SegmentationParams.Mode", new[] { "SoftFixedThreshold" }, mode));
                p.Add(seg, s, "SoftFixedThresholdHigh", when: ("SegmentationParams.Mode", new[] { "SoftFixedThreshold" }, mode));
                p.Add(seg, s, "SoftRelativeThresholdLow", when: ("SegmentationParams.Mode", new[] { "SoftRelativeThreshold" }, mode), unit: "%");
                p.Add(seg, s, "SoftRelativeThresholdHigh", when: ("SegmentationParams.Mode", new[] { "SoftRelativeThreshold" }, mode), unit: "%");
                p.Add(seg, s, "Softness");
                p.Add(seg, s, "ScalingValue", when: ("SegmentationParams.Mode", new[] { "None", "Map", "SubtractionImage" }, mode));
                p.Add(seg, s, "SubtractionImage", when: ("SegmentationParams.Mode", new[] { "SubtractionImage" }, mode));
            }
            const string r = "RunParams.";
            string connectivity = run.ConnectivityMode.ToString();
            p.Add(run, r, "ConnectivityMode");
            var cleanupModes = new[] { "GreyScale", "Labeled" }; // Not available in WholeImageGreyScale.
            p.Add(run, r, "ConnectivityCleanup", when: ("ConnectivityMode", cleanupModes, connectivity));
            p.Add(run, r, "ConnectivityMinPixels", when: ("ConnectivityMode", cleanupModes, connectivity), unit: "pixels");
            p.Add(run, r, "MorphologyOperations", value: run.MorphologyOperations == null ? null
                : new JArray(run.MorphologyOperations.Cast<object>().Select(o => o.ToString())));
            p.Add(run, r, "RegionMode");
            p.Add(run, r, "SortEnabled");
            p.Add(run, r, "SortMeasure", when: ("SortEnabled", new[] { "True" }, run.SortEnabled.ToString()));
            p.Add(run, r, "SortAscending", when: ("SortEnabled", new[] { "True" }, run.SortEnabled.ToString()));
            p.Add(run, r, "InputImageMask");
            var measures = run.RunTimeMeasures;
            if (measures != null)
            {
                for (int i = 0; i < measures.Count; i++)
                {
                    var m = measures[i];
                    string prefix = $"RunParams.RunTimeMeasures.Item[{i}].";
                    string use = m.Mode.ToString();
                    p.Add(m, prefix, "Measure");
                    p.Add(m, prefix, "Mode");
                    var filter = ($"RunTimeMeasures.Item[{i}].Mode", new[] { "Filter" }, use);
                    p.Add(m, prefix, "FilterMode", when: filter);
                    p.Add(m, prefix, "FilterRangeLow", when: filter, unit: "selected space of InputImage");
                    p.Add(m, prefix, "FilterRangeHigh", when: filter, unit: "selected space of InputImage");
                }
            }
            p.Add(tool, "", "Region");
            output["results"] = Safe(() => tool.Results == null ? null : new JObject
            {
                ["blob_count"] = tool.Results.GetBlobs()?.Count
            });
        }

        // ---------- PMAlign ----------

        private static void PMAlign(CogPMAlignTool tool, Params p, JObject output)
        {
            var pattern = tool.Pattern;
            if (pattern != null)
            {
                const string s = "Pattern.";
                p.Add(pattern, s, "Trained");
                p.Add(pattern, s, "TrainAlgorithm");
                p.Add(pattern, s, "TrainMode");
                p.Add(pattern, s, "IgnorePolarity");
                p.Add(pattern, s, "GrainLimitAutoSelect");
                p.Add(pattern, s, "TrainImage");
                p.Add(pattern, s, "TrainRegion");
            }
            var run = tool.RunParams;
            if (run != null)
            {
                const string r = "RunParams.";
                p.Add(run, r, "RunAlgorithm");
                p.Add(run, r, "RunMode");
                p.Add(run, r, "AcceptThreshold");
                p.Add(run, r, "ApproximateNumberToFind");
                p.Add(run, r, "ContrastThreshold");
                p.Add(run, r, "EdgeThreshold");
                p.Add(run, r, "CoarseAcceptThresholdEnabled");
                p.Add(run, r, "CoarseAcceptThreshold", when: ("CoarseAcceptThresholdEnabled", new[] { "True" }, run.CoarseAcceptThresholdEnabled.ToString()));
                // PatMax is used by PatMax and by BestTrained when the pattern is trained for PatMax;
                // only the explicit cases are reported as active or inactive.
                string algorithm = run.RunAlgorithm.ToString();
                if (algorithm == "PatMax" || algorithm == "PatQuick")
                    p.Add(run, r, "ScoreUsingClutter", when: ("RunAlgorithm", new[] { "PatMax" }, algorithm));
                else p.Add(run, r, "ScoreUsingClutter");
                p.Add(run, r, "OutsideRegionThreshold");
                p.Add(run, r, "XYOverlap");
                p.Add(run, r, "SearchRegionMode");
                p.Add(run, r, "GrainLimitsUsePattern");
                var own = ("GrainLimitsUsePattern", new[] { "False" }, run.GrainLimitsUsePattern.ToString());
                p.Add(run, r, "GrainLimitCoarse", when: own);
                p.Add(run, r, "GrainLimitFine", when: own);
                p.Add(run, r, "TimeoutEnabled");
                p.Add(run, r, "Timeout", when: ("TimeoutEnabled", new[] { "True" }, run.TimeoutEnabled.ToString()), unit: "ms");
                Zone(p, run.ZoneAngle, "RunParams.ZoneAngle.", "rad");
                Zone(p, run.ZoneScale, "RunParams.ZoneScale.", null);
                Zone(p, run.ZoneScaleX, "RunParams.ZoneScaleX.", null);
                Zone(p, run.ZoneScaleY, "RunParams.ZoneScaleY.", null);
            }
            p.Add(tool, "", "SearchRegion");
            output["results"] = Safe(() => tool.Results == null ? null : new JObject { ["count"] = tool.Results.Count });
        }

        private static void Zone(Params p, object zone, string prefix, string unit)
        {
            if (zone == null) return;
            string configuration = zone.GetType().GetProperty("Configuration")?.GetValue(zone)?.ToString();
            string dependency = prefix.Substring("RunParams.".Length) + "Configuration";
            p.Add(zone, prefix, "Configuration");
            p.Add(zone, prefix, "Nominal", when: (dependency, new[] { "Nominal" }, configuration), unit: unit);
            p.Add(zone, prefix, "Low", when: (dependency, new[] { "LowHigh" }, configuration), unit: unit);
            p.Add(zone, prefix, "High", when: (dependency, new[] { "LowHigh" }, configuration), unit: unit);
        }

        // ---------- Caliper ----------

        private static void Caliper(CogCaliperTool tool, Params p, JObject output)
        {
            var run = tool.RunParams;
            if (run != null)
            {
                const string r = "RunParams.";
                string mode = run.EdgeMode.ToString();
                p.Add(run, r, "EdgeMode");
                p.Add(run, r, "Edge0Polarity");
                p.Add(run, r, "Edge1Polarity", when: ("EdgeMode", new[] { "Pair" }, mode));
                p.Add(run, r, "Edge0Position");
                p.Add(run, r, "Edge1Position", when: ("EdgeMode", new[] { "Pair" }, mode));
                p.Add(run, r, "ContrastThreshold");
                p.Add(run, r, "FilterHalfSizeInPixels", unit: "pixels");
                p.Add(run, r, "MaxResults");
                p.Add(run, r, "SamplingMode");
                p.Add(run, r, "SingleEdgeScorers", when: ("EdgeMode", new[] { "SingleEdge" }, mode), value: Scorers(run.SingleEdgeScorers));
                p.Add(run, r, "TwoEdgeScorers", when: ("EdgeMode", new[] { "Pair" }, mode), value: Scorers(run.TwoEdgeScorers));
            }
            var region = tool.Region;
            if (region != null)
            {
                foreach (string name in new[] { "CenterX", "CenterY", "SideXLength", "SideYLength" }) p.Add(region, "Region.", name);
                p.Add(region, "Region.", "Rotation", unit: "rad");
                p.Add(region, "Region.", "Skew", unit: "rad");
            }
            else p.Add(tool, "", "Region");
            output["results"] = Safe(() => tool.Results == null ? null : new JObject { ["count"] = tool.Results.Count });
        }

        private static JToken Scorers(IEnumerable scorers) =>
            scorers == null ? null : new JArray(scorers.Cast<object>().Select(s => s.GetType().Name));

        // ---------- Fixture ----------

        private static void Fixture(CogFixtureTool tool, Params p)
        {
            var run = tool.RunParams;
            if (run == null) return;
            const string r = "RunParams.";
            p.Add(run, r, "Action");
            p.Add(run, r, "FixturedSpaceName");
            p.Add(run, r, "FixturedSpaceNameDuplicateHandling");
            p.Add(run, r, "SpaceToOutput");
            p.Add(run, r, "UnfixturedFromFixturedTransform");
            if (run.UnfixturedFromFixturedTransform is CogTransform2DLinear linear)
            {
                string prefix = "RunParams.UnfixturedFromFixturedTransform.(Cognex.VisionPro.CogTransform2DLinear).";
                foreach (string name in new[] { "TranslationX", "TranslationY", "Scaling", "Aspect" }) p.Add(linear, prefix, name);
                p.Add(linear, prefix, "Rotation", unit: "rad");
                p.Add(linear, prefix, "Skew", unit: "rad");
            }
        }

        // ---------- Containers ----------

        private static void Container(ProjectGraph graph, ProjectGraph.Node node, JObject output, string script)
        {
            output["has_script"] = !string.IsNullOrWhiteSpace(script);
            output["children"] = new JArray(graph.Children(node.Id).Select(c => new JObject
            {
                ["id"] = c.Id, ["name"] = c.Name, ["type"] = c.Tool.GetType().Name
            }));
        }

        private static void Terminals(CogToolBlock block, JObject output)
        {
            JArray List(CogToolBlockTerminalCollection terminals) => new JArray(terminals.Cast<CogToolBlockTerminal>().Select(t => new JObject
            {
                ["name"] = t.Name, ["value_type"] = t.ValueType?.FullName, ["value"] = Format(Safe(() => t.Value))
            }));
            output["inputs"] = List(block.Inputs);
            output["outputs"] = List(block.Outputs);
            output["terminal_help_id"] = "P:Cognex.VisionPro.Implementation.CogTrackedItemBase.Value";
        }

        // ---------- Common ----------

        private static JObject RunStatus(ICogTool tool)
        {
            var status = Safe(() => tool.RunStatus);
            if (status == null) return null;
            return new JObject
            {
                ["result"] = Safe(() => status.Result.ToString()),
                ["message"] = Safe(() => status.Message),
                ["processing_ms"] = Safe(() => (double?)status.ProcessingTime),
                ["help_id"] = "P:Cognex.VisionPro.ICogRunStatus.Result"
            };
        }

        private static JObject InputImage(object tool)
        {
            var property = tool.GetType().GetProperty("InputImage", BindingFlags.Public | BindingFlags.Instance);
            if (property == null || !typeof(ICogImage).IsAssignableFrom(property.PropertyType)) return null;
            var image = Safe(() => property.GetValue(tool) as ICogImage);
            return new JObject
            {
                ["present"] = image != null,
                ["type"] = image?.GetType().Name,
                ["width"] = image == null ? null : Safe(() => (int?)image.Width),
                ["height"] = image == null ? null : Safe(() => (int?)image.Height),
                ["selected_space"] = image == null ? null : Safe(() => image.SelectedSpaceName)
            };
        }

        private static T Safe<T>(Func<T> read)
        {
            try { return read(); }
            catch (Exception) { return default; }
        }

        // Simple values are shown as is; VisionPro objects only by type, so the reply stays small.
        internal static JToken Format(object value)
        {
            switch (value)
            {
                case null: return JValue.CreateNull();
                case string s: return s;
                case bool b: return b;
                case Enum e: return e.ToString();
                case double d: return double.IsNaN(d) || double.IsInfinity(d) ? (JToken)d.ToString(System.Globalization.CultureInfo.InvariantCulture) : d;
                case float f: return (double)f;
                case int _: case long _: case short _: case byte _: case uint _: return JToken.FromObject(value);
                default: return "<" + value.GetType().Name + ">";
            }
        }

        private sealed class Params
        {
            internal readonly JArray List = new JArray();

            internal void Add(object owner, string prefix, string name, (string Property, string[] Values, string Current)? when = null,
                string unit = null, JToken value = null)
            {
                var property = Find(owner.GetType(), name);
                var entry = new JObject { ["path"] = prefix + name };
                if (property == null)
                {
                    entry["error"] = "Property not found on " + owner.GetType().FullName;
                    List.Add(entry);
                    return;
                }
                try { entry["value"] = value ?? Format(property.GetValue(owner)); }
                catch (TargetInvocationException ex) { entry["error"] = ex.InnerException?.Message ?? ex.Message; }
                if (unit != null) entry["unit"] = unit;
                if (unit == "rad" && entry["value"]?.Type == JTokenType.Float)
                    entry["value_deg"] = Math.Round((double)entry["value"] * 180.0 / Math.PI, 6);
                if (when.HasValue)
                {
                    var (dependsOn, values, current) = when.Value;
                    entry["depends_on"] = dependsOn + " in [" + string.Join(", ", values) + "]";
                    entry["active"] = current != null && values.Contains(current);
                }
                entry["help_id"] = "P:" + property.DeclaringType.FullName + "." + name;
                List.Add(entry);
            }

            // Most-derived public declaration, so overrides and 'new' members are not ambiguous.
            private static PropertyInfo Find(Type type, string name)
            {
                for (var t = type; t != null; t = t.BaseType)
                {
                    var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (p != null && p.GetIndexParameters().Length == 0) return p;
                }
                return null;
            }
        }
    }
}
