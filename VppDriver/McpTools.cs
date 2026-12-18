using Cognex.VisionPro;
using Cognex.VisionPro.Implementation.Internal;
using Cognex.VisionPro.QuickBuild;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
namespace VppDriver
{
    // MCP tool schemas returned by tools/list.
    partial class Program
    {
        static List<object> GetMcpTools()
        {
            var tools = new List<object>
            {
                new { name = "vpp_load_file", description = "Load VPP file.", inputSchema = new { type = "object", properties = new { file_path = new { type = "string" } }, required = new[] { "file_path" } } },
                new { name = "vpp_list_tools", description = "List all tools.", inputSchema = new { type = "object", properties = new { } } },
                new { name = "vpp_snapshot", description = "Read the project graph, scoped tool IDs, connections, scripts and Blob settings without running. IDs are scoped to the returned revision.", inputSchema = new { type = "object", properties = new { } } },
                new { name = "vpp_inspect", description = "One read-only summary of a tool's key settings without running: Blob segmentation/measures/connectivity, PMAlign thresholds/zones/training, Caliper edges/region, Fixture transform, ToolBlock terminals and children. Each entry has a vpp_get_property path, value, help_id and, where the Help documents it, depends_on/active for the current mode. Use before vpp_get_property.", inputSchema = new { type = "object", properties = new { tool_id = new { type = "string", description = "Scoped id or unique key from vpp_snapshot" } }, required = new[] { "tool_id" } } },
                new { name = "vpp_plan_change", description = "Propose one reviewed change. Does not modify or run the project; the engineer runs an offline trial and saves. kind=blob_area (default): Blob area minimum in the selected coordinate space; gte = at least / mindestens, gt = greater than / größer als; needs selected_space, comparison, minimum_area. kind=blob_threshold: Blob HardFixedThreshold (integer grey value; only in HardFixedThreshold mode). kind=pmalign_accept: PMAlign AcceptThreshold (0-1). kind=caliper_contrast: Caliper ContrastThreshold (0-255). The other kinds need value. Rejected if the setting is inactive in the current mode or set by a binding. Use a decimal point in JSON, no unit conversion.", inputSchema = new { type = "object", additionalProperties = false, properties = new {
                    revision = new { type = "string" }, tool_id = new { type = "string" },
                    kind = new { type = "string", @enum = ReviewedSetting.Kinds },
                    selected_space = new { type = "string" },
                    comparison = new { type = "string", @enum = new[] { "gte", "gt" } },
                    minimum_area = new { type = "number", minimum = 0 },
                    value = new { type = "number" }
                }, required = new[] { "revision", "tool_id" } } },
                new { name = "vpp_get_property", description = "Get value or inspect structure (path='.' for root).", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string" } }, required = new[] { "tool_name", "path" } } },
                new { name = "vpp_set_property", description = "Set property value.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string" }, value = new { type = "string" } }, required = new[] { "tool_name", "path", "value" } } },
                new { name = "vpp_extract_script", description = "Read the host's C# source. Review mode does not compile or refresh it.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" } }, required = new[] { "tool_name" } } },
                new { name = "vpp_inject_script", description = "Inject C# code.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, code = new { type = "string" } }, required = new[] { "tool_name", "code" } } },
                new { name = "vpp_create_script", description = "Create the canonical VisionPro Advanced script template on a ToolBlock/ToolGroup/Job host (4 entry points + mToolBlock scaffold) with all Cognex references pre-added, then return the template source. Edit only the body (keep Initialize + mToolBlock), then call vpp_inject_script. Use this BEFORE writing a script instead of authoring the class from scratch.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" } }, required = new[] { "tool_name" } } },

                new { name = "vpp_add_tool", description = "Create standard tool.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_type = new { type = "string" }, new_tool_name = new { type = "string" } }, required = new[] { "parent_name", "tool_type" } } },
                new { name = "vpp_add_terminal", description = "Add an input or output terminal to a ToolBlock, e.g. parent_name=\"Task\", tool_type=\"Output\", new_tool_name=\"Count\", args=[\"System.Int32\"]. Images: args=[\"Cognex.VisionPro.ICogImage\"].", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string", description = "ToolBlock name or id (or Block.Inputs / Block.Outputs)" }, tool_type = new { type = "string", @enum = new[] { "Input", "Output" } }, new_tool_name = new { type = "string", description = "Terminal name" }, args = new { type = "array", items = new { type = "string" }, description = "[data type], e.g. System.Int32, System.Double, Cognex.VisionPro.ICogImage" } }, required = new[] { "parent_name", "tool_type", "new_tool_name", "args" } } },
                new { name = "vpp_add_binding", description = "Connect a source value to a destination property. The binding is stored on the destination. ToolBlock terminals: Inputs.Name / Outputs.Name. Examples: [\"Task\", \"Inputs.InputImage\", \"Locator\", \"InputImage\"]; [\"Locator\", \"Results.Item[0].GetPose()\", \"Fixture\", \"RunParams.UnfixturedFromFixturedTransform\"]; [\"Fixture\", \"OutputImage\", \"Blobs\", \"InputImage\"]; [\"Blobs\", \"Results.GetBlobs().Count\", \"Task\", \"Outputs.Count\"]. A failed binding reloads the last saved project.", inputSchema = new { type = "object", properties = new { target_name = new { type = "string", description = "Optional; ignored" }, args = new { type = "array", items = new { type = "string" }, description = "[source tool, source path, destination tool, destination path]" } }, required = new[] { "args" } } },
                new { name = "vpp_add_item", description = "Add generic item.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_type = new { type = "string" }, args = new { type = "array", items = new { type = "string" } } }, required = new[] { "parent_name", "tool_type" } } },

                new { name = "vpp_run_series", description = "Run a ToolBlock (or one vision tool) on every image of an image database (.idb/.cdb), an image file, a folder or a ';'-separated list, and return run result, message and all output terminals per image plus a summary. Use it to verify an application on the whole series before finishing. Not saved; the original input is restored. Colour images are converted to grey unless grey=false.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, images = new { type = "string", description = "Path(s); %VPRO_ROOT% is expanded" }, input = new { type = "string", description = "Image input terminal; optional when the ToolBlock has exactly one" }, grey = new { type = "boolean" }, confirm_external = new { type = "boolean", description = "Required: ToolBlock scripts run" } }, required = new[] { "tool_name", "images", "confirm_external" } } },
                new { name = "vpp_run_tool", description = "Run with explicit authorization. Returns completion, inspection result, diagnostics and record keys for this run. Jobs and non-Blob tools may operate hardware or execute scripts.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, confirm_external = new { type = "boolean" } }, required = new[] { "tool_name" } } },
                new { name = "vpp_remove_tool", description = "Remove a tool by name.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_name = new { type = "string" } }, required = new[] { "parent_name", "tool_name" } } },
                new { name = "vpp_remove_binding", description = "Remove DataBinding.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" }, description = "Requires 2 args: [DestObjName, DestPath]" } }, required = new[] { "parent_name", "args" } } },
                new { name = "vpp_invoke_method", description = "Invoke a method on a tool or property.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string", description = "Path to the object (e.g. '.', 'RunParams', 'Results')" }, method_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" }, description = "Method arguments" } }, required = new[] { "tool_name", "path", "method_name" } } },

                // --- 新增：知识库检索工具 ---
                new { name = "kb_search", description = "Search the offline manual with English VisionPro keywords. doc_type is a strict filter. namespace (e.g. Cognex.VisionPro.Blob, from the selected tool's type) limits API results to that namespace.", inputSchema = new { type = "object", properties = new { query = new { type = "string" }, limit = new { type = "integer" }, doc_type = new { type = "string", @enum = new[] { "walkthrough", "api" } }, @namespace = new { type = "string", description = "Optional .NET namespace for API results" } }, required = new[] { "query" } } },
                new { name = "kb_members", description = "List the members a VisionPro type declares, with C# signatures and summaries. Walk from a tool type to its parameters, e.g. CogBlobTool -> CogBlob -> CogBlobMeasure. Accepts a short or full type name.", inputSchema = new { type = "object", properties = new { type = new { type = "string" }, kind = new { type = "string", @enum = new[] { "property", "method", "field", "event", "type" } } }, required = new[] { "type" } } },
                new { name = "kb_resolve", description = "Resolve an exact API Help ID, qualified symbol or Type.Member. Never substitutes tutorials. Open matches with kb_open.", inputSchema = new { type = "object", properties = new { symbol = new { type = "string" } }, required = new[] { "symbol" } } },
                new { name = "kb_open", description = "Open a chunk by id.", inputSchema = new { type = "object", properties = new { id = new { type = "integer" } }, required = new[] { "id" } } }
            };

            if (session.Review != null) tools.RemoveAll(t => !session.Review.Allows((string)JObject.FromObject(t)["name"]));
            return tools;
        }
    }
}
