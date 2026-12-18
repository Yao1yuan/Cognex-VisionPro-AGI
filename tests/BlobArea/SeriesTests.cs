using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using Cognex.VisionPro;
using Cognex.VisionPro.Blob;
using Cognex.VisionPro.ImageFile;
using Cognex.VisionPro.ToolBlock;
using Newtonsoft.Json.Linq;
using VppDriver;

internal static partial class Program
{
    // A grey image with `count` separate bright squares on black. New images are not zeroed.
    private static CogImage8Grey Spots(int count)
    {
        var image = new CogImage8Grey(80, 20);
        for (int y = 0; y < 20; y++)
            for (int x = 0; x < 80; x++)
                image.SetPixel(x, y, (byte)(y >= 5 && y < 15 && x % 20 >= 5 && x % 20 < 15 && x / 20 < count ? 255 : 0));
        return image;
    }

    private static void CheckSeries()
    {
        string dir = Path.Combine(Path.GetTempPath(), "series-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var block = new CogToolBlock { Name = "Task" };
        try
        {
            string idb = Path.Combine(dir, "spots.idb");
            var file = new CogImageFile();
            file.Open(idb, CogImageFileModeConstants.Write);
            foreach (int n in new[] { 1, 2, 3 }) file.Append(Spots(n));
            file.Close();
            // A 24-bit colour export of the 2-spot image, as PNG viewers or exports produce.
            string bmp = Path.Combine(dir, "colour.bmp");
            using (var grey = Spots(2).ToBitmap())
            using (var colour = new Bitmap(grey.Width, grey.Height, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(colour)) g.DrawImage(grey, 0, 0, grey.Width, grey.Height);
                colour.Save(bmp, ImageFormat.Bmp);
            }

            block.Inputs.Add(new CogToolBlockTerminal("InputImage", typeof(ICogImage)));
            block.Outputs.Add(new CogToolBlockTerminal("Count", typeof(int)));
            var stored = Spots(1);
            block.Inputs["InputImage"].Value = stored;
            var blob = new CogBlobTool { Name = "Spots" };
            blob.RunParams.SegmentationParams.Mode = CogBlobSegmentationModeConstants.HardFixedThreshold;
            blob.RunParams.SegmentationParams.Polarity = CogBlobSegmentationPolarityConstants.LightBlobs;
            blob.RunParams.SegmentationParams.HardFixedThreshold = 128;
            blob.RunParams.ConnectivityCleanup = CogBlobConnectivityCleanupConstants.None;
            block.Tools.Add(blob);
            string inId = block.Inputs["InputImage"].ID, outId = block.Outputs["Count"].ID;
            ((ICogTool)blob).DataBindings.Add("InputImage", block.Inputs, $"Item[\"{inId}\"].Value.(Cognex.VisionPro.ICogImage)");
            // The output binding reads a method result, the form vpp_add_binding documents.
            ((ICogTool)block.Outputs).DataBindings.Add($"Item[\"{outId}\"].Value.(System.Int32)", blob, "Results.GetBlobs().Count");

            var report = SeriesRunner.Run(block, idb + ";" + bmp, null, true);
            var counts = report["runs"].Select(r => (int)r["outputs"]["Count"]).ToArray();
            Check(counts.SequenceEqual(new[] { 1, 2, 3, 2 }) && (int)report["images"] == 4,
                "run_series reports every image of a database and a file: " + string.Join(",", counts));
            Check((string)report["runs"][0]["source"] == "spots.idb[0]" && (string)report["runs"][3]["converted_from"] != null
                && (string)report["runs"][3]["source"] == "colour.bmp", "a colour file is converted to grey and named");
            Check((double)report["summary"]["Count"]["min"] == 1 && (double)report["summary"]["Count"]["max"] == 3
                && (int)report["summary"]["result"]["Accept"] == 4, "summary gives the value range and result counts");
            Check(ReferenceEquals(block.Inputs["InputImage"].Value, stored), "the original input image is restored");
            var directory = SeriesRunner.Run(blob, dir, null, true);
            Check((int)directory["images"] == 4 && directory["runs"][0]["outputs"] == null, "a single tool runs on a folder through its InputImage");
            bool rejected = false;
            try { SeriesRunner.Run(block, Path.Combine(dir, "missing.idb"), null, true); } catch (FileNotFoundException) { rejected = true; }
            Check(rejected, "a missing image source is reported");
            rejected = false;
            try { SeriesRunner.Run(block, idb, "Nope", true); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "an unknown input terminal is reported");

            // Get*() segments read results; anything else must never run or change a tool.
            block.Inputs["InputImage"].Value = Spots(3);
            block.Run();
            Check(PropertyPath.TryCallGetter(blob.Results, "GetBlobs()", out object blobs) && ((CogBlobResultCollection)blobs).Count == 3,
                "a parameterless Get*() segment reads a result collection");
            Check(!PropertyPath.TryCallGetter(blob, "Run()", out _) && !PropertyPath.TryCallGetter(blob.Results, "GetBlobs(true)", out _)
                && !PropertyPath.TryCallGetter(blob.Results, "Get()", out _), "Run(), arguments and a bare Get() are not callable from a path");
        }
        finally
        {
            ProjectGraph.Release(block);
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
