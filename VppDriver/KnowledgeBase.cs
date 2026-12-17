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

        internal static JArray Search(string query, int limit, string docType)
        {
            if (!string.IsNullOrEmpty(docType) && docType != "api" && docType != "walkthrough")
                throw new ArgumentException("doc_type must be api or walkthrough.");
            if (limit < 1 || limit > 100) throw new ArgumentOutOfRangeException(nameof(limit), "Use a limit from 1 to 100.");
            var terms = Regex.Matches((query ?? "").Normalize(), @"[\p{L}\p{N}_]+").Cast<Match>()
                .SelectMany(m => Expand(m.Value).Split(' ')).Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(24).Select(t => "\"" + t + "\"").ToArray();
            if (terms.Length == 0) throw new ArgumentException("Supply at least one search term.");
            using (var conn = Connect())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT c.id, c.doc_type, c.doc_title, c.section_title, c.source_path,
                        c.anchor, bm25(chunks_fts) AS score, snippet(chunks_fts, 3, '[', ']', ' … ', 18) AS snippet
                    FROM chunks_fts JOIN chunks c ON c.id=chunks_fts.rowid
                    WHERE chunks_fts MATCH @query AND (@type IS NULL OR c.doc_type=@type)
                    ORDER BY score,c.id LIMIT @limit";
                cmd.Parameters.AddWithValue("@type", string.IsNullOrEmpty(docType) ? (object)DBNull.Value : docType);
                cmd.Parameters.AddWithValue("@limit", limit);
                var expression = cmd.Parameters.AddWithValue("@query", string.Join(" AND ", terms));
                var rows = ReadRows(cmd);
                if (rows.Count > 0 || terms.Length == 1) return rows;
                expression.Value = string.Join(" OR ", terms);
                return ReadRows(cmd);
            }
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
