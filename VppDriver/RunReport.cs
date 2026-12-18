using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Cognex.VisionPro.Caliper;
using Cognex.VisionPro.PMAlign;
using Cognex.VisionPro.QuickBuild;
using Newtonsoft.Json;

namespace VppDriver
{
    internal sealed class RunReport
    {
        public string run_id { get; } = Guid.NewGuid().ToString("N");
        public bool completed { get; private set; }
        public string result { get; private set; }
        public string message { get; private set; }
        public string exception { get; private set; }
        public object measurements { get; private set; }
        public List<string> record_keys { get; } = new List<string>();
        public List<object> jobs { get; } = new List<object>();
        [JsonIgnore] internal bool Failed => !completed || result == "Error" || exception != null;
        [JsonIgnore] internal ICogRecord Record { get; private set; }

        internal static RunReport Execute(object target, bool confirmExternal)
        {
            if (target == null) throw new ArgumentException("Tool not found. Use vpp_snapshot.");
            if (!(target is CogBlobTool) && !confirmExternal)
                throw new InvalidOperationException("Confirm external effects, including scripts and acquisition, before running this target.");
            var report = new RunReport();
            try
            {
                if (target is CogJobManager manager)
                    report.RunJobs(manager, Enumerable.Range(0, manager.JobCount).Select(i => manager.Job(i)).ToArray());
                else if (target is CogJob job) report.RunJobs(null, new[] { job });
                else if (target is ICogTool tool) report.RunTool(tool);
                else throw new ArgumentException("Target is not a runnable VisionPro tool or job.");
            }
            catch (Exception ex)
            {
                report.result = "Error";
                report.exception = ex.GetBaseException().Message;
                report.message = ex.Message;
            }
            return report;
        }

        private void RunTool(ICogTool tool)
        {
            tool.Run();
            var status = tool.RunStatus ?? throw new InvalidOperationException("Missing tool run status.");
            completed = true;
            result = status.Result.ToString();
            message = status.Message;
            exception = status.Exception?.Message;
            if (Failed) return;
            if (tool is CogBlobTool blob)
            {
                var blobs = blob.Results.GetBlobs(true);
                measurements = new
                {
                    count = blobs.Count,
                    selected_space = blob.InputImage.SelectedSpaceName,
                    blobs = blobs.Cast<CogBlobResult>().Take(100).Select(b => new
                    {
                        area = b.Area, x = b.CenterOfMassX, y = b.CenterOfMassY
                    }).ToArray(),
                    truncated = blobs.Count > 100
                };
            }
            else if (tool is CogPMAlignTool pm && pm.Results != null)
            {
                var found = pm.Results;
                measurements = new
                {
                    count = found.Count,
                    selected_space = pm.InputImage?.SelectedSpaceName,
                    results = Enumerable.Range(0, Math.Min(found.Count, 100)).Select(i => found[i]).Select(r =>
                    {
                        var pose = r.GetPose();
                        return new { score = r.Score, x = pose?.TranslationX, y = pose?.TranslationY, rotation = pose?.Rotation };
                    }).ToArray(),
                    truncated = found.Count > 100
                };
            }
            else if (tool is CogCaliperTool caliper && caliper.Results != null)
            {
                var found = caliper.Results;
                measurements = new
                {
                    count = found.Count,
                    selected_space = caliper.InputImage?.SelectedSpaceName,
                    results = Enumerable.Range(0, Math.Min(found.Count, 100)).Select(i => found[i]).Select(r => new
                    {
                        score = r.Score, x = r.PositionX, y = r.PositionY, width = r.Width,
                        edge0_contrast = r.Edge0?.Contrast, edge1_contrast = r.Edge1?.Contrast
                    }).ToArray(),
                    truncated = found.Count > 100
                };
            }
            Record = tool.CreateLastRunRecord();
            CollectKeys(Record, "");
        }

        private void CollectKeys(ICogRecord record, string parent)
        {
            if (record == null) return;
            var key = string.IsNullOrEmpty(parent) ? record.RecordKey : parent + "." + record.RecordKey;
            if (record.Content is ICogImage) record_keys.Add(key);
            if (record.SubRecords == null) return;
            foreach (ICogRecord child in record.SubRecords) CollectKeys(child, key);
        }

        private void RunJobs(CogJobManager manager, CogJob[] targets)
        {
            if (targets.Length == 0) throw new InvalidOperationException("No jobs to run.");
            // Never report a prior iteration's RunStatus as a fresh result.
            var stopped = new TaskCompletionSource<bool>();
            var ran = new HashSet<CogJob>();
            CogJob.CogJobRanEventHandler onRan = (sender, e) => { lock (ran) ran.Add((CogJob)sender); };
            CogJob.CogJobStoppedEventHandler onStop = (sender, e) => stopped.TrySetResult(true);
            CogJobManager.CogJobManagerStoppedEventHandler onAllStopped = (sender, e) => stopped.TrySetResult(true);
            try
            {
                foreach (var job in targets) job.Ran += onRan;
                if (manager != null)
                {
                    manager.Stopped += onAllStopped;
                    manager.Run();
                }
                else
                {
                    targets[0].Stopped += onStop;
                    targets[0].Run();
                }
                if (!stopped.Task.Wait(TimeSpan.FromSeconds(45)))
                    throw new TimeoutException("No completion event. The job may still be active; do not retry automatically.");
                result = "Accept";
                foreach (var job in targets)
                {
                    bool observed;
                    lock (ran) observed = ran.Contains(job);
                    var status = observed ? job.RunStatus : null;
                    string outcome = status?.Result.ToString() ?? "Error";
                    string detail = status == null ? "No result for this iteration." : status.Message;
                    jobs.Add(new { name = job.Name, completed = observed, result = outcome, message = detail, exception = status?.Exception?.Message });
                    if (status == null || status.Exception != null || status.Result == CogToolResultConstants.Error)
                    {
                        result = "Error";
                        message = detail;
                        exception = status?.Exception?.Message;
                    }
                    else if (result != "Error" && (outcome == "Reject" || result == "Accept")) result = outcome;
                }
                lock (ran) completed = targets.All(ran.Contains);
            }
            finally
            {
                foreach (var job in targets) job.Ran -= onRan;
                if (manager != null) manager.Stopped -= onAllStopped;
                else targets[0].Stopped -= onStop;
            }
        }
    }
}
