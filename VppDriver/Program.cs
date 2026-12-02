using Cognex.VisionPro;
using Cognex.VisionPro.Implementation.Internal;
using Cognex.VisionPro.QuickBuild;
using Cognex.VisionPro.ToolBlock;
using Cognex.VisionPro.ToolGroup;
using Microsoft.Data.Sqlite; // 需要通过 NuGet 安装 System.Data.SQLite.Core
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Management; // 读取硬件信息
using System.Security.Cryptography; // 加密算法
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

        private static readonly Dictionary<string, object> toolCache = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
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
        private static object vppObject;
        private static string vppPath;
        private static TextWriter _mcpChannel;

        // 数据库路径：优先取环境变量，否则默认找程序同目录下的 visionpro_all.db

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

        // --- 新增：知识库数据库路径 ---
        [STAThread]
        static void Main(string[] args)
        {
            // 在 Main 函数的最上方添加
            SQLitePCL.Batteries.Init();

            try
            {
                using (var conn = new SqliteConnection($"Data Source={DbPath}"))
                {
                    conn.Open();
                    // ... 
                }
            }
            catch (Exception ex)
            {
                Log($"[SQLite Error] {ex.Message}");
                if (ex.InnerException != null) Log($"[Inner] {ex.InnerException.Message}");
            }
            // Capture stdout after choosing UTF-8: MCP JSONL must preserve non-ASCII tool results.
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            _mcpChannel = Console.Out;
            Console.SetOut(Console.Error);

            try
            {
                // 初始化机器码与授权状态
                _machineCode = GetMachineCode();
                _isLicensed = CheckLicense();

                Log("MCP server starting (stdio)...");
                Log($"DB Path: {DbPath}");
                if (_isLicensed) Log("[License] Activated.");
                else Log($"[License] Unlicensed! MachineCode: {_machineCode}");

                if (args.Length > 0 && File.Exists(args[0])) LoadVppFile(args[0]);

                RunMcpLoop();
            }
            catch (Exception ex) { Log($"[FATAL CRASH] {ex}"); }
            finally { ReleaseLoadedVpp(); }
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
                    int errorCode = -32603;
                    string errorMsg = "";

                    try
                    {
                        if (request.method == "initialize")
                        {
                            result = new
                            {
                                protocolVersion = "2024-11-05",
                                capabilities = new { tools = new { listChanged = true } },
                                serverInfo = new { name = "visionpro-vpp-driver-with-kb", version = "9.5.1" }
                            };
                        }
                        else if (request.method == "tools/list") result = new { tools = GetMcpTools() };
                        else if (request.method == "tools/call") result = HandleToolCall(request.@params);
                        else if (request.method == "ping") result = new { };
                        else
                        {
                            // Clients may probe newer protocols before initialize. A null result
                            // is not a valid MCP result; report JSON-RPC method-not-found so they
                            // can immediately fall back to the supported initialize handshake.
                            isError = true;
                            errorCode = -32601;
                            errorMsg = "Method not found: " + request.method;
                        }
                    }
                    catch (Exception ex) { isError = true; errorMsg = ex.Message; }

                    if (request.id != null)
                    {
                        string jsonRes = isError
                            ? JsonConvert.SerializeObject(new { jsonrpc = "2.0", id = request.id, error = new { code = errorCode, message = errorMsg } }, Newtonsoft.Json.Formatting.None)
                            : JsonConvert.SerializeObject(new { jsonrpc = "2.0", id = request.id, result = result }, Newtonsoft.Json.Formatting.None);
                        _mcpChannel.WriteLine(jsonRes);
                        _mcpChannel.Flush();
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
                new { name = "vpp_get_property", description = "Get value or inspect structure (path='.' for root).", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string" } }, required = new[] { "tool_name", "path" } } },
                new { name = "vpp_set_property", description = "Set property value.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string" }, value = new { type = "string" } }, required = new[] { "tool_name", "path", "value" } } },
                new { name = "vpp_extract_script", description = "Extract C# code and its compilation status.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" } }, required = new[] { "tool_name" } } },
                new { name = "vpp_inject_script", description = "Inject C# code.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, code = new { type = "string" } }, required = new[] { "tool_name", "code" } } },
                new { name = "vpp_create_script", description = "Create the canonical VisionPro Advanced script template on a ToolBlock/ToolGroup/Job host (4 entry points + mToolBlock scaffold) with all Cognex references pre-added, then return the template source. Edit only the body (keep Initialize + mToolBlock), then call vpp_inject_script. Use this BEFORE writing a script instead of authoring the class from scratch.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" } }, required = new[] { "tool_name" } } },

                new { name = "vpp_add_tool", description = "Create standard tool.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_type = new { type = "string" }, new_tool_name = new { type = "string" } }, required = new[] { "parent_name", "tool_type" } } },
                new { name = "vpp_add_terminal", description = "Create Terminal.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_type = new { type = "string" }, new_tool_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" }, description = "Requires 1 arg: DataType string" } }, required = new[] { "parent_name", "tool_type", "args" } } },
                new { name = "vpp_add_binding", description = "Create DataBinding.", inputSchema = new { type = "object", properties = new { target_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" }, description = "Must be exactly 4 args: [SourceObj, SourcePath, DestObj, DestPath]" } }, required = new[] { "target_name", "args" } } },
                new { name = "vpp_add_item", description = "Add generic item.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_type = new { type = "string" }, args = new { type = "array", items = new { type = "string" } } }, required = new[] { "parent_name", "tool_type" } } },

                new { name = "vpp_run_tool", description = "Run a specific tool.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" } }, required = new[] { "tool_name" } } },
                new { name = "vpp_remove_tool", description = "Remove a tool by name.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_name = new { type = "string" } }, required = new[] { "parent_name", "tool_name" } } },
                new { name = "vpp_remove_binding", description = "Remove DataBinding.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" }, description = "Requires 2 args: [DestObjName, DestPath]" } }, required = new[] { "parent_name", "args" } } },
                new { name = "vpp_invoke_method", description = "Invoke a method on a tool or property.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string", description = "Path to the object (e.g. '.', 'RunParams', 'Results')" }, method_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" }, description = "Method arguments" } }, required = new[] { "tool_name", "path", "method_name" } } },

                // --- 新增：知识库检索工具 ---
                new { name = "kb_search", description = "Full-text search over KB chunks (SQLite FTS5).", inputSchema = new { type = "object", properties = new { query = new { type = "string" }, limit = new { type = "integer" }, doc_type = new { type = "string", description = "optional filter: 'walkthrough' or 'api'" } }, required = new[] { "query" } } },
                new { name = "kb_open", description = "Open a chunk by id.", inputSchema = new { type = "object", properties = new { id = new { type = "integer" } }, required = new[] { "id" } } }
            };

            return tools;
        }

        static object HandleToolCall(JToken paramsToken)
        {

            string name = paramsToken["name"]?.ToString();
            JObject args = paramsToken["arguments"] as JObject;
            // 每次调用工具时，实时检查是否放了激活文件（支持热激活）
            if (!_isLicensed) _isLicensed = CheckLicense();

            // 【核心拦截】未授权直接打回，让 MCP 客户端输出激活提示
            if (!_isLicensed)
            {
                string msg = $"【软件未授权】\n本机机器码: {_machineCode}\n请联系作者获取激活码。\n获取后请在程序同级目录新建 license.key 文件并粘贴激活码，随后重试。";
                return new { content = new[] { new { type = "text", text = msg } }, isError = true };
            }
            string output = "";
            bool isErr = false;
            try
            {
                switch (name)
                {
                    // --- VisionPro 工具路由 ---
                    case "vpp_load_file": output = LoadVppFile(args?["file_path"]?.ToString()); break;
                    case "vpp_list_tools":
                        if (toolCache.Count == 0) { output = "No tools loaded. Call vpp_load_file first."; }
                        else
                        {
                            var listing = toolCache.Select(kv => new
                            {
                                key = kv.Key,
                                type = kv.Value.GetType().Name,
                                is_root = ReferenceEquals(kv.Value, vppObject),
                                original_name = TryGetOriginalName(kv.Value)
                            }).ToList();
                            output = JsonConvert.SerializeObject(listing, Newtonsoft.Json.Formatting.Indented);
                        }
                        break;
                    case "vpp_get_property": output = HandleGetSetRequest("get", args?["tool_name"]?.ToString(), args?["path"]?.ToString(), null); break;
                    case "vpp_set_property": output = HandleGetSetRequest("set", args?["tool_name"]?.ToString(), args?["path"]?.ToString(), args?["value"]?.ToString()); break;
                    case "vpp_extract_script": output = TryGetScriptCode(FindToolByName(args?["tool_name"]?.ToString())) ?? "No script."; break;
                    case "vpp_inject_script":
                        {
                            var host = FindToolByName(args?["tool_name"]?.ToString());
                            if (host == null) { output = $"Error: Tool '{args?["tool_name"]}' not found.{ToolListHint()}"; isErr = true; break; }
                            bool ok = TrySetScriptCode(host, args?["code"]?.ToString() ?? "", out string msg);
                            if (ok) { CogSerializer.SaveObjectToFile(vppObject, vppPath); output = "Success & Saved. " + msg; }
                            else { output = "Failed. " + msg; isErr = true; }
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
                    case "vpp_run_tool": output = HandleRunTool(args?["tool_name"]?.ToString()); break;
                    case "vpp_remove_tool": output = RemoveTool(args?["parent_name"]?.ToString(), args?["tool_name"]?.ToString()); break;
                    case "vpp_remove_binding": output = RemoveDataBinding(args?["parent_name"]?.ToString(), args?["args"] as JArray); break;
                    case "vpp_invoke_method": output = InvokeMethod(args?["tool_name"]?.ToString(), args?["path"]?.ToString(), args?["method_name"]?.ToString(), args?["args"] as JArray); break;

                    // --- 新增：知识库工具路由 ---
                    case "kb_search":
                        {
                            string query = args?["query"]?.ToString();
                            int limit = args?["limit"]?.ToObject<int>() ?? 8;
                            string docType = args?["doc_type"]?.ToString();
                            var searchResults = HandleKbSearch(query, limit, docType);
                            output = JsonConvert.SerializeObject(searchResults, Newtonsoft.Json.Formatting.Indented);
                            break;
                        }
                    case "kb_open":
                        {
                            int id = args?["id"]?.ToObject<int>() ?? 0;
                            var openResult = HandleKbOpen(id);
                            output = JsonConvert.SerializeObject(openResult, Newtonsoft.Json.Formatting.Indented);
                            break;
                        }

                    default: output = "Unknown tool."; isErr = true; break;
                }

                if (output.StartsWith("Error") || output.Contains("\"error\":")) isErr = true;
            }
            catch (Exception ex) { output = ex.Message; isErr = true; }
            return new { content = new[] { new { type = "text", text = output } }, isError = isErr };
        }

        // =========================================================================
        // --- 新增：知识库操作实现 (SQLite FTS5) ---
        // =========================================================================
        // KB 数据库路径：优先 VPRO_KB_DB 环境变量；否则默认取驱动 exe 同目录下的 visionpro_all.db
        // （随驱动一起分发），不再写死到 C:\VPro，保证换机器/安装目录后仍可用。
        private static string DbPath
        {
            get
            {
                string envPath = Environment.GetEnvironmentVariable("VPRO_KB_DB");
                if (!string.IsNullOrWhiteSpace(envPath)) return envPath;
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "visionpro_all.db");
            }
        }

        static object HandleKbSearch(string query, int limit, string docType)
        {
            if (string.IsNullOrWhiteSpace(query)) return new object[0];

            // FTS5 treats a bare multi-word query as an implicit AND of every term, so a long
            // natural-language phrase ("blob detection small defects pits wear marks") almost never
            // matches all terms and returns []. Tokenize, then try increasingly permissive matches:
            //   1) all terms AND-ed (precise)
            //   2) terms OR-ed (recall) if AND found nothing
            //   3) OR-ed while dropping the doc_type filter (last resort)
            // Each term is quoted so punctuation/operators in the raw query can't break FTS syntax.
            var terms = System.Text.RegularExpressions.Regex.Matches(query, "[A-Za-z0-9_]+")
                .Cast<System.Text.RegularExpressions.Match>()
                .Select(m => m.Value)
                .Where(t => t.Length >= 2)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (terms.Count == 0) return new object[0];

            string andExpr = string.Join(" AND ", terms.Select(t => "\"" + t + "\""));
            string orExpr = string.Join(" OR ", terms.Select(t => "\"" + t + "\""));

            const string sql = @"
                SELECT
                  c.id AS id,
                  c.doc_type AS doc_type,
                  c.doc_title AS doc_title,
                  c.section_title AS section_title,
                  c.source_path AS source_path,
                  c.anchor AS anchor,
                  bm25(chunks_fts) AS score,
                  snippet(chunks_fts, 3, '[', ']', ' … ', 18) AS snippet
                FROM chunks_fts
                JOIN chunks c ON c.id = chunks_fts.rowid
                WHERE chunks_fts MATCH @query
                  AND (@docType IS NULL OR c.doc_type = @docType)
                ORDER BY score
                LIMIT @limit;";

            try
            {
                using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath}"))
                {
                    conn.Open();

                    List<object> Attempt(string matchExpr, string dt)
                    {
                        var rows = new List<object>();
                        using (var cmd = new Microsoft.Data.Sqlite.SqliteCommand(sql, conn))
                        {
                            cmd.Parameters.AddWithValue("@query", matchExpr);
                            cmd.Parameters.AddWithValue("@docType", string.IsNullOrEmpty(dt) ? (object)DBNull.Value : dt);
                            cmd.Parameters.AddWithValue("@limit", limit > 0 ? limit : 8);
                            using (var reader = cmd.ExecuteReader())
                            {
                                while (reader.Read())
                                {
                                    rows.Add(new
                                    {
                                        id = reader.GetInt64(reader.GetOrdinal("id")),
                                        doc_type = reader.GetString(reader.GetOrdinal("doc_type")),
                                        score = reader.GetDouble(reader.GetOrdinal("score")),
                                        doc_title = reader.GetString(reader.GetOrdinal("doc_title")),
                                        section_title = reader.IsDBNull(reader.GetOrdinal("section_title")) ? "" : reader.GetString(reader.GetOrdinal("section_title")),
                                        snippet = reader.GetString(reader.GetOrdinal("snippet")),
                                        source_path = reader.GetString(reader.GetOrdinal("source_path")),
                                        anchor = reader.IsDBNull(reader.GetOrdinal("anchor")) ? "" : reader.GetString(reader.GetOrdinal("anchor"))
                                    });
                                }
                            }
                        }
                        return rows;
                    }

                    var results = Attempt(andExpr, docType);
                    if (results.Count == 0 && terms.Count > 1) results = Attempt(orExpr, docType);
                    if (results.Count == 0 && !string.IsNullOrEmpty(docType)) results = Attempt(orExpr, null);
                    return results;
                }
            }
            catch (Exception ex) { return new { error = $"KB Search Error: {ex.Message}" }; }
        }

        static object HandleKbOpen(int id)
        {
            try
            {
                using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath}"))
                {
                    conn.Open();
                    // 完美复刻你的 Python 逻辑
                    string sql = @"
                SELECT id, doc_type, doc_title, section_title, breadcrumbs, source_path, anchor, content
                FROM chunks
                WHERE id = @id;";

                    using (var cmd = new Microsoft.Data.Sqlite.SqliteCommand(sql, conn))
                    {
                        cmd.Parameters.AddWithValue("@id", id);
                        using (var reader = cmd.ExecuteReader())
                        {
                            if (reader.Read())
                            {
                                return new
                                {
                                    id = reader.GetInt64(reader.GetOrdinal("id")),
                                    doc_type = reader.GetString(reader.GetOrdinal("doc_type")),
                                    doc_title = reader.GetString(reader.GetOrdinal("doc_title")),
                                    section_title = reader.IsDBNull(reader.GetOrdinal("section_title")) ? "" : reader.GetString(reader.GetOrdinal("section_title")),
                                    breadcrumbs = reader.IsDBNull(reader.GetOrdinal("breadcrumbs")) ? "" : reader.GetString(reader.GetOrdinal("breadcrumbs")),
                                    source_path = reader.GetString(reader.GetOrdinal("source_path")),
                                    anchor = reader.IsDBNull(reader.GetOrdinal("anchor")) ? "" : reader.GetString(reader.GetOrdinal("anchor")),
                                    content = reader.GetString(reader.GetOrdinal("content"))
                                };
                            }
                        }
                    }
                }
                return new { error = $"chunk id not found: {id}" };
            }
            catch (Exception ex) { return new { error = $"KB Open Error: {ex.Message}" }; }
        }

        static string CreateDataBinding(string parentName, JArray constructorArgs)
        {
            if (!TryResolveContainer(parentName, out object container, out string errorMsg)) return errorMsg;

            if (container is CogDataBindingsCollection bindings)
            {
                if (constructorArgs == null || constructorArgs.Count < 4)
                    return "Error: DataBinding requires 4 arguments (SourceObj, SourcePath, DestObj, DestPath).";

                try
                {
                    string srcNameOrRef = constructorArgs[0].ToString();
                    object srcObj = SmartParseValue(typeof(object), srcNameOrRef);

                    // FIX: Also attempt to resolve srcObj if it is a string
                    if (srcObj is string)
                    {
                        object potentialTool = FindToolByName(srcNameOrRef);
                        if (potentialTool != null) srcObj = potentialTool;
                    }

                    string srcPath = constructorArgs[1].ToString();

                    string destNameOrRef = constructorArgs[2].ToString();
                    object destObj = SmartParseValue(typeof(object), destNameOrRef);

                    if (destObj is string)
                    {
                        object potentialTool = FindToolByName(destNameOrRef);
                        if (potentialTool != null) destObj = potentialTool;
                    }

                    // 3. 解析目标路径 (Args[3])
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

                    // 2. Resolve SOURCE Terminal (Inputs.Item["GUID"].Value)
                    // If srcObj is a ToolBlock AND srcPath looks like a simple terminal name
                    if (srcObj is CogToolBlock srcBlock)
                    {
                        foreach (CogToolBlockTerminal term in srcBlock.Inputs)
                        {
                            if (term.Name == srcPath)
                            {
                                srcPath = $"Inputs.Item[\"{term.ID}\"].Value.({term.ValueType.FullName})";
                                break;
                            }
                        }
                    }

                    // =========================================================

                    // 4. 移除旧连线
                    CogDataBinding existing = null;
                    foreach (CogDataBinding b in bindings)
                    {
                        // 只要目标对象和路径一致，就视为覆盖
                        if (b.Destination == destObj && b.DestinationPath == destPath)
                        {
                            existing = b;
                            break;
                        }
                    }
                    if (existing != null) bindings.Remove(existing);

                    // 5. 添加连线 (使用 4 参数重载)
                    // srcObj MUST be an object reference (e.g. CogIPOneImageTool), NOT a string name
                    bindings.Add(destPath, srcObj, srcPath);

                    CogSerializer.SaveObjectToFile(vppObject, vppPath);
                    return $"Success: Added Binding ({srcPath} -> {destObj.GetType().Name}.{destPath}) to '{parentName}'.";
                }
                catch (Exception ex)
                {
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
                CogSerializer.SaveObjectToFile(vppObject, vppPath);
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
                    toolCache[newTool.Name] = newTool; // 立即进缓存
                    CogSerializer.SaveObjectToFile(vppObject, vppPath);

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
                    CogSerializer.SaveObjectToFile(vppObject, vppPath);
                    return $"Success: Added '{newItem}' ({toolType.Name}) to '{parentName}'.";
                }
                else return $"Error: No matching constructor found for '{toolTypeName}' with {argCount} arguments.";
            }
            return $"Error: Container type '{container.GetType().Name}' is not supported for adding items.";
        }

        static string HandleRunTool(string name)
        {
            object tool = FindToolByName(name);
            if (tool == null) return $"Error: Tool '{name}' not found.{ToolListHint()}";

            if (tool is CogJob job)
            {
                try { job.Run(); return $"Success: CogJob '{name}' executed."; }
                catch (Exception ex) { return $"Error running CogJob: {ex.Message}"; }
            }
            else if (tool is ICogTool cogTool)
            {
                try { cogTool.Run(); return $"Success: Tool '{name}' executed. RunStatus: {cogTool.RunStatus?.Result}"; }
                catch (Exception ex) { return $"Error running tool: {ex.Message}"; }
            }
            else if (tool is CogJobManager mgr)
            {
                try { mgr.Run(); return $"Success: CogJobManager '{name}' executed."; }
                catch (Exception ex) { return $"Error running CogJobManager: {ex.Message}"; }
            }
            return $"Error: Object '{name}' is not a runnable ICogTool or CogJob/CogJobManager.";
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
                        toolCache.Remove(toolName);
                        CogSerializer.SaveObjectToFile(vppObject, vppPath);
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
                    mgr.JobRemove(toolName);
                    toolCache.Remove(toolName);
                    CogSerializer.SaveObjectToFile(vppObject, vppPath);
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
                    CogSerializer.SaveObjectToFile(vppObject, vppPath);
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
                        CogSerializer.SaveObjectToFile(vppObject, vppPath);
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
                CogSerializer.SaveObjectToFile(vppObject, vppPath);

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
            return Convert.ChangeType(valStr, targetType);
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
                    catch (Exception ex) { Log($"[Error] DLL 找到了，但加载内部类失败: {ex.Message}"); }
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
            if (tool == null) return $"Error: Tool '{toolName}' not found.{ToolListHint()}";

            string effectivePath = (path == "." || path == null) ? "" : path;

            if (!TryResolveProperty(tool, effectivePath, out object targetObj, out PropertyInfo prop))
                return $"Error: Path '{path}' not found on target tool.";

            if (mode == "get")
            {
                object result = (prop != null) ? prop.GetValue(targetObj) : targetObj;
                if (result == null) return "null";

                Type t = result.GetType();
                if (t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal))
                    return result.ToString();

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
                    object safeVal;
                    if (prop.PropertyType.IsEnum) safeVal = Enum.Parse(prop.PropertyType, val, true);
                    else safeVal = Convert.ChangeType(val, prop.PropertyType);

                    prop.SetValue(targetObj, safeVal);
                    CogSerializer.SaveObjectToFile(vppObject, vppPath);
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
                    else if (p.PropertyType.IsPrimitive || p.PropertyType == typeof(string) || p.PropertyType.IsEnum) valStr = v.ToString();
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

        // =========================================================================
        // --- 系统层：加载、遍历、缓存 ---
        // =========================================================================

        static void ReleaseLoadedVpp()
        {
            // QuickBuild owns foreground threads. Its documented Shutdown must run
            // before process exit or replacing a loaded project. Never save afterward:
            // a shutdown JobManager is intentionally no longer runnable.
            try
            {
                if (vppObject is CogJobManager manager) manager.Shutdown();
                else if (vppObject is CogJob job) job.Shutdown();
            }
            catch (Exception ex) { Log($"[Shutdown Error] {ex.Message}"); }
            finally
            {
                vppObject = null;
                vppPath = null;
                toolCache.Clear();
            }
        }

        static string LoadVppFile(string path)
        {
            try
            {
                // Preserve the active project if deserialization fails. Once a new
                // project exists, shut down the old one so its threads cannot leak.
                var loaded = CogSerializer.LoadObjectFromFile(path);
                ReleaseLoadedVpp();
                vppObject = loaded;
                vppPath = path;
                toolCache.Clear();
                Traverse(vppObject, (obj, name) => { if (!toolCache.ContainsKey(name)) toolCache[name] = obj; return false; });

                // 给根对象注册 <ROOT> 别名，方便 AI 引用名字为空的顶层 ToolBlock
                if (vppObject != null && !toolCache.ContainsKey("<ROOT>"))
                {
                    toolCache["<ROOT>"] = vppObject;
                }

                return $"Loaded {Path.GetFileName(path)}. {toolCache.Count} tools found (root accessible as '<ROOT>').";
            }
            catch (Exception ex) { return $"Error: {ex.Message}"; }
        }

        // 用于 vpp_list_tools 显示原始名（可能为空）
        static string TryGetOriginalName(object obj)
        {
            try
            {
                if (obj is ICogTool ct) return ct.Name ?? "";
                if (obj is CogJob cj) return cj.Name ?? "";
                var p = obj.GetType().GetProperty("Name");
                if (p != null) return p.GetValue(obj)?.ToString() ?? "";
            }
            catch { }
            return "";
        }

        // 错误消息附带当前可用工具列表，让 AI 不用试错
        static string ToolListHint()
        {
            if (toolCache.Count == 0) return " (no tools loaded - call vpp_load_file first)";
            var keys = toolCache.Keys.Take(12).Select(k => $"'{k}'");
            string more = toolCache.Count > 12 ? $", +{toolCache.Count - 12} more" : "";
            return $" Available tools: [{string.Join(", ", keys)}{more}]";
        }

        static bool Traverse(object obj, Func<object, string, bool> action)
        {
            if (obj == null) return false;
            string name = "Unnamed";
            try
            {
                if (obj is ICogTool ct) name = ct.Name;
                else if (obj is CogJob cj) name = cj.Name;
                else { var p = obj.GetType().GetProperty("Name"); if (p != null) name = p.GetValue(obj)?.ToString() ?? "Unnamed"; }
            }
            catch { }

            // 空名兜底：用类型名（如 <CogToolBlock>），重名时加序号
            if (string.IsNullOrWhiteSpace(name) || name == "Unnamed")
            {
                string baseName = $"<{obj.GetType().Name}>";
                name = baseName;
                int suffix = 1;
                while (toolCache.ContainsKey(name) && !ReferenceEquals(toolCache[name], obj))
                {
                    name = $"{baseName}_{suffix++}";
                }
            }

            if (action(obj, name)) return true;

            if (obj is CogJobManager m) for (int i = 0; i < m.JobCount; i++) Traverse(m.Job(i), action);
            else if (obj is CogJob j) Traverse(j.VisionTool, action);
            else if (obj is CogToolGroup g && g.Tools != null) foreach (ICogTool t in g.Tools) Traverse(t, action);
            else if (obj is CogToolBlock b && b.Tools != null) foreach (ICogTool t in b.Tools) Traverse(t, action);
            else if (obj is IEnumerable en && !(obj is string)) foreach (var item in en) if (item is ICogTool || item is CogJob) Traverse(item, action);
            return false;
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
                msg = $"Injected into Script.Source and saved, but COMPILATION FAILED:\n{compilationErrors}";
                return false;
            }
            else
            {
                msg = "Success & Saved. Injected into Script.Source and compiled into active assembly with no errors.";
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
            try { CogSerializer.SaveObjectToFile(vppObject, vppPath); } catch { }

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

        static object FindToolByName(string name) => (name != null && toolCache.TryGetValue(name, out object t)) ? t : null;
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
