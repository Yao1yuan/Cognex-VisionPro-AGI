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
    // Script extraction, injection, compilation checks and the Advanced script template.
    partial class Program
    {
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
    }
}
