using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Cognex.VisionPro.QuickBuild;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;
using Newtonsoft.Json.Linq;

namespace VppDriver
{
    // IDs describe positions in one revision, not identities across edits.
    internal sealed class ProjectGraph
    {
        internal sealed class Node
        {
            internal string Id;
            internal string Parent;
            internal string Name;
            internal object Tool;
        }

        private readonly List<Node> nodes = new List<Node>();
        private readonly Dictionary<string, Node> keys = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<object, string> endpoints = new Dictionary<object, string>();

        internal ProjectGraph(object root)
        {
            if (root == null) return;
            Visit(root, "@root", null);
            keys.Add("<ROOT>", nodes[0]);
            foreach (var group in nodes.GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(group.Key) || keys.ContainsKey(group.Key)) continue;
                if (group.Count() == 1) keys.Add(group.Key, group.First());
            }
        }

        private void Visit(object tool, string id, string parent)
        {
            if (tool == null) return;
            var node = new Node { Id = id, Parent = parent, Tool = tool, Name = NameOf(tool) };
            nodes.Add(node);
            keys.Add(id, node);
            endpoints.Add(tool, id);
            if (tool is CogJobManager manager)
            {
                for (int i = 0; i < manager.JobCount; i++) Visit(manager.Job(i), id + ":j" + i, id);
                return;
            }
            if (tool is CogJob job)
            {
                Visit(job.VisionTool, id + ":vision", id);
                return;
            }
            IEnumerable children = null;
            if (tool is CogToolBlock block)
            {
                endpoints[block.Inputs] = id + ":inputs";
                endpoints[block.Outputs] = id + ":outputs";
                children = block.Tools;
            }
            else if (tool is CogToolGroup group) children = group.Tools;
            else if (!(tool is string)) children = tool as IEnumerable;
            if (children == null) return;
            if (children is CogToolCollection tools)
            {
                // The collection also implements IDictionary. Index by execution
                // position rather than relying on the dictionary enumerator.
                for (int i = 0; i < tools.Count; i++) Visit(tools[i], id + ":t" + i, id);
                return;
            }
            int index = 0;
            foreach (object child in children)
            {
                if (child is ICogTool || child is CogJob) Visit(child, id + ":t" + index, id);
                index++;
            }
        }

        internal Node Resolve(string key)
        {
            if (key == null) return null;
            if (keys.TryGetValue(key, out var node)) return node;
            var matches = nodes.Where(n => string.Equals(n.Name, key, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1)
                throw new InvalidOperationException($"Ambiguous tool '{key}'. Use one of: {string.Join(", ", matches.Select(n => n.Id))}.");
            return null;
        }

        private static string NameOf(object tool)
        {
            if (tool is ICogTool visionTool) return visionTool.Name ?? "";
            if (tool is CogJob job) return job.Name ?? "";
            return tool.GetType().GetProperty("Name")?.GetValue(tool)?.ToString() ?? "";
        }

        internal static string ScriptSource(object tool)
        {
            if (tool is CogToolBlock block) return block.Script?.Source;
            if (tool is CogToolGroup group) return group.Script?.Source;
            if (tool is CogJob job) return job.JobScript?.Source;
            return null;
        }

        private string Key(Node node)
        {
            if (node.Parent == null) return "<ROOT>";
            return keys.TryGetValue(node.Name, out var found) && found == node ? node.Name : node.Id;
        }

        internal int Count => nodes.Count;
        internal IEnumerable<string> Keys => nodes.Select(Key);
        internal IEnumerable<object> Listing => nodes.Select(n => new
        {
            key = Key(n), type = n.Tool.GetType().Name, is_root = n.Parent == null,
            original_name = n.Name, id = n.Id, parent_id = n.Parent
        });

        private string Endpoint(object value) =>
            value != null && endpoints.TryGetValue(value, out var id) ? id : null;

        private IEnumerable<JObject> Bindings(object owner)
        {
            if (!(owner is ICogTool tool) || tool.DataBindings == null) yield break;
            foreach (CogDataBinding binding in tool.DataBindings)
            {
                yield return JObject.FromObject(new
                {
                    source_id = Endpoint(binding.Source), source_path = binding.SourcePath,
                    destination_id = Endpoint(binding.Destination), destination_path = binding.DestinationPath,
                    update_error = binding.UpdateException?.Message
                });
            }
        }

        private IEnumerable<JObject> Connections(Node node)
        {
            var block = node.Tool as CogToolBlock;
            return Bindings(node.Tool).Concat(Bindings(block?.Inputs)).Concat(Bindings(block?.Outputs));
        }

        internal IEnumerable<JObject> Dependents(string id) =>
            nodes.SelectMany(Connections).Where(b => (string)b["source_id"] == id);

        /// <summary>Bindings owned by the node (its DataBindings and, for a ToolBlock, its terminals).</summary>
        internal IEnumerable<JObject> ConnectionsOf(Node node) => Connections(node);

        internal IEnumerable<Node> Children(string id) => nodes.Where(n => n.Parent == id);

        internal JArray Layout() => JArray.FromObject(nodes.Select(n => new
        {
            id = n.Id, name = n.Name, type = n.Tool.GetType().FullName,
            inputs = n.Tool is CogToolBlock inputBlock ? Terminals(inputBlock.Inputs) : null,
            outputs = n.Tool is CogToolBlock outputBlock ? Terminals(outputBlock.Outputs) : null,
            bindings = Connections(n)
        }));

        private static IEnumerable<object> Terminals(CogToolBlockTerminalCollection terminals)
        {
            foreach (CogToolBlockTerminal terminal in terminals)
                yield return new { id = terminal.ID, name = terminal.Name, value_type = terminal.ValueType?.FullName };
        }

        internal object Snapshot(string revision, string documentationVersion)
        {
            if (Count == 0) throw new InvalidOperationException("Load a project before requesting a snapshot.");
            return new
            {
                revision,
                runtime_assembly = typeof(ICogTool).Assembly.GetName().Version.ToString(),
                documentation_version = documentationVersion,
                nodes = nodes.Select(n =>
                {
                    var block = n.Tool as CogToolBlock;
                    var group = n.Tool as CogToolGroup;
                    return new
                    {
                        id = n.Id, parent_id = n.Parent, key = Key(n), name = n.Name, type = n.Tool.GetType().FullName,
                        script_host = block != null || group != null || n.Tool is CogJob,
                        has_script = !string.IsNullOrWhiteSpace(ScriptSource(n.Tool)),
                        inputs = block == null ? null : Terminals(block.Inputs),
                        outputs = block == null ? null : Terminals(block.Outputs),
                        bindings = Connections(n),
                        blob = n.Tool is CogBlobTool blob ? BlobArea.Describe(blob) : null
                    };
                })
            };
        }

        internal static string Fingerprint(string file)
        {
            using (var stream = File.OpenRead(file))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        internal static void Release(object root)
        {
            if (root is CogJobManager manager) manager.Shutdown();
            else if (root is CogJob job) job.Shutdown();
            else if (root is IDisposable disposable) disposable.Dispose();
        }
    }
}
