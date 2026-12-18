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
            if (request == null || request.Count != 5 || revision == null || (string)request["revision"] != revision)
                throw new ArgumentException("Expected a current snapshot revision and exactly the five Blob plan fields.");
            var node = graph.Resolve((string)request["tool_id"]);
            if (node == null || node.Id != (string)request["tool_id"] || !(node.Tool is CogBlobTool tool))
                throw new ArgumentException("Expected the scoped ID of a CogBlobTool from vpp_snapshot.");
            var change = new BlobArea(tool, request);
            return JObject.FromObject(new
            {
                kind = "blob_area", tool_name = node.Name, node_count = graph.Count,
                runtime_assembly = typeof(ICogTool).Assembly.GetName().Version.ToString(), request,
                before = BlobArea.Describe(tool), after = change.Proposed,
                affected_bindings = graph.Dependents(node.Id).ToArray(),
                risk = "Changes filtered Blob results and downstream decisions. Only this offline Blob is verified; no job is run."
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
                CogBlobTool baseline = null;
                try
                {
                    var graph = new ProjectGraph(root);
                    if (!JToken.DeepEquals(Plan(graph, original, request), plan))
                        throw new InvalidDataException("The reviewed settings no longer match this project.");
                    string id = (string)request["tool_id"];
                    var change = new BlobArea((CogBlobTool)graph.Resolve(id).Tool, request);
                    var layout = graph.Layout();
                    baseline = change.Baseline();
                    change.Apply();
                    using (var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write))
                        CogSerializer.SaveObjectToStream(root, stream);
                    restored = CogSerializer.LoadObjectFromFile(candidate);
                    var saved = new ProjectGraph(restored);
                    if (!JToken.DeepEquals(layout, saved.Layout()))
                        throw new InvalidDataException("Project structure or bindings changed during serialization.");
                    var blob = (CogBlobTool)saved.Resolve(id).Tool;
                    change.CheckSaved(blob);
                    var after = change.Verify(baseline, blob, candidate + ".record", out var before);
                    return JObject.FromObject(new
                    {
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
    }
}
