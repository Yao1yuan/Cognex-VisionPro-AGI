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
    public class JsonRpcRequest
    {
        public string jsonrpc { get; set; }
        public object id { get; set; }
        public string method { get; set; }
        public JToken @params { get; set; }
    }

    partial class Program
    {
        private static ProjectSession session;
        private static string documentationVersion;
        private static TextWriter _claudeChannel;

        [STAThread]
        static void Main(string[] args)
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            _claudeChannel = Console.Out;
            Console.SetOut(Console.Error);

            try
            {
                if (args.Length == 1 && args[0] == "--stage")
                {
                    var request = JObject.Parse(ReadRequestLine() ?? throw new EndOfStreamException());
                    var report = ReviewedChange.Stage(request);
                    _claudeChannel.WriteLine(report.ToString(Formatting.None));
                    return;
                }
                if (args.Length == 3 && args[0] == "--review")
                    session = new ProjectSession(new ReviewedChange(args[1], args[2]));
                else
                {
                    session = new ProjectSession();
                    if (args.Length == 1 && File.Exists(args[0])) session.Load(args[0]);
                    else if (args.Length != 0)
                        throw new ArgumentException("Expected a project path, or --review <project> <proposal.json>.");
                }

                SQLitePCL.Batteries.Init();
                try { documentationVersion = KnowledgeBase.Version(); }
                catch (Microsoft.Data.Sqlite.SqliteException ex) { Log($"[KB] Cannot read documentation version: {ex.Message}"); }
                Log("MCP server starting (stdio)...");
                Log($"DB Path: {KnowledgeBase.DbPath}");
                Log($"[VisionPro] Documentation: {documentationVersion ?? "unknown"}; runtime assembly: {typeof(ICogTool).Assembly.GetName().Version}");
                RunMcpLoop();
            }
            catch (Exception ex) { Log($"[Driver error] {ex.Message}"); Environment.ExitCode = 1; }
            finally { session?.Dispose(); }
        }

        // Clients on a UTF-8 console may prefix their first line with a BOM (U+FEFF).
        private static bool firstLine = true;
        private static string ReadRequestLine()
        {
            string line = Console.ReadLine();
            if (firstLine && line != null)
            {
                firstLine = false;
                line = line.TrimStart('\uFEFF');
            }
            return line;
        }

        static void RunMcpLoop()
        {
            while (true)
            {
                string line = ReadRequestLine();
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    var request = JsonConvert.DeserializeObject<JsonRpcRequest>(line);
                    if (request == null) continue;

                    object result = null;
                    bool isError = false;
                    string errorMsg = "";

                    try
                    {
                        if (request.method == "initialize")
                        {
                            result = new
                            {
                                protocolVersion = "2024-11-05",
                                capabilities = new { tools = new { listChanged = true } },
                                serverInfo = new { name = "visionpro-vpp-driver-with-kb", version = "2.0.0" }
                            };
                        }
                        else if (request.method == "tools/list") result = new { tools = GetMcpTools() };
                        else if (request.method == "tools/call") result = HandleToolCall(request.@params);
                        else if (request.method == "ping") result = new { };
                        else if (request.id != null)
                        {
                            _claudeChannel.WriteLine(JsonConvert.SerializeObject(new { jsonrpc = "2.0", id = request.id, error = new { code = -32601, message = "Method not found" } }));
                            _claudeChannel.Flush();
                            continue;
                        }
                    }
                    catch (Exception ex) { isError = true; errorMsg = ex.Message; }

                    if (request.id != null)
                    {
                        string jsonRes = isError
                            ? JsonConvert.SerializeObject(new { jsonrpc = "2.0", id = request.id, error = new { code = -32603, message = errorMsg } }, Newtonsoft.Json.Formatting.None)
                            : JsonConvert.SerializeObject(new { jsonrpc = "2.0", id = request.id, result = result }, Newtonsoft.Json.Formatting.None);
                        _claudeChannel.WriteLine(jsonRes);
                        _claudeChannel.Flush();
                    }
                }
                catch (Exception ex) { Log($"[Loop Error] {ex.Message}"); }
            }
        }

        static object HandleToolCall(JToken paramsToken)
        {

            string name = paramsToken["name"]?.ToString();
            JObject args = paramsToken["arguments"] as JObject;
            string output = "";
            bool isErr = false;
            try
            {
                if (session.Review != null && !session.Review.Allows(name))
                    throw new InvalidOperationException("Review mode does not permit direct writes, method invocation or execution.");
                session.EnsureReviewProject(name);
                switch (name)
                {
                    // --- VisionPro 工具路由 ---
                    case "vpp_load_file": output = session.Load(args?["file_path"]?.ToString()); break;
                    case "vpp_list_tools": output = JsonConvert.SerializeObject(session.Graph.Listing); break;
                    case "vpp_snapshot": output = JsonConvert.SerializeObject(session.Snapshot(documentationVersion)); break;
                    case "vpp_inspect": output = ToolInspector.Inspect(session.Graph, (string)args?["tool_id"]).ToString(Formatting.None); break;
                    case "vpp_plan_change": output = session.Propose(args).ToString(Formatting.None); break;
                    case "vpp_get_property": output = HandleGetSetRequest("get", args?["tool_name"]?.ToString(), args?["path"]?.ToString(), null); break;
                    case "vpp_set_property": output = HandleGetSetRequest("set", args?["tool_name"]?.ToString(), args?["path"]?.ToString(), args?["value"]?.ToString()); break;
                    case "vpp_extract_script":
                        var scriptHost = FindToolByName((string)args?["tool_name"]) ?? throw new ArgumentException("Unknown script host." + ToolListHint());
                        output = (session.Review == null ? TryGetScriptCode(scriptHost) : ProjectGraph.ScriptSource(scriptHost)) ?? "No script.";
                        break;
                    case "vpp_inject_script":
                        {
                            var host = FindToolByName(args?["tool_name"]?.ToString());
                            if (host == null) { output = $"Error: Tool '{args?["tool_name"]}' not found.{ToolListHint()}"; isErr = true; break; }
                            bool ok = TrySetScriptCode(host, args?["code"]?.ToString() ?? "", out string msg);
                            if (ok) { session.Save(); output = "Success & Saved. " + msg; }
                            else { output = "Failed. " + msg + " " + session.Reload(); isErr = true; }
                            break;
                        }
                    case "vpp_create_script":
                        {
                            var host = FindToolByName(args?["tool_name"]?.ToString());
                            if (host == null) { output = $"Error: Tool '{args?["tool_name"]}' not found.{ToolListHint()}"; isErr = true; break; }
                            output = CreateScriptTemplate(host, out bool cErr);
                            isErr = cErr;
                            break;
                        }

                    case "vpp_add_tool": output = CreateStandardTool(args?["parent_name"]?.ToString(), args?["tool_type"]?.ToString(), args?["new_tool_name"]?.ToString()); break;
                    case "vpp_add_terminal": output = CreateTerminal(args?["parent_name"]?.ToString(), args?["tool_type"]?.ToString(), args?["new_tool_name"]?.ToString(), args?["args"] as JArray); break;
                    case "vpp_add_binding": output = CreateDataBinding(args?["target_name"]?.ToString(), args?["args"] as JArray); break;
                    case "vpp_add_item": output = AddGenericItem(args?["parent_name"]?.ToString(), args?["tool_type"]?.ToString(), args?["args"] as JArray); break;
                    case "vpp_run_tool":
                        var run = RunReport.Execute(FindToolByName((string)args?["tool_name"]), args?["confirm_external"]?.Type == JTokenType.Boolean && (bool)args["confirm_external"]);
                        isErr = run.Failed;
                        output = JsonConvert.SerializeObject(run);
                        break;
                    case "vpp_run_series":
                        if (!(args?["confirm_external"]?.Type == JTokenType.Boolean && (bool)args["confirm_external"]))
                            throw new InvalidOperationException("Confirm external effects, including scripts, with confirm_external before running a series.");
                        output = SeriesRunner.Run(FindToolByName((string)args?["tool_name"]), (string)args?["images"], (string)args?["input"],
                            args?["grey"]?.Type != JTokenType.Boolean || (bool)args["grey"]).ToString(Formatting.None);
                        break;
                    case "vpp_remove_tool": output = RemoveTool(args?["parent_name"]?.ToString(), args?["tool_name"]?.ToString()); break;
                    case "vpp_remove_binding": output = RemoveDataBinding(args?["parent_name"]?.ToString(), args?["args"] as JArray); break;
                    case "vpp_invoke_method": output = InvokeMethod(args?["tool_name"]?.ToString(), args?["path"]?.ToString(), args?["method_name"]?.ToString(), args?["args"] as JArray); break;

                    // --- 新增：知识库工具路由 ---
                    case "kb_search":
                        {
                            string query = args?["query"]?.ToString();
                            int limit = args?["limit"]?.ToObject<int>() ?? 8;
                            string docType = args?["doc_type"]?.ToString();
                            var searchResults = KnowledgeBase.Search(query, limit, docType, args?["namespace"]?.ToString());
                            output = JsonConvert.SerializeObject(searchResults, Newtonsoft.Json.Formatting.Indented);
                            break;
                        }
                    case "kb_members":
                        output = JsonConvert.SerializeObject(KnowledgeBase.Members((string)args?["type"], (string)args?["kind"]));
                        break;
                    case "kb_resolve":
                        output = JsonConvert.SerializeObject(KnowledgeBase.Resolve((string)args?["symbol"]));
                        break;
                    case "kb_open":
                        {
                            int id = args?["id"]?.ToObject<int>() ?? 0;
                            var openResult = KnowledgeBase.Open(id);
                            output = JsonConvert.SerializeObject(openResult, Newtonsoft.Json.Formatting.Indented);
                            break;
                        }

                    default: output = "Unknown tool."; isErr = true; break;
                }

                // A successful property read may itself return "Error" (RunStatus.Result).
                if (name != "vpp_get_property" && name != "vpp_extract_script" &&
                    output.StartsWith("Error", StringComparison.Ordinal)) isErr = true;
            }
            catch (Exception ex)
            {
                output = ex.Message;
                // Discard a half-applied script, keep the last saved project loaded.
                if (session.Review == null && (name == "vpp_inject_script" || name == "vpp_create_script")) output += " " + session.Reload();
                isErr = true;
            }
            return new { content = new[] { new { type = "text", text = output } }, isError = isErr };
        }

        static object FindToolByName(string name) => session.Graph.Resolve(name)?.Tool;
        static void Log(string m) => Console.Error.WriteLine(m);
    }
}
