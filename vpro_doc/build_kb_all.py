import sqlite3
import argparse
from pathlib import Path
from bs4 import BeautifulSoup, NavigableString, Tag
import sys
import re

# -----------------------------
# DB
# -----------------------------
def init_db(db_path: Path):
    """Initializes the database, creating the chunks table and FTS5 virtual table."""
    db_path.parent.mkdir(parents=True, exist_ok=True)

    with sqlite3.connect(db_path) as conn:
        cur = conn.cursor()

        cur.execute("DROP TABLE IF EXISTS chunks")
        cur.execute("DROP TABLE IF EXISTS chunks_fts")

        cur.execute("""
        CREATE TABLE chunks (
            id INTEGER PRIMARY KEY,
            doc_type TEXT NOT NULL,              -- 'walkthrough' | 'api'
            doc_title TEXT NOT NULL,
            section_title TEXT,
            breadcrumbs TEXT,
            source_path TEXT NOT NULL,
            anchor TEXT,
            content TEXT NOT NULL
        )
        """)

        # External content FTS table
        cur.execute("""
        CREATE VIRTUAL TABLE chunks_fts USING fts5(
            doc_type,
            doc_title,
            section_title,
            content,
            content='chunks',
            content_rowid='id'
        )
        """)

        # Triggers for sync
        cur.execute("""
        CREATE TRIGGER chunks_ai AFTER INSERT ON chunks BEGIN
          INSERT INTO chunks_fts(rowid, doc_type, doc_title, section_title, content)
          VALUES (new.id, new.doc_type, new.doc_title, new.section_title, new.content);
        END;
        """)

        cur.execute("""
        CREATE TRIGGER chunks_ad AFTER DELETE ON chunks BEGIN
          INSERT INTO chunks_fts(chunks_fts, rowid, doc_type, doc_title, section_title, content)
          VALUES('delete', old.id, old.doc_type, old.doc_title, old.section_title, old.content);
        END;
        """)

        cur.execute("""
        CREATE TRIGGER chunks_au AFTER UPDATE ON chunks BEGIN
          INSERT INTO chunks_fts(chunks_fts, rowid, doc_type, doc_title, section_title, content)
          VALUES('delete', old.id, old.doc_type, old.doc_title, old.section_title, old.content);
          INSERT INTO chunks_fts(rowid, doc_type, doc_title, section_title, content)
          VALUES (new.id, new.doc_type, new.doc_title, new.section_title, new.content);
        END;
        """)

        conn.commit()


# -----------------------------
# Walkthrough cleaning helpers
# -----------------------------
NOISE_KEYS = [
    "Copyright", "All Rights Reserved", "Documentation built", "Send Feedback"
]

TOC_KEY = "This topic contains the following sections"


def remove_scripts_styles(container: Tag):
    for sel in ["script", "style", "noscript"]:
        for t in container.select(sel):
            t.decompose()


def remove_footer_noise(container: Tag):
    for t in list(container.find_all(["p", "div", "span", "td"])):
        txt = t.get_text(" ", strip=True)
        if txt and any(k in txt for k in NOISE_KEYS):
            t.decompose()


def remove_walkthrough_toc(container: Tag):
    node = container.find(
        lambda t: isinstance(t, Tag) and t.get_text(" ", strip=True).startswith(TOC_KEY)
    )
    if not node:
        return

    to_delete = [node]
    sib = node.find_next_sibling()

    while sib:
        if isinstance(sib, Tag) and sib.find("div", class_="OH_regiontitle"):
            break

        text = sib.get_text(" ", strip=True) if isinstance(sib, Tag) else ""
        a_cnt = len(sib.find_all("a")) if isinstance(sib, Tag) else 0

        if a_cnt >= 3 and len(text) < 800:
            to_delete.append(sib)
            sib = sib.find_next_sibling()
            continue

        if a_cnt >= 8 and len(text) < 2000:
            to_delete.append(sib)
            sib = sib.find_next_sibling()
            continue

        break

    for t in to_delete:
        try:
            t.decompose()
        except Exception:
            pass


def should_drop_text_line(line: str) -> bool:
    if not line:
        return True
    if line.lower().startswith("image processing"):
        return True
    return False


TEXT_TAGS = {"p", "li", "pre", "code", "td", "th", "h4", "h5", "h6"}


def extract_text_blocks(element: Tag):
    blocks = []

    for img in element.find_all("img"):
        alt_text = (img.get("alt") or "").strip()
        if alt_text:
            blocks.append(f"[Image: {alt_text}]")

    for t in element.find_all(list(TEXT_TAGS), recursive=True):
        if t.find_parent("div", class_="OH_regiontitle"):
            continue
        txt = t.get_text(" ", strip=True)
        if txt and not should_drop_text_line(txt):
            blocks.append(txt)

    deduped = []
    prev = None
    for b in blocks:
        if b != prev:
            deduped.append(b)
        prev = b
    return deduped


def get_doc_title(soup: BeautifulSoup, file_path: Path) -> str:
    doc_title_tag = soup.select_one("table.TitleTable td.OH_tdTitleColumn")
    if doc_title_tag:
        t = doc_title_tag.get_text(" ", strip=True)
        if t:
            return t
    h1 = soup.find("h1")
    if h1:
        t = h1.get_text(" ", strip=True)
        if t:
            return t
    return file_path.stem


def find_main_body(soup: BeautifulSoup) -> Tag | None:
    main = soup.find("div", id="mainBody")
    if main:
        return main

    for cand in ["content", "main", "topicContent", "body"]:
        main = soup.find("div", id=cand)
        if main:
            return main
    return None


def parse_walkthrough_html(file_path: Path):
    """Return a list of chunks (walkthrough section chunks)."""
    try:
        with open(file_path, "r", encoding="utf-8", errors="ignore") as f:
            soup = BeautifulSoup(f, "html.parser")

        main_body = find_main_body(soup)
        if not main_body:
            return []

        remove_scripts_styles(main_body)
        remove_walkthrough_toc(main_body)
        remove_footer_noise(main_body)

        doc_title = get_doc_title(soup, file_path)

        chunks = []
        section_title = "Introduction"
        anchor = ""
        content_acc = []

        def flush_chunk():
            nonlocal content_acc, section_title, anchor
            body = "\n".join([x for x in content_acc if x.strip()]).strip()
            if not body:
                content_acc = []
                return

            header = f"# {doc_title}\n## {section_title}\nDocType: walkthrough\nSource: {file_path.name}{('#' + anchor) if anchor else ''}\n"
            content = header + "\n" + body

            chunks.append({
                "doc_type": "walkthrough",
                "doc_title": doc_title,
                "section_title": section_title,
                "breadcrumbs": "",
                "source_path": str(file_path.resolve()),
                "anchor": anchor,
                "content": content
            })
            content_acc = []

        for element in list(main_body.children):
            if isinstance(element, NavigableString):
                continue
            if not isinstance(element, Tag):
                continue

            header_div = element.find("div", class_="OH_regiontitle")
            if header_div:
                flush_chunk()
                section_title = header_div.get_text(" ", strip=True) or "Section"
                anchor = ""
                prev_a = element.find_previous_sibling("a")
                if prev_a and prev_a.has_attr("id"):
                    anchor = prev_a["id"]
                continue

            blocks = extract_text_blocks(element)
            if blocks:
                content_acc.extend(blocks)

        flush_chunk()
        return chunks

    except Exception as e:
        print(f"Error processing walkthrough {file_path}: {e}", file=sys.stderr)
        return []


# -----------------------------
# API reference parsing
# -----------------------------
def parse_api_reference_html(file_path: Path):
    """Return a single chunk for one API reference page (method/class/property/etc.), or None."""
    try:
        soup = BeautifulSoup(file_path.read_text(encoding="utf-8", errors="ignore"), "html.parser")

        footer = soup.find(id="OH_footer")
        if footer:
            footer.decompose()

        main = soup.find("div", id="mainBody")
        if not main:
            return None

        # title
        title_tag = soup.select_one("table.TitleTable td.OH_tdTitleColumn")
        title = title_tag.get_text(" ", strip=True) if title_tag else file_path.stem

        # summary
        summary_tag = main.select_one("div.summary")
        summary = summary_tag.get_text(" ", strip=True) if summary_tag else ""

        body_text = main.get_text("\n", strip=True)

        # namespace
        namespace = ""
        m = re.search(r"Namespace:\s*([A-Za-z0-9_.]+)", body_text)
        if m:
            namespace = m.group(1)

        # assembly + dll + version
        assembly_name = ""
        asm_span = main.select_one('span[sdata="assembly"]')
        if asm_span:
            assembly_name = asm_span.get_text(" ", strip=True)

        dll = ""
        version = ""
        m = re.search(r"\(in\s+([^)]+\.dll)\)\s*Version:\s*([0-9.]+)", body_text)
        if m:
            dll, version = m.group(1), m.group(2)

        # syntax c#
        syntax_pre = soup.select_one("#snippetGroup_Syntax pre")
        csharp = syntax_pre.get_text("\n", strip=True) if syntax_pre else "(not found)"

        # return value (optional)
        return_value = ""
        for h in main.select("h4.subHeading"):
            if h.get_text(" ", strip=True).lower() == "return value":
                nxt = h.find_next_sibling()
                if nxt:
                    return_value = nxt.get_text(" ", strip=True)
                break

        # exceptions table (optional)
        exceptions = []
        exc_title = main.find(
            lambda t: isinstance(t, Tag)
            and t.name == "div"
            and "OH_regiontitle" in (t.get("class") or [])
            and t.get_text(" ", strip=True).lower() == "exceptions"
        )
        if exc_title:
            table = exc_title.find_next("table")
            if table:
                rows = table.find_all("tr")
                for r in rows[1:]:
                    cols = r.find_all(["td", "th"])
                    if len(cols) >= 2:
                        exc = cols[0].get_text(" ", strip=True)
                        cond = cols[1].get_text(" ", strip=True)
                        if exc:
                            exceptions.append((exc, cond))

        # members (Class pages etc.)
        members_sections = []  # list of (section_name, [(name, desc), ...])
        for region in main.select("div.OH_regiontitle"):
            section_name = region.get_text(" ", strip=True)
            if section_name in {"Constructors", "Methods", "Fields", "Properties", "Events"}:
                tbl = region.find_next("table", class_="members")
                if not tbl:
                    continue
                items = []
                rows = tbl.find_all("tr")
                for r in rows[1:]:
                    cols = r.find_all(["td", "th"])
                    if len(cols) >= 3:
                        name = cols[1].get_text(" ", strip=True)
                        desc = cols[2].get_text(" ", strip=True)
                        if name:
                            items.append((name, desc))
                if items:
                    members_sections.append((section_name, items))

        # see also
        see_also = [a.get_text(" ", strip=True) for a in soup.select("div.seeAlsoStyle a")]

        lines = [f"# {title}", "DocType: api"]
        if summary:
            lines.append(f"Summary: {summary}")
        if namespace:
            lines.append(f"Namespace: {namespace}")
        if assembly_name or dll or version:
            parts = []
            if assembly_name: parts.append(assembly_name)
            if dll: parts.append(f"({dll})")
            if version: parts.append(f"Version: {version}")
            lines.append("Assembly: " + " ".join(parts))

        lines += ["", "## Syntax (C#)", csharp]

        if return_value:
            lines += ["", "## Return Value", return_value]

        if exceptions:
            lines += ["", "## Exceptions"]
            for exc, cond in exceptions:
                lines.append(f"- {exc}: {cond}")

        if members_sections:
            lines += ["", "## Members"]
            for sec_name, items in members_sections:
                lines.append(f"### {sec_name}")
                for name, desc in items[:200]:  # safety cap
                    if desc:
                        lines.append(f"- **{name}**: {desc}")
                    else:
                        lines.append(f"- **{name}**")

        if see_also:
            lines += ["", "## See Also"]
            lines += [f"- {x}" for x in see_also]

        lines += ["", f"Source: {str(file_path.resolve())}"]

        content = "\n".join(lines).strip()

        return {
            "doc_type": "api",
            "doc_title": title,
            "section_title": "API Reference",
            "breadcrumbs": namespace,
            "source_path": str(file_path.resolve()),
            "anchor": "",
            "content": content
        }

    except Exception as e:
        print(f"Error processing api {file_path}: {e}", file=sys.stderr)
        return None


# -----------------------------
# Main
# -----------------------------
def main():
    parser = argparse.ArgumentParser(description="Build a searchable SQLite KB from VisionPro walkthrough + API reference HTML.")
    parser.add_argument("--walk_dir", type=str, required=True, help="Directory containing walkthrough HTML files.")
    parser.add_argument("--api_dir", type=str, required=False, help="Directory containing API reference HTML files.")
    parser.add_argument("--db_path", type=str, default="visionpro_kb.db", help="Output SQLite DB file path.")
    parser.add_argument("--commit_every", type=int, default=2000, help="Commit after inserting this many chunks.")
    args = parser.parse_args()

    walk_path = Path(args.walk_dir)
    api_path = Path(args.api_dir) if args.api_dir else None
    db_path = Path(args.db_path)

    if not walk_path.is_dir():
        print(f"Error: walk_dir '{walk_path}' not found.", file=sys.stderr)
        sys.exit(1)
    if api_path and not api_path.is_dir():
        print(f"Error: api_dir '{api_path}' not found.", file=sys.stderr)
        sys.exit(1)

    print(f"Initializing database at '{db_path}'...")
    init_db(db_path)

    insert_sql = """
    INSERT INTO chunks (doc_type, doc_title, section_title, breadcrumbs, source_path, anchor, content)
    VALUES (:doc_type, :doc_title, :section_title, :breadcrumbs, :source_path, :anchor, :content)
    """

    total_chunks = 0
    pending = 0

    with sqlite3.connect(db_path) as conn:
        conn.execute("PRAGMA journal_mode=WAL;")
        conn.execute("PRAGMA synchronous=NORMAL;")
        cur = conn.cursor()

        # --- Walkthrough ---
        walk_files = list(walk_path.rglob("*.html")) + list(walk_path.rglob("*.htm"))
        print(f"Walkthrough: found {len(walk_files)} HTML files.")

        for i, fp in enumerate(walk_files):
            if (i + 1) % 200 == 0 or i == 0:
                print(f"[Walkthrough] Processing [{i+1}/{len(walk_files)}] ...")

            chunks = parse_walkthrough_html(fp)
            if not chunks:
                continue

            cur.executemany(insert_sql, chunks)
            total_chunks += len(chunks)
            pending += len(chunks)

            if pending >= args.commit_every:
                conn.commit()
                pending = 0

        conn.commit()
        pending = 0

        # --- API reference ---
        if api_path:
            api_files = list(api_path.rglob("*.html")) + list(api_path.rglob("*.htm"))
            print(f"API Reference: found {len(api_files)} HTML files.")

            api_rows = []
            for i, fp in enumerate(api_files):
                if (i + 1) % 500 == 0 or i == 0:
                    print(f"[API] Processing [{i+1}/{len(api_files)}] ...")

                row = parse_api_reference_html(fp)
                if row:
                    api_rows.append(row)

                if len(api_rows) >= args.commit_every:
                    cur.executemany(insert_sql, api_rows)
                    conn.commit()
                    total_chunks += len(api_rows)
                    api_rows = []

            if api_rows:
                cur.executemany(insert_sql, api_rows)
                conn.commit()
                total_chunks += len(api_rows)

    print("\nBuild complete.")
    print(f"Total chunks inserted: {total_chunks}")
    print(f"DB: {db_path.resolve()}")


if __name__ == "__main__":
    main()

