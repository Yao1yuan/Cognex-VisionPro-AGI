using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using VppDriver;

// Retrieval benchmark: does the expected Help ID appear in the top 3 API results?
// Usage: KbEval.exe <visionpro_all.db> [kb_eval.json]
// Strategies
//   raw:de/en/zh  kb_search with the engineer's own words (no translation by the agent)
//   query         kb_search with English keywords, no scope (how agents search today)
//   query+ns      the same keywords scoped to the selected tool's namespace
//   members       kb_members along the case's type path; each next type must appear in a
//                 member signature of the previous one, and the target in the last list
static class Program
{
    const int TopK = 3;

    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length < 1) { Console.Error.WriteLine("Usage: KbEval <visionpro_all.db> [kb_eval.json]"); return 2; }
        Environment.SetEnvironmentVariable("VPRO_KB_DB", Path.GetFullPath(args[0]));
        SQLitePCL.Batteries_V2.Init();
        string file = args.Length > 1 ? args[1] : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "kb_eval.json");
        var cases = (JArray)JObject.Parse(File.ReadAllText(file))["cases"];

        string[] strategies = { "raw:de", "raw:en", "raw:zh", "query", "query+ns", "members", "mem+pick", "agent" };
        var hits = strategies.ToDictionary(s => s, s => 0);
        Console.WriteLine($"{"case",-22} {"de",3} {"en",3} {"zh",3} {"q",3} {"q+ns",4} {"mem",4} {"pick",4}  first miss");
        foreach (JObject c in cases)
        {
            var expect = new HashSet<string>(c["expect"].Values<string>(), StringComparer.Ordinal);
            string context = (string)c["context"];
            string ns = context.Substring(0, context.LastIndexOf('.'));
            var row = new Dictionary<string, bool>();
            foreach (var lang in new[] { "de", "en", "zh" })
                row["raw:" + lang] = Hit(KnowledgeBase.Search((string)c["ask"][lang], TopK, "api"), expect);
            row["query"] = Hit(KnowledgeBase.Search((string)c["query"], TopK, "api"), expect);
            row["query+ns"] = Hit(KnowledgeBase.Search((string)c["query"], TopK, "api", ns), expect);
            string why;
            row["members"] = Walk(c["path"].Values<string>().ToList(), expect, (string)c["query"], out why, out bool picked);
            row["mem+pick"] = picked;
            row["agent"] = row["query+ns"] || row["mem+pick"];
            foreach (var s in strategies) if (row[s]) hits[s]++;
            string Mark(string s) => row[s] ? "✓" : "·";
            Console.WriteLine($"{(string)c["id"],-22} {Mark("raw:de"),3} {Mark("raw:en"),3} {Mark("raw:zh"),3} {Mark("query"),3} {Mark("query+ns"),4} {Mark("members"),4} {Mark("mem+pick"),4}  {why}");
        }
        Console.WriteLine();
        Console.WriteLine($"hit@{TopK} over {cases.Count} cases:");
        foreach (var s in strategies)
            Console.WriteLine($"  {s,-9} {hits[s],3}/{cases.Count}  ({100.0 * hits[s] / cases.Count:F0}%)");
        return 0;
    }

    static bool Hit(JArray results, HashSet<string> expect) =>
        results.Any(r => r["help_id"] != null && expect.Contains((string)r["help_id"]));

    static bool Walk(List<string> path, HashSet<string> expect, string query, out string why, out bool picked)
    {
        why = "";
        picked = false;
        for (int i = 0; i < path.Count; i++)
        {
            var listing = JObject.FromObject(KnowledgeBase.Members(path[i], null));
            if ((string)listing["status"] != "ok") { why = $"kb_members {path[i]}: {listing["status"]}"; return false; }
            var members = (JArray)listing["members"];
            if (i + 1 < path.Count)
            {
                string next = path[i + 1].Substring(path[i + 1].LastIndexOf('.') + 1);
                var word = new Regex(@"\b" + Regex.Escape(next) + @"\b");
                if (!members.Any(m => word.IsMatch((string)m["signature"] ?? "")))
                {
                    why = $"{next} not reachable from {path[i]}";
                    return false;
                }
            }
            else if (!members.Any(m => expect.Contains((string)m["help_id"])))
            {
                why = $"target not declared on {path[i]}";
                return false;
            }
            else
            {
                // Naive stand-in for the agent's choice: rank by query words found in the
                // camel-case-split name and the summary. Ties keep the listing order.
                var terms = Words(query);
                var ranked = members.Select((m, index) => new
                {
                    HelpId = (string)m["help_id"],
                    Score = Words(SplitCamel((string)m["name"]) + " " + (string)m["summary"]).Intersect(terms).Count(),
                    Index = index
                }).OrderByDescending(m => m.Score).ThenBy(m => m.Index).Take(TopK);
                picked = ranked.Any(m => m.Score > 0 && expect.Contains(m.HelpId));
                if (!picked) why = $"target not in top {TopK} of {members.Count} members on {path[i]}";
            }
        }
        return true;
    }

    static string SplitCamel(string s) => Regex.Replace(s ?? "", @"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");

    static HashSet<string> Words(string s) => new HashSet<string>(
        Regex.Matches((s ?? "").ToLowerInvariant(), @"[a-z0-9]+").Cast<Match>()
            .Select(m => m.Value.Length > 3 && m.Value.EndsWith("s") ? m.Value.Substring(0, m.Value.Length - 1) : m.Value)
            .Where(w => w.Length > 2 && !Stop.Contains(w)));

    static readonly HashSet<string> Stop = new HashSet<string> { "the", "and", "for", "from", "with", "this", "that", "result", "tool" };
}
