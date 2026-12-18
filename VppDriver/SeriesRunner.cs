using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Cognex.VisionPro;
using Cognex.VisionPro.ImageFile;
using Cognex.VisionPro.ToolBlock;
using Newtonsoft.Json.Linq;

namespace VppDriver
{
    /// <summary>
    /// vpp_run_series: runs one ToolBlock (or a single vision tool) on every image of an image
    /// database or image files and returns the outputs per image, so a built application is
    /// verified on the whole series instead of the one stored image. The project is not saved and
    /// the original input is restored afterwards. Direct-edit mode only: ToolBlock scripts run.
    /// </summary>
    internal static class SeriesRunner
    {
        internal const int MaxImages = 100;
        private static readonly string[] ImageExtensions = { ".idb", ".cdb", ".bmp", ".png", ".tif", ".tiff", ".jpg", ".jpeg" };

        internal static JObject Run(object target, string images, string input, bool grey)
        {
            if (target == null) throw new ArgumentException("Tool not found. Use vpp_snapshot.");
            if (!(target is ICogTool tool)) throw new ArgumentException("vpp_run_series runs a ToolBlock or a single vision tool, not a job.");
            var files = Sources(images);
            var block = tool as CogToolBlock;
            CogToolBlockTerminal terminal = null;
            System.Reflection.PropertyInfo property = null;
            if (block != null)
            {
                var candidates = block.Inputs.Cast<CogToolBlockTerminal>().Where(t => typeof(ICogImage).IsAssignableFrom(t.ValueType)).ToList();
                terminal = string.IsNullOrEmpty(input)
                    ? (candidates.Count == 1 ? candidates[0] : null)
                    : block.Inputs.Cast<CogToolBlockTerminal>().FirstOrDefault(t => t.Name == input);
                if (terminal == null)
                    throw new ArgumentException("Name the image input terminal with input. Image inputs: " + string.Join(", ", candidates.Select(t => t.Name)) + ".");
            }
            else
            {
                property = tool.GetType().GetProperty("InputImage");
                if (property == null || !property.CanWrite) throw new ArgumentException($"{tool.GetType().Name} has no settable InputImage.");
            }
            Type expected = terminal?.ValueType ?? property.PropertyType;
            object original = terminal != null ? terminal.Value : property.GetValue(tool);

            var rows = new JArray();
            int index = 0;
            try
            {
                foreach (var (source, image) in Images(files))
                {
                    if (index >= MaxImages) break;
                    var row = new JObject { ["index"] = index++, ["source"] = source };
                    var used = image;
                    // Colour files (for example PNG exports of grey images) would fail grey-only tools.
                    if (grey && !(image is CogImage8Grey))
                    {
                        used = CogImageConvert.GetIntensityImage(image, 0, 0, image.Width, image.Height);
                        row["converted_from"] = image.GetType().Name;
                    }
                    if (!expected.IsInstanceOfType(used))
                    {
                        row["error"] = $"{used.GetType().Name} does not fit {expected.Name}.";
                        rows.Add(row);
                        continue;
                    }
                    if (terminal != null) terminal.Value = used; else property.SetValue(tool, used);
                    var watch = Stopwatch.StartNew();
                    try { tool.Run(); }
                    catch (Exception ex) { row["exception"] = ex.GetBaseException().Message; }
                    row["ms"] = Math.Round(watch.Elapsed.TotalMilliseconds, 1);
                    var status = tool.RunStatus;
                    row["result"] = status?.Result.ToString();
                    if (!string.IsNullOrEmpty(status?.Message)) row["message"] = status.Message;
                    if (status?.Exception != null) row["exception"] = status.Exception.Message;
                    if (block != null)
                    {
                        var outputs = new JObject();
                        foreach (CogToolBlockTerminal output in block.Outputs)
                            outputs[output.Name] = ToolInspector.Format(output.Value);
                        row["outputs"] = outputs;
                    }
                    rows.Add(row);
                }
            }
            finally
            {
                if (terminal != null) terminal.Value = original; else property.SetValue(tool, original);
            }
            if (rows.Count == 0) throw new InvalidOperationException("No images found in " + images);
            return new JObject
            {
                ["tool"] = tool.Name,
                ["images"] = rows.Count,
                ["summary"] = Summary(rows),
                ["runs"] = rows,
                ["note"] = "The project was not saved; the original input was restored. Outputs of complex types are shown by type only."
            };
        }

        // Value distribution per output, e.g. {"PadCount": {"12": 2, "20": 2, "8": 1}}, plus results.
        private static JObject Summary(JArray rows)
        {
            var summary = new JObject();
            var results = rows.GroupBy(r => (string)r["result"] ?? (string)r["error"] ?? "none").ToDictionary(g => g.Key, g => g.Count());
            summary["result"] = JObject.FromObject(results);
            var names = rows.SelectMany(r => (r["outputs"] as JObject)?.Properties().Select(p => p.Name) ?? Enumerable.Empty<string>()).Distinct();
            foreach (var name in names)
            {
                var values = rows.Select(r => r["outputs"]?[name]).Where(v => v != null && v.Type != JTokenType.Object).ToList();
                if (values.All(v => v.Type == JTokenType.Integer || v.Type == JTokenType.Float))
                {
                    var numbers = values.Select(v => (double)v).ToList();
                    if (numbers.Count > 0)
                        summary[name] = new JObject { ["min"] = numbers.Min(), ["max"] = numbers.Max(), ["values"] = new JArray(values) };
                }
                else summary[name] = new JArray(values);
            }
            return summary;
        }

        private static List<string> Sources(string images)
        {
            if (string.IsNullOrWhiteSpace(images)) throw new ArgumentException("images must be an image database (.idb/.cdb), an image file, a folder or a list separated by ';'.");
            var files = new List<string>();
            foreach (var part in images.Split(';').Select(p => Environment.ExpandEnvironmentVariables(p.Trim())).Where(p => p.Length > 0))
            {
                if (Directory.Exists(part))
                    files.AddRange(Directory.GetFiles(part).Where(f => ImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                else if (File.Exists(part)) files.Add(Path.GetFullPath(part));
                else throw new FileNotFoundException("Image source not found: " + part);
            }
            return files;
        }

        private static IEnumerable<(string, ICogImage)> Images(List<string> files)
        {
            foreach (var path in files)
            {
                var file = new CogImageFile();
                try
                {
                    file.Open(path, CogImageFileModeConstants.Read);
                    for (int i = 0; i < file.Count; i++)
                        yield return (file.Count > 1 ? $"{Path.GetFileName(path)}[{i}]" : Path.GetFileName(path), file[i]);
                }
                finally { file.Close(); }
            }
        }
    }
}
