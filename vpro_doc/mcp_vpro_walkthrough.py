import os
import sqlite3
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


def get_conn():
    conn = sqlite3.connect(DB_PATH)
    conn.row_factory = sqlite3.Row
    return conn


@mcp.tool()
def kb_search(query: str, limit: int = 8, doc_type: Optional[str] = None) -> List[Dict[str, Any]]:
    """
    Full-text search over KB chunks (SQLite FTS5).

    doc_type: optional filter: 'walkthrough' or 'api'
    """
    if not query or not query.strip():
        return []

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
    ORDER BY score
    LIMIT ?;
    """

    with get_conn() as conn:
        rows = conn.execute(sql, (query, doc_type, doc_type, limit)).fetchall()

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
def kb_open(id: int) -> Dict[str, Any]:
    """Open a chunk by id."""
    sql = """
    SELECT id, doc_type, doc_title, section_title, breadcrumbs, source_path, anchor, content
    FROM chunks
    WHERE id = ?;
    """
    with get_conn() as conn:
        row = conn.execute(sql, (id,)).fetchone()

    if not row:
        return {"error": f"chunk id not found: {id}"}

    return {
        "id": row["id"],
        "doc_type": row["doc_type"],
        "doc_title": row["doc_title"],
        "section_title": row["section_title"],
        "breadcrumbs": row["breadcrumbs"] or "",
        "source_path": row["source_path"],
        "anchor": row["anchor"] or "",
        "content": row["content"],
    }


if __name__ == "__main__":
    print("MCP server starting (stdio)...")
    print("DB:", DB_PATH)

    if not os.path.exists(DB_PATH):
        raise RuntimeError(f"DB not found: {DB_PATH}")

    with sqlite3.connect(DB_PATH) as conn:
        cur = conn.cursor()
        cur.execute("SELECT COUNT(*) FROM chunks;")
        print("chunks count =", cur.fetchone()[0])

    mcp.run()