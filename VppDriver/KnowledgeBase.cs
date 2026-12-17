using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VppDriver
{
    internal static class KnowledgeBase
    {
        private static readonly Lazy<Dictionary<string, string>> Aliases = new Lazy<Dictionary<string, string>>(() =>
        {
            using (var stream = typeof(KnowledgeBase).Assembly.GetManifestResourceStream("VppDriver.search_terms.json"))
            using (var reader = new StreamReader(stream ?? throw new InvalidDataException("Missing search terms.")))
                return JsonConvert.DeserializeObject<Dictionary<string, string>>(reader.ReadToEnd());
        });

        private static readonly Regex QualifiedName = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$");

        internal static string DbPath
        {
            get
            {
                var path = Environment.GetEnvironmentVariable("VPRO_KB_DB");
                return string.IsNullOrWhiteSpace(path) ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "visionpro_all.db") : path;
            }
        }

        private static SqliteConnection Connect()
        {
            var options = new SqliteConnectionStringBuilder { DataSource = DbPath, Mode = SqliteOpenMode.ReadOnly };
            var connection = new SqliteConnection(options.ToString());
            try
            {
                connection.Open();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private static bool HasTable(SqliteConnection connection, string name)
        {
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=@name";
                cmd.Parameters.AddWithValue("@name", name);
                return cmd.ExecuteScalar() != null;
            }
        }

        internal static string Version()
        {
            if (!File.Exists(DbPath)) return null;
            using (var conn = Connect())
            using (var cmd = conn.CreateCommand())
            {
                if (!HasTable(conn, "kb_meta")) return null;
                cmd.CommandText = "SELECT value FROM kb_meta WHERE key='documentation_version'";
                return (string)cmd.ExecuteScalar();
            }
        }

        private static JArray ReadRows(SqliteCommand command)
        {
            var rows = new JArray();
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var row = new JObject();
                    for (int i = 0; i < reader.FieldCount; i++)
                        row[reader.GetName(i)] = reader.IsDBNull(i) ? null : JToken.FromObject(reader.GetValue(i));
                    rows.Add(row);
                }
            }
            return rows;
        }

        internal static object Resolve(string symbol)
        {
            if (string.IsNullOrWhiteSpace(symbol)) throw new ArgumentException("A non-empty API symbol is required.");
            using (var conn = Connect())
            using (var cmd = conn.CreateCommand())
            {
                if (!HasTable(conn, "api_symbols"))
                    throw new InvalidDataException("Exact API index unavailable. Rebuild visionpro_all.db with --docs_dir.");
                cmd.CommandText = @"SELECT c.id, c.help_id, c.doc_title, c.source_path, c.anchor
                    FROM api_symbols a JOIN chunks c ON c.id=a.chunk_id
                    WHERE a.symbol=@symbol AND c.doc_type='api' ORDER BY c.help_id, c.id";
                cmd.Parameters.AddWithValue("@symbol", symbol.Trim());
                var matches = ReadRows(cmd);
                return new { status = matches.Count == 0 ? "not_found" : matches.Count == 1 ? "exact" : "ambiguous", matches };
            }
        }

        private static string Expand(string term)
        {
            var key = term.Normalize().ToLowerInvariant().Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("ß", "ss");
            return Aliases.Value.TryGetValue(key, out string alias) ? alias : term;
        }

        internal static JArray Search(string query, int limit, string docType, string ns = null)
        {
            if (!string.IsNullOrEmpty(docType) && docType != "api" && docType != "walkthrough")
                throw new ArgumentException("doc_type must be api or walkthrough.");
            if (limit < 1 || limit > 100) throw new ArgumentOutOfRangeException(nameof(limit), "Use a limit from 1 to 100.");
            ns = string.IsNullOrWhiteSpace(ns) ? null : ns.Trim();
            if (ns != null && !QualifiedName.IsMatch(ns))
                throw new ArgumentException("namespace must be a dotted .NET name such as Cognex.VisionPro.Blob.");
            var terms = Regex.Matches((query ?? "").Normalize(), @"[\p{L}\p{N}_]+").Cast<Match>()
                .SelectMany(m => Expand(m.Value).Split(' ')).Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(24).Select(t => "\"" + t + "\"").ToArray();
            if (terms.Length == 0) throw new ArgumentException("Supply at least one search term.");
            using (var conn = Connect())
            using (var cmd = conn.CreateCommand())
            {
                // The namespace scope applies to API pages only; walkthroughs have no namespace.
                cmd.CommandText = @"SELECT c.id, c.doc_type, c.doc_title, c.section_title, c.help_id, c.source_path,
                        c.anchor, bm25(chunks_fts) AS score, snippet(chunks_fts, 3, '[', ']', ' … ', 18) AS snippet
                    FROM chunks_fts JOIN chunks c ON c.id=chunks_fts.rowid
                    WHERE chunks_fts MATCH @query AND (@type IS NULL OR c.doc_type=@type)
                      AND (@ns IS NULL OR c.doc_type<>'api' OR substr(c.help_id, 3, length(@ns) + 1) = @ns || '.')
                    ORDER BY score,c.id LIMIT @limit";
                cmd.Parameters.AddWithValue("@type", string.IsNullOrEmpty(docType) ? (object)DBNull.Value : docType);
                cmd.Parameters.AddWithValue("@ns", (object)ns ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@limit", limit);
                var expression = cmd.Parameters.AddWithValue("@query", string.Join(" AND ", terms));
                var rows = ReadRows(cmd);
                if (rows.Count > 0 || terms.Length == 1) return rows;
                expression.Value = string.Join(" OR ", terms);
                return ReadRows(cmd);
            }
        }

        private static readonly Dictionary<char, string> MemberKinds = new Dictionary<char, string>
        {
            ['P'] = "property", ['M'] = "method", ['F'] = "field", ['E'] = "event", ['T'] = "type"
        };

        /// <summary>
        /// Lists the members a type declares, from the API index's Help IDs, so an agent can walk
        /// from a tool to its parameters (CogBlobTool → RunParams → CogBlob → RunTimeMeasures → …)
        /// instead of guessing keywords. Inherited members are documented on the base type.
        /// </summary>
        internal static object Members(string type, string kind)
        {
            string name = (type ?? "").Trim();
            if (name.StartsWith("T:", StringComparison.Ordinal)) name = name.Substring(2);
            if (!QualifiedName.IsMatch(name))
                throw new ArgumentException("type must be a .NET type name such as CogBlobMeasure or Cognex.VisionPro.Blob.CogBlobMeasure.");
            char? only = null;
            if (!string.IsNullOrEmpty(kind))
            {
                var match = MemberKinds.FirstOrDefault(k => k.Value == kind);
                if (match.Value == null) throw new ArgumentException("kind must be property, method, field, event or type.");
                only = match.Key;
            }
            using (var conn = Connect())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT substr(help_id, 3) AS full_name, min(id) AS id FROM chunks
                    WHERE doc_type='api' AND substr(help_id, 1, 2)='T:'
                      AND (substr(help_id, 3)=@name OR substr(help_id, -length(@name) - 1)='.' || @name)
                    GROUP BY help_id ORDER BY help_id";
                cmd.Parameters.AddWithValue("@name", name);
                var types = ReadRows(cmd);
                if (types.Count == 0) return new { status = "not_found", type = name };
                var exact = types.Where(t => (string)t["full_name"] == name).ToList();
                if (types.Count > 1 && exact.Count != 1)
                    return new { status = "ambiguous", candidates = types.Select(t => (string)t["full_name"]) };
                string full = (string)(exact.Count == 1 ? exact[0] : types[0])["full_name"];

                cmd.Parameters.Clear();
                cmd.CommandText = @"SELECT c.id, c.help_id, c.content FROM chunks c
                    JOIN (SELECT help_id, min(id) AS id FROM chunks WHERE doc_type='api'
                          AND (help_id='T:' || @full OR substr(help_id, 3, length(@full) + 1)=@full || '.')
                          GROUP BY help_id) f ON f.id=c.id
                    ORDER BY c.help_id";
                cmd.Parameters.AddWithValue("@full", full);
                var rows = ReadRows(cmd);
                JObject header = null;
                var members = new JArray();
                int omitted = 0;
                foreach (var row in rows)
                {
                    string helpId = (string)row["help_id"];
                    string content = (string)row["content"];
                    if (helpId == "T:" + full)
                    {
                        header = new JObject { ["id"] = row["id"], ["declaration"] = Syntax(content), ["summary"] = Summary(content) };
                        continue;
                    }
                    string rest = helpId.Substring(2 + full.Length + 1);
                    string member = rest.Split('(')[0];
                    // Skip members of nested types and explicit interface implementations.
                    if (member.IndexOf('.') >= 0 || (member.IndexOf('#') >= 0 && member != "#ctor")) continue;
                    if (only != null && helpId[0] != only) continue;
                    string signature = Syntax(content);
                    // Serialization, disposal and change-notification plumbing is the same on every
                    // VisionPro type and only costs the agent context.
                    if (IsInfrastructure(helpId[0], member, signature))
                    {
                        omitted++;
                        continue;
                    }
                    members.Add(new JObject
                    {
                        ["id"] = row["id"],
                        ["name"] = member == "#ctor" ? ShortName(full) : member,
                        ["help_id"] = helpId,
                        ["signature"] = signature?.StartsWith("public ", StringComparison.Ordinal) == true ? signature.Substring(7) : signature,
                        ["summary"] = Summary(content)
                    });
                }
                return new
                {
                    status = "ok", type = full, @namespace = full.Substring(0, Math.Max(0, full.LastIndexOf('.'))),
                    declaration = header?["declaration"], summary = header?["summary"], id = header?["id"],
                    members = new JArray(members.OrderBy(m => KindOrder.IndexOf(((string)m["help_id"])[0]))
                        .ThenBy(m => (string)m["name"], StringComparer.Ordinal).ThenBy(m => (string)m["help_id"], StringComparer.Ordinal)),
                    omitted_infrastructure = omitted,
                    note = "Declared members only; help_id prefix P: property, M: method, E: event, F: field, T: nested type. Follow the base type in the declaration for inherited members. Open a member with kb_open."
                };
            }
        }

        private const string KindOrder = "PMEFT";

        private static readonly HashSet<string> Infrastructure = new HashSet<string>(StringComparer.Ordinal)
        {
            "Dispose", "Finalize", "Clone", "GetObjectData", "OnDeserialization", "SuspendChangedEvent",
            "ResumeAndRaiseChangedEvent", "ChangedEventSuspended", "HasChanged", "Changed", "IsSynchronized", "SyncRoot"
        };

        // Sf* fields are VisionPro change-event state flags, not settings.
        private static bool IsInfrastructure(char kind, string member, string signature) =>
            Infrastructure.Contains(member) || (kind == 'F' && member.StartsWith("Sf", StringComparison.Ordinal))
            || (member == "#ctor" && signature != null && signature.Contains("SerializationInfo"));

        private static string ShortName(string full) => full.Substring(full.LastIndexOf('.') + 1);

        // First C# declaration under "## Syntax (C#)", without attributes, whitespace collapsed.
        private static string Syntax(string content)
        {
            int start = content.IndexOf("## Syntax (C#)", StringComparison.Ordinal);
            if (start < 0) return null;
            var lines = content.Substring(start).Split('\n').Skip(1)
                .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("[", StringComparison.Ordinal))
                .TakeWhile(l => !l.StartsWith("##", StringComparison.Ordinal));
            string text = Regex.Replace(string.Join(" ", lines), @"\s+", " ").Replace("( ", "(").Replace(" )", ")");
            return text.Length > 220 ? text.Substring(0, 220) + "…" : text;
        }

        private static string Summary(string content)
        {
            var m = Regex.Match(content, @"^Summary:\s*(.*?)(?=^\w[\w ]*:|^#|\z)", RegexOptions.Multiline | RegexOptions.Singleline);
            if (!m.Success) return null;
            string text = Regex.Replace(m.Groups[1].Value, @"\s+", " ").Trim();
            return text.Length > 160 ? text.Substring(0, 160) + "…" : text;
        }

        internal static JObject Open(int id)
        {
            using (var conn = Connect())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM chunks WHERE id=@id";
                cmd.Parameters.AddWithValue("@id", id);
                return (JObject)ReadRows(cmd).First ?? throw new KeyNotFoundException($"KB chunk {id} not found.");
            }
        }
    }
}
