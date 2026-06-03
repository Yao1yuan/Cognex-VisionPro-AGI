import sqlite3
import argparse
from pathlib import Path
from bs4 import BeautifulSoup, NavigableString, Tag
import sys
import re
import multiprocessing

# -----------------------------
# DB 初始化
# -----------------------------
def init_db(db_path: Path):
    db_path.parent.mkdir(parents=True, exist_ok=True)
    with sqlite3.connect(db_path) as conn:
        cur = conn.cursor()
        cur.execute("DROP TABLE IF EXISTS chunks")
        cur.execute("DROP TABLE IF EXISTS chunks_fts")

        cur.execute("""
        CREATE TABLE chunks (
            id INTEGER PRIMARY KEY,
            doc_type TEXT NOT NULL,
            doc_title TEXT NOT NULL,
            section_title TEXT,
            breadcrumbs TEXT,
            source_path TEXT NOT NULL,
            anchor TEXT,
            content TEXT NOT NULL
        )
        """)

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
        conn.commit()


# -----------------------------
# Walkthrough 解析逻辑 (完整保真版)
# -----------------------------
NOISE_KEYS = ["Copyright", "All Rights Reserved", "Documentation built", "Send Feedback"]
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
    if not node: return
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
        try: t.decompose()
        except: pass

def should_drop_text_line(line: str) -> bool:
    if not line: return True
    if line.lower().startswith("image processing"): return True
    return False

# 提取正文时保留所有常见排版标签
TEXT_TAGS = {"p", "li", "pre", "code", "td", "th", "h4", "h5", "h6", "span", "div"}

def extract_text_blocks(element: Tag):
    blocks = []
    for img in element.find_all("img"):
        alt_text = (img.get("alt") or "").strip()
        if alt_text: blocks.append(f"[Image: {alt_text}]")

    for t in element.find_all(list(TEXT_TAGS), recursive=True):
        if t.find_parent("div", class_="OH_regiontitle"): continue
        txt = t.get_text(" ", strip=True)
        if txt and not should_drop_text_line(txt):
            blocks.append(txt)

    # 去重相邻重复文本
    deduped = []
    prev = None
    for b in blocks:
        if b != prev: deduped.append(b)
        prev = b
    return deduped

def get_doc_title(soup: BeautifulSoup, file_path: Path) -> str:
    doc_title_tag = soup.select_one("table.TitleTable td.OH_tdTitleColumn")
    if doc_title_tag:
        t = doc_title_tag.get_text(" ", strip=True)
        if t: return t
    h1 = soup.find("h1")
    if h1:
        t = h1.get_text(" ", strip=True)
        if t: return t
    return file_path.stem

def parse_walkthrough_html_worker(file_path_str: str):
    file_path = Path(file_path_str)
    soup = None
    try:
        html_content = file_path.read_text(encoding="utf-8", errors="ignore")
        soup = BeautifulSoup(html_content, "lxml")

        main_body = soup.find("div", id=lambda x: x in ["mainBody", "content", "main", "topicContent", "body"])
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
            chunks.append({
                "doc_type": "walkthrough", "doc_title": doc_title, "section_title": section_title,
                "breadcrumbs": "", "source_path": str(file_path.resolve()), "anchor": anchor,
                "content": header + "\n" + body
            })
            content_acc = []

        for element in list(main_body.children):
            if isinstance(element, NavigableString): continue
            if not isinstance(element, Tag): continue

            header_div = element.find("div", class_="OH_regiontitle")
            if header_div:
                flush_chunk()
                section_title = header_div.get_text(" ", strip=True) or "Section"
                anchor = ""
                prev_a = element.find_previous_sibling("a")
                if prev_a and prev_a.has_attr("id"): anchor = prev_a["id"]
                continue

            blocks = extract_text_blocks(element)
            if blocks: content_acc.extend(blocks)

        flush_chunk()
        return chunks
    except Exception as e:
        raise RuntimeError(f"Walkthrough parse error: {e}")
    finally:
        if soup: soup.decompose() # 必须手动释放，防止内存泄漏


# -----------------------------
# API 参考文档解析逻辑 (完整保真版)
# -----------------------------
NS_REG = re.compile(r"Namespace:\s*([A-Za-z0-9_.]+)")
DLL_REG = re.compile(r"\(in\s+([^)]+\.dll)\)\s*Version:\s*([0-9.]+)")

def parse_api_reference_html_worker(file_path_str: str):
    file_path = Path(file_path_str)
    soup = None
    try:
        html_content = file_path.read_text(encoding="utf-8", errors="ignore")
        soup = BeautifulSoup(html_content, "lxml")
        
        footer = soup.find(id="OH_footer")
        if footer: footer.decompose()

        main = soup.find("div", id="mainBody")
        if not main: return None

        title_tag = soup.select_one("table.TitleTable td.OH_tdTitleColumn")
        title = title_tag.get_text(" ", strip=True) if title_tag else file_path.stem

        summary_tag = main.select_one("div.summary")
        summary = summary_tag.get_text(" ", strip=True) if summary_tag else ""

        body_text = main.get_text("\n", strip=True)

        namespace = ""
        m = NS_REG.search(body_text)
        if m: namespace = m.group(1)

        assembly_name = ""
        asm_span = main.select_one('span[sdata="assembly"]')
        if asm_span: assembly_name = asm_span.get_text(" ", strip=True)

        dll = version = ""
        m = DLL_REG.search(body_text)
        if m: dll, version = m.group(1), m.group(2)

        syntax_pre = soup.select_one("#snippetGroup_Syntax pre")
        csharp = syntax_pre.get_text("\n", strip=True) if syntax_pre else "(not found)"

        return_value = ""
        for h in main.select("h4.subHeading"):
            if h.get_text(" ", strip=True).lower() == "return value":
                nxt = h.find_next_sibling()
                if nxt: return_value = nxt.get_text(" ", strip=True)
                break

        exceptions = []
        exc_title = main.find(
            lambda t: isinstance(t, Tag) and t.name == "div"
            and "OH_regiontitle" in (t.get("class") or [])
            and t.get_text(" ", strip=True).lower() == "exceptions"
        )
        if exc_title:
            table = exc_title.find_next("table")
            if table:
                for r in table.find_all("tr")[1:]:
                    cols = r.find_all(["td", "th"])
                    if len(cols) >= 2:
                        exc = cols[0].get_text(" ", strip=True)
                        if exc: exceptions.append((exc, cols[1].get_text(" ", strip=True)))

        members_sections = []
        for region in main.select("div.OH_regiontitle"):
            section_name = region.get_text(" ", strip=True)
            if section_name not in {"Constructors", "Methods", "Fields", "Properties", "Events", "Members"}:
                continue
            tbl = region.find_next("table", class_="members")
            if not tbl: continue
            
            has_value = any("value" in th.get_text(" ", strip=True).lower() for th in tbl.find_all("th"))
            items = []
            for r in tbl.find_all("tr")[1:]: # 略过表头
                cols = r.find_all("td")
                if len(cols) < 2: continue
                name = cols[1].get_text(" ", strip=True)
                if not name: continue
                if has_value and len(cols) >= 4:
                    items.append((f"{name} = {cols[2].get_text(' ', strip=True)}", cols[3].get_text(" ", strip=True)))
                else:
                    items.append((name, cols[2].get_text(" ", strip=True) if len(cols) >= 3 else ""))
            
            if items: members_sections.append((section_name, items))

        # 构建纯文本存储结构
        lines = [f"# {title}", "DocType: api"]
        if summary: lines.append(f"Summary: {summary}")
        if namespace: lines.append(f"Namespace: {namespace}")
        
        parts = [x for x in [assembly_name, f"({dll})" if dll else "", f"Version: {version}" if version else ""] if x]
        if parts: lines.append("Assembly: " + " ".join(parts))

        lines += ["", "## Syntax (C#)", csharp]
        if return_value: lines += ["", "## Return Value", return_value]
        if exceptions:
            lines += ["", "## Exceptions"] + [f"- {e}: {c}" for e, c in exceptions]
        
        if members_sections:
            lines += ["", "## Members"]
            for sec_name, items in members_sections:
                lines.append(f"### {sec_name}")
                # 无截断！提取该类的所有 API 成员
                for name, desc in items:
                    lines.append(f"- **{name}**: {desc}" if desc else f"- **{name}**")

        see_also = [a.get_text(" ", strip=True) for a in soup.select("div.seeAlsoStyle a")]
        if see_also: lines += ["", "## See Also"] + [f"- {x}" for x in see_also]

        lines += ["", f"Source: {str(file_path.resolve())}"]

        return {
            "doc_type": "api", "doc_title": title, "section_title": "API Reference",
            "breadcrumbs": namespace, "source_path": str(file_path.resolve()),
            "anchor": "", "content": "\n".join(lines).strip()
        }
    except Exception as e:
        raise RuntimeError(f"API parse error: {e}")
    finally:
        if soup: soup.decompose() # 必须手动释放，防止内存泄漏


# --- 包装函数 ---
def wrap_walk(fp):
    try: return fp, parse_walkthrough_html_worker(fp), None
    except Exception as e: return fp, None, str(e)

def wrap_api(fp):
    try: return fp, parse_api_reference_html_worker(fp), None
    except Exception as e: return fp, None, str(e)


# -----------------------------
# 主程序
# -----------------------------
def main():
    parser = argparse.ArgumentParser(description="Build KB from VisionPro HTML without data loss.")
    parser.add_argument("--walk_dir", type=str, required=True)
    parser.add_argument("--api_dir", type=str, required=False)
    parser.add_argument("--db_path", type=str, default="visionpro_kb.db")
    args = parser.parse_args()

    walk_path, db_path = Path(args.walk_dir), Path(args.db_path)
    api_path = Path(args.api_dir) if args.api_dir else None

    if not walk_path.is_dir(): sys.exit(f"Error: {walk_path} not found.")

    print("Initializing Database...")
    init_db(db_path)

    insert_sql = """
    INSERT INTO chunks (doc_type, doc_title, section_title, breadcrumbs, source_path, anchor, content)
    VALUES (:doc_type, :doc_title, :section_title, :breadcrumbs, :source_path, :anchor, :content)
    """

    total_chunks = 0
    max_workers = max(1, multiprocessing.cpu_count() - 1)
    
    # 增加数据库单次提交量，极大提升磁盘 IO 性能
    COMMIT_SIZE = 5000 

    print(f"Using {max_workers} CPU cores. 'No Data Loss' Mode + Memory Protection enabled.")

    with sqlite3.connect(db_path) as conn:
        conn.execute("PRAGMA journal_mode=WAL;")
        conn.execute("PRAGMA synchronous=OFF;")
        cur = conn.cursor()

        # --- 1. 处理 Walkthrough ---
        walk_files = [str(f) for f in walk_path.rglob("*.htm*")]
        print(f"\n[Walkthrough] Found {len(walk_files)} files. Parsing...")

        pending_chunks = []
        # 核心防卡死：maxtasksperchild=50，处理50个文件后强制刷新进程内存！
        with multiprocessing.Pool(processes=max_workers, maxtasksperchild=50) as pool:
            for idx, (fp, chunks, err) in enumerate(pool.imap_unordered(wrap_walk, walk_files, chunksize=20)):
                if err:
                    print(f"\n[Error] Failed to parse {Path(fp).name}: {err}")
                elif chunks:
                    pending_chunks.extend(chunks)

                if len(pending_chunks) >= COMMIT_SIZE:
                    cur.executemany(insert_sql, pending_chunks)
                    conn.commit()
                    total_chunks += len(pending_chunks)
                    pending_chunks = []

                if (idx + 1) % 1000 == 0:
                    print(f"  -> Processed {idx + 1}/{len(walk_files)} walkthroughs...")

        if pending_chunks:
            cur.executemany(insert_sql, pending_chunks)
            conn.commit()
            total_chunks += len(pending_chunks)

        # --- 2. 处理 API Reference ---
        if api_path and api_path.is_dir():
            api_files = [str(f) for f in api_path.rglob("*.htm*")]
            print(f"\n[API Reference] Found {len(api_files)} files. Parsing...")

            pending_api = []
            with multiprocessing.Pool(processes=max_workers, maxtasksperchild=50) as pool:
                for idx, (fp, row, err) in enumerate(pool.imap_unordered(wrap_api, api_files, chunksize=20)):
                    if err:
                        print(f"\n[Error] Failed to parse {Path(fp).name}: {err}")
                    elif row:
                        pending_api.append(row)

                    if len(pending_api) >= COMMIT_SIZE:
                        cur.executemany(insert_sql, pending_api)
                        conn.commit()
                        total_chunks += len(pending_api)
                        pending_api = []

                    if (idx + 1) % 1000 == 0:
                        print(f"  -> Processed {idx + 1}/{len(api_files)} APIs...")

            if pending_api:
                cur.executemany(insert_sql, pending_api)
                conn.commit()
                total_chunks += len(pending_api)

        print("\nBuilding and optimizing SQLite FTS5 Search Index (this may take 1-2 minutes)...")
        cur.execute("INSERT INTO chunks_fts(chunks_fts) VALUES('rebuild');")
        cur.execute("INSERT INTO chunks_fts(chunks_fts) VALUES('optimize');")
        conn.commit()

    print(f"\nBuild complete! Output: {db_path.resolve()} | Total Document Chunks Extracted: {total_chunks}")

if __name__ == "__main__":
    multiprocessing.freeze_support()
    main()
