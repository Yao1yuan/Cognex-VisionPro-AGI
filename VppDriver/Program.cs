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
using System.Security.Cryptography;
using System.Text;
using System.Management; // 读取硬件信息
namespace VppDriver
{
    public class JsonRpcRequest
    {
        public string jsonrpc { get; set; }
        public object id { get; set; }
        public string method { get; set; }
        public JToken @params { get; set; }
    }

    class Program
    {
        private const string SECRET_SALT = "VPro_Expert_Secret_2026_TopLevel!";
        private static string _machineCode = "";
        private static bool _isLicensed = false;

        private static ProjectSession session;
        private static string documentationVersion;
        private static readonly Dictionary<Type, PropertyInfo[]> typePropertiesCache = new Dictionary<Type, PropertyInfo[]>();

        // KB-verified ShortName -> FullName table (拒绝拼名失败)
        private static readonly Dictionary<string, string> KnownTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Container tools (no "Tool" suffix - 启发式必然拼错)
            { "CogToolBlock",            "Cognex.VisionPro.ToolBlock.CogToolBlock" },
            { "CogToolGroup",            "Cognex.VisionPro.ToolGroup.CogToolGroup" },
            { "CogJob",                  "Cognex.VisionPro.QuickBuild.CogJob" },
            { "CogJobManager",           "Cognex.VisionPro.QuickBuild.CogJobManager" },

            // Standard processing tools (启发式可能拼对)
            { "CogBlobTool",             "Cognex.VisionPro.Blob.CogBlobTool" },
            { "CogPMAlignTool",          "Cognex.VisionPro.PMAlign.CogPMAlignTool" },
            { "CogCaliperTool",          "Cognex.VisionPro.Caliper.CogCaliperTool" },
            { "CogImageFileTool",        "Cognex.VisionPro.ImageFile.CogImageFileTool" },
            { "CogResultsAnalysisTool",  "Cognex.VisionPro.ResultsAnalysis.CogResultsAnalysisTool" },

            // 启发式会拼错的（namespace ≠ short name 推断）
            { "CogIPOneImageTool",       "Cognex.VisionPro.ImageProcessing.CogIPOneImageTool" },
            { "CogHistogramTool",        "Cognex.VisionPro.ImageProcessing.CogHistogramTool" },
            { "CogPolarUnwrapTool",      "Cognex.VisionPro.ImageProcessing.CogPolarUnwrapTool" },
            { "CogFixtureTool",          "Cognex.VisionPro.CalibFix.CogFixtureTool" },
            { "CogCalibCheckerboardTool","Cognex.VisionPro.CalibFix.CogCalibCheckerboardTool" },
            { "CogDataAnalysisTool",     "Cognex.VisionPro.CogDataAnalysisTool" },
            { "CogInputImageTool",       "Cognex.VisionPro.QuickBuild.Implementation.Internal.CogInputImageTool" },
        };

        // 模糊匹配候选（fallback 提示，让 AI 不用 kb_search）
        private static string TypeCandidatesHint(string shortName)
        {
            if (string.IsNullOrWhiteSpace(shortName)) return "";
            try
            {
                var matches = new List<string>();
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.IsDynamic) continue;
                    if (!asm.FullName.StartsWith("Cognex", StringComparison.OrdinalIgnoreCase)) continue;
                    Type[] types;
                    try { types = asm.GetTypes(); } catch { continue; }
                    foreach (var t in types)
                    {
                        if (!t.IsClass || t.IsAbstract) continue;
                        if (t.Name.Equals(shortName, StringComparison.OrdinalIgnoreCase) ||
                            t.Name.IndexOf(shortName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            shortName.IndexOf(t.Name, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            matches.Add(t.FullName);
                        }
                    }
                }
                if (matches.Count == 0) return "";
                var top = matches.Distinct().Take(5);
                return $" Candidates: [{string.Join(", ", top)}]";
            }
            catch { return ""; }
        }
        private static TextWriter _claudeChannel;

        // ================= 授权验证逻辑 =================
        private static string GetMachineCode()
        {
            try
            {
                string cpuInfo = "", boardInfo = "";
                using (ManagementClass mc = new ManagementClass("win32_processor"))
                {
                    foreach (ManagementObject mo in mc.GetInstances()) { cpuInfo = mo.Properties["ProcessorId"]?.Value?.ToString(); break; }
                }
                using (ManagementClass mc = new ManagementClass("win32_baseboard"))
                {
                    foreach (ManagementObject mo in mc.GetInstances()) { boardInfo = mo.Properties["SerialNumber"]?.Value?.ToString(); break; }
                }

                // 如果抓不到硬件信息，用电脑名兜底
                if (string.IsNullOrEmpty(cpuInfo) && string.IsNullOrEmpty(boardInfo))
                    cpuInfo = Environment.MachineName;

                using (MD5 md5 = MD5.Create())
                {
                    byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(cpuInfo + boardInfo));
                    return BitConverter.ToString(hash).Replace("-", "").Substring(0, 16);
                }
            }
            catch { return "ERR-" + Environment.MachineName; }
        }

        private static bool CheckLicense()
        {
            string licPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "license.key");
            if (!File.Exists(licPath)) return false;

            try
            {
                string userKey = File.ReadAllText(licPath).Trim();
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(_machineCode + SECRET_SALT));
                    string expectedKey = BitConverter.ToString(hash).Replace("-", "");
                    return userKey.Equals(expectedKey, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        [STAThread]
        static void Main(string[] args)
        {
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            _claudeChannel = Console.Out;
            Console.SetOut(Console.Error);

            try
            {
                // 初始化机器码与授权状态
                _machineCode = GetMachineCode();
                _isLicensed = CheckLicense();

                if (args.Length == 1 && args[0] == "--stage")
                {
                    if (!_isLicensed) throw new InvalidOperationException("Driver not licensed.");
                    var request = JObject.Parse(Console.ReadLine() ?? throw new EndOfStreamException());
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
                if (_isLicensed) Log("[License] Activated.");
                else Log($"[License] Unlicensed! MachineCode: {_machineCode}");

                RunMcpLoop();
            }
            catch (Exception ex) { Log($"[Driver error] {ex.Message}"); Environment.ExitCode = 1; }
            finally { session?.Dispose(); }
        }

        static void RunMcpLoop()
        {
            while (true)
            {
                string line = Console.ReadLine();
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

        static List<object> GetMcpTools()
        {
            var tools = new List<object>
            {
                new { name = "vpp_load_file", description = "Load VPP file.", inputSchema = new { type = "object", properties = new { file_path = new { type = "string" } }, required = new[] { "file_path" } } },
                new { name = "vpp_list_tools", description = "List all tools.", inputSchema = new { type = "object", properties = new { } } },
                new { name = "vpp_snapshot", description = "Read the project graph, scoped tool IDs, connections, scripts and Blob settings without running. IDs are scoped to the returned revision.", inputSchema = new { type = "object", properties = new { } } },
                new { name = "vpp_plan_change", description = "Propose a Blob area filter in the selected coordinate space. Does not modify or run the project. gte = at least / mindestens; gt = greater than / größer als. Use a decimal point in JSON, no unit conversion.", inputSchema = new { type = "object", additionalProperties = false, properties = new {
                    revision = new { type = "string" }, tool_id = new { type = "string" }, selected_space = new { type = "string" },
                    comparison = new { type = "string", @enum = new[] { "gte", "gt" } },
                    minimum_area = new { type = "number", minimum = 0 }
                }, required = new[] { "revision", "tool_id", "selected_space", "comparison", "minimum_area" } } },
                new { name = "vpp_get_property", description = "Get value or inspect structure (path='.' for root).", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string" } }, required = new[] { "tool_name", "path" } } },
                new { name = "vpp_set_property", description = "Set property value.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string" }, value = new { type = "string" } }, required = new[] { "tool_name", "path", "value" } } },
                new { name = "vpp_extract_script", description = "Read the host's C# source. Review mode does not compile or refresh it.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" } }, required = new[] { "tool_name" } } },
                new { name = "vpp_inject_script", description = "Inject C# code.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, code = new { type = "string" } }, required = new[] { "tool_name", "code" } } },
                new { name = "vpp_create_script", description = "Create the canonical VisionPro Advanced script template on a ToolBlock/ToolGroup/Job host (4 entry points + mToolBlock scaffold) with all Cognex references pre-added, then return the template source. Edit only the body (keep Initialize + mToolBlock), then call vpp_inject_script. Use this BEFORE writing a script instead of authoring the class from scratch.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" } }, required = new[] { "tool_name" } } },

                new { name = "vpp_add_tool", description = "Create standard tool.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_type = new { type = "string" }, new_tool_name = new { type = "string" } }, required = new[] { "parent_name", "tool_type" } } },
                new { name = "vpp_add_terminal", description = "Create Terminal.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_type = new { type = "string" }, new_tool_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" }, description = "Requires 1 arg: DataType string" } }, required = new[] { "parent_name", "tool_type", "args" } } },
                new { name = "vpp_add_binding", description = "Create DataBinding.", inputSchema = new { type = "object", properties = new { target_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" }, description = "Must be exactly 4 args: [SourceObj, SourcePath, DestObj, DestPath]" } }, required = new[] { "target_name", "args" } } },
                new { name = "vpp_add_item", description = "Add generic item.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_type = new { type = "string" }, args = new { type = "array", items = new { type = "string" } } }, required = new[] { "parent_name", "tool_type" } } },

                new { name = "vpp_run_tool", description = "Run with explicit authorization. Returns completion, inspection result, diagnostics and record keys for this run. Jobs and non-Blob tools may operate hardware or execute scripts.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, confirm_external = new { type = "boolean" } }, required = new[] { "tool_name" } } },
                new { name = "vpp_remove_tool", description = "Remove a tool by name.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_name = new { type = "string" } }, required = new[] { "parent_name", "tool_name" } } },
                new { name = "vpp_remove_binding", description = "Remove DataBinding.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" }, description = "Requires 2 args: [DestObjName, DestPath]" } }, required = new[] { "parent_name", "args" } } },
                new { name = "vpp_invoke_method", description = "Invoke a method on a tool or property.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string", description = "Path to the object (e.g. '.', 'RunParams', 'Results')" }, method_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" }, description = "Method arguments" } }, required = new[] { "tool_name", "path", "method_name" } } },

                // --- 新增：知识库检索工具 ---
                new { name = "kb_search", description = "Search the offline manual by German or English keywords. doc_type is a strict filter.", inputSchema = new { type = "object", properties = new { query = new { type = "string" }, limit = new { type = "integer" }, doc_type = new { type = "string", @enum = new[] { "walkthrough", "api" } } }, required = new[] { "query" } } },
                new { name = "kb_resolve", description = "Resolve an exact API Help ID, qualified symbol or Type.Member. Never substitutes tutorials. Open matches with kb_open.", inputSchema = new { type = "object", properties = new { symbol = new { type = "string" } }, required = new[] { "symbol" } } },
                new { name = "kb_open", description = "Open a chunk by id.", inputSchema = new { type = "object", properties = new { id = new { type = "integer" } }, required = new[] { "id" } } }
            };

            if (session.Review != null) tools.RemoveAll(t => !session.Review.Allows((string)JObject.FromObject(t)["name"]));
            return tools;
        }

        static object HandleToolCall(JToken paramsToken)
        {

            string name = paramsToken["name"]?.ToString();
            JObject args = paramsToken["arguments"] as JObject;
            // 每次调用工具时，实时检查是否放了激活文件（支持热激活）
            if (!_isLicensed) _isLicensed = CheckLicense();

            // 【核心拦截】未授权直接打回，让 Claude 输出激活提示
            if (!_isLicensed)
            {
                string msg = $"[Not licensed]\nMachine code: {_machineCode}\nPlease contact the author for an activation code.\nOnce you have it, create a file named license.key next to the executable, paste the code into it, and try again.";
                return new { content = new[] { new { type = "text", text = msg } }, isError = true };
            }
            string output = "";
            bool isErr = false;
            try
            {
                if (session.Review != null && !session.Review.Allows(name))
                    throw new InvalidOperationException("Review mode does not permit direct writes, method invocation or execution.");
                switch (name)
                {
                    // --- VisionPro 工具路由 ---
                    case "vpp_load_file": output = session.Load(args?["file_path"]?.ToString()); break;
                    case "vpp_list_tools": output = JsonConvert.SerializeObject(session.Graph.Listing); break;
                    case "vpp_snapshot": output = JsonConvert.SerializeObject(session.Snapshot(documentationVersion)); break;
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
                            else { session.Clear(); output = "Failed. " + msg + " Reload the project."; isErr = true; }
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
                    case "vpp_remove_tool": output = RemoveTool(args?["parent_name"]?.ToString(), args?["tool_name"]?.ToString()); break;
                    case "vpp_remove_binding": output = RemoveDataBinding(args?["parent_name"]?.ToString(), args?["args"] as JArray); break;
                    case "vpp_invoke_method": output = InvokeMethod(args?["tool_name"]?.ToString(), args?["path"]?.ToString(), args?["method_name"]?.ToString(), args?["args"] as JArray); break;

                    // --- 新增：知识库工具路由 ---
                    case "kb_search":
                        {
                            string query = args?["query"]?.ToString();
                            int limit = args?["limit"]?.ToObject<int>() ?? 8;
                            string docType = args?["doc_type"]?.ToString();
                            var searchResults = KnowledgeBase.Search(query, limit, docType);
                            output = JsonConvert.SerializeObject(searchResults, Newtonsoft.Json.Formatting.Indented);
                            break;
                        }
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
                if (session.Review == null && (name == "vpp_inject_script" || name == "vpp_create_script")) session.Clear();
                output = ex.Message;
                isErr = true;
            }
            return new { content = new[] { new { type = "text", text = output } }, isError = isErr };
        }

        static string CreateDataBinding(string parentName, JArray constructorArgs)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;

            if (container is CogDataBindingsCollection bindings)
            {
                if (constructorArgs == null || constructorArgs.Count != 4)
                    return "Error: DataBinding requires 4 arguments (SourceObj, SourcePath, DestObj, DestPath).";

                try
                {
                    object srcObj = FindToolByName(constructorArgs[0].ToString());
                    if (srcObj == null) return "Error: Source tool not found." + ToolListHint();
                    string srcPath = constructorArgs[1].ToString();
                    object destObj = FindToolByName(constructorArgs[2].ToString());
                    if (destObj == null) return "Error: Destination tool not found." + ToolListHint();
                    string destPath = constructorArgs[3].ToString();

                    // 🔥 --- SMART TERMINAL RESOLVER (User Request) --- 🔥
                    // 1. Resolve DESTINATION Terminal (Inputs.Item["GUID"].Value)
                    if (destObj is CogToolBlock destBlock)
                    {
                        foreach (CogToolBlockTerminal term in destBlock.Inputs)
                        {
                            if (term.Name == destPath)
                            {
                                destPath = $"Inputs.Item[\"{term.ID}\"].Value.({term.ValueType.FullName})";
                                break;
                            }
                        }
                    }

                    if (!ReferenceEquals(bindings.Parent, destObj))
                        return "Error: The binding collection must belong to the destination object.";

                    // An external connection reads Outputs. An internal connection
                    // may instead forward this block's Inputs to a child tool.
                    if (srcObj is CogToolBlock srcBlock)
                    {
                        var output = srcBlock.Outputs.Cast<CogToolBlockTerminal>().FirstOrDefault(t => t.Name == srcPath);
                        var input = srcBlock.Inputs.Cast<CogToolBlockTerminal>().FirstOrDefault(t => t.Name == srcPath);
                        if (input != null && output != null)
                            return "Error: Ambiguous terminal. Specify the full Inputs or Outputs path.";
                        var term = output ?? input;
                        if (term != null)
                        {
                            var direction = output == null ? "Inputs" : "Outputs";
                            srcPath = $"{direction}.Item[\"{term.ID}\"].Value.({term.ValueType.FullName})";
                        }
                    }

                    var added = bindings.IndexOf(destPath) >= 0
                        ? bindings.Replace(destPath, srcObj, srcPath) : bindings.Add(destPath, srcObj, srcPath);
                    if (added.UpdateException != null)
                        throw new InvalidOperationException("Binding update failed: " + added.UpdateException.Message);
                    session.Save();
                    return $"Success: Added Binding ({srcPath} -> {destObj.GetType().Name}.{destPath}) to '{parentName}'.";
                }
                catch (Exception ex)
                {
                    session.Clear();
                    return $"Error creating binding: {ex.Message}";
                }
            }
            return $"Error: Container type '{container.GetType().Name}' is not CogDataBindingsCollection.";
        }

        static string CreateTerminal(string parentName, string toolTypeName, string newToolName, JArray constructorArgs)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;

            Type toolType = ResolveVisionProType(toolTypeName);
            if (toolType == null) return $"Error: Could not resolve type '{toolTypeName}'.{TypeCandidatesHint(toolTypeName)}";

            if (container is CogToolBlockTerminalCollection termCollection)
            {
                if (constructorArgs == null || constructorArgs.Count < 1)
                    return "Error: Creating a terminal requires at least 1 argument (the DataType string).";

                string dataTypeName = constructorArgs[0].ToString();
                Type dataType = ResolveVisionProType(dataTypeName);
                if (dataType == null) return $"Error: Could not resolve terminal data type '{dataTypeName}'.{TypeCandidatesHint(dataTypeName)}";

                // CogToolBlockTerminal(string name, Type valueType)
                object terminal = Activator.CreateInstance(toolType, new object[] { newToolName, dataType });

                termCollection.Add((CogToolBlockTerminal)terminal);
                session.Save();
                return $"Success: Created Terminal '{newToolName}' ({dataType.Name}) in '{parentName}'.";
            }
            return $"Error: Container type '{container.GetType().Name}' is not CogToolBlockTerminalCollection.";
        }

        static string CreateStandardTool(string parentName, string toolTypeName, string newToolName)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;
            container = UnwrapToToolCollection(container);

            Type toolType = ResolveVisionProType(toolTypeName);
            if (toolType == null) return $"Error: Could not resolve type '{toolTypeName}'.{TypeCandidatesHint(toolTypeName)}";

            if (container is CogToolCollection toolCollection)
            {
                try
                {
                    ICogTool newTool = (ICogTool)Activator.CreateInstance(toolType);
                    if (!string.IsNullOrEmpty(newToolName)) newTool.Name = newToolName;

                    toolCollection.Add(newTool);
                    session.Save();

                    return $"Success: Created '{newTool.Name}' ({toolType.Name}) in '{parentName}'.";
                }
                catch (Exception ex) { return $"Error: {ex.Message}"; }
            }
            return $"Error: Container type '{container.GetType().Name}' is not CogToolCollection.";
        }

        static string AddGenericItem(string parentName, string toolTypeName, JArray constructorArgs)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;

            Type toolType = ResolveVisionProType(toolTypeName);
            if (toolType == null) return $"Error: Could not resolve type '{toolTypeName}'.{TypeCandidatesHint(toolTypeName)}";

            MethodInfo addMethod = container.GetType().GetMethod("Add");
            if (addMethod != null)
            {
                int argCount = constructorArgs?.Count ?? 0;
                object newItem = null;

                if (toolType.IsEnum || toolType.IsPrimitive || toolType == typeof(string))
                {
                    if (argCount == 1)
                    {
                        try { newItem = SmartParseValue(toolType, constructorArgs[0].ToString()); }
                        catch { return $"Error: Failed to parse '{constructorArgs[0]}' as {toolType.Name}."; }
                    }
                    else return $"Error: Adding a value type ({toolType.Name}) requires exactly 1 argument.";
                }
                else
                {
                    foreach (var ctor in toolType.GetConstructors())
                    {
                        var parameters = ctor.GetParameters();
                        if (parameters.Length == argCount)
                        {
                            try
                            {
                                object[] ctorParams = new object[argCount];
                                for (int i = 0; i < argCount; i++)
                                    ctorParams[i] = SmartParseValue(parameters[i].ParameterType, constructorArgs[i].ToString());
                                newItem = ctor.Invoke(ctorParams);
                                break;
                            }
                            catch { /* 继续尝试下一个构造函数 */ }
                        }
                    }

                    if (newItem == null && argCount == 0)
                        try { newItem = Activator.CreateInstance(toolType); } catch { }
                }

                if (newItem != null)
                {
                    addMethod.Invoke(container, new object[] { newItem });
                    session.Save();
                    return $"Success: Added '{newItem}' ({toolType.Name}) to '{parentName}'.";
                }
                else return $"Error: No matching constructor found for '{toolTypeName}' with {argCount} arguments.";
            }
            return $"Error: Container type '{container.GetType().Name}' is not supported for adding items.";
        }

        static string RemoveTool(string parentName, string toolName)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;
            // 注意: 这里不能盲 unwrap, 因为 CogJobManager.JobRemove 需要 mgr 本身 (line 700)
            // 仅当 container 是 CogToolBlock/CogToolGroup/CogJob 时才 unwrap 到 .Tools
            if (!(container is CogJobManager)) container = UnwrapToToolCollection(container);

            object toolToRemove = FindToolByName(toolName);
            if (toolToRemove == null) return $"Error: Tool '{toolName}' not found in cache.{ToolListHint()}";

            if (container is CogToolCollection toolCollection)
            {
                try
                {
                    if (toolToRemove is ICogTool cogTool)
                    {
                        toolCollection.Remove(cogTool);
                        session.Save();
                        return $"Success: Removed '{toolName}' from '{parentName}'.";
                    }
                    return $"Error: Object '{toolName}' is not an ICogTool.";
                }
                catch (Exception ex) { return $"Error removing tool: {ex.Message}"; }
            }
            else if (container is CogJobManager mgr)
            {
                try
                {
                    if (!(toolToRemove is CogJob job) || !Enumerable.Range(0, mgr.JobCount).Any(i => ReferenceEquals(mgr.Job(i), job)))
                        return "Error: Selected job is not in the requested manager.";
                    mgr.JobRemove(job.Name);
                    session.Save();
                    return $"Success: Removed CogJob '{toolName}' from '{parentName}'.";
                }
                catch (Exception ex) { return $"Error removing job: {ex.Message}"; }
            }
            return $"Error: Container '{parentName}' type '{container.GetType().Name}' is not a CogToolCollection or CogJobManager.";
        }

        static string RemoveDataBinding(string parentName, JArray args)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;

            if (container is CogDataBindingsCollection bindings)
            {
                // Support clearing all bindings
                if (args != null && args.Count == 1 && args[0].ToString().Equals("CLEAR", StringComparison.OrdinalIgnoreCase))
                {
                    bindings.Clear();
                    session.Save();
                    return $"Success: Cleared all bindings from '{parentName}'.";
                }

                if (args == null || args.Count < 2)
                    return "Error: RemoveBinding requires 2 arguments (DestObjName, DestPath) or 1 argument 'CLEAR'.";

                try
                {
                    string destNameOrRef = args[0].ToString();
                    object destObj = SmartParseValue(typeof(object), destNameOrRef);
                    if (destObj is string)
                    {
                        object potentialTool = FindToolByName(destNameOrRef);
                        if (potentialTool != null) destObj = potentialTool;
                    }

                    string destPath = args[1].ToString();

                    CogDataBinding toRemove = null;
                    foreach (CogDataBinding b in bindings)
                    {
                        if (b.Destination == destObj && b.DestinationPath == destPath)
                        {
                            toRemove = b;
                            break;
                        }
                    }

                    if (toRemove != null)
                    {
                        bindings.Remove(toRemove);
                        session.Save();
                        return $"Success: Removed Binding for '{destNameOrRef}.{destPath}' from '{parentName}'.";
                    }
                    else
                    {
                        return $"Warning: No binding found for '{destNameOrRef}.{destPath}' in '{parentName}'.";
                    }
                }
                catch (Exception ex)
                {
                    return $"Error removing binding: {ex.Message}";
                }
            }
            return $"Error: Container type '{container.GetType().Name}' is not CogDataBindingsCollection.";
        }

        static string InvokeMethod(string toolName, string path, string methodName, JArray args)
        {
            try
            {
                object tool = FindToolByName(toolName);
                if (tool == null) return $"Error: Tool '{toolName}' not found.{ToolListHint()}";

                string effectivePath = (path == "." || path == null) ? "" : path;

                if (!TryResolveProperty(tool, effectivePath, out object targetObj, out PropertyInfo prop))
                    return $"Error: Path '{path}' not found on target tool '{toolName}'.";

                object methodTarget = (prop != null) ? prop.GetValue(targetObj) : targetObj;
                if (methodTarget == null) return $"Error: The object at path '{path}' is null.";

                int argCount = args?.Count ?? 0;
                MethodInfo targetMethod = null;
                object[] methodArgs = null;

                // Find the best matching method overload
                foreach (var m in methodTarget.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase))
                {
                    if (m.Name.Equals(methodName, StringComparison.OrdinalIgnoreCase))
                    {
                        var parameters = m.GetParameters();
                        if (parameters.Length == argCount)
                        {
                            try
                            {
                                methodArgs = new object[argCount];
                                for (int i = 0; i < argCount; i++)
                                    methodArgs[i] = SmartParseValue(parameters[i].ParameterType, args[i].ToString());

                                targetMethod = m;
                                break;
                            }
                            catch { /* Parameter mismatch, try next overload */ }
                        }
                    }
                }

                if (targetMethod == null) return $"Error: Method '{methodName}' with {argCount} arguments not found on {methodTarget.GetType().Name}.";

                object result = targetMethod.Invoke(methodTarget, methodArgs);
                session.Save();

                return result != null
                    ? $"Success: Method '{methodName}' invoked. Returned: {result}"
                    : $"Success: Method '{methodName}' invoked successfully.";
            }
            catch (Exception ex)
            {
                return $"Error invoking method: {ex.InnerException?.Message ?? ex.Message}";
            }
        }

        // 把"持有 Tools 集合的容器对象"自动解包成 .Tools (CogToolCollection)
        // AI 写 "CogJob1" / "CogJob1.VisionTool" / "CogJob1.VisionTool.Tools" 三种都能命中
        static object UnwrapToToolCollection(object container)
        {
            if (container is CogToolBlock tb) return tb.Tools;
            if (container is CogToolGroup tg) return tg.Tools;
            if (container is CogJob job)
            {
                if (job.VisionTool == null) job.VisionTool = new CogToolGroup();
                if (job.VisionTool is CogToolGroup vt) return vt.Tools;
            }
            return container;
        }

        static bool TryResolveContainer(string parentName, out object container, out string errorMsg)
        {
            container = null; errorMsg = "";
            string rootName = parentName; string subPath = "";

            if (parentName.Contains("."))
            {
                string[] parts = parentName.Split(new[] { '.' }, 2);
                rootName = parts[0]; subPath = parts[1];
            }

            object rootTool = FindToolByName(rootName);
            if (rootTool == null) { errorMsg = $"Error: Parent tool '{rootName}' not found.{ToolListHint()}"; return false; }

            if (string.IsNullOrEmpty(subPath))
            {
                if (rootTool is CogToolBlock tb) container = tb.Tools;
                else if (rootTool is CogToolGroup tg) container = tg.Tools;
                else if (rootTool is CogJobManager mgr) container = mgr;
                else if (rootTool is CogJob job)
                {
                    if (job.VisionTool == null) job.VisionTool = new CogToolGroup();
                    if (job.VisionTool is CogToolGroup jtg) container = jtg.Tools;
                }
            }
            else
            {
                if (TryResolveProperty(rootTool, subPath, out object resolvedObj, out PropertyInfo prop))
                {
                    // FIX: TryResolveProperty returns the object that HAS the property (targetObj)
                    // and the PropertyInfo itself. We need the VALUE of that property.
                    if (prop != null)
                        container = prop.GetValue(resolvedObj);
                    else
                        container = resolvedObj; // It was a direct object reference
                }
                else { errorMsg = $"Error: Could not resolve container path '{subPath}' on '{rootName}'."; return false; }
            }

            if (container == null) { errorMsg = "Error: Target container is null or invalid."; return false; }
            return true;
        }

        // =========================================================================
        // --- 核心工具：解析、Get/Set、类型转换 ---
        // =========================================================================

        static object SmartParseValue(Type targetType, string valStr)
        {
            if (valStr == null) return null;

            if (targetType.IsEnum)
            {
                try { return Enum.Parse(targetType, valStr, true); } catch { }
                if (valStr.Contains("."))
                {
                    string simpleName = valStr.Substring(valStr.LastIndexOf('.') + 1);
                    try { return Enum.Parse(targetType, simpleName, true); } catch { }
                }
                if (int.TryParse(valStr, out int iVal))
                    return Enum.ToObject(targetType, iVal);
            }
            if (targetType == typeof(double) || targetType == typeof(float) || targetType == typeof(decimal))
            {
                // MCP always uses an ungrouped decimal. Never interpret a German
                // decimal comma as a thousands separator on an English machine.
                string number = valStr.Replace(',', '.');
                if (targetType == typeof(double)) return double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (targetType == typeof(float)) return float.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
                return decimal.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
            return Convert.ChangeType(valStr, targetType, CultureInfo.InvariantCulture);
        }

        static Type ResolveVisionProType(string toolTypeStr)
        {
            if (string.IsNullOrWhiteSpace(toolTypeStr)) return null;

            string fullTypeName = toolTypeStr;
            if (!fullTypeName.Contains("."))
            {
                // 1) 优先查 KB-verified 白名单（KnownTypes）
                if (KnownTypes.TryGetValue(toolTypeStr, out string mapped))
                {
                    fullTypeName = mapped;
                }
                else
                {
                    // 2) 启发式 fallback：Cog{X}Tool -> Cognex.VisionPro.{X}.Cog{X}Tool
                    string stripped = toolTypeStr.StartsWith("Cog", StringComparison.OrdinalIgnoreCase)
                        ? toolTypeStr.Substring(3) : toolTypeStr;
                    string moduleName = stripped.EndsWith("Tool", StringComparison.OrdinalIgnoreCase)
                        ? stripped.Substring(0, stripped.Length - 4) : stripped;
                    fullTypeName = $"Cognex.VisionPro.{moduleName}.{toolTypeStr}";
                }
            }

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic) continue;
                Type t = asm.GetType(fullTypeName, false, true);
                if (t != null) return t;
            }

            string[] parts = fullTypeName.Split('.');
            if (parts.Length >= 3)
            {
                string dllFileName = $"{parts[0]}.{parts[1]}.{parts[2]}.dll";
                string dllPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, dllFileName);

                if (File.Exists(dllPath))
                {
                    try
                    {
                        Assembly loadedAsm = Assembly.LoadFrom(dllPath);
                        Type t = loadedAsm.GetType(fullTypeName, false, true);
                        if (t != null) return t;
                    }
                    catch (Exception ex) { Log($"[Error] Found the DLL, but failed to load the nested type: {ex.Message}"); }
                }
            }

            try
            {
#pragma warning disable CS0618
                Assembly gacAsm = Assembly.LoadWithPartialName($"{parts[0]}.{parts[1]}.{parts[2]}");
#pragma warning restore CS0618
                if (gacAsm != null)
                {
                    Type t = gacAsm.GetType(fullTypeName, false, true);
                    if (t != null) return t;
                }
            }
            catch { }

            return null;
        }

        static Type FindTypeInLoadedAssemblies(string typeName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic || asm.FullName.StartsWith("System") || asm.FullName.StartsWith("mscorlib")) continue;
                try
                {
                    Type t = asm.GetType(typeName, false, true);
                    if (t != null) return t;
                    t = asm.GetTypes().FirstOrDefault(x => x.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }

        static string HandleGetSetRequest(string mode, string toolName, string path, string val)
        {
            object tool = FindToolByName(toolName);
            if (tool == null) throw new KeyNotFoundException($"Tool '{toolName}' not found.{ToolListHint()}");

            string effectivePath = (path == "." || path == null) ? "" : path;

            if (!TryResolveProperty(tool, effectivePath, out object targetObj, out PropertyInfo prop))
                throw new ArgumentException($"Path '{path}' not found on target tool.");

            if (mode == "get")
            {
                object result = (prop != null) ? prop.GetValue(targetObj) : targetObj;
                if (result == null) return "null";

                Type t = result.GetType();
                if (t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal))
                    return Convert.ToString(result, CultureInfo.InvariantCulture);

                StringBuilder sb = new StringBuilder();
                sb.AppendLine($"[Structure: {t.Name}]");
                sb.AppendLine(new string('-', 60));
                sb.AppendLine($"{"Property Name",-35} | {"Type",-15} | {"Value/Detail"}");
                sb.AppendLine(new string('-', 60));
                AppendObjectStructure(sb, result, t, "", 0, 1);
                return sb.ToString();
            }
            else // mode == "set"
            {
                if (prop == null || !prop.CanWrite) return $"Error: Property '{path}' is read-only or invalid.";

                try
                {
                    object safeVal = SmartParseValue(prop.PropertyType, val);

                    prop.SetValue(targetObj, safeVal);
                    session.Save();
                    return $"Success: Set '{path}' to '{safeVal}'";
                }
                catch (Exception ex)
                {
                    Log($"[SetProperty Error] {ex}");
                    return $"Error setting property: {ex.Message}";
                }
            }
        }

        static bool TryResolveProperty(object root, string path, out object targetObj, out PropertyInfo targetProp)
        {
            targetObj = root; targetProp = null;
            if (string.IsNullOrWhiteSpace(path)) return true;

            string[] parts = path.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
            object current = root;
            BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;

            for (int i = 0; i < parts.Length; i++)
            {
                if (current == null) return false;
                string part = parts[i];

                if (part.Contains("[") && part.EndsWith("]"))
                {
                    try
                    {
                        int open = part.IndexOf("[");
                        string name = part.Substring(0, open);
                        int idx = int.Parse(part.Substring(open + 1, part.Length - open - 2));

                        object coll;
                        if (string.IsNullOrEmpty(name))
                        {
                            coll = current; // 修复：[0] 处理自身集合
                        }
                        else
                        {
                            PropertyInfo pColl = current.GetType().GetProperty(name, flags);
                            if (pColl == null) return false;
                            coll = pColl.GetValue(current);
                        }

                        object found = null;
                        if (coll is IList list && idx < list.Count) found = list[idx];
                        else if (coll is IEnumerable en)
                        {
                            int cnt = 0;
                            foreach (var item in en) { if (cnt == idx) { found = item; break; } cnt++; }
                        }

                        if (found != null)
                        {
                            current = found;
                            if (i == parts.Length - 1) { targetObj = current; targetProp = null; return true; }
                        }
                        else return false;
                    }
                    catch { return false; }
                }
                else
                {
                    PropertyInfo p = current.GetType().GetProperty(part, flags);
                    if (p == null) return false;
                    if (i == parts.Length - 1) { targetObj = current; targetProp = p; return true; }
                    current = p.GetValue(current);
                }
            }
            targetObj = current;
            return true;
        }

        static void AppendObjectStructure(StringBuilder sb, object instance, Type type, string prefix, int currentDepth, int maxDepth)
        {
            if (currentDepth > maxDepth || instance == null) return;
            var props = GetCachedProperties(type)
                .Where(p => p.GetIndexParameters().Length == 0).OrderBy(p => p.Name);

            foreach (var p in props)
            {
                if (p.Name.EndsWith("Changed") || p.Name == "Tag" || p.Name == "Parent") continue;
                string valStr = "";
                try
                {
                    object v = p.GetValue(instance);
                    if (v == null) valStr = "null";
                    else if (p.PropertyType.IsPrimitive || p.PropertyType == typeof(string) || p.PropertyType.IsEnum) valStr = Convert.ToString(v, CultureInfo.InvariantCulture);
                    else if (v is IEnumerable en && !(v is string))
                    {
                        int c = 0; foreach (var _ in en) c++; valStr = $"[Count={c}]";
                    }
                    else valStr = $"<{p.PropertyType.Name}>";
                }
                catch { valStr = "<Err>"; }

                sb.AppendLine($"{p.Name,-35} | {p.PropertyType.Name,-15} | {valStr}");
                if (currentDepth < maxDepth && (p.Name == "RunParams" || p.Name == "Operator" || p.Name == "Operators"))
                    try { AppendObjectStructure(p.GetValue(instance), p.PropertyType, "", currentDepth + 1, maxDepth, sb); } catch { }
            }
        }

        static void AppendObjectStructure(object instance, Type type, string prefix, int currentDepth, int maxDepth, StringBuilder sb)
            => AppendObjectStructure(sb, instance, type, prefix, currentDepth, maxDepth);

        // 错误消息附带当前可用工具列表，让 AI 不用试错
        static string ToolListHint()
        {
            var graph = session.Graph;
            if (graph.Count == 0) return " (no tools loaded - call vpp_load_file first)";
            var keys = graph.Keys.Take(12).Select(k => $"'{k}'");
            string more = graph.Count > 12 ? $", +{graph.Count - 12} more" : "";
            return $" Available tools: [{string.Join(", ", keys)}{more}]";
        }

        static CogScriptSupport GetScriptSupport(object host)
        {
            if (host == null) return null;
            if (host is CogToolBlock tb) return tb.Script;
            if (host is CogToolGroup tg) return tg.Script;
            if (host is CogJob j)
            {
                if (j.VisionTool is CogToolGroup jtg) return jtg.Script;
                return j.JobScript as CogScriptSupport;
            }
            return null;
        }

        static string TryGetScriptCode(object host)
        {
            var s = GetScriptSupport(host);
            if (s == null) return null;
            if (string.IsNullOrWhiteSpace(s.Source)) return null;

            string compilationErrors = CheckScriptCompilation(host, s);
            string statusHeader = string.IsNullOrEmpty(compilationErrors)
                ? "// === COMPILE STATUS: OK ==="
                : $"// === COMPILE STATUS: FAILED ===\n/*\n{compilationErrors}\n*/";

            return $"{statusHeader}\n\n{s.Source}";
        }

        static string CheckScriptCompilation(object host, CogScriptSupport s)
        {
            string compilationErrors = null;
            try
            {
                if (host != null)
                {
                    // 同步修复这里的拼写错误
                    var method = host.GetType().GetMethod("ScriptRefreshRequested", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (method != null)
                    {
                        try { method.Invoke(host, new object[] { host, EventArgs.Empty }); } catch { }
                    }

                    var errProp = host.GetType().GetProperty("ScriptError", BindingFlags.Instance | BindingFlags.Public);
                    if (errProp != null)
                    {
                        var errVal = errProp.GetValue(host);
                        if (errVal != null && !string.IsNullOrWhiteSpace(errVal.ToString()))
                        {
                            string errStr = errVal.ToString();
                            bool hasRealErrors = errStr.Contains("error CS") || errStr.Contains("Exception") || errStr.Contains("Failed");

                            bool tempCompileResult = false;
                            if (s != null)
                            {
                                try { tempCompileResult = s.TempCompile(); } catch { }
                            }

                            if (hasRealErrors || !tempCompileResult)
                            {
                                compilationErrors = errStr;
                            }
                        }
                    }
                }
            }
            catch { }

            return compilationErrors;
        }

        static bool TrySetScriptCode(object host, string code, out string msg)
        {
            msg = "";
            var s = GetScriptSupport(host);

            // 1. 自动初始化脚本支持 (如果为空)
            if (s == null)
            {
                try
                {
                    if (host is CogToolBlock tb) { tb.CreateNewScript(Cognex.VisionPro.Implementation.Internal.CogScriptLanguageConstants.ScriptCSharp); s = tb.Script; }
                    else if (host is CogToolGroup tg) { tg.CreateNewScript(Cognex.VisionPro.Implementation.Internal.CogScriptLanguageConstants.ScriptCSharp); s = tg.Script; }
                    else if (host is CogJob j && j.VisionTool is CogToolGroup jtg) { jtg.CreateNewScript(Cognex.VisionPro.Implementation.Internal.CogScriptLanguageConstants.ScriptCSharp); s = jtg.Script; }
                }
                catch (Exception ex)
                {
                    msg = "Error creating script via API: " + ex.Message;
                    return false;
                }

                if (s == null)
                {
                    msg = "No CogScriptSupport found and could not auto-initialize for this host type.";
                    return false;
                }
            }

            // 1b. 关键修复：补全程序集引用。
            // VisionPro 的 CreateNewScript 只播种一组固定的基础引用（mscorlib/System/Cognex.VisionPro
            // 核心等），但 *不会* 按 block 内的工具补上按工具划分的程序集（Cognex.VisionPro.Blob /
            // Caliper / PMAlign / ImageProcessing ...）。因此新建脚本里只要用到 CogBlobTool 这类工具
            // 类型就会编译失败（"are you missing an assembly reference?"），哪怕代码完全正确。GUI 脚本
            // 编辑器会自动补这些引用——这里复刻该行为，让注入的代码能自由使用任意工具 API。
            EnsureFullReferences(s);

            // 2. 安全赋值源码（移除废弃的 string.Copy）
            s.Source = code ?? "";

            // 3. 强制触发内部属性的 Setter（在某些 VPro 版本中，这是触发重新编译的必要条件）
            if (host is CogToolBlock tBlock) tBlock.Script = s;
            else if (host is CogToolGroup tGroup) tGroup.Script = s;

            // 4. 通知 VisionPro 引擎并强制编译
            if (host != null)
            {
                // 修复拼写错误：Refesh -> Refresh
                var refreshMethod = host.GetType().GetMethod("ScriptRefreshRequested", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (refreshMethod != null)
                {
                    try { refreshMethod.Invoke(host, new object[] { host, EventArgs.Empty }); } catch { }
                }

                // 遍历所有可能的 VPro 内部编译方法名，确保涵盖不同版本
                string[] compileMethodNames = { "CompileScript", "BuildScript", "Compile" };
                foreach (var mName in compileMethodNames)
                {
                    var compileMethod = host.GetType().GetMethod(mName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (compileMethod != null)
                    {
                        try { compileMethod.Invoke(host, compileMethod.GetParameters().Length == 1 ? new object[] { true } : null); } catch { }
                    }
                }
            }

            // 直接调用 ScriptSupport 自身的 Compile 生成实际运行的程序集
            try
            {
                var sCompile = s.GetType().GetMethod("Compile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (sCompile != null) sCompile.Invoke(s, null);
            }
            catch { }

            // 5. 检查最终编译状态
            string compilationErrors = CheckScriptCompilation(host, s);

            if (!string.IsNullOrEmpty(compilationErrors))
            {
                msg = $"COMPILATION FAILED. Not saved:\n{compilationErrors}";
                return false;
            }
            else
            {
                msg = "No compile errors reported. Reload and verify runtime outputs.";
                return true;
            }
        }

        // 一键生成 VisionPro 官方 Advanced 脚本模板（CreateNewScript 吐出的就是带 4 个入口 +
        // mToolBlock 骨架的标准模板）。关键点：不像 inject 那样把 Source 覆盖掉，而是保留模板原样
        // 返回给调用方，再补全引用并落盘。这样 agent 只需修改 GroupRun 的 body，无需从零手写整个类。
        static string CreateScriptTemplate(object host, out bool isErr)
        {
            isErr = false;
            if (host == null) { isErr = true; return "Error: host tool not found."; }

            var s = GetScriptSupport(host);
            bool created = false;
            if (s == null)
            {
                try
                {
                    if (host is CogToolBlock tb) { tb.CreateNewScript(Cognex.VisionPro.Implementation.Internal.CogScriptLanguageConstants.ScriptCSharp); s = tb.Script; created = true; }
                    else if (host is CogToolGroup tg) { tg.CreateNewScript(Cognex.VisionPro.Implementation.Internal.CogScriptLanguageConstants.ScriptCSharp); s = tg.Script; created = true; }
                    else if (host is CogJob j && j.VisionTool is CogToolGroup jtg) { jtg.CreateNewScript(Cognex.VisionPro.Implementation.Internal.CogScriptLanguageConstants.ScriptCSharp); s = jtg.Script; created = true; }
                }
                catch (Exception ex)
                {
                    isErr = true;
                    return "Error creating script via API: " + ex.Message;
                }
            }

            if (s == null)
            {
                isErr = true;
                return "No CogScriptSupport found and could not auto-initialize a script for this host type.";
            }

            // 补全引用，保证模板里用到的（以及 agent 随后加的）任意工具类型都能编译。
            EnsureFullReferences(s);

            // 落盘，让模板持久化到 .vpp。
            session.Save();

            string header = created
                ? "// === SCRIPT TEMPLATE CREATED ==="
                : "// === SCRIPT ALREADY EXISTED (returning current source) ===";
            string guide = "// Edit ONLY the body (keep Initialize + mToolBlock). Then call vpp_inject_script with the full edited source.";
            return $"{header}\n{guide}\n\n{s.Source ?? ""}";
        }

        // VisionPro 脚本引用里 Cognex 程序集所用的目录记法（与 GUI 脚本编辑器生成的条目完全一致：
        // Name="Cognex.VisionPro.Blob.dll", DirectoryPath="%VPRO_ROOT%\ReferencedAssemblies",
        // DirectoryPathType=VisionPro）。VisionPro 运行时会把 %VPRO_ROOT% 展开为安装根目录。
        const string VproRefDirToken = @"%VPRO_ROOT%\ReferencedAssemblies";

        static string ExpandedVproRefDir()
        {
            string root = Environment.GetEnvironmentVariable("VPRO_ROOT");
            if (string.IsNullOrEmpty(root)) root = @"C:\Program Files\Cognex\VisionPro";
            return Path.Combine(root, "ReferencedAssemblies");
        }

        /// <summary>
        /// 确保脚本引用列表覆盖 ReferencedAssemblies 下全部 Cognex.VisionPro*.dll（外加 System.Core
        /// 以支持 LINQ）。这样无论宿主是 CogToolBlock、CogToolGroup 还是 CogJob 的 VisionTool，注入的
        /// 代码都能使用任意工具类型而不再报缺引用。按 GUI 用的 "VisionPro 路径类型" 形式补全，已存在的
        /// （按文件名忽略大小写）跳过——纯增量、幂等，不删除既有引用。
        /// </summary>
        static void EnsureFullReferences(CogScriptSupport s)
        {
            if (s == null) return;
            ArrayList refs = s.References;
            if (refs == null) { refs = new ArrayList(); s.References = refs; }

            // 现有引用的文件名集合（去重用）。
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in refs)
            {
                try
                {
                    var n = r?.GetType().GetProperty("Name")?.GetValue(r) as string;
                    if (!string.IsNullOrEmpty(n)) present.Add(n);
                }
                catch { }
            }

            // 补全所有 Cognex 工具程序集。
            string dir = ExpandedVproRefDir();
            if (Directory.Exists(dir))
            {
                foreach (string full in Directory.GetFiles(dir, "Cognex.VisionPro*.dll"))
                {
                    string fileName = Path.GetFileName(full);
                    if (present.Contains(fileName)) continue;
                    try
                    {
                        refs.Add(new CogReferencedAssembly(fileName, VproRefDirToken, CogReferencedAssemblyPathConstants.VisionPro));
                        present.Add(fileName);
                    }
                    catch { /* 个别程序集构造失败不致命：跳过，其余照常 */ }
                }
            }

            // LINQ 等常用 API 不在默认基础集里，补上 System.Core。
            if (!present.Contains("System.Core.dll"))
            {
                try
                {
                    refs.Add(new CogReferencedAssembly("System.Core.dll",
                        @"%SYSTEMROOT%\Microsoft.NET\Framework64\v4.0.30319",
                        CogReferencedAssemblyPathConstants.System));
                }
                catch { }
            }
        }

        static object FindToolByName(string name) => session.Graph.Resolve(name)?.Tool;
        static void Log(string m) => Console.Error.WriteLine(m);

        private static PropertyInfo[] GetCachedProperties(Type type)
        {
            if (!typePropertiesCache.TryGetValue(type, out var props))
            {
                props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                typePropertiesCache[type] = props;
            }
            return props;
        }
    }
}
