import os
import json
import re
import sqlite3
import unicodedata
from contextlib import closing
from pathlib import Path
from typing import Any, Dict, List, Optional

from mcp.server.fastmcp import FastMCP

import sys

mcp = FastMCP("visionpro-kb")

# 自动获取可执行文件（或脚本）所在的目录，寻找同目录下的 visionpro_all.db
if getattr(sys, 'frozen', False):
    # 如果是用 PyInstaller 打包的 EXE，这就是 EXE 所在的绝对路径
    base_dir = os.path.dirname(sys.executable)
else:
    # 如果是直接运行 Python 脚本
    base_dir = os.path.dirname(os.path.abspath(__file__))

DEFAULT_DB_PATH = os.path.join(base_dir, "visionpro_all.db")
DB_PATH = os.environ.get("VPRO_KB_DB", DEFAULT_DB_PATH)
TERMS = json.loads(Path(__file__).with_name("search_terms.json").read_text(encoding="utf-8"))


def get_conn():
    conn = sqlite3.connect(Path(DB_PATH).resolve().as_uri() + "?mode=ro", uri=True)
    conn.row_factory = sqlite3.Row
    return conn


@mcp.tool()
def kb_search(query: str, limit: int = 8, doc_type: Optional[str] = None) -> List[Dict[str, Any]]:
    """
    Search the manual by German or English keywords (SQLite FTS5).

    doc_type: optional filter: 'walkthrough' or 'api'
    """
    if doc_type not in (None, "api", "walkthrough"):
        raise ValueError("doc_type must be api or walkthrough")
    if not 1 <= limit <= 100:
        raise ValueError("Use a limit from 1 to 100")
    terms = []
    for token in re.findall(r"\w+", unicodedata.normalize("NFC", query)):
        key = token.casefold().replace("ä", "ae").replace("ö", "oe").replace("ü", "ue")
        for term in TERMS.get(key, token).split():
            if term.casefold() not in terms:
                terms.append(term.casefold())
    if not terms:
        raise ValueError("Supply at least one search term")
    expressions = [f'"{term}"' for term in terms[:24]]

    sql = """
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
    WHERE chunks_fts MATCH ?
      AND (? IS NULL OR c.doc_type = ?)
    ORDER BY score, c.id
    LIMIT ?;
    """

    with closing(get_conn()) as conn:
        rows = conn.execute(sql, (" AND ".join(expressions), doc_type, doc_type, limit)).fetchall()
        if not rows and len(expressions) > 1:
            rows = conn.execute(sql, (" OR ".join(expressions), doc_type, doc_type, limit)).fetchall()

    return [{
        "id": r["id"],
        "doc_type": r["doc_type"],
        "score": float(r["score"]),
        "doc_title": r["doc_title"],
        "section_title": r["section_title"],
        "snippet": r["snippet"],
        "source_path": r["source_path"],
        "anchor": r["anchor"] or ""
    } for r in rows]


@mcp.tool()
def kb_resolve(symbol: str) -> Dict[str, Any]:
    """Resolve an exact Help ID, qualified symbol or Type.Member, never a walkthrough."""
    if not symbol.strip():
        raise ValueError("A non-empty API symbol is required.")
    with closing(get_conn()) as conn:
        if not conn.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='api_symbols'").fetchone():
            raise ValueError("Exact API index unavailable. Rebuild visionpro_all.db with --docs_dir.")
        matches = [dict(row) for row in conn.execute("""
            SELECT c.id, c.help_id, c.doc_title, c.source_path, c.anchor
            FROM api_symbols a JOIN chunks c ON c.id=a.chunk_id
            WHERE a.symbol=? AND c.doc_type='api' ORDER BY c.help_id, c.id
        """, (symbol.strip(),))]
    status = "not_found" if not matches else "exact" if len(matches) == 1 else "ambiguous"
    return {"status": status, "matches": matches}


@mcp.tool()
def kb_open(id: int) -> Dict[str, Any]:
    """Open a chunk by id."""
    sql = """
    SELECT *
    FROM chunks
    WHERE id = ?;
    """
    with closing(get_conn()) as conn:
        row = conn.execute(sql, (id,)).fetchone()

    if not row:
        raise KeyError(f"KB chunk {id} not found.")
    return dict(row)


if __name__ == "__main__":
    print("MCP server starting (stdio)...", file=sys.stderr)
    print("DB:", DB_PATH, file=sys.stderr)

    if not os.path.exists(DB_PATH):
        raise RuntimeError(f"DB not found: {DB_PATH}")

    with closing(get_conn()) as conn:
        cur = conn.cursor()
        cur.execute("SELECT COUNT(*) FROM chunks;")
        print("chunks count =", cur.fetchone()[0], file=sys.stderr)

    mcp.run()