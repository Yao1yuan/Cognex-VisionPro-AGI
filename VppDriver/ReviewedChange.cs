using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VppDriver
{
    // The agent can only publish a proposal. The desktop host starts a separate
    // non-MCP process for staging and owns the final file replacement.
    internal sealed class ReviewedChange
    {
        private readonly string project;
        private readonly string inbox;
        private readonly HashSet<string> operations;

        internal ReviewedChange(string projectPath, string inboxPath)
        {
            project = Path.GetFullPath(projectPath);
            inbox = Path.GetFullPath(inboxPath);
            if (!string.Equals(Path.GetExtension(inbox), ".json", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Expected a JSON proposal destination.");
            string manifest = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "review-tools.json");
            operations = new HashSet<string>(JsonConvert.DeserializeObject<string[]>(File.ReadAllText(manifest)), StringComparer.Ordinal);
        }

        internal string Project => project;

        internal bool Allows(string name)
        {
            if (!operations.Contains(name)) return false;
            switch (name)
            {
                case "vpp_load_file": case "vpp_list_tools": case "vpp_snapshot":
                case "vpp_get_property": case "vpp_extract_script": case "vpp_plan_change": case "vpp_inspect":
                case "kb_search": case "kb_open": case "kb_resolve": case "kb_members": return true;
                default: return false;
            }
        }

        internal void CheckPath(string path)
        {
            if (!string.Equals(project, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Only the selected project is available in review mode.");
        }

        internal void Publish(JObject plan)
        {
            if (ProjectGraph.Fingerprint(project) != (string)plan["request"]["revision"])
                throw new IOException("Project changed. Reload and plan again.");
            using (var stream = new FileStream(inbox, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                writer.Write(plan.ToString(Formatting.None));
        }

        internal static JObject Plan(ProjectGraph graph, string revision, JObject request)
        {
            if (request == null || revision == null || request["revision"]?.Type != JTokenType.String || (string)request["revision"] != revision)
                throw new ArgumentException("Expected the current snapshot revision. Take a fresh vpp_snapshot.");
            var node = graph.Resolve((string)request["tool_id"]);
            if (node == null || node.Id != (string)request["tool_id"])
                throw new ArgumentException("Expected a scoped tool ID from vpp_snapshot.");
            var change = ReviewedSetting.Create(node.Tool, request);
            // A binding on the changed setting would overwrite the reviewed value at run time.
            var bound = graph.ConnectionsOf(node).Where(b => (string)b["destination_id"] == node.Id
                && change.Paths.Any(p => ((string)b["destination_path"] ?? "").StartsWith(p, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (bound.Length > 0)
                throw new InvalidOperationException($"{bound[0]["destination_path"]} is set by a binding from {bound[0]["source_id"]}.{bound[0]["source_path"]}; a reviewed value would be overwritten at run time.");
            return JObject.FromObject(new
            {
                kind = ReviewedSetting.KindOf(request), tool_name = node.Name, node_count = graph.Count,
                runtime_assembly = typeof(ICogTool).Assembly.GetName().Version.ToString(), request,
                before = change.Before, after = change.After,
                affected_bindings = graph.Dependents(node.Id).ToArray(),
                risk = change.Risk
            });
        }

        internal static JObject Stage(JObject input)
        {
            var plan = input["plan"] as JObject ?? throw new InvalidDataException("Missing approved plan.");
            var request = plan["request"] as JObject ?? throw new InvalidDataException("Missing request.");
            string source = Path.GetFullPath((string)input["source"]);
            string candidate = Path.GetFullPath((string)input["candidate"]);
            if (!string.Equals(Path.GetDirectoryName(candidate), Path.GetDirectoryName(source), StringComparison.OrdinalIgnoreCase)
                || !candidate.EndsWith(".vpp", StringComparison.OrdinalIgnoreCase) || File.Exists(candidate))
                throw new IOException("Expected a new sibling VPP for staging.");

            using (var streamIn = File.OpenRead(source))
            {
                string original = ProjectGraph.Fingerprint(source);
                if ((string)request["revision"] != original) throw new IOException("The approved project revision is stale.");
                var root = CogSerializer.LoadObjectFromStream(streamIn);
                object restored = null;
                object baseline = null;
                try
                {
                    var graph = new ProjectGraph(root);
                    if (!JToken.DeepEquals(Plan(graph, original, request), plan))
                        throw new InvalidDataException("The reviewed settings no longer match this project.");
                    string id = (string)request["tool_id"];
                    var tool = graph.Resolve(id).Tool;
                    var change = ReviewedSetting.Create(tool, request);
                    var layout = graph.Layout();
                    var unchanged = ToolInspector.Parameters(tool);
                    baseline = change.Baseline();
                    change.Apply();
                    var applied = ToolInspector.Parameters(tool);
                    CheckOnly(change.Paths, unchanged, applied);
                    using (var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write))
                        CogSerializer.SaveObjectToStream(root, stream);
                    restored = CogSerializer.LoadObjectFromFile(candidate);
                    var saved = new ProjectGraph(restored);
                    if (!JToken.DeepEquals(layout, saved.Layout()))
                        throw new InvalidDataException("Project structure or bindings changed during serialization.");
                    var savedTool = saved.Resolve(id).Tool;
                    if (!JToken.DeepEquals(applied, ToolInspector.Parameters(savedTool)))
                        throw new InvalidDataException("The saved tool settings differ from the reviewed change.");
                    change.CheckSaved(savedTool);
                    var after = change.Verify(baseline, savedTool, candidate + ".record", out var before);
                    return JObject.FromObject(new
                    {
                        kind = ReviewedSetting.KindOf(request),
                        revision = original, staged_revision = ProjectGraph.Fingerprint(candidate),
                        record_revision = ProjectGraph.Fingerprint(candidate + ".record"), before, after
                    });
                }
                finally
                {
                    ProjectGraph.Release(baseline);
                    ProjectGraph.Release(restored);
                    ProjectGraph.Release(root);
                }
            }
        }

        // Every setting vpp_inspect reports outside the change's own paths must stay as it was.
        private static void CheckOnly(string[] paths, JArray before, JArray after)
        {
            string Key(JToken e) => (string)e["path"];
            bool Allowed(string path) => paths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            var old = before.ToDictionary(Key, e => e["value"]);
            var changed = after.Where(e => !Allowed(Key(e)) && (!old.TryGetValue(Key(e), out var v) || !JToken.DeepEquals(v, e["value"])))
                .Select(Key).Concat(old.Keys.Where(k => !Allowed(k) && !after.Any(e => Key(e) == k))).ToArray();
            if (changed.Length > 0)
                throw new InvalidDataException("The change also altered: " + string.Join(", ", changed));
        }
    }
}
