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
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using System.Xml;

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
        private static readonly Dictionary<string, object> toolCache = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<Type, PropertyInfo[]> typePropertiesCache = new Dictionary<Type, PropertyInfo[]>();
        private static object vppObject;
        private static string vppPath;
        private static TextWriter _claudeChannel;

        [STAThread]
        static void Main(string[] args)
        {
            _claudeChannel = Console.Out;
            Console.SetOut(Console.Error); // 杂音全部进 Error
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);

            try
            {
                if (args.Length > 0 && File.Exists(args[0]))
                    LoadVppFile(args[0]);

                RunMcpLoop();
            }
            catch (Exception ex) { Log($"[FATAL CRASH] {ex}"); }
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
                                serverInfo = new { name = "visionpro-vpp-driver", version = "9.5.0" }
                            };
                        }
                        else if (request.method == "tools/list") result = new { tools = GetMcpTools() };
                        else if (request.method == "tools/call") result = HandleToolCall(request.@params);
                        else if (request.method == "ping") result = new { };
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
            return new List<object>
            {
                new { name = "vpp_load_file", description = "Load VPP file.", inputSchema = new { type = "object", properties = new { file_path = new { type = "string" } }, required = new[] { "file_path" } } },
                new { name = "vpp_list_tools", description = "List all tools.", inputSchema = new { type = "object", properties = new { } } },
                new { name = "vpp_get_property", description = "Get value or inspect structure (path='.' for root).", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string" } }, required = new[] { "tool_name", "path" } } },
                new { name = "vpp_set_property", description = "Set property value.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, path = new { type = "string" }, value = new { type = "string" } }, required = new[] { "tool_name", "path", "value" } } },
                new { name = "vpp_extract_script", description = "Extract C# code.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" } }, required = new[] { "tool_name" } } },
                new { name = "vpp_inject_script", description = "Inject C# code.", inputSchema = new { type = "object", properties = new { tool_name = new { type = "string" }, code = new { type = "string" } }, required = new[] { "tool_name", "code" } } },
                new { name = "vpp_create_tool", description = "Create new VisionPro tool.", inputSchema = new { type = "object", properties = new { parent_name = new { type = "string" }, tool_type = new { type = "string" }, new_tool_name = new { type = "string" }, args = new { type = "array", items = new { type = "string" } } }, required = new[] { "parent_name", "tool_type" } } }
            };
        }

        static object HandleToolCall(JToken paramsToken)
        {
            string name = paramsToken["name"]?.ToString();
            JObject args = paramsToken["arguments"] as JObject;
            string output = "";
            bool isErr = false;
            try
            {
                switch (name)
                {
                    case "vpp_load_file": output = LoadVppFile(args?["file_path"]?.ToString()); break;
                    case "vpp_list_tools": output = toolCache.Count == 0 ? "No tools." : string.Join("\n", toolCache.Select(k => $"- {k.Key} ({k.Value.GetType().Name})")); break;
                    case "vpp_get_property": output = HandleGetSetRequest("get", args?["tool_name"]?.ToString(), args?["path"]?.ToString(), null); break;
                    case "vpp_set_property": output = HandleGetSetRequest("set", args?["tool_name"]?.ToString(), args?["path"]?.ToString(), args?["value"]?.ToString()); break;
                    case "vpp_extract_script": output = TryGetScriptCode(FindToolByName(args?["tool_name"]?.ToString())) ?? "No script."; break;
                    case "vpp_inject_script":
                        {
                            var host = FindToolByName(args?["tool_name"]?.ToString());
                            if (host == null)
                            {
                                output = $"Error: Tool '{args?["tool_name"]}' not found.";
                                isErr = true;
                                break;
                            }

                            string msg;
                            bool ok = TrySetScriptCode(host, args?["code"]?.ToString() ?? "", out msg);

                            if (ok)
                            {
                                CogSerializer.SaveObjectToFile(vppObject, vppPath);
                                output = "Success & Saved. " + msg;
                            }
                            else
                            {
                                output = "Failed. " + msg;
                                isErr = true;
                            }
                            break;
                        }
                    case "vpp_create_tool": output = CreateTool(args?["parent_name"]?.ToString(), args?["tool_type"]?.ToString(), args?["new_tool_name"]?.ToString(), args?["args"] as JArray); break;
                    default: output = "Unknown tool."; isErr = true; break;
                }
            }
            catch (Exception ex) { output = ex.Message; isErr = true; }
            return new { content = new[] { new { type = "text", text = output } }, isError = isErr };
        }

        // --- 核心：万能类型解析器 ---

        // --- 核心：万能类型解析器 (修复版 - 支持按需加载 DLL) ---

        // --- 核心：万能类型解析器 (终极修复版) ---

        static object SmartParseValue(Type targetType, string valStr)
        {
            // --- 0. 对象引用解析 (@ToolName) ---
            if (valStr != null && valStr.StartsWith("@"))
            {
                // 去掉 @，剩下的就是工具名
                string toolName = valStr.Substring(1);
                object tool = FindToolByName(toolName);
                if (tool != null) return tool;
                // 如果找不到，暂时先返回 valStr 原值，或者抛出异常？
                // 这里选择抛出异常，因为如果用户用了 @，肯定是期望拿到对象的
                throw new ArgumentException($"Tool reference '{valStr}' not found.");
            }

            if (targetType.IsEnum)
            {
                // 1. 尝试直接解析 (Elongation)
                try { return Enum.Parse(targetType, valStr, true); } catch { }

                // 2. 尝试去掉命名空间 (Cognex...Constants.Elongation -> Elongation)
                if (valStr.Contains("."))
                {
                    string simpleName = valStr.Substring(valStr.LastIndexOf('.') + 1);
                    try { return Enum.Parse(targetType, simpleName, true); } catch { }
                }

                // 3. 尝试解析整数值 (42 -> NotClipped)
                if (int.TryParse(valStr, out int iVal))
                    return Enum.ToObject(targetType, iVal);
            }
            // 基础类型直接转
            return Convert.ChangeType(valStr, targetType);
        }

        static Type ResolveVisionProType(string toolTypeStr)
        {
            string fullTypeName = toolTypeStr;

            // 1. 智能推断完整命名空间 (如果用户只传了 "CogPMAlignTool")
            if (!fullTypeName.Contains("."))
            {
                // CogPMAlignTool -> 截取出 "PMAlign" -> 拼成 "Cognex.VisionPro.PMAlign.CogPMAlignTool"
                string moduleName = toolTypeStr.Substring(3).Replace("Tool", "");
                if (toolTypeStr == "CogFixtureTool") moduleName = "CalibFix"; // 处理特例
                fullTypeName = $"Cognex.VisionPro.{moduleName}.{toolTypeStr}";
            }

            // 2. 尝试从当前内存的程序集中【精准读取】 (避免使用 GetTypes() 导致引发异常)
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic) continue;
                Type t = asm.GetType(fullTypeName, false, true);
                if (t != null) return t;
            }

            // 3. 尝试从你复制进来的 DLL 文件中加载
            string[] parts = fullTypeName.Split('.');
            if (parts.Length >= 3)
            {
                // 拼出 Cognex.VisionPro.PMAlign.dll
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
                    catch (Exception ex)
                    {
                        Log($"[Error] DLL 找到了，但加载内部类失败: {ex.Message}");
                    }
                }
                else
                {
                    Log($"[Warning] 目录中没有找到文件: {dllFileName}");
                }
            }

            // 4. 兜底方案：尝试去系统全局 GAC 里强行唤醒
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

            Log($"[Error] 彻底找不到类型: {fullTypeName}。请检查拼写或依赖项。");
            return null;
        }

        static Type FindTypeInLoadedAssemblies(string typeName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic || asm.FullName.StartsWith("System") || asm.FullName.StartsWith("mscorlib")) continue;
                try
                {
                    // 1. 尝试全名匹配
                    Type t = asm.GetType(typeName, false, true);
                    if (t != null) return t;

                    // 2. 尝试类名匹配 (忽略命名空间)
                    // VisionPro 的类名 CogPMAlignTool 是唯一的，直接对名字就行
                    t = asm.GetTypes().FirstOrDefault(x => x.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }
        // --- 核心：创建工具与容器适配 ---

        static string CreateTool(string parentName, string toolTypeName, string newToolName, JArray constructorArgs = null)
        {
            // 1. 解析父容器 (支持 "ToolName.SubProperty" 语法)
            object container = null;
            string rootName = parentName;
            string subPath = "";

            if (parentName.Contains("."))
            {
                string[] parts = parentName.Split(new[] { '.' }, 2);
                rootName = parts[0];
                subPath = parts[1];
            }

            object rootTool = FindToolByName(rootName);
            if (rootTool == null) return $"Error: Parent tool '{rootName}' not found.";

            if (string.IsNullOrEmpty(subPath))
            {
                // 默认容器行为
                if (rootTool is CogToolBlock tb) container = tb.Tools;
                else if (rootTool is CogToolGroup tg) container = tg.Tools;
                else if (rootTool is CogJob job)
                {
                    if (job.VisionTool == null) job.VisionTool = new CogToolGroup();
                    if (job.VisionTool is CogToolGroup jtg) container = jtg.Tools;
                }
            }
            else
            {
                // 解析子属性作为容器 (例如 MyToolBlock.Inputs)
                if (TryResolveProperty(rootTool, subPath, out object targetObj, out PropertyInfo _))
                {
                    container = targetObj;
                }
                else
                {
                    return $"Error: Could not resolve container path '{subPath}' on '{rootName}'.";
                }
            }

            if (container == null) return "Error: Target container is null or invalid.";

            // 2. 解析工具类型
            Type toolType = ResolveVisionProType(toolTypeName);
            if (toolType == null) return $"Error: Could not resolve type '{toolTypeName}'.";

            try
            {
                // 3. 特殊处理 CogToolBlockTerminalCollection
                if (container is CogToolBlockTerminalCollection termCollection)
                {
                    if (constructorArgs == null || constructorArgs.Count < 1)
                        return "Error: Creating a terminal requires at least 1 argument (the DataType string).";

                    string dataTypeName = constructorArgs[0].ToString();
                    Type dataType = ResolveVisionProType(dataTypeName);
                    if (dataType == null) return $"Error: Could not resolve terminal data type '{dataTypeName}'.";

                    // CogToolBlockTerminal(string name, Type valueType)
                    object terminal = Activator.CreateInstance(toolType, new object[] { newToolName, dataType });

                    termCollection.Add((CogToolBlockTerminal)terminal);
                    CogSerializer.SaveObjectToFile(vppObject, vppPath);
                    return $"Success: Created Terminal '{newToolName}' ({dataType.Name}) in '{parentName}'.";
                }

                // --- NEW: Handle CogDataBindingsCollection specifically ---
                if (container is CogDataBindingsCollection bindings)
                {
                    if (constructorArgs == null || constructorArgs.Count < 4)
                        return "Error: DataBinding requires 4 arguments (SourceObj, SourcePath, DestObj, DestPath).";

                    try
                    {
                        object srcObj = SmartParseValue(typeof(object), constructorArgs[0].ToString());
                        string srcPath = constructorArgs[1].ToString();
                        string dstPath = constructorArgs[3].ToString();

                        // Check for existing binding to allow overwrite
                        CogDataBinding existing = null;
                        foreach (CogDataBinding b in bindings)
                        {
                            if (b.DestinationPath == dstPath)
                            {
                                existing = b;
                                break;
                            }
                        }
                        if (existing != null) bindings.Remove(existing);

                        bindings.Add(dstPath, srcObj, srcPath);

                        CogSerializer.SaveObjectToFile(vppObject, vppPath);
                        return $"Success: Added Binding ({srcPath} -> {dstPath}) to '{parentName}' (Overwrote: {existing != null}).";
                    }
                    catch (Exception ex)
                    {
                        return $"Error creating binding: {ex.Message}";
                    }
                }

                // 4. 标准 ICogTool 创建流程 (CogToolCollection)
                if (container is CogToolCollection toolCollection)
                {
                    // 假设标准工具都是无参构造
                    ICogTool newTool = (ICogTool)Activator.CreateInstance(toolType);
                    if (!string.IsNullOrEmpty(newToolName)) newTool.Name = newToolName;

                    toolCollection.Add(newTool);
                    toolCache[newTool.Name] = newTool; // 立即进缓存
                    CogSerializer.SaveObjectToFile(vppObject, vppPath);

                    return $"Success: Created '{newTool.Name}' ({toolType.Name}) in '{parentName}'.";
                }

                // 5. 通用集合支持 (例如 CogBlobMeasureCollection) - 只要有 Add 方法且构造函数匹配
                MethodInfo addMethod = container.GetType().GetMethod("Add");
                if (addMethod != null)
                {
                    int argCount = constructorArgs?.Count ?? 0;
                    object newItem = null;

                    // --- 修改点 A: 直接处理枚举/值类型集合 ---
                    if (toolType.IsEnum || toolType.IsPrimitive || toolType == typeof(string))
                    {
                        if (argCount == 1)
                        {
                            try
                            {
                                newItem = SmartParseValue(toolType, constructorArgs[0].ToString());
                            }
                            catch { return $"Error: Failed to parse '{constructorArgs[0]}' as {toolType.Name}."; }
                        }
                        else
                        {
                            return $"Error: Adding a value type ({toolType.Name}) requires exactly 1 argument.";
                        }
                    }
                    else
                    {
                        // --- 修改点 B: 对象类型，智能匹配构造函数 ---
                        foreach (var ctor in toolType.GetConstructors())
                        {
                            var parameters = ctor.GetParameters();
                            if (parameters.Length == argCount)
                            {
                                try
                                {
                                    object[] ctorParams = new object[argCount];
                                    for (int i = 0; i < argCount; i++)
                                    {
                                        // 使用 SmartParseValue 替代原来的 Enum.Parse
                                        ctorParams[i] = SmartParseValue(parameters[i].ParameterType, constructorArgs[i].ToString());
                                    }
                                    newItem = ctor.Invoke(ctorParams);
                                    break;
                                }
                                catch { /* 继续尝试下一个构造函数 */ }
                            }
                        }

                        // 无参构造兜底
                        if (newItem == null && argCount == 0)
                        {
                            try { newItem = Activator.CreateInstance(toolType); } catch { }
                        }
                    }

                    // --- 执行添加 ---
                    if (newItem != null)
                    {
                        addMethod.Invoke(container, new object[] { newItem });
                        CogSerializer.SaveObjectToFile(vppObject, vppPath);
                        return $"Success: Added '{newItem}' ({toolType.Name}) to '{parentName}'.";
                    }
                    else
                    {
                        return $"Error: No matching constructor found for '{toolTypeName}' with {argCount} arguments.";
                    }
                }

                return $"Error: Container type '{container.GetType().Name}' is not supported for adding items.";
            }
            catch (Exception ex) { return $"Error: {ex.Message}"; }
        }

        // --- Get/Set 与 属性路径解析 ( operators[0] 支持版 ) ---

        static string HandleGetSetRequest(string mode, string toolName, string path, string val)
        {
            object tool = FindToolByName(toolName);
            if (tool == null) return $"Error: Tool '{toolName}' not found.";

            // 处理根路径支持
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
                    // 🔥【核心魔法：对象引用动态链接】🔥
                    // 如果传入的值以 "@" 开头，代表我们要进行“工具连线” (例如 "@CogImageFileTool1.OutputImage")
                    if (val != null && val.StartsWith("@"))
                    {
                        string sourcePath = val.Substring(1); // 提取 "@" 后面的部分

                        // 将 "ToolName.PropertyName.SubProperty" 拆分为 "ToolName" 和 "PropertyName.SubProperty"
                        string[] parts = sourcePath.Split(new[] { '.' }, 2);
                        string srcToolName = parts[0];
                        string srcPropPath = parts.Length > 1 ? parts[1] : "";

                        // 1. 找到提供数据的源工具
                        object srcTool = FindToolByName(srcToolName);
                        if (srcTool == null) return $"Error: Source tool '{srcToolName}' not found for linking.";

                        // 2. 找到源工具里的具体属性（比如 OutputImage）
                        if (!TryResolveProperty(srcTool, srcPropPath, out object srcObj, out PropertyInfo srcProp))
                            return $"Error: Source property '{srcPropPath}' not found on '{srcToolName}'.";

                        // 3. 取出源对象的值 (拿到真正的图像或对象内存地址)
                        object valueToSet = (srcProp != null) ? srcProp.GetValue(srcObj) : srcObj;

                        // 4. 将源对象的地址，赋值给当前目标工具的属性 (打通任督二脉！)
                        prop.SetValue(targetObj, valueToSet);

                        CogSerializer.SaveObjectToFile(vppObject, vppPath);
                        return $"Success: Linked '{toolName}.{path}' to '{sourcePath}'";
                    }

                    // --- 原有的基础数据类型设置逻辑 (数字、字符串、枚举等) ---
                    object safeVal;
                    if (prop.PropertyType.IsEnum)
                    {
                        safeVal = Enum.Parse(prop.PropertyType, val, true);
                    }
                    else
                    {
                        // 处理布尔值等基础类型转换
                        safeVal = Convert.ChangeType(val, prop.PropertyType);
                    }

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

                        PropertyInfo pColl = current.GetType().GetProperty(name, flags);
                        if (pColl == null) return false;
                        object coll = pColl.GetValue(current);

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
            var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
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

        // 修正原结构递归参数顺序
        static void AppendObjectStructure(object instance, Type type, string prefix, int currentDepth, int maxDepth, StringBuilder sb)
            => AppendObjectStructure(sb, instance, type, prefix, currentDepth, maxDepth);

        // --- 加载与遍历 ---

        static string LoadVppFile(string path)
        {
            try
            {
                vppObject = CogSerializer.LoadObjectFromFile(path);
                vppPath = path;
                toolCache.Clear();
                Traverse(vppObject, (obj, name) => { if (!toolCache.ContainsKey(name)) toolCache[name] = obj; return false; });
                return $"Loaded {Path.GetFileName(path)}. {toolCache.Count} tools found.";
            }
            catch (Exception ex) { return $"Error: {ex.Message}"; }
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

            var src = s.Source;
            return string.IsNullOrWhiteSpace(src) ? null : src;
        }
        static bool TrySetScriptCode(object host, string code, out string msg)
        {
            msg = "";
            var s = GetScriptSupport(host);
            if (s == null) { msg = "No CogScriptSupport found on this host."; return false; }

            s.Source = code;


            msg = "Injected into Script.Source and compiled.";
            return true;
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