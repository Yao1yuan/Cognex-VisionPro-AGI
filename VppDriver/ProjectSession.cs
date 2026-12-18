using System;
using System.IO;
using Cognex.VisionPro;
using Newtonsoft.Json.Linq;

namespace VppDriver
{
    internal sealed class ProjectSession : IDisposable
    {
        private object root;
        private string file;
        private string revision;
        internal ProjectGraph Graph { get; private set; } = new ProjectGraph(null);
        internal ReviewedChange Review { get; }

        internal ProjectSession(ReviewedChange review = null)
        {
            Review = review;
        }

        internal string Load(string path)
        {
            Clear();
            path = Path.GetFullPath(path);
            Review?.CheckPath(path);
            using (var input = File.OpenRead(path))
            {
                var loaded = CogSerializer.LoadObjectFromStream(input) ?? throw new InvalidDataException("No root object in the VPP.");
                try
                {
                    revision = ProjectGraph.Fingerprint(path);
                    Graph = new ProjectGraph(loaded);
                    root = loaded;
                    file = path;
                }
                catch
                {
                    ProjectGraph.Release(loaded);
                    throw;
                }
            }
            return $"Loaded {Path.GetFileName(path)}. {Graph.Count} nodes (root: '<ROOT>').";
        }

        internal object Snapshot(string documentationVersion) => Graph.Snapshot(revision, documentationVersion);

        /// <summary>
        /// Each desktop turn starts a fresh driver, so an agent that resumes a conversation may
        /// query the project before loading it. In review mode only one project is allowed, so
        /// load it on the first project operation instead of failing that call.
        /// </summary>
        internal void EnsureReviewProject(string operation)
        {
            if (Review == null || root != null) return;
            switch (operation)
            {
                case "vpp_list_tools": case "vpp_snapshot": case "vpp_get_property": case "vpp_inspect":
                case "vpp_extract_script": case "vpp_plan_change":
                    Load(Review.Project);
                    break;
            }
        }

        internal JObject Propose(JObject request)
        {
            var plan = ReviewedChange.Plan(Graph, revision, request);
            Review?.Publish(plan);
            return plan;
        }

        internal void Save()
        {
            if (Review != null) throw new InvalidOperationException("A reviewed project cannot be written by MCP.");
            if (root == null) throw new InvalidOperationException("No project loaded.");
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".vpp";
            try
            {
                var updated = new ProjectGraph(root);
                CogSerializer.SaveObjectToFile(root, temp);
                var next = ProjectGraph.Fingerprint(temp);
                if (ProjectGraph.Fingerprint(file) != revision)
                    throw new IOException("Project changed on disk. Reload before editing.");
                File.Replace(temp, file, null);
                revision = next;
                Graph = updated;
            }
            catch
            {
                Clear();
                throw;
            }
            finally { File.Delete(temp); }
        }

        internal void Clear()
        {
            var old = root;
            root = null;
            revision = file = null;
            Graph = new ProjectGraph(null);
            ProjectGraph.Release(old);
        }

        /// <summary>
        /// Discards in-memory edits after a failed operation by loading the last saved file, so the
        /// agent can continue instead of finding an empty session. Returns a note for the reply.
        /// </summary>
        internal string Reload()
        {
            string path = file;
            if (path == null) return "No project was loaded.";
            try
            {
                Load(path);
                return "The project was reloaded from the last saved state; earlier successful edits are kept.";
            }
            catch (Exception ex)
            {
                Clear();
                return $"Reloading {Path.GetFileName(path)} failed ({ex.Message}); call vpp_load_file.";
            }
        }

        public void Dispose() => Clear();
    }
}
